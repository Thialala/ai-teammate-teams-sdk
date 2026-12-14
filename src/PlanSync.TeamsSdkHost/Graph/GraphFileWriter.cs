using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Graph;

public enum UploadOutcome
{
    /// <summary>The file now holds the new bytes; Graph returned its new version.</summary>
    Replaced,

    /// <summary>The file is no longer at the expected version (HTTP 412, or 409 on the upload): nothing was written.</summary>
    PreconditionFailed,

    /// <summary>No right to write this file, or it is gone (401, 403, 404): nothing was written.</summary>
    Refused,

    /// <summary>
    /// The file is locked (423): open for editing in Word, or checked out. Nothing was written. P8c showed that Word for
    /// the web's lock does not stop the session from opening: SharePoint refuses the bytes themselves.
    /// </summary>
    Locked,

    /// <summary>The upload session could not be opened (network, throttling, unexpected answer): no byte was sent.</summary>
    NotSent,

    /// <summary>The bytes were sent but the answer was lost or unexpected: the file may or may not have changed.</summary>
    Uncertain,
}

/// <param name="NewVersionId">The new eTag, only for <see cref="UploadOutcome.Replaced"/>.</param>
/// <param name="Status">The HTTP status that decided the outcome (null for a network error). Safe to log.</param>
public sealed record UploadResult(UploadOutcome Outcome, string? NewVersionId = null, int? Status = null);

/// <summary>What <c>write-check</c> learns by opening (and deleting) an upload session. The file is never changed.</summary>
/// <param name="Refusal">Null when the session opened; otherwise why not (412 = the version guard said no).</param>
/// <param name="Cancelled">The opened session was deleted again.</param>
public sealed record SessionProbe(UploadOutcome? Refusal, int? Status, bool Cancelled);

/// <summary>
/// Replaces the bytes of ONE file through Microsoft Graph, only if it is still at the expected version (P8, ADR 0005).
/// <code>
///   1. POST drives/{drive}/items/{item}/createUploadSession   If-Match: {expected eTag}    the SERVICE checks the version
///        412 -> PreconditionFailed      401/403/404 -> Refused      423 -> Locked      anything else -> NotSent (no byte sent)
///   2. PUT {uploadUrl}                                          the whole file in one range, WITHOUT the Graph token
///        200/201 -> Replaced (new eTag)  409/412 -> PreconditionFailed  423 -> Locked  anything else -> Uncertain (never sent again)
/// </code>
/// Why an upload session rather than <c>PUT /content</c>: the session's <c>If-Match</c> is the documented, service-side
/// version guard. Its limit: the version is checked when the session OPENS; the window until the bytes arrive (a second
/// or so) is measured on the tenant (write-check --race) and written down in ADR 0012.
/// Nothing here retries a send. An uncertain upload is settled by the caller by READING the file, never by uploading again.
/// </summary>
public sealed class GraphFileWriter
{
    /// <summary>One request may carry up to 60 MiB; a plan is far smaller (the reader refuses more than 5 MiB).</summary>
    public const int MaxSingleUploadBytes = 60 * 1024 * 1024;

    private static readonly byte[] ReplaceBody = Encoding.UTF8.GetBytes("""{"item":{"@microsoft.graph.conflictBehavior":"replace"}}""");

    private readonly HttpClient graph;
    private readonly HttpClient upload;
    private readonly IGraphTokenSource tokens;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private int requests;

    /// <param name="graph">Graph's base address; it carries the token (step 1 only).</param>
    /// <param name="upload">No base address, no default header, no redirect: it never carries the Graph token (step 2).</param>
    /// <param name="delay">How to wait for Retry-After. Tests replace it; the default really waits.</param>
    public GraphFileWriter(HttpClient graph, HttpClient upload, IGraphTokenSource tokens, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (graph.BaseAddress is null)
        {
            throw new ArgumentException("The Graph HttpClient must have Graph's base address.", nameof(graph));
        }

        if (upload.DefaultRequestHeaders.Authorization is not null)
        {
            throw new ArgumentException("The upload HttpClient must not carry an Authorization header.", nameof(upload));
        }

        this.graph = graph;
        this.upload = upload;
        this.tokens = tokens;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>HTTP requests sent so far (Graph and the upload URL).</summary>
    public int RequestCount => Volatile.Read(ref requests);

    /// <summary>The client for step 2: it follows no redirect, so the bytes go to the upload URL and nowhere else.</summary>
    public static HttpClient CreateUploadHttpClient()
        => new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <param name="beforeUpload">
    /// Runs after the session is open and before the bytes are sent. Only <c>write-check --race</c> uses it (to let a person
    /// edit the file in that window); the pilot passes nothing. Returning false gives up: the session is deleted and no
    /// byte is sent (<see cref="UploadOutcome.NotSent"/>).
    /// </param>
    public async Task<UploadResult> ReplaceAsync(
        string driveId,
        string itemId,
        string expectedVersionId,
        byte[] content,
        CancellationToken ct,
        Func<CancellationToken, Task<bool>>? beforeUpload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersionId);
        if (content.Length is 0 or > MaxSingleUploadBytes)
        {
            return new UploadResult(UploadOutcome.Refused);
        }

        UploadSession session = await OpenSessionAsync(driveId, itemId, expectedVersionId, ct);
        if (session.Url is null)
        {
            return session.Failure!;
        }

        if (beforeUpload is not null && !await beforeUpload(ct))
        {
            await TryCancelAsync(session.Url);
            return new UploadResult(UploadOutcome.NotSent);
        }

        UploadResult result = await PutAsync(session.Url, content, ct);
        if (result.Outcome != UploadOutcome.Replaced)
        {
            // Best effort: an unfinished session holds nothing worth keeping. Deleting it never touches the file.
            await TryCancelAsync(session.Url);
        }

        return result;
    }

