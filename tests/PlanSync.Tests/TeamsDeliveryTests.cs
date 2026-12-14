using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Core.Schema;
using PlanSync.Modules.Teams;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P3 offline guarantees about the Teams path: duplicate deliveries, the connectivity probe's rules, reading a real SDK
/// Activity, and the credentials check. Nothing here connects to Teams; the live proof is a separate, approved step.
/// </summary>
public class TeamsDeliveryTests
{
    private const string BotId = "28:bot-app-id";

    private static ManualTimeProvider Clock() => new(Now);

    // ---- Duplicate deliveries ----------------------------------------------------------------------

    [Fact]
    public void A_second_delivery_of_the_same_activity_is_dropped()
    {
        ActivityDeduplicator seen = new(Clock());

        Assert.True(seen.TryFirstSeen("act-1"));
        Assert.False(seen.TryFirstSeen("act-1"));
        Assert.True(seen.TryFirstSeen("act-2"));
    }

    [Fact]
    public void An_activity_is_forgotten_after_the_window_and_the_memory_is_bounded()
    {
        ManualTimeProvider clock = Clock();
        ActivityDeduplicator seen = new(clock, TimeSpan.FromMinutes(10), capacity: 2);

        Assert.True(seen.TryFirstSeen("a"));
        Assert.True(seen.TryFirstSeen("b"));
        Assert.True(seen.TryFirstSeen("c")); // capacity 2: "a", the oldest, is evicted
        Assert.True(seen.TryFirstSeen("a"));

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.True(seen.TryFirstSeen("c")); // older than the window: forgotten
    }

