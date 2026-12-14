using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

public sealed record SentReply(ThreadAddress Target, ReplyPayload Payload, string IdempotencyKey);

/// <summary>A message the agent replaced in place (a proposal card that changed state).</summary>
public sealed record SentUpdate(ThreadAddress Target, string MessageId, ReplyPayload Payload);

/// <summary>Records every reply and update instead of sending it, so tests can say exactly what the thread would have seen.</summary>
public sealed class RecordingReplyTransport : IThreadReplyTransport
{
    private readonly object gate = new();
    private readonly List<SentReply> replies = [];
    private readonly List<SentUpdate> updates = [];

    /// <summary>When set, the next reply fails once with this exception.</summary>
    public Exception? FailNextWith { get; set; }

    /// <summary>When set, every update fails with this exception (Teams refuses to change the card).</summary>
    public Exception? FailUpdatesWith { get; set; }

    public IReadOnlyList<SentReply> Replies { get { lock (gate) { return [.. replies]; } } }

    public IReadOnlyList<SentUpdate> Updates { get { lock (gate) { return [.. updates]; } } }

    /// <summary>The text of the last version of the message <paramref name="messageId"/> (its update, or the original reply).</summary>
    public string? LatestTextOf(string messageId)
    {
        lock (gate)
        {
            SentUpdate? update = updates.LastOrDefault(u => u.MessageId == messageId);
            if (update is not null)
            {
                return update.Payload.Text;
            }

            int index = int.TryParse(messageId.Replace("message-", string.Empty, StringComparison.Ordinal), out int n) ? n - 1 : -1;
            return index >= 0 && index < replies.Count ? replies[index].Payload.Text : null;
        }
    }

    public Task<string> ReplyAsync(ThreadAddress target, ReplyPayload content, string idempotencyKey, CancellationToken ct)
    {
        lock (gate)
        {
            if (FailNextWith is { } failure)
            {
                FailNextWith = null;
                throw failure;
            }

            replies.Add(new SentReply(target, content, idempotencyKey));
            return Task.FromResult($"message-{replies.Count}");
        }
    }

    public Task UpdateAsync(ThreadAddress target, string messageId, ReplyPayload content, CancellationToken ct)
    {
        lock (gate)
        {
            if (FailUpdatesWith is { } failure)
            {
                throw failure;
            }

            updates.Add(new SentUpdate(target, messageId, content));
            return Task.CompletedTask;
        }
    }
}
