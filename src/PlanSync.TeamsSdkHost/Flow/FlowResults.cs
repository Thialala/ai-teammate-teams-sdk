using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Progress;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>What the agent did with one incoming message. Anything other than <see cref="Proposal"/> is invisible to the thread.</summary>
public enum FlowOutcome
{
    /// <summary>Nothing to say. This is the normal case, and the one that matters most.</summary>
    Silent,

    /// <summary>The thread is ambiguous, contradictory or cannot be read reliably: say nothing rather than guess.</summary>
    Abstain,

    /// <summary>A proposal was posted in the thread.</summary>
    Proposal,

    /// <summary>A pending proposal stopped being valid (cancelled, contradicted or its evidence changed).</summary>
    Invalidate,
}

/// <summary>Why. Codes only (no thread or plan content), so they are safe to log and to count.</summary>
public enum FlowReason
{
    // Silent
    OutOfScope,
    NotTriggered,
    NoDifference,
    AlreadyProposed,
    OldDecisionResurfacing,

    /// <summary>Someone pressed Stop on the progress indicator: the run stopped and published nothing.</summary>
    StoppedByUser,

    // Abstain
    ThreadNotReliable,
    PlanNotReadable,
    ExtractionFailed,
    Conflicting,
    ThreadChangedBeforePublishing,

    // Proposal
    Proposed,

    // Invalidate
    PendingProposalInvalidated,
}

/// <param name="Proposal">The proposal that was created (or that already existed, for <see cref="FlowReason.AlreadyProposed"/>).</param>
/// <param name="InvalidatedProposalIds">The pending proposals this message made invalid.</param>
/// <param name="Progress">How the progress indicator of this run ended (P7).</param>
/// <param name="ProgressIssue">Why the native indicator was not available, as an exception type (degraded mode only).</param>
public sealed record FlowResult(
    FlowOutcome Outcome,
    FlowReason Reason,
    ChangeProposal? Proposal = null,
    ImmutableArray<string> InvalidatedProposalIds = default,
    ProgressOutcome Progress = ProgressOutcome.NotRequested,
    string? ProgressIssue = null);

public enum ApprovalOutcome
{
    /// <summary>One new version of the document was written.</summary>
    Written,

    /// <summary>The click was not allowed or was not the first one; nothing changed. See <see cref="ApprovalResult.Verdict"/>.</summary>
    Refused,

    /// <summary>The write switch is off: the app is proposal-only. The proposal stays pending.</summary>
    WritesDisabled,

    /// <summary>A last check failed or the document refused: the proposal is now invalid and nothing was written.</summary>
    Invalidated,

    /// <summary>The last check could not be completed (for example the model was unreachable): nothing was written, the approver may retry.</summary>
    NotVerifiable,

    /// <summary>
    /// The file is open for editing in Word (or checked out), so SharePoint refused the write (423): nothing was written.
    /// The proposal is pending again; the card asks to close the plan and approve again.
    /// </summary>
    Locked,

    /// <summary>
    /// Nobody knows whether the file was replaced (the write's answer was lost and reading the file could not tell).
    /// The proposal is never retried; the card asks a person to check the file's version history.
    /// </summary>
    Uncertain,
}

/// <param name="ConfirmationPosted">"Launch plan updated." was posted in the thread (only after a verified write).</param>
/// <param name="CardUpdated">The original card now shows "Approved" for everyone (only after a verified write).</param>
public sealed record ApprovalResult(
    ApprovalOutcome Outcome,
    ClickVerdict? Verdict = null,
    InvalidationReason? Reason = null,
    bool ConfirmationPosted = false,
    bool CardUpdated = false);

public enum ReviewOutcome
{
    /// <summary>The review (each change with its quoted messages, and the link to the plan) is in the thread.</summary>
    Posted,

    /// <summary>The click was refused (wrong thread, wrong card, unknown proposal): nothing is shown.</summary>
    Refused,

    /// <summary>Somebody already asked: the review is in the thread (or on its way). Nothing is read again.</summary>
    AlreadyRequested,

    /// <summary>A cited message changed or disappeared: the proposal is no longer valid, and its card says so.</summary>
    Invalidated,

    /// <summary>The thread could not be read just now: nothing was posted, another click may try again.</summary>
    NotVerifiable,
}

/// <summary>What "Review changes" did. Read-only for the plan: it never reads nor writes the document.</summary>
public sealed record ReviewResult(ReviewOutcome Outcome, ClickVerdict Verdict = ClickVerdict.Allowed);
