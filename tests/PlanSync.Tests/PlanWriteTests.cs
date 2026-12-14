using System.Net;
using System.Text;
using System.Text.Json;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;
using PlanSync.Modules.PlanDocument;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P8: the ONE write of the app, at the HTTP level, against a fake SharePoint that enforces If-Match like the real one.
/// What is proven here: the version guard is sent and honoured, the Graph token never reaches the upload URL, nothing is
/// ever uploaded twice, and a lost answer is settled by reading the file, not by guessing.
/// </summary>
public class PlanWriteTests
{
    private static readonly Uri UploadUrl = new("https://upload.example.test/session/synthetic?tempauth=synthetic");
    private static readonly Uri DownloadUrl = new("https://download.example.test/plan.docx?signature=synthetic");
    private static readonly PlanValueEdit[] Edits =
    [
        new("beta-launch", "November 3", "November 10"),
        new("pilot-regions", "3", "2"),
    ];

    public enum Upload
    {
        Accept,
        AnswerLostAfterSaving,
        AnswerLostBeforeSaving,
        ServerError,
        Conflict,
        SavedThenEditedByHand,
        Locked,
    }

    private sealed record Request(HttpMethod Method, Uri Uri, string? Authorization, string? IfMatch, string? ContentRange, byte[] Body);

    /// <summary>One Word file in SharePoint: its bytes, its version, and the upload session protocol.</summary>
    private sealed class FakeSharePoint : HttpMessageHandler
    {
        private readonly List<Request> requests = [];

        public byte[] Content { get; set; } = LaunchPlanDocxBuilder.CreateBytes();

        public int Version { get; set; } = 3;

        public string ETag => $"\"{{11111111-2222-3333-4444-555555555555}},{Version}\"";

        public HttpStatusCode? SessionStatus { get; set; }

        public Uri SessionUploadUrl { get; set; } = UploadUrl;

        public Upload UploadBehaviour { get; set; } = Upload.Accept;

        public bool VersionsForbidden { get; set; }

        public TimeSpan? ThrottleFirstSessionFor { get; set; }

        /// <summary>Runs when an upload arrives, before its bytes are saved: lets a test hold a write inside the window.</summary>
        public Func<Task>? BeforePut { get; set; }

        public IReadOnlyList<Request> Requests { get { lock (requests) { return [.. requests]; } } }

