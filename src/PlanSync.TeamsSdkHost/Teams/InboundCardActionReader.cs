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

/// <summary>Either the click, or the reason it was rejected (exactly one of the two is set).</summary>
public sealed record CardActionRead(CardAction? Action, CardActionRejection? Rejection, ThreadRootSource? RootSource = null)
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
    public static CardActionRead Read(TeamsActivity activity, AdaptiveCardAction? action, string appId)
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
        string? teamId = data?.Team?.AadGroupId;
        string? channelId = data?.Channel?.Id;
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

        return new CardActionRead(new CardAction(verb.Value, click), null, source);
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
