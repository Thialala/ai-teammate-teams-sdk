using System.Text.Json;
using System.Text.Json.Serialization;
using PlanSync.Contracts;
using PlanSync.TeamsSdkHost;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>Everything must be safe and offline unless someone explicitly turns it on.</summary>
public class HostSafetyTests
{
    [Fact]
    public void Defaults_open_no_connection_and_enable_nothing()
        => AssertEverythingIsOff(new PlanSyncOptions());

    [Fact]
    public void Shipped_appsettings_keep_every_default_safe()
    {
        string json = File.ReadAllText(WorkspaceRoot.Combine("src", "PlanSync.TeamsSdkHost", "appsettings.json"));
        JsonSerializerOptions serializer = new() { Converters = { new JsonStringEnumConverter() } };

        PlanSyncOptions? options = JsonDocument.Parse(json).RootElement
            .GetProperty(PlanSyncOptions.SectionName)
            .Deserialize<PlanSyncOptions>(serializer);

        Assert.NotNull(options);
        AssertEverythingIsOff(options);
    }

    [Theory]
    [InlineData("https://localhost:5443")]
    [InlineData("http://127.0.0.1:5000")]
    [InlineData("http://[::1]:5000")]
    public void Https_profile_accepts_loopback_addresses(string url)
        => LoopbackOnlyGuard.EnsureLoopbackOnly([url]);

    [Theory]
    [InlineData("http://0.0.0.0:5000")]
    [InlineData("http://+:80")]
    [InlineData("http://*:80")]
    [InlineData("https://example.com:443")]
    [InlineData("https://192.168.1.20:5443")]
    public void Https_profile_refuses_any_address_reachable_from_elsewhere(string url)
        => Assert.Throws<InvalidOperationException>(() => LoopbackOnlyGuard.EnsureLoopbackOnly([url]));

    [Fact]
    public void Launch_profiles_never_contain_credentials()
    {
        string launchSettings = File.ReadAllText(
            WorkspaceRoot.Combine("src", "PlanSync.TeamsSdkHost", "Properties", "launchSettings.json"));

        Assert.DoesNotContain("ClientSecret", launchSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AzureAd__", launchSettings, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Two_diagnostic_checks_switched_on_together_are_detected_so_the_host_refuses_to_start(bool probe, bool read, bool reply)
    {
        // Each check registers its own message handler: two of them would both answer the same mention.
        PlanSyncOptions options = new() { ConnectivityProbeEnabled = probe, ThreadReadCheckEnabled = read, ThreadReplyCheckEnabled = reply };

        Assert.True(SocketHost.EnabledChecks(options) > 1);
    }

    private static void AssertEverythingIsOff(PlanSyncOptions options)
    {
        Assert.Equal(TransportMode.Disabled, options.Transport);
        Assert.True(options.RequireMention);
        Assert.False(options.PassiveProcessingEnabled);
        Assert.False(options.WritesEnabled);
        Assert.False(options.LiveModelEnabled);
        Assert.False(options.UxSmokeTestEnabled);
        Assert.False(options.ConnectivityProbeEnabled);
        Assert.False(options.ThreadReadCheckEnabled);
        Assert.False(options.ThreadReplyCheckEnabled);
        Assert.Equal(0, SocketHost.EnabledChecks(options));

        // The P5 check waits a few seconds before replying, and one thread cannot pile up unbounded work.
        Assert.Equal((TimeSpan.FromSeconds(5), 8), (options.ThreadReplyCheckDelay, options.MaxQueuedRunsPerThread));

        // No allow-list is shipped: without the tenant, team and channel IDs (user-secrets), nothing can be read.
        Assert.Null(options.Binding.ToChannelScope());

        // No plan file either, and nobody has confirmed that the channel may see it: the pilot cannot start (P6).
        Assert.Null(options.Binding.ToPlanBinding());
        Assert.False(options.Binding.PlanVisibleToChannelMembers);

        // No model is configured by default, and the windows are bounded.
        Assert.Null(options.Model.ProjectEndpoint);
        Assert.Null(options.Model.Deployment);
        Assert.Null(options.Model.TenantId);
        Assert.Equal((TimeSpan.FromDays(7), 40, 3), (options.Window.MaxAge, options.Window.MaxMessages, options.Window.MaxPages));
        Assert.Equal(TimeSpan.FromHours(24), options.ProposalTimeToLive);
    }
}
