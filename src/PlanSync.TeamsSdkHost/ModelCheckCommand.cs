using System.Collections.Immutable;
using System.Diagnostics;
using Azure.Identity;
using PlanSync.Contracts;
using PlanSync.Modules.Decisions;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// An operator command, not part of the agent: call the REAL model on two SYNTHETIC threads from the benchmark and
/// check its verified answer (P6). No Teams, no Graph, no tenant data: only the guide's fictitious messages leave the process.
/// <code>
///   dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-LiveModel -- model-check
/// </code>
/// Two model calls, signed in with your Azure CLI account (no key). It goes through exactly the request the pilot builds
/// (<see cref="ThreadAnalysisStep.BuildRequest"/>) and exactly the verification it applies (<see cref="DecisionAnalyzer"/>).
/// It is a smoke test of the connection and of the contract, not a measure of quality (that is the live-model benchmark).
/// </summary>
internal static class ModelCheckCommand
{
    public const string Name = "model-check";

    /// <summary>One expected change, as the pilot would show it.</summary>
    internal sealed record ExpectedChange(string Label, string Current, string Proposed);

    internal sealed record CheckCase(string Name, ImmutableArray<ThreadMessage> Messages, ImmutableArray<ExpectedChange> Expected);

    internal sealed record CaseResult(
        string Name,
        bool Passed,
        ImmutableArray<ExpectedChange> Found,
        long InputTokens,
        long OutputTokens,
        TimeSpan Duration,
        string? Error);

    /// <summary>The synthetic launch plan of the guide (§5), the same values as benchmark/fixtures/Launch-plan.docx.</summary>
    internal static PlanDocumentSnapshot SyntheticPlan { get; } = new(
        "synthetic-drive",
        "synthetic-item",
        "synthetic-version",
        [
            new PlanField(PlanFieldKey.From("Beta launch"), "Beta launch", "November 3"),
            new PlanField(PlanFieldKey.From("Pilot regions"), "Pilot regions", "3"),
        ]);

    /// <summary>Benchmark cases A-mention-review (two differences) and B (a question and a private term: nothing).</summary>
    internal static ImmutableArray<CheckCase> Cases { get; } =
    [
        new(
            "A-mention-review",
            Thread(
                ("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions."),
                ("A1", "Agreed. Let's update the plan before the team sync."),
                ("A2", "@PlanSync please check this thread against the launch plan.")),
            [new("Beta launch", "November 3", "November 10"), new("Pilot regions", "3", "2")]),
        new(
            "B-question-and-private-term",
            Thread(
                ("B0", "For this study only, the option is called SILEX."),
                ("B1", "What if we extended the pilot to five regions?"),
                ("B2", "@PlanSync please check this thread against the launch plan.")),
            []),
    ];

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"Usage: {Name}   (with the PlanSync-LiveModel launch profile)");
            return ExitCodes.InvalidConfiguration;
        }

        if (!options.LiveModelEnabled)
        {
            Console.Error.WriteLine($"{Name}: PlanSync:LiveModelEnabled is false. Use the PlanSync-LiveModel launch profile: this command calls the real model.");
            return ExitCodes.InvalidConfiguration;
        }

        IDecisionExtractor extractor;
        try
        {
            ExtractionContract contract = ExtractionContract.LoadDefault();
            extractor = new MafDecisionExtractor(FoundryAgentFactory.Create(options, contract, new AzureCliCredential()), contract);
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"{Name}: {e.Message}");
            return ExitCodes.InvalidConfiguration;
        }

        Console.WriteLine($"{Name}: deployment={options.Model.Deployment} cases={Cases.Length} (synthetic threads, one model call each)");

        bool allPassed = true;
        foreach (CheckCase check in Cases)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            CaseResult result = await RunCaseAsync(extractor, check, timeout.Token);
            allPassed &= result.Passed;

            string found = result.Found.IsEmpty ? "none" : string.Join("; ", result.Found.Select(c => $"{c.Label}: {c.Current} -> {c.Proposed}"));
            Console.WriteLine(
                $"{Name}: {result.Name} {(result.Passed ? "PASS" : "FAIL")} changes=[{found}] "
                + $"tokens={result.InputTokens}+{result.OutputTokens} latency={result.Duration.TotalSeconds:0.0}s"
                + (result.Error is null ? string.Empty : $" error={result.Error}"));
        }

        return allPassed ? ExitCodes.Ok : ExitCodes.ModelCheckFailed;
    }

    /// <summary>One extraction, then the same verification as the pilot. Passes only on exactly the expected changes.</summary>
    internal static async Task<CaseResult> RunCaseAsync(IDecisionExtractor extractor, CheckCase check, CancellationToken ct)
    {
        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            ExtractionResult extraction = await extractor.ExtractAsync(ThreadAnalysisStep.BuildRequest(SyntheticPlan, check.Messages), ct);
            AnalysisResult analysis = DecisionAnalyzer.Analyze(SyntheticPlan, check.Messages, extraction.Candidates);

            ImmutableArray<ExpectedChange> found = [.. analysis.Changes.Select(c => new ExpectedChange(c.Label, c.Current, c.Proposed))];
            bool passed = found.SequenceEqual(check.Expected) && analysis.ConflictingFieldKeys.IsEmpty;
            return new CaseResult(check.Name, passed, found, extraction.Usage.InputTokens, extraction.Usage.OutputTokens, clock.Elapsed, null);
        }
        catch (ExtractionFailedException e)
        {
            // The type of the inner failure (authentication, not found, timeout...) is enough to act; its text stays out.
            return new CaseResult(check.Name, false, [], 0, 0, clock.Elapsed, e.InnerException?.GetType().Name ?? nameof(ExtractionFailedException));
        }
    }

    private static ImmutableArray<ThreadMessage> Thread(params (string Id, string Text)[] messages)
    {
        DateTimeOffset start = new(2025, 10, 20, 9, 0, 0, TimeSpan.Zero);
        return
        [
            .. messages.Select((m, i) => new ThreadMessage(
                m.Id,
                IsRoot: i == 0,
                SenderKind.InternalMember,
                AuthorObjectId: i % 2 == 0 ? "synthetic-author-1" : "synthetic-author-2",
                m.Text,
                start.AddMinutes(i),
                Revision: "1")),
        ];
    }
}
