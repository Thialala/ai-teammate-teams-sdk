using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Graph;

/// <summary>The bytes of a file and the version they belong to.</summary>
/// <param name="VersionId">The item's eTag, identical before and after the download.</param>
public sealed record DownloadedFile(byte[] Content, string VersionId);

/// <summary>
/// Downloads ONE file through Microsoft Graph with the app's own token (P6: a read grant on that single file).
/// <code>
///   1. GET drives/{drive}/items/{item}?$select=id,eTag,size,file   a Word file? small enough? which version?
///   2. GET drives/{drive}/items/{item}/content                      Graph answers 302 with a pre-authenticated URL
///   3. GET (that URL)                                               the bytes; the Graph token is NOT sent there
///   4. GET drives/{drive}/items/{item}?$select=eTag                 still the same version? otherwise the bytes are not used
/// </code>
/// It never lists a folder and never searches: the item ID comes from the binding. Every failure becomes a
/// <see cref="PlanDocumentException"/> carrying a code (never a byte of the file), so the flow abstains.
/// </summary>
public sealed class GraphFileReader
{
    public const string WordMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    /// <summary>A plan is a short table. A bigger file is refused rather than downloaded.</summary>
    public const long MaxBytes = 5 * 1024 * 1024;

    private readonly HttpClient http;
    private readonly IGraphTokenSource tokens;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private int requests;

    /// <param name="http">Graph's base address and NO automatic redirect (see <see cref="CreateHttpClient"/>).</param>
    /// <param name="delay">How to wait for Retry-After. Tests replace it; the default really waits.</param>
    public GraphFileReader(HttpClient http, IGraphTokenSource tokens, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("The HttpClient must have Graph's base address.", nameof(http));
        }

        this.http = http;
        this.tokens = tokens;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>HTTP requests sent so far (Graph and the download URL). Each one counts as a Graph call in the measurements.</summary>
    public int RequestCount => Volatile.Read(ref requests);

    /// <summary>
    /// Redirects are followed by this class, not by the HttpClient: that is how we KNOW the token never leaves Graph.
    /// </summary>
    public static HttpClient CreateHttpClient()
        => new(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = GraphThreadReader.DefaultBaseAddress,
            Timeout = TimeSpan.FromSeconds(30),
        };

    /// <exception cref="PlanDocumentException">The file cannot be used; <see cref="PlanDocumentException.Problem"/> says why.</exception>
    public async Task<DownloadedFile> ReadAsync(string driveId, string itemId, CancellationToken ct)
    {
        string token;
        try
        {
            token = await tokens.GetAccessTokenAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
        }

        string itemPath = $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}";

        // 1. What is this item, and at which version?
        string version;
        using (JsonDocument item = await GetJsonAsync($"{itemPath}?$select=id,eTag,size,file", token, ct))
        {
            version = CheckIsPlanFile(item.RootElement);
        }

        // 2 and 3. The bytes.
        byte[] content = await DownloadAsync($"{itemPath}/content", token, ct);

        // 4. Someone may have saved the file during the download: then we cannot say which version the bytes are.
        using (JsonDocument after = await GetJsonAsync($"{itemPath}?$select=eTag", token, ct))
        {
            if (ETagOf(after.RootElement) != version)
            {
                throw new PlanDocumentException(PlanDocumentProblem.ChangedWhileReading);
            }
        }

        return new DownloadedFile(content, version);
    }

    private async Task<JsonDocument> GetJsonAsync(string path, string token, CancellationToken ct)
    {
        using HttpResponseMessage response = await SendAsync(new Uri(http.BaseAddress!, path), token, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw Refusal(response.StatusCode);
        }

        try
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch (Exception e) when (e is JsonException or IOException or HttpRequestException)
        {
            throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
        }
    }

    private async Task<byte[]> DownloadAsync(string path, string token, CancellationToken ct)
    {
        using HttpResponseMessage first = await SendAsync(new Uri(http.BaseAddress!, path), token, ct);
        if (first.StatusCode == HttpStatusCode.OK)
        {
            return await ReadBoundedAsync(first, ct);
        }

        if (!IsRedirect(first.StatusCode))
        {
            throw Refusal(first.StatusCode);
        }

        // The pre-authenticated URL carries its own short-lived authorization. Only an https URL is followed,
        // and the Graph token is never attached to it (token: null).
        Uri? location = first.Headers.Location;
        if (location is null || !location.IsAbsoluteUri || location.Scheme != Uri.UriSchemeHttps)
        {
            throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
        }

        using HttpResponseMessage file = await SendAsync(location, token: null, ct);
        return file.StatusCode == HttpStatusCode.OK
            ? await ReadBoundedAsync(file, ct)
            : throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
    }

    /// <summary>One GET, with at most one short wait when Graph asks to slow down (429 or 503 with Retry-After).</summary>
    private async Task<HttpResponseMessage> SendAsync(Uri uri, string? token, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, uri);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            Interlocked.Increment(ref requests);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException)
            {
                throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PlanDocumentException(PlanDocumentProblem.Unavailable); // the HttpClient timeout
            }

            if (attempt == 1
                && GraphThreadReader.IsThrottling(response.StatusCode)
                && GraphThreadReader.RetryAfter(response) is { } wait
                && wait <= GraphThreadReader.MaxRetryAfter)
            {
                response.Dispose();
                await delay(wait, ct);
                continue;
            }

            return response;
        }
    }

    /// <summary>Copies the body, but stops as soon as it is bigger than <see cref="MaxBytes"/>, announced or not.</summary>
    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            throw new PlanDocumentException(PlanDocumentProblem.NotAPlanFile);
        }

        try
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(ct);
            using MemoryStream copy = new();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                if (copy.Length + read > MaxBytes)
                {
                    throw new PlanDocumentException(PlanDocumentProblem.NotAPlanFile);
                }

                copy.Write(buffer, 0, read);
            }

            return copy.ToArray();
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            throw new PlanDocumentException(PlanDocumentProblem.Unavailable);
        }
    }

    /// <summary>A folder has no "file" facet; a .docx has exactly this MIME type. Returns the version (eTag).</summary>
    private static string CheckIsPlanFile(JsonElement item)
    {
        bool isWord = item.TryGetProperty("file", out JsonElement file)
                      && file.ValueKind == JsonValueKind.Object
                      && file.TryGetProperty("mimeType", out JsonElement mime)
                      && string.Equals(mime.GetString(), WordMimeType, StringComparison.OrdinalIgnoreCase);
        bool tooBig = item.TryGetProperty("size", out JsonElement size) && size.TryGetInt64(out long bytes) && bytes > MaxBytes;

        return isWord && !tooBig ? ETagOf(item) : throw new PlanDocumentException(PlanDocumentProblem.NotAPlanFile);
    }

    private static string ETagOf(JsonElement item)
        => item.TryGetProperty("eTag", out JsonElement etag) && etag.ValueKind == JsonValueKind.String && etag.GetString() is { Length: > 0 } value
            ? value
            : throw new PlanDocumentException(PlanDocumentProblem.Unavailable);

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect;

    private static PlanDocumentException Refusal(HttpStatusCode status) => new(status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PlanDocumentProblem.AccessDenied,
        HttpStatusCode.NotFound => PlanDocumentProblem.NotFound,
        _ => PlanDocumentProblem.Unavailable,
    });
}
