using System.Text.Json;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// The rules of the pilot manifest (prompt P3-P5, item 3). They run against the reference manifest now,
/// and against the downloaded manifest of the real registration in P4.
/// </summary>
public class AppPackageTests
{
    private static JsonDocument LoadManifest()
        => JsonDocument.Parse(File.ReadAllText(WorkspaceRoot.Combine("appPackage", "manifest.reference.json")));

    [Fact]
    public void Bot_is_installable_in_teams_only()
    {
        using JsonDocument manifest = LoadManifest();
        JsonElement bot = Assert.Single(manifest.RootElement.GetProperty("bots").EnumerateArray());

        string[] scopes = [.. bot.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!)];
        Assert.Equal(["team"], scopes);
    }

    [Fact]
    public void Only_channel_message_read_group_is_requested_as_application_rsc()
    {
        using JsonDocument manifest = LoadManifest();
        JsonElement[] rsc = [.. manifest.RootElement.GetProperty("authorization").GetProperty("permissions")
            .GetProperty("resourceSpecific").EnumerateArray()];

        JsonElement permission = Assert.Single(rsc);
        Assert.Equal("ChannelMessage.Read.Group", permission.GetProperty("name").GetString());
        Assert.Equal("Application", permission.GetProperty("type").GetString());
    }

    [Fact]
    public void No_broad_send_or_membership_permission_appears_anywhere_in_the_manifest()
    {
        string raw = File.ReadAllText(WorkspaceRoot.Combine("appPackage", "manifest.reference.json"));

        Assert.DoesNotContain(".All\"", raw);
        Assert.DoesNotContain(".Send.", raw);
        Assert.DoesNotContain("Member.", raw);
        Assert.DoesNotContain("copilotAgents", raw);
    }

    [Fact]
    public void Entra_identity_is_bound_to_the_bot()
    {
        using JsonDocument manifest = LoadManifest();
        string? botId = manifest.RootElement.GetProperty("bots")[0].GetProperty("botId").GetString();
        string? webAppId = manifest.RootElement.GetProperty("webApplicationInfo").GetProperty("id").GetString();

        Assert.False(string.IsNullOrWhiteSpace(botId));
        Assert.Equal(botId, webAppId);
    }

    [Fact]
    public void Pilot_has_a_distinct_display_name_and_a_semantic_version()
    {
        using JsonDocument manifest = LoadManifest();

        Assert.Equal("PlanSync Ignite", manifest.RootElement.GetProperty("name").GetProperty("short").GetString());
        Assert.True(Version.TryParse(manifest.RootElement.GetProperty("version").GetString(), out _));
    }
}
