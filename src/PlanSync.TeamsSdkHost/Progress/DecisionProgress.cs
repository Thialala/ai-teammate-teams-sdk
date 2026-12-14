using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Modules.Progress;

/// <summary>How the progress of one run ended. Codes only: safe to log and to count.</summary>
public enum ProgressOutcome
{
    /// <summary>No progress was asked for (for example the message is not a mention): nothing was shown.</summary>
    NotRequested,

    /// <summary>The native indicator is visible. Transitional: a finished run never ends in this state.</summary>
    Showing,

    /// <summary>The indicator was closed by the answer ("Completed steps" under the reply).</summary>
    Completed,

    /// <summary>Nothing to propose: the indicator was removed without a message.</summary>
    Stopped,

    /// <summary>A processing error: the indicator was removed, so no plan stays orphaned.</summary>
    Failed,

    /// <summary>Someone pressed Stop (Teams answered PlanConflict): nothing more was sent, nothing was published.</summary>
    StoppedByUser,

    /// <summary>The native indicator was not available: an answer, if any, lists the steps in its text.</summary>
    Degraded,
}

/// <summary>
/// The three steps shown while PlanSync checks a thread, and the rules of their lifecycle (guide §6):
///
///   read-plan  "Checked the launch plan"            download and read the plan table
///   compare    "Compared it with the conversation"  extraction, then typed checks in C#
///   prepare    "Prepared suggested updates"         the proposal, a last look at the thread, the answer
///
/// The flow calls <see cref="BeginAsync"/> when it starts reading the plan, <see cref="AdvanceAsync"/> each time a step's
/// real work is done, then exactly one ending: <see cref="CompleteAsync"/> (the answer closes the plan),
/// <see cref="EndSilentlyAsync"/> (nothing to say) or <see cref="EndWithErrorAsync"/> (an error).
///
/// Rules this class enforces, so the flow does not have to:
///   - a step ID never changes; its version goes up by exactly 1 each time it changes; one update at a time (awaited);
///   - Stop pressed by a person (<see cref="ProgressStoppedException"/>): nothing more is sent, the flow is told to stop;
///   - the native indicator fails for another reason: it is closed if it can be, and the run continues WITHOUT it.
///     The answer (the proposal card) then lists the three steps (<see cref="ListedSteps"/>). Never three chat messages.
/// </summary>
public sealed class DecisionProgress
{
    /// <summary>The steps, in order, with their stable IDs and the titles shown in Teams.</summary>
    public static readonly ImmutableArray<(string Id, string Title)> Steps =
    [
        ("read-plan", "Checked the launch plan"),
        ("compare", "Compared it with the conversation"),
        ("prepare", "Prepared suggested updates"),
    ];

    /// <summary>Terminal calls (stop, error) must not hang the queue of the thread, even when the host is stopping.</summary>
    private static readonly TimeSpan TerminalCallTimeout = TimeSpan.FromSeconds(10);

    private readonly IProgressPlan? plan;
    private readonly ProgressStep[] steps;

    // Index of the active step: -1 before Begin, Steps.Length once every step is completed.
    private int current = -1;

    private DecisionProgress(IProgressPlan? plan)
    {
        this.plan = plan;
        steps = [.. Steps.Select(s => new ProgressStep(s.Id, Version: 1, s.Title, StepState.Proposed))];
    }

    /// <summary>No indicator for this run; every call below does nothing and the answer is left as it is.</summary>
    public static DecisionProgress NotRequested => new(null);

    /// <summary>Progress for one triggering message, shown through <paramref name="plan"/> when Teams accepts it.</summary>
    public static DecisionProgress For(IProgressPlan plan) => new(plan);

    public ProgressOutcome Outcome { get; private set; } = ProgressOutcome.NotRequested;

    /// <summary>The exception type that made the native indicator unavailable (null otherwise). Safe to log.</summary>
    public string? Issue { get; private set; }

    /// <summary>True while the native indicator is visible: the answer must then close it, through <see cref="CompleteAsync"/>.</summary>
    public bool IsShowing => Outcome == ProgressOutcome.Showing;

    /// <summary>The current state of every step (for the tests and the logs).</summary>
    public IReadOnlyList<ProgressStep> Current => [.. steps];

    /// <summary>The first step becomes active and the two others are announced.</summary>
    /// <returns>False when a person already stopped the plan: the flow must stop and publish nothing.</returns>
    public async Task<bool> BeginAsync(CancellationToken ct)
    {
        if (current != -1)
        {
            throw new InvalidOperationException("The progress of a run begins only once.");
        }

        current = 0;
        steps[0] = steps[0] with { State = StepState.Active };
        if (plan is null)
        {
            return true;
        }

        try
        {
            await plan.StartAsync([.. steps], ct);
            Outcome = ProgressOutcome.Showing;
            return true;
        }
        catch (ProgressStoppedException)
        {
            Outcome = ProgressOutcome.StoppedByUser;
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await ContinueWithoutIndicatorAsync(e);
            return true;
        }
    }

