using System.Text.Json;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// The rules of the pilot manifest (prompt P3-P5, item 3). They always run against the reference manifest. In P4 they also
/// run against the manifest downloaded from the real registration, when its path is given (it stays outside the repository):
/// <code>
///   $env:PLANSYNC_ACTUAL_MANIFEST = "$env:TEMP\plansync-manifest.json"; dotnet test --filter AppPackageTests
/// </code>
/// </summary>
public class AppPackageTests
{
    public const string ActualManifestVariable = "PLANSYNC_ACTUAL_MANIFEST";

    public static TheoryData<string> Manifests()
    {
        TheoryData<string> manifests = [WorkspaceRoot.Combine("appPackage", "manifest.reference.json")];
        if (Environment.GetEnvironmentVariable(ActualManifestVariable) is { Length: > 0 } actual)
        {
            manifests.Add(actual);
        }

        return manifests;
    }

    private static JsonDocument Load(string path) => JsonDocument.Parse(File.ReadAllText(path));

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Bot_is_installable_in_teams_only(string path)
    {
        using JsonDocument manifest = Load(path);
        JsonElement bot = Assert.Single(manifest.RootElement.GetProperty("bots").EnumerateArray());

        string[] scopes = [.. bot.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!)];
        Assert.Equal(["team"], scopes);
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Only_channel_message_read_group_is_requested_as_application_rsc(string path)
    {
        using JsonDocument manifest = Load(path);
        JsonElement[] rsc = [.. manifest.RootElement.GetProperty("authorization").GetProperty("permissions")
            .GetProperty("resourceSpecific").EnumerateArray()];

        JsonElement permission = Assert.Single(rsc);
        Assert.Equal("ChannelMessage.Read.Group", permission.GetProperty("name").GetString());
        Assert.Equal("Application", permission.GetProperty("type").GetString());
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void No_broad_send_or_membership_permission_appears_anywhere_in_the_manifest(string path)
    {
        string raw = File.ReadAllText(path);

        Assert.DoesNotContain(".All\"", raw);
        Assert.DoesNotContain(".Send.", raw);
        Assert.DoesNotContain("Member.", raw);
        Assert.DoesNotContain("copilotAgents", raw);
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Channel_support_is_the_minimum_teams_requires_and_the_code_keeps_private_and_shared_channels_out(string path)
    {
        // Teams refuses to install an app without "supportsChannelFeatures": "tier1" (observed 13/12/2026, ADR 0008), although
        // the pilot excludes private and shared channels (guide §4). So the manifest declares exactly tier1, never the legacy
        // "supportedChannelTypes", and the exclusion is enforced by ScopePolicy (NotStandardChannel, see ContextTests).
        using JsonDocument manifest = Load(path);

        Assert.Equal("tier1", manifest.RootElement.GetProperty("supportsChannelFeatures").GetString());
        Assert.False(manifest.RootElement.TryGetProperty("supportedChannelTypes", out _));
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Entra_identity_is_bound_to_the_bot(string path)
    {
        using JsonDocument manifest = Load(path);
        string? botId = manifest.RootElement.GetProperty("bots")[0].GetProperty("botId").GetString();
        string? webAppId = manifest.RootElement.GetProperty("webApplicationInfo").GetProperty("id").GetString();

        Assert.False(string.IsNullOrWhiteSpace(botId));
        Assert.Equal(botId, webAppId);
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Pilot_has_a_distinct_display_name_and_a_semantic_version(string path)
    {
        using JsonDocument manifest = Load(path);

        Assert.Equal("PlanSync Ignite", manifest.RootElement.GetProperty("name").GetProperty("short").GetString());
        Assert.True(Version.TryParse(manifest.RootElement.GetProperty("version").GetString(), out _));
    }
}
