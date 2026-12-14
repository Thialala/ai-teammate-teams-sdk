using System.Collections.Immutable;
using System.Text;

namespace PlanSync.Contracts;

/// <summary>What the agent says in a thread: always text, optionally an Adaptive Card (as JSON).</summary>
/// <param name="Text">
/// Plain lines separated by '\n'. This is the form tests and the rest of the app read. When there is a card, the text is
/// the same content without layout, and Teams receives the card alone.
/// </param>
/// <param name="AdaptiveCardJson">The Adaptive Card to post (built by <c>ProposalCards</c> only, never from free text).</param>
public sealed record ReplyPayload(string Text, string? AdaptiveCardJson = null)
{
    /// <summary>
    /// The text as Teams must receive it, to be sent with <c>textFormat = extendedmarkdown</c>. Only the Teams adapters use it.
    ///   - Each non-empty line becomes its own paragraph. In Teams' default format a line break is only a space
    ///     (seen on the tenant in P7: "November 10 Pilot regions" on one line).
    ///   - Every ASCII punctuation character is escaped with a backslash (CommonMark). The values come from a conversation
    ///     and from the plan, so none of them may turn into formatting, a link, math or HTML in the agent's answer.
    /// </summary>
    public string ForTeams => string.Join("\n\n", Text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).Select(EscapeMarkdown));

    private static string EscapeMarkdown(string line)
    {
        StringBuilder escaped = new(line.Length + 8);
        foreach (char c in line)
        {
            if (char.IsAscii(c) && (char.IsPunctuation(c) || char.IsSymbol(c)))
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }
}

/// <summary>
/// Posts replies INSIDE a thread (always at level L2 under the root). The server decides the address, never the model.
/// An implementation must refuse, and never fall back to a new top-level post, when the address cannot be verified.
/// </summary>
public interface IThreadReplyTransport
{
    /// <param name="idempotencyKey">Lets an implementation drop a duplicate delivery of the same reply.</param>
    /// <returns>The ID of the posted message (it becomes the card ID of a proposal).</returns>
    Task<string> ReplyAsync(ThreadAddress target, ReplyPayload content, string idempotencyKey, CancellationToken ct);

    /// <summary>
    /// Replaces, for everyone, the content of a message the agent posted in this thread (a proposal card that becomes
    /// "Approved" or "no longer valid"). Never retried by the transport: a failed update is reported to the caller.
    /// </summary>
    Task UpdateAsync(ThreadAddress target, string messageId, ReplyPayload content, CancellationToken ct);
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

/// <summary>
/// Teams refused an Adaptive Card as the answer that closes the plan (HTTP 400): nothing was posted and the plan is still
/// open. The caller closes it with the announcement in text, then sends the card once in the same thread (guide §6).
/// </summary>
public sealed class ProgressCardRefusedException(Exception? inner = null)
    : Exception("Teams did not accept a card as the plan's final answer. Nothing was posted.", inner);