    /// <summary>
    /// Step 1 only, for <c>write-check</c>: opens a session guarded by <paramref name="ifMatch"/>, then deletes it.
    /// It proves the write grant and the service-side version check WITHOUT changing the file.
    /// </summary>
    public async Task<SessionProbe> ProbeSessionAsync(string driveId, string itemId, string ifMatch, CancellationToken ct)
    {
        UploadSession session = await OpenSessionAsync(driveId, itemId, ifMatch, ct);
        return session.Url is null
            ? new SessionProbe(session.Failure!.Outcome, session.Failure.Status, Cancelled: false)
            : new SessionProbe(null, 200, await TryCancelAsync(session.Url));
    }

    private sealed record UploadSession(Uri? Url, UploadResult? Failure);

    private async Task<UploadSession> OpenSessionAsync(string driveId, string itemId, string ifMatch, CancellationToken ct)
    {
        string token;
        try
        {
            token = await tokens.GetAccessTokenAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new UploadSession(null, new UploadResult(UploadOutcome.NotSent));
        }

        Uri uri = new(graph.BaseAddress!, $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}/createUploadSession");
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // The eTag is sent exactly as Graph gave it (it already holds its quotes): no parsing, no rebuilding.
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            request.Content = new ByteArrayContent(ReplaceBody) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

            Interlocked.Increment(ref requests);
            HttpResponseMessage response;
            try
            {
                response = await graph.SendAsync(request, ct);
            }
            catch (HttpRequestException)
            {
                return new UploadSession(null, new UploadResult(UploadOutcome.NotSent));
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return new UploadSession(null, new UploadResult(UploadOutcome.NotSent)); // the HttpClient timeout
            }

            using (response)
            {
                if (attempt == 1
                    && GraphThreadReader.IsThrottling(response.StatusCode)
                    && GraphThreadReader.RetryAfter(response) is { } wait
                    && wait <= GraphThreadReader.MaxRetryAfter)
                {
                    await delay(wait, ct);
                    continue;
                }

                int status = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    return new UploadSession(null, new UploadResult(UploadOutcome.PreconditionFailed, Status: status));
                }

                if (response.StatusCode == HttpStatusCode.Locked)
                {
                    return new UploadSession(null, new UploadResult(UploadOutcome.Locked, Status: status));
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    return new UploadSession(null, new UploadResult(UploadOutcome.Refused, Status: status));
                }

                Uri? url = response.IsSuccessStatusCode ? await UploadUrlOfAsync(response, ct) : null;
                return url is null
                    ? new UploadSession(null, new UploadResult(UploadOutcome.NotSent, Status: status))
                    : new UploadSession(url, null);
            }
        }
    }

    /// <summary>Step 2: the whole file in one range. Never retried: after a lost answer the file may already have changed.</summary>
    private async Task<UploadResult> PutAsync(Uri uploadUrl, byte[] content, CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Put, uploadUrl);
        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, content.Length - 1, content.Length);

        Interlocked.Increment(ref requests);
        try
        {
            using HttpResponseMessage response = await upload.SendAsync(request, ct);
            int status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            {
                string? etag = await ETagOfAsync(response, ct);
                return etag is null
                    ? new UploadResult(UploadOutcome.Uncertain, Status: status)
                    : new UploadResult(UploadOutcome.Replaced, etag, status);
            }

            // 423: SharePoint refused the bytes because the file is locked (P8c: open in Word for the web). A refusal,
            // so nothing was written: no need to read the file to find out.
            return response.StatusCode switch
            {
                HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => new UploadResult(UploadOutcome.PreconditionFailed, Status: status),
                HttpStatusCode.Locked => new UploadResult(UploadOutcome.Locked, Status: status),
                _ => new UploadResult(UploadOutcome.Uncertain, Status: status),
            };
        }
        catch (HttpRequestException)
        {
            return new UploadResult(UploadOutcome.Uncertain);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UploadResult(UploadOutcome.Uncertain); // the HttpClient timeout: the bytes may have arrived
        }
    }

    /// <summary>DELETE on the upload URL cancels the session (no token: the URL carries its own authorization).</summary>
    private async Task<bool> TryCancelAsync(Uri uploadUrl)
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            using HttpRequestMessage request = new(HttpMethod.Delete, uploadUrl);
            Interlocked.Increment(ref requests);
            using HttpResponseMessage response = await upload.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Only an absolute https upload URL is used: the bytes of the plan never go anywhere else.</summary>
    private static async Task<Uri?> UploadUrlOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using JsonDocument body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return body.RootElement.TryGetProperty("uploadUrl", out JsonElement value)
                   && value.ValueKind == JsonValueKind.String
                   && Uri.TryCreate(value.GetString(), UriKind.Absolute, out Uri? url)
                   && url.Scheme == Uri.UriSchemeHttps
                ? url
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or HttpRequestException)
        {
            return null;
        }
    }

    private static async Task<string?> ETagOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using JsonDocument body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return body.RootElement.TryGetProperty("eTag", out JsonElement etag) && etag.ValueKind == JsonValueKind.String && etag.GetString() is { Length: > 0 } value
                ? value
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or HttpRequestException)
        {
            return null;
        }
    }
}
