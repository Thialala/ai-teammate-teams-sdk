using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Graph;

/// <summary>The bytes of a file and the version they belong to.</summary>
/// <param name="VersionId">The item's eTag, identical before and after the download.</param>
/// <param name="WebUrl">Where people open the file (only an absolute https URL is kept).</param>
public sealed record DownloadedFile(byte[] Content, string VersionId, Uri? WebUrl = null);

/// <summary>
/// Downloads ONE file through Microsoft Graph with the app's own token (P6: a read grant on that single file).
/// <code>
///   1. GET drives/{drive}/items/{item}?$select=id,eTag,size,file,webUrl   a Word file? small enough? which version?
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
        Uri? webUrl;
        using (JsonDocument item = await GetJsonAsync($"{itemPath}?$select=id,eTag,size,file,webUrl", token, ct))
        {
            version = CheckIsPlanFile(item.RootElement);
            webUrl = WebUrlOf(item.RootElement);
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

        return new DownloadedFile(content, version, webUrl);
    }

    /// <summary>
    /// The file's current version (eTag) without downloading it, for <c>write-check --race</c>.
    /// Null when Graph does not answer usefully this time. Never throws (except on cancellation).
    /// </summary>
    public async Task<string?> TryReadVersionIdAsync(string driveId, string itemId, CancellationToken ct)
    {
        try
        {
            string token = await tokens.GetAccessTokenAsync(ct);
            string path = $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}?$select=eTag";
            using JsonDocument item = await GetJsonAsync(path, token, ct);
            return ETagOf(item.RootElement);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Best effort (P8): the label of the newest version ("3.0"), as people see it in the file's version history.
    /// Null when the app may not list the versions, or the answer is not a plain "major.minor" label. Never throws.
    /// </summary>
    public async Task<string?> TryReadVersionLabelAsync(string driveId, string itemId, CancellationToken ct)
    {
        try
        {
            string token = await tokens.GetAccessTokenAsync(ct);
            string path = $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}/versions?$select=id";
            using JsonDocument versions = await GetJsonAsync(path, token, ct);
            return NewestVersionLabel(versions.RootElement);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The highest "major.minor" ID of a versions list (the order of the list is not relied on).</summary>
    internal static string? NewestVersionLabel(JsonElement versions)
    {
        if (!versions.TryGetProperty("value", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        (int Major, int Minor, string Label)? newest = null;
        foreach (JsonElement version in list.EnumerateArray())
        {
            string? id = version.TryGetProperty("id", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (id is null || !TryParseLabel(id, out int major, out int minor))
            {
                continue;
            }

            if (newest is null || (major, minor).CompareTo((newest.Value.Major, newest.Value.Minor)) > 0)
            {
                newest = (major, minor, id);
            }
        }

        return newest?.Label;
    }

    /// <summary>"3.0" → (3, 0). Anything else (letters, more parts, huge numbers) is not a version label.</summary>
    private static bool TryParseLabel(string id, out int major, out int minor)
    {
        major = minor = 0;
        string[] parts = id.Split('.');
        return parts.Length == 2
               && parts.All(p => p.Length is > 0 and <= 6 && p.All(char.IsAsciiDigit))
               && int.TryParse(parts[0], out major)
               && int.TryParse(parts[1], out minor);
    }

    /// <summary>The link shown to people. Missing or not https: no link (never an error).</summary>
    private static Uri? WebUrlOf(JsonElement item)
        => item.TryGetProperty("webUrl", out JsonElement value)
           && value.ValueKind == JsonValueKind.String
           && Uri.TryCreate(value.GetString(), UriKind.Absolute, out Uri? url)
           && url.Scheme == Uri.UriSchemeHttps
            ? url
            : null;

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
