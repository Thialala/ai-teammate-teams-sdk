using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>
/// A proposal as it was shown to the thread. It is immutable: the trusted values live server-side and the card
/// only carries an opaque <see cref="ProposalId"/> plus an action verb ("review" or "approve").
/// </summary>
/// <param name="CardId">ID of the shared card message, used to verify that a click comes from the original card. Null until posted.</param>
/// <param name="DocumentVersion">Version of the Word file the comparison was made against.</param>
/// <param name="EvidenceRevisions">
/// One entry "messageId=revision" for every source and confirmation message, so an edit or a deletion invalidates the proposal.
/// </param>
/// <param name="ChangeSetKey">Canonical fingerprint of the changes AND the document version, used to suppress duplicates.</param>
/// <param name="DocumentUrl">Where people open the plan (from the snapshot the proposal was made against). Null when unknown.</param>
public sealed record ChangeProposal(
    string ProposalId,
    ThreadAddress Thread,
    string? CardId,
    string DriveId,
    string ItemId,
    string DocumentVersion,
    ImmutableArray<string> EvidenceRevisions,
    ImmutableArray<PlanChange> Changes,
    string ChangeSetKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    Uri? DocumentUrl = null);

/// <summary>Life cycle of a proposal. Only <see cref="Pending"/> can move to <see cref="Applying"/>, and only once.</summary>
public enum ProposalState
{
    Pending,
    Applying,
    Applied,
    Invalidated,
    Expired,
}
