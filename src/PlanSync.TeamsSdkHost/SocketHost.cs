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
        string appId = builder.Configuration["AzureAd:ClientId"]!;

        if (EnabledChecks(options) > 1)
        {
            logger.LogError("[socket] Only one check can run at a time (probe, thread-read check, thread-reply check): enable one of them.");
            return ExitCodes.InvalidConfiguration;
        }

        if (options.ConnectivityProbeEnabled)
        {
            // The probe answers only the tenant the bot's own credentials belong to.
            ConnectivityProbe.Register(teamsApp, tenantId, logger, TimeProvider.System);
            logger.LogInformation("[probe] Connectivity probe is ON: it answers an @mention with a fixed text and reads nothing.");
        }

        // The Graph clients and the per-thread work queue live as long as the host. Disposing the queue at the end
        // cancels the background work still running and drops what is still waiting. File downloads get their own
        // client: it never follows a redirect by itself, so the Graph token cannot leave Graph (see GraphFileReader).
        // Uploads (P8) also get their own client: it never carries the Graph token (see GraphFileWriter).
        using HttpClient graphHttp = GraphThreadReader.CreateHttpClient();
        using HttpClient fileHttp = GraphFileReader.CreateHttpClient();
        using HttpClient uploadHttp = GraphFileWriter.CreateUploadHttpClient();
        await using ThreadWorkQueue threadQueue = new(
            options.MaxQueuedRunsPerThread,
            (thread, e) => logger.LogError(
                "[queue] Background work failed in thread {Tag} ({ErrorType}).", ThreadTags.Of(thread), e.GetType().Name));

        if (options.ThreadReadCheckEnabled || options.ThreadReplyCheckEnabled)
        {
            ChannelScope? allowList = options.Binding.ToChannelScope();
            if (allowList is null || !string.Equals(allowList.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                // Without an allow-list nothing may be read; a binding to another tenant than the bot's is a mistake.
                logger.LogError(
                    "[socket] PlanSync:Binding:TenantId, TeamId and ChannelId must be set (user-secrets), "
                    + "and the tenant must be the bot's tenant (AzureAd:TenantId). Nothing was started.");
                return ExitCodes.InvalidConfiguration;
            }

            GraphThreadReader reader = new(graphHttp, BotGraphTokenSource.FromServices(host.Services, tenantId), options.Window);

            if (options.ThreadReadCheckEnabled)
            {
                ThreadReadCheck check = new(allowList, options.Window, reader, TimeProvider.System);
                ThreadReadCheckHandler.Register(teamsApp, appId, check, logger, TimeProvider.System);
                logger.LogInformation(
                    "[rsc-check] Thread-read check is ON: a mention in the bound channel reads that thread through Graph and "
                    + "answers with counts; any other message is only counted.");
            }
            else
            {
                ThreadReplyCheck check = new(
                    allowList,
                    threadQueue,
                    SdkThreadReplyTransport.ForSdk(teamsApp, appId),
                    reader,
                    TimeProvider.System,
                    options.ThreadReplyCheckDelay,
                    run => ThreadReplyCheckHandler.LogRun(logger, run));
                ThreadReplyCheckHandler.Register(teamsApp, appId, check, logger, TimeProvider.System);
                logger.LogInformation(
                    "[thread-check] Thread-reply check is ON: a mention in the bound channel gets a reply {Delay} s later, "
                    + "from background work, and its place under the root is checked through Graph.",
                    options.ThreadReplyCheckDelay.TotalSeconds);
            }
        }
        else if (EnabledChecks(options) == 0)
        {
            // No diagnostic check: this is the pilot (P6). It refuses to start rather than run half-configured.
            // The model key (if that mode is chosen) is read here, passed on, and never logged.
            string? modelApiKey = builder.Configuration[ModelOptions.ApiKeySetting];
            IReadOnlyList<string> problems = PilotSetup.Problems(options, tenantId, !string.IsNullOrWhiteSpace(modelApiKey));
            if (problems.Count > 0)
            {
                foreach (string problem in problems)
                {
                    logger.LogError("[pilot] {Problem}", problem);
                }

                logger.LogError("[pilot] Nothing was started.");
                return ExitCodes.InvalidConfiguration;
            }

            PlanBinding binding = options.Binding.ToPlanBinding()!;
            BotGraphTokenSource graphTokens = BotGraphTokenSource.FromServices(host.Services, tenantId);

            PilotRunners pilot = PilotSetup.CreateRunner(
                options,
                binding,
                threadQueue,
                new GraphThreadReader(graphHttp, graphTokens, options.Window),
                new GraphPlanDocumentStore(new GraphFileReader(fileHttp, graphTokens), new GraphFileWriter(graphHttp, uploadHttp, graphTokens)),
                PilotSetup.CreateExtractor(options, modelApiKey, logger),
                SdkThreadReplyTransport.ForSdk(teamsApp, appId),
                TimeProvider.System,
                run => ThreadDecisionHandler.LogRun(logger, run),
                run => CardActionHandler.LogRun(logger, run));
            ThreadDecisionHandler.Register(teamsApp, appId, pilot.Messages, options.NativeProgressEnabled, logger, TimeProvider.System);
            CardActionHandler.Register(
                teamsApp, appId, new ChannelScope(binding.TenantId, binding.TeamId, binding.ChannelId), pilot.Cards, logger, TimeProvider.System);
            logger.LogInformation(
                "[pilot] PlanSync pilot is ON: mention-only. A mention in the bound channel reads that thread and the bound plan "
                + "file, then posts a proposal card in the same thread or stays silent.");
            logger.LogInformation(
                options.WritesEnabled
                    ? "[pilot] Writes: ON for {Approvers} approver(s). Approve replaces the plan's values once, after the last checks."
                    : "[pilot] Writes: OFF (PlanSync:WritesEnabled=false). Approve is shown disabled; Review changes works. {Approvers} approver(s) configured.",
                binding.ApproverObjectIds.Length);
            logger.LogInformation(
                options.NativeProgressEnabled
                    ? "[pilot] Progress: native Teams steps under the mention (public preview); if Teams refuses them, the answer lists them."
                    : "[pilot] Progress: native steps OFF (PlanSync:NativeProgressEnabled=false); the answer lists the three steps.");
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

    /// <summary>How many diagnostic checks are switched on. Each one registers its own message handler: only one may run.</summary>
    internal static int EnabledChecks(PlanSyncOptions options)
        => new[] { options.ConnectivityProbeEnabled, options.ThreadReadCheckEnabled, options.ThreadReplyCheckEnabled }.Count(on => on);
}
