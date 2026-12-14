using System.Text.Json;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Schema;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Teams;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P8: a click on a card, from the Teams invoke to the background work. The click is answered at once and privately;
/// the slow part runs in the thread's queue; nothing in the card decides who clicked, where, or what is written.
/// </summary>
public class CardActionTests
{
    private static readonly ThreadKey ThreadAKey = Address("A0").Key;

    // ---- CardActionRunner: the answer in the turn, the work in the background ----------------------

    private sealed class Runner : IAsyncDisposable
    {
        private readonly List<CardRun> runs = [];

        private Runner(FlowHarness harness, ThreadWorkQueue queue)
        {
            Harness = harness;
            Queue = queue;
            Cards = new CardActionRunner(harness.Binding, queue, harness.Approvals, harness.Reviews, harness.Clock, run =>
            {
                lock (runs)
                {
                    runs.Add(run);
                }
            });
        }

        public FlowHarness Harness { get; }

        public ThreadWorkQueue Queue { get; }

        public CardActionRunner Cards { get; }

        public ChangeProposal Proposal { get; private set; } = null!;

        public IReadOnlyList<CardRun> Runs { get { lock (runs) { return [.. runs]; } } }

        public static async Task<Runner> WithProposalAsync(bool writesEnabled = true)
        {
            FlowHarness harness = FlowHarness.Create(passive: true, writesEnabled);
            harness.Threads.Set(ThreadAKey,
            [
                Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
                Message("A1", "Agreed. Let's update the plan before the team sync.", 5, author: Sam),
            ]);
            Runner runner = new(harness, new ThreadWorkQueue(maxWaitingPerThread: 8));
            runner.Proposal = (await harness.HandleAsync(Incoming("A1", "A0", senderObjectId: Sam))).Proposal!;
            return runner;
        }

        public CardActionAnswer Click(CardVerb verb, string? by = Approver, string channelId = ChannelId)
        {
            CardClick click = FlowHarness.ClickOn(Proposal, by) with { Thread = Proposal.Thread.Key with { ChannelId = channelId } };
            return Cards.Handle(new CardAction(verb, click));
        }

        public ValueTask DisposeAsync() => Queue.DisposeAsync();
    }

