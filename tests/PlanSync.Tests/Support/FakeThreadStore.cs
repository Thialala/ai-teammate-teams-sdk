using System.Collections.Immutable;
using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

/// <summary>
/// An in-memory stand-in for "read one thread from Graph". It counts its reads (each one is a Graph call in the
/// measurements) and lets a test change the thread: add, edit or delete a message, or make the read incomplete.
/// </summary>
public sealed class FakeThreadStore : IThreadReader
{
    private readonly object gate = new();
    private readonly Dictionary<ThreadKey, List<ThreadMessage>> threads = [];
    private int reads;

    public int ReadCount => Volatile.Read(ref reads);

    /// <summary>When true, every read reports that it ran out of budget before the end of the thread.</summary>
    public bool ReadsAreIncomplete { get; set; }

    /// <summary>Called after each read with the number of reads so far, to simulate the thread changing while the app works.</summary>
    public Action<int>? AfterRead { get; set; }

    public void Set(ThreadKey thread, IEnumerable<ThreadMessage> messages)
    {
        lock (gate)
        {
            threads[thread] = [.. messages];
        }
    }

    public void Append(ThreadKey thread, ThreadMessage message)
    {
        lock (gate)
        {
            threads[thread].Add(message);
        }
    }

    /// <summary>An edit: new text and a new revision, same message ID.</summary>
    public void Edit(ThreadKey thread, string messageId, string newText, string newRevision)
        => Replace(thread, messageId, m => m with { Text = newText, Revision = newRevision });

    public void Delete(ThreadKey thread, string messageId)
        => Replace(thread, messageId, m => m with { IsDeleted = true });

    public Task<ThreadWindow> ReadAsync(ThreadKey thread, CancellationToken ct)
    {
        ThreadWindow window;
        lock (gate)
        {
            ImmutableArray<ThreadMessage> snapshot = threads.TryGetValue(thread, out List<ThreadMessage>? list) ? [.. list] : [];
            window = new ThreadWindow(snapshot, IsComplete: !ReadsAreIncomplete);
        }

        int count = Interlocked.Increment(ref reads);
        AfterRead?.Invoke(count);
        return Task.FromResult(window);
    }

    private void Replace(ThreadKey thread, string messageId, Func<ThreadMessage, ThreadMessage> change)
    {
        lock (gate)
        {
            List<ThreadMessage> list = threads[thread];
            int index = list.FindIndex(m => m.Id == messageId);
            list[index] = change(list[index]);
        }
    }
}
