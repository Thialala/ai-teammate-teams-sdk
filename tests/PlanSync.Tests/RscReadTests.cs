using System.Net;
using System.Text.Json;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Core.Schema;
using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Modules.Graph;
using PlanSync.Modules.Teams;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.FakeGraphHandler;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P4 offline guarantees about the RSC path:
///   - an authenticated Activity becomes a thread address without reading text or parsing conversation.id;
///   - the allow-list drops every other channel, and every non-mention, before any Graph call;
///   - Graph is read root first, then replies page by page, within budget, and only ever with Graph's host;
///   - every failure becomes a content-free reason, and the visible answer holds counts, never content.
/// Nothing here contacts Teams or Graph: the live proof (consent, real reads, denials) is a separate, approved step.
/// </summary>
public class RscReadTests
{
    private const string BotId = "28:bot-app-id";
    private const string PilotChannel = "19:pilot@thread.tacv2";
    private const string RootId = "1700000000000";
    private const string ReplyId = "1700000000500";

    private static readonly ChannelScope AllowList = new(TenantId, TeamId, PilotChannel);
    private static readonly ThreadKey Thread = new(AppId, TenantId, TeamId, PilotChannel, RootId);

    // ---- Activity -> IncomingMessage ---------------------------------------------------------------

    /// <summary>A channel message shaped like the ones the Teams service sends. Every identifier is synthetic.</summary>
    private static MessageActivity Activity(
        string id = RootId,
        string? replyChainId = RootId,
        string? aadGroupId = TeamId,
        string? channelType = null,
        string conversationType = "channel",
        string fromId = "29:user",
        string? fromObjectId = Alex,
        string? userRole = null,
        string? fromTenant = null,
        bool mention = true)
    {
        object?[] entities = mention
            ? [new { type = "mention", text = "<at>PlanSync Ignite</at>", mentioned = new { id = BotId, name = "PlanSync Ignite" } }]
            : [];

        string json = JsonSerializer.Serialize(new
        {
            type = "message",
            id,
            channelId = "msteams",
            serviceUrl = "https://smba.example.test/emea/",
            from = new { id = fromId, aadObjectId = fromObjectId, name = "Synthetic", userRole, tenantId = fromTenant },
            recipient = new { id = BotId, name = "PlanSync Ignite" },
            conversation = new { id = $"{PilotChannel};messageid={replyChainId}", conversationType, tenantId = TenantId },
            text = "<at>PlanSync Ignite</at> words nobody should log",
            entities,
            channelData = new
            {
                tenant = new { id = TenantId },
                team = new { id = "19:team@thread.tacv2", aadGroupId },
                channel = new { id = PilotChannel, type = channelType },
                replyChain = replyChainId is null ? null : new { id = replyChainId },
            },
        });

        return MessageActivity.FromActivity(CoreActivity.FromJsonString(json));
    }

    private static InboundRejection? Rejection(MessageActivity activity) => InboundMessageReader.Read(activity, AppId).Rejection;

    [Fact]
    public void A_top_level_mention_becomes_a_message_whose_thread_root_is_itself()
    {
        InboundRead read = InboundMessageReader.Read(Activity(), AppId);

        Assert.Null(read.Rejection);
        IncomingMessage message = read.Message!;
        Assert.Equal(Thread, message.Thread.Key);
        Assert.Equal(RootId, message.MessageId);
        Assert.Equal(new Uri("https://smba.example.test/emea/"), message.Thread.ServiceUrl);
        Assert.Equal(ConversationKind.StandardChannel, message.Conversation);
        Assert.Equal(SenderKind.InternalMember, message.Sender);
        Assert.Equal(Alex, message.SenderObjectId);
        Assert.True(message.MentionsThisAgent);
    }

    [Fact]
    public void A_reply_inside_a_thread_keeps_the_root_of_that_thread()
    {
        IncomingMessage message = InboundMessageReader.Read(Activity(id: ReplyId, replyChainId: RootId), AppId).Message!;

        Assert.Equal(ReplyId, message.MessageId);
        Assert.Equal(RootId, message.Thread.RootMessageId);
    }

    [Fact]
    public void An_activity_without_trusted_thread_data_is_rejected()
    {
        Assert.Equal(InboundRejection.NoActivityId, Rejection(Activity(id: "")));
        Assert.Equal(InboundRejection.NotAChannel, Rejection(Activity(conversationType: "personal")));
        Assert.Equal(InboundRejection.NoTeam, Rejection(Activity(aadGroupId: null)));
        Assert.Equal(InboundRejection.NoThreadRoot, Rejection(Activity(replyChainId: null)));
    }

