namespace PlanSync.Contracts;

/// <summary>
/// A click on a button of a proposal card, as the Teams adapter reports it after authenticating the invoke.
/// The card only carries the proposal ID and the action; who clicked and in which thread come from the Activity, never from the card.
/// </summary>
/// <param name="ProposalId">The opaque proposal reference found in the card's data.</param>
/// <param name="Thread">The thread the click ARRIVED in (from the Activity), which must be the thread of the proposal.</param>
/// <param name="ClickerObjectId">Entra object ID of the person who clicked, from the authenticated Activity.</param>
public sealed record CardClick(string ProposalId, ThreadKey Thread, string? ClickerObjectId);
