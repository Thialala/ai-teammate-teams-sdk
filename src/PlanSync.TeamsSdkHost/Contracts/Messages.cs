using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>Where a message was posted. Only a standard channel is in scope for the pilot.</summary>
public enum ConversationKind
{
    StandardChannel,
    PrivateChannel,
    SharedChannel,
    GroupChat,
    PersonalChat,
}

/// <summary>
/// What the Teams adapter tells the business flow about one inbound message, after reading the AUTHENTICATED activity.
/// Nothing here comes from message text or from the model. (The Teams module builds it from a real Activity in P3 to P5.)
/// </summary>
/// <param name="Thread">Tenant, team, channel and root of the thread the message belongs to.</param>
/// <param name="MessageId">The message that triggered the flow.</param>
/// <param name="MentionsThisAgent">True only for a genuine mention of THIS agent (not just the text "@PlanSync").</param>
public sealed record IncomingMessage(
    ThreadAddress Thread,
    string MessageId,
    ConversationKind Conversation,
    SenderKind Sender,
    string? SenderObjectId,
    bool MentionsThisAgent);

/// <summary>The raw result of reading ONE thread (root and replies). No filtering has happened yet.</summary>
/// <param name="IsComplete">False when the reader hit its page or throttling budget before the end of the thread.</param>
public sealed record ThreadWindow(ImmutableArray<ThreadMessage> Messages, bool IsComplete);

/// <summary>
/// Reads one thread. The real implementation calls Graph (root, then paged replies; never a channel listing).
/// Every call counts as a Graph call in the measurements.
/// </summary>
public interface IThreadReader
{
    Task<ThreadWindow> ReadAsync(ThreadKey thread, CancellationToken ct);
}
