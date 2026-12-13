using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Modules.Progress;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>What the pilot did with one delivered message, right away (before any Graph read or model call).</summary>
public enum PilotAdmission
{
    /// <summary>Outside the allow-list (other channel, bot, guest...): dropped, counted, nothing read.</summary>
    OutOfScope,

    /// <summary>In scope but not a trigger (mention-only pilot, no mention): counted, nothing read.</summary>
    NotTriggered,

    /// <summary>The thread was idle: the analysis starts now, in the background.</summary>
    Started,

    /// <summary>The thread is busy: the analysis waits for the previous one of the SAME thread.</summary>
    Queued,

    /// <summary>Too much work already waiting for this thread, or the host is stopping: dropped, counted.</summary>
    Dropped,
}

public sealed record PilotAdmissionReport(PilotAdmission Admission, ScopeVerdict Scope, string? ThreadTag = null);

/// <summary>
/// The result of one background run: what the flow decided and how long it took. Codes and numbers only: safe to log.
/// </summary>
/// <param name="Outcome">Null when the run failed (see <paramref name="Error"/>).</param>
/// <param name="ChangeCount">Number of changes in the proposal that was posted (0 otherwise).</param>
/// <param name="Error">The exception type when the run failed (for example publishing was refused by Teams).</param>
/// <param name="Progress">How the progress indicator ended (null when the run failed).</param>
/// <param name="ProgressIssue">Why the native indicator was unavailable (degraded mode only), as an exception type.</param>
public sealed record PilotRun(
    string ThreadTag,
    FlowOutcome? Outcome,
    FlowReason? Reason,
    int ChangeCount,
    TimeSpan Duration,
    string? Error,
    string Counters,
    ProgressOutcome? Progress = null,
    string? ProgressIssue = null);

/// <summary>
/// P6: runs the real <see cref="ThreadDecisionFlow"/> for each delivered message.
///
///   in the turn (milliseconds, no Graph, no model):
///     1. allow-list (ScopePolicy)         wrong tenant, team or channel, bot, guest...  -> counted, dropped
///     2. trigger (TriggerPolicy)          no mention in the mention-only pilot          -> counted, dropped
///     3. progress plan (P7)               created from the turn's context, nothing sent yet
///     4. queue                            one analysis at a time per thread; the handler returns at once
///   in the background, for THAT message's thread only:
///     5. ThreadDecisionFlow               read the thread, read the plan, extract, verify, then propose or stay silent,
///                                         showing its three steps on a mention
///
/// The flow checks 1 and 2 again: they are cheap, and the flow must stay safe even when it is called another way.
/// </summary>
public sealed class ThreadDecisionRunner(
    PlanBinding binding,
    PlanSyncOptions options,
    ThreadWorkQueue queue,
    ThreadDecisionFlow flow,
    TimeProvider time,
    Action<PilotRun> onRun)
{
    public DeliveryCounters Counters { get; } = new();

    /// <summary>Synchronous and fast: decides, queues and returns. The analysis runs later, from the queue.</summary>
    /// <param name="createProgress">
    /// Builds the progress plan of this message from its turn. Called only for a message that will be analysed, and in the
    /// turn (the SDK plan is bound to the turn's context). Null: no indicator (tests, diagnostics).
    /// </param>
    public PilotAdmissionReport Admit(IncomingMessage message, Func<IProgressPlan>? createProgress = null)
    {
        ScopeVerdict scope = ScopePolicy.Evaluate(binding, message);
        if (scope != ScopeVerdict.InScope)
        {
            Counters.Count($"outOfScope.{scope}");
            return new PilotAdmissionReport(PilotAdmission.OutOfScope, scope);
        }

        if (TriggerPolicy.Evaluate(options, message) != TriggerVerdict.Process)
        {
            Counters.Count("notTriggered");
            return new PilotAdmissionReport(PilotAdmission.NotTriggered, scope);
        }

        IProgressPlan? progress = createProgress?.Invoke();
        string tag = ThreadTags.Of(message.Thread.Key);
        PilotAdmission admission = queue.Enqueue(message.Thread.Key, ct => RunAsync(message, progress, tag, ct)) switch
        {
            QueueAdmission.Started => PilotAdmission.Started,
            QueueAdmission.Queued => PilotAdmission.Queued,
            _ => PilotAdmission.Dropped,
        };

        Counters.Count($"triggered.{admission}");
        return new PilotAdmissionReport(admission, scope, tag);
    }

    private async Task RunAsync(IncomingMessage message, IProgressPlan? progress, string tag, CancellationToken ct)
    {
        long started = time.GetTimestamp();
        try
        {
            FlowResult result = await flow.HandleAsync(message, progress, ct);
            int changes = result.Outcome == FlowOutcome.Proposal ? result.Proposal?.Changes.Length ?? 0 : 0;
            Report(new(tag, result.Outcome, result.Reason, changes, time.GetElapsedTime(started), null, string.Empty, result.Progress, result.ProgressIssue));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Publishing was refused or failed: the flow has already made the proposal unusable, nothing was posted elsewhere.
            Report(new(tag, null, null, 0, time.GetElapsedTime(started), e.GetType().Name, string.Empty));
        }
    }

    private void Report(PilotRun run)
    {
        Counters.Count(run.Outcome is { } outcome ? $"run.{outcome}.{run.Reason}" : "run.Failed");
        onRun(run with { Counters = Counters.Snapshot() });
    }
}
