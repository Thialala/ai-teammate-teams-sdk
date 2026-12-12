using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.SocketMode;
using PlanSync.Contracts;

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
        TeamsBotApplication teamsApp = host.UseTeamsBotApplication();
        ILogger logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PlanSync.Socket");

        SocketLifecycleLogging.Attach(teamsApp, logger);

        // Startup succeeds only when every configured region is connected (amer, emea, apac by default).
        await host.StartAsync();
        SocketLifecycleLogging.LogSnapshot(teamsApp, logger);
        await host.WaitForShutdownAsync();
        return 0;
    }
}
