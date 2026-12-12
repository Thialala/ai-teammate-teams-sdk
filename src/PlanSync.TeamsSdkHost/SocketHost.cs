using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.SocketMode;
using PlanSync.Contracts;
using PlanSync.Modules.Teams;

// The SDK flags Socket Mode as experimental (public preview). Acknowledged here, and only in the files that use it.
#pragma warning disable ExperimentalTeamsSocketMode

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Local development delivery: the process opens OUTBOUND WebSockets (one per region) to the Teams service.
/// No inbound port, no tunnel, no public URL. Credentials come from user-secrets (docs/adr/0004).
/// </summary>
internal static class SocketHost
{
    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        // Socket Mode must run on a generic host without a web server.
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddTeamsBotApplication(teams =>
        {
            teams.UseSocketMode();
            // Replies go in the thread of the user's message, without an unnecessary quote.
            teams.ReplyMode = ReplyMode.Thread;
        });

        using IHost host = builder.Build();

        // Fail early and clearly (key names only, never values) instead of deep inside the SDK.
        SocketCredentialsCheck.EnsureComplete(builder.Configuration);

        TeamsBotApplication teamsApp = host.UseTeamsBotApplication();
        ILogger logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PlanSync.Socket");

        if (options.ConnectivityProbeEnabled)
        {
            // The probe answers only the tenant the bot's own credentials belong to.
            ConnectivityProbe.Register(teamsApp, builder.Configuration["AzureAd:TenantId"]!, logger, TimeProvider.System);
            logger.LogInformation("[probe] Connectivity probe is ON: it answers an @mention with a fixed text and reads nothing.");
        }

        SocketLifecycleLogging.Attach(teamsApp, logger);

        // Startup succeeds only when every configured region is connected (amer, emea, apac by default).
        // A failure here happens before any message exists, so its text holds no content; it is logged on one line.
        try
        {
            await host.StartAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError("[socket] Startup failed ({ErrorType}): {Reason}", e.GetType().Name, FirstLine(e.Message));
            return ExitCodes.StartupFailed;
        }

        SocketLifecycleLogging.LogSnapshot(teamsApp, logger);
        await host.WaitForShutdownAsync();
        return 0;
    }

    private static string FirstLine(string message) => message.ReplaceLineEndings("\n").Split('\n')[0];
}

/// <summary>Distinct exit codes, so a script (or you) can tell a startup failure from a normal stop.</summary>
internal static class ExitCodes
{
    public const int StartupFailed = 2;
}
