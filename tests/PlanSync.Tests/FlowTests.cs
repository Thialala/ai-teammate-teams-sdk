using System.Collections.Immutable;
using System.Text.Json;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Decisions;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// The two flows end to end, with the real core and fakes for Graph, Teams and the model.
/// The benchmark cases (OfflineBenchmarkTests) prove the scenarios of the guide; these tests prove the safety properties
/// around them: what costs nothing, what is never sent to the model, and what happens when something fails.
/// </summary>
public class FlowTests
{
    private static readonly ThreadKey ThreadAKey = Address("A0").Key;

    private static ThreadMessage[] ThreadA() =>
    [
        Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
        Message("A1", "Agreed. Let's update the plan before the team sync.", 5, author: Sam),
    ];

    private static IncomingMessage TriggerA1(bool mention = false) => Incoming("A1", "A0", mention: mention, senderObjectId: Sam);

    private static FlowHarness WithThreadA(bool passive = true, bool writesEnabled = true, IDecisionExtractor? extractor = null)
    {
        FlowHarness harness = FlowHarness.Create(passive, writesEnabled, extractor);
        harness.Threads.Set(ThreadAKey, ThreadA());
        return harness;
    }

    private static async Task<ChangeProposal> ProposeAsync(FlowHarness harness, bool mention = false)
    {
        FlowResult result = await harness.HandleAsync(TriggerA1(mention));
        Assert.Equal(FlowOutcome.Proposal, result.Outcome);
        return result.Proposal!;
    }

