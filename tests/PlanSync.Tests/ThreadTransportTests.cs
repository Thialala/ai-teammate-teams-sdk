using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using PlanSync.Contracts;
using PlanSync.Modules.Context;
using PlanSync.Modules.Teams;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P5 offline guarantees about threads (guide §3, prompt P3-P5 items 6 and 7):
///   - a reply goes ONLY under the root of its own thread (L2); an incomplete or inconsistent address is refused,
///     never "fixed" and never turned into a new message at channel level;
///   - a delayed reply uses the channel ID, the root ID and the service URL stored with ITS thread;
///   - one idempotency key gives one post, and never serves another thread;
///   - background work runs one at a time per thread, threads in parallel, and never mixes two threads.
/// Nothing here contacts Teams or Graph: the live proof is a separate, approved step.
/// </summary>
public class ThreadTransportTests
{
    private static readonly ChannelScope AllowList = new(TenantId, TeamId, ChannelId);

    private static readonly Uri EmeaUrl = new("https://smba.example.test/emea/");
    private static readonly Uri AmerUrl = new("https://smba.example.test/amer/");

    // ---- Address check ------------------------------------------------------------------------------

    [Fact]
    public void A_complete_address_of_this_app_may_be_answered()
        => Assert.Null(ThreadReplyAddressCheck.Find(Address(), AppId));

    public static TheoryData<ThreadAddress, ReplyAddressProblem> BrokenAddresses() => new()
    {
        { Address() with { AppId = "another-app" }, ReplyAddressProblem.WrongApp },
        { Address() with { TenantId = "" }, ReplyAddressProblem.MissingTenant },
        { Address() with { TeamId = " " }, ReplyAddressProblem.MissingTeam },
        { Address() with { ChannelId = "" }, ReplyAddressProblem.MissingChannel },
        { Address() with { RootMessageId = "" }, ReplyAddressProblem.MissingRoot },
        { Address() with { ChannelId = "19:pilot@thread.tacv2;messageid=1700000000000" }, ReplyAddressProblem.ConversationIdInsteadOfChannel },
        { Address() with { ServiceUrl = new Uri("http://smba.example.test/") }, ReplyAddressProblem.InsecureServiceUrl },
    };

    [Theory]
    [MemberData(nameof(BrokenAddresses))]
    public async Task A_broken_address_is_refused_before_anything_is_sent(ThreadAddress broken, ReplyAddressProblem expected)
    {
        RecordingSender sender = new();
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);

        ThreadAddressException refused = await Assert.ThrowsAsync<ThreadAddressException>(
            () => transport.ReplyAsync(broken, new ReplyPayload("hello"), "key-1", CancellationToken.None));

