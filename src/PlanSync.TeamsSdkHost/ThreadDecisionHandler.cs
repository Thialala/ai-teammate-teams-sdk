using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using PlanSync.Contracts;
using PlanSync.Modules.Progress;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Connects the P6 pilot (<see cref="ThreadDecisionRunner"/>) to the Teams SDK. The handler never answers in the turn:
/// it decides, queues and returns, so the Activity is acknowledged at once. A proposal, if any, is posted later by the
/// background run, under the root of the thread. Logs hold codes, counters, the thread tag and, for a trigger, the opaque
/// activity ID. Never a text, an author or a plan value.
/// P7: for a message that will be analysed, the progress plan is built here, from the turn's context; the background run
/// drives it (<see cref="SdkProgressPlan"/>).
/// </summary>
internal static class ThreadDecisionHandler
{
    public static void Register(
        TeamsBotApplication app, string appId, ThreadDecisionRunner runner, bool nativeProgress, ILogger logger, TimeProvider time)
    {
        ActivityDeduplicator seen = new(time);

        app.OnMessage((context, ct) =>
        {
            MessageActivity activity = context.Activity;

            if (!string.IsNullOrEmpty(activity.Id) && !seen.TryFirstSeen(activity.Id))
            {
                runner.Counters.Count("duplicate");
                logger.LogInformation("[pilot] Duplicate delivery ignored. Counters: {Counters}", runner.Counters.Snapshot());
                return Task.CompletedTask;
            }

            InboundRead inbound = InboundMessageReader.Read(activity, appId);
            if (inbound.Message is null)
            {
                // No root, no channel, no team...: nothing is read and nothing will ever be posted for this Activity.
                runner.Counters.Count($"rejected.{inbound.Rejection}");
                logger.LogInformation("[pilot] Rejected ({Reason}). Counters: {Counters}", inbound.Rejection, runner.Counters.Snapshot());
                return Task.CompletedTask;
            }

            IncomingMessage message = inbound.Message;
            PilotAdmissionReport admitted = runner.Admit(message, () => CreateProgress(context, message, nativeProgress));
            if (admitted.ThreadTag is null)
            {
                logger.LogInformation(
                    "[pilot] {Admission} ({Scope}). Counters: {Counters}", admitted.Admission, admitted.Scope, runner.Counters.Snapshot());
            }
            else
            {
                logger.LogInformation(
                    "[pilot] Activity {ActivityId} in thread {Tag}: {Admission}. Counters: {Counters}",
                    activity.Id, admitted.ThreadTag, admitted.Admission, runner.Counters.Snapshot());
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>The native indicator when it is enabled; otherwise a plan that makes the run list its steps in the answer.</summary>
    private static IProgressPlan CreateProgress(Context<MessageActivity> context, IncomingMessage message, bool nativeProgress)
        => nativeProgress
            ? SdkProgressPlan.FromContext(context, message)
            : new UnavailableProgressPlan("PlanSync:NativeProgressEnabled is false: the steps are listed in the answer.");

    /// <summary>What the background run reports once the flow has decided (or failed).</summary>
    public static void LogRun(ILogger logger, PilotRun run)
    {
        if (run.Outcome is null)
        {
            logger.LogWarning(
                "[pilot] Thread {Tag}: run failed ({Error}) after {Seconds:0.0} s; nothing was posted. Counters: {Counters}",
                run.ThreadTag, run.Error, run.Duration.TotalSeconds, run.Counters);
            return;
        }

        logger.LogInformation(
            "[pilot] Thread {Tag}: {Outcome} ({Reason}), changes={Changes}, progress={Progress}{Issue}, {Seconds:0.0} s. Counters: {Counters}",
            run.ThreadTag, run.Outcome, run.Reason, run.ChangeCount, run.Progress,
            run.ProgressIssue is null ? string.Empty : $" ({run.ProgressIssue})",
            run.Duration.TotalSeconds, run.Counters);
    }
}
