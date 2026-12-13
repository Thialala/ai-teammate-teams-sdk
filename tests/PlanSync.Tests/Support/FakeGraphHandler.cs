using System.Net;
using System.Text;
using System.Text.Json;
using PlanSync.Modules.Graph;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests.Support;

/// <summary>
/// Stands in for Microsoft Graph at the HTTP level, so the REAL <see cref="GraphThreadReader"/> is tested: URLs, headers,
/// paging, throttling and errors. Every request is recorded (URL and Authorization header) for the assertions.
/// </summary>
public sealed class FakeGraphHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    private readonly List<(Uri Uri, string? Authorization)> requests = [];

    public IReadOnlyList<(Uri Uri, string? Authorization)> Requests
    {
        get
        {
            lock (requests)
            {
                return [.. requests];
            }
        }
    }

    public HttpClient Client() => new(this) { BaseAddress = GraphThreadReader.DefaultBaseAddress };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (requests)
        {
            requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
        }

        return Task.FromResult(respond(request));
    }

    public static bool IsReplies(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/replies", StringComparison.Ordinal);

    public static HttpResponseMessage Json(object body)
        => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        HttpResponseMessage response = new(status) { Content = new StringContent("{\"error\":{\"code\":\"x\"}}", Encoding.UTF8, "application/json") };
        if (retryAfter is { } wait)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
        }

        return response;
    }

    /// <summary>One page of replies, with an optional link to the next page.</summary>
    public static HttpResponseMessage Page(IEnumerable<object> replies, string? nextLink = null)
    {
        Dictionary<string, object?> page = new() { ["value"] = replies.ToArray() };
        if (nextLink is not null)
        {
            page["@odata.nextLink"] = nextLink;
        }

        return Json(page);
    }

    /// <summary>A Graph chatMessage shaped like the documented ones. Every identifier is synthetic.</summary>
    public static object GraphMessage(
        string id,
        string html,
        int minutesAgo,
        string? userId = Alex,
        string userType = "aadUser",
        string tenant = TenantId,
        string messageType = "message",
        bool fromApplication = false,
        bool deleted = false)
    {
        string created = Now.AddMinutes(-minutesAgo).ToString("O");
        object? from = messageType != "message" ? null
            : fromApplication ? new { application = new { id = "app-other", displayName = "Some app" }, user = (object?)null }
            : new { application = (object?)null, user = new { id = userId, displayName = "Synthetic person", userIdentityType = userType, tenantId = tenant } };

        return new
        {
            id,
            etag = id,
            messageType,
            createdDateTime = created,
            lastModifiedDateTime = created,
            deletedDateTime = deleted ? Now.ToString("O") : null,
            from,
            body = new { contentType = "html", content = html },
        };
    }
}
