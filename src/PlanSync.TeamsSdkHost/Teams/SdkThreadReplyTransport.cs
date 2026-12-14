using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Core;
using PlanSync.Contracts;

namespace PlanSync.Modules.Teams;

/// <summary>
/// Posts one reply into an existing thread and returns the ID Teams gave the new message.
/// In production it is the Teams SDK (<see cref="SdkThreadReplyTransport.ForSdk"/>); in tests, a recorder.
/// </summary>
/// <param name="channelId"><c>channelData.channel.id</c>, never the full <c>conversation.id</c>.</param>
/// <param name="rootMessageId"><c>channelData.replyChain.id</c>: the reply goes under this message.</param>
/// <param name="serviceUrl">The regional service URL of THIS thread's authenticated Activity.</param>
public delegate Task<string?> ThreadReplySender(
    string channelId, string rootMessageId, ReplyPayload content, Uri serviceUrl, CancellationToken ct);

/// <summary>
/// Replaces the content of a message the agent posted (P8: the proposal card becomes "Approved" or "no longer valid").
/// </summary>
/// <param name="channelId"><c>channelData.channel.id</c>: Teams finds the reply by its own ID inside the channel.</param>
/// <param name="messageId">The ID Teams returned when the agent posted the message.</param>
public delegate Task ThreadMessageUpdater(
    string channelId, string messageId, ReplyPayload content, Uri serviceUrl, CancellationToken ct);

/// <summary>
/// The reply transport used OUTSIDE the original turn (delayed replies: the work runs in the background, ADR 0003).
/// It uses the SDK's app-level threaded reply, <c>TeamsBotApplication.ReplyAsync(channel, root, ..., serviceUrl)</c>,
/// which posts in the reply chain of the root and has no fallback route: an error propagates, nothing is posted elsewhere.
///
/// Three guarantees on top of the SDK:
///   1. the address is checked first (<see cref="ThreadReplyAddressCheck"/>): an incomplete address is refused, never "fixed";
///   2. the service URL is always the one stored with the thread. Passing null would let the SDK use the last URL it saw,
///      possibly from another thread: that is never done;
///   3. one idempotency key = one post, and a key can never be reused for another thread.
/// The app-level top-level send (<c>SendAsync</c>) is never used: it can create a new message at channel level.
/// </summary>
public sealed class SdkThreadReplyTransport(
    string appId,
    ThreadReplySender send,
    int rememberedKeys = 4096,
    ThreadMessageUpdater? update = null) : IThreadReplyTransport
{
    private readonly ConcurrentDictionary<string, (ThreadKey Thread, Lazy<Task<string>> Post)> posts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> order = new();

    /// <summary>The transport wired to the Teams SDK: threaded replies and in-place updates of the agent's own messages.</summary>
    public static SdkThreadReplyTransport ForSdk(TeamsBotApplication app, string appId)
        => new(
            appId,
            async (channelId, rootMessageId, content, serviceUrl, ct) =>
            {
                SendActivityResponse? response = await app.ReplyAsync(channelId, rootMessageId, ToMessage(content), serviceUrl, null, ct);
                return response?.Id;
            },
            update: async (channelId, messageId, content, serviceUrl, ct) =>
            {
                // The API client of THIS thread's region (never "the last service URL seen").
                await app.Api.ForServiceUrl(serviceUrl).Conversations.UpdateActivityAsync(channelId, messageId, ToMessage(content), null, ct);
            });

    /// <summary>
    /// Our payload → the SDK message. A card is sent alone (its text form is for tests and logs); plain text is sent as
    /// Extended Markdown with every value escaped (Contracts/Transport.cs).
    /// </summary>
    internal static MessageActivityInput ToMessage(ReplyPayload content)
    {
        if (content.AdaptiveCardJson is null)
        {
            return new MessageActivityInput().WithText(content.ForTeams, TextFormats.ExtendedMarkdown);
        }

        // An immutable copy of the JSON: the SDK serializes it as it is, nothing is rebuilt from free text.
        using JsonDocument card = JsonDocument.Parse(content.AdaptiveCardJson);
        return new MessageActivityInput().WithAdaptiveCardAttachment(card.RootElement.Clone(), null);
    }

    public Task<string> ReplyAsync(ThreadAddress target, ReplyPayload content, string idempotencyKey, CancellationToken ct)
    {
        ThreadReplyAddressCheck.EnsureReplyable(target, appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        (ThreadKey thread, Lazy<Task<string>> post) = posts.GetOrAdd(
            idempotencyKey,
            key =>
            {
                order.Enqueue(key);
                return (target.Key, new Lazy<Task<string>>(() => PostAsync(key, target, content, ct)));
            });

        if (thread != target.Key)
        {
            // The same key for two threads is a bug upstream. Refusing it is what keeps two threads from mixing.
            throw new InvalidOperationException("This idempotency key was already used for another thread. Nothing was posted.");
        }

        ForgetOldestKeys();
        return post.Value;
    }

    public Task UpdateAsync(ThreadAddress target, string messageId, ReplyPayload content, CancellationToken ct)
    {
        ThreadReplyAddressCheck.EnsureReplyable(target, appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        return update is null
            ? throw new NotSupportedException("This transport cannot update messages.")
            : update(target.ChannelId, messageId, content, target.ServiceUrl, ct);
    }

    private async Task<string> PostAsync(string key, ThreadAddress target, ReplyPayload content, CancellationToken ct)
    {
        try
        {
            string? messageId = await send(target.ChannelId, target.RootMessageId, content, target.ServiceUrl, ct);
            return string.IsNullOrEmpty(messageId)
                ? throw new InvalidOperationException("Teams accepted the reply but returned no message ID: its place cannot be verified.")
                : messageId;
        }
        catch
        {
            // A failed post is forgotten, so the caller may decide to try again. The transport never retries by itself:
            // after a timeout the message may exist, and a blind second post would duplicate it.
            posts.TryRemove(key, out _);
            throw;
        }
    }

    /// <summary>Keeps memory bounded: only the most recent keys are remembered (state is in memory, one instance, ADR 0003).</summary>
    private void ForgetOldestKeys()
    {
        while (order.Count > rememberedKeys && order.TryDequeue(out string? oldest))
        {
            posts.TryRemove(oldest, out _);
        }
    }
}
