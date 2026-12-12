using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

/// <summary>
/// Wraps any extractor to count and record what it is asked. Used to prove that a message dropped by a policy costs
/// no model call, and that nothing from another thread is ever sent to the model.
/// </summary>
public sealed class CountingExtractor(IDecisionExtractor inner) : IDecisionExtractor
{
    private readonly object gate = new();
    private readonly List<ExtractionRequest> requests = [];

    public int Calls { get { lock (gate) { return requests.Count; } } }

    public IReadOnlyList<ExtractionRequest> Requests { get { lock (gate) { return [.. requests]; } } }

    public Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct)
    {
        lock (gate)
        {
            requests.Add(request);
        }

        return inner.ExtractAsync(request, ct);
    }
}

/// <summary>An extractor whose answer the test decides (including failing).</summary>
public sealed class ScriptedExtractor(Func<ExtractionRequest, ExtractionResult> answer) : IDecisionExtractor
{
    public Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct) => Task.FromResult(answer(request));
}
