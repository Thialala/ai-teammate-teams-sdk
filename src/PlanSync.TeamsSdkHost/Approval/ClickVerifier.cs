using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

public enum ClickVerdict
{
    Allowed,

    /// <summary>No such proposal (never existed, or the process restarted). The card is inert.</summary>
    UnknownProposal,

    /// <summary>The click arrived in another thread than the proposal's: never answered with any data.</summary>
    WrongThread,

    /// <summary>
    /// The click did not come from the proposal's ORIGINAL card (another message carrying the same data, or a proposal
    /// whose card was never posted).
    /// </summary>
    WrongCard,

    NotAnApprover,

    /// <summary>Already applied, invalidated, being applied by someone else, or replaced.</summary>
    NotPending,

    Expired,
}

/// <summary>
/// Decides whether a click may do what it asks. Everything it looks at comes from the authenticated Activity
/// and from the server-side proposal: never from the card payload, the message text or the model.
/// </summary>
public static class ClickVerifier
{
    /// <summary>
    /// Reviewing is read-only, so the requirements are only where the click comes from: the proposal's own thread, and
    /// the proposal's own card in it.
    /// </summary>
    public static ClickVerdict VerifyReview(ChangeProposal? proposal, CardClick click)
    {
        if (proposal is null)
        {
            return ClickVerdict.UnknownProposal;
        }

        if (!proposal.Thread.Key.Equals(click.Thread))
        {
            return ClickVerdict.WrongThread;
        }

        bool originalCard = proposal.CardId is not null && string.Equals(proposal.CardId, click.CardMessageId, StringComparison.Ordinal);
        return originalCard ? ClickVerdict.Allowed : ClickVerdict.WrongCard;
    }

    /// <summary>
    /// Approving needs the right thread and card, then a named approver (by Entra object ID, never by display name),
    /// then a proposal that can still be applied. Authorization is checked BEFORE state, so a non-approver learns nothing about it.
    /// </summary>
    public static ClickVerdict VerifyApprove(PlanBinding binding, ChangeProposal? proposal, ProposalState? state, CardClick click)
    {
        ClickVerdict review = VerifyReview(proposal, click);
        if (review != ClickVerdict.Allowed)
        {
            return review;
        }

        bool isApprover = !string.IsNullOrEmpty(click.ClickerObjectId)
                          && binding.ApproverObjectIds.Contains(click.ClickerObjectId, StringComparer.OrdinalIgnoreCase);
        if (!isApprover)
        {
            return ClickVerdict.NotAnApprover;
        }

        return state switch
        {
            ProposalState.Pending => ClickVerdict.Allowed,
            ProposalState.Expired => ClickVerdict.Expired,
            _ => ClickVerdict.NotPending,
        };
    }
}
