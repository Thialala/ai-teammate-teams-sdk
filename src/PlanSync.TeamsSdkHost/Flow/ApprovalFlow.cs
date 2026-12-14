using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Context;
using PlanSync.Modules.Decisions;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// A verified Approve click whose proposal is now reserved (Applying) for this caller only.
/// Only <see cref="ApprovalFlow.Claim"/> creates one: whoever holds it may run <see cref="ApprovalFlow.ApplyAsync"/>.
/// </summary>
public sealed class ApprovalClaim
{
    internal ApprovalClaim(ChangeProposal proposal, string? approverName, DateTimeOffset approvedAt)
    {
        Proposal = proposal;
        ApproverName = approverName;
        ApprovedAt = approvedAt;
    }

    public ChangeProposal Proposal { get; }

    /// <summary>Shown on the card ("Approved by …"). Display only: the authorization used the Entra object ID.</summary>
    public string? ApproverName { get; }

    public DateTimeOffset ApprovedAt { get; }
}

/// <summary>The answer of <see cref="ApprovalFlow.Claim"/>: either a claim to apply, or why nothing happens.</summary>
public sealed record ClaimResult(ApprovalClaim? Claim, ApprovalResult? Stop);

/// <summary>
/// What happens when someone clicks Approve on a proposal card.
///
/// Approving is the ONLY way the Word document is ever written, and every step before the write can stop it.
/// Two parts, because Teams expects an answer to a click within seconds while the checks call Graph and the model:
/// <code>
///   Claim (in the click's turn, milliseconds, no Graph, no model)
///     1. verify the click       thread, original card, named approver (Entra object ID), proposal still pending
///     2. write switch           off => proposal-only, nothing else happens
///     3. reserve the proposal   atomic Pending -> Applying: exactly one caller continues
///   ApplyAsync (in the background, in the thread's queue)
///     4. card "Applying"        for everyone, buttons removed
///     5. last checks            same document version and values, same evidence, thread still supports the same changes
///     6. write                  one replacement of the value cells, guarded by the version the proposal was based on
///     7. card "Approved"        for everyone, then "Launch plan updated." in the thread
/// </code>
/// A failure before step 6 changes nothing. Updating the card or replying can fail: that is reported, and NEVER leads to
/// another write.
/// </summary>
public sealed class ApprovalFlow(
    PlanSyncOptions options,
    PlanBinding binding,
    ThreadAnalysisStep analysis,
    IPlanDocumentStore documents,
    ProposalStore proposals,
    IThreadReplyTransport transport,
    TimeProvider time)
{
    /// <summary>A card update after an error must not hang the thread's queue.</summary>
    private static readonly TimeSpan CardUpdateTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Steps 1 to 3: synchronous and cheap, made in the click's turn.</summary>
    public ClaimResult Claim(CardClick click)
    {
        ChangeProposal? proposal = proposals.Find(click.ProposalId);
        ClickVerdict verdict = ClickVerifier.VerifyApprove(binding, proposal, proposals.StateOf(click.ProposalId), click);
        if (verdict != ClickVerdict.Allowed)
        {
            return new ClaimResult(null, new ApprovalResult(ApprovalOutcome.Refused, verdict));
        }

        if (!options.WritesEnabled)
        {
            return new ClaimResult(null, new ApprovalResult(ApprovalOutcome.WritesDisabled));
        }

        // A duplicate delivery or a second approver arrives here too, and loses.
        if (!proposals.TryClaim(proposal!.ProposalId))
        {
            return new ClaimResult(null, new ApprovalResult(ApprovalOutcome.Refused, ClickVerdict.NotPending));
        }

        return new ClaimResult(new ApprovalClaim(proposal, click.ClickerName, time.GetUtcNow()), null);
    }

    /// <summary>The background work could not even start (queue full, host stopping): the reservation is given back.</summary>
    public void Abandon(ApprovalClaim claim) => proposals.Release(claim.Proposal.ProposalId);

    /// <summary>Steps 4 to 7, in the background.</summary>
    public async Task<ApprovalResult> ApplyAsync(ApprovalClaim claim, CancellationToken ct)
    {
        ChangeProposal proposal = claim.Proposal;
        await ShowAsync(proposal, CardStatus.Applying(), ct);

        ApprovalResult? stop;
        try
        {
            stop = await CheckStillValidAsync(proposal, ct);
        }
        catch (Exception e)
        {
            // Nothing was written, so the approver can simply try again.
            proposals.Release(proposal.ProposalId);
            if (e is not OperationCanceledException)
            {
                await ShowAfterErrorAsync(proposal, CardStatus.PendingAfterFailedCheck());
            }

            throw;
        }

        if (stop is not null)
        {
            await ShowAsync(proposal, CardAfter(stop), ct);
            return stop;
        }

        return await WriteAsync(claim, ct);
    }

    /// <summary>Claim then apply, in one call (tests, and any caller without a Teams deadline).</summary>
    public async Task<ApprovalResult> ApproveAsync(CardClick click, CancellationToken ct)
    {
        ClaimResult claimed = Claim(click);
        return claimed.Claim is null ? claimed.Stop! : await ApplyAsync(claimed.Claim, ct);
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

    private async Task<ApprovalResult> WriteAsync(ApprovalClaim claim, CancellationToken ct)
    {
        ChangeProposal proposal = claim.Proposal;
        PlanValueEdit[] edits = [.. proposal.Changes.Select(c => new PlanValueEdit(c.FieldKey, c.Current, c.Proposed))];

        DocumentWriteResult write;
        try
        {
            write = await documents.ReplaceValuesAsync(binding, proposal.DocumentVersion, edits, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The contract returns refusals; an exception here means nobody knows whether the file changed.
            write = new DocumentWriteResult(DocumentWriteOutcome.Unknown, null);
        }

        switch (write.Outcome)
        {
            case DocumentWriteOutcome.Written:
                proposals.MarkApplied(proposal.ProposalId);
                IReadOnlyList<ChangeProposal> stale = proposals.InvalidateOthersOnSameDocument(proposal.ProposalId);
                bool cardUpdated = await ShowAsync(proposal, CardStatus.Approved(claim.ApproverName, claim.ApprovedAt, write.VersionLabel), ct);
                foreach (ChangeProposal other in stale)
                {
                    await ShowAsync(other, CardStatus.Closed(ProposalText.NoLongerValid(InvalidationReason.DocumentChanged)), ct);
                }

                bool confirmed = await TryConfirmAsync(proposal, write, ct);
                return new ApprovalResult(ApprovalOutcome.Written, ConfirmationPosted: confirmed, CardUpdated: cardUpdated);

            case DocumentWriteOutcome.Refused:
                return await InvalidatedAsync(proposal, InvalidationReason.WriteRefused, ct);

            case DocumentWriteOutcome.NotWritten:
                // A read proved the file unchanged: the approver may click again (a human decision, not a blind retry).
                proposals.Release(proposal.ProposalId);
                await ShowAsync(proposal, CardStatus.PendingAfterFailedCheck(), ct);
                return new ApprovalResult(ApprovalOutcome.NotVerifiable);

            case DocumentWriteOutcome.Locked:
                // Someone has the plan open in Word: SharePoint refused, nothing was written. Same rule: a person clicks again.
                proposals.Release(proposal.ProposalId);
                await ShowAsync(proposal, CardStatus.PendingWhileLocked(), ct);
                return new ApprovalResult(ApprovalOutcome.Locked);

            case DocumentWriteOutcome.Unknown:
                // The proposal stays "Applying" for good: it is never retried. A person checks the version history.
                await ShowAsync(proposal, CardStatus.Closed(ProposalText.OutcomeUncertain), ct);
                return new ApprovalResult(ApprovalOutcome.Uncertain);

            default: // VersionConflict or CurrentValueMismatch: someone else changed the file after our check
                return await InvalidatedAsync(proposal, InvalidationReason.DocumentChanged, ct);
        }
    }

    /// <summary>The document is already updated. If the confirmation cannot be posted, that is reported, never "fixed" by writing again.</summary>
    private async Task<bool> TryConfirmAsync(ChangeProposal proposal, DocumentWriteResult write, CancellationToken ct)
    {
        try
        {
            ReplyPayload updated = ProposalCards.Updated(proposal.DocumentUrl, write.VersionLabel);
            await transport.ReplyAsync(proposal.Thread, updated, $"{proposal.ProposalId}:applied", ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Shows <paramref name="status"/> on the proposal's card, for everyone. Best effort: false when Teams refused.</summary>
    private async Task<bool> ShowAsync(ChangeProposal proposal, CardStatus status, CancellationToken ct)
    {
        if (proposal.CardId is null)
        {
            return false;
        }

        try
        {
            await transport.UpdateAsync(proposal.Thread, proposal.CardId, ProposalCards.Proposal(proposal, status), ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>After an error the run's token may be unusable: the card gets its own short deadline.</summary>
    private async Task ShowAfterErrorAsync(ChangeProposal proposal, CardStatus status)
    {
        using CancellationTokenSource timeout = new(CardUpdateTimeout);
        try
        {
            await ShowAsync(proposal, status, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // Best effort only.
        }
    }

    private static CardStatus CardAfter(ApprovalResult stop) => stop.Outcome == ApprovalOutcome.Invalidated
        ? CardStatus.Closed(ProposalText.NoLongerValid(stop.Reason!.Value))
        : CardStatus.PendingAfterFailedCheck();

    private async Task<ApprovalResult> InvalidatedAsync(ChangeProposal proposal, InvalidationReason reason, CancellationToken ct)
    {
        ApprovalResult result = Invalidated(proposal, reason);
        await ShowAsync(proposal, CardAfter(result), ct);
        return result;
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
