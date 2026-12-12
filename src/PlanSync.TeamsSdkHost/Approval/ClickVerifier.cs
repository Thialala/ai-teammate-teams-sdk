using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

public enum ClickVerdict
{
    Allowed,

    /// <summary>No such proposal (never existed, or the process restarted). The card is inert.</summary>
    UnknownProposal,

    /// <summary>The click arrived in another thread than the proposal's: never answered with any data.</summary>
    WrongThread,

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
    /// <summary>Reviewing is read-only, so the only requirement is that it happens in the proposal's own thread.</summary>
    public static ClickVerdict VerifyReview(ChangeProposal? proposal, CardClick click)
    {
        if (proposal is null)
        {
            return ClickVerdict.UnknownProposal;
        }

        return proposal.Thread.Key.Equals(click.Thread) ? ClickVerdict.Allowed : ClickVerdict.WrongThread;
    }

    /// <summary>
    /// Approving needs the right thread, then a named approver (by Entra object ID, never by display name),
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
