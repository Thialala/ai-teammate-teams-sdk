using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>
/// A proposal as it was shown to the thread. It is immutable: the trusted values live server-side and the card
/// only carries an opaque <see cref="ProposalId"/> plus an action verb ("review" or "approve").
/// </summary>
/// <param name="CardId">ID of the shared card message, used to verify that a click comes from the original card.</param>
/// <param name="DocumentVersion">Version of the Word file the comparison was made against.</param>
/// <param name="EvidenceRevisions">Revision of every source message, so an edit or deletion invalidates the proposal.</param>
public sealed record ChangeProposal(
    string ProposalId,
    ThreadAddress Thread,
    string CardId,
    string DriveId,
    string ItemId,
    string DocumentVersion,
    ImmutableArray<string> EvidenceRevisions,
    ImmutableArray<PlanChange> Changes,
    DateTimeOffset ExpiresAt);

/// <summary>Life cycle of a proposal. Only <see cref="Pending"/> can move to <see cref="Applying"/>, and only once.</summary>
public enum ProposalState
{
    Pending,
    Applying,
    Applied,
    Invalidated,
    Expired,
}
