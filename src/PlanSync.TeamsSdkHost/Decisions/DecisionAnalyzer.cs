using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>Why a candidate returned by the extractor was thrown away. Codes only: never the value that was rejected.</summary>
public enum RejectionCode
{
    /// <summary>The field is not in the plan table.</summary>
    UnknownField,

    /// <summary>A cited message does not exist in the authorized thread window (or no message was cited).</summary>
    InvalidSources,

    /// <summary>No value, or a value that is not of the kind of the field (a date in a number field...).</summary>
    ValueNotParsable,

    /// <summary>None of the cited messages actually contains the proposed value.</summary>
    ValueNotInSources,

    /// <summary>The plan value has a year and the participants gave none: we do not invent one.</summary>
    YearMissing,
}

public readonly record struct Rejection(RejectionCode Code, string? FieldKey);

/// <summary>
/// The verified outcome of comparing a thread with the plan.
/// </summary>
/// <param name="Changes">Fields whose settled value differs from the plan, in the order of the plan table.</param>
/// <param name="WithdrawnFieldKeys">Fields where a decision was stated and then cancelled.</param>
/// <param name="ConflictingFieldKeys">Fields where participants state different explicit values and nothing settles it.</param>
public sealed record AnalysisResult(
    ImmutableArray<PlanChange> Changes,
    ImmutableArray<string> WithdrawnFieldKeys,
    ImmutableArray<string> ConflictingFieldKeys,
    ImmutableArray<Rejection> Rejections);

/// <summary>
/// The heart of the app: it turns what a model SUGGESTED into what C# can VERIFY.
/// The model proposes candidates; this class keeps one only if every claim can be checked against the thread and the plan:
/// the field exists, the cited messages exist, one of them really contains the value, and the value has the kind of the field.
/// The comparison with the current plan value is plain code, never a model judgement.
/// </summary>
public static class DecisionAnalyzer
{
    public static AnalysisResult Analyze(
        PlanDocumentSnapshot plan,
        IReadOnlyList<ThreadMessage> messages,
        IEnumerable<DecisionCandidate> candidates)
    {
        Dictionary<string, PlanField> fieldsByKey = plan.Fields.ToDictionary(f => f.Key);
        Dictionary<string, int> positionById = messages.Select((m, i) => (m.Id, i)).ToDictionary(x => x.Id, x => x.i);
        Dictionary<string, ThreadMessage> messageById = messages.ToDictionary(m => m.Id);

        List<Rejection> rejections = [];
        Dictionary<string, List<Statement>> statementsByField = [];
        Dictionary<string, int> lastWithdrawalByField = [];

        foreach (DecisionCandidate candidate in candidates)
        {
            string key = PlanFieldKey.From(candidate.Field);
            if (!fieldsByKey.TryGetValue(key, out PlanField? field))
            {
                rejections.Add(new Rejection(RejectionCode.UnknownField, null));
                continue;
            }

            if (candidate.Status == DecisionStatus.Ambiguous)
            {
                continue; // questions, hypotheses, conditionals: never enough, and they cancel nothing
            }

            string[] sources = [.. candidate.SourceMessageIds.Distinct()];
            if (sources.Length == 0 || sources.Any(id => !positionById.ContainsKey(id)))
            {
                rejections.Add(new Rejection(RejectionCode.InvalidSources, key));
                continue;
            }

            if (candidate.Status == DecisionStatus.Withdrawn)
            {
                int position = sources.Max(id => positionById[id]);
                lastWithdrawalByField[key] = Math.Max(position, lastWithdrawalByField.GetValueOrDefault(key, -1));
                continue;
            }

            ValueKind kind = PlanValues.KindOf(field.RawValue);
            if (candidate.ProposedValue is null || !PlanValues.TryParse(kind, candidate.ProposedValue, out PlanValue proposed))
            {
                rejections.Add(new Rejection(RejectionCode.ValueNotParsable, key));
                continue;
            }

            // Only messages that really contain the value can prove it; the others the model cited are confirmations.
            string[] stating = [.. sources.Where(id => PlanValues.Mentions(proposed, messageById[id].Text))];
            if (stating.Length == 0)
            {
                rejections.Add(new Rejection(RejectionCode.ValueNotInSources, key));
                continue;
            }

            if (!statementsByField.TryGetValue(key, out List<Statement>? list))
            {
                statementsByField[key] = list = [];
            }

            list.Add(new Statement(proposed, stating, [.. sources.Except(stating)], stating.Max(id => positionById[id])));
        }

        List<PlanChange> changes = [];
        List<string> withdrawn = [];
        List<string> conflicting = [];

        foreach (PlanField field in plan.Fields)
        {
            statementsByField.TryGetValue(field.Key, out List<Statement>? statements);
            statements ??= [];
            int lastWithdrawal = lastWithdrawalByField.GetValueOrDefault(field.Key, -1);

            // A withdrawal cancels the statements made BEFORE it. A statement in the same message ("Cancel that, use X") survives.
            Statement[] alive = [.. statements.Where(s => s.Position >= lastWithdrawal)];
            bool cancelledSomething = statements.Any(s => s.Position < lastWithdrawal);

            // A withdrawal that cancels nothing, yet sits in the very message that states a value, is most likely a
            // withdrawal that cites the decision instead of the message that cancels it. We cannot tell, so we abstain.
            if (!cancelledSomething && statements.Any(s => s.Position == lastWithdrawal))
            {
                conflicting.Add(field.Key);
                continue;
            }

            List<Group> groups = MergeSameValues(alive);
            if (groups.Count == 0)
            {
                if (cancelledSomething)
                {
                    withdrawn.Add(field.Key);
                }

                continue;
            }

            if (groups.Count > 1)
            {
                conflicting.Add(field.Key);
                continue;
            }

            PlanValue? current = PlanValues.TryParse(PlanValues.KindOf(field.RawValue), field.RawValue, out PlanValue parsed) ? parsed : null;
            PlanValue newValue = groups[0].Value;
            if (current is not null && current.Matches(newValue))
            {
                continue; // the thread agrees with the plan: nothing to change
            }

            if (current is DateValue { Year: not null } && newValue is DateValue { Year: null })
            {
                rejections.Add(new Rejection(RejectionCode.YearMissing, field.Key));
                continue;
            }

            string[] sources = InWindowOrder(groups[0].Sources, positionById);
            string[] confirmations = InWindowOrder(groups[0].Confirmations.Except(sources), positionById);
            changes.Add(new PlanChange(field.Key, field.Label, field.RawValue, newValue.Display, [.. sources], [.. confirmations]));
        }

        return new AnalysisResult([.. changes], [.. withdrawn], [.. conflicting], [.. rejections]);
    }

