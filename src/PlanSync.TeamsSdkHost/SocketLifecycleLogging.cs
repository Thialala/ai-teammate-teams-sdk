using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.SocketMode;

// The SDK flags Socket Mode as experimental (public preview). Acknowledged here, and only in the files that use it.
#pragma warning disable ExperimentalTeamsSocketMode

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Logs the life of each regional WebSocket (ready, disconnected, reconnected).
/// These logs carry only region names and statuses: never message content, never tokens.
/// </summary>
internal static class SocketLifecycleLogging
{
    public static void Attach(TeamsBotApplication teamsApp, ILogger logger)
    {
        if (teamsApp.SocketMode is not { } socketMode)
        {
            return;
        }

        socketMode.Events.Ready += (_, e) =>
        {
            logger.LogInformation("[socket] Region {Geo} ready.", e.Geo);
            logger.LogInformation("[socket] Aggregate status: {Status}.", socketMode.Status);
        };

        socketMode.Events.Disconnected += (_, e) =>
        {
            if (e.Terminal)
            {
                // The service rejected the bot (401/403): bad credentials or Socket Mode not enabled for this bot.
                // The SDK stops retrying; fix the cause, then restart.
                logger.LogError("[socket] Region {Geo} stopped for good: {Error}.", e.Geo, e.Error?.Message);
            }
            else
            {
                logger.LogWarning("[socket] Region {Geo} disconnected: {Error}; reconnecting.", e.Geo, e.Error?.Message);
            }

            logger.LogInformation("[socket] Aggregate status: {Status}.", socketMode.Status);
        };

        socketMode.Events.Reconnected += (_, e) =>
            logger.LogInformation("[socket] Region {Geo} reconnected; inbound delivery resumed.", e.Geo);
    }

    public static void LogSnapshot(TeamsBotApplication teamsApp, ILogger logger)
    {
        if (teamsApp.SocketMode is not { } socketMode)
        {
            return;
        }

        logger.LogInformation("[socket] Connected regions: {Geos}.", string.Join(", ", socketMode.GeoList));
        foreach ((string geo, SocketModeStatus status) in socketMode.GeoStatuses)
        {
            logger.LogInformation("[socket] Region {Geo}: {Status}.", geo, status);
        }
    }
}