    [Theory]
    [InlineData("28:another-bot", null, null, null, SenderKind.Bot)]
    [InlineData("29:user", "oid-guest", "guest", null, SenderKind.Guest)]
    [InlineData("29:user", "oid-x", null, "tenant-2", SenderKind.External)]
    [InlineData("29:user", null, null, null, SenderKind.External)]
    [InlineData("29:user", Alex, "user", TenantId, SenderKind.InternalMember)]
    public void The_sender_kind_comes_from_trusted_fields_only(string fromId, string? objectId, string? role, string? tenant, SenderKind expected)
    {
        MessageActivity activity = Activity(fromId: fromId, fromObjectId: objectId, userRole: role, fromTenant: tenant);

        Assert.Equal(expected, InboundMessageReader.Read(activity, AppId).Message!.Sender);
    }

    [Theory]
    [InlineData("private", ConversationKind.PrivateChannel)]
    [InlineData("shared", ConversationKind.SharedChannel)]
    [InlineData("standard", ConversationKind.StandardChannel)]
    public void Private_and_shared_channels_are_recognised(string type, ConversationKind expected)
        => Assert.Equal(expected, InboundMessageReader.Read(Activity(channelType: type), AppId).Message!.Conversation);

    [Fact]
    public void Only_a_mention_entity_of_this_app_is_a_mention()
        => Assert.False(InboundMessageReader.Read(Activity(mention: false), AppId).Message!.MentionsThisAgent);

    // ---- Reading a thread through Graph ------------------------------------------------------------

    private static GraphThreadReader Reader(FakeGraphHandler graph, IGraphTokenSource? tokens = null, int maxPages = 3, List<TimeSpan>? waits = null)
        => new(
            graph.Client(),
            tokens ?? new FixedGraphToken(),
            new ThreadWindowOptions { MaxPages = maxPages },
            (wait, _) =>
            {
                waits?.Add(wait);
                return Task.CompletedTask;
            });

    private static FakeGraphHandler RootAndReplies(params object[] replies)
        => new(r => IsReplies(r) ? Page(replies) : Json(GraphMessage(RootId, "<p>Root</p>", 10)));

    private const string RootUrl = "https://graph.microsoft.com/v1.0/teams/team-1/channels/19%3Apilot%40thread.tacv2/messages/1700000000000";

    [Fact]
    public async Task A_thread_is_read_root_first_then_its_replies_with_the_apps_token()
    {
        FakeGraphHandler graph = RootAndReplies(GraphMessage(ReplyId, "<p>Reply</p>", 5));
        GraphThreadReader reader = Reader(graph);

        ThreadWindow window = await reader.ReadAsync(Thread, CancellationToken.None);

        Assert.True(window.IsComplete);
        Assert.Null(window.Issue);
        Assert.Equal([RootId, ReplyId], window.Messages.Select(m => m.Id).ToArray());
        Assert.Equal([true, false], window.Messages.Select(m => m.IsRoot).ToArray());

        Assert.Equal(2, reader.RequestCount);
        Assert.Equal(RootUrl, graph.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(RootUrl + "/replies?$top=50", graph.Requests[1].Uri.AbsoluteUri);
        Assert.All(graph.Requests, r => Assert.Equal("Bearer token-123", r.Authorization));
        Assert.DoesNotContain(graph.Requests, r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)); // never lists the channel
    }

    [Fact]
    public async Task Replies_are_followed_page_by_page_and_the_page_budget_is_respected()
    {
        const string secondPage = RootUrl + "/replies?$skiptoken=page2";
        FakeGraphHandler graph = new(r => !IsReplies(r) ? Json(GraphMessage(RootId, "Root", 10))
            : r.RequestUri!.Query.Contains("skiptoken", StringComparison.Ordinal) ? Page([GraphMessage("r2", "Two", 4)])
            : Page([GraphMessage("r1", "One", 5)], nextLink: secondPage));

        ThreadWindow complete = await Reader(graph, maxPages: 2).ReadAsync(Thread, CancellationToken.None);
        ThreadWindow cut = await Reader(graph, maxPages: 1).ReadAsync(Thread, CancellationToken.None);

        Assert.True(complete.IsComplete);
        Assert.Equal(3, complete.Messages.Length);
        Assert.False(cut.IsComplete);
        Assert.Equal(ThreadReadIssue.PageBudgetExhausted, cut.Issue);
    }

