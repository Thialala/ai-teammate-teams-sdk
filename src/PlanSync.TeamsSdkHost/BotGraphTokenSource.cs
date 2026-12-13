using Microsoft.Extensions.DependencyInjection;
using Microsoft.Teams.Core.Hosting;
using PlanSync.Modules.Graph;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Graph tokens for the bot's OWN identity, through the Teams SDK's token provider: the same Microsoft.Identity.Web
/// configuration (<c>AzureAd</c>) the bot uses to talk to Teams. Locally that is the client secret in user-secrets;
/// hosted in Azure the same code takes a certificate, a federated credential or a managed identity (docs/adr/0008).
/// </summary>
internal sealed class BotGraphTokenSource(BotTokenProvider provider, string tenantId) : IGraphTokenSource
{
    public const string GraphScope = "https://graph.microsoft.com/.default";

    /// <summary>The configuration section the SDK reads the bot identity from, and the key it registers the provider under.</summary>
    public const string IdentitySection = "AzureAd";

    /// <summary>
    /// The SDK registers its token provider as a KEYED singleton (key = identity section), not as a plain service:
    /// <c>GetService&lt;BotTokenProvider&gt;()</c> returns null.
    /// </summary>
    public static BotGraphTokenSource FromServices(IServiceProvider services, string tenantId)
        => new(services.GetRequiredKeyedService<BotTokenProvider>(IdentitySection), tenantId);

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
        // The SDK returns the bare token, without the "Bearer " scheme: the reader adds it.
        => await provider.GetAppTokenAsync(GraphScope, tenantId, ct)
           ?? throw new InvalidOperationException("The bot identity has no credential that can obtain a Graph token.");
}
