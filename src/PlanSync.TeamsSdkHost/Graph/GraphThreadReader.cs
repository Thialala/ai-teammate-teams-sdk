using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Graph;

/// <summary>
/// Reads ONE thread through Microsoft Graph with the app's own token, and nothing else:
/// <code>
///   1. GET teams/{team}/channels/{channel}/messages/{root}           the root message ("L1")
///   2. GET teams/{team}/channels/{channel}/messages/{root}/replies   its replies ("L2"), page by page
/// </code>
/// It never lists the channel. It stops at the page budget, waits at most once per request when Graph asks to
/// (<c>Retry-After</c>), and never sends the token to a host other than Graph's. Failures are RETURNED as a content-free
/// <see cref="ThreadReadIssue"/>, never thrown: an incomplete read simply makes the analysis abstain.
/// </summary>
public sealed class GraphThreadReader : IThreadReader
{
    public static readonly Uri DefaultBaseAddress = new("https://graph.microsoft.com/v1.0/");

    /// <summary>Graph's maximum page size for replies.</summary>
    public const int RepliesPageSize = 50;

    /// <summary>The longest wait accepted when Graph answers 429 or 503. Beyond it, the reader gives up (Throttled).</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    private readonly HttpClient http;
    private readonly IGraphTokenSource tokens;
    private readonly ThreadWindowOptions budget;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private int requests;

    /// <param name="http">An HttpClient whose BaseAddress is Graph's (see <see cref="CreateHttpClient"/>).</param>
    /// <param name="delay">How to wait for Retry-After. Tests replace it; the default really waits.</param>
    public GraphThreadReader(
        HttpClient http,
        IGraphTokenSource tokens,
        ThreadWindowOptions budget,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("The HttpClient must have Graph's base address.", nameof(http));
        }

        this.http = http;
        this.tokens = tokens;
        this.budget = budget;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>HTTP requests sent to Graph so far. Each one counts as a Graph call in the measurements.</summary>
    public int RequestCount => Volatile.Read(ref requests);

    public static HttpClient CreateHttpClient() => new() { BaseAddress = DefaultBaseAddress, Timeout = TimeSpan.FromSeconds(30) };

    public async Task<ThreadWindow> ReadAsync(ThreadKey thread, CancellationToken ct)
    {
        string token;
        try
        {
            token = await tokens.GetAccessTokenAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Stopped([], ThreadReadIssue.NoToken);
        }

        string rootPath = $"teams/{Uri.EscapeDataString(thread.TeamId)}"
                          + $"/channels/{Uri.EscapeDataString(thread.ChannelId)}"
                          + $"/messages/{Uri.EscapeDataString(thread.RootMessageId)}";
        List<ThreadMessage> messages = [];

        // 1. The root. Without it there is no thread to talk about.
        (JsonDocument? root, ThreadReadIssue? rootIssue) = await GetJsonAsync(new Uri(http.BaseAddress!, rootPath), token, ct);
        if (root is null)
        {
            return Stopped(messages, rootIssue!.Value);
        }

        using (root)
        {
            if (!TryAdd(messages, root.RootElement, isRoot: true, thread.TenantId))
            {
                return Stopped(messages, ThreadReadIssue.Unexpected);
            }
        }

        // 2. The replies, page by page, within the budget.
        Uri? next = new(http.BaseAddress!, $"{rootPath}/replies?$top={RepliesPageSize}");
        for (int page = 0; next is not null; page++)
        {
            if (page >= budget.MaxPages)
            {
                return Stopped(messages, ThreadReadIssue.PageBudgetExhausted);
            }

            if (!IsGraph(next))
            {
                return Stopped(messages, ThreadReadIssue.Unexpected); // the token only ever goes to Graph
            }

            (JsonDocument? replies, ThreadReadIssue? issue) = await GetJsonAsync(next, token, ct);
            if (replies is null)
            {
                return Stopped(messages, issue!.Value);
            }

            using (replies)
            {
                if (!replies.RootElement.TryGetProperty("value", out JsonElement value) || value.ValueKind != JsonValueKind.Array)
                {
                    return Stopped(messages, ThreadReadIssue.Unexpected);
                }

                foreach (JsonElement reply in value.EnumerateArray())
                {
                    if (!TryAdd(messages, reply, isRoot: false, thread.TenantId))
                    {
                        return Stopped(messages, ThreadReadIssue.Unexpected);
                    }
                }

                if (!TryReadNextLink(replies.RootElement, out next))
                {
                    return Stopped(messages, ThreadReadIssue.Unexpected);
                }
            }
        }

        return new ThreadWindow([.. messages], IsComplete: true);
    }

    private async Task<(JsonDocument? Body, ThreadReadIssue? Issue)> GetJsonAsync(Uri uri, string token, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Interlocked.Increment(ref requests);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException)
            {
                return (null, ThreadReadIssue.Unexpected);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return (null, ThreadReadIssue.Unexpected); // the HttpClient timeout, not the caller's cancellation
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        await using Stream body = await response.Content.ReadAsStreamAsync(ct);
                        return (await JsonDocument.ParseAsync(body, cancellationToken: ct), null);
                    }
                    catch (JsonException)
                    {
                        return (null, ThreadReadIssue.Unexpected);
                    }
                }

                // Graph asks to slow down: wait once if the wait is short, otherwise give up (the analysis abstains).
                if (attempt == 1 && IsThrottling(response.StatusCode) && RetryAfter(response) is { } wait && wait <= MaxRetryAfter)
                {
                    await delay(wait, ct);
                    continue;
                }

                return (null, Classify(response.StatusCode));
            }
        }
    }

    private static bool TryAdd(List<ThreadMessage> messages, JsonElement message, bool isRoot, string tenantId)
    {
        try
        {
            messages.Add(GraphMessageMapper.ToThreadMessage(message, isRoot, tenantId));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <returns>False when a next link is present but unusable; <paramref name="next"/> is null at the end of the thread.</returns>
    private static bool TryReadNextLink(JsonElement page, out Uri? next)
    {
        next = null;
        if (!page.TryGetProperty("@odata.nextLink", out JsonElement link) || link.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        return link.ValueKind == JsonValueKind.String && Uri.TryCreate(link.GetString(), UriKind.Absolute, out next);
    }

    private bool IsGraph(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, http.BaseAddress!.Host, StringComparison.OrdinalIgnoreCase);

    internal static bool IsThrottling(HttpStatusCode status)
        => status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    internal static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private static ThreadReadIssue Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => ThreadReadIssue.Unauthorized,
        HttpStatusCode.Forbidden => ThreadReadIssue.Forbidden,
        HttpStatusCode.NotFound => ThreadReadIssue.NotFound,
        HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => ThreadReadIssue.Throttled,
        _ => ThreadReadIssue.Unexpected,
    };

    private static ThreadWindow Stopped(List<ThreadMessage> messages, ThreadReadIssue issue)
        => new([.. messages], IsComplete: false, issue);
}
