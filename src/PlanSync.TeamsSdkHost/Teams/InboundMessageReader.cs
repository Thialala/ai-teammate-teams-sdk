using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using PlanSync.Contracts;

namespace PlanSync.Modules.Teams;

/// <summary>Why an inbound Activity could not become an <see cref="IncomingMessage"/>. The Activity is then ignored.</summary>
public enum InboundRejection
{
    NoActivityId,

    /// <summary>A personal or group chat: the pilot only ever looks at a channel.</summary>
    NotAChannel,

    NoTenant,

    /// <summary>No <c>channelData.team.aadGroupId</c>: the Graph team ID cannot be taken from trusted data.</summary>
    NoTeam,

    NoChannel,

    /// <summary>No <c>channelData.replyChain.id</c>: the root of the thread is unknown, so there is nothing safe to read or answer.</summary>
    NoThreadRoot,

    /// <summary>No service URL: a reply could not be addressed to the right region.</summary>
    NoServiceUrl,
}

/// <summary>Either the message, or the reason it was rejected (exactly one of the two is set).</summary>
public sealed record InboundRead(IncomingMessage? Message, InboundRejection? Rejection)
{
    public static InboundRead Rejected(InboundRejection reason) => new(null, reason);
}

/// <summary>
/// Turns an AUTHENTICATED Teams Activity into the <see cref="IncomingMessage"/> the business flow understands.
/// Every value comes from fields the Teams service sets (channelData, from, recipient, entities); nothing comes from the
/// text people typed. The full <c>conversation.id</c> is never parsed: the thread is identified by
/// <c>channelData.channel.id</c> and <c>channelData.replyChain.id</c>, which the SDK documents as the root of the thread
/// (equal to the message's own ID for a top-level post).
/// </summary>
public static class InboundMessageReader
{
    /// <param name="appId">This app's client ID (from configuration): it becomes part of the thread key.</param>
    public static InboundRead Read(MessageActivity activity, string appId)
    {
        if (string.IsNullOrEmpty(activity.Id))
        {
            return InboundRead.Rejected(InboundRejection.NoActivityId);
        }

        if (!string.Equals(activity.Conversation?.ConversationType?.Value, "channel", StringComparison.OrdinalIgnoreCase))
        {
            return InboundRead.Rejected(InboundRejection.NotAChannel);
        }

        TeamsChannelData? data = activity.ChannelData;
        string? tenantId = data?.Tenant?.Id ?? activity.Conversation?.TenantId;
        string? teamId = data?.Team?.AadGroupId;
        string? channelId = data?.Channel?.Id;
        string? rootId = data?.ReplyChain?.Id;

        InboundRejection? missing =
            string.IsNullOrEmpty(tenantId) ? InboundRejection.NoTenant
            : string.IsNullOrEmpty(teamId) ? InboundRejection.NoTeam
            : string.IsNullOrEmpty(channelId) ? InboundRejection.NoChannel
            : string.IsNullOrEmpty(rootId) ? InboundRejection.NoThreadRoot
            : activity.ServiceUrl is null ? InboundRejection.NoServiceUrl
            : null;
        if (missing is not null)
        {
            return InboundRead.Rejected(missing.Value);
        }

        ThreadAddress thread = new(appId, tenantId!, teamId!, channelId!, rootId!, activity.ServiceUrl!);
        IncomingMessage message = new(
            thread,
            activity.Id,
            ChannelKind(data!.Channel!.Type),
            SenderOf(activity.From, tenantId!),
            string.IsNullOrEmpty(activity.From?.AadObjectId) ? null : activity.From.AadObjectId,
            MentionsRecipient(activity));

        return new InboundRead(message, null);
    }

    /// <summary>
    /// True only for a genuine mention entity that points at THIS app (the Activity's recipient), not for the text "@PlanSync".
    /// </summary>
    public static bool MentionsRecipient(MessageActivity activity)
    {
        string? botId = activity.Recipient?.Id;
        return !string.IsNullOrEmpty(botId)
               && activity.GetMentions().Any(m => string.Equals(m.Mentioned?.Id, botId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Teams marks private and shared channels in <c>channelData.channel.type</c>. When it says nothing, the channel is
    /// treated as standard: the allow-list pins the exact channel ID anyway, and the pilot channel is a verified standard one.
    /// </summary>
    private static ConversationKind ChannelKind(string? type) => type?.ToLowerInvariant() switch
    {
        "private" => ConversationKind.PrivateChannel,
        "shared" => ConversationKind.SharedChannel,
        _ => ConversationKind.StandardChannel,
    };

    /// <summary>Only a person of the channel's own tenant, with an Entra object ID and no guest role, is an internal member.</summary>
    private static SenderKind SenderOf(TeamsChannelAccount? from, string tenantId)
    {
        if (from is null || string.IsNullOrEmpty(from.Id))
        {
            return SenderKind.System;
        }

        if (from.Id.StartsWith("28:", StringComparison.Ordinal))
        {
            return SenderKind.Bot; // Teams gives bots and apps (including this one) IDs that start with "28:"
        }

        if (string.Equals(from.UserRole, "guest", StringComparison.OrdinalIgnoreCase))
        {
            return SenderKind.Guest;
        }

        bool otherTenant = !string.IsNullOrEmpty(from.TenantId) && !string.Equals(from.TenantId, tenantId, StringComparison.OrdinalIgnoreCase);
        bool unverifiable = string.IsNullOrEmpty(from.AadObjectId) || string.Equals(from.UserRole, "anonymous", StringComparison.OrdinalIgnoreCase);

        return otherTenant || unverifiable ? SenderKind.External : SenderKind.InternalMember;
    }
}
