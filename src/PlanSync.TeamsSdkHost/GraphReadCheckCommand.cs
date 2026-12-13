using Microsoft.Extensions.Hosting;
using Microsoft.Teams.Apps;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// An operator command, not part of the agent: read ONE thread once through Graph, with the configured identity, and
/// print what happened as codes and counts. It exists to prove what Graph allows and refuses (P4):
/// <code>
///   dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline -- graph-check --team &lt;GUID&gt; --channel &lt;19:...&gt; --root &lt;ID&gt;
/// </code>
/// It never prints a message text, an author or a token. It does not apply the allow-list on purpose: its job is to
/// show that Graph itself refuses a team without consent, or an identity without consent.
/// </summary>
internal static class GraphReadCheckCommand
{
    public const string Name = "graph-check";

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        if (!TryParse(args, out string team, out string channel, out string root))
        {
            Console.Error.WriteLine($"Usage: {Name} --team <Graph team GUID> --channel <19:...@thread.tacv2> --root <root message ID>");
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

        using HttpClient http = GraphThreadReader.CreateHttpClient();
        GraphThreadReader reader = new(http, BotGraphTokenSource.FromServices(host.Services, tenantId), options.Window);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));

        ThreadWindow result = await reader.ReadAsync(new ThreadKey(clientId, tenantId, team, channel, root), timeout.Token);

        // The root and the replies are reported separately: "root read, replies refused" is a different finding.
        bool rootRead = result.Messages.Any(m => m.IsRoot);
        int replies = result.Messages.Count(m => !m.IsRoot);
        Console.WriteLine($"{Name}: identity={clientId}");
        Console.WriteLine(
            $"{Name}: root={(rootRead ? "read" : "not-read")} replies={replies} complete={result.IsComplete} "
            + $"issue={(object?)result.Issue ?? "none"} graphRequests={reader.RequestCount}");

        return result.IsComplete ? ExitCodes.Ok : ExitCodes.ThreadNotRead;
    }

    internal static bool TryParse(string[] args, out string team, out string channel, out string root)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            values[args[i]] = args[i + 1];
        }

        team = values.GetValueOrDefault("--team", string.Empty).Trim();
        channel = values.GetValueOrDefault("--channel", string.Empty).Trim();
        root = values.GetValueOrDefault("--root", string.Empty).Trim();
        return args.Length == 6 && team.Length > 0 && channel.Length > 0 && root.Length > 0;
    }
}
