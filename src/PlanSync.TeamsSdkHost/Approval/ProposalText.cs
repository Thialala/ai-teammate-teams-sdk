using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

/// <summary>
/// Every word PlanSync shows about a proposal, built from verified data only. The cards that carry them are built by
/// <see cref="ProposalCards"/>. All texts are in English, like the Teams demo.
/// </summary>
public static class ProposalText
{
    public const string CardTitle = "Launch plan updates";

    public const string ReviewTitle = "Review of the suggested launch plan updates";

    public const string Updated = "Launch plan updated.";

    public const string OpenPlan = "Open the launch plan";

    // ---- Notes shown on the proposal card (everyone in the thread sees them) ----------------------------------------

    public const string ApproveUnavailable = "Approve is unavailable: PlanSync can only suggest updates for now.";

    public const string Applying = "Approved. PlanSync is checking the thread and the plan before updating it.";

    public const string RetryAfterFailedCheck = "PlanSync could not check the thread or the plan just now. Nothing was updated. Select Approve to try again.";

    public const string RetryWhenClosed = "The launch plan is open for editing, so it could not be updated. Nothing was updated. Close it in Word, then select Approve again in a minute.";

    public const string OutcomeUncertain = "PlanSync could not confirm whether the launch plan was updated. Check the file's version history.";

    public const string Expired = "This proposal expired. Mention PlanSync to check the thread again.";

    // ---- Private answers to a click (only the person who clicked sees them) -----------------------------------------

    public const string NotAvailableHere = "This action is not available here.";

    public const string OnlyApprovers = "Only the plan's approvers can approve these updates.";

    public const string NoLongerApprovable = "This proposal can no longer be approved.";

    public const string NoLongerReviewable = "This proposal is no longer valid.";

    public const string ApprovalReceived = "Approval received. PlanSync is checking the thread and the plan before updating it.";

    public const string ReviewPosting = "PlanSync is posting the review in this thread.";

    public const string ReviewAlreadyPosted = "The review is already in this thread.";

    public const string Busy = "PlanSync is busy in this thread. Try again in a moment.";

    public const string AlreadyReceived = "Your selection was already received.";

    public const string ClickFailed = "PlanSync could not handle this selection. Nothing was changed. Try again in a moment.";

    private static readonly string[] CountWords = ["no", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    /// <summary>"I found two differences between this discussion and the launch plan."</summary>
    public static string Announcement(int changeCount)
    {
        string count = changeCount < CountWords.Length ? CountWords[changeCount] : changeCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string noun = changeCount == 1 ? "difference" : "differences";
        return $"I found {count} {noun} between this discussion and the launch plan.";
    }

    /// <summary>One line per change: "Beta launch: November 3 → November 10".</summary>
    public static ImmutableArray<string> ChangeLines(IEnumerable<PlanChange> changes)
        => [.. changes.Select(ChangeLine)];

    public static string ChangeLine(PlanChange change) => $"{change.Label}: {change.Current} → {change.Proposed}";

    /// <summary>
    /// The messages "Review changes" shows: first those that STATE a value, then the ones that only confirm.
    /// (Order of first appearance, no duplicates.)
    /// </summary>
    public static ImmutableArray<string> CitedMessageIds(IEnumerable<PlanChange> changes)
    {
        PlanChange[] list = [.. changes];
        return [.. list.SelectMany(c => c.SourceMessageIds).Concat(list.SelectMany(c => c.ConfirmationMessageIds)).Distinct()];
    }

    /// <summary>Why a proposal card no longer offers Approve. Shown to everyone in the thread, so it names no person and no value.</summary>
    public static string NoLongerValid(InvalidationReason reason) => reason switch
    {
        InvalidationReason.SourceChanged => "A message this proposal relies on was edited or deleted. Nothing was updated. Mention PlanSync to check the thread again.",
        InvalidationReason.Withdrawn => "The thread cancelled this change. Nothing was updated.",
        InvalidationReason.Conflicting => "The thread no longer agrees on this change. Nothing was updated.",
        InvalidationReason.DocumentChanged => "The plan changed since this proposal. Nothing was updated. Mention PlanSync to check the thread again.",
        InvalidationReason.Superseded => "A newer proposal replaced this one.",
        InvalidationReason.WriteRefused => "The launch plan could not be updated: the file is protected or no longer shared with PlanSync.",
        InvalidationReason.NoLongerSupported => "The thread no longer leads to exactly these changes. Nothing was updated.",
        _ => "This proposal is no longer valid. Nothing was updated.",
    };

    /// <summary>The private answer to an Approve click that the verifier refused. It never reveals more than the clicker may know.</summary>
    public static string Refusal(ClickVerdict verdict) => verdict switch
    {
        ClickVerdict.NotAnApprover => OnlyApprovers,
        ClickVerdict.UnknownProposal or ClickVerdict.Expired => Expired, // a restart forgets proposals: for people, they expired
        ClickVerdict.NotPending => NoLongerApprovable,
        _ => NotAvailableHere, // wrong thread or wrong card: nothing about the proposal is said
    };

    /// <summary>The private answer to a "Review changes" click that cannot be served.</summary>
    public static string ReviewRefusal(ClickVerdict verdict) => verdict switch
    {
        ClickVerdict.UnknownProposal or ClickVerdict.Expired => Expired,
        ClickVerdict.NotPending => NoLongerReviewable,
        _ => NotAvailableHere,
    };
}