    // ---- Proposing ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_passive_thread_leads_to_one_proposal_posted_in_that_same_thread()
    {
        FlowHarness harness = WithThreadA();

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Proposal, FlowReason.Proposed), (result.Outcome, result.Reason));
        SentReply reply = Assert.Single(harness.Transport.Replies);
        Assert.Equal(ThreadAKey, reply.Target.Key);
        Assert.Equal(
            ["I found two differences between this discussion and the launch plan.", "Beta launch: November 3 → November 10", "Pilot regions: 3 → 2"],
            reply.Payload.Text.Split('\n'));
        Assert.Equal("message-1", result.Proposal!.CardId);
        Assert.Equal(0, harness.Documents.WriteCount); // proposing never writes
    }

    [Theory]
    [InlineData("other channel")]
    [InlineData("bot")]
    [InlineData("guest")]
    [InlineData("system event")]
    [InlineData("private channel")]
    [InlineData("1:1 chat")]
    public async Task A_message_dropped_by_the_scope_policy_costs_no_graph_and_no_model_call(string kind)
    {
        FlowHarness harness = WithThreadA();
        IncomingMessage message = kind switch
        {
            "other channel" => Incoming(channelId: "channel-off-topic"),
            "bot" => Incoming(sender: SenderKind.Bot),
            "guest" => Incoming(sender: SenderKind.Guest),
            "system event" => Incoming(sender: SenderKind.System, senderObjectId: null),
            "private channel" => Incoming(conversation: ConversationKind.PrivateChannel),
            _ => Incoming(conversation: ConversationKind.PersonalChat),
        };

        FlowResult result = await harness.HandleAsync(message);

        Assert.Equal((FlowOutcome.Silent, FlowReason.OutOfScope), (result.Outcome, result.Reason));
        Assert.Equal((0, 0, 0), (harness.GraphCalls, harness.Extractor.Calls, harness.Transport.Replies.Count));
    }

    [Fact]
    public async Task Without_a_mention_the_default_mode_stays_silent_at_no_cost_and_a_mention_gets_an_answer()
    {
        FlowHarness harness = WithThreadA(passive: false);

        FlowResult ignored = await harness.HandleAsync(TriggerA1(mention: false));
        Assert.Equal((FlowOutcome.Silent, FlowReason.NotTriggered), (ignored.Outcome, ignored.Reason));
        Assert.Equal((0, 0), (harness.GraphCalls, harness.Extractor.Calls));

        FlowResult answered = await harness.HandleAsync(TriggerA1(mention: true));
        Assert.Equal(FlowOutcome.Proposal, answered.Outcome);
    }

    [Fact]
    public async Task The_model_receives_labels_and_pseudonyms_only()
    {
        FlowHarness harness = WithThreadA();

        await harness.HandleAsync(TriggerA1());

        ExtractionRequest request = Assert.Single(harness.Extractor.Requests);
        Assert.Equal(["Beta launch", "Pilot regions"], request.FieldLabels.ToArray());
        Assert.Equal(["participant-1", "participant-2"], request.Messages.Select(m => m.Author).ToArray());
        string sent = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("oid-", sent);
        Assert.DoesNotContain(Sam, sent);
    }

    [Fact]
    public async Task The_same_participant_keeps_the_same_pseudonym_within_a_thread()
    {
        FlowHarness harness = FlowHarness.Create(passive: true);
        harness.Threads.Set(ThreadAKey,
        [
            Message("A0", "We need to move the beta launch to November 10.", 10, root: true, author: Alex),
            Message("A1", "Agreed.", 8, author: Sam),
            Message("A2", "Thanks.", 5, author: Alex),
        ]);

        await harness.HandleAsync(Incoming("A2", "A0"));

        Assert.Equal(["participant-1", "participant-2", "participant-1"], harness.Extractor.Requests[0].Messages.Select(m => m.Author).ToArray());
    }

    // ---- Abstaining --------------------------------------------------------------------------------

    [Fact]
    public async Task An_unreadable_plan_makes_the_agent_abstain()
    {
        FlowHarness harness = WithThreadA();
        harness.Documents.EditByHand([("Beta launch", "November 3"), ("beta  launch", "November 4")]); // duplicate key

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Abstain, FlowReason.PlanNotReadable), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Extractor.Calls); // no point asking the model when there is nothing reliable to compare with
    }

    [Fact]
    public async Task A_thread_that_could_not_be_read_completely_makes_the_agent_abstain()
    {
        FlowHarness harness = WithThreadA();
        harness.Threads.ReadsAreIncomplete = true;

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Abstain, FlowReason.ThreadNotReliable), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Extractor.Calls);
    }

    [Fact]
    public async Task A_failing_extractor_makes_the_agent_abstain()
    {
        FlowHarness harness = WithThreadA(extractor: new ScriptedExtractor(_ => throw new ExtractionFailedException("down")));

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Abstain, FlowReason.ExtractionFailed), (result.Outcome, result.Reason));
        Assert.Empty(harness.Transport.Replies);
    }

    [Fact]
    public async Task An_unexpected_error_while_analysing_the_text_makes_the_agent_abstain_instead_of_failing()
    {
        FlowHarness harness = WithThreadA(extractor: new ScriptedExtractor(_ => throw new InvalidOperationException("boom")));

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Abstain, FlowReason.ExtractionFailed), (result.Outcome, result.Reason));
        Assert.Empty(harness.Transport.Replies);
    }

    [Fact]
    public async Task A_wrong_model_answer_cannot_become_a_proposal()
    {
        // The model invents a value that nobody wrote: the verification in C# throws it away.
        ScriptedExtractor liar = new(_ => new ExtractionResult(
            [new DecisionCandidate("Beta launch", "December 24", ["A0", "A1"], DecisionStatus.Explicit)], ModelUsage.None));
        FlowHarness harness = WithThreadA(extractor: liar);

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Silent, FlowReason.NoDifference), (result.Outcome, result.Reason));
        Assert.Empty(harness.Transport.Replies);
    }

    [Fact]
    public async Task If_the_thread_changes_while_analysing_nothing_is_published()
    {
        FlowHarness harness = WithThreadA();
        harness.Threads.AfterRead = count =>
        {
            if (count == 1)
            {
                harness.Threads.Append(ThreadAKey, Message("A2", "Hold on, let me check with legal.", 1));
            }
        };

        FlowResult result = await harness.HandleAsync(TriggerA1());

        Assert.Equal((FlowOutcome.Abstain, FlowReason.ThreadChangedBeforePublishing), (result.Outcome, result.Reason));
        Assert.Empty(harness.Transport.Replies);
        Assert.Equal(0, harness.Proposals.PendingCount());
    }

    [Fact]
    public async Task A_proposal_that_could_not_be_posted_is_not_left_approvable()
    {
        FlowHarness harness = WithThreadA();
        harness.Transport.FailNextWith = new InvalidOperationException("Teams is down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.HandleAsync(TriggerA1()));

        Assert.Equal(0, harness.Proposals.PendingCount());
    }

    // ---- Approving ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_approval_writes_exactly_the_proposed_values_and_confirms_in_the_thread()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.Written, result.Outcome);
        Assert.True(result.ConfirmationPosted);
        Assert.Equal(1, harness.Documents.WriteCount);
        Assert.Equal("v2", harness.Documents.CurrentVersion);
        PlanDocumentSnapshot after = await harness.Documents.ReadAsync(harness.Binding, CancellationToken.None);
        Assert.Equal(["November 10", "2"], after.Fields.Select(f => f.RawValue));
        Assert.Equal(ProposalState.Applied, harness.Proposals.StateOf(proposal.ProposalId));
        Assert.Equal(
            $"{ProposalText.Updated}\nVersion: 2.0\nLaunch plan: {InMemoryPlanDocumentStore.WebUrl}",
            harness.Transport.Replies[^1].Payload.Text);
        Assert.Equal(ThreadAKey, harness.Transport.Replies[^1].Target.Key);
    }

    [Fact]
    public async Task With_the_write_switch_off_the_app_is_proposal_only()
    {
        FlowHarness harness = WithThreadA(writesEnabled: false);
        ChangeProposal proposal = await ProposeAsync(harness);

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.WritesDisabled, result.Outcome);
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
    }

    [Fact]
    public async Task A_decision_cancelled_after_the_proposal_cannot_be_approved_even_if_nobody_re_evaluated_the_thread()
    {
        FlowHarness harness = WithThreadA(passive: false); // mention-only: the cancellation message is never analysed
        ChangeProposal proposal = await ProposeAsync(harness, mention: true);
        harness.Threads.Append(ThreadAKey, Message("A2", "Cancel that change. We are keeping November 3 and three regions.", 1, author: Alex));

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.Withdrawn), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task A_new_disagreement_after_the_proposal_blocks_the_approval()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Threads.Append(ThreadAKey, Message("A2", "The pilot will be limited to four regions.", 1, author: Alex));

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.Conflicting), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task The_document_service_refuses_a_write_made_against_an_old_version_even_if_the_check_just_passed()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        // Someone saves the file after our last check and before our write: only the service-side guard can catch that.
        harness.Documents.BeforeWrite = () => harness.Documents.EditByHand([("Beta launch", "November 5"), ("Pilot regions", "3")]);

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.DocumentChanged), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task A_protected_document_keeps_the_app_proposal_only()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Documents.IsProtected = true;

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.WriteRefused), (result.Outcome, result.Reason));
        Assert.Equal(0, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task A_failed_confirmation_is_reported_and_never_causes_a_second_write()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Transport.FailNextWith = new InvalidOperationException("Teams is down"); // the next reply is the confirmation

        ApprovalResult first = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));
        ApprovalResult second = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Written, false), (first.Outcome, first.ConfirmationPosted));
        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.NotPending), (second.Outcome, second.Verdict));
        Assert.Equal(1, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task A_model_failure_during_the_last_check_leaves_the_proposal_pending_and_retryable()
    {
        bool modelIsDown = false;
        RuleBasedExtractor inner = new();
        ScriptedExtractor flaky = new(request => modelIsDown
            ? throw new ExtractionFailedException("down")
            : inner.ExtractAsync(request, CancellationToken.None).GetAwaiter().GetResult());
        FlowHarness harness = WithThreadA(extractor: flaky);
        ChangeProposal proposal = await ProposeAsync(harness);

        modelIsDown = true;
        ApprovalResult failed = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));
        modelIsDown = false;
        ApprovalResult retried = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.NotVerifiable, failed.Outcome);
        Assert.Equal(ApprovalOutcome.Written, retried.Outcome);
        Assert.Equal(1, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task An_error_before_the_write_releases_the_claim()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        int readsBeforeClick = harness.Threads.ReadCount;
        harness.Threads.AfterRead = count =>
        {
            if (count == readsBeforeClick + 1)
            {
                throw new HttpRequestException("Graph is down");
            }
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => harness.ApproveAsync(FlowHarness.ClickOn(proposal)));

        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(ApprovalOutcome.Written, (await harness.ApproveAsync(FlowHarness.ClickOn(proposal))).Outcome);
    }

    [Fact]
    public async Task A_proposal_expires_and_its_card_becomes_inert()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Clock.Advance(harness.Options.ProposalTimeToLive + TimeSpan.FromMinutes(1));

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.Expired), (result.Outcome, result.Verdict));
        Assert.Equal(0, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task A_restart_makes_pending_cards_inert()
    {
        FlowHarness before = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(before);
        FlowHarness afterRestart = WithThreadA(); // new process: the in-memory proposals are gone

        ApprovalResult result = await afterRestart.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.UnknownProposal), (result.Outcome, result.Verdict));
        Assert.Equal(0, afterRestart.Documents.WriteCount);
    }

    // ---- The shared card follows the approval (P8) -------------------------------------------------

    private static JsonDocument CardOf(SentUpdate update) => JsonDocument.Parse(update.Payload.AdaptiveCardJson!);

    [Fact]
    public async Task An_approval_turns_the_card_into_applying_then_approved_for_everyone()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.True(result.CardUpdated);
        Assert.Equal([proposal.CardId, proposal.CardId], harness.Transport.Updates.Select(u => u.MessageId));
        Assert.Contains(ProposalText.Applying, harness.Transport.Updates[0].Payload.Text, StringComparison.Ordinal);
        string approved = harness.Transport.Updates[^1].Payload.Text;
        Assert.Contains($"Approved by Person {Approver} at 2025-11-01T12:00:00Z", approved, StringComparison.Ordinal);
        Assert.Contains("Version: 2.0", approved, StringComparison.Ordinal);
        Assert.All(harness.Transport.Updates, update =>
        {
            using JsonDocument card = CardOf(update);
            Assert.False(card.RootElement.TryGetProperty("actions", out _)); // no button once someone approved
        });
    }

    [Fact]
    public async Task When_the_service_could_not_be_reached_nothing_was_written_and_approve_comes_back()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Documents.NextWriteOutcome = DocumentWriteOutcome.NotWritten;

        ApprovalResult first = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.NotVerifiable, first.Outcome);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        Assert.Contains(ProposalText.RetryAfterFailedCheck, harness.Transport.Updates[^1].Payload.Text, StringComparison.Ordinal);
        using (JsonDocument card = CardOf(harness.Transport.Updates[^1]))
        {
            Assert.True(card.RootElement.TryGetProperty("actions", out _));
        }

        ApprovalResult retried = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));
        Assert.Equal(ApprovalOutcome.Written, retried.Outcome);
        Assert.Equal(1, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task When_the_plan_is_open_in_word_nothing_is_written_and_approve_comes_back_with_the_reason()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Documents.NextWriteOutcome = DocumentWriteOutcome.Locked;

        ApprovalResult first = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.Locked, first.Outcome);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        Assert.Contains(ProposalText.RetryWhenClosed, harness.Transport.Updates[^1].Payload.Text, StringComparison.Ordinal);
        using (JsonDocument card = CardOf(harness.Transport.Updates[^1]))
        {
            Assert.True(card.RootElement.TryGetProperty("actions", out _));
        }

        Assert.Equal(ApprovalOutcome.Written, (await harness.ApproveAsync(FlowHarness.ClickOn(proposal))).Outcome);
        Assert.Equal(1, harness.Documents.WriteCount);
    }

    [Fact]
    public async Task An_uncertain_write_is_never_retried_and_the_card_says_to_check_the_history()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        int repliesBefore = harness.Transport.Replies.Count;
        harness.Documents.NextWriteOutcome = DocumentWriteOutcome.Unknown;

        ApprovalResult first = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));
        ApprovalResult second = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.Uncertain, first.Outcome);
        Assert.Equal(ProposalState.Applying, harness.Proposals.StateOf(proposal.ProposalId)); // stays blocked
        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.NotPending), (second.Outcome, second.Verdict));
        Assert.Contains(ProposalText.OutcomeUncertain, harness.Transport.Updates[^1].Payload.Text, StringComparison.Ordinal);
        Assert.Equal(repliesBefore, harness.Transport.Replies.Count); // no "Launch plan updated." without proof
    }

    [Fact]
    public async Task A_card_that_cannot_be_updated_never_causes_a_second_write()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        harness.Transport.FailUpdatesWith = new HttpRequestException("Teams refused the update");

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Written, false, true), (result.Outcome, result.CardUpdated, result.ConfirmationPosted));
        Assert.Equal(1, harness.Documents.WriteCount);
    }

    // ---- Review changes (P8) -----------------------------------------------------------------------

    [Fact]
    public async Task A_review_is_posted_once_in_the_thread_whoever_clicks()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        int repliesBefore = harness.Transport.Replies.Count;

        ReviewResult first = await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Sam));
        ReviewResult second = await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Alex));

        Assert.Equal((ReviewOutcome.Posted, ReviewOutcome.AlreadyRequested), (first.Outcome, second.Outcome));
        SentReply review = Assert.Single(harness.Transport.Replies.Skip(repliesBefore));
        Assert.Equal(($"{proposal.ProposalId}:review", ThreadAKey), (review.IdempotencyKey, review.Target.Key));
        Assert.StartsWith(ProposalText.ReviewTitle, review.Payload.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_never_quotes_a_message_that_changed_it_closes_the_proposal_instead()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        int repliesBefore = harness.Transport.Replies.Count;
        harness.Threads.Edit(ThreadAKey, "A0", "We keep November 3 after all.", newRevision: "2");

        ReviewResult result = await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Sam));

        Assert.Equal(ReviewOutcome.Invalidated, result.Outcome);
        Assert.Equal(repliesBefore, harness.Transport.Replies.Count);
        Assert.Equal(ProposalState.Invalidated, harness.Proposals.StateOf(proposal.ProposalId));
        Assert.Contains(ProposalText.NoLongerValid(InvalidationReason.SourceChanged), harness.Transport.Updates[^1].Payload.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_that_failed_can_be_asked_again_and_a_closed_proposal_is_not_reviewed()
    {
        FlowHarness harness = WithThreadA();
        ChangeProposal proposal = await ProposeAsync(harness);
        int readsBefore = harness.Threads.ReadCount;
        harness.Threads.AfterRead = count =>
        {
            if (count == readsBefore + 1)
            {
                throw new HttpRequestException("Graph is down");
            }
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Sam)));
        Assert.Equal(ReviewOutcome.Posted, (await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Sam))).Outcome);

        harness.Proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.Withdrawn);
        ReviewResult closed = await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Sam));
        Assert.Equal((ReviewOutcome.Refused, ClickVerdict.NotPending), (closed.Outcome, closed.Verdict));
    }

    [Fact]
    public void Approving_is_the_only_way_to_write_and_there_is_no_entry_point_for_reactions_or_text()
    {
        System.Reflection.MethodInfo[] methods = typeof(ApprovalFlow)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);

        // If a new public method appears here, someone must consciously decide that it cannot write without a verified click.
        Assert.Equal(["Abandon", "ApplyAsync", "ApproveAsync", "Claim"], methods.Select(m => m.Name).Order().ToArray());

        // Every way in is a verified click, or the claim that only Claim(click) can produce.
        Assert.All(
            methods.SelectMany(m => m.GetParameters()).Select(p => p.ParameterType).Where(t => t != typeof(CancellationToken)),
            t => Assert.True(t == typeof(CardClick) || t == typeof(ApprovalClaim), t.Name));
        Assert.Empty(typeof(ApprovalClaim).GetConstructors());

        // Review changes has no access to the plan file at all: it cannot read it, so it cannot write it.
        Assert.DoesNotContain(
            typeof(IPlanDocumentStore),
            typeof(ReviewFlow).GetConstructors().Single().GetParameters().Select(p => p.ParameterType));
    }
}
