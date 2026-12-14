namespace PlanSync.Contracts;

/// <summary>
/// What a proposal card's buttons send back (Adaptive Card <c>Action.Execute</c>). The card builder writes these values and
/// the Teams adapter reads them; nothing else is ever put in a button's data.
/// </summary>
public static class CardProtocol
{
    public const string ReviewVerb = "review";
    public const string ApproveVerb = "approve";

    /// <summary>The ONLY key of a button's data: the opaque proposal ID.</summary>
    public const string ProposalKey = "proposal";

    /// <summary>A proposal ID is 128 random bits written as 32 lowercase hex characters (ProposalStore). Anything else is refused.</summary>
    public static bool IsProposalId(string? value)
        => value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public enum CardVerb
{
    Review,
    Approve,
}

/// <summary>A click on a proposal card, as the Teams adapter read it from the AUTHENTICATED invoke.</summary>
public sealed record CardAction(CardVerb Verb, CardClick Click);

/// <summary>
/// A click on a button of a proposal card, as the Teams adapter reports it after authenticating the invoke.
/// The card only carries the proposal ID and the action; who clicked and in which thread come from the Activity, never from the card.
/// </summary>
/// <param name="ProposalId">The opaque proposal reference found in the card's data.</param>
/// <param name="Thread">The thread the click ARRIVED in (from the Activity), which must be the thread of the proposal.</param>
/// <param name="ClickerObjectId">Entra object ID of the person who clicked, from the authenticated Activity.</param>
/// <param name="CardMessageId">
/// The message that holds the clicked card (the invoke's <c>replyToId</c>). It must be the proposal's ORIGINAL card:
/// a copy of the card data posted elsewhere does not count.
/// </param>
/// <param name="ClickerName">Display name from the Activity. Shown on the approved card, NEVER used to authorize anything.</param>
public sealed record CardClick(
    string ProposalId,
    ThreadKey Thread,
    string? ClickerObjectId,
    string? CardMessageId,
    string? ClickerName = null);
