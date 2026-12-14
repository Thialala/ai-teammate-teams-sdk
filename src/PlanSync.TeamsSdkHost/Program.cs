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

// Operator commands: one action, codes and counts printed, then exit. None of them listens to Teams.
//   graph-check (P4)  read one thread through Graph            see GraphReadCheckCommand
//   plan-check  (P6)  read the bound plan file through Graph   see PlanCheckCommand
//   model-check (P6)  two real model calls on synthetic data   see ModelCheckCommand
//   write-check (P8)  prove the write grant and its guards     see WriteCheckCommand
switch (args)
{
    case [GraphReadCheckCommand.Name, ..]:
        return await GraphReadCheckCommand.RunAsync(args[1..], options);
    case [PlanCheckCommand.Name, ..]:
        return await PlanCheckCommand.RunAsync(args[1..], options);
    case [ModelCheckCommand.Name, ..]:
        return await ModelCheckCommand.RunAsync(args[1..], options, bootstrap[ModelOptions.ApiKeySetting]);
    case [WriteCheckCommand.Name, ..]:
        return await WriteCheckCommand.RunAsync(args[1..], options);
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
