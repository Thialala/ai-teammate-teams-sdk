using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using PlanSync.Contracts;

namespace PlanSync.Modules.Teams;

/// <summary>Why a card click could not become a <see cref="CardAction"/>. The click is then answered "not available here".</summary>
public enum CardActionRejection
{
    NoActivityId,
    NotAChannel,
    NoTenant,
    NoTeam,
    NoChannel,

    /// <summary>Neither <c>channelData.replyChain.id</c> nor a strict <c>channel;messageid=root</c> conversation ID.</summary>
    NoThreadRoot,

    /// <summary>No <c>replyToId</c>: the clicked card cannot be matched with the proposal's original card.</summary>
    NoCardMessage,

    /// <summary>The verb is not exactly "review" or "approve".</summary>
    UnknownVerb,

    /// <summary>The button's data has no well-formed proposal ID.</summary>
    NoProposalId,
}

/// <summary>Where the thread's root came from (logged, to learn what Teams sends with an invoke).</summary>
public enum ThreadRootSource
{
    ReplyChain,
    ConversationId,
}

/// <summary>Where the team's GUID came from (logged).</summary>
public enum TeamSource
{
    /// <summary><c>channelData.team.aadGroupId</c>, as in a message activity.</summary>
    Activity,

    /// <summary>
    /// Teams sent no team GUID with the click (seen in P8b); the click came from the bound channel of the bound tenant, and a
    /// channel ID belongs to exactly one team: the team is the binding's.
    /// </summary>
    BoundChannel,
}

/// <summary>Either the click, or the reason it was rejected (exactly one of the two is set).</summary>
public sealed record CardActionRead(
    CardAction? Action, CardActionRejection? Rejection, ThreadRootSource? RootSource = null, TeamSource? TeamSource = null)
{
    public static CardActionRead Rejected(CardActionRejection reason) => new(null, reason);
}

/// <summary>
/// Turns an AUTHENTICATED Adaptive Card invoke (<c>adaptiveCard/action</c>, a click on <c>Action.Execute</c>) into the
/// <see cref="CardAction"/> the flow understands.
/// <code>
///   from the card (untrusted, typed by nobody but still checked)   the verb, and the proposal ID in data.proposal
///   from the Activity (set by Teams)                               tenant, team, channel, thread root, clicked message, clicker
/// </code>
/// The card never says who clicked, where, or what to write: a modified card can at most name another proposal, and the
/// flow then refuses it (wrong thread, wrong card, not an approver).
/// </summary>
public static class InboundCardActionReader
{
    private const string ThreadSuffix = ";messageid=";

    /// <param name="action">The <c>value.action</c> of the invoke (verb and data).</param>
    /// <param name="appId">This app's client ID (from configuration): it becomes part of the thread key.</param>
    /// <param name="boundChannel">
    /// The allow-listed channel. Used ONLY when Teams sends no team GUID: if the click comes from exactly this channel in
    /// this tenant, the team is this channel's team. Any other click without a team GUID is rejected.
    /// </param>
    public static CardActionRead Read(TeamsActivity activity, AdaptiveCardAction? action, string appId, ChannelScope? boundChannel = null)
    {
        if (string.IsNullOrEmpty(activity.Id))
        {
            return CardActionRead.Rejected(CardActionRejection.NoActivityId);
        }

        if (!string.Equals(activity.Conversation?.ConversationType?.Value, "channel", StringComparison.OrdinalIgnoreCase))
        {
            return CardActionRead.Rejected(CardActionRejection.NotAChannel);
        }

        CardVerb? verb = action?.Verb switch
        {
            CardProtocol.ReviewVerb => CardVerb.Review,
            CardProtocol.ApproveVerb => CardVerb.Approve,
            _ => null,
        };
        if (verb is null)
        {
            return CardActionRead.Rejected(CardActionRejection.UnknownVerb);
        }

        string? proposalId = ProposalIdOf(action!.Data);
        if (proposalId is null)
        {
            return CardActionRead.Rejected(CardActionRejection.NoProposalId);
        }

        TeamsChannelData? data = activity.ChannelData;
        string? tenantId = data?.Tenant?.Id ?? activity.Conversation?.TenantId;
        string? channelId = data?.Channel?.Id;
        (string? teamId, TeamSource? teamSource) = TeamOf(data?.Team?.AadGroupId, tenantId, channelId, boundChannel);
        (string? rootId, ThreadRootSource? source) = RootOf(data?.ReplyChain?.Id, activity.Conversation?.Id, channelId);

        CardActionRejection? missing =
            string.IsNullOrEmpty(tenantId) ? CardActionRejection.NoTenant
            : string.IsNullOrEmpty(teamId) ? CardActionRejection.NoTeam
            : string.IsNullOrEmpty(channelId) ? CardActionRejection.NoChannel
            : string.IsNullOrEmpty(rootId) ? CardActionRejection.NoThreadRoot
            : string.IsNullOrEmpty(activity.ReplyToId) ? CardActionRejection.NoCardMessage
            : null;
        if (missing is not null)
        {
            return CardActionRead.Rejected(missing.Value);
        }

        CardClick click = new(
            proposalId,
            new ThreadKey(appId, tenantId!, teamId!, channelId!, rootId!),
            string.IsNullOrEmpty(activity.From?.AadObjectId) ? null : activity.From.AadObjectId,
            activity.ReplyToId,
            string.IsNullOrWhiteSpace(activity.From?.Name) ? null : activity.From.Name);

        return new CardActionRead(new CardAction(verb.Value, click), null, source, teamSource);
    }

