using Microsoft.Teams.Apps;
using PlanSync.Contracts;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Prepared HTTPS delivery (the profile Microsoft recommends for production). Same handlers as Socket Mode.
/// Never exposed by default: it only listens on loopback, and anything else is refused at startup.
/// Exposing a public endpoint, provisioning hosting or switching the bot registration needs explicit approval.
/// </summary>
internal static class HttpsHost
{
    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
        builder.Services.AddSingleton(options);
        builder.Services.AddTeamsBotApplication(teams => teams.ReplyMode = ReplyMode.Thread);

        WebApplication app = builder.Build();
        LoopbackOnlyGuard.EnsureLoopbackOnly(app.Urls.Concat(
            (app.Configuration["urls"] ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)));

        app.UseTeamsBotApplication();
        await app.RunAsync();
        return 0;
    }
}

/// <summary>Refuses to start an HTTPS listener that could be reached from another machine.</summary>
internal static class LoopbackOnlyGuard
{
    public static void EnsureLoopbackOnly(IEnumerable<string> urls)
    {
        foreach (string url in urls)
        {
            // Kestrel wildcard forms ("http://+:80", "http://*:80") are not valid Uris and are never loopback.
            bool isLoopback = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsLoopback;
            if (!isLoopback)
            {
                throw new InvalidOperationException(
                    $"Refusing to listen on '{url}': the HTTPS profile may only bind to loopback until a public " +
                    "endpoint is explicitly approved.");
            }
        }
    }
}
