using System.Collections.Immutable;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// Reads the model's answer STRICTLY. Anything that is not exactly the contract (extra property, wrong type,
/// unknown status, too many items...) is an <see cref="ExtractionFailedException"/>, and the flow abstains.
/// A structured-output feature of the service is a convenience; this check does not rely on it.
/// The error text never repeats the model output (it is untrusted and may echo thread content).
/// </summary>
public static class ModelOutputParser
{
    private const int MaxCandidates = 20;
    private const int MaxSources = 10;

    public static ImmutableArray<DecisionCandidate> Parse(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            RequireOnly(root, "candidates");
            JsonElement list = root.GetProperty("candidates");
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxCandidates)
            {
                throw Invalid();
            }

            return [.. list.EnumerateArray().Select(ParseCandidate)];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw Invalid();
        }
    }

    private static DecisionCandidate ParseCandidate(JsonElement item)
    {
        RequireOnly(item, "field", "proposedValue", "sourceMessageIds", "status");

        string field = RequireString(item.GetProperty("field"), maxLength: 100);

        JsonElement valueElement = item.GetProperty("proposedValue");
        string? value = valueElement.ValueKind == JsonValueKind.Null ? null : RequireString(valueElement, maxLength: 200, allowEmpty: true);

        JsonElement sources = item.GetProperty("sourceMessageIds");
        if (sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() is < 1 or > MaxSources)
        {
            throw Invalid();
        }

        ImmutableArray<string> ids = [.. sources.EnumerateArray().Select(s => RequireString(s, maxLength: 200))];

        DecisionStatus status = item.GetProperty("status").GetString() switch
        {
            "explicit" => DecisionStatus.Explicit,
            "ambiguous" => DecisionStatus.Ambiguous,
            "withdrawn" => DecisionStatus.Withdrawn,
            _ => throw Invalid(),
        };

        return new DecisionCandidate(field, value, ids, status);
    }

    private static void RequireOnly(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object
            || element.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(names.Order()) is false)
        {
            throw Invalid();
        }
    }

    private static string RequireString(JsonElement element, int maxLength, bool allowEmpty = false)
    {
        string? text = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (text is null || text.Length > maxLength || (!allowEmpty && text.Length == 0))
        {
            throw Invalid();
        }

        return text;
    }

    private static ExtractionFailedException Invalid() => new("The model answer does not match the extraction contract.");
}
