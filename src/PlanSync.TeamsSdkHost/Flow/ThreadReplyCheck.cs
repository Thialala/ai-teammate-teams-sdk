using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Modules.Teams;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>What the P5 check did with one delivered message, right away (before any background work).</summary>
public enum ThreadCheckAdmission
{
    /// <summary>Outside the allow-list: dropped, counted, nothing queued.</summary>
    OutOfScope,

    /// <summary>In scope but no mention: counted only.</summary>
    PassiveCounted,

    /// <summary>A mention: background work started for this thread.</summary>
    Started,

    /// <summary>A mention while this thread is busy: it waits for the previous work of the same thread.</summary>
    Queued,

    /// <summary>Too much work already waiting for this thread, or the host is stopping: dropped, counted.</summary>
    Dropped,
}

public sealed record ThreadCheckAdmissionReport(ThreadCheckAdmission Admission, ScopeVerdict Scope, string? ThreadTag = null);

/// <summary>Where Graph found the reply that was just posted.</summary>
public enum ReplyPlacement
{
    /// <summary>The posted message is one of the replies of the expected root: level L2, in the right thread.</summary>
    UnderTheRoot,

    /// <summary>The thread was read, but the posted message is not among its replies.</summary>
    NotFoundUnderTheRoot,

    /// <summary>The thread could not be read (the reason is in the report).</summary>
    NotVerifiable,
}

public enum ThreadCheckRunOutcome
{
    /// <summary>The reply was posted; see <see cref="ThreadCheckRun.Placement"/>.</summary>
    Replied,

    /// <summary>The address check refused the reply: nothing was posted anywhere.</summary>
    Refused,

    /// <summary>Teams or the SDK reported an error: nothing is posted elsewhere instead.</summary>
    Failed,
}

/// <summary>The result of one background run. Codes, numbers and a short thread tag only: safe to log.</summary>
/// <param name="ThreadTag">Six hex characters derived from the thread key: tells threads apart without showing their IDs.</param>
/// <param name="ReplyNumber">1 for the first reply in this thread, 2 for the second... (per thread, never shared).</param>
/// <param name="Detail">The refusal reason, the error type or the read issue, when there is one.</param>
/// <param name="Counters">The delivery counters when the run ended.</param>
public sealed record ThreadCheckRun(
    string ThreadTag,
    int ReplyNumber,
    bool TriggeredInReply,
    ThreadCheckRunOutcome Outcome,
    ReplyPlacement? Placement,
    string? Detail,
    string Counters);