    [Fact]
    public async Task Sixty_four_simultaneous_deliveries_of_one_activity_are_answered_once()
    {
        ActivityDeduplicator seen = new(Clock());

        bool[] results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => seen.TryFirstSeen("act-1"))));

        Assert.Equal(1, results.Count(r => r));
    }

    // ---- The probe's rules -------------------------------------------------------------------------

    private static ProbeInput Good(string id = "act-1") => new(id, TenantId, IsChannelConversation: true, SenderIsUser: true, MentionsThisApp: true);

    private static ProbeAction Decide(ProbeInput input, ActivityDeduplicator? seen = null)
        => ConnectivityProbePolicy.Decide(input, TenantId, seen ?? new ActivityDeduplicator(Clock()));

    [Fact]
    public void A_mention_from_a_person_in_a_channel_of_the_expected_tenant_gets_a_reply()
        => Assert.Equal(ProbeAction.Reply, Decide(Good()));

    [Fact]
    public void Anything_else_gets_silence()
    {
        Assert.Equal(ProbeAction.IgnoreNoActivityId, Decide(Good(id: "")));
        Assert.Equal(ProbeAction.IgnoreWrongTenant, Decide(Good() with { TenantId = "another-tenant" }));
        Assert.Equal(ProbeAction.IgnoreWrongTenant, Decide(Good() with { TenantId = null }));
        Assert.Equal(ProbeAction.IgnoreNotChannel, Decide(Good() with { IsChannelConversation = false }));
        Assert.Equal(ProbeAction.IgnoreSenderNotUser, Decide(Good() with { SenderIsUser = false }));
        Assert.Equal(ProbeAction.IgnoreNoMention, Decide(Good() with { MentionsThisApp = false }));
    }

    [Fact]
    public void The_tenant_id_is_compared_without_regard_to_case()
        => Assert.Equal(ProbeAction.Reply, Decide(Good() with { TenantId = TenantId.ToUpperInvariant() }));

    [Fact]
    public void A_repeated_delivery_is_ignored_and_a_message_that_was_not_answered_is_not_remembered()
    {
        ActivityDeduplicator seen = new(Clock());

        Assert.Equal(ProbeAction.IgnoreNoMention, Decide(Good() with { MentionsThisApp = false }, seen));
        Assert.Equal(ProbeAction.Reply, Decide(Good(), seen));
        Assert.Equal(ProbeAction.IgnoreDuplicate, Decide(Good(), seen));
    }

    // ---- Reading a real SDK Activity ---------------------------------------------------------------

    /// <summary>A channel message shaped like the ones the Teams service sends. Every identifier is synthetic.</summary>
    private static MessageActivity ChannelMessage(
        string mentionedId = BotId,
        bool withMention = true,
        string conversationType = "channel",
        string? senderObjectId = Alex,
        string tenant = TenantId)
    {
        object?[] entities = withMention
            ? [new { type = "mention", text = "<at>PlanSync Ignite</at>", mentioned = new { id = mentionedId, name = "PlanSync Ignite" } }]
            : [];

        string json = JsonSerializer.Serialize(new
        {
            type = "message",
            id = "1700000000001",
            channelId = "msteams",
            serviceUrl = "https://smba.example.test/emea/",
            from = new { id = "29:user", aadObjectId = senderObjectId, name = "Alex" },
            recipient = new { id = BotId, name = "PlanSync Ignite" },
            conversation = new { id = "19:channel@thread.tacv2;messageid=1700000000000", conversationType, tenantId = tenant },
            text = "<at>PlanSync Ignite</at> a message nobody should log",
            entities,
            channelData = new
            {
                tenant = new { id = tenant },
                team = new { id = "19:team", aadGroupId = TeamId },
                channel = new { id = "19:channel@thread.tacv2" },
            },
        });

        return MessageActivity.FromActivity(CoreActivity.FromJsonString(json));
    }

    [Fact]
    public void A_real_channel_mention_is_described_with_the_facts_the_policy_needs()
    {
        ProbeInput input = ConnectivityProbe.Describe(ChannelMessage());

        Assert.Equal(new ProbeInput("1700000000001", TenantId, IsChannelConversation: true, SenderIsUser: true, MentionsThisApp: true), input);
        Assert.Equal(ProbeAction.Reply, Decide(input));
    }

    [Fact]
    public void A_mention_of_somebody_else_is_not_a_mention_of_this_app()
    {
        Assert.False(ConnectivityProbe.Describe(ChannelMessage(mentionedId: "29:someone-else")).MentionsThisApp);
        Assert.False(ConnectivityProbe.Describe(ChannelMessage(withMention: false)).MentionsThisApp);
    }

    [Fact]
    public void A_personal_chat_and_a_sender_without_an_object_id_are_described_as_such()
    {
        Assert.False(ConnectivityProbe.Describe(ChannelMessage(conversationType: "personal")).IsChannelConversation);
        Assert.False(ConnectivityProbe.Describe(ChannelMessage(senderObjectId: null)).SenderIsUser);
    }

    [Fact]
    public void The_fixed_reply_is_the_only_thing_the_probe_says()
    {
        Assert.Equal("PlanSync is connected. This was a connectivity check: nothing was read or analysed.", ConnectivityProbe.ReplyText);
    }

    // ---- Credentials -------------------------------------------------------------------------------

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Missing_credentials_are_reported_by_key_name_only()
    {
        IConfiguration partial = Config(("AzureAd:TenantId", "tenant-1"), ("AzureAd:ClientId", " "));

        Assert.Equal(["AzureAd:ClientId", "AzureAd:ClientCredentials:0:ClientSecret"], SocketCredentialsCheck.MissingKeys(partial));

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => SocketCredentialsCheck.EnsureComplete(partial));
        Assert.Contains("AzureAd:ClientId", error.Message);
        Assert.DoesNotContain("tenant-1", error.Message); // a value is never printed, not even a non-secret one
    }

    [Fact]
    public void Complete_credentials_pass_and_the_secret_never_appears_in_anything_the_check_produces()
    {
        const string secret = "s3cr3t-value-for-the-test";
        IConfiguration complete = Config(
            ("AzureAd:TenantId", "tenant-1"),
            ("AzureAd:ClientId", "client-1"),
            ("AzureAd:ClientCredentials:0:ClientSecret", secret));

        SocketCredentialsCheck.EnsureComplete(complete);

        Assert.Empty(SocketCredentialsCheck.MissingKeys(complete));
        Assert.DoesNotContain(secret, string.Join('\n', SocketCredentialsCheck.RequiredKeys));
    }

    // ---- Launch profiles ---------------------------------------------------------------------------

    [Fact]
    public void Only_the_diagnostic_profiles_turn_their_check_on_and_only_named_profiles_enable_the_model_or_writes()
    {
        string json = File.ReadAllText(WorkspaceRoot.Combine("src", "PlanSync.TeamsSdkHost", "Properties", "launchSettings.json"));
        JsonElement profiles = JsonDocument.Parse(json).RootElement.GetProperty("profiles");

        foreach (JsonProperty profile in profiles.EnumerateObject())
        {
            JsonElement environment = profile.Value.GetProperty("environmentVariables");
            string? Setting(string name) => environment.TryGetProperty(name, out JsonElement v) ? v.GetString() : null;

            Assert.Equal(profile.Name == "PlanSync-Probe" ? "true" : null, Setting("PlanSync__ConnectivityProbeEnabled"));
            Assert.Equal(profile.Name == "PlanSync-RscCheck" ? "true" : null, Setting("PlanSync__ThreadReadCheckEnabled"));
            Assert.Equal(profile.Name == "PlanSync-ThreadCheck" ? "true" : null, Setting("PlanSync__ThreadReplyCheckEnabled"));

            // Only the profile named for it reaches the real model (and costs tokens).
            Assert.Equal(profile.Name == "PlanSync-LiveModel" ? "true" : null, Setting("PlanSync__LiveModelEnabled"));

            // Only the profile named for it lets Approve write to the plan (and it still needs approvers and the write grant).
            Assert.Equal(profile.Name == "PlanSync-Write" ? "true" : null, Setting("PlanSync__WritesEnabled"));
            Assert.Null(Setting("PlanSync__PassiveProcessingEnabled"));
        }
    }
}
