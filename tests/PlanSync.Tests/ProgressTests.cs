using System.Collections.Immutable;
using System.Net.Http;
using System.Runtime.CompilerServices;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Progress;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P7: the Teams progress indicator (plans and steps) around the real flow, with a recording plan instead of Teams.
/// What these tests guarantee:
///   - on a mention, three steps with stable IDs, each version +1 per change, and EXACTLY one ending;
///   - each step is shown while its real work happens (never a fictitious step);
///   - Stop pressed at any moment: the work stops, nothing is published, nothing more is sent;
///   - the indicator is unavailable or breaks: the same answer is posted once, listing the steps (never three messages);
///   - the SDK adapter: the plan's route must belong to the trusted message, 409 PlanConflict becomes "stopped".
/// </summary>
public class ProgressTests
{
    private const string Proposal =
        "I found two differences between this discussion and the launch plan.\n"
        + "Beta launch: November 3 → November 10\n"
        + "Pilot regions: 3 → 2";

    private static readonly ThreadKey ThreadAKey = Address("A0").Key;

    private static IncomingMessage MentionA2 => Incoming("A2", "A0", mention: true, senderObjectId: Sam);

    private static FlowHarness WithThread(params ThreadMessage[] messages)
    {
        FlowHarness harness = FlowHarness.Create(passive: false);
        harness.Threads.Set(Address(messages[0].Id).Key, messages);
        return harness;
    }

    private static FlowHarness WithThreadA() => WithThread(
        Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
        Message("A1", "Agreed. Let's update the plan before the team sync.", 5, author: Sam),
        Message("A2", "@PlanSync please check this thread against the launch plan.", 1, author: Sam));

    private static FlowHarness WithThreadB() => WithThread(
        Message("B0", "For this study only, the option is called SILEX.", 10, root: true),
        Message("B1", "What if we extended the pilot to five regions?", 8, author: Sam),
        Message("B2", "@PlanSync please check this thread against the launch plan.", 1, author: Sam));

    private static Task<FlowResult> Run(FlowHarness harness, IProgressPlan plan, IncomingMessage? message = null)
        => harness.Decisions.HandleAsync(message ?? MentionA2, plan, CancellationToken.None);

    private static string[] Describe(RecordingProgressPlan plan) => [.. plan.Calls.Select(c => c.ToString())];

    // ---- The normal path ---------------------------------------------------------------------------

