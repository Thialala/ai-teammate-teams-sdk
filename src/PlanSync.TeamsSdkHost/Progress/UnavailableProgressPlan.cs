using PlanSync.Contracts;

namespace PlanSync.Modules.Progress;

/// <summary>
/// A plan that cannot be shown: native progress is switched off (<c>PlanSync:NativeProgressEnabled=false</c>), or the plan's
/// route could not be trusted. Every call fails with <see cref="NotSupportedException"/>, so <see cref="DecisionProgress"/>
/// continues without the indicator and lists the three steps in the answer instead (the single fallback of guide §6).
/// </summary>
public sealed class UnavailableProgressPlan(string reason) : IProgressPlan
{
    /// <summary>Why the native indicator is not used. A fixed sentence, never content: safe to log.</summary>
    public string Reason { get; } = reason;

    public Task StartAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct) => Task.FromException(Unavailable());

    public Task UpdateAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct) => Task.FromException(Unavailable());

    public Task<string> CompleteAsync(ReplyPayload finalAnswer, CancellationToken ct) => Task.FromException<string>(Unavailable());

    public Task StopAsync(CancellationToken ct) => Task.FromException(Unavailable());

    public Task FailAsync(CancellationToken ct) => Task.FromException(Unavailable());

    private NotSupportedException Unavailable() => new(Reason);
}