        Assert.Equal(expected, refused.Problem);
        Assert.Empty(sender.Calls);
    }

    // ---- Text as Teams shows it ---------------------------------------------------------------------

    [Fact]
    public void Each_line_of_an_answer_is_its_own_paragraph_in_teams()
    {
        // Teams' default format shows "November 10 Pilot regions: 3 → 2" on one line (seen in P7): paragraphs are needed.
        ReplyPayload answer = new("I found two differences.\nBeta launch: November 3 → November 10\n\nSteps:\n✓ Checked the launch plan");

        Assert.Equal(
            "I found two differences\\.\n\nBeta launch\\: November 3 → November 10\n\nSteps\\:\n\n✓ Checked the launch plan",
            answer.ForTeams);
    }

    [Fact]
    public void A_value_from_the_conversation_never_becomes_a_link_html_or_math_in_teams()
    {
        ReplyPayload answer = new("Owner: [Sam](https://evil.example) <img src=x> $x$ **bold**");

        Assert.Equal(
            "Owner\\: \\[Sam\\]\\(https\\:\\/\\/evil\\.example\\) \\<img src\\=x\\> \\$x\\$ \\*\\*bold\\*\\*",
            answer.ForTeams);
    }

    // ---- Delayed transport --------------------------------------------------------------------------

    [Fact]
    public async Task A_card_update_goes_to_the_channel_of_its_thread_with_that_thread_service_url()
    {
        List<(string Channel, string Message, string Text, Uri Url)> updates = [];
        SdkThreadReplyTransport transport = new(AppId, new RecordingSender().SendAsync, update: (channel, messageId, content, url, _) =>
        {
            updates.Add((channel, messageId, content.Text, url));
            return Task.CompletedTask;
        });
        ThreadAddress thread = Address("root-A") with { ServiceUrl = EmeaUrl };

        await transport.UpdateAsync(thread, "card-1", new ReplyPayload("Approved"), CancellationToken.None);
        await Assert.ThrowsAsync<ThreadAddressException>(
            () => transport.UpdateAsync(thread with { AppId = "another-app" }, "card-1", new ReplyPayload("x"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.UpdateAsync(thread, " ", new ReplyPayload("x"), CancellationToken.None));

        Assert.Equal((ChannelId, "card-1", "Approved", EmeaUrl), Assert.Single(updates));
    }

    [Fact]
    public async Task A_delayed_reply_goes_to_the_channel_and_root_of_its_thread_with_that_thread_service_url()
    {
        RecordingSender sender = new();
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);
        ThreadAddress thread = Address("root-A") with { ServiceUrl = EmeaUrl };

        string id = await transport.ReplyAsync(thread, new ReplyPayload("hello"), "key-1", CancellationToken.None);

        SenderCall call = Assert.Single(sender.Calls);
        Assert.Equal((ChannelId, "root-A", EmeaUrl, "hello"), (call.ChannelId, call.RootId, call.ServiceUrl, call.Text));
        Assert.Equal(call.PostedId, id);
    }

    [Fact]
    public async Task The_same_idempotency_key_posts_once_even_when_asked_concurrently()
    {
        RecordingSender sender = new() { Latency = TimeSpan.FromMilliseconds(20) };
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);

        string[] ids = await Task.WhenAll(Enumerable.Range(0, 32).Select(
            _ => Task.Run(() => transport.ReplyAsync(Address(), new ReplyPayload("hello"), "key-1", CancellationToken.None))));

        Assert.Single(sender.Calls);
        Assert.Single(ids.Distinct());
    }

    [Fact]
    public async Task An_idempotency_key_is_never_reused_for_another_thread()
    {
        RecordingSender sender = new();
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);
        await transport.ReplyAsync(Address("root-A"), new ReplyPayload("hello"), "key-1", CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.ReplyAsync(Address("root-B"), new ReplyPayload("hello"), "key-1", CancellationToken.None));

        Assert.Equal("root-A", Assert.Single(sender.Calls).RootId);
    }

    [Fact]
    public async Task A_failed_post_is_reported_and_never_retried_by_the_transport_itself()
    {
        RecordingSender sender = new() { FailNext = true };
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => transport.ReplyAsync(Address(), new ReplyPayload("hello"), "key-1", CancellationToken.None));
        Assert.Single(sender.Calls);

        // The caller may decide to try again: the failed key was forgotten, so this is a new, single post.
        await transport.ReplyAsync(Address(), new ReplyPayload("hello"), "key-1", CancellationToken.None);
        Assert.Equal(2, sender.Calls.Count);
    }

    [Fact]
    public async Task A_post_without_a_message_id_is_an_error_because_its_place_cannot_be_verified()
    {
        RecordingSender sender = new() { ReturnNoId = true };
        SdkThreadReplyTransport transport = new(AppId, sender.SendAsync);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.ReplyAsync(Address(), new ReplyPayload("hello"), "key-1", CancellationToken.None));
    }

    // ---- Per-thread queue ---------------------------------------------------------------------------

    [Fact]
    public async Task Work_of_one_thread_waits_for_the_previous_work_of_that_thread()
    {
        await using ThreadWorkQueue queue = new(maxWaitingPerThread: 8);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> log = new();

        QueueAdmission first = queue.Enqueue(Key("root-A"), async _ => { log.Enqueue("1 start"); firstStarted.SetResult(); await releaseFirst.Task; log.Enqueue("1 end"); });
        QueueAdmission second = queue.Enqueue(Key("root-A"), _ => { log.Enqueue("2 start"); return Task.CompletedTask; });

        await firstStarted.Task;
        await Task.Delay(50);
        Assert.DoesNotContain("2 start", log);

        releaseFirst.SetResult();
        await queue.DrainAsync();

        Assert.Equal((QueueAdmission.Started, QueueAdmission.Queued), (first, second));
        Assert.Equal(["1 start", "1 end", "2 start"], log);
        Assert.Equal(0, queue.BusyThreads);
    }

    [Fact]
    public async Task Two_threads_do_not_wait_for_each_other()
    {
        await using ThreadWorkQueue queue = new(maxWaitingPerThread: 8);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource aStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource bStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(Key("root-A"), async _ => { aStarted.SetResult(); await release.Task; });
        QueueAdmission b = queue.Enqueue(Key("root-B"), async _ => { bStarted.SetResult(); await release.Task; });

        // Both run at the same time: B started while A is still running.
        await Task.WhenAll(aStarted.Task, bStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(QueueAdmission.Started, b);

        release.SetResult();
        await queue.DrainAsync();
    }

    [Fact]
    public async Task Too_much_waiting_work_for_one_thread_is_dropped_without_affecting_other_threads()
    {
        await using ThreadWorkQueue queue = new(maxWaitingPerThread: 1);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(Key("root-A"), _ => release.Task);
        Assert.Equal(QueueAdmission.Queued, queue.Enqueue(Key("root-A"), _ => Task.CompletedTask));
        Assert.Equal(QueueAdmission.QueueFull, queue.Enqueue(Key("root-A"), _ => Task.CompletedTask));
        Assert.Equal(QueueAdmission.Started, queue.Enqueue(Key("root-B"), _ => Task.CompletedTask));

        release.SetResult();
        await queue.DrainAsync();
    }

    [Fact]
    public async Task A_failure_is_reported_for_its_thread_and_does_not_block_the_next_work()
    {
        ConcurrentBag<ThreadKey> failedThreads = [];
        await using ThreadWorkQueue queue = new(maxWaitingPerThread: 8, (thread, _) => failedThreads.Add(thread));
        bool nextRan = false;

        queue.Enqueue(Key("root-A"), _ => throw new InvalidOperationException("boom"));
        queue.Enqueue(Key("root-A"), _ => { nextRan = true; return Task.CompletedTask; });
        await queue.DrainAsync();

        Assert.Equal(Key("root-A"), Assert.Single(failedThreads));
        Assert.True(nextRan);
    }

    [Fact]
    public async Task Stopping_cancels_running_work_drops_waiting_work_and_refuses_new_work()
    {
        ThreadWorkQueue queue = new(maxWaitingPerThread: 8);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelled = false, waitingRan = false;

        queue.Enqueue(Key("root-A"), async ct =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { cancelled = true; throw; }
        });
        queue.Enqueue(Key("root-A"), _ => { waitingRan = true; return Task.CompletedTask; });
        await started.Task;

        await queue.DisposeAsync();

        Assert.True(cancelled);
        Assert.False(waitingRan);
        Assert.Equal(QueueAdmission.Stopping, queue.Enqueue(Key("root-B"), _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Many_interleaved_threads_keep_their_order_and_never_run_two_works_of_one_thread_at_once()
    {
        await using ThreadWorkQueue queue = new(maxWaitingPerThread: 100);
        const int threads = 8, worksPerThread = 25;
        ConcurrentDictionary<int, ConcurrentQueue<int>> done = new();
        ConcurrentDictionary<int, int> running = new();
        int overlaps = 0;

        for (int n = 0; n < worksPerThread; n++)
        {
            for (int t = 0; t < threads; t++)
            {
                (int thread, int work) = (t, n);
                queue.Enqueue(Key($"root-{thread}"), async _ =>
                {
                    if (running.AddOrUpdate(thread, 1, (_, c) => c + 1) > 1)
                    {
                        Interlocked.Increment(ref overlaps);
                    }

                    await Task.Delay(Random.Shared.Next(0, 3));
                    done.GetOrAdd(thread, _ => new()).Enqueue(work);
                    running.AddOrUpdate(thread, 0, (_, c) => c - 1);
                });
            }
        }

        await queue.DrainAsync();

        Assert.Equal(0, overlaps);
        Assert.All(Enumerable.Range(0, threads), t => Assert.Equal(Enumerable.Range(0, worksPerThread), done[t]));
        Assert.Equal(0, queue.BusyThreads);
    }

    // ---- The P5 check: delayed reply + placement through Graph ---------------------------------------

    [Fact]
    public async Task A_mention_gets_a_delayed_reply_under_the_root_of_its_own_thread_verified_through_graph()
    {
        await using CheckHarness harness = new();

        ThreadCheckAdmissionReport admitted = harness.Check.Admit(Mention("A1", "root-A", EmeaUrl));
        await harness.Queue.DrainAsync();

        Assert.Equal(ThreadCheckAdmission.Started, admitted.Admission);
        SenderCall call = Assert.Single(harness.Sender.Calls);
        Assert.Equal(("root-A", EmeaUrl), (call.RootId, call.ServiceUrl));
        Assert.Contains("reply 1 in this thread", call.Text);
        Assert.Contains("a mention in a reply", call.Text);
        Assert.DoesNotContain("words", call.Text);

        ThreadCheckRun run = Assert.Single(harness.Runs);
        Assert.Equal((ThreadCheckRunOutcome.Replied, ReplyPlacement.UnderTheRoot), (run.Outcome, run.Placement));
        Assert.Equal(admitted.ThreadTag, run.ThreadTag);
    }

    [Fact]
    public async Task A_mention_in_the_root_message_is_answered_under_that_root_too()
    {
        await using CheckHarness harness = new();

        harness.Check.Admit(Mention("root-A", "root-A", EmeaUrl));
        await harness.Queue.DrainAsync();

        Assert.Contains("a mention in the root message", Assert.Single(harness.Sender.Calls).Text);
        Assert.Equal(ReplyPlacement.UnderTheRoot, Assert.Single(harness.Runs).Placement);
    }

    [Fact]
    public async Task Interleaved_mentions_in_two_threads_are_answered_each_in_its_own_thread_with_its_own_numbering()
    {
        await using CheckHarness harness = new();

        harness.Check.Admit(Mention("A1", "root-A", EmeaUrl));
        harness.Check.Admit(Mention("B1", "root-B", AmerUrl));
        harness.Check.Admit(Mention("A2", "root-A", EmeaUrl));
        harness.Check.Admit(Mention("B2", "root-B", AmerUrl));
        harness.Check.Admit(Mention("A3", "root-A", EmeaUrl));
        await harness.Queue.DrainAsync();

        // Every reply used the root AND the service URL of the thread it answers: no "last context" leaks across threads.
        Assert.All(harness.Sender.Calls, c => Assert.Equal(c.RootId == "root-A" ? EmeaUrl : AmerUrl, c.ServiceUrl));
        Assert.Equal(["reply 1", "reply 2", "reply 3"], NumbersIn(harness.Sender.Calls.Where(c => c.RootId == "root-A")));
        Assert.Equal(["reply 1", "reply 2"], NumbersIn(harness.Sender.Calls.Where(c => c.RootId == "root-B")));
        Assert.All(harness.Runs, r => Assert.Equal(ReplyPlacement.UnderTheRoot, r.Placement));
        Assert.Equal(2, harness.Runs.Select(r => r.ThreadTag).Distinct().Count());
    }

    [Fact]
    public async Task Out_of_scope_and_passive_messages_are_counted_and_nothing_is_queued_posted_or_read()
    {
        await using CheckHarness harness = new();

        ThreadCheckAdmissionReport otherChannel = harness.Check.Admit(Mention("X1", "root-X", EmeaUrl) with
        {
            Thread = Address("root-X", channelId: "channel-off-topic"),
        });
        ThreadCheckAdmissionReport passive = harness.Check.Admit(Mention("A1", "root-A", EmeaUrl) with { MentionsThisAgent = false });
        await harness.Queue.DrainAsync();

        Assert.Equal((ThreadCheckAdmission.OutOfScope, ScopeVerdict.WrongChannel), (otherChannel.Admission, otherChannel.Scope));
        Assert.Equal(ThreadCheckAdmission.PassiveCounted, passive.Admission);
        Assert.Empty(harness.Sender.Calls);
        Assert.Equal(0, harness.Threads.ReadCount);
        Assert.Equal(1, harness.Check.Counters["outOfScope.WrongChannel"]);
        Assert.Equal(1, harness.Check.Counters["passive"]);
    }

    [Fact]
    public async Task A_reply_that_graph_does_not_list_under_the_root_is_reported_after_a_few_reads()
    {
        await using CheckHarness harness = new(postedRepliesAppearInGraph: false);

        harness.Check.Admit(Mention("A1", "root-A", EmeaUrl));
        await harness.Queue.DrainAsync();

        Assert.Equal(ReplyPlacement.NotFoundUnderTheRoot, Assert.Single(harness.Runs).Placement);
        Assert.Equal(ThreadReplyCheck.PlacementAttempts, harness.Threads.ReadCount);
    }

    [Fact]
    public async Task A_thread_that_graph_refuses_to_read_makes_the_placement_not_verifiable_with_its_reason()
    {
        await using CheckHarness harness = new(reader: new RefusingReader());

        harness.Check.Admit(Mention("A1", "root-A", EmeaUrl));
        await harness.Queue.DrainAsync();

        ThreadCheckRun run = Assert.Single(harness.Runs);
        Assert.Equal((ReplyPlacement.NotVerifiable, nameof(ThreadReadIssue.Forbidden)), (run.Placement, run.Detail));
        Assert.Single(harness.Sender.Calls);
    }

    [Fact]
    public async Task A_refused_address_is_reported_and_nothing_is_posted_or_read()
    {
        await using CheckHarness harness = new();

        harness.Check.Admit(Mention("A1", "root-A", new Uri("http://smba.example.test/")));
        await harness.Queue.DrainAsync();

        ThreadCheckRun run = Assert.Single(harness.Runs);
        Assert.Equal((ThreadCheckRunOutcome.Refused, nameof(ReplyAddressProblem.InsecureServiceUrl)), (run.Outcome, run.Detail));
        Assert.Empty(harness.Sender.Calls);
        Assert.Equal(0, harness.Threads.ReadCount);
    }

    [Fact]
    public void The_thread_tag_is_short_stable_and_different_for_two_roots()
    {
        string a = ThreadTags.Of(Key("root-A"));

        Assert.Matches("^[0-9a-f]{6}$", a);
        Assert.Equal(a, ThreadTags.Of(Key("root-A")));
        Assert.NotEqual(a, ThreadTags.Of(Key("root-B")));
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    private static ThreadKey Key(string root) => Address(root).Key;

    private static IncomingMessage Mention(string messageId, string root, Uri serviceUrl)
        => Incoming(messageId, root, mention: true) with { Thread = Address(root) with { ServiceUrl = serviceUrl } };

    private static string[] NumbersIn(IEnumerable<SenderCall> calls)
        => [.. calls.Select(c => Regex.Match(c.Text, @"reply \d+").Value)];

    public sealed record SenderCall(string ChannelId, string RootId, Uri ServiceUrl, string Text, string PostedId);

    /// <summary>Stands in for the SDK's threaded reply: records each call and invents the message ID Teams would return.</summary>
    private sealed class RecordingSender
    {
        private readonly ConcurrentQueue<SenderCall> calls = new();
        private int count;

        public TimeSpan Latency { get; init; }

        public bool FailNext { get; set; }

        public bool ReturnNoId { get; init; }

        /// <summary>Called after each successful post, like Teams adding the message to the thread.</summary>
        public Action<SenderCall>? Posted { get; init; }

        public IReadOnlyList<SenderCall> Calls => [.. calls];

        public async Task<string?> SendAsync(string channelId, string rootId, ReplyPayload content, Uri serviceUrl, CancellationToken ct)
        {
            string id = $"posted-{Interlocked.Increment(ref count)}";
            SenderCall call = new(channelId, rootId, serviceUrl, content.Text, id);
            calls.Enqueue(call);
            if (Latency > TimeSpan.Zero)
            {
                await Task.Delay(Latency, ct);
            }

            if (FailNext)
            {
                FailNext = false;
                throw new HttpRequestException("synthetic failure");
            }

            Posted?.Invoke(call);
            return ReturnNoId ? null : id;
        }
    }

    /// <summary>Graph answering 403 for every read.</summary>
    private sealed class RefusingReader : IThreadReader
    {
        public Task<ThreadWindow> ReadAsync(ThreadKey thread, CancellationToken ct)
            => Task.FromResult(new ThreadWindow([], IsComplete: false, ThreadReadIssue.Forbidden));
    }

    /// <summary>The P5 check wired like in the host, with a recording sender and a fake Graph thread store.</summary>
    private sealed class CheckHarness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<ThreadCheckRun> runs = new();

        public CheckHarness(bool postedRepliesAppearInGraph = true, IThreadReader? reader = null)
        {
            Threads.Set(Key("root-A"), [Message("root-A", "synthetic root", 5, root: true)]);
            Threads.Set(Key("root-B"), [Message("root-B", "synthetic root", 5, root: true)]);

            // Like Teams: a posted reply becomes a message of the thread it was posted to (by channel and root).
            Sender = new RecordingSender
            {
                Posted = postedRepliesAppearInGraph
                    ? call => Threads.Append(Key(call.RootId), Message(call.PostedId, "bot reply", 0, sender: SenderKind.Bot, author: null))
                    : null,
            };

            Check = new ThreadReplyCheck(
                AllowList,
                Queue,
                new SdkThreadReplyTransport(AppId, Sender.SendAsync),
                reader ?? Threads,
                TimeProvider.System,
                replyDelay: TimeSpan.Zero,
                onRun: runs.Enqueue)
            {
                PlacementRetryDelay = TimeSpan.Zero,
            };
        }

        public ThreadWorkQueue Queue { get; } = new(maxWaitingPerThread: 8);

        public FakeThreadStore Threads { get; } = new();

        public RecordingSender Sender { get; }

        public ThreadReplyCheck Check { get; }

        public IReadOnlyList<ThreadCheckRun> Runs => [.. runs];

        public ValueTask DisposeAsync() => Queue.DisposeAsync();
    }
}