    /// <summary>The team's GUID from the Activity; failing that, the bound channel's team, for a click from that very channel only.</summary>
    internal static (string? TeamId, TeamSource? Source) TeamOf(string? aadGroupId, string? tenantId, string? channelId, ChannelScope? boundChannel)
    {
        if (!string.IsNullOrEmpty(aadGroupId))
        {
            return (aadGroupId, TeamSource.Activity);
        }

        bool fromBoundChannel = boundChannel is not null
                                && !string.IsNullOrEmpty(channelId)
                                && string.Equals(channelId, boundChannel.ChannelId, StringComparison.Ordinal)
                                && string.Equals(tenantId, boundChannel.TenantId, StringComparison.OrdinalIgnoreCase);
        return fromBoundChannel ? (boundChannel!.TeamId, TeamSource.BoundChannel) : (null, null);
    }

    /// <summary>
    /// Which parts of a click Teams sent, as "name=yes/no" pairs: never a value. Logged with a rejection, so that the
    /// real shape of an invoke can be learned without logging its content.
    /// </summary>
    public static string ShapeOf(TeamsActivity activity)
    {
        TeamsChannelData? data = activity.ChannelData;
        string? conversation = activity.Conversation?.Id;
        string conversationForm = conversation is null ? "none"
            : conversation.Contains(ThreadSuffix, StringComparison.Ordinal) ? "channel;messageid"
            : "plain";

        return string.Join(' ',
            $"conversationType={activity.Conversation?.ConversationType?.Value ?? "none"}",
            $"conversationId={conversationForm}",
            $"tenant={Has(data?.Tenant?.Id)}",
            $"team={(data?.Team is null ? "no" : "yes")}",
            $"team.id={Has(data?.Team?.Id)}",
            $"team.aadGroupId={Has(data?.Team?.AadGroupId)}",
            $"channel.id={Has(data?.Channel?.Id)}",
            $"replyChain.id={Has(data?.ReplyChain?.Id)}",
            $"replyToId={Has(activity.ReplyToId)}",
            $"from.aadObjectId={Has(activity.From?.AadObjectId)}");

        static string Has(string? value) => string.IsNullOrEmpty(value) ? "no" : "yes";
    }

    /// <summary>
    /// The thread root: <c>channelData.replyChain.id</c> when Teams sends it; otherwise the conversation ID, but only when it
    /// is EXACTLY "{validated channel ID};messageid={digits}" (the form Teams uses for a channel thread). Nothing else is guessed.
    /// </summary>
    internal static (string? Root, ThreadRootSource? Source) RootOf(string? replyChainId, string? conversationId, string? channelId)
    {
        if (!string.IsNullOrEmpty(replyChainId))
        {
            return (replyChainId, ThreadRootSource.ReplyChain);
        }

        if (string.IsNullOrEmpty(channelId) || conversationId is null || !conversationId.StartsWith(channelId + ThreadSuffix, StringComparison.Ordinal))
        {
            return (null, null);
        }

        string root = conversationId[(channelId.Length + ThreadSuffix.Length)..];
        return root.Length > 0 && root.All(char.IsAsciiDigit) ? (root, ThreadRootSource.ConversationId) : (null, null);
    }

    /// <summary>The proposal ID from the button's data: a string (or a JSON string) of exactly 32 lowercase hex characters.</summary>
    internal static string? ProposalIdOf(IReadOnlyDictionary<string, object>? data)
    {
        if (data is null || !data.TryGetValue(CardProtocol.ProposalKey, out object? raw))
        {
            return null;
        }

        string? value = raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonValue node when node.TryGetValue(out string? s) => s,
            _ => null,
        };
        return CardProtocol.IsProposalId(value) ? value : null;
    }
}