    [Fact]
    public async Task The_token_is_never_sent_to_a_host_other_than_graph()
    {
        FakeGraphHandler graph = new(r => !IsReplies(r) ? Json(GraphMessage(RootId, "Root", 10))
            : Page([GraphMessage("r1", "One", 5)], nextLink: "https://elsewhere.example.test/v1.0/replies?page=2"));

        ThreadWindow window = await Reader(graph).ReadAsync(Thread, CancellationToken.None);

        Assert.Equal(ThreadReadIssue.Unexpected, window.Issue);
        Assert.All(graph.Requests, r => Assert.Equal("graph.microsoft.com", r.Uri.Host));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ThreadReadIssue.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, ThreadReadIssue.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, ThreadReadIssue.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, ThreadReadIssue.Unexpected)]
    public async Task A_refused_root_stops_the_read_with_a_content_free_reason(HttpStatusCode status, ThreadReadIssue expected)
    {
        FakeGraphHandler graph = new(_ => Status(status));

        ThreadWindow window = await Reader(graph).ReadAsync(Thread, CancellationToken.None);

        Assert.False(window.IsComplete);
        Assert.Equal(expected, window.Issue);
        Assert.Empty(window.Messages);
        Assert.Single(graph.Requests); // the replies are not even asked for
    }

    [Fact]
    public async Task Root_and_replies_are_reported_separately()
    {
        FakeGraphHandler graph = new(r => IsReplies(r) ? Status(HttpStatusCode.Forbidden) : Json(GraphMessage(RootId, "Root", 10)));

        ThreadWindow window = await Reader(graph).ReadAsync(Thread, CancellationToken.None);

        Assert.Equal(ThreadReadIssue.Forbidden, window.Issue);
        Assert.Equal([RootId], window.Messages.Select(m => m.Id).ToArray()); // root read, replies refused
    }

    [Fact]
    public async Task A_short_retry_after_is_honoured_once()
    {
        int rootCalls = 0;
        FakeGraphHandler graph = new(r => IsReplies(r) ? Page([])
            : Interlocked.Increment(ref rootCalls) == 1 ? Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(2))
            : Json(GraphMessage(RootId, "Root", 10)));
        List<TimeSpan> waits = [];

        ThreadWindow window = await Reader(graph, waits: waits).ReadAsync(Thread, CancellationToken.None);

        Assert.True(window.IsComplete);
        Assert.Equal([TimeSpan.FromSeconds(2)], waits.ToArray());
        Assert.Equal(3, graph.Requests.Count);
    }

    [Fact]
    public async Task A_long_or_repeated_throttling_makes_the_read_give_up()
    {
        List<TimeSpan> waits = [];
        FakeGraphHandler longWait = new(_ => Status(HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(1)));
        FakeGraphHandler repeated = new(_ => Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(1)));

        ThreadWindow gaveUp = await Reader(longWait, waits: waits).ReadAsync(Thread, CancellationToken.None);
        Assert.Equal(ThreadReadIssue.Throttled, gaveUp.Issue);
        Assert.Empty(waits); // a one-minute wait is not acceptable: the analysis abstains instead

        ThreadWindow stillThrottled = await Reader(repeated, waits: waits).ReadAsync(Thread, CancellationToken.None);
        Assert.Equal(ThreadReadIssue.Throttled, stillThrottled.Issue);
        Assert.Single(waits);
        Assert.Equal(2, repeated.Requests.Count);
    }

    [Fact]
    public async Task Without_a_token_nothing_is_sent()
    {
        FakeGraphHandler graph = new(_ => throw new InvalidOperationException("Graph must not be called."));

        ThreadWindow window = await Reader(graph, tokens: new NoGraphToken()).ReadAsync(Thread, CancellationToken.None);

        Assert.Equal(ThreadReadIssue.NoToken, window.Issue);
        Assert.Empty(graph.Requests);
    }

    [Fact]
    public async Task A_malformed_answer_is_not_trusted()
    {
        FakeGraphHandler notJson = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") });
        FakeGraphHandler noId = new(_ => Json(new { createdDateTime = Now.ToString("O") }));

        Assert.Equal(ThreadReadIssue.Unexpected, (await Reader(notJson).ReadAsync(Thread, CancellationToken.None)).Issue);
        Assert.Equal(ThreadReadIssue.Unexpected, (await Reader(noId).ReadAsync(Thread, CancellationToken.None)).Issue);
    }

    // ---- Graph message -> ThreadMessage ------------------------------------------------------------

    private static ThreadMessage Map(object graphMessage, bool isRoot = false)
        => GraphMessageMapper.ToThreadMessage(JsonSerializer.SerializeToElement(graphMessage), isRoot, TenantId);

    [Fact]
    public void Html_becomes_plain_words()
        => Assert.Equal(
            "PlanSync Ignite move the beta to November 10 & keep 3 regions\nThanks",
            GraphMessageMapper.HtmlToText(
                "<p><at id=\"0\">PlanSync Ignite</at>&nbsp;move the beta to <b>November 10</b> &amp; keep 3 regions</p><p>Thanks</p>"));

    [Theory]
    [InlineData("aadUser", TenantId, false, "message", SenderKind.InternalMember)]
    [InlineData("aadUser", "tenant-2", false, "message", SenderKind.External)]
    [InlineData("federatedUser", TenantId, false, "message", SenderKind.External)]
    [InlineData("anonymousGuest", TenantId, false, "message", SenderKind.Guest)]
    [InlineData("aadUser", TenantId, true, "message", SenderKind.Bot)]
    [InlineData("aadUser", TenantId, false, "systemEventMessage", SenderKind.System)]
    public void Only_a_person_of_the_channels_tenant_is_an_internal_member(
        string userType, string tenant, bool fromApplication, string messageType, SenderKind expected)
    {
        object message = GraphMessage("m1", "x", 1, userType: userType, tenant: tenant, fromApplication: fromApplication, messageType: messageType);

        Assert.Equal(expected, Map(message).Sender);
    }

    [Fact]
    public void A_deleted_message_keeps_no_text_and_an_edit_changes_the_revision()
    {
        ThreadMessage deleted = Map(GraphMessage("m1", "<p>gone</p>", 3, deleted: true));
        ThreadMessage original = Map(Revisioned("1", "2025-11-01T11:00:00Z", lastEdited: null, "<p>Beta on November 10.</p>"));
        ThreadMessage edited = Map(Revisioned("2", "2025-11-01T11:05:00Z", lastEdited: "2025-11-01T11:05:00Z", "<p>Beta on November 12.</p>"));
        ThreadMessage editedWithoutFlag = Map(Revisioned("2", "2025-11-01T11:05:00Z", lastEdited: null, "<p>Beta on November 12.</p>"));

        Assert.True(deleted.IsDeleted);
        Assert.Equal(string.Empty, deleted.Text);
        Assert.NotEqual(original.Revision, edited.Revision);
        Assert.NotEqual(original.Revision, editedWithoutFlag.Revision); // the words changed: that is enough
        Assert.Equal(new DateTimeOffset(2025, 11, 1, 11, 0, 0, TimeSpan.Zero), original.CreatedAt);
    }

    [Fact]
    public void A_reaction_or_a_progress_plan_attached_by_teams_is_not_an_edit()
    {
        // Seen on the tenant in P7: when Teams attaches the progress plan to the mention, the etag and lastModifiedDateTime of
        // that message change, its text and lastEditedDateTime do not. Graph does the same for a reaction.
        ThreadMessage before = Map(Revisioned("1", "2025-11-01T11:00:00Z", lastEdited: null, "<p>Beta on November 10.</p>"));
        ThreadMessage after = Map(Revisioned("7", "2025-11-01T11:00:09Z", lastEdited: null, "<p>Beta on November 10.</p>"));

        Assert.Equal(before.Revision, after.Revision);
    }

    private static object Revisioned(string etag, string lastModified, string? lastEdited, string html) => new
    {
        id = "m2",
        etag,
        messageType = "message",
        createdDateTime = "2025-11-01T11:00:00Z",
        lastModifiedDateTime = lastModified,
        lastEditedDateTime = lastEdited,
        body = new { contentType = "html", content = html },
    };

    // ---- The P4 check: allow-list first, mention-only, counts only ---------------------------------

    private static IncomingMessage Delivered(string channel = PilotChannel, bool mention = true, string messageId = ReplyId)
        => new(new ThreadAddress(AppId, TenantId, TeamId, channel, RootId, ServiceUrl), messageId,
            ConversationKind.StandardChannel, SenderKind.InternalMember, Alex, mention);

    private static ThreadReadCheck Check(IThreadReader reader) => new(AllowList, new ThreadWindowOptions(), reader, new ManualTimeProvider(Now));

    [Fact]
    public async Task Another_channel_of_the_team_is_dropped_before_any_graph_call()
    {
        FakeThreadStore threads = new();
        ThreadReadCheck check = Check(threads);

        ReadCheckReport report = await check.HandleAsync(Delivered(channel: "19:other@thread.tacv2"), CancellationToken.None);

        Assert.Equal((ReadCheckOutcome.OutOfScope, ScopeVerdict.WrongChannel), (report.Outcome, report.Scope));
        Assert.Null(report.ReplyText);
        Assert.Equal(0, threads.ReadCount);
        Assert.Equal(1, check.Counters["outOfScope.WrongChannel"]);
    }

    [Fact]
    public async Task A_message_without_a_mention_is_only_counted()
    {
        FakeThreadStore threads = new();
        ThreadReadCheck check = Check(threads);

        ReadCheckReport first = await check.HandleAsync(Delivered(mention: false), CancellationToken.None);
        await check.HandleAsync(Delivered(mention: false, messageId: "1700000000600"), CancellationToken.None);

        Assert.Equal(ReadCheckOutcome.PassiveCounted, first.Outcome);
        Assert.Null(first.ReplyText);
        Assert.Equal(0, threads.ReadCount);
        Assert.Equal("passive=2", check.Counters.Snapshot());
    }

    [Fact]
    public async Task A_mention_reads_the_thread_and_answers_with_counts_only()
    {
        FakeThreadStore threads = new();
        threads.Set(Thread,
        [
            Message(RootId, "secret root words", 10, root: true),
            Message(ReplyId, "secret reply words", 5),
            Message("bot-1", "secret bot words", 4, author: null, sender: SenderKind.Bot),
        ]);

        ReadCheckReport report = await Check(threads).HandleAsync(Delivered(), CancellationToken.None);

        Assert.Equal(ReadCheckOutcome.ThreadRead, report.Outcome);
        Assert.Equal((3, 2), (report.MessagesRead, report.MessagesUsable)); // the bot's message is never usable
        Assert.Equal(
            "PlanSync can read this thread through Microsoft Graph: 3 message(s) read, 2 usable. Nothing was analysed or stored.",
            report.ReplyText);
        Assert.Equal(1, threads.ReadCount);
    }

    [Fact]
    public async Task A_refused_read_is_reported_without_content()
    {
        FakeGraphHandler graph = new(_ => Status(HttpStatusCode.Forbidden));

        ReadCheckReport report = await Check(Reader(graph)).HandleAsync(Delivered(), CancellationToken.None);

        Assert.Equal((ReadCheckOutcome.ThreadUnusable, ThreadReadIssue.Forbidden), (report.Outcome, report.ReadIssue));
        Assert.Equal("PlanSync could not use this thread (Forbidden). Nothing was analysed or stored.", report.ReplyText);
    }

    [Fact]
    public async Task From_a_real_activity_to_graph_the_teams_and_graph_ids_line_up()
    {
        // The Activity carries the Graph team GUID, the channel ID and the root ID; Graph is asked for exactly those.
        FakeGraphHandler graph = RootAndReplies(GraphMessage(ReplyId, "<p>Reply</p>", 5));
        IncomingMessage message = InboundMessageReader.Read(Activity(id: ReplyId, replyChainId: RootId), AppId).Message!;

        ReadCheckReport report = await Check(Reader(graph)).HandleAsync(message, CancellationToken.None);

        Assert.Equal(ReadCheckOutcome.ThreadRead, report.Outcome);
        Assert.Equal((2, 2), (report.MessagesRead, report.MessagesUsable));
        Assert.Equal(RootUrl, graph.Requests[0].Uri.AbsoluteUri);
    }

    // ---- Configuration -----------------------------------------------------------------------------

    [Fact]
    public void The_allow_list_exists_only_when_tenant_team_and_channel_are_all_set()
    {
        Assert.Null(new PlanBindingOptions().ToChannelScope());
        Assert.Null(new PlanBindingOptions { TenantId = TenantId, TeamId = TeamId, ChannelId = " " }.ToChannelScope());
        Assert.Equal(AllowList, new PlanBindingOptions { TenantId = TenantId, TeamId = TeamId, ChannelId = PilotChannel }.ToChannelScope());
    }

    [Theory]
    [InlineData("--team t --channel c --root r", true)]
    [InlineData("--team t --channel c", false)]
    [InlineData("--team t --channel c --root", false)]
    public void Graph_check_needs_a_team_a_channel_and_a_root(string commandLine, bool valid)
        => Assert.Equal(valid, GraphReadCheckCommand.TryParse(commandLine.Split(' '), out _, out _, out _));
}
