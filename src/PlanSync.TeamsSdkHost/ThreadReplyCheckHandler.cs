using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Connects <see cref="ThreadReplyCheck"/> to the Teams SDK. The handler never replies in the turn: it decides, queues and
/// returns, so the Activity is acknowledged at once. The reply is posted later by the background run, through the delayed
/// transport. Logs hold codes, counters, the thread tag and, for a mention, the opaque activity ID. Never a text or an author.
/// </summary>
internal static class ThreadReplyCheckHandler
{
    public static void Register(TeamsBotApplication app, string appId, ThreadReplyCheck check, ILogger logger, TimeProvider time)
    {
        ActivityDeduplicator seen = new(time);

        app.OnMessage((context, ct) =>
        {
            MessageActivity activity = context.Activity;

            if (!string.IsNullOrEmpty(activity.Id) && !seen.TryFirstSeen(activity.Id))
            {
                check.Counters.Count("duplicate");
                logger.LogInformation("[thread-check] Duplicate delivery ignored. Counters: {Counters}", check.Counters.Snapshot());
                return Task.CompletedTask;
            }

            InboundRead inbound = InboundMessageReader.Read(activity, appId);
            if (inbound.Message is null)
            {
                // No root, no channel, no team...: nothing is queued, and nothing will ever be posted for this Activity.
                check.Counters.Count($"rejected.{inbound.Rejection}");
                logger.LogInformation("[thread-check] Rejected ({Reason}). Counters: {Counters}", inbound.Rejection, check.Counters.Snapshot());
                return Task.CompletedTask;
            }

            ThreadCheckAdmissionReport admitted = check.Admit(inbound.Message);
            if (admitted.ThreadTag is null)
            {
                logger.LogInformation(
                    "[thread-check] {Admission} ({Scope}). Counters: {Counters}", admitted.Admission, admitted.Scope, check.Counters.Snapshot());
            }
            else
            {
                logger.LogInformation(
                    "[thread-check] Activity {ActivityId} in thread {Tag}: {Admission}. Counters: {Counters}",
                    activity.Id, admitted.ThreadTag, admitted.Admission, check.Counters.Snapshot());
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>What the background run reports, once it has replied (or refused, or failed).</summary>
    public static void LogRun(ILogger logger, ThreadCheckRun run)
        => logger.LogInformation(
            "[thread-check] Thread {Tag}: reply {Number} ({Trigger}) {Outcome}, placement={Placement}, detail={Detail}. Counters: {Counters}",
            run.ThreadTag,
            run.ReplyNumber,
            run.TriggeredInReply ? "mention in a reply" : "mention in the root",
            run.Outcome,
            run.Placement?.ToString() ?? "none",
            run.Detail ?? "none",
            run.Counters);
}
