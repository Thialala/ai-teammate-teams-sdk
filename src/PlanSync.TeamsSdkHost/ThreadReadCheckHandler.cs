using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Connects <see cref="ThreadReadCheck"/> to the Teams SDK: every delivered message goes through it once.
/// Logs hold codes, counts and, for a mention only, the opaque activity ID. Never a text, an author or a token.
/// </summary>
internal static class ThreadReadCheckHandler
{
    public static void Register(TeamsBotApplication app, string appId, ThreadReadCheck check, ILogger logger, TimeProvider time)
    {
        ActivityDeduplicator seen = new(time);

        app.OnMessage(async (context, ct) =>
        {
            MessageActivity activity = context.Activity;

            if (!string.IsNullOrEmpty(activity.Id) && !seen.TryFirstSeen(activity.Id))
            {
                check.Counters.Count("duplicate");
                logger.LogInformation("[rsc-check] Duplicate delivery ignored. Counters: {Counters}", check.Counters.Snapshot());
                return;
            }

            InboundRead inbound = InboundMessageReader.Read(activity, appId);
            if (inbound.Message is null)
            {
                check.Counters.Count($"rejected.{inbound.Rejection}");
                logger.LogInformation("[rsc-check] Rejected ({Reason}). Counters: {Counters}", inbound.Rejection, check.Counters.Snapshot());
                return;
            }

            ReadCheckReport report = await check.HandleAsync(inbound.Message, ct);

            if (report.ReplyText is null)
            {
                // Out of scope or passive: no ID, no detail, just the counters.
                logger.LogInformation("[rsc-check] {Outcome} ({Scope}). Counters: {Counters}", report.Outcome, report.Scope, check.Counters.Snapshot());
                return;
            }

            logger.LogInformation(
                "[rsc-check] Activity {ActivityId}: {Outcome} (read={Read}, usable={Usable}, readIssue={ReadIssue}, windowIssue={WindowIssue}). Counters: {Counters}",
                activity.Id, report.Outcome, report.MessagesRead, report.MessagesUsable, report.ReadIssue, report.WindowIssue, check.Counters.Snapshot());

            try
            {
                await context.ReplyAsync(report.ReplyText, new ReplyOptions { Mode = ReplyMode.Thread }, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError("[rsc-check] The reply could not be sent ({ErrorType}).", e.GetType().Name);
            }
        });
    }
}
