using System.Collections.Concurrent;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Context;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>The answer of <see cref="ReviewFlow.Request"/>: the proposal to review, or why nothing happens.</summary>
/// <param name="Proposal">Set only for the FIRST allowed click on this proposal: run <see cref="ReviewFlow.PostAsync"/> next.</param>
public sealed record ReviewRequest(ReviewOutcome? Stop, ClickVerdict Verdict, ChangeProposal? Proposal);

/// <summary>
/// What happens when someone clicks "Review changes" (guide §5: each change with its cited messages, and the link to the
/// plan, in the same thread). Anyone in the thread may review; nobody can write with it.
/// <code>
///   Request (in the click's turn)   right thread, original card; only the first click of a proposal goes on
///   PostAsync (in the background)   read the thread through Graph, check that no cited message changed, post the review
/// </code>
/// The plan file is never read here: the review shows the values the proposal was made with, and the link to the file.
/// A cited message that was edited or deleted makes the proposal invalid instead (its card says so).
/// </summary>
public sealed class ReviewFlow(ThreadAnalysisStep analysis, ProposalStore proposals, IThreadReplyTransport transport)
{
    // One review per proposal: later clicks are answered "already in this thread" without reading anything again.
    private readonly ConcurrentDictionary<string, bool> requested = new(StringComparer.Ordinal);

    public ReviewRequest Request(CardClick click)
    {
        ChangeProposal? proposal = proposals.Find(click.ProposalId);
        ClickVerdict verdict = ClickVerifier.VerifyReview(proposal, click);
        if (verdict != ClickVerdict.Allowed)
        {
            return new ReviewRequest(ReviewOutcome.Refused, verdict, null);
        }

        // An invalidated or expired proposal is not reviewed: its card is (or will be) closed, the thread moved on.
        if (proposals.StateOf(proposal!.ProposalId) is ProposalState.Invalidated or ProposalState.Expired)
        {
            return new ReviewRequest(ReviewOutcome.Refused, ClickVerdict.NotPending, null);
        }

        return requested.TryAdd(proposal.ProposalId, true)
            ? new ReviewRequest(null, verdict, proposal)
            : new ReviewRequest(ReviewOutcome.AlreadyRequested, verdict, null);
    }

    public async Task<ReviewResult> PostAsync(ChangeProposal proposal, CancellationToken ct)
    {
        try
        {
            WindowResult window = await analysis.ReadWindowAsync(proposal.Thread.Key, proposal.Thread.RootMessageId, ct);
            if (window.AbstainReason == WindowAbstainReason.RootDeleted || (window.IsUsable && ThreadDecisionFlow.EvidenceChanged(proposal, window.Messages)))
            {
                // Showing a quote that is no longer what was said would mislead: the proposal is closed instead.
                if (proposals.InvalidatePending(proposal.ProposalId, InvalidationReason.SourceChanged) && proposal.CardId is not null)
                {
                    ReplyPayload closed = ProposalCards.Proposal(proposal, CardStatus.Closed(ProposalText.NoLongerValid(InvalidationReason.SourceChanged)));
                    await TryUpdateAsync(proposal, closed, ct);
                }

                return new ReviewResult(ReviewOutcome.Invalidated);
            }

            if (!window.IsUsable)
            {
                requested.TryRemove(proposal.ProposalId, out _);
                return new ReviewResult(ReviewOutcome.NotVerifiable);
            }

            ReplyPayload review = ProposalCards.Review(proposal, window.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal));
            await transport.ReplyAsync(proposal.Thread, review, $"{proposal.ProposalId}:review", ct);
            return new ReviewResult(ReviewOutcome.Posted);
        }
        catch
        {
            // Nothing was posted: the next click may try again.
            requested.TryRemove(proposal.ProposalId, out _);
            throw;
        }
    }

    /// <summary>Request then post, in one call (tests, and any caller without a Teams deadline).</summary>
    public async Task<ReviewResult> ReviewAsync(CardClick click, CancellationToken ct)
    {
        ReviewRequest request = Request(click);
        return request.Proposal is null ? new ReviewResult(request.Stop!.Value, request.Verdict) : await PostAsync(request.Proposal, ct);
    }

    /// <summary>The background work could not start: the next click may ask again.</summary>
    public void Abandon(ChangeProposal proposal) => requested.TryRemove(proposal.ProposalId, out _);

    private async Task TryUpdateAsync(ChangeProposal proposal, ReplyPayload card, CancellationToken ct)
    {
        try
        {
            await transport.UpdateAsync(proposal.Thread, proposal.CardId!, card, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Best effort: the proposal is already invalid on the server, so a click on the old card is refused anyway.
        }
    }
}
