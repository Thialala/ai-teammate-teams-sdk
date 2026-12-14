using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// P8: connects card clicks (<c>Action.Execute</c> "review" / "approve") to the <see cref="CardActionRunner"/>.
/// <code>
///   Teams invoke (authenticated by the SDK)
///     -> duplicate?            same activity ID already handled: answered, nothing runs twice
///     -> InboundCardActionReader  verb + proposal ID from the card; thread, card and clicker from the Activity
///     -> CardActionRunner.Handle  checks in milliseconds, queues the slow part
///     -> answer                a private message for the clicker only (Adaptive Card "message" response)
/// </code>
/// The shared card changes for everyone later, from the background run (the transport's UpdateAsync).
/// Logs hold codes, counters, the thread tag and a pseudonymous approver tag. Never a name, an object ID or a plan value.
/// </summary>
internal static class CardActionHandler
{
    public static void Register(TeamsBotApplication app, string appId, ChannelScope boundChannel, CardActionRunner runner, ILogger logger, TimeProvider time)
    {
        ActivityDeduplicator seen = new(time);

        app.OnAdaptiveCardAction((context, ct) =>
        {
            InvokeActivity<AdaptiveCardActionValue> activity = context.Activity;

            if (!string.IsNullOrEmpty(activity.Id) && !seen.TryFirstSeen(activity.Id))
            {
                runner.Counters.Count("card.duplicate");
                logger.LogInformation("[pilot] Duplicate card click ignored. Counters: {Counters}", runner.Counters.Snapshot());
                return Answer(ProposalText.AlreadyReceived);
            }

            CardActionRead read = InboundCardActionReader.Read(activity, activity.Value?.Action, appId, boundChannel);
            if (read.Action is null)
            {
                runner.Counters.Count($"card.rejected.{read.Rejection}");
                logger.LogInformation(
                    "[pilot] Card click rejected ({Reason}). Shape: {Shape}. Counters: {Counters}",
                    read.Rejection, InboundCardActionReader.ShapeOf(activity), runner.Counters.Snapshot());
                return Answer(ProposalText.NotAvailableHere);
            }

            CardActionAnswer answer;
            try
            {
                answer = runner.Handle(read.Action);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError("[pilot] Card click failed ({ErrorType}); nothing was queued.", e.GetType().Name);
                return Answer(ProposalText.ClickFailed);
            }

            logger.LogInformation(
                "[pilot] Card {Verb} in thread {Tag}: {Code} (thread root from {Source}, team from {TeamSource}). Counters: {Counters}",
                read.Action.Verb, answer.ThreadTag ?? "-", answer.Code, read.RootSource, read.TeamSource, runner.Counters.Snapshot());
            return Answer(answer.Message);
        });
    }

    /// <summary>The click's answer, shown to the clicker only. HTTP 200: the click itself was handled.</summary>
    private static Task<InvokeResponse> Answer(string message)
        => Task.FromResult<InvokeResponse>(AdaptiveCardResponse.CreateMessageResponse(message, 200));

    /// <summary>What the background part of a click reports once it is done (or failed).</summary>
    public static void LogRun(ILogger logger, CardRun run)
    {
        if (run.Error is not null)
        {
            logger.LogWarning(
                "[pilot] Thread {Tag}: card {Verb} failed ({Error}) after {Seconds:0.0} s. Counters: {Counters}",
                run.ThreadTag, run.Verb, run.Error, run.Duration.TotalSeconds, run.Counters);
            return;
        }

        logger.LogInformation(
            "[pilot] Thread {Tag}: card {Verb} -> {Outcome}{Actor}, {Seconds:0.0} s. Counters: {Counters}",
            run.ThreadTag, run.Verb, run.Outcome,
            run.ActorTag is null ? string.Empty : $" (approver {run.ActorTag})",
            run.Duration.TotalSeconds, run.Counters);
    }
}
