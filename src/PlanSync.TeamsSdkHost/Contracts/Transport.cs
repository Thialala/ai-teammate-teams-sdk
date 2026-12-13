using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>What the agent says in a thread: always text, optionally an Adaptive Card (as JSON).</summary>
public sealed record ReplyPayload(string Text, string? AdaptiveCardJson = null);

/// <summary>
/// Posts replies INSIDE a thread (always at level L2 under the root). The server decides the address, never the model.
/// An implementation must refuse, and never fall back to a new top-level post, when the address cannot be verified.
/// </summary>
public interface IThreadReplyTransport
{
    /// <param name="idempotencyKey">Lets an implementation drop a duplicate delivery of the same reply.</param>
    /// <returns>The ID of the posted message (it becomes the card ID of a proposal).</returns>
    Task<string> ReplyAsync(ThreadAddress target, ReplyPayload content, string idempotencyKey, CancellationToken ct);
}

public enum StepState
{
    Proposed,
    Active,
    Completed,
}

/// <summary>A link shown under a completed step (Teams allows sources only on completed steps).</summary>
public sealed record SourceLink(string Title, Uri Url);

/// <summary>
/// One line of the Teams progress indicator.
/// <see cref="Id"/> never changes for a logical step; <see cref="Version"/> increases by 1 on every change.
/// </summary>
public sealed record ProgressStep(
    string Id,
    int Version,
    string Title,
    StepState State,
    string? Description = null,
    ImmutableArray<SourceLink> Sources = default);

/// <summary>
/// Visible progress for ONE triggering message. Every step shown must correspond to real work.
/// The plan must always end in exactly one terminal call: Complete, Stop or Fail (or be cancelled by the user's Stop).
/// Any call may throw <see cref="ProgressStoppedException"/>: the plan is over (someone pressed Stop), nothing more may be sent.
/// </summary>
public interface IProgressPlan
{
    Task StartAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct);

    Task UpdateAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct);

    /// <summary>Ends the plan with the final answer (the indicator turns into "Completed steps").</summary>
    /// <returns>The ID of the posted answer (it becomes the card ID of a proposal).</returns>
    Task<string> CompleteAsync(ReplyPayload finalAnswer, CancellationToken ct);

    /// <summary>Nothing to propose: the indicator disappears silently.</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>A processing error occurred: no plan may stay orphaned.</summary>
    Task FailAsync(CancellationToken ct);
}

/// <summary>
/// Teams refused a progress update because the plan is already over: usually someone pressed Stop
/// (HTTP 409 <c>PlanConflict</c>). The rule: stop the work, publish nothing, never retry.
/// </summary>
public sealed class ProgressStoppedException(Exception? inner = null)
    : Exception("The progress plan was stopped (Teams answered PlanConflict). Nothing more is sent for this message.", inner);
