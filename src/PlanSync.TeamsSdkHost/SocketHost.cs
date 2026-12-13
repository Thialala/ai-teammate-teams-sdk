using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.SocketMode;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost.Flow;

// The SDK flags Socket Mode as experimental (public preview). Acknowledged here, and only in the files that use it.
#pragma warning disable ExperimentalTeamsSocketMode

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Local development delivery: the process opens OUTBOUND WebSockets (one per region) to the Teams service.
/// No inbound port, no tunnel, no public URL. Credentials come from user-secrets (docs/adr/0004).
/// </summary>
internal static class SocketHost
{
    /// <summary>
    /// The Teams SDK registration of this host, shared with <c>graph-check</c> so both get the same identity and token
    /// provider. Socket Mode matters even for a command that never connects: without it the SDK expects an ASP.NET Core
    /// web host (routing), and the host fails its dependency validation in Development.
    /// </summary>
    public static void AddSocketTeams(IServiceCollection services)
        => services.AddTeamsBotApplication(teams =>
        {
            teams.UseSocketMode();
            // Replies go in the thread of the user's message, without an unnecessary quote.
            teams.ReplyMode = ReplyMode.Thread;
        });

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        // Socket Mode must run on a generic host without a web server.
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddSingleton(options);
        AddSocketTeams(builder.Services);

        using IHost host = builder.Build();

        // Fail early and clearly (key names only, never values) instead of deep inside the SDK.
        SocketCredentialsCheck.EnsureComplete(builder.Configuration);

        TeamsBotApplication teamsApp = host.UseTeamsBotApplication();
        ILogger logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PlanSync.Socket");
        string tenantId = builder.Configuration["AzureAd:TenantId"]!;

        if (options.ConnectivityProbeEnabled && options.ThreadReadCheckEnabled)
        {
            logger.LogError("[socket] The connectivity probe and the thread-read check cannot run together: enable one of them.");
            return ExitCodes.InvalidConfiguration;
        }

        if (options.ConnectivityProbeEnabled)
        {
            // The probe answers only the tenant the bot's own credentials belong to.
            ConnectivityProbe.Register(teamsApp, tenantId, logger, TimeProvider.System);
            logger.LogInformation("[probe] Connectivity probe is ON: it answers an @mention with a fixed text and reads nothing.");
        }

        // The Graph client lives as long as the host; it is only used by the thread-read check for now.
        using HttpClient graphHttp = GraphThreadReader.CreateHttpClient();

        if (options.ThreadReadCheckEnabled)
        {
            ChannelScope? allowList = options.Binding.ToChannelScope();
            if (allowList is null || !string.Equals(allowList.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                // Without an allow-list nothing may be read; a binding to another tenant than the bot's is a mistake.
                logger.LogError(
                    "[rsc-check] PlanSync:Binding:TenantId, TeamId and ChannelId must be set (user-secrets), "
                    + "and the tenant must be the bot's tenant (AzureAd:TenantId). Nothing was started.");
                return ExitCodes.InvalidConfiguration;
            }

            GraphThreadReader reader = new(graphHttp, BotGraphTokenSource.FromServices(host.Services, tenantId), options.Window);
            ThreadReadCheck check = new(allowList, options.Window, reader, TimeProvider.System);

            ThreadReadCheckHandler.Register(teamsApp, builder.Configuration["AzureAd:ClientId"]!, check, logger, TimeProvider.System);
            logger.LogInformation(
                "[rsc-check] Thread-read check is ON: a mention in the bound channel reads that thread through Graph and "
                + "answers with counts; any other message is only counted.");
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
        return ExitCodes.Ok;
    }

    private static string FirstLine(string message) => message.ReplaceLineEndings("\n").Split('\n')[0];
}