/// <summary>
/// P5: proves the thread transport WITHOUT analysing anything. For each delivered message:
///
///   1. allow-list           wrong tenant, team or channel, bot, guest...   -> counted, nothing queued
///   2. mention?             no mention                                       -> counted ("passive")
///   3. queue                one run at a time per thread, threads in parallel; the handler returns at once
///   then, in the background, for THAT message's thread only:
///   4. wait                 a few seconds, so the reply is truly sent outside the original turn
///   5. reply                through the delayed transport, at L2 under the root of the thread
///   6. verify placement     read the thread through Graph: the posted message must be one of the root's replies
///
/// The run uses only the address of its own message (captured when it was queued), never a "current" context.
/// </summary>
public sealed class ThreadReplyCheck(
    ChannelScope allowList,
    ThreadWorkQueue queue,
    IThreadReplyTransport transport,
    IThreadReader reader,
    TimeProvider time,
    TimeSpan replyDelay,
    Action<ThreadCheckRun> onRun)
{
    /// <summary>Graph may take a moment to list a new reply: the placement is read up to this many times.</summary>
    public const int PlacementAttempts = 3;

    private readonly ConcurrentDictionary<ThreadKey, int> repliesPerThread = new();

    public DeliveryCounters Counters { get; } = new();

    /// <summary>Time between two placement reads. Zero in tests.</summary>
    public TimeSpan PlacementRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Synchronous and fast: decides, queues, and returns. The reply comes later, from the queue.</summary>
    public ThreadCheckAdmissionReport Admit(IncomingMessage message)
    {
        ScopeVerdict scope = ScopePolicy.Evaluate(allowList, message);
        if (scope != ScopeVerdict.InScope)
        {
            Counters.Count($"outOfScope.{scope}");
            return new ThreadCheckAdmissionReport(ThreadCheckAdmission.OutOfScope, scope);
        }

        if (!message.MentionsThisAgent)
        {
            Counters.Count("passive");
            return new ThreadCheckAdmissionReport(ThreadCheckAdmission.PassiveCounted, scope);
        }

        string tag = ThreadTag(message.Thread.Key);
        ThreadCheckAdmission admission = queue.Enqueue(message.Thread.Key, ct => RunAsync(message, tag, ct)) switch
        {
            QueueAdmission.Started => ThreadCheckAdmission.Started,
            QueueAdmission.Queued => ThreadCheckAdmission.Queued,
            _ => ThreadCheckAdmission.Dropped,
        };

        Counters.Count($"mention.{admission}");
        return new ThreadCheckAdmissionReport(admission, scope, tag);
    }

    /// <summary>A short, stable, content-free name for a thread (first 6 hex characters of a SHA-256 of its key).</summary>
    public static string ThreadTag(ThreadKey thread)
    {
        string key = string.Join('|', thread.AppId, thread.TenantId, thread.TeamId, thread.ChannelId, thread.RootMessageId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..6];
    }

    private async Task RunAsync(IncomingMessage message, string tag, CancellationToken ct)
    {
        if (replyDelay > TimeSpan.Zero)
        {
            await Task.Delay(replyDelay, time, ct);
        }

        // Runs of one thread never overlap (the queue), so this numbering is in arrival order for that thread.
        int number = repliesPerThread.AddOrUpdate(message.Thread.Key, 1, (_, n) => n + 1);
        bool inReply = message.MessageId != message.Thread.RootMessageId;
        string text =
            $"PlanSync thread check {tag}: reply {number} in this thread. It answers a mention in "
            + $"{(inReply ? "a reply" : "the root message")} and was sent {replyDelay.TotalSeconds:0} s later, from background work. "
            + "Nothing was analysed or stored.";

        string postedId;
        try
        {
            postedId = await transport.ReplyAsync(message.Thread, new ReplyPayload(text), $"thread-check:{message.MessageId}", ct);
        }
        catch (ThreadAddressException refused)
        {
            Report(new(tag, number, inReply, ThreadCheckRunOutcome.Refused, null, refused.Problem.ToString(), string.Empty));
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Report(new(tag, number, inReply, ThreadCheckRunOutcome.Failed, null, e.GetType().Name, string.Empty));
            return;
        }

        (ReplyPlacement placement, ThreadReadIssue? issue) = await FindPlacementAsync(message.Thread.Key, postedId, ct);
        Report(new(tag, number, inReply, ThreadCheckRunOutcome.Replied, placement, issue?.ToString(), string.Empty));
    }

    /// <summary>Reads the thread the reply was meant for and looks for the posted message among the root's replies.</summary>
    private async Task<(ReplyPlacement, ThreadReadIssue?)> FindPlacementAsync(ThreadKey thread, string postedId, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ThreadWindow window = await reader.ReadAsync(thread, ct);
            if (window.Issue is { } issue)
            {
                return (ReplyPlacement.NotVerifiable, issue);
            }

            if (window.Messages.Any(m => m.Id == postedId && !m.IsRoot))
            {
                return (ReplyPlacement.UnderTheRoot, null);
            }

            if (attempt == PlacementAttempts)
            {
                return (ReplyPlacement.NotFoundUnderTheRoot, null);
            }

            if (PlacementRetryDelay > TimeSpan.Zero)
            {
                await Task.Delay(PlacementRetryDelay, time, ct);
            }
        }
    }

    private void Report(ThreadCheckRun run)
    {
        Counters.Count(run.Outcome == ThreadCheckRunOutcome.Replied ? $"run.{run.Placement}" : $"run.{run.Outcome}");
        onRun(run with { Counters = Counters.Snapshot() });
    }
}
