namespace PlanSync.Modules.Teams;

/// <summary>
/// Teams can deliver the same Activity twice (ADR 0003), and Socket Mode does not promise ordering.
/// This remembers the ids of recently seen activities so that a second delivery is dropped BEFORE it can post a second
/// reply or cost a Graph or model call.
///
/// In memory and bounded on purpose (a window in time and a maximum count): after a restart it forgets, which is safe,
/// because every later step is idempotent too (a proposal is keyed by its change set, a write by its version).
/// </summary>
public sealed class ActivityDeduplicator
{
    private readonly object gate = new();
    private readonly Dictionary<string, DateTimeOffset> seenAt = [];
    private readonly Queue<string> oldestFirst = new();
    private readonly TimeProvider time;
    private readonly TimeSpan window;
    private readonly int capacity;

    public ActivityDeduplicator(TimeProvider time, TimeSpan? window = null, int capacity = 2048)
    {
        this.time = time;
        this.window = window ?? TimeSpan.FromMinutes(10);
        this.capacity = capacity;
    }

    /// <summary>True for the first delivery of this activity id, false for every repetition inside the window.</summary>
    public bool TryFirstSeen(string activityId)
    {
        lock (gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            ForgetOlderThan(now - window);

            if (seenAt.ContainsKey(activityId))
            {
                return false;
            }

            if (oldestFirst.Count >= capacity)
            {
                seenAt.Remove(oldestFirst.Dequeue());
            }

            seenAt[activityId] = now;
            oldestFirst.Enqueue(activityId);
            return true;
        }
    }

    private void ForgetOlderThan(DateTimeOffset limit)
    {
        while (oldestFirst.Count > 0 && seenAt[oldestFirst.Peek()] < limit)
        {
            seenAt.Remove(oldestFirst.Dequeue());
        }
    }
}
