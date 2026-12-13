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

/// <summary>Why a thread read stopped short. Content-free on purpose: it is safe to log and to count.</summary>
public enum ThreadReadIssue
{
    /// <summary>No access token could be obtained for the app's own identity.</summary>
    NoToken,

    /// <summary>Graph answered 401: the token was refused.</summary>
    Unauthorized,

    /// <summary>Graph answered 403: this identity has no consent for this team (RSC not granted, or another app).</summary>
    Forbidden,

    /// <summary>Graph answered 404: the team, the channel or the root message does not exist for this identity.</summary>
    NotFound,

    /// <summary>Graph answered 429 or 503 and asked to wait longer than the budget allows.</summary>
    Throttled,

    /// <summary>The thread has more reply pages than the budget allows.</summary>
    PageBudgetExhausted,

    /// <summary>Anything else: unexpected status, malformed answer, network error, paging link outside Graph.</summary>
    Unexpected,
}

/// <summary>The raw result of reading ONE thread (root and replies). No filtering has happened yet.</summary>
/// <param name="IsComplete">False when the reader hit its page or throttling budget before the end of the thread.</param>
/// <param name="Issue">Why the read is incomplete, when the reader knows it (null for a complete read).</param>
public sealed record ThreadWindow(ImmutableArray<ThreadMessage> Messages, bool IsComplete, ThreadReadIssue? Issue = null);

/// <summary>
/// Reads one thread. The real implementation calls Graph (root, then paged replies; never a channel listing).
/// Every call counts as a Graph call in the measurements.
/// </summary>
public interface IThreadReader
{
    Task<ThreadWindow> ReadAsync(ThreadKey thread, CancellationToken ct);
}
