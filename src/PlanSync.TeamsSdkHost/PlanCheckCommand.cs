using Microsoft.Extensions.Hosting;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// An operator command, not part of the agent: read the plan file once through Graph, with the app's own identity,
/// and print what happened as codes and counts (P6). It proves the two halves of the file grant:
/// <code>
///   dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- plan-check
///   dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- plan-check --item &lt;another item ID&gt;
/// </code>
/// The first reads the bound file (expected: read). The second asks for another file of the SAME library (expected:
/// refused), because the app was granted one file, not the library. It never prints a plan value, a label or a token.
/// </summary>
internal static class PlanCheckCommand
{
    public const string Name = "plan-check";

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        if (!TryParse(args, out string? otherItem))
        {
            Console.Error.WriteLine($"Usage: {Name} [--item <another item ID in the same drive>]");
            return ExitCodes.InvalidConfiguration;
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Same Teams registration as the socket host (identity, token provider); nothing connects, the host is never started.
        SocketHost.AddSocketTeams(builder.Services);
        using IHost host = builder.Build();

        string[] missing = [.. SocketCredentialsCheck.MissingKeys(builder.Configuration)];
        if (missing.Length > 0)
        {
            Console.Error.WriteLine($"{Name}: missing settings (user-secrets): {string.Join(", ", missing)}");
            return ExitCodes.InvalidConfiguration;
        }

        string tenantId = builder.Configuration["AzureAd:TenantId"]!;
        string clientId = builder.Configuration["AzureAd:ClientId"]!;

        PlanBinding? binding = options.Binding.ToPlanBinding();
        if (binding is null || !string.Equals(binding.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"{Name}: PlanSync:Binding:TenantId, TeamId, ChannelId, DriveId and ItemId must be set (user-secrets), "
                + "and the tenant must be the bot's tenant (AzureAd:TenantId).");
            return ExitCodes.InvalidConfiguration;
        }

        // Another item is only ever looked for in the bound drive: the command cannot be pointed at another library.
        bool bound = otherItem is null || otherItem == binding.ItemId;
        PlanBinding target = bound ? binding : binding with { ItemId = otherItem! };

        using HttpClient http = GraphFileReader.CreateHttpClient();
        GraphFileReader files = new(http, BotGraphTokenSource.FromServices(host.Services, tenantId));
        GraphPlanDocumentStore store = new(files);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));

        Console.WriteLine($"{Name}: identity={clientId} item={(bound ? "bound" : "other")}");
        try
        {
            PlanDocumentSnapshot plan = await store.ReadAsync(target, timeout.Token);
            Console.WriteLine($"{Name}: outcome=read fields={plan.Fields.Length} version={(plan.VersionId.Length > 0 ? "present" : "missing")} graphRequests={files.RequestCount}");
            return ExitCodes.Ok;
        }
        catch (PlanDocumentException e)
        {
            Console.WriteLine($"{Name}: outcome=not-read problem={e.Problem} graphRequests={files.RequestCount}");
            return ExitCodes.PlanNotRead;
        }
    }

    internal static bool TryParse(string[] args, out string? otherItem)
    {
        otherItem = null;
        if (args.Length == 0)
        {
            return true;
        }

        if (args is ["--item", var item] && !string.IsNullOrWhiteSpace(item))
        {
            otherItem = item.Trim();
            return true;
        }

        return false;
    }
}
