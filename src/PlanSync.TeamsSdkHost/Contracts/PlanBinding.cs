using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>
/// The one and only binding between a pilot channel and the Word plan it may talk about.
/// Everything here is validated OUTSIDE the model: tenant, Graph team GUID, Teams channel ID, drive and item IDs,
/// and the Entra object IDs of the people allowed to approve. Display names are never used for authorization.
/// </summary>
public sealed record PlanBinding(
    string TenantId,
    string TeamId,
    string ChannelId,
    string DriveId,
    string ItemId,
    ImmutableArray<string> ApproverObjectIds)
{
    /// <summary>The allow-list part of the binding: the one channel the agent may look at.</summary>
    public ChannelScope Scope => new(TenantId, TeamId, ChannelId);
}

/// <summary>
/// The allow-list: ONE tenant, ONE team, ONE channel. RSC lets Teams deliver the messages of every standard channel
/// of the team; everything outside this scope is dropped before any Graph read, model call or content logging.
/// </summary>
/// <param name="TeamId">Graph team ID: the Microsoft 365 group GUID (<c>channelData.team.aadGroupId</c>), not the "19:..." Teams ID.</param>
/// <param name="ChannelId">Teams channel ID ("19:...@thread.tacv2"); Teams and Graph use the same value.</param>
public sealed record ChannelScope(string TenantId, string TeamId, string ChannelId);

/// <summary>One row of the Field | Value table of the plan, as read from the document.</summary>
/// <param name="Key">Normalized, stable identifier of the field (for example "beta-launch").</param>
/// <param name="Label">The label exactly as written in the document (for example "Beta launch").</param>
/// <param name="RawValue">The value exactly as written in the document (for example "November 3").</param>
public sealed record PlanField(string Key, string Label, string RawValue);

/// <summary>
/// What C# knows about the document at a given moment: its identity, its version and its fields.
/// The model never provides any of this.
/// </summary>
/// <param name="VersionId">SharePoint version label or eTag, whichever the store exposes.</param>
/// <param name="WebUrl">Where people open the file (Graph <c>webUrl</c>), shown by Review and after an update. Null when unknown.</param>
public sealed record PlanDocumentSnapshot(
    string DriveId,
    string ItemId,
    string VersionId,
    ImmutableArray<PlanField> Fields,
    Uri? WebUrl = null);
