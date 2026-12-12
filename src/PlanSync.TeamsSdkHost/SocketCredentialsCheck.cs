using Microsoft.Extensions.Configuration;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// Socket Mode cannot start without the bot's own credentials, and the SDK's error for a missing one is not friendly.
/// This checks that the settings exist BEFORE connecting, and names the missing KEYS only: a value is never printed.
/// The values live in dotnet user-secrets (docs/adr/0004), never in this repository.
/// </summary>
public static class SocketCredentialsCheck
{
    public static readonly string[] RequiredKeys =
    [
        "AzureAd:TenantId",
        "AzureAd:ClientId",
        "AzureAd:ClientCredentials:0:ClientSecret",
    ];

    public static IReadOnlyList<string> MissingKeys(IConfiguration configuration)
        => [.. RequiredKeys.Where(key => string.IsNullOrWhiteSpace(configuration[key]))];

    public static void EnsureComplete(IConfiguration configuration)
    {
        IReadOnlyList<string> missing = MissingKeys(configuration);
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Socket Mode needs these settings: {string.Join(", ", missing)}. " +
                "Set them with dotnet user-secrets (docs/adr/0004). Values are never printed or stored in the repository.");
        }
    }
}
