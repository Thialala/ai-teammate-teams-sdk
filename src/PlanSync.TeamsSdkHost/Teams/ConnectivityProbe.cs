using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema.Entities;

namespace PlanSync.Modules.Teams;

/// <summary>
/// P3 connectivity probe: the thin layer between the Teams SDK and <see cref="ConnectivityProbePolicy"/>.
/// Off by default (<c>PlanSync:ConnectivityProbeEnabled</c>). It replies with a fixed text and never echoes, reads or
/// stores what people wrote. Nothing here analyses a thread: that is P5 and later.
/// </summary>
public static class ConnectivityProbe
{
    public const string ReplyText = "PlanSync is connected. This was a connectivity check: nothing was read or analysed.";

    /// <summary>Extracts the facts the policy needs from an authenticated Activity (and nothing else).</summary>
    public static ProbeInput Describe(MessageActivity activity)
    {
        string? botId = activity.Recipient?.Id;
        bool mentionsThisApp = !string.IsNullOrEmpty(botId)
                               && activity.GetMentions().Any(m => string.Equals(m.Mentioned?.Id, botId, StringComparison.Ordinal));

        return new ProbeInput(
            ActivityId: activity.Id,
            TenantId: activity.ChannelData?.Tenant?.Id ?? activity.Conversation?.TenantId ?? activity.TenantId,
            IsChannelConversation: string.Equals(activity.Conversation?.ConversationType?.Value, "channel", StringComparison.OrdinalIgnoreCase),
            SenderIsUser: !string.IsNullOrEmpty(activity.From?.AadObjectId),
            MentionsThisApp: mentionsThisApp);
    }

    public static void Register(TeamsBotApplication app, string expectedTenantId, ILogger logger, TimeProvider time)
    {
        ActivityDeduplicator seen = new(time);

        app.OnMessage(async (context, ct) =>
        {
            MessageActivity activity = context.Activity;
            ProbeAction action = ConnectivityProbePolicy.Decide(Describe(activity), expectedTenantId, seen);

            // Only a verdict and an opaque id are logged: never the text, never the author.
            logger.LogInformation("[probe] Activity {ActivityId}: {Action}.", activity.Id, action);
            if (action != ProbeAction.Reply)
            {
                return;
            }

            try
            {
                await context.ReplyAsync(ReplyText, new ReplyOptions { Mode = ReplyMode.Thread }, ct);

                // Identifiers (not content): they are what the P4 allow-list needs, and they come from the authenticated Activity.
                logger.LogInformation(
                    "[probe] Replied in the thread. tenant={TenantId} team={TeamId} channel={ChannelId}",
                    activity.ChannelData?.Tenant?.Id,
                    activity.ChannelData?.Team?.AadGroupId,
                    activity.ChannelData?.Channel?.Id);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The type only: the text of an SDK or HTTP error may quote what was sent or received.
                logger.LogError("[probe] The reply could not be sent ({ErrorType}).", e.GetType().Name);
            }
        });
    }
}
