using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

/// <summary>One call made to the progress plan: "start", "update", "complete", "stop" or "fail".</summary>
public sealed record ProgressCall(string Operation, ImmutableArray<ProgressStep> Steps, string? Text = null)
{
    /// <summary>Compact form for assertions, e.g. "update read-plan:Completed:2 compare:Active:2".</summary>
    public override string ToString()
        => string.Join(' ', Steps.Select(s => $"{s.Id}:{s.State}:{s.Version}").Prepend(Operation));
}

/// <summary>
/// Records every call instead of talking to Teams, so a test can say exactly what people would have seen under the message.
/// A call can be made to fail (for example with <see cref="ProgressStoppedException"/>, which is what the Stop button causes).
/// A failing call is still recorded: the test sees that it was attempted.
/// </summary>
public sealed class RecordingProgressPlan : IProgressPlan
{
    private readonly object gate = new();
    private readonly List<ProgressCall> calls = [];
    private readonly Dictionary<(string Operation, int Occurrence), Exception> failures = [];

    /// <summary>Runs at each call, before it is recorded (to look at what the flow has done so far).</summary>
    public Action<string>? OnCall { get; set; }

    public IReadOnlyList<ProgressCall> Calls { get { lock (gate) { return [.. calls]; } } }

    public string[] Operations => [.. Calls.Select(c => c.Operation)];

    /// <summary>The <paramref name="occurrence"/>-th call of <paramref name="operation"/> (1 = the first) throws <paramref name="failure"/>.</summary>
    public RecordingProgressPlan FailOn(string operation, Exception failure, int occurrence = 1)
    {
        failures[(operation, occurrence)] = failure;
        return this;
    }

    public Task StartAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct) => Record("start", steps);

    public Task UpdateAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct) => Record("update", steps);

    public async Task<string> CompleteAsync(ReplyPayload finalAnswer, CancellationToken ct)
    {
        await Record("complete", [], finalAnswer.Text);
        return "answer-1";
    }

    public Task StopAsync(CancellationToken ct) => Record("stop", []);

    public Task FailAsync(CancellationToken ct) => Record("fail", []);

    private Task Record(string operation, IReadOnlyList<ProgressStep> steps, string? text = null)
    {
        OnCall?.Invoke(operation);
        lock (gate)
        {
            calls.Add(new ProgressCall(operation, [.. steps], text));
            int occurrence = calls.Count(c => c.Operation == operation);
            return failures.TryGetValue((operation, occurrence), out Exception? failure) ? Task.FromException(failure) : Task.CompletedTask;
        }
    }
}