    [Fact]
    public async Task A_mention_shows_three_steps_and_the_proposal_closes_the_plan()
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new();

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Proposal, FlowReason.Proposed, ProgressOutcome.Completed), (result.Outcome, result.Reason, result.Progress));
        Assert.Equal(
            [
                "start read-plan:Active:1 compare:Proposed:1 prepare:Proposed:1",
                "update read-plan:Completed:2 compare:Active:2",
                "update compare:Completed:3 prepare:Active:2",
                "update prepare:Completed:3",
                "complete",
            ],
            Describe(plan));
        Assert.Equal(
            ["Checked the launch plan", "Compared it with the conversation", "Prepared suggested updates"],
            plan.Calls[0].Steps.Select(s => s.Title).ToArray());

        // The answer IS the plan's completion: posted once, by the plan, never also through the thread transport.
        Assert.Equal(Proposal, plan.Calls[^1].Text);
        Assert.Empty(harness.Transport.Replies);
        Assert.Equal("answer-1", result.Proposal!.CardId);
    }

    [Fact]
    public async Task Each_step_is_shown_while_its_own_work_happens()
    {
        FlowHarness harness = WithThreadA();
        List<string> seen = [];
        RecordingProgressPlan plan = new()
        {
            OnCall = operation => seen.Add(
                $"{operation}: thread reads={harness.Threads.ReadCount}, plan reads={harness.Documents.ReadCount}, model calls={harness.Extractor.Calls}"),
        };

        await Run(harness, plan);

        Assert.Equal(
            [
                "start: thread reads=1, plan reads=0, model calls=0",    // read-plan becomes active BEFORE the file is read
                "update: thread reads=1, plan reads=1, model calls=0",   // read-plan done, compare active BEFORE the model is called
                "update: thread reads=1, plan reads=1, model calls=1",   // compare done, prepare active BEFORE the last look at the thread
                "update: thread reads=2, plan reads=1, model calls=1",   // prepare done after the last look
                "complete: thread reads=2, plan reads=1, model calls=1",
            ],
            seen);
    }

    [Fact]
    public async Task A_mention_without_difference_removes_the_indicator_without_a_message()
    {
        FlowHarness harness = WithThreadB();
        RecordingProgressPlan plan = new();

        FlowResult result = await Run(harness, plan, Incoming("B2", "B0", mention: true, senderObjectId: Sam));

        Assert.Equal((FlowOutcome.Silent, FlowReason.NoDifference, ProgressOutcome.Stopped), (result.Outcome, result.Reason, result.Progress));
        Assert.Equal(["start", "update", "stop"], plan.Operations);
        Assert.Empty(harness.Transport.Replies);
    }

    [Fact]
    public async Task An_unreadable_plan_ends_the_indicator_in_error()
    {
        FlowHarness harness = WithThreadA();
        harness.Documents.EditByHand([("Beta launch", "November 3"), ("beta  launch", "November 4")]); // duplicate key
        RecordingProgressPlan plan = new();

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Abstain, FlowReason.PlanNotReadable, ProgressOutcome.Failed), (result.Outcome, result.Reason, result.Progress));
        Assert.Equal(["start", "fail"], plan.Operations);
    }

    [Fact]
    public async Task A_thread_that_cannot_be_read_shows_no_indicator_at_all()
    {
        FlowHarness harness = WithThreadA();
        harness.Threads.ReadsAreIncomplete = true;
        RecordingProgressPlan plan = new();

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Abstain, FlowReason.ThreadNotReliable, ProgressOutcome.NotRequested), (result.Outcome, result.Reason, result.Progress));
        Assert.Empty(plan.Calls);
    }

    [Fact]
    public async Task Without_a_mention_no_indicator_is_started_and_the_answer_is_plain()
    {
        FlowHarness harness = FlowHarness.Create(passive: true);
        harness.Threads.Set(ThreadAKey,
        [
            Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
            Message("A1", "Agreed. Let's update the plan before the team sync.", 5, author: Sam),
        ]);
        RecordingProgressPlan plan = new();

        FlowResult result = await Run(harness, plan, Incoming("A1", "A0", mention: false, senderObjectId: Sam));

        Assert.Equal((FlowOutcome.Proposal, ProgressOutcome.NotRequested), (result.Outcome, result.Progress));
        Assert.Empty(plan.Calls);
        Assert.Equal(Proposal, Assert.Single(harness.Transport.Replies).Payload.Text);
    }

    // ---- Stop -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("start", 1, 0)]
    [InlineData("update", 1, 0)] // stopped before the model is called: the model is never called
    [InlineData("update", 2, 1)]
    [InlineData("update", 3, 1)]
    [InlineData("complete", 1, 1)]
    public async Task Stop_pressed_at_any_moment_publishes_nothing_and_sends_nothing_more(string operation, int occurrence, int modelCalls)
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new RecordingProgressPlan().FailOn(operation, new ProgressStoppedException(), occurrence);

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Silent, FlowReason.StoppedByUser, ProgressOutcome.StoppedByUser), (result.Outcome, result.Reason, result.Progress));
        Assert.Equal(operation, plan.Operations[^1]);   // no stop, fail or retry after the conflict
        Assert.Empty(harness.Transport.Replies);           // and no answer another way
        Assert.Empty(harness.Proposals.PendingIn(ThreadAKey));
        Assert.Equal(modelCalls, harness.Extractor.Calls);
    }

    // ---- The single fallback: the steps in the answer ---------------------------------------------

    [Fact]
    public async Task When_Teams_refuses_the_indicator_the_answer_lists_the_steps_in_the_same_message()
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new RecordingProgressPlan().FailOn("start", new HttpRequestException("not supported"));

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Proposal, ProgressOutcome.Degraded, nameof(HttpRequestException)), (result.Outcome, result.Progress, result.ProgressIssue));
        Assert.Equal(["start", "fail"], plan.Operations); // whatever might be visible is closed, then nothing more is sent
        Assert.Equal(
            Proposal + "\n\nSteps:\n✓ Checked the launch plan\n✓ Compared it with the conversation\n✓ Prepared suggested updates",
            Assert.Single(harness.Transport.Replies).Payload.Text);
    }

    [Fact]
    public async Task When_native_progress_is_switched_off_the_answer_lists_the_steps()
    {
        FlowHarness harness = WithThreadA();

        FlowResult result = await Run(harness, new UnavailableProgressPlan("switched off"));

        Assert.Equal((ProgressOutcome.Degraded, nameof(NotSupportedException)), (result.Progress, result.ProgressIssue));
        Assert.EndsWith("✓ Prepared suggested updates", Assert.Single(harness.Transport.Replies).Payload.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_update_that_fails_closes_the_indicator_and_the_run_goes_on_with_the_steps_in_the_answer()
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new RecordingProgressPlan().FailOn("update", new HttpRequestException("timeout"), occurrence: 2);

        FlowResult result = await Run(harness, plan);

        Assert.Equal((FlowOutcome.Proposal, ProgressOutcome.Degraded), (result.Outcome, result.Progress));
        Assert.Equal(["start", "update", "update", "fail"], plan.Operations);
        Assert.Contains("Steps:", Assert.Single(harness.Transport.Replies).Payload.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_Teams_refuses_the_card_as_the_answer_the_plan_closes_in_text_and_the_card_follows_once()
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new RecordingProgressPlan().FailOn("complete", new ProgressCardRefusedException());

        FlowResult result = await Run(harness, plan);

        Assert.Equal(FlowOutcome.Proposal, result.Outcome);
        Assert.Equal(["complete", "complete"], plan.Operations[^2..]); // the card was refused, nothing was posted; then text
        Assert.Equal(ProposalText.Announcement(2), plan.Calls[^1].Text);
        SentReply card = Assert.Single(harness.Transport.Replies);
        Assert.NotNull(card.Payload.AdaptiveCardJson);
        Assert.Equal(result.Proposal!.ProposalId, card.IdempotencyKey);
        Assert.Equal("message-1", result.Proposal.CardId); // clicks are checked against the card, not against the text
    }

    [Fact]
    public async Task An_answer_that_fails_with_the_plan_is_never_posted_another_way()
    {
        FlowHarness harness = WithThreadA();
        RecordingProgressPlan plan = new RecordingProgressPlan().FailOn("complete", new HttpRequestException("timeout"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Run(harness, plan));

        Assert.Equal(["complete", "fail"], plan.Operations[^2..]);
        Assert.Empty(harness.Transport.Replies);        // after a timeout the answer may exist: a second post could duplicate it
        Assert.Empty(harness.Proposals.PendingIn(ThreadAKey)); // and a proposal nobody may have seen is not approvable
    }

    [Fact]
    public async Task An_unexpected_error_never_leaves_the_indicator_orphaned()
    {
        FlowHarness harness = WithThreadA();
        harness.Threads.AfterRead = count =>
        {
            if (count == 2)
            {
                throw new InvalidOperationException("Graph went away during the last look.");
            }
        };
        RecordingProgressPlan plan = new();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(harness, plan));

        Assert.Equal("fail", plan.Operations[^1]);
    }

    // ---- The SDK adapter --------------------------------------------------------------------------

    [Theory]
    [InlineData("channel-pilot", "A2", null)]
    [InlineData("channel-pilot;messageid=A0", "A2", null)]
    [InlineData("channel-other;messageid=A0", "A2", "validated channel")]
    [InlineData("channel-pilotX;messageid=A0", "A2", "validated channel")] // a longer ID is another channel, not a prefix match
    [InlineData(null, "A2", "validated channel")]
    [InlineData("channel-pilot;messageid=A0", "A1", "triggering message")]
    public void The_plan_route_must_belong_to_the_trusted_message(string? conversationId, string replyToId, string? problem)
    {
        IncomingMessage message = Incoming("A2", "A0", mention: true, channelId: "channel-pilot");

        string? found = SdkProgressPlan.RouteProblem(conversationId, replyToId, message);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Steps_map_to_the_sdk_states_and_sources_are_refused_on_an_unfinished_step()
    {
        object[] sdk = SdkProgressPlan.ToSdk(
        [
            new ProgressStep("read-plan", 2, "Checked the launch plan", StepState.Completed),
            new ProgressStep("compare", 2, "Compared it with the conversation", StepState.Active),
            new ProgressStep("prepare", 1, "Prepared suggested updates", StepState.Proposed),
        ]);

        Assert.Equal(
            ["read-plan|2|Checked the launch plan|completed", "compare|2|Compared it with the conversation|active", "prepare|1|Prepared suggested updates|proposed"],
            sdk.Select(s => string.Join('|', new[] { "Id", "Version", "Title", "Status" }.Select(p => s.GetType().GetProperty(p)!.GetValue(s)?.ToString()))).ToArray());

        ProgressStep withSource = new("compare", 2, "Compared it with the conversation", StepState.Active, Sources: [new SourceLink("Plan", new Uri("https://example.org/plan"))]);
        Assert.Throws<ArgumentException>(() => SdkProgressPlan.ToSdk([withSource]));
    }

    [Fact]
    public async Task A_plan_conflict_from_teams_becomes_stopped_and_other_errors_pass_through()
    {
        // PlanConflictException has no public constructor: the test builds one the way the runtime would, without the SDK at compile time.
        Type conflictType = Type.GetType("Microsoft.Teams.Core.PlanConflictException, Microsoft.Teams.Core", throwOnError: true)!;
        Exception conflict = (Exception)RuntimeHelpers.GetUninitializedObject(conflictType);

        ProgressStoppedException stopped = await Assert.ThrowsAsync<ProgressStoppedException>(
            () => SdkProgressPlan.GuardAsync(() => Task.FromException(conflict)));
        Assert.Same(conflict, stopped.InnerException);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => SdkProgressPlan.GuardAsync(() => Task.FromException(new HttpRequestException("503"))));
    }
}
