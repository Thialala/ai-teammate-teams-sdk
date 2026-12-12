namespace PlanSync.Contracts;

/// <summary>
/// Identifies one conversation thread (a root message "L1" and all of its replies "L2").
/// This is the key used for every piece of shared state (proposals, duplicate suppression, serialization).
/// It is built ONLY from trusted, authenticated Activity data, never from message text, card input or model output.
/// </summary>
/// <remarks>
/// <c>conversation.id</c> is deliberately absent: it is opaque and must be reused as-is by the transport,
/// never parsed. The thread is identified by the validated channel ID and the root message ID
/// (<c>channelData.replyChain.id</c>).
/// </remarks>
public readonly record struct ThreadKey(
    string AppId,
    string TenantId,
    string TeamId,
    string ChannelId,
    string RootMessageId);

/// <summary>
/// Where a reply must be posted: the thread key plus the regional service URL that was authenticated on the
/// inbound Activity. The service URL is needed to answer outside the original turn (delayed replies).
/// </summary>
public sealed record ThreadAddress(
    string AppId,
    string TenantId,
    string TeamId,
    string ChannelId,
    string RootMessageId,
    Uri ServiceUrl)
{
    /// <summary>The key under which all shared state for this thread is stored.</summary>
    public ThreadKey Key => new(AppId, TenantId, TeamId, ChannelId, RootMessageId);
}
