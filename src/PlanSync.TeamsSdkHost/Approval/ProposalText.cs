using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

/// <summary>
/// The words of a proposal, built from verified data only. The Adaptive Card that carries them is built in P8.
/// All texts are in English, like the Teams demo.
/// </summary>
public static class ProposalText
{
    public const string Updated = "Launch plan updated.";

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
        => [.. changes.Select(c => $"{c.Label}: {c.Current} → {c.Proposed}")];

    /// <summary>
    /// The messages "Review changes" shows: first those that STATE a value, then the ones that only confirm.
    /// (Order of first appearance, no duplicates.)
    /// </summary>
    public static ImmutableArray<string> CitedMessageIds(IEnumerable<PlanChange> changes)
    {
        PlanChange[] list = [.. changes];
        return [.. list.SelectMany(c => c.SourceMessageIds).Concat(list.SelectMany(c => c.ConfirmationMessageIds)).Distinct()];
    }
}
