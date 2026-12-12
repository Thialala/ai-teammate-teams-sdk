using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Modules.Context;

/// <summary>Why the thread cannot be analysed reliably. In every case the agent says nothing (it abstains).</summary>
public enum WindowAbstainReason
{
    /// <summary>The reader ran out of pages or was throttled: we would be deciding from a part of the thread.</summary>
    IncompleteRead,

    TooManyMessages,
    DuplicateMessageIds,
    RootMissing,

    /// <summary>The root message was deleted: the discussion it started is gone, and so is any evidence in it.</summary>
    RootDeleted,

    /// <summary>The message that triggered the analysis is not in what was read (stale read or deleted).</summary>
    TriggerNotVisible,

    /// <summary>Two retained messages carry the same timestamp, so their order (and any "last word") is unknown.</summary>
    OrderAmbiguous,
}

/// <summary>The messages the analysis may use, in chronological order, or the reason for abstaining.</summary>
public sealed record WindowResult(ImmutableArray<ThreadMessage> Messages, WindowAbstainReason? AbstainReason)
{
    public bool IsUsable => AbstainReason is null;

    public static WindowResult Abstain(WindowAbstainReason reason) => new([], reason);
}

/// <summary>
/// Turns the raw thread read into the "authorized window": the only text that may reach the extractor.
/// It is the privacy boundary of the app, so it is strict: when the thread cannot be trusted as a whole, it abstains.
/// </summary>
public static class ThreadWindowBuilder
{
    public static WindowResult Build(ThreadWindow raw, ThreadWindowOptions budget, DateTimeOffset now, string triggerMessageId)
    {
        if (!raw.IsComplete)
        {
            return WindowResult.Abstain(WindowAbstainReason.IncompleteRead);
        }

        if (raw.Messages.Length > budget.MaxMessages)
        {
            return WindowResult.Abstain(WindowAbstainReason.TooManyMessages);
        }

        if (raw.Messages.Select(m => m.Id).Distinct().Count() != raw.Messages.Length)
        {
            return WindowResult.Abstain(WindowAbstainReason.DuplicateMessageIds);
        }

        ThreadMessage[] roots = [.. raw.Messages.Where(m => m.IsRoot)];
        if (roots.Length != 1)
        {
            return WindowResult.Abstain(WindowAbstainReason.RootMissing);
        }

        if (roots[0].IsDeleted)
        {
            return WindowResult.Abstain(WindowAbstainReason.RootDeleted);
        }

        if (raw.Messages.All(m => m.Id != triggerMessageId))
        {
            return WindowResult.Abstain(WindowAbstainReason.TriggerNotVisible);
        }

        DateTimeOffset oldest = now - budget.MaxAge;
        ImmutableArray<ThreadMessage> kept =
        [
            .. raw.Messages
                .Where(m => !m.IsDeleted
                            && m.Sender == SenderKind.InternalMember
                            && m.CreatedAt >= oldest
                            && !string.IsNullOrWhiteSpace(m.Text))
                .OrderBy(m => m.CreatedAt),
        ];

        if (kept.Select(m => m.CreatedAt).Distinct().Count() != kept.Length)
        {
            return WindowResult.Abstain(WindowAbstainReason.OrderAmbiguous);
        }

        return new WindowResult(kept, null);
    }
}
