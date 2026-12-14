using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Context;
using PlanSync.Modules.Decisions;
using PlanSync.Modules.Progress;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// What happens when a message arrives in a pilot thread, from cheapest to most expensive step:
///
///   1. scope policy        no Graph, no model     (wrong channel, bot, guest, system event...)
///   2. trigger policy      no Graph, no model     (not a mention, and passive analysis is off)
///   3. read the thread     Graph                  then the plan (Graph)
///   4. extract + verify    model                  candidates are checked by C#, never trusted
///   5. invalidate          pending proposals that the thread no longer supports
///   6. decide              conflict -> abstain; no difference -> stay silent; otherwise propose
///   7. publish             re-read the thread first; post in the SAME thread
///
/// The default answer at every step is silence. The agent only speaks when it has a verified, sourced difference.
///
/// P7, progress: on a mention, once the thread is known to be readable, Teams shows three steps under the message, each one
/// covering real work (<see cref="DecisionProgress"/>): reading the plan, comparing, preparing. The answer closes them.
/// No difference, or an abstention: the indicator disappears without a message. Stop pressed: the run publishes nothing.
///
/// P8, the answer is the proposal CARD (<see cref="ProposalCards"/>): its buttons go to <see cref="ApprovalFlow"/> and
/// <see cref="ReviewFlow"/>. Approve is disabled on the card while writing is switched off.
/// </summary>
public sealed class ThreadDecisionFlow(
    PlanSyncOptions options,
    PlanBinding binding,
    ThreadAnalysisStep analysis,
    IPlanDocumentStore documents,
    ProposalStore proposals,
    IThreadReplyTransport transport)
{
    /// <summary>Without a progress indicator (tests, benchmark, and every caller that does not ask for one).</summary>
    public Task<FlowResult> HandleAsync(IncomingMessage message, CancellationToken ct) => HandleAsync(message, progress: null, ct);

    /// <param name="progress">The indicator for this message, or null for none. It is used only for a mention (see remarks).</param>
    /// <remarks>
    /// On a mention, someone asked: the steps may show right away. Without a mention (passive mode, P9), nothing may become
    /// visible before a silent check has found a real difference, so no indicator is started here.
    /// </remarks>
    public async Task<FlowResult> HandleAsync(IncomingMessage message, IProgressPlan? progress, CancellationToken ct)
    {
        if (ScopePolicy.Evaluate(binding, message) != ScopeVerdict.InScope)
        {
            return new FlowResult(FlowOutcome.Silent, FlowReason.OutOfScope);
        }

        if (TriggerPolicy.Evaluate(options, message) != TriggerVerdict.Process)
        {
            return new FlowResult(FlowOutcome.Silent, FlowReason.NotTriggered);
        }

        WindowResult window = await analysis.ReadWindowAsync(message.Thread.Key, message.MessageId, ct);
        if (!window.IsUsable)
        {
            // Before any indicator: a thread that cannot be read reliably shows nothing at all.
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ThreadNotReliable);
        }

        DecisionProgress steps = message.MentionsThisAgent && progress is not null
            ? DecisionProgress.For(progress)
            : DecisionProgress.NotRequested;
        try
        {
            FlowResult result = await DecideAsync(message, window.Messages, steps, ct);
            return result with { Progress = steps.Outcome, ProgressIssue = steps.Issue };
        }
        catch when (steps.IsShowing)
        {
            // Whatever failed, the indicator must not stay orphaned under the message.
            await steps.EndWithErrorAsync();
            throw;
        }
    }

    private async Task<FlowResult> DecideAsync(
        IncomingMessage message, ImmutableArray<ThreadMessage> window, DecisionProgress steps, CancellationToken ct)
    {
        ThreadKey thread = message.Thread.Key;

        // Step 1, "Checked the launch plan": download the file and read its table.
        if (!await steps.BeginAsync(ct))
        {
            return StoppedByUser();
        }

        PlanDocumentSnapshot plan;
        try
        {
            plan = await documents.ReadAsync(binding, ct);
        }
        catch (PlanDocumentException)
        {
            await steps.EndWithErrorAsync();
            return new FlowResult(FlowOutcome.Abstain, FlowReason.PlanNotReadable);
        }

        // Step 2, "Compared it with the conversation": extraction, then every candidate checked in C# against the plan.
        if (!await steps.AdvanceAsync(ct))
        {
            return StoppedByUser();
        }

        AnalysisResult? result = await analysis.AnalyzeAsync(plan, window, ct);
        if (result is null)
        {
            await steps.EndWithErrorAsync();
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ExtractionFailed);
        }

        ImmutableArray<string> invalidated = InvalidateStaleProposals(thread, window, result);

        if (!result.ConflictingFieldKeys.IsEmpty)
        {
            await steps.EndSilentlyAsync();
            return Ended(invalidated, FlowOutcome.Abstain, FlowReason.Conflicting);
        }

        // An old decision that is still in the thread must not be proposed again by a passive trigger.
        // Only an explicit mention can ask for it again.
        ImmutableArray<PlanChange> changes = message.MentionsThisAgent ? result.Changes : WithoutAlreadyProposed(thread, result.Changes);
        if (changes.IsEmpty)
        {
            await steps.EndSilentlyAsync();
            return Ended(
                invalidated,
                FlowOutcome.Silent,
                result.Changes.IsEmpty ? FlowReason.NoDifference : FlowReason.OldDecisionResurfacing);
        }

        // Step 3, "Prepared suggested updates": the proposal, a last look at the thread, then the answer.
        if (!await steps.AdvanceAsync(ct))
        {
            return StoppedByUser(invalidated);
        }

        return await PublishAsync(message, plan, window, changes, invalidated, steps, ct);
    }

    private async Task<FlowResult> PublishAsync(
        IncomingMessage message,
        PlanDocumentSnapshot plan,
        ImmutableArray<ThreadMessage> window,
        ImmutableArray<PlanChange> changes,
        ImmutableArray<string> invalidated,
        DecisionProgress steps,
        CancellationToken ct)
    {
        string key = ChangeSetKey.Compute(plan.VersionId, changes);
        Registration registration = proposals.TryCreate(message.Thread, plan, changes, window, key);
        if (registration.Outcome == RegistrationOutcome.Duplicate)
        {
            await steps.EndSilentlyAsync();
            return Ended(invalidated, FlowOutcome.Silent, FlowReason.AlreadyProposed, registration.Proposal);
        }

        ChangeProposal proposal = registration.Proposal;

        // Last look before speaking: if the thread moved while we were analysing, the proposal may already be wrong.
        WindowResult latest = await analysis.ReadWindowAsync(message.Thread.Key, message.MessageId, ct);
        if (!latest.IsUsable || !SameMessages(window, latest.Messages))
        {
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.SourceChanged);
            await steps.EndSilentlyAsync();
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ThreadChangedBeforePublishing);
        }

        // The three steps are done. The last one is shown completed before the answer closes the plan.
        if (!await steps.AdvanceAsync(ct))
        {
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.NotPublished);
            return StoppedByUser(invalidated);
        }

        try
        {
            // The card is the answer: the table of changes, "Review changes", and "Approve" (enabled only when writing is on).
            ReplyPayload card = ProposalCards.Proposal(proposal, CardStatus.Pending(options.WritesEnabled), steps.ListedSteps);

            // With the indicator, the card is the plan's completion (Teams adds "Completed steps" under it). Without it, the
            // same card goes through the thread transport, listing the steps when the indicator was unavailable.
            string cardId = steps.IsShowing
                ? await CompleteWithCardAsync(message.Thread, proposal, card, steps, ct)
                : await transport.ReplyAsync(message.Thread, card, idempotencyKey: proposal.ProposalId, ct);
            proposals.AttachCard(proposal.ProposalId, cardId);
        }
        catch (ProgressStoppedException)
        {
            // Stop was pressed just before the answer: nothing was posted, and nothing is posted another way.
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.NotPublished);
            return StoppedByUser(invalidated);
        }
        catch
        {
            // A proposal nobody saw must not stay approvable.
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.NotPublished);
            throw;
        }

        return new FlowResult(FlowOutcome.Proposal, FlowReason.Proposed, proposals.Find(proposal.ProposalId), invalidated);
    }

    /// <summary>
    /// Closes the plan with the card. When Teams does not accept a card there (guide §6: "complete with the card when
    /// supported"), the plan is closed with the announcement in text and the card follows ONCE, in the same thread.
    /// </summary>
    /// <returns>The ID of the message that holds the card.</returns>
    private async Task<string> CompleteWithCardAsync(
        ThreadAddress thread, ChangeProposal proposal, ReplyPayload card, DecisionProgress steps, CancellationToken ct)
    {
        try
        {
            return await steps.CompleteAsync(card, ct);
        }
        catch (ProgressCardRefusedException)
        {
            await steps.CompleteAsync(new ReplyPayload(ProposalText.Announcement(proposal.Changes.Length)), ct);
            return await transport.ReplyAsync(thread, card, idempotencyKey: proposal.ProposalId, ct);
        }
    }

    /// <summary>A pending proposal is dropped when participants cancelled or contradicted it, or when its evidence was edited or deleted.</summary>
    private ImmutableArray<string> InvalidateStaleProposals(ThreadKey thread, ImmutableArray<ThreadMessage> window, AnalysisResult result)
    {
        List<string> invalidated = [];
        foreach (ChangeProposal pending in proposals.PendingIn(thread))
        {
            InvalidationReason? reason =
                pending.Changes.Any(c => result.WithdrawnFieldKeys.Contains(c.FieldKey)) ? InvalidationReason.Withdrawn
                : pending.Changes.Any(c => result.ConflictingFieldKeys.Contains(c.FieldKey)) ? InvalidationReason.Conflicting
                : EvidenceChanged(pending, window) ? InvalidationReason.SourceChanged
                : null;

            if (reason is not null && proposals.InvalidatePending(pending.ProposalId, reason.Value))
            {
                invalidated.Add(pending.ProposalId);
            }
        }

        return [.. invalidated];
    }

    private ImmutableArray<PlanChange> WithoutAlreadyProposed(ThreadKey thread, ImmutableArray<PlanChange> changes)
    {
        IReadOnlySet<string> used = proposals.EvidenceUsedIn(thread);
        return [.. changes.Where(c => !c.SourceMessageIds.All(used.Contains))];
    }

    /// <summary>True when a message cited by the proposal is gone, deleted, or has a different revision than when it was cited.</summary>
    internal static bool EvidenceChanged(ChangeProposal proposal, ImmutableArray<ThreadMessage> window)
    {
        Dictionary<string, string> revisionById = window.ToDictionary(m => m.Id, m => m.Revision);
        return proposal.EvidenceRevisions.Any(entry =>
        {
            int separator = entry.IndexOf('=');
            return !revisionById.TryGetValue(entry[..separator], out string? revision) || revision != entry[(separator + 1)..];
        });
    }

    private static bool SameMessages(ImmutableArray<ThreadMessage> first, ImmutableArray<ThreadMessage> second)
        => first.Select(m => (m.Id, m.Revision)).SequenceEqual(second.Select(m => (m.Id, m.Revision)));

    /// <summary>Stop was pressed: nothing is published. Proposals already invalidated by this run stay invalidated.</summary>
    private static FlowResult StoppedByUser(ImmutableArray<string> invalidated = default)
        => new(FlowOutcome.Silent, FlowReason.StoppedByUser, InvalidatedProposalIds: invalidated);

    private static FlowResult Ended(ImmutableArray<string> invalidated, FlowOutcome outcome, FlowReason reason, ChangeProposal? proposal = null)
        => invalidated.IsEmpty
            ? new FlowResult(outcome, reason, proposal)
            : new FlowResult(FlowOutcome.Invalidate, FlowReason.PendingProposalInvalidated, proposal, invalidated);
}
