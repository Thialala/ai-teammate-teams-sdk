using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PlanSync.Contracts;
using PlanSync.TeamsSdkHost;

// PlanSync entry point.
//
// The delivery mode decides which kind of host must be built (generic host for Socket Mode, ASP.NET Core for HTTPS),
// so the PlanSync section is read first, with a small bootstrap configuration. Same order as the hosts use:
// appsettings.json < user-secrets (local only, outside the repository) < environment variables < command line.
// For example: PlanSync__Transport=Socket. The pilot binding (PlanSync:Binding:*) lives in user-secrets.
IConfiguration bootstrap = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddUserSecrets(typeof(SocketHost).Assembly, optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();

PlanSyncOptions options = bootstrap.GetSection(PlanSyncOptions.SectionName).Get<PlanSyncOptions>()
    ?? new PlanSyncOptions();

// Operator command (P4): read one thread through Graph once and print codes and counts. See GraphReadCheckCommand.
if (args is [GraphReadCheckCommand.Name, ..])
{
    return await GraphReadCheckCommand.RunAsync(args[1..], options);
}

switch (options.Transport)
{
    case TransportMode.Disabled:
        // Safe default: no listener, no WebSocket, no cloud call.
        using (ILoggerFactory loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole()))
        {
            loggerFactory.CreateLogger("PlanSync").LogInformation(
                "PlanSync started with Transport=Disabled: no network connection is opened. " +
                "Set PlanSync__Transport=Socket (local pilot) or Https once the matching phase is approved.");
        }

        return 0;

    case TransportMode.Socket:
        return await SocketHost.RunAsync(args, options);

    case TransportMode.Https:
        return await HttpsHost.RunAsync(args, options);

    default:
        throw new InvalidOperationException($"Unsupported transport '{options.Transport}'.");
}
