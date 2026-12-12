using System.Collections.Immutable;

namespace PlanSync.Contracts;

/// <summary>One message as the model sees it. The author is a pseudonym ("participant-1"), never an Entra ID.</summary>
public sealed record ExtractionMessage(string Id, string Author, string Text);

/// <summary>
/// Everything the extractor receives: the LABELS of the plan fields it may report (never their current values)
/// and the authorized messages in chronological order. Nothing else, and nothing from any other thread.
/// </summary>
public sealed record ExtractionRequest(
    ImmutableArray<string> FieldLabels,
    ImmutableArray<ExtractionMessage> Messages);

/// <summary>Model consumption of one extraction, for the measurements. The offline extractor reports zero.</summary>
public sealed record ModelUsage(int Calls, long InputTokens, long OutputTokens)
{
    public static ModelUsage None { get; } = new(0, 0, 0);
}

public sealed record ExtractionResult(ImmutableArray<DecisionCandidate> Candidates, ModelUsage Usage);

/// <summary>
/// Proposes decision CANDIDATES from a thread. It decides nothing: C# verifies and compares what comes back.
/// Implementations: a deterministic rule-based stand-in (offline tests) and a Microsoft Agent Framework extractor.
/// </summary>
public interface IDecisionExtractor
{
    Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct);
}

/// <summary>The extractor could not produce a usable answer (model unreachable, invalid output). The flow abstains.</summary>
public sealed class ExtractionFailedException(string reason, Exception? inner = null) : Exception(reason, inner);
