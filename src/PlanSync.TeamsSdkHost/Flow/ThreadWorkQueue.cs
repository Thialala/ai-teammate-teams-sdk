using PlanSync.Contracts;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>What happened to a piece of work handed to the <see cref="ThreadWorkQueue"/>.</summary>
public enum QueueAdmission
{
    /// <summary>The thread was idle: the work starts now, in the background.</summary>
    Started,

    /// <summary>The thread is busy: the work waits for the previous ones of the SAME thread to finish.</summary>
    Queued,

    /// <summary>Too much work is already waiting for this thread: this one is dropped (counted, never run).</summary>
    QueueFull,

    /// <summary>The host is shutting down: nothing new starts.</summary>
    Stopping,
}

/// <summary>
/// Runs background work ONE AT A TIME PER THREAD (ADR 0003, decision 2):
///
///   thread A:  [work 1] -> [work 2] -> [work 3]      in arrival order, never two at once
///   thread B:  [work 1] -> [work 2]                  in parallel with A, never mixed with it
///
/// <see cref="Enqueue"/> returns immediately, so a Teams handler can acknowledge its Activity within the delivery deadline
/// (25 s in Socket Mode) and the slow part (Graph, model, Word) runs afterwards.
/// Each piece of work only receives the cancellation token of the queue: it captures its own thread address when it is
/// created, never "the last context received". When a thread has nothing left to do, its lane is removed (no memory kept).
///
/// Not done here (deferred to the passive mode, P9): merging several close messages of one thread into one analysis.
/// </summary>
public sealed class ThreadWorkQueue(int maxWaitingPerThread, Action<ThreadKey, Exception>? onError = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<ThreadKey, Lane> lanes = [];
    private readonly CancellationTokenSource stopping = new();

    /// <summary>Threads with work running or waiting. Zero when everything is done.</summary>
    public int BusyThreads { get { lock (gate) { return lanes.Count; } } }

    public QueueAdmission Enqueue(ThreadKey thread, Func<CancellationToken, Task> work)
    {
        lock (gate)
        {
            if (stopping.IsCancellationRequested)
            {
                return QueueAdmission.Stopping;
            }

            if (lanes.TryGetValue(thread, out Lane? busy))
            {
                if (busy.Waiting.Count >= maxWaitingPerThread)
                {
                    return QueueAdmission.QueueFull;
                }

                busy.Waiting.Enqueue(work);
                return QueueAdmission.Queued;
            }

            Lane lane = new();
            lanes[thread] = lane;
            lane.Pump = Task.Run(() => PumpAsync(thread, lane, work));
            return QueueAdmission.Started;
        }
    }

    /// <summary>Waits until no thread has work running or waiting (tests, graceful shutdown).</summary>
    public async Task DrainAsync()
    {
        while (true)
        {
            Task[] pumps;
            lock (gate)
            {
                pumps = [.. lanes.Values.Select(l => l.Pump)];
            }

            if (pumps.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pumps);
        }
    }

    /// <summary>Stops accepting work, drops what is waiting, cancels what is running and waits for it to end.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (stopping.IsCancellationRequested)
            {
                return;
            }

            stopping.Cancel();
            foreach (Lane lane in lanes.Values)
            {
                lane.Waiting.Clear();
            }
        }

        await DrainAsync();
        stopping.Dispose();
    }

    private async Task PumpAsync(ThreadKey thread, Lane lane, Func<CancellationToken, Task> first)
    {
        Func<CancellationToken, Task>? next = first;
        while (next is not null)
        {
            try
            {
                await next(stopping.Token);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // Shutdown: the work was told to stop.
            }
            catch (Exception e)
            {
                // One failed piece of work must not block the thread, nor leak to other threads.
                onError?.Invoke(thread, e);
            }

            lock (gate)
            {
                if (!lane.Waiting.TryDequeue(out next))
                {
                    lanes.Remove(thread);
                }
            }
        }
    }

    private sealed class Lane
    {
        public Queue<Func<CancellationToken, Task>> Waiting { get; } = new();

        public Task Pump { get; set; } = Task.CompletedTask;
    }
}
