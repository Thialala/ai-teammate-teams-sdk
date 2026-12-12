using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>Who wrote a message, as far as the trusted platform data tells us. Only internal members are ever analysed.</summary>
public enum SenderKind
{
    InternalMember,
    Guest,
    External,
    Bot,

    /// <summary>"Sam was added to the channel": a system event, never a person.</summary>
    System,
}

/// <summary>A message of the authorized thread window, as the Context module hands it to the rest of the app.</summary>
/// <param name="Id">Teams/Graph message ID. These IDs are the only valid "evidence" references.</param>
/// <param name="AuthorObjectId">Entra object ID of the sender (null for system events).</param>
/// <param name="Revision">
/// Changes whenever the message is edited. Stored with a proposal so that an edit or a deletion can invalidate it.
/// </param>
public sealed record ThreadMessage(
    string Id,
    bool IsRoot,
    SenderKind Sender,
    string? AuthorObjectId,
    string Text,
    DateTimeOffset CreatedAt,
    string Revision,
    bool IsDeleted = false);

/// <summary>How firmly a participant stated a change. Only <see cref="Explicit"/> can lead to a proposal.</summary>
public enum DecisionStatus
{
    /// <summary>"We need to move the beta launch to November 10."</summary>
    Explicit,

    /// <summary>A hypothesis, a question or a conditional: never enough to propose anything.</summary>
    Ambiguous,

    /// <summary>"Cancel that change." Cancels the earlier candidates for the same field.</summary>
    Withdrawn,
}

/// <summary>
/// What the extraction model is allowed to return: a candidate, NOT a decision.
/// C# verifies every field of it (source messages must exist, the value must appear in them, the field must be known).
/// </summary>
public sealed record DecisionCandidate(
    string Field,
    string? ProposedValue,
    ImmutableArray<string> SourceMessageIds,
    DecisionStatus Status);

/// <summary>One verified difference between the plan and the conversation, computed in C# (never by the model).</summary>
/// <param name="SourceMessageIds">Messages that STATE the new value (their text contains it).</param>
/// <param name="ConfirmationMessageIds">
/// Other messages the model cited, typically "Agreed". They never prove a value on their own,
/// but the review shows them next to the sources.
/// </param>
public sealed record PlanChange(
    string FieldKey,
    string Label,
    string Current,
    string Proposed,
    ImmutableArray<string> SourceMessageIds,
    ImmutableArray<string> ConfirmationMessageIds);
