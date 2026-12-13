using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Tests.Support;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>The Context module decides what the app may look at, before any Graph call or model call.</summary>
public class ContextTests
{
    // ---- ScopePolicy -----------------------------------------------------------------------------

    [Fact]
    public void A_member_message_in_the_bound_channel_is_in_scope()
        => Assert.Equal(ScopeVerdict.InScope, ScopePolicy.Evaluate(Binding, Incoming()));

    [Theory]
    [InlineData(ConversationKind.PrivateChannel)]
    [InlineData(ConversationKind.SharedChannel)]
    [InlineData(ConversationKind.GroupChat)]
    [InlineData(ConversationKind.PersonalChat)]
    public void Only_standard_channels_are_in_scope(ConversationKind kind)
        => Assert.Equal(ScopeVerdict.NotStandardChannel, ScopePolicy.Evaluate(Binding, Incoming(conversation: kind)));

    [Fact]
    public void Another_channel_team_or_tenant_is_out_of_scope()
    {
        Assert.Equal(ScopeVerdict.WrongChannel, ScopePolicy.Evaluate(Binding, Incoming(channelId: "channel-off-topic")));

        IncomingMessage otherTeam = Incoming() with { Thread = Address() with { TeamId = "team-2" } };
        IncomingMessage otherTenant = Incoming() with { Thread = Address() with { TenantId = "tenant-2" } };
        Assert.Equal(ScopeVerdict.WrongTeam, ScopePolicy.Evaluate(Binding, otherTeam));
        Assert.Equal(ScopeVerdict.WrongTenant, ScopePolicy.Evaluate(Binding, otherTenant));
    }

    [Fact]
    public void Tenant_and_team_guids_match_whatever_their_case_but_the_channel_id_must_be_exact()
    {
        ChannelScope configured = new("AAAAAAAA-0000-0000-0000-000000000001", "BBBBBBBB-0000-0000-0000-000000000002", "19:Pilot@thread.tacv2");
        IncomingMessage fromTeams = Incoming() with
        {
            Thread = Address() with
            {
                TenantId = "aaaaaaaa-0000-0000-0000-000000000001",
                TeamId = "bbbbbbbb-0000-0000-0000-000000000002",
                ChannelId = "19:Pilot@thread.tacv2",
            },
        };

        Assert.Equal(ScopeVerdict.InScope, ScopePolicy.Evaluate(configured, fromTeams));
        Assert.Equal(
            ScopeVerdict.WrongChannel,
            ScopePolicy.Evaluate(configured, fromTeams with { Thread = fromTeams.Thread with { ChannelId = "19:pilot@thread.tacv2" } }));
    }

    [Theory]
    [InlineData(SenderKind.Bot)]
    [InlineData(SenderKind.Guest)]
    [InlineData(SenderKind.External)]
    [InlineData(SenderKind.System)]
    public void Only_internal_members_are_analysed(SenderKind sender)
        => Assert.Equal(ScopeVerdict.SenderNotInternalMember, ScopePolicy.Evaluate(Binding, Incoming(sender: sender)));

    // ---- TriggerPolicy ---------------------------------------------------------------------------

    [Fact]
    public void By_default_only_a_mention_triggers()
    {
        PlanSyncOptions defaults = new();

        Assert.Equal(TriggerVerdict.NotTriggered, TriggerPolicy.Evaluate(defaults, Incoming(mention: false)));
        Assert.Equal(TriggerVerdict.Process, TriggerPolicy.Evaluate(defaults, Incoming(mention: true)));
    }

    [Theory]
    [InlineData(false, true, TriggerVerdict.Process)]
    [InlineData(true, true, TriggerVerdict.NotTriggered)] // mention-only mode wins
    [InlineData(false, false, TriggerVerdict.NotTriggered)] // the kill switch wins
    public void Passive_analysis_needs_both_settings(bool requireMention, bool passiveEnabled, TriggerVerdict expected)
    {
        PlanSyncOptions options = new() { RequireMention = requireMention, PassiveProcessingEnabled = passiveEnabled };

        Assert.Equal(expected, TriggerPolicy.Evaluate(options, Incoming(mention: false)));
    }

