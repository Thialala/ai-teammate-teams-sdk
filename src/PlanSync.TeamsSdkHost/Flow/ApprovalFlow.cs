using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Context;
using PlanSync.Modules.Decisions;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// What happens when someone clicks a button of a proposal card.
///
/// Approving is the ONLY way the Word document is ever written, and every step before the write can stop it:
///
///   1. verify the click       thread, named approver (Entra object ID), proposal still pending
///   2. write switch           off => proposal-only, nothing else happens
///   3. claim the proposal     atomic Pending -> Applying: exactly one caller continues
///   4. last checks            same document version and values, same evidence, thread still supports the same changes
///   5. write                  one replacement of the value cells, guarded by the version the proposal was based on
///
/// A failure before step 5 changes nothing. A failed reply after step 5 never triggers another write.
/// </summary>
public sealed class ApprovalFlow(
    PlanSyncOptions options,
    PlanBinding binding,
    ThreadAnalysisStep analysis,
    IPlanDocumentStore documents,
    ProposalStore proposals,
    IThreadReplyTransport transport)
{
    public async Task<ApprovalResult> ApproveAsync(CardClick click, CancellationToken ct)
    {
        ChangeProposal? proposal = proposals.Find(click.ProposalId);
        ClickVerdict verdict = ClickVerifier.VerifyApprove(binding, proposal, proposals.StateOf(click.ProposalId), click);
        if (verdict != ClickVerdict.Allowed)
        {
            return new ApprovalResult(ApprovalOutcome.Refused, verdict);
        }

        if (!options.WritesEnabled)
        {
            return new ApprovalResult(ApprovalOutcome.WritesDisabled);
        }

        // A duplicate delivery or a second approver arrives here too, and loses.
        if (!proposals.TryClaim(proposal!.ProposalId))
        {
            return new ApprovalResult(ApprovalOutcome.Refused, ClickVerdict.NotPending);
        }

        bool writeStarted = false;
        try
        {
            ApprovalResult? stop = await CheckStillValidAsync(proposal, ct);
            if (stop is not null)
            {
                return stop;
            }

            writeStarted = true;
            return await WriteAsync(proposal, ct);
        }
        catch when (!writeStarted)
        {
            // Nothing was written, so the approver can simply try again. (After the write started, the outcome may be
            // unknown: the proposal stays "Applying" and is never retried blindly.)
            proposals.Release(proposal.ProposalId);
            throw;
        }
    }

    /// <summary>Read-only: shows the changes and the cited messages, but only inside the proposal's own thread.</summary>
    public ReviewResult Review(CardClick click)
    {
        ChangeProposal? proposal = proposals.Find(click.ProposalId);
        ClickVerdict verdict = ClickVerifier.VerifyReview(proposal, click);

        return verdict == ClickVerdict.Allowed
            ? new ReviewResult(verdict, ProposalText.ChangeLines(proposal!.Changes), ProposalText.CitedMessageIds(proposal.Changes))
            : new ReviewResult(verdict); // no data at all for a click that does not belong here
    }

    private async Task<ApprovalResult?> CheckStillValidAsync(ChangeProposal proposal, CancellationToken ct)
    {
        PlanDocumentSnapshot plan;
        try
        {
            plan = await documents.ReadAsync(binding, ct);
        }
        catch (PlanDocumentException)
        {
            return NotVerifiable(proposal);
        }

        // The file must still be the one the proposal was compared with, with the same values in the cells to change.
        bool documentUnchanged = plan.VersionId == proposal.DocumentVersion
                                 && proposal.Changes.All(c => plan.Fields.Any(f => f.Key == c.FieldKey && f.RawValue == c.Current));
        if (!documentUnchanged)
        {
            return Invalidated(proposal, InvalidationReason.DocumentChanged);
        }

        WindowResult window = await analysis.ReadWindowAsync(proposal.Thread.Key, proposal.Thread.RootMessageId, ct);
        if (window.AbstainReason == WindowAbstainReason.RootDeleted)
        {
            return Invalidated(proposal, InvalidationReason.SourceChanged); // the discussion itself is gone
        }

        if (!window.IsUsable)
        {
            return NotVerifiable(proposal);
        }

        if (ThreadDecisionFlow.EvidenceChanged(proposal, window.Messages))
        {
            return Invalidated(proposal, InvalidationReason.SourceChanged);
        }

        // Second look at the thread: it must still lead to exactly the changes that were proposed.
        AnalysisResult? result = await analysis.AnalyzeAsync(plan, window.Messages, ct);
        if (result is null)
        {
            return NotVerifiable(proposal);
        }

        if (proposal.Changes.Any(c => result.WithdrawnFieldKeys.Contains(c.FieldKey)))
        {
            return Invalidated(proposal, InvalidationReason.Withdrawn);
        }

        if (proposal.Changes.Any(c => result.ConflictingFieldKeys.Contains(c.FieldKey)))
        {
            return Invalidated(proposal, InvalidationReason.Conflicting);
        }

        return ChangeSetKey.Compute(plan.VersionId, result.Changes) == proposal.ChangeSetKey
            ? null
            : Invalidated(proposal, InvalidationReason.NoLongerSupported);
    }

    private async Task<ApprovalResult> WriteAsync(ChangeProposal proposal, CancellationToken ct)
    {
        PlanValueEdit[] edits = [.. proposal.Changes.Select(c => new PlanValueEdit(c.FieldKey, c.Current, c.Proposed))];
        DocumentWriteResult write = await documents.ReplaceValuesAsync(binding, proposal.DocumentVersion, edits, ct);

        switch (write.Outcome)
        {
            case DocumentWriteOutcome.Written:
                proposals.MarkApplied(proposal.ProposalId);
                proposals.InvalidateOthersOnSameDocument(proposal.ProposalId);
                return new ApprovalResult(ApprovalOutcome.Written, ConfirmationPosted: await TryConfirmAsync(proposal, ct));

            case DocumentWriteOutcome.Refused:
                return Invalidated(proposal, InvalidationReason.WriteRefused);

            default: // VersionConflict or CurrentValueMismatch: someone else changed the file after our check
                return Invalidated(proposal, InvalidationReason.DocumentChanged);
        }
    }

    /// <summary>The document is already updated. If the confirmation cannot be posted, that is reported, never "fixed" by writing again.</summary>
    private async Task<bool> TryConfirmAsync(ChangeProposal proposal, CancellationToken ct)
    {
        try
        {
            await transport.ReplyAsync(proposal.Thread, new ReplyPayload(ProposalText.Updated), $"{proposal.ProposalId}:applied", ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    private ApprovalResult Invalidated(ChangeProposal proposal, InvalidationReason reason)
    {
        proposals.Invalidate(proposal.ProposalId, reason);
        return new ApprovalResult(ApprovalOutcome.Invalidated, Reason: reason);
    }

    private ApprovalResult NotVerifiable(ChangeProposal proposal)
    {
        proposals.Release(proposal.ProposalId);
        return new ApprovalResult(ApprovalOutcome.NotVerifiable);
    }
}
