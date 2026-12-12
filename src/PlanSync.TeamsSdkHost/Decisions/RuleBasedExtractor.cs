using System.Collections.Immutable;
using System.Text.RegularExpressions;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// A deterministic STAND-IN for the language model, written with plain English rules.
///
/// It exists so that everything around the model (verification, approval, writing) can be tested offline,
/// for free and with identical results on every run. It is NOT a measure of what a real model can do:
/// it is deliberately simple and was shaped by the benchmark cases, so a good score here proves that the
/// pipeline works, never that the extraction is good. Model quality is measured only by live runs (mode "live-model").
///
/// Same contract as the real extractor: it receives field LABELS and messages, and returns candidates.
/// </summary>
public sealed partial class RuleBasedExtractor : IDecisionExtractor
{
    // A sentence that asks, supposes or suggests is never a decision.
    [GeneratedRegex(@"\?|\b(?:if|what if|should|could|would|might|maybe|perhaps|whether|suppose|propose|suggest|how about|why not)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hedge();

    // A sentence that states something as decided or required.
    [GeneratedRegex(@"\b(?:need(?:s)? to|must|will|moves?|moved|moving|stays?|stayed|remains?|limit(?:ed)?|decided|decision|push(?:ed)?|shift(?:ed)?|is now|are now)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Decided();

    [GeneratedRegex(@"\b(?:cancel(?:led|ed)? (?:that|this|the)|scrap that|never ?mind|disregard (?:that|this)|forget (?:that|this)|on second thought|call (?:it|that) off)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cancellation();

    [GeneratedRegex(@"^\s*(?:agreed|looks right|looks good|sounds good|confirmed|yes|ok(?:ay)?|approved|\+1|lgtm)\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareConfirmation();

    [GeneratedRegex(@"""[^""]*""|“[^”]*”")]
    private static partial Regex QuotedSpan();

    // Cut after . ! ? when a new sentence starts (a capital letter): "Nov. 10" stays in one piece.
    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z""“@(])")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\s*(?:,|;|\band\b|\bwith\b)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseBreak();

    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    public Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct)
    {
        List<Candidate> all = [];
        List<Candidate> stillStanding = []; // explicit candidates that nobody has cancelled yet
        string? lastField = null;

        foreach (ExtractionMessage message in request.Messages)
        {
            string text = QuotedSpan().Replace(message.Text, " "); // a quotation is someone else's words, not a decision

            foreach (string sentence in SentenceBreak().Split(text))
            {
                if (Cancellation().IsMatch(sentence))
                {
                    foreach (string field in stillStanding.Select(c => c.Field).Distinct())
                    {
                        all.Add(new Candidate(field, null, [message.Id], DecisionStatus.Withdrawn));
                    }

                    stillStanding.Clear();
                    continue;
                }

                if (BareConfirmation().IsMatch(sentence))
                {
                    // "Agreed" decides nothing, but it is evidence for the decisions stated before it.
                    stillStanding.ForEach(c => c.Sources.Add(message.Id));
                    continue;
                }

                DecisionStatus? status = Hedge().IsMatch(sentence) ? DecisionStatus.Ambiguous
                    : Decided().IsMatch(sentence) ? DecisionStatus.Explicit
                    : null;
                if (status is null)
                {
                    continue;
                }

                foreach (string clause in ClauseBreak().Split(sentence))
                {
                    string? field = FieldMentionedIn(clause, request.FieldLabels)
                                    ?? (RefersToPreviousSubject(clause) ? lastField : null);
                    if (field is null)
                    {
                        continue;
                    }

                    lastField = field;
                    string? value = ValueMentionedIn(clause);
                    if (value is null)
                    {
                        continue;
                    }

                    Candidate candidate = new(field, value, [message.Id], status.Value);
                    all.Add(candidate);
                    if (status == DecisionStatus.Explicit)
                    {
                        stillStanding.Add(candidate);
                    }
                }
            }
        }

        ImmutableArray<DecisionCandidate> candidates =
        [
            .. all.Select(c => new DecisionCandidate(c.Field, c.Value, [.. c.Sources.Distinct()], c.Status)),
        ];
        return Task.FromResult(new ExtractionResult(candidates, ModelUsage.None));
    }

    /// <summary>A field is mentioned when every word of its label is in the clause ("two pilot regions" mentions "Pilot regions").</summary>
    private static string? FieldMentionedIn(string clause, ImmutableArray<string> labels)
    {
        HashSet<string> words = [.. Word().Matches(clause).Select(m => Stem(m.Value))];
        return labels.FirstOrDefault(label => Word().Matches(label).All(w => words.Contains(Stem(w.Value))));
    }

    private static string Stem(string word) => word.ToLowerInvariant().TrimEnd('s');

    private static bool RefersToPreviousSubject(string clause)
        => Word().Matches(clause).Any(w => w.Value.Equals("it", StringComparison.OrdinalIgnoreCase));

    /// <summary>The value stated in a clause: a date if there is one, otherwise a number. Numbers in words become digits.</summary>
    private static string? ValueMentionedIn(string clause)
    {
        if (PlanValues.Dates(clause) is [var date, ..])
        {
            return clause.Substring(date.Index, date.Length);
        }

        return PlanValues.Numbers(clause) is [var number, ..] ? number.Value.Display : null;
    }

    private sealed record Candidate(string Field, string? Value, List<string> Sources, DecisionStatus Status);
}