    // ---- ThreadWindowBuilder ---------------------------------------------------------------------

    private static readonly ThreadWindowOptions Budget = new();

    private static WindowResult Build(ThreadWindow raw, string trigger = "A1")
        => ThreadWindowBuilder.Build(raw, Budget, Now, trigger);

    [Fact]
    public void Keeps_internal_messages_in_chronological_order()
    {
        // Returned out of order on purpose: the builder sorts them.
        WindowResult result = Build(Window(
            Message("A1", "Agreed.", minutesAgo: 5, author: Sam),
            Message("A0", "We need to move the beta launch.", minutesAgo: 10, root: true)));

        Assert.True(result.IsUsable);
        Assert.Equal(["A0", "A1"], result.Messages.Select(m => m.Id));
    }

    [Fact]
    public void Drops_deleted_non_member_and_too_old_messages()
    {
        WindowResult result = Build(Window(
            Message("A0", "Root.", minutesAgo: 30, root: true),
            Message("A1", "Member reply.", minutesAgo: 20, author: Sam),
            Message("B1", "Bot noise.", minutesAgo: 15, sender: SenderKind.Bot),
            Message("G1", "Guest comment.", minutesAgo: 14, sender: SenderKind.Guest),
            Message("D1", "Deleted.", minutesAgo: 13, deleted: true),
            Message("S1", "Sam was added.", minutesAgo: 12, sender: SenderKind.System),
            Message("O1", "Ancient reply.", minutesAgo: 60 * 24 * 8)));

        Assert.Equal(["A0", "A1"], result.Messages.Select(m => m.Id));
    }

    [Fact]
    public void Abstains_when_the_read_was_incomplete()
    {
        ThreadWindow partial = Window(Message("A0", "Root.", 10, root: true), Message("A1", "Reply.", 5)) with { IsComplete = false };

        Assert.Equal(WindowAbstainReason.IncompleteRead, Build(partial).AbstainReason);
    }

    [Fact]
    public void Abstains_when_the_thread_exceeds_the_message_budget()
    {
        ThreadMessage[] messages =
        [
            Message("A0", "Root.", 100, root: true),
            .. Enumerable.Range(1, Budget.MaxMessages).Select(i => Message($"R{i}", $"Reply {i}.", 100 - i)),
        ];

        Assert.Equal(WindowAbstainReason.TooManyMessages, Build(Window(messages)).AbstainReason);
    }

    [Fact]
    public void Abstains_when_message_ids_repeat()
        => Assert.Equal(
            WindowAbstainReason.DuplicateMessageIds,
            Build(Window(Message("A0", "Root.", 10, root: true), Message("A1", "One.", 5), Message("A1", "Two.", 4))).AbstainReason);

    [Fact]
    public void Abstains_without_exactly_one_root()
        => Assert.Equal(
            WindowAbstainReason.RootMissing,
            Build(Window(Message("A1", "Reply only.", 5))).AbstainReason);

    [Fact]
    public void Abstains_when_the_root_was_deleted()
        => Assert.Equal(
            WindowAbstainReason.RootDeleted,
            Build(Window(Message("A0", "Root.", 10, root: true, deleted: true), Message("A1", "Reply.", 5))).AbstainReason);

    [Fact]
    public void Abstains_when_the_triggering_message_is_not_in_the_read()
        => Assert.Equal(
            WindowAbstainReason.TriggerNotVisible,
            Build(Window(Message("A0", "Root.", 10, root: true)), trigger: "A9").AbstainReason);

    [Fact]
    public void Abstains_when_two_messages_have_the_same_timestamp()
        => Assert.Equal(
            WindowAbstainReason.OrderAmbiguous,
            Build(Window(Message("A0", "Root.", 10, root: true), Message("A1", "Reply.", 10))).AbstainReason);
}