    /// <summary>The active step's work is done: it becomes completed and the next one (if any) becomes active.</summary>
    /// <returns>False when a person stopped the plan: the flow must stop and publish nothing.</returns>
    public async Task<bool> AdvanceAsync(CancellationToken ct)
    {
        if (current < 0 || current >= steps.Length)
        {
            throw new InvalidOperationException("A step can only be completed after Begin, once per step.");
        }

        List<ProgressStep> changed = [Change(current, StepState.Completed)];
        current++;
        if (current < steps.Length)
        {
            changed.Add(Change(current, StepState.Active));
        }

        if (!IsShowing)
        {
            return Outcome != ProgressOutcome.StoppedByUser;
        }

        try
        {
            // Only the steps that changed are sent, each with its new version. The call is awaited before the next one.
            await plan!.UpdateAsync(changed, ct);
            return true;
        }
        catch (ProgressStoppedException)
        {
            Outcome = ProgressOutcome.StoppedByUser;
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await ContinueWithoutIndicatorAsync(e);
            return true;
        }
    }

    /// <summary>Nothing to propose (no difference, conflict, thread moved...): the indicator disappears without a message.</summary>
    public Task EndSilentlyAsync() => EndAsync(ProgressOutcome.Stopped, (p, ct) => p.StopAsync(ct));

    /// <summary>An error (plan unreadable, model failure, unexpected exception): the indicator disappears, nothing stays orphaned.</summary>
    public Task EndWithErrorAsync() => EndAsync(ProgressOutcome.Failed, (p, ct) => p.FailAsync(ct));

    /// <summary>The answer closes the plan; Teams shows "Completed steps" under it. Only while the indicator is showing.</summary>
    /// <returns>The ID of the posted answer.</returns>
    /// <exception cref="ProgressStoppedException">A person pressed Stop before the answer: nothing was posted.</exception>
    public async Task<string> CompleteAsync(ReplyPayload answer, CancellationToken ct)
    {
        if (!IsShowing)
        {
            throw new InvalidOperationException("Only a visible indicator is closed by the answer; otherwise the answer goes through the thread transport.");
        }

        try
        {
            string messageId = await plan!.CompleteAsync(answer, ct);
            Outcome = ProgressOutcome.Completed;
            return messageId;
        }
        catch (ProgressStoppedException)
        {
            Outcome = ProgressOutcome.StoppedByUser;
            throw;
        }
        catch (ProgressCardRefusedException)
        {
            // Teams refused the card itself (nothing was posted) and the plan is still open: the flow closes it in text.
            throw;
        }
        catch
        {
            // The answer may or may not exist. It is NOT sent another way: a blind second post could duplicate it.
            Outcome = ProgressOutcome.Failed;
            await TryAsync((p, timeout) => p.FailAsync(timeout));
            throw;
        }
    }

    /// <summary>
    /// The steps to list IN the answer: the completed ones in degraded mode (the native indicator was not available),
    /// nothing otherwise (the indicator showed them, or no progress was asked for). Never three chat messages.
    /// </summary>
    public IReadOnlyList<string> ListedSteps
        => Outcome == ProgressOutcome.Degraded
            ? [.. steps.Where(s => s.State == StepState.Completed).Select(s => s.Title)]
            : [];

    private ProgressStep Change(int index, StepState state)
        => steps[index] = steps[index] with { State = state, Version = steps[index].Version + 1 };

    private async Task EndAsync(ProgressOutcome outcome, Func<IProgressPlan, CancellationToken, Task> call)
    {
        if (!IsShowing)
        {
            return;
        }

        // A Stop pressed just before our own ending is recorded as such: it is what the people in the thread did.
        Outcome = await TryAsync(call) ? ProgressOutcome.StoppedByUser : outcome;
    }

    private async Task ContinueWithoutIndicatorAsync(Exception problem)
    {
        Outcome = ProgressOutcome.Degraded;
        Issue = problem.GetType().Name;

        // The call may have reached Teams before failing: close whatever might be visible. The result does not matter here:
        // even a conflict must not turn the degraded answer into silence.
        await TryAsync((p, ct) => p.FailAsync(ct));
    }

    /// <summary>A best-effort terminal call, with its own timeout. Never throws.</summary>
    /// <returns>True when Teams answered that the plan was already stopped.</returns>
    private async Task<bool> TryAsync(Func<IProgressPlan, CancellationToken, Task> call)
    {
        using CancellationTokenSource timeout = new(TerminalCallTimeout);
        try
        {
            await call(plan!, timeout.Token);
            return false;
        }
        catch (ProgressStoppedException)
        {
            return true;
        }
        catch (Exception)
        {
            // Best effort only: if this call is lost, Teams ends the indicator by itself (24 h without update).
            return false;
        }
    }
}
