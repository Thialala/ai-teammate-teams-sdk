using System.Collections.Immutable;
using System.Text.RegularExpressions;
using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Modules.Decisions;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// The two reading steps that BOTH flows need, so that "analyse a thread" means exactly the same thing
/// when a message arrives and when an approver clicks:
///   1. read the thread and keep only what may be used (the authorized window);
///   2. extract candidates with the model and verify them against the plan.
/// Every call to <see cref="IThreadReader"/> is a Graph call and every extraction may be a model call.
/// </summary>
public sealed class ThreadAnalysisStep(PlanSyncOptions options, IThreadReader threads, IDecisionExtractor extractor, TimeProvider time)
{
    public async Task<WindowResult> ReadWindowAsync(ThreadKey thread, string triggerMessageId, CancellationToken ct)
    {
        ThreadWindow raw = await threads.ReadAsync(thread, ct);
        return ThreadWindowBuilder.Build(raw, options.Window, time.GetUtcNow(), triggerMessageId);
    }

    /// <returns>The verified analysis, or null when the extractor could not produce a usable answer.</returns>
    public async Task<AnalysisResult?> AnalyzeAsync(PlanDocumentSnapshot plan, ImmutableArray<ThreadMessage> window, CancellationToken ct)
    {
        try
        {
            ExtractionResult extraction = await extractor.ExtractAsync(BuildRequest(plan, window), ct);
            return DecisionAnalyzer.Analyze(plan, window, extraction.Candidates);
        }
        catch (ExtractionFailedException)
        {
            return null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or OverflowException or RegexMatchTimeoutException)
        {
            // The text of a thread is untrusted input. If our own parsing of it ever fails, the thread cannot be
            // analysed: the agent abstains (as for a failed extraction) instead of failing on every later event.
            return null;
        }
    }

    /// <summary>
    /// What the model gets: field LABELS (never plan values) and the window's messages with pseudonymous authors.
    /// Nobody's Entra ID or name leaves the process. Also used by <c>model-check</c>, so it tests exactly this request.
    /// </summary>
    internal static ExtractionRequest BuildRequest(PlanDocumentSnapshot plan, ImmutableArray<ThreadMessage> window)
    {
        List<string> authors = [];
        string Pseudonym(string? objectId)
        {
            string key = objectId ?? string.Empty;
            int index = authors.IndexOf(key);
            if (index < 0)
            {
                authors.Add(key);
                index = authors.Count - 1;
            }

            return $"participant-{index + 1}";
        }

        return new ExtractionRequest(
            [.. plan.Fields.Select(f => f.Label)],
            [.. window.Select(m => new ExtractionMessage(m.Id, Pseudonym(m.AuthorObjectId), m.Text))]);
    }
}
