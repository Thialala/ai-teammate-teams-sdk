using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

public sealed record SentReply(ThreadAddress Target, ReplyPayload Payload, string IdempotencyKey);

/// <summary>Records every reply instead of sending it, so tests can say exactly what the thread would have seen.</summary>
public sealed class RecordingReplyTransport : IThreadReplyTransport
{
    private readonly object gate = new();
    private readonly List<SentReply> replies = [];

    /// <summary>When set, the next reply fails once with this exception.</summary>
    public Exception? FailNextWith { get; set; }

    public IReadOnlyList<SentReply> Replies { get { lock (gate) { return [.. replies]; } } }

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
}
