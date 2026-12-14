using System.Collections.Immutable;
using System.Net;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Decisions;
using PlanSync.Modules.Graph;
using PlanSync.Modules.Progress;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.FakeGraphHandler;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P6 offline guarantees (guide phase table: "read access to the one file; text proposal on a mention.
/// Gate: exact current values; refusal on another file; nothing without a mention"):
///   - the plan is downloaded through Graph with the app's token, and that token never goes to the download URL;
///   - every refusal or surprise becomes a code (the flow abstains), never a partial or a stale read;
///   - a mention in the bound thread posts the CURRENT values of the bound file, in that thread, as text;
///   - no mention, another channel, an unreadable plan or no difference: nothing is read and/or nothing is posted;
///   - the pilot refuses to start while anything it needs is missing or something it must not do is switched on.
/// The live proof (real file grant, real thread) is a separate, approved step.
/// </summary>
public class PilotTests
{
    private static readonly Uri DownloadUrl = new("https://download.example.test/plan.docx?signature=synthetic");
    private const string Version = "\"{11111111-2222-3333-4444-555555555555},3\"";
    private const string ItemPath = $"/v1.0/drives/{DriveId}/items/{ItemId}";

    // ---- Downloading the file ----------------------------------------------------------------------

    [Fact]
    public async Task The_bound_file_is_read_in_four_requests_and_the_graph_token_never_reaches_the_download_url()
    {
        byte[] content = [1, 2, 3, 4];
        FakeGraphHandler graph = new(PlanFile(content));

        DownloadedFile file = await Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None);

        Assert.Equal(content, file.Content);
        Assert.Equal(Version, file.VersionId);
        Assert.Collection(
            graph.Requests,
            r => Assert.Equal((ItemPath, "Bearer token-123"), (r.Uri.AbsolutePath, r.Authorization)),
            r => Assert.Equal(($"{ItemPath}/content", "Bearer token-123"), (r.Uri.AbsolutePath, r.Authorization)),
            r => Assert.Equal((DownloadUrl, null), (r.Uri, r.Authorization)),
            r => Assert.Equal((ItemPath, "Bearer token-123"), (r.Uri.AbsolutePath, r.Authorization)));
    }

    [Fact]
    public async Task Content_served_directly_by_graph_is_read_as_well()
    {
        FakeGraphHandler graph = new(r => r.RequestUri!.AbsolutePath.EndsWith("/content", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) }
            : Json(WordItem()));

        DownloadedFile file = await Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None);

        Assert.Equal([9], file.Content);
        Assert.Equal(3, graph.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, PlanDocumentProblem.AccessDenied)]
    [InlineData(HttpStatusCode.Unauthorized, PlanDocumentProblem.AccessDenied)]
    [InlineData(HttpStatusCode.NotFound, PlanDocumentProblem.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError, PlanDocumentProblem.Unavailable)]
    public async Task A_refusal_from_graph_becomes_a_code_and_nothing_is_downloaded(HttpStatusCode status, PlanDocumentProblem expected)
    {
        FakeGraphHandler graph = new(_ => Status(status));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => Reader(graph).ReadAsync(DriveId, "another-item", CancellationToken.None));

        Assert.Equal(expected, error.Problem);
        Assert.Single(graph.Requests);
    }

    public static TheoryData<string> NotAPlan() => ["folder", "pdf", "too-big"];

    [Theory]
    [MemberData(nameof(NotAPlan))]
    public async Task A_folder_another_kind_of_file_or_a_file_too_big_is_refused_before_any_download(string kind)
    {
        object item = kind switch
        {
            "folder" => new { id = ItemId, eTag = Version, size = 0, folder = new { childCount = 2 } },
            "pdf" => WordItem(mime: "application/pdf"),
            _ => WordItem(size: GraphFileReader.MaxBytes + 1),
        };
        FakeGraphHandler graph = new(_ => Json(item));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None));

        Assert.Equal(PlanDocumentProblem.NotAPlanFile, error.Problem);
        Assert.Single(graph.Requests);
    }

    [Fact]
    public async Task A_download_bigger_than_announced_is_cut_and_refused()
    {
        byte[] huge = new byte[GraphFileReader.MaxBytes + 1];
        FakeGraphHandler graph = new(PlanFile(huge));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None));

        Assert.Equal(PlanDocumentProblem.NotAPlanFile, error.Problem);
    }

    [Fact]
    public async Task A_file_saved_during_the_download_is_not_used()
    {
        FakeGraphHandler graph = new(PlanFile([1], versionAfter: "\"{11111111-2222-3333-4444-555555555555},4\""));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None));

        Assert.Equal(PlanDocumentProblem.ChangedWhileReading, error.Problem);
    }

    [Fact]
    public async Task A_redirect_to_a_plain_http_url_is_not_followed()
    {
        FakeGraphHandler graph = new(r => r.RequestUri!.AbsolutePath.EndsWith("/content", StringComparison.Ordinal)
            ? Redirect(new Uri("http://download.example.test/plan.docx"))
            : Json(WordItem()));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => Reader(graph).ReadAsync(DriveId, ItemId, CancellationToken.None));

        Assert.Equal(PlanDocumentProblem.Unavailable, error.Problem);
        Assert.Equal(2, graph.Requests.Count);
    }

    [Fact]
    public async Task Without_a_token_nothing_is_requested()
    {
        FakeGraphHandler graph = new(PlanFile([1]));

        PlanDocumentException error = await Assert.ThrowsAsync<PlanDocumentException>(
            () => new GraphFileReader(graph.Client(), new NoGraphToken()).ReadAsync(DriveId, ItemId, CancellationToken.None));

        Assert.Equal(PlanDocumentProblem.Unavailable, error.Problem);
        Assert.Empty(graph.Requests);
    }

    [Fact]
    public async Task Throttling_is_waited_out_once_when_graph_asks_for_a_short_wait()
    {
        Func<HttpRequestMessage, HttpResponseMessage> file = PlanFile([1]);
        int calls = 0;
        FakeGraphHandler graph = new(r => ++calls == 1 ? Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(2)) : file(r));
        List<TimeSpan> waits = [];

        DownloadedFile result = await Reader(graph, waits).ReadAsync(DriveId, ItemId, CancellationToken.None);

        Assert.Equal([1], result.Content);
        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
    }

    // ---- The plan store ----------------------------------------------------------------------------

    [Fact]
    public async Task The_store_returns_the_exact_current_values_of_the_bound_file_and_its_version()
    {
        FakeGraphHandler graph = new(PlanFile(LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 5"), ("Pilot regions", "4")])));

        PlanDocumentSnapshot plan = await new GraphPlanDocumentStore(Reader(graph)).ReadAsync(Binding, CancellationToken.None);

        Assert.Equal((DriveId, ItemId, Version), (plan.DriveId, plan.ItemId, plan.VersionId));
        Assert.Equal([("Beta launch", "November 5"), ("Pilot regions", "4")], plan.Fields.Select(f => (f.Label, f.RawValue)));
    }

    // ---- The pilot, end to end (fake Graph, offline rules, recording transport) ---------------------

    [Fact]
    public async Task A_mention_posts_the_current_values_of_the_bound_file_in_the_same_thread()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 5"), ("Pilot regions", "4")]));
        pilot.SetThread(ThreadA);

        PilotAdmissionReport admitted = pilot.Runner.Admit(Incoming("A2", "A0", mention: true, senderObjectId: Sam));
        await pilot.Queue.DrainAsync();

        Assert.Equal(PilotAdmission.Started, admitted.Admission);
        SentReply reply = Assert.Single(pilot.Transport.Replies);
        Assert.Equal(Address("A0"), reply.Target);
        Assert.Equal(
            "I found two differences between this discussion and the launch plan.\n"
            + "Beta launch: November 5 → November 10\n"
            + "Pilot regions: 4 → 2\n"
            + ProposalText.ApproveUnavailable, // the pilot's default: writes are off, so Approve is shown disabled
            reply.Payload.Text);
        Assert.NotNull(reply.Payload.AdaptiveCardJson);

        PilotRun run = Assert.Single(pilot.Runs);
        Assert.Equal((FlowOutcome.Proposal, FlowReason.Proposed, 2, null), (run.Outcome, run.Reason, run.ChangeCount, run.Error));

        // Only the bound item was asked for (the download URL aside): the app cannot wander to another file.
        Assert.All(
            pilot.Graph.Requests.Where(r => r.Uri.Host == "graph.microsoft.com"),
            r => Assert.StartsWith(ItemPath, r.Uri.AbsolutePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_mention_nothing_is_read_and_nothing_is_posted()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes());
        pilot.SetThread(ThreadA);

        PilotAdmissionReport admitted = pilot.Runner.Admit(Incoming("A1", "A0", mention: false));
        await pilot.Queue.DrainAsync();

        Assert.Equal(PilotAdmission.NotTriggered, admitted.Admission);
        Assert.Equal((0, 0, 0), (pilot.Threads.ReadCount, pilot.Graph.Requests.Count, pilot.Transport.Replies.Count));
        Assert.Contains("notTriggered=1", pilot.Runner.Counters.Snapshot(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_progress_plan_is_built_in_the_turn_only_for_a_message_that_will_be_analysed()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes());
        pilot.SetThread(ThreadA);
        RecordingProgressPlan plan = new();
        int built = 0;
        IProgressPlan Build()
        {
            built++;
            return plan;
        }

        pilot.Runner.Admit(Incoming("A1", "A0", mention: false), Build);
        pilot.Runner.Admit(Incoming("A2", "A0", mention: true, channelId: "channel-other"), Build);
        Assert.Equal(0, built);

        pilot.Runner.Admit(Incoming("A2", "A0", mention: true, senderObjectId: Sam), Build);
        Assert.Equal(1, built); // in the turn, before the background run starts
        await pilot.Queue.DrainAsync();

        PilotRun run = Assert.Single(pilot.Runs);
        Assert.Equal((FlowOutcome.Proposal, ProgressOutcome.Completed), (run.Outcome, run.Progress));
        Assert.Equal("complete", plan.Operations[^1]);
        Assert.Empty(pilot.Transport.Replies);
    }

    [Fact]
    public async Task A_mention_in_another_channel_is_never_read()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes());

        PilotAdmissionReport admitted = pilot.Runner.Admit(Incoming("A2", "A0", mention: true, channelId: "channel-other"));
        await pilot.Queue.DrainAsync();

        Assert.Equal(PilotAdmission.OutOfScope, admitted.Admission);
        Assert.Equal((0, 0, 0), (pilot.Threads.ReadCount, pilot.Graph.Requests.Count, pilot.Transport.Replies.Count));
    }

    [Fact]
    public async Task When_the_plan_is_refused_the_pilot_abstains_and_posts_nothing()
    {
        await using Pilot pilot = new(_ => Status(HttpStatusCode.Forbidden));
        pilot.SetThread(ThreadA);

        pilot.Runner.Admit(Incoming("A2", "A0", mention: true, senderObjectId: Sam));
        await pilot.Queue.DrainAsync();

        PilotRun run = Assert.Single(pilot.Runs);
        Assert.Equal((FlowOutcome.Abstain, FlowReason.PlanNotReadable), (run.Outcome, run.Reason));
        Assert.Empty(pilot.Transport.Replies);
    }

    [Fact]
    public async Task A_mention_in_a_thread_without_difference_posts_nothing()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes());
        pilot.SetThread(
            Message("B0", "For this study only, the option is called SILEX.", 10, root: true),
            Message("B1", "What if we extended the pilot to five regions?", 8, author: Sam),
            Message("B2", "@PlanSync please check this thread against the launch plan.", 1, author: Sam));

        pilot.Runner.Admit(Incoming("B2", "B0", mention: true, senderObjectId: Sam));
        await pilot.Queue.DrainAsync();

        PilotRun run = Assert.Single(pilot.Runs);
        Assert.Equal((FlowOutcome.Silent, FlowReason.NoDifference), (run.Outcome, run.Reason));
        Assert.Empty(pilot.Transport.Replies);
    }

    [Fact]
    public async Task A_failed_post_is_reported_and_the_proposal_is_not_left_approvable()
    {
        await using Pilot pilot = new(LaunchPlanDocxBuilder.CreateBytes());
        pilot.SetThread(ThreadA);
        pilot.Transport.FailNextWith = new HttpRequestException("refused");

        pilot.Runner.Admit(Incoming("A2", "A0", mention: true, senderObjectId: Sam));
        await pilot.Queue.DrainAsync();

        PilotRun run = Assert.Single(pilot.Runs);
        Assert.Equal((null, nameof(HttpRequestException)), (run.Outcome, run.Error));
        Assert.Contains("run.Failed=1", run.Counters, StringComparison.Ordinal);
    }

    // ---- Pilot readiness ---------------------------------------------------------------------------

    [Fact]
    public void A_complete_mention_only_proposal_only_configuration_is_ready()
        => Assert.Empty(PilotSetup.Problems(ReadyOptions(), TenantId, modelKeyPresent: false));

    [Theory]
    [InlineData("no-item", "DriveId and ItemId")]
    [InlineData("other-tenant", "bot's tenant")]
    [InlineData("audience-not-confirmed", "PlanVisibleToChannelMembers")]
    [InlineData("passive", "mention-only")]
    [InlineData("no-mention-required", "mention-only")]
    [InlineData("writes", "WritesEnabled")]
    [InlineData("ux-smoke-test", "UxSmokeTestEnabled")]
    [InlineData("model-without-endpoint", "ProjectEndpoint")]
    [InlineData("model-without-deployment", "Deployment")]
    [InlineData("model-key-missing", "Foundry:ApiKey")]
    public void The_pilot_refuses_to_start_and_names_the_setting(string change, string expected)
    {
        PlanSyncOptions options = ReadyOptions();
        string tenant = TenantId;
        switch (change)
        {
            case "no-item": options.Binding.ItemId = null; break;
            case "other-tenant": tenant = "another-tenant"; break;
            case "audience-not-confirmed": options.Binding.PlanVisibleToChannelMembers = false; break;
            case "passive": options.PassiveProcessingEnabled = true; break;
            case "no-mention-required": options.RequireMention = false; break;
            case "writes": options.WritesEnabled = true; break;
            case "ux-smoke-test": options.UxSmokeTestEnabled = true; break;
            case "model-without-endpoint": options.LiveModelEnabled = true; options.Model.Deployment = "d"; break;
            case "model-without-deployment": options.LiveModelEnabled = true; options.Model.ProjectEndpoint = "https://example.test/"; break;
            case "model-key-missing":
                options.LiveModelEnabled = true;
                options.Model = new ModelOptions { ProjectEndpoint = "https://example.test/", Deployment = "d", Authentication = ModelAuthentication.ApiKey };
                break;
        }

        string problem = Assert.Single(PilotSetup.Problems(options, tenant, modelKeyPresent: false));
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, new string[0], "at least one approver")]
    [InlineData(true, new[] { "sam@contoso.example" }, "GUIDs")] // an email can change hands; an object ID cannot
    [InlineData(false, new[] { "Sam Rivera" }, "GUIDs")]
    public void Approvers_are_entra_object_ids_and_writing_needs_at_least_one(bool writes, string[] approvers, string expected)
    {
        PlanSyncOptions options = ReadyOptions();
        options.WritesEnabled = writes;
        options.Binding.ApproverObjectIds = approvers;

        Assert.Contains(expected, Assert.Single(PilotSetup.Problems(options, TenantId, modelKeyPresent: false)), StringComparison.Ordinal);
    }

    [Fact]
    public void Writes_with_a_named_approver_are_ready_and_the_ids_are_cleaned()
    {
        PlanSyncOptions options = ReadyOptions();
        options.WritesEnabled = true;
        options.Binding.ApproverObjectIds = [" 00000000-0000-0000-0000-0000000000a1 ", "00000000-0000-0000-0000-0000000000A1", ""];

        Assert.Empty(PilotSetup.Problems(options, TenantId, modelKeyPresent: false));
        Assert.Equal(["00000000-0000-0000-0000-0000000000a1"], options.Binding.ToPlanBinding()!.ApproverObjectIds.ToArray());
    }

    [Fact]
    public void The_api_key_path_uses_the_openai_compatible_endpoint_of_the_same_resource()
        => Assert.Equal(
            new Uri("https://resource.services.ai.azure.com/openai/v1/"),
            FoundryAgentFactory.OpenAIEndpoint(new Uri("https://resource.services.ai.azure.com/api/projects/project-1")));

    // ---- model-check -------------------------------------------------------------------------------

    [Fact]
    public async Task Model_check_expectations_match_the_pipeline_so_a_failure_live_points_at_the_model()
    {
        // The offline rules pass both cases: the request, the verification and the expectations agree with each other.
        foreach (ModelCheckCommand.CheckCase check in ModelCheckCommand.Cases)
        {
            ModelCheckCommand.CaseResult result = await ModelCheckCommand.RunCaseAsync(new RuleBasedExtractor(), check, CancellationToken.None);
            Assert.True(result.Passed, check.Name);
        }
    }

    [Fact]
    public async Task Model_check_fails_when_the_model_finds_nothing_or_cannot_be_reached()
    {
        ModelCheckCommand.CheckCase twoChanges = ModelCheckCommand.Cases[0];

        ModelCheckCommand.CaseResult silent = await ModelCheckCommand.RunCaseAsync(new FixedExtractor(null), twoChanges, CancellationToken.None);
        ModelCheckCommand.CaseResult broken = await ModelCheckCommand.RunCaseAsync(
            new FixedExtractor(new ExtractionFailedException("down", new TimeoutException())), twoChanges, CancellationToken.None);

        Assert.False(silent.Passed);
        Assert.Equal((false, nameof(TimeoutException)), (broken.Passed, broken.Error));
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    private static readonly ThreadMessage[] ThreadA =
    [
        Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
        Message("A1", "Agreed. Let's update the plan before the team sync.", 8, author: Sam),
        Message("A2", "@PlanSync please check this thread against the launch plan.", 1, author: Sam),
    ];

    private static PlanSyncOptions ReadyOptions() => new()
    {
        Binding = new PlanBindingOptions
        {
            TenantId = TenantId,
            TeamId = TeamId,
            ChannelId = ChannelId,
            DriveId = DriveId,
            ItemId = ItemId,
            PlanVisibleToChannelMembers = true,
        },
    };

    private static GraphFileReader Reader(FakeGraphHandler graph, List<TimeSpan>? waits = null)
        => new(graph.Client(), new FixedGraphToken(), (wait, _) =>
        {
            waits?.Add(wait);
            return Task.CompletedTask;
        });

    private static object WordItem(long size = 20_000, string mime = GraphFileReader.WordMimeType, string etag = Version)
        => new { id = ItemId, eTag = etag, size, file = new { mimeType = mime } };

    private static HttpResponseMessage Redirect(Uri location)
    {
        HttpResponseMessage response = new(HttpStatusCode.Found);
        response.Headers.Location = location;
        return response;
    }

    /// <summary>Graph serving one Word file: item metadata, a 302 to a download URL, the bytes, then the metadata again.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> PlanFile(byte[] content, string? versionAfter = null)
    {
        int metadataReads = 0;
        return request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == DownloadUrl.Host)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            }

            if (uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
            {
                return Redirect(DownloadUrl);
            }

            return Json(WordItem(etag: ++metadataReads > 1 && versionAfter is not null ? versionAfter : Version));
        };
    }

    /// <summary>The real pilot chain with a fake Graph behind the plan store, a fake thread and a recording transport.</summary>
    private sealed class Pilot : IAsyncDisposable
    {
        private readonly List<PilotRun> runs = [];

        public Pilot(byte[] planFile)
            : this(PlanFile(planFile))
        {
        }

        public Pilot(Func<HttpRequestMessage, HttpResponseMessage> graph)
        {
            Graph = new FakeGraphHandler(graph);
            PlanSyncOptions options = ReadyOptions();
            Runner = PilotSetup.CreateRunner(
                options,
                options.Binding.ToPlanBinding()!,
                Queue,
                Threads,
                new GraphPlanDocumentStore(Reader(Graph)),
                new RuleBasedExtractor(),
                Transport,
                new ManualTimeProvider(Now),
                run =>
                {
                    lock (runs)
                    {
                        runs.Add(run);
                    }
                }).Messages;
        }

        public FakeGraphHandler Graph { get; }

        public FakeThreadStore Threads { get; } = new();

        public RecordingReplyTransport Transport { get; } = new();

        public ThreadWorkQueue Queue { get; } = new(maxWaitingPerThread: 8);

        public ThreadDecisionRunner Runner { get; }

        public IReadOnlyList<PilotRun> Runs { get { lock (runs) { return [.. runs]; } } }

        public void SetThread(params ThreadMessage[] messages)
            => Threads.Set(Address(messages[0].Id).Key, messages);

        public ValueTask DisposeAsync() => Queue.DisposeAsync();
    }

    private sealed class FixedExtractor(Exception? failure) : IDecisionExtractor
    {
        public Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct)
            => failure is null
                ? Task.FromResult(new ExtractionResult(ImmutableArray<DecisionCandidate>.Empty, ModelUsage.None))
                : Task.FromException<ExtractionResult>(failure);
    }
}