    private sealed record Statement(PlanValue Value, string[] Sources, string[] Confirmations, int Position);

    private sealed record Group(List<PlanValue> Values, HashSet<string> Sources, HashSet<string> Confirmations)
    {
        /// <summary>The most precise way the group's statements wrote the value (the one with a year, if anyone gave a year).</summary>
        public PlanValue Value => Values.FirstOrDefault(v => v is DateValue { Year: not null }) ?? Values[0];
    }

    /// <summary>
    /// Statements that mean the same value (for example "Nov 10" and "November 10") become one group.
    /// A statement joins a group only if it matches EVERY member: "Nov 10" matches both "Nov 10, 2025" and "Nov 10, 2026",
    /// but those two do not match each other, so they stay apart and the thread is reported as conflicting.
    /// </summary>
    private static List<Group> MergeSameValues(IEnumerable<Statement> statements)
    {
        List<Group> groups = [];
        foreach (Statement statement in statements)
        {
            Group? group = groups.FirstOrDefault(g => g.Values.All(v => v.Matches(statement.Value)));
            if (group is null)
            {
                groups.Add(group = new Group([], [], []));
            }

            group.Values.Add(statement.Value);
            group.Sources.UnionWith(statement.Sources);
            group.Confirmations.UnionWith(statement.Confirmations);
        }

        return groups;
    }

    private static string[] InWindowOrder(IEnumerable<string> ids, Dictionary<string, int> positionById)
        => [.. ids.Distinct().OrderBy(id => positionById[id])];
}
