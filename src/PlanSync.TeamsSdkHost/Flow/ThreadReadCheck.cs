using System.Collections.Concurrent;
using PlanSync.Contracts;
using PlanSync.Modules.Context;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>What the P4 check did with one delivered message.</summary>
public enum ReadCheckOutcome
{
    /// <summary>Outside the allow-list, or not from an internal member: dropped before any Graph call. Counted only.</summary>
    OutOfScope,

    /// <summary>In scope but no mention: counted only. It proves passive delivery; nothing is read or processed.</summary>
    PassiveCounted,

    /// <summary>In scope with a mention: the thread was read through Graph and the authorized window is usable.</summary>
    ThreadRead,

    /// <summary>In scope with a mention, but the read failed or the window is not usable. The reason is content-free.</summary>
    ThreadUnusable,
}

/// <summary>The result of one delivery: codes and counts only, safe to log.</summary>
/// <param name="MessagesRead">Messages Graph returned (root and replies).</param>
/// <param name="MessagesUsable">Messages the analysis would be allowed to see (internal members, recent, not deleted).</param>
public sealed record ReadCheckReport(
    ReadCheckOutcome Outcome,
    ScopeVerdict Scope,
    int MessagesRead = 0,
    int MessagesUsable = 0,
    ThreadReadIssue? ReadIssue = null,
    WindowAbstainReason? WindowIssue = null)
{
    /// <summary>What the agent says in the thread. Only a mention gets an answer, and the answer holds counts, never content.</summary>
    public string? ReplyText => Outcome switch
    {
        ReadCheckOutcome.ThreadRead =>
            $"PlanSync can read this thread through Microsoft Graph: {MessagesRead} message(s) read, {MessagesUsable} usable. "
            + "Nothing was analysed or stored.",
        ReadCheckOutcome.ThreadUnusable =>
            $"PlanSync could not use this thread ({(object?)ReadIssue ?? WindowIssue}). Nothing was analysed or stored.",
        _ => null,
    };
}

/// <summary>Thread-safe counters with content-free names, for the passive-delivery proof ("passive=3, outOfScope.WrongChannel=1").</summary>
public sealed class DeliveryCounters
{
    private readonly ConcurrentDictionary<string, int> counts = new(StringComparer.Ordinal);

    public void Count(string bucket) => counts.AddOrUpdate(bucket, 1, (_, n) => n + 1);

    public int this[string bucket] => counts.TryGetValue(bucket, out int n) ? n : 0;

    public string Snapshot() => string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));
}

/// <summary>
/// P4: proves the RSC path WITHOUT analysing anything. For each delivered message, in this order:
///
///   1. allow-list   wrong tenant, team or channel, private channel, bot, guest  -> counted, no Graph call
///   2. mention?     no mention                                                  -> counted ("passive"), no Graph call
///   3. read         root + replies through Graph, then the same authorized window the real flow will use
///
/// Processing stays mention-only on purpose (prompt P3-P5 item 4): passive delivery is only counted, whatever the
/// passive-processing switch says. The real flow (<see cref="ThreadDecisionFlow"/>) replaces this check from P6.
/// </summary>
public sealed class ThreadReadCheck(ChannelScope allowList, ThreadWindowOptions window, IThreadReader reader, TimeProvider time)
{
    public DeliveryCounters Counters { get; } = new();

    public async Task<ReadCheckReport> HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        ScopeVerdict scope = ScopePolicy.Evaluate(allowList, message);
        if (scope != ScopeVerdict.InScope)
        {
            Counters.Count($"outOfScope.{scope}");
            return new ReadCheckReport(ReadCheckOutcome.OutOfScope, scope);
        }

        if (!message.MentionsThisAgent)
        {
            Counters.Count("passive");
            return new ReadCheckReport(ReadCheckOutcome.PassiveCounted, scope);
        }

        ThreadWindow raw = await reader.ReadAsync(message.Thread.Key, ct);
        WindowResult usable = ThreadWindowBuilder.Build(raw, window, time.GetUtcNow(), message.MessageId);

        ReadCheckReport report = raw.Issue is null && usable.IsUsable
            ? new ReadCheckReport(ReadCheckOutcome.ThreadRead, scope, raw.Messages.Length, usable.Messages.Length)
            : new ReadCheckReport(ReadCheckOutcome.ThreadUnusable, scope, raw.Messages.Length, 0, raw.Issue, usable.AbstainReason);

        Counters.Count(report.Outcome == ReadCheckOutcome.ThreadRead ? "mention.read" : "mention.unusable");
        return report;
    }
}