    [Fact]
    public async Task An_approver_is_answered_at_once_and_the_write_happens_in_the_background()
    {
        await using Runner runner = await Runner.WithProposalAsync();

        CardActionAnswer answer = runner.Click(CardVerb.Approve);
        await runner.Queue.DrainAsync();

        Assert.Equal((ProposalText.ApprovalReceived, "Claimed"), (answer.Message, answer.Code));
        Assert.Equal(1, runner.Harness.Documents.WriteCount);
        CardRun run = Assert.Single(runner.Runs);
        Assert.Equal((CardVerb.Approve, nameof(ApprovalOutcome.Written), null), (run.Verb, run.Outcome, run.Error));

        // The log names the approver by a pseudonymous tag, never by the object ID.
        Assert.Equal(ThreadTags.OfPerson(Approver), run.ActorTag);
        Assert.DoesNotContain(Approver, run.ActorTag!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Approver, run.Counters, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(Other, true, "Only the plan's approvers can approve these updates.", "Refused.NotAnApprover")]
    [InlineData(Approver, false, ProposalText.ApproveUnavailable, "WritesDisabled")]
    public async Task A_click_that_may_not_write_is_answered_privately_and_nothing_runs(string by, bool writesEnabled, string message, string code)
    {
        await using Runner runner = await Runner.WithProposalAsync(writesEnabled);
        int repliesBefore = runner.Harness.Transport.Replies.Count;

        CardActionAnswer answer = runner.Click(CardVerb.Approve, by);
        await runner.Queue.DrainAsync();

        Assert.Equal((message, code), (answer.Message, answer.Code));
        Assert.Empty(runner.Runs);
        Assert.Equal(repliesBefore, runner.Harness.Transport.Replies.Count); // no public refusal in the thread
        Assert.Empty(runner.Harness.Transport.Updates);
        Assert.Equal(ProposalState.Pending, runner.Harness.Proposals.StateOf(runner.Proposal.ProposalId));
    }

    [Fact]
    public async Task A_click_from_outside_the_bound_channel_is_not_even_looked_up()
    {
        await using Runner runner = await Runner.WithProposalAsync();

        CardActionAnswer answer = runner.Click(CardVerb.Approve, channelId: "19:another-channel");

        Assert.Equal((ProposalText.NotAvailableHere, "OutOfScope", null), (answer.Message, answer.Code, answer.ThreadTag));
        Assert.Equal(ProposalState.Pending, runner.Harness.Proposals.StateOf(runner.Proposal.ProposalId));
    }

    [Fact]
    public async Task A_review_is_requested_once_and_posted_in_the_background()
    {
        await using Runner runner = await Runner.WithProposalAsync();
        int repliesBefore = runner.Harness.Transport.Replies.Count;

        CardActionAnswer first = runner.Click(CardVerb.Review, by: Sam);
        CardActionAnswer second = runner.Click(CardVerb.Review, by: Alex);
        await runner.Queue.DrainAsync();

        Assert.Equal((ProposalText.ReviewPosting, ProposalText.ReviewAlreadyPosted), (first.Message, second.Message));
        Assert.Single(runner.Harness.Transport.Replies.Skip(repliesBefore));
        Assert.Equal((CardVerb.Review, nameof(ReviewOutcome.Posted), null), (runner.Runs.Single().Verb, runner.Runs.Single().Outcome, runner.Runs.Single().ActorTag));
    }

    [Fact]
    public async Task When_the_queue_cannot_take_the_work_the_approval_is_released()
    {
        await using Runner runner = await Runner.WithProposalAsync();
        await runner.Queue.DisposeAsync(); // shutting down: nothing new starts

        CardActionAnswer answer = runner.Click(CardVerb.Approve);

        Assert.Equal((ProposalText.Busy, nameof(QueueAdmission.Stopping)), (answer.Message, answer.Code));
        Assert.Equal(ProposalState.Pending, runner.Harness.Proposals.StateOf(runner.Proposal.ProposalId));
        Assert.Equal(0, runner.Harness.Documents.WriteCount);
    }

    [Fact]
    public void A_person_tag_is_stable_short_and_ignores_case()
    {
        string tag = ThreadTags.OfPerson("00000000-0000-0000-0000-00000000ABCD");

        Assert.Matches("^p-[0-9a-f]{6}$", tag);
        Assert.Equal(tag, ThreadTags.OfPerson("00000000-0000-0000-0000-00000000abcd"));
        Assert.NotEqual(tag, ThreadTags.OfPerson("00000000-0000-0000-0000-00000000abce"));
    }

    // ---- InboundCardActionReader: the authenticated invoke -----------------------------------------

    private const string ChannelIdOnTeams = "19:channel@thread.tacv2";
    private const string ValidProposalId = "0123456789abcdef0123456789abcdef";

    /// <summary>An Adaptive Card invoke shaped like the ones Teams sends for Action.Execute. Every identifier is synthetic.</summary>
    private static TeamsActivity Invoke(
        bool withReplyChain = true,
        string conversationId = ChannelIdOnTeams + ";messageid=1700000000000",
        string conversationType = "channel",
        string? replyToId = "1700000000500",
        string? clicker = Approver,
        bool withTeamGuid = true,
        string channelId = ChannelIdOnTeams)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "invoke",
            name = "adaptiveCard/action",
            id = "f:invoke-1",
            channelId = "msteams",
            serviceUrl = "https://smba.example.test/emea/",
            replyToId,
            from = new { id = "29:user", aadObjectId = clicker, name = "Sam Rivera" },
            recipient = new { id = "28:bot", name = "PlanSync Ignite" },
            conversation = new { id = conversationId, conversationType, tenantId = TenantId },
            channelData = new
            {
                tenant = new { id = TenantId },
                team = new { id = "19:team", aadGroupId = withTeamGuid ? TeamId : null },
                channel = new { id = channelId },
                replyChain = withReplyChain ? new { id = "1700000000000" } : null,
            },
        });

        return TeamsActivity.FromActivity(CoreActivity.FromJsonString(json));
    }

    private static AdaptiveCardAction Action(string? verb = CardProtocol.ApproveVerb) => Action(verb, ValidProposalId);

    private static AdaptiveCardAction Action(string? verb, object? proposal)
        => new()
        {
            Type = "Action.Execute",
            Verb = verb,
            Data = proposal is null ? [] : new Dictionary<string, object> { [CardProtocol.ProposalKey] = proposal },
        };

    [Fact]
    public void A_click_is_read_from_the_activity_and_only_the_verb_and_id_come_from_the_card()
    {
        CardActionRead read = InboundCardActionReader.Read(Invoke(), Action(), AppId);

        CardAction action = Assert.IsType<CardAction>(read.Action);
        Assert.Equal((CardVerb.Approve, ThreadRootSource.ReplyChain), (action.Verb, read.RootSource));
        Assert.Equal(new ThreadKey(AppId, TenantId, TeamId, ChannelIdOnTeams, "1700000000000"), action.Click.Thread);
        Assert.Equal((ValidProposalId, Approver, "1700000000500", "Sam Rivera"),
            (action.Click.ProposalId, action.Click.ClickerObjectId, action.Click.CardMessageId, action.Click.ClickerName));
    }

    [Fact]
    public void Without_a_reply_chain_the_root_comes_only_from_an_exact_channel_thread_id()
    {
        CardActionRead fromConversation = InboundCardActionReader.Read(Invoke(withReplyChain: false), Action(), AppId);
        CardActionRead otherChannel = InboundCardActionReader.Read(
            Invoke(withReplyChain: false, conversationId: "19:other@thread.tacv2;messageid=1700000000000"), Action(), AppId);
        CardActionRead notANumber = InboundCardActionReader.Read(
            Invoke(withReplyChain: false, conversationId: ChannelIdOnTeams + ";messageid=17;x=1"), Action(), AppId);

        Assert.Equal(("1700000000000", ThreadRootSource.ConversationId), (fromConversation.Action!.Click.Thread.RootMessageId, fromConversation.RootSource));
        Assert.Equal(CardActionRejection.NoThreadRoot, otherChannel.Rejection);
        Assert.Equal(CardActionRejection.NoThreadRoot, notANumber.Rejection);
    }

    [Theory]
    [InlineData("Approve")] // verbs are exact
    [InlineData("delete")]
    [InlineData(null)]
    public void An_unknown_verb_is_rejected(string? verb)
        => Assert.Equal(CardActionRejection.UnknownVerb, InboundCardActionReader.Read(Invoke(), Action(verb), AppId).Rejection);

    [Theory]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")] // uppercase: not what this app writes
    [InlineData("0123456789abcdef")]
    [InlineData("../../drives/other")]
    [InlineData(42)]
    [InlineData(null)]
    public void A_malformed_proposal_id_is_rejected(object? proposal)
        => Assert.Equal(CardActionRejection.NoProposalId, InboundCardActionReader.Read(Invoke(), Action(CardProtocol.ApproveVerb, proposal), AppId).Rejection);

    [Fact]
    public void A_proposal_id_sent_as_json_is_read_too()
    {
        using JsonDocument data = JsonDocument.Parse($$"""{"proposal":"{{ValidProposalId}}"}""");
        AdaptiveCardAction action = Action(CardProtocol.ApproveVerb, data.RootElement.GetProperty("proposal").Clone());

        Assert.Equal(ValidProposalId, InboundCardActionReader.Read(Invoke(), action, AppId).Action?.Click.ProposalId);
    }

    [Fact]
    public void A_click_outside_a_channel_or_without_the_clicked_message_is_rejected()
    {
        Assert.Equal(CardActionRejection.NotAChannel, InboundCardActionReader.Read(Invoke(conversationType: "personal"), Action(), AppId).Rejection);
        Assert.Equal(CardActionRejection.NoCardMessage, InboundCardActionReader.Read(Invoke(replyToId: null), Action(), AppId).Rejection);
    }

    [Fact]
    public void A_click_without_an_entra_identity_is_read_without_one()
        => Assert.Null(InboundCardActionReader.Read(Invoke(clicker: null), Action(), AppId).Action!.Click.ClickerObjectId); // then never an approver (ApprovalTests)

    [Fact]
    public void Without_a_team_guid_the_team_is_the_bound_channel_team_for_a_click_from_that_channel_only()
    {
        // Seen in P8b: Teams sends a click without channelData.team.aadGroupId.
        ChannelScope bound = new(TenantId, TeamId, ChannelIdOnTeams);

        CardActionRead fromBoundChannel = InboundCardActionReader.Read(Invoke(withTeamGuid: false), Action(), AppId, bound);
        CardActionRead fromOtherChannel = InboundCardActionReader.Read(
            Invoke(withTeamGuid: false, channelId: "19:other@thread.tacv2", conversationId: "19:other@thread.tacv2;messageid=1700000000000"),
            Action(), AppId, bound);
        CardActionRead fromOtherTenant = InboundCardActionReader.Read(
            Invoke(withTeamGuid: false), Action(), AppId, bound with { TenantId = "00000000-0000-0000-0000-00000000dead" });
        CardActionRead withoutBinding = InboundCardActionReader.Read(Invoke(withTeamGuid: false), Action(), AppId);
        CardActionRead withGuid = InboundCardActionReader.Read(Invoke(), Action(), AppId, bound with { TeamId = "another-team" });

        Assert.Equal(TeamSource.BoundChannel, fromBoundChannel.TeamSource);
        Assert.Equal(new ThreadKey(AppId, TenantId, TeamId, ChannelIdOnTeams, "1700000000000"), fromBoundChannel.Action!.Click.Thread);
        Assert.Equal(CardActionRejection.NoTeam, fromOtherChannel.Rejection);
        Assert.Equal(CardActionRejection.NoTeam, fromOtherTenant.Rejection);
        Assert.Equal(CardActionRejection.NoTeam, withoutBinding.Rejection);
        Assert.Equal((TeamSource.Activity, TeamId), (withGuid.TeamSource, withGuid.Action!.Click.Thread.TeamId)); // the Activity wins: the runner then refuses it
    }

    [Fact]
    public void The_shape_of_a_click_names_what_is_present_never_a_value()
    {
        string shape = InboundCardActionReader.ShapeOf(Invoke(withTeamGuid: false, withReplyChain: false));

        Assert.Equal(
            "conversationType=channel conversationId=channel;messageid tenant=yes team=yes team.id=yes team.aadGroupId=no "
            + "channel.id=yes replyChain.id=no replyToId=yes from.aadObjectId=yes",
            shape);
        Assert.DoesNotContain(TenantId, shape, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1700000000", shape, StringComparison.Ordinal);
    }
}