        public IEnumerable<Request> Sessions => Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal));

        public IEnumerable<Request> Uploads => Requests.Where(r => r.Method == HttpMethod.Put);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Request recorded = new(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("If-Match", out IEnumerable<string>? ifMatch) ? ifMatch.Single() : null,
                request.Content?.Headers.ContentRange?.ToString(),
                body);
            lock (requests)
            {
                requests.Add(recorded);
            }

            Uri uri = request.RequestUri!;
            if (uri.Host == DownloadUrl.Host)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Content) };
            }

            if (uri.Host == UploadUrl.Host)
            {
                if (request.Method == HttpMethod.Delete)
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                if (BeforePut is { } pause)
                {
                    await pause();
                }

                return Put(body);
            }

            if (uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
            {
                HttpResponseMessage redirect = new(HttpStatusCode.Found);
                redirect.Headers.Location = DownloadUrl;
                return redirect;
            }

            if (uri.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal))
            {
                return Session(recorded);
            }

            if (uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal))
            {
                return VersionsForbidden
                    ? FakeGraphHandler.Status(HttpStatusCode.Forbidden)
                    : FakeGraphHandler.Json(new { value = new[] { new { id = "1.0" }, new { id = $"{Version}.0" }, new { id = "2.0" } } });
            }

            return FakeGraphHandler.Json(new
            {
                id = ItemId,
                eTag = ETag,
                size = Content.Length,
                file = new { mimeType = GraphFileReader.WordMimeType },
                webUrl = "https://contoso.sharepoint.com/sites/launch/Shared%20Documents/Launch%20plan.docx",
            });
        }

        private HttpResponseMessage Session(Request request)
        {
            if (ThrottleFirstSessionFor is { } wait && Sessions.Count() == 1)
            {
                return FakeGraphHandler.Status(HttpStatusCode.TooManyRequests, wait);
            }

            if (SessionStatus is { } status)
            {
                return FakeGraphHandler.Status(status);
            }

            // Like SharePoint: the version named in If-Match must be the current one when the session opens.
            // Without If-Match there is no precondition at all: the session opens whatever the version.
            return request.IfMatch is null or "*" || request.IfMatch == ETag
                ? FakeGraphHandler.Json(new { uploadUrl = SessionUploadUrl.AbsoluteUri, expirationDateTime = Now.AddHours(1) })
                : FakeGraphHandler.Status(HttpStatusCode.PreconditionFailed);
        }

        private HttpResponseMessage Put(byte[] body)
        {
            switch (UploadBehaviour)
            {
                case Upload.ServerError:
                    return FakeGraphHandler.Status(HttpStatusCode.InternalServerError);
                case Upload.Conflict:
                    return FakeGraphHandler.Status(HttpStatusCode.Conflict);
                case Upload.Locked:
                    return FakeGraphHandler.Status(HttpStatusCode.Locked);
                case Upload.AnswerLostBeforeSaving:
                    throw new HttpRequestException("connection reset");
            }

            Content = body;
            Version++;
            switch (UploadBehaviour)
            {
                case Upload.AnswerLostAfterSaving:
                    throw new HttpRequestException("connection reset");
                case Upload.SavedThenEditedByHand:
                    Content = LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 12"), ("Pilot regions", "2")]);
                    Version++;
                    throw new HttpRequestException("connection reset");
            }

            HttpResponseMessage created = FakeGraphHandler.Json(new { id = ItemId, eTag = ETag });
            created.StatusCode = HttpStatusCode.Created;
            return created;
        }
    }

    private static (GraphPlanDocumentStore Store, GraphFileWriter Writer, List<TimeSpan> Waits) Store(FakeSharePoint sharePoint)
    {
        List<TimeSpan> waits = [];
        Func<TimeSpan, CancellationToken, Task> delay = (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        };
        HttpClient graph = new(sharePoint) { BaseAddress = GraphThreadReader.DefaultBaseAddress };
        GraphFileReader reader = new(graph, new FixedGraphToken(), delay);
        GraphFileWriter writer = new(graph, new HttpClient(sharePoint), new FixedGraphToken(), delay);
        return (new GraphPlanDocumentStore(reader, writer), writer, waits);
    }

    private static Task<DocumentWriteResult> WriteAsync(GraphPlanDocumentStore store, string expectedVersion, IReadOnlyList<PlanValueEdit>? edits = null)
        => store.ReplaceValuesAsync(Binding, expectedVersion, edits ?? Edits, CancellationToken.None);

    private static IEnumerable<string> ValuesOf(byte[] docx)
        => PlanTableReader.Read(docx, DriveId, ItemId, "v").Fields.Select(f => f.RawValue);

    // ---- The write ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_approved_write_opens_a_guarded_session_then_uploads_once_without_the_graph_token()
    {
        FakeSharePoint sharePoint = new();
        string proposalVersion = sharePoint.ETag;
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, proposalVersion);

        Assert.Equal((DocumentWriteOutcome.Written, sharePoint.ETag, "4.0"), (result.Outcome, result.NewVersionId, result.VersionLabel));
        Assert.Equal(["November 10", "2"], ValuesOf(sharePoint.Content));

        Request session = Assert.Single(sharePoint.Sessions);
        Assert.Equal((HttpMethod.Post, proposalVersion), (session.Method, session.IfMatch)); // the SERVICE checks the version
        Assert.StartsWith("Bearer ", session.Authorization, StringComparison.Ordinal);
        Assert.Equal("""{"item":{"@microsoft.graph.conflictBehavior":"replace"}}""", Encoding.UTF8.GetString(session.Body));

        Request upload = Assert.Single(sharePoint.Uploads);
        Assert.Equal(UploadUrl, upload.Uri);
        Assert.Null(upload.Authorization); // the upload URL carries its own authorization
        Assert.Equal($"bytes 0-{upload.Body.Length - 1}/{upload.Body.Length}", upload.ContentRange);
        Assert.DoesNotContain(sharePoint.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task The_reader_gives_the_link_people_open()
    {
        (GraphPlanDocumentStore store, _, _) = Store(new FakeSharePoint());

        PlanDocumentSnapshot plan = await store.ReadAsync(Binding, CancellationToken.None);

        Assert.Equal(new Uri("https://contoso.sharepoint.com/sites/launch/Shared%20Documents/Launch%20plan.docx"), plan.WebUrl);
    }

    [Fact]
    public async Task A_file_saved_since_the_proposal_is_never_uploaded()
    {
        FakeSharePoint sharePoint = new();
        string proposalVersion = sharePoint.ETag;
        sharePoint.Version++; // someone saved the file in Word
        (GraphPlanDocumentStore store, GraphFileWriter writer, _) = Store(sharePoint);

        DocumentWriteResult viaStore = await WriteAsync(store, proposalVersion);
        UploadResult viaService = await writer.ReplaceAsync(DriveId, ItemId, proposalVersion, [1, 2, 3], CancellationToken.None);

        Assert.Equal(DocumentWriteOutcome.VersionConflict, viaStore.Outcome); // seen by the store's own read: nothing sent
        Assert.Equal((UploadOutcome.PreconditionFailed, 412), (viaService.Outcome, viaService.Status)); // and refused by the service
        Assert.Empty(sharePoint.Uploads);
    }

    [Fact]
    public async Task Two_approvals_of_the_same_file_never_overwrite_each_other()
    {
        // Threads A and B each proposed a change against the same version, and both are approved at the same moment.
        // SharePoint checks If-Match when a session OPENS: B could open one while A's bytes are on their way, then erase A.
        FakeSharePoint sharePoint = new();
        string sameVersion = sharePoint.ETag;
        TaskCompletionSource aInsideTheWindow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource letAFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sharePoint.BeforePut = async () =>
        {
            if (aInsideTheWindow.TrySetResult())
            {
                await letAFinish.Task;
            }
        };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        Task<DocumentWriteResult> a = WriteAsync(store, sameVersion, [Edits[0]]);
        await aInsideTheWindow.Task; // A's session is open, its bytes are not saved yet
        Task<DocumentWriteResult> b = WriteAsync(store, sameVersion, [Edits[1]]);
        for (int i = 0; i < 50 && sharePoint.Sessions.Count() < 2; i++)
        {
            await Task.Delay(10); // B gets every chance to slip into the window
        }

        letAFinish.SetResult();

        Assert.Equal(DocumentWriteOutcome.Written, (await a).Outcome);
        Assert.Equal(DocumentWriteOutcome.VersionConflict, (await b).Outcome); // B read the file after A's write
        Assert.Single(sharePoint.Uploads);
        Assert.Equal(["November 10", "3"], ValuesOf(sharePoint.Content));
    }

    [Fact]
    public async Task A_cell_that_no_longer_holds_the_proposed_old_value_stops_the_write_before_any_session()
    {
        FakeSharePoint sharePoint = new();
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag, [new PlanValueEdit("beta-launch", "November 5", "November 10")]);

        Assert.Equal(DocumentWriteOutcome.CurrentValueMismatch, result.Outcome);
        Assert.Empty(sharePoint.Sessions);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)] // no write grant on this file
    [InlineData(HttpStatusCode.NotFound)]
    public async Task No_write_right_is_a_refusal(HttpStatusCode status)
    {
        FakeSharePoint sharePoint = new() { SessionStatus = status };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(DocumentWriteOutcome.Refused, result.Outcome);
        Assert.Empty(sharePoint.Uploads);
    }

    [Theory]
    [InlineData(true)] // checked out, or locked before the session opens
    [InlineData(false)] // P8c on the tenant: the session opened, then the bytes were refused while Word for the web had the file open
    public async Task A_locked_file_is_never_written_and_needs_no_reading_to_know_it(bool atSession)
    {
        FakeSharePoint sharePoint = atSession ? new() { SessionStatus = HttpStatusCode.Locked } : new() { UploadBehaviour = Upload.Locked };
        byte[] before = sharePoint.Content;
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(DocumentWriteOutcome.Locked, result.Outcome);
        Assert.Same(before, sharePoint.Content);
        Assert.Equal(atSession ? 0 : 1, sharePoint.Uploads.Count());
        Assert.Equal(1, sharePoint.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))); // no reconcile read
        Assert.Equal(atSession ? 0 : 1, sharePoint.Requests.Count(r => r.Method == HttpMethod.Delete)); // the session is deleted
    }

    [Fact]
    public async Task An_upload_url_that_is_not_https_is_never_used()
    {
        FakeSharePoint sharePoint = new() { SessionUploadUrl = new Uri("http://upload.example.test/session/synthetic") };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(DocumentWriteOutcome.NotWritten, result.Outcome);
        Assert.Empty(sharePoint.Uploads);
    }

    [Fact]
    public async Task Throttling_when_the_session_opens_is_waited_out_once()
    {
        FakeSharePoint sharePoint = new() { ThrottleFirstSessionFor = TimeSpan.FromSeconds(2) };
        (GraphPlanDocumentStore store, _, List<TimeSpan> waits) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(DocumentWriteOutcome.Written, result.Outcome);
        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Single(sharePoint.Uploads);
    }

    [Fact]
    public async Task Without_access_to_the_version_history_the_write_still_succeeds_without_a_label()
    {
        FakeSharePoint sharePoint = new() { VersionsForbidden = true };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal((DocumentWriteOutcome.Written, null), (result.Outcome, result.VersionLabel));
    }

    // ---- After the bytes were sent: read, never upload again ----------------------------------------

    [Theory]
    [InlineData(Upload.AnswerLostAfterSaving, DocumentWriteOutcome.Written)] // the file holds the approved values
    [InlineData(Upload.AnswerLostBeforeSaving, DocumentWriteOutcome.NotWritten)] // same version as before: provably unchanged
    [InlineData(Upload.ServerError, DocumentWriteOutcome.NotWritten)]
    [InlineData(Upload.SavedThenEditedByHand, DocumentWriteOutcome.Unknown)] // changed, but not (only) by us: a person checks
    public async Task A_lost_or_unexpected_answer_is_settled_by_reading_the_file(Upload behaviour, DocumentWriteOutcome expected)
    {
        FakeSharePoint sharePoint = new() { UploadBehaviour = behaviour };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(expected, result.Outcome);
        Assert.Single(sharePoint.Uploads); // never a second upload
    }

    [Fact]
    public async Task A_conflict_on_upload_means_nothing_was_written_and_the_session_is_deleted()
    {
        FakeSharePoint sharePoint = new() { UploadBehaviour = Upload.Conflict };
        (GraphPlanDocumentStore store, _, _) = Store(sharePoint);

        DocumentWriteResult result = await WriteAsync(store, sharePoint.ETag);

        Assert.Equal(DocumentWriteOutcome.VersionConflict, result.Outcome);
        Request delete = Assert.Single(sharePoint.Requests, r => r.Method == HttpMethod.Delete);
        Assert.Equal((UploadUrl, null), (delete.Uri, delete.Authorization));
    }

    [Fact]
    public async Task A_store_without_a_writer_never_writes()
    {
        FakeSharePoint sharePoint = new();
        HttpClient graph = new(sharePoint) { BaseAddress = GraphThreadReader.DefaultBaseAddress };

        DocumentWriteResult result = await new GraphPlanDocumentStore(new GraphFileReader(graph, new FixedGraphToken()))
            .ReplaceValuesAsync(Binding, sharePoint.ETag, Edits, CancellationToken.None);

        Assert.Equal(DocumentWriteOutcome.Refused, result.Outcome);
        Assert.Empty(sharePoint.Requests);
    }

    // ---- Small pieces ------------------------------------------------------------------------------

    [Fact]
    public void The_version_label_is_the_highest_major_minor_whatever_the_order()
    {
        using JsonDocument versions = JsonDocument.Parse("""{"value":[{"id":"9.0"},{"id":"10.0"},{"id":"current"},{"id":"10.1.2"},{"id":"2.5"}]}""");

        Assert.Equal("10.0", GraphFileReader.NewestVersionLabel(versions.RootElement));
    }

    [Theory]
    [InlineData("\"{11111111-2222-3333-4444-555555555555},7\"", "\"{11111111-2222-3333-4444-555555555555},6\"")]
    [InlineData("\"{11111111-2222-3333-4444-555555555555},1\"", "\"{11111111-2222-3333-4444-555555555555},1001\"")]
    [InlineData("W/\"something-else\"", "\"{00000000-0000-0000-0000-000000000000},1\"")]
    public void Write_check_builds_a_version_the_file_does_not_have(string current, string stale)
        => Assert.Equal(stale, WriteCheckCommand.StaleVersionOf(current));

    [Fact]
    public async Task A_write_given_up_before_sending_deletes_the_session_and_sends_no_byte()
    {
        FakeSharePoint sharePoint = new();
        (_, GraphFileWriter writer, _) = Store(sharePoint);

        UploadResult result = await writer.ReplaceAsync(
            DriveId, ItemId, sharePoint.ETag, [1, 2, 3], CancellationToken.None, beforeUpload: _ => Task.FromResult(false));

        Assert.Equal(UploadOutcome.NotSent, result.Outcome);
        Assert.Single(sharePoint.Sessions);
        Assert.Empty(sharePoint.Uploads);
        Assert.Single(sharePoint.Requests, r => r.Method == HttpMethod.Delete && r.Uri == UploadUrl);
    }

    [Fact]
    public async Task Write_check_race_uploads_only_after_a_save_is_seen_and_gives_up_without_one()
    {
        // The file's version as Graph reports it at each poll: unanswered once, unchanged, then a person's save.
        Queue<string?> answers = new(["v3", null, "v3", "v4"]);
        List<TimeSpan> waits = [];
        Task Delay(TimeSpan wait, CancellationToken _)
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }

        TimeSpan? seen = await WriteCheckCommand.WaitForAnotherVersionAsync(
            _ => Task.FromResult(answers.Dequeue()), "v3", TimeSpan.FromSeconds(60), Delay, CancellationToken.None);
        TimeSpan? never = await WriteCheckCommand.WaitForAnotherVersionAsync(
            _ => Task.FromResult<string?>("v3"), "v3", TimeSpan.FromSeconds(10), Delay, CancellationToken.None);

        Assert.Equal(4 * WriteCheckCommand.PollEvery, seen);
        Assert.Null(never);
        Assert.Equal(4 + 5, waits.Count); // 10 s limit / 2 s polls = 5 polls, then it gives up
    }

    [Theory]
    [InlineData(new string[0], "Session")]
    [InlineData(new[] { "--stale" }, "Stale")]
    [InlineData(new[] { "--item", "item-2" }, "OtherItem")]
    [InlineData(new[] { "--rewrite" }, "Rewrite")]
    [InlineData(new[] { "--race", "30" }, "Race")]
    [InlineData(new[] { "--race-self" }, "RaceSelf")]
    [InlineData(new[] { "--race", "0" }, null)]
    [InlineData(new[] { "--race", "500" }, null)]
    [InlineData(new[] { "--item" }, null)]
    [InlineData(new[] { "--write-everything" }, null)]
    public void Write_check_accepts_only_its_documented_modes(string[] args, string? mode)
        => Assert.Equal(mode, WriteCheckCommand.TryParse(args)?.Mode.ToString());
}
