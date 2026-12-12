using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Context;
using PlanSync.Modules.Decisions;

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
/// </summary>
public sealed class ThreadDecisionFlow(
    PlanSyncOptions options,
    PlanBinding binding,
    ThreadAnalysisStep analysis,
    IPlanDocumentStore documents,
    ProposalStore proposals,
    IThreadReplyTransport transport)
{
    public async Task<FlowResult> HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (ScopePolicy.Evaluate(binding, message) != ScopeVerdict.InScope)
        {
            return new FlowResult(FlowOutcome.Silent, FlowReason.OutOfScope);
        }

        if (TriggerPolicy.Evaluate(options, message) != TriggerVerdict.Process)
        {
            return new FlowResult(FlowOutcome.Silent, FlowReason.NotTriggered);
        }

        ThreadKey thread = message.Thread.Key;

        WindowResult window = await analysis.ReadWindowAsync(thread, message.MessageId, ct);
        if (!window.IsUsable)
        {
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ThreadNotReliable);
        }

        PlanDocumentSnapshot plan;
        try
        {
            plan = await documents.ReadAsync(binding, ct);
        }
        catch (PlanDocumentException)
        {
            return new FlowResult(FlowOutcome.Abstain, FlowReason.PlanNotReadable);
        }

        AnalysisResult? result = await analysis.AnalyzeAsync(plan, window.Messages, ct);
        if (result is null)
        {
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ExtractionFailed);
        }

        ImmutableArray<string> invalidated = InvalidateStaleProposals(thread, window.Messages, result);

        if (!result.ConflictingFieldKeys.IsEmpty)
        {
            return Ended(invalidated, FlowOutcome.Abstain, FlowReason.Conflicting);
        }

        // An old decision that is still in the thread must not be proposed again by a passive trigger.
        // Only an explicit mention can ask for it again.
        ImmutableArray<PlanChange> changes = message.MentionsThisAgent ? result.Changes : WithoutAlreadyProposed(thread, result.Changes);
        if (changes.IsEmpty)
        {
            return Ended(
                invalidated,
                FlowOutcome.Silent,
                result.Changes.IsEmpty ? FlowReason.NoDifference : FlowReason.OldDecisionResurfacing);
        }

        return await PublishAsync(message, plan, window.Messages, changes, invalidated, ct);
    }

    private async Task<FlowResult> PublishAsync(
        IncomingMessage message,
        PlanDocumentSnapshot plan,
        ImmutableArray<ThreadMessage> window,
        ImmutableArray<PlanChange> changes,
        ImmutableArray<string> invalidated,
        CancellationToken ct)
    {
        string key = ChangeSetKey.Compute(plan.VersionId, changes);
        Registration registration = proposals.TryCreate(message.Thread, plan, changes, window, key);
        if (registration.Outcome == RegistrationOutcome.Duplicate)
        {
            return Ended(invalidated, FlowOutcome.Silent, FlowReason.AlreadyProposed, registration.Proposal);
        }

        ChangeProposal proposal = registration.Proposal;

        // Last look before speaking: if the thread moved while we were analysing, the proposal may already be wrong.
        WindowResult latest = await analysis.ReadWindowAsync(message.Thread.Key, message.MessageId, ct);
        if (!latest.IsUsable || !SameMessages(window, latest.Messages))
        {
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.SourceChanged);
            return new FlowResult(FlowOutcome.Abstain, FlowReason.ThreadChangedBeforePublishing);
        }

        try
        {
            string text = string.Join('\n', ProposalText.ChangeLines(changes).Prepend(ProposalText.Announcement(changes.Length)));
            string cardId = await transport.ReplyAsync(message.Thread, new ReplyPayload(text), idempotencyKey: proposal.ProposalId, ct);
            proposals.AttachCard(proposal.ProposalId, cardId);
        }
        catch
        {
            // A proposal nobody saw must not stay approvable.
            proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.NotPublished);
            throw;
        }

        return new FlowResult(FlowOutcome.Proposal, FlowReason.Proposed, proposals.Find(proposal.ProposalId), invalidated);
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

    private static FlowResult Ended(ImmutableArray<string> invalidated, FlowOutcome outcome, FlowReason reason, ChangeProposal? proposal = null)
        => invalidated.IsEmpty
            ? new FlowResult(outcome, reason, proposal)
            : new FlowResult(FlowOutcome.Invalidate, FlowReason.PendingProposalInvalidated, proposal, invalidated);
}
