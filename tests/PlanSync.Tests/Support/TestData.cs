using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

/// <summary>Synthetic identifiers shared by the tests. Nothing here is a real tenant, team, channel or person.</summary>
public static class TestData
{
    public const string AppId = "app-1";
    public const string TenantId = "tenant-1";
    public const string TeamId = "team-1";
    public const string ChannelId = "channel-launch";
    public const string DriveId = "drive-1";
    public const string ItemId = "item-1";

    public const string Approver = "oid-approver";
    public const string Alex = "oid-alex";
    public const string Sam = "oid-sam";
    public const string Other = "oid-other";

    public static readonly Uri ServiceUrl = new("https://smba.example.test/");

    /// <summary>The instant the tests consider "now". Messages are created a few minutes before it.</summary>
    public static readonly DateTimeOffset Now = new(2025, 11, 1, 12, 0, 0, TimeSpan.Zero);

    public static PlanBinding Binding { get; } = new(TenantId, TeamId, ChannelId, DriveId, ItemId, [Approver]);

    public static ThreadAddress Address(string rootMessageId = "A0", string channelId = ChannelId)
        => new(AppId, TenantId, TeamId, channelId, rootMessageId, ServiceUrl);

    public static IncomingMessage Incoming(
        string messageId = "A1",
        string rootMessageId = "A0",
        SenderKind sender = SenderKind.InternalMember,
        ConversationKind conversation = ConversationKind.StandardChannel,
        bool mention = false,
        string channelId = ChannelId,
        string? senderObjectId = Alex)
        => new(Address(rootMessageId, channelId), messageId, conversation, sender, senderObjectId, mention);

    /// <summary>A message posted <paramref name="minutesAgo"/> minutes before <see cref="Now"/>.</summary>
    public static ThreadMessage Message(
        string id,
        string text,
        int minutesAgo,
        bool root = false,
        string? author = Alex,
        SenderKind sender = SenderKind.InternalMember,
        string revision = "1",
        bool deleted = false)
        => new(id, root, sender, author, text, Now.AddMinutes(-minutesAgo), revision, deleted);

    public static ThreadWindow Window(params ThreadMessage[] messages) => new([.. messages], IsComplete: true);

    public static ImmutableArray<ThreadMessage> Messages(params ThreadMessage[] messages) => [.. messages];
}
