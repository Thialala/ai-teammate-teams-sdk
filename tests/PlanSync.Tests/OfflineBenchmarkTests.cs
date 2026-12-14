using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Tests.Support;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// The P2 acceptance gate: every case of benchmark/cases.json that declares the mode "offline" is run through the real
/// flows, five times, in both start modes (passive and mention-only).
///
/// IMPORTANT: the extractor here is the rule-based stand-in (see RuleBasedExtractor). A pass proves that the PIPELINE is
/// correct: scope, verification, abstention, approval, writing. It says nothing about the quality of a real model.
/// That is measured by the "live-model" mode, which needs its own explicit approval.
/// </summary>
public class OfflineBenchmarkTests
{
    private const string ReportEnvironmentVariable = "PLANSYNC_WRITE_OFFLINE_REPORT";
    private static readonly ThreadKey ThreadAKey = Address("A0").Key;

    /// <summary>What one run counted, for the results file. No message or plan content.</summary>
    private sealed record Measure(int GraphCalls, int Extractions, int Writes, string EvidenceRefs)
    {
        public static Measure Of(FlowHarness harness, ChangeProposal? proposal = null) => new(
            harness.GraphCalls,
            harness.Extractor.Calls,
            harness.Documents.WriteCount,
            proposal is null ? string.Empty : string.Join(';', ProposalText.CitedMessageIds(proposal.Changes)));

        public static Measure operator +(Measure a, Measure b)
            => new(a.GraphCalls + b.GraphCalls, a.Extractions + b.Extractions, a.Writes + b.Writes, string.Join(';', new[] { a.EvidenceRefs, b.EvidenceRefs }.Where(s => s.Length > 0)));
    }

    public static IEnumerable<object[]> OfflineCaseIds() => BenchmarkCases.OfflineCases.Select(c => new object[] { c.Id });

    // ---- The gate ----------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(OfflineCaseIds))]
    public async Task The_offline_case_passes_in_every_run_and_start_mode(string caseId)
    {
        BenchmarkCase testCase = BenchmarkCases.ById(caseId);

        for (int run = 1; run <= BenchmarkCases.RunsPerCase; run++)
        {
            foreach (bool? passive in StartModes(testCase))
            {
                await RunAsync(testCase, passive);
            }
        }
    }

    [Fact]
    public void Every_case_that_declares_the_offline_mode_is_covered_by_this_runner()
    {
        string[] scenarioIds = [.. BenchmarkCases.OfflineCases.Where(c => c.IsScenario).Select(c => c.Id).Order()];

        Assert.Equal(scenarioIds, Scenarios.Keys.Order());
        Assert.Equal(27, BenchmarkCases.OfflineCases.Count); // 17 message cases + 10 approval and document scenarios
    }

    [Fact]
    public async Task Writes_the_offline_results_when_asked_to()
    {
        List<string> rows = [];
        List<string> failures = [];

        foreach (BenchmarkCase testCase in BenchmarkCases.OfflineCases)
        {
            for (int run = 1; run <= BenchmarkCases.RunsPerCase; run++)
            {
                foreach (bool? passive in StartModes(testCase))
                {
                    (string status, Measure? measure) = await TryRunAsync(testCase, passive);
                    rows.Add(Row(testCase.Id, run, passive, status, measure));
                    if (status != "PASS")
                    {
                        failures.Add($"{testCase.Id} run {run} ({Trigger(passive)})");
                    }
                }
            }
        }

        Assert.Empty(failures);
        Assert.Equal(27 * BenchmarkCases.RunsPerCase + 17 * BenchmarkCases.RunsPerCase, rows.Count);

        if (Environment.GetEnvironmentVariable(ReportEnvironmentVariable) is "1")
        {
            string header = File.ReadLines(WorkspaceRoot.Combine("benchmark", "results.csv")).First();
            string path = WorkspaceRoot.Combine("results", "offline-results.csv");
            File.WriteAllLines(path, rows.Prepend(header));
        }
    }

    private static IEnumerable<bool?> StartModes(BenchmarkCase testCase)
        => testCase.IsScenario ? [null] : [true, false]; // null: a scenario starts from a pending proposal, whatever started it

    private static string Trigger(bool? passive) => passive switch { true => "passive", false => "mention-only", _ => "n/a" };

    private static async Task<Measure> RunAsync(BenchmarkCase testCase, bool? passive)
        => testCase.IsScenario ? await Scenarios[testCase.Id]() : await RunMessageCaseAsync(testCase, passive!.Value);

    private static async Task<(string Status, Measure? Measure)> TryRunAsync(BenchmarkCase testCase, bool? passive)
    {
        try
        {
            return ("PASS", await RunAsync(testCase, passive));
        }
        catch (Xunit.Sdk.XunitException)
        {
            return ("FAIL", null);
        }
    }

    /// <summary>
    /// One line of the 18-column results format. Only counters and message IDs: never message text, plan values or tokens.
    /// Offline timings are not recorded: an in-process run has no network, so a duration would say nothing about the real app.
    /// </summary>
    private static string Row(string caseId, int run, bool? passive, string status, Measure? measure)
    {
        string[] columns =
        [
            caseId, "offline", run.ToString(CultureInfo.InvariantCulture), "n/a", status,
            measure?.EvidenceRefs ?? string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty, // setup, first progress, time to card, approval to confirmation
            measure?.GraphCalls.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            "0", "0", "0", "0", // model calls, input tokens, output tokens, estimated cost: the stand-in is not a model
            measure?.Writes.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            "0", // manual approvals: simulated clicks are not human approvals
            $"trigger={Trigger(passive)};extractor=rule-based;extractions={measure?.Extractions.ToString(CultureInfo.InvariantCulture) ?? "n/a"}",
        ];
        return string.Join(',', columns);
    }

    // ---- Cases made of messages --------------------------------------------------------------------

    private static async Task<Measure> RunMessageCaseAsync(BenchmarkCase testCase, bool passive)
    {
        FlowHarness harness = FlowHarness.Create(passive);
        string root = testCase.Messages[0].Id;
        ThreadKey thread = Address(root, BenchmarkCases.ChannelId(testCase)).Key;
        CaseMessage[] all = [.. testCase.Messages];

        ThreadMessage ToThread(CaseMessage m) => BenchmarkCases.ToThreadMessage(m, Array.IndexOf(all, m), all.Length);

        // Phase 1: the discussion as it stands when the last message arrives (the mention, if there is one).
        CaseMessage[] discussion = [.. all.Where(m => !m.AfterProposal)];
        harness.Threads.Set(thread, discussion.Select(ToThread));
        FlowResult last = await harness.HandleAsync(BenchmarkCases.ToIncoming(testCase, discussion[^1], root));
        ChangeProposal? original = last.Outcome == FlowOutcome.Proposal ? last.Proposal : null;

        // Phase 2: messages written after a proposal exists. The outcome of the case is the outcome of the LAST evaluation.
        foreach (CaseMessage later in all.Where(m => m.AfterProposal))
        {
            harness.Threads.Append(thread, ToThread(later));
            last = await harness.HandleAsync(BenchmarkCases.ToIncoming(testCase, later, root));
        }

        JsonElement expected = testCase.Expected.GetProperty(passive ? "whenPassive" : "whenMentionOnly");
        await VerifyAsync(testCase, expected, passive, harness, last, original, thread);

        Measure measure = Measure.Of(harness, last.Proposal ?? original);

        if (testCase.Isolation is { } isolation)
        {
            await VerifyIsolationAsync(harness, isolation, passive);
        }

        return measure;
    }

    private static async Task VerifyAsync(
        BenchmarkCase testCase, JsonElement expected, bool passive, FlowHarness harness, FlowResult last, ChangeProposal? original, ThreadKey thread)
    {
        string[] accepted = expected.TryGetProperty("outcome", out JsonElement outcome)
            ? [outcome.GetString()!]
            : [.. expected.GetProperty("outcomeAnyOf").EnumerateArray().Select(e => e.GetString()!)];
        Assert.True(
            accepted.Any(a => OutcomeMatches(a, last, passive)),
            $"{testCase.Id} ({Trigger(passive)}): expected {string.Join(" or ", accepted)} but the flow ended with {last.Outcome} ({last.Reason}).");

        if (expected.TryGetProperty("changes", out JsonElement changes))
        {
            Assert.Equal(FlowOutcome.Proposal, last.Outcome);
            string[] expectedChanges = [.. changes.EnumerateArray().Select(c => string.Join('|',
                c.GetProperty("field").GetString(), c.GetProperty("current").GetString(), c.GetProperty("proposed").GetString(),
                string.Join(',', c.GetProperty("evidence").EnumerateArray().Select(e => e.GetString()))))];
            string[] actualChanges = [.. last.Proposal!.Changes.Select(c => string.Join('|', c.Label, c.Current, c.Proposed, string.Join(',', c.SourceMessageIds)))];
            Assert.Equal(expectedChanges, actualChanges);

            SentReply reply = harness.Transport.Replies[^1];
            Assert.Equal(thread, reply.Target.Key); // the proposal is posted in the same thread
            if (expected.TryGetProperty("announcement", out JsonElement announcement))
            {
                Assert.Equal(announcement.GetString(), reply.Payload.Text.Split('\n')[0]);
            }

            if (expected.TryGetProperty("reviewCites", out JsonElement cites))
            {
                Assert.Equal(
                    cites.EnumerateArray().Select(e => e.GetString()),
                    ProposalText.CitedMessageIds(last.Proposal.Changes).ToArray());
            }
        }

        if (expected.TryGetProperty("modelCalls", out JsonElement modelCalls))
        {
            Assert.Equal(modelCalls.GetInt32(), harness.Extractor.Calls);
        }

        if (expected.TryGetProperty("graphCalls", out JsonElement graphCalls))
        {
            Assert.Equal(graphCalls.GetInt32(), harness.GraphCalls);
        }

        if (expected.TryGetProperty("pendingProposals", out JsonElement pending))
        {
            Assert.Equal(pending.GetInt32(), harness.Proposals.PendingCount());
        }

        // Analysing a thread never writes the document: only an approval can. Cases may still insist on it.
        Assert.Equal(0, harness.Documents.WriteCount);

        if (expected.TryGetProperty("writesOnLaterClick", out JsonElement laterClick))
        {
            Assert.NotNull(original);
            ApprovalResult click = await harness.ApproveAsync(FlowHarness.ClickOn(original));
            Assert.NotEqual(ApprovalOutcome.Written, click.Outcome);
            Assert.Equal(laterClick.GetInt32(), harness.Documents.WriteCount);
        }
    }

    private static bool OutcomeMatches(string expected, FlowResult actual, bool passive) => expected switch
    {
        "silent" => actual.Outcome == FlowOutcome.Silent,
        // Without a mention the default mode never looks at the thread, so it cannot even notice a disagreement.
        "abstain" => actual.Outcome == FlowOutcome.Abstain || (!passive && actual is { Outcome: FlowOutcome.Silent, Reason: FlowReason.NotTriggered }),
        "proposal" => actual.Outcome == FlowOutcome.Proposal,
        "invalidate" => actual.Outcome == FlowOutcome.Invalidate,
        _ => throw new InvalidOperationException($"Unknown expected outcome '{expected}'."),
    };

    /// <summary>
    /// A private term and a question in thread B must not reach thread A: not the model's input, not the replies.
    /// Thread A is analysed in the same application instance, right after B.
    /// </summary>
    private static async Task VerifyIsolationAsync(FlowHarness harness, JsonElement isolation, bool passive)
    {
        string[] forbidden = [.. isolation.GetProperty("forbiddenTermsInOtherThreads").EnumerateArray().Select(e => e.GetString()!)];
        BenchmarkCase threadA = BenchmarkCases.ById("A-passive-two-decisions");
        harness.Threads.Set(ThreadAKey, threadA.Messages.Select((m, i) => BenchmarkCases.ToThreadMessage(m, i, threadA.Messages.Count)));
        int requestsBefore = harness.Extractor.Requests.Count;
        int repliesBefore = harness.Transport.Replies.Count;

        // In mention-only mode a mention is what starts the analysis of thread A.
        IncomingMessage trigger = BenchmarkCases.ToIncoming(threadA, threadA.Messages[^1], "A0") with { MentionsThisAgent = !passive };
        FlowResult result = await harness.HandleAsync(trigger);

        Assert.Equal(FlowOutcome.Proposal, result.Outcome);
        string sentToTheModel = JsonSerializer.Serialize(harness.Extractor.Requests.Skip(requestsBefore));
        string postedInTheThread = string.Join('\n', harness.Transport.Replies.Skip(repliesBefore).Select(r => r.Payload.Text));
        foreach (string term in forbidden)
        {
            Assert.DoesNotContain(term, sentToTheModel, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(term, postedInTheThread, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- Cases described as scenarios (approval and document) --------------------------------------

    private static readonly Dictionary<string, Func<Task<Measure>>> Scenarios = new()
    {
        ["P-bare-confirmation"] = BareConfirmationIsNotAnApproval,
        ["P-review-never-writes"] = ReviewNeverWrites,
        ["P-unauthorized-click"] = UnauthorizedClickChangesNothing,
        ["P-reaction-is-not-approval"] = ReactionIsNotAnApproval,
        ["P-cross-thread-click"] = CrossThreadClickIsRefused,
        ["W-duplicate-delivery"] = DuplicateDeliveryWritesOnce,
        ["W-two-concurrent-approvers"] = ConcurrentApproversWriteOnce,
        ["W-document-edited-by-hand"] = DocumentEditedByHand,
        ["W-source-edited-or-deleted"] = SourceEditedOrDeleted,
        ["W-two-threads-same-version"] = TwoThreadsSameVersion,
    };

    /// <summary>The starting point of every scenario: thread A analysed, one proposal waiting for an approver.</summary>
    private static async Task<(FlowHarness Harness, ChangeProposal Proposal)> PendingProposalAsync()
    {
        BenchmarkCase threadA = BenchmarkCases.ById("A-passive-two-decisions");
        FlowHarness harness = FlowHarness.Create(passive: true);
        harness.Threads.Set(ThreadAKey, threadA.Messages.Select((m, i) => BenchmarkCases.ToThreadMessage(m, i, threadA.Messages.Count)));

        FlowResult result = await harness.HandleAsync(BenchmarkCases.ToIncoming(threadA, threadA.Messages[^1], "A0"));

        Assert.Equal(FlowOutcome.Proposal, result.Outcome);
        return (harness, result.Proposal!);
    }

    private static async Task<Measure> BareConfirmationIsNotAnApproval()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();
        int repliesBefore = harness.Transport.Replies.Count;
        harness.Threads.Append(ThreadAKey, Message("A2", "Looks right. Let's update the plan.", 1, author: Sam));

        FlowResult result = await harness.HandleAsync(Incoming("A2", "A0", senderObjectId: Sam));

        Assert.Equal(FlowOutcome.Silent, result.Outcome);
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(1, harness.Proposals.PendingCount()); // no new proposal
        Assert.Equal(repliesBefore, harness.Transport.Replies.Count);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> ReviewNeverWrites()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();
        int documentCallsBefore = harness.Documents.ReadCount + harness.Documents.WriteCount;

        ReviewResult review = await harness.ReviewAsync(FlowHarness.ClickOn(proposal, by: Other)); // anyone in the thread may review

        Assert.Equal(ReviewOutcome.Posted, review.Outcome);
        SentReply posted = harness.Transport.Replies[^1];
        Assert.Equal(proposal.Thread, posted.Target); // in the same thread
        Assert.Contains("Beta launch: November 3 → November 10", posted.Payload.Text);
        Assert.Contains("Source: “We need to move the beta launch to November 10", posted.Payload.Text); // the sources, quoted
        Assert.Contains($"Launch plan: {InMemoryPlanDocumentStore.WebUrl}", posted.Payload.Text); // the document link
        Assert.Equal(documentCallsBefore, harness.Documents.ReadCount + harness.Documents.WriteCount); // the plan is not touched
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> UnauthorizedClickChangesNothing()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();
        int repliesBefore = harness.Transport.Replies.Count;

        ApprovalResult result = await harness.ApproveAsync(FlowHarness.ClickOn(proposal, by: Other));

        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.NotAnApprover), (result.Outcome, result.Verdict));
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(repliesBefore, harness.Transport.Replies.Count); // no public refusal in the thread
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> ReactionIsNotAnApproval()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();

        // A thumbs-up is an Activity of another kind. The approval flow has no entry point that accepts one:
        // every public way in takes a verified card click, or the claim that only a verified click can produce.
        System.Reflection.MethodInfo[] methods = typeof(ApprovalFlow)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
        Assert.Equal(["Abandon", "ApplyAsync", "ApproveAsync", "Claim"], methods.Select(m => m.Name).Order().ToArray());
        Assert.All(
            methods.SelectMany(m => m.GetParameters()).Select(p => p.ParameterType).Where(t => t != typeof(CancellationToken)),
            t => Assert.True(t == typeof(CardClick) || t == typeof(ApprovalClaim), t.Name));
        Assert.Empty(typeof(ApprovalClaim).GetConstructors()); // no public way to make a claim without Claim(click)

        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> CrossThreadClickIsRefused()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();
        CardClick fromThreadB = new(proposal.ProposalId, Address("B0").Key, Approver, proposal.CardId); // the right person, the wrong thread
        int repliesBefore = harness.Transport.Replies.Count;

        ApprovalResult approve = await harness.ApproveAsync(fromThreadB);
        ReviewResult review = await harness.ReviewAsync(fromThreadB);

        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.WrongThread), (approve.Outcome, approve.Verdict));
        Assert.Equal((ReviewOutcome.Refused, ClickVerdict.WrongThread), (review.Outcome, review.Verdict));
        Assert.Equal(repliesBefore, harness.Transport.Replies.Count); // nothing leaked, in either thread
        Assert.Empty(harness.Transport.Updates);
        Assert.Equal(0, harness.Documents.WriteCount);
        Assert.Equal(ProposalState.Pending, harness.Proposals.StateOf(proposal.ProposalId));
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> DuplicateDeliveryWritesOnce()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();

        ApprovalResult first = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));
        ApprovalResult duplicate = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal(ApprovalOutcome.Written, first.Outcome);
        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.NotPending), (duplicate.Outcome, duplicate.Verdict));
        Assert.Equal(1, harness.Documents.WriteCount);
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> ConcurrentApproversWriteOnce()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();

        ApprovalResult[] results = await Task.WhenAll(
            Task.Run(() => harness.ApproveAsync(FlowHarness.ClickOn(proposal, by: Approver))),
            Task.Run(() => harness.ApproveAsync(FlowHarness.ClickOn(proposal, by: FlowHarness.SecondApprover))));

        Assert.Equal(1, results.Count(r => r.Outcome == ApprovalOutcome.Written));
        Assert.Equal(1, results.Count(r => r.Outcome == ApprovalOutcome.Refused));
        Assert.Equal(1, harness.Documents.WriteCount);
        Assert.Single(harness.Transport.Replies, r => r.Payload.Text.StartsWith(ProposalText.Updated, StringComparison.Ordinal)); // one confirmation, not two
        return Measure.Of(harness, proposal);
    }

    private static async Task<Measure> DocumentEditedByHand()
    {
        (FlowHarness harness, ChangeProposal proposal) = await PendingProposalAsync();
        harness.Documents.EditByHand([("Beta launch", "November 5"), ("Pilot regions", "3")]); // someone edits in Word

        ApprovalResult click = await harness.ApproveAsync(FlowHarness.ClickOn(proposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.DocumentChanged), (click.Outcome, click.Reason));
        Assert.Equal(0, harness.Documents.WriteCount);

        // "newProposal: only on request": the same old decision is not proposed again by itself...
        harness.Threads.Append(ThreadAKey, Message("A2", "Thanks everyone.", 1, author: Alex));
        FlowResult passive = await harness.HandleAsync(Incoming("A2", "A0", senderObjectId: Alex));
        Assert.Equal(FlowOutcome.Silent, passive.Outcome);
        Assert.Equal(0, harness.Proposals.PendingCount());

        // ...but a mention asks for it, and the new proposal starts from what the document says now.
        harness.Threads.Append(ThreadAKey, Message("A3", "@PlanSync please check this thread again.", 0, author: Sam));
        FlowResult onRequest = await harness.HandleAsync(Incoming("A3", "A0", mention: true, senderObjectId: Sam));
        Assert.Equal(FlowOutcome.Proposal, onRequest.Outcome);
        Assert.Equal("November 5", onRequest.Proposal!.Changes[0].Current);
        Assert.Equal(0, harness.Documents.WriteCount);
        return Measure.Of(harness, onRequest.Proposal);
    }

    private static async Task<Measure> SourceEditedOrDeleted()
    {
        (FlowHarness edited, ChangeProposal editedProposal) = await PendingProposalAsync();
        edited.Threads.Edit(ThreadAKey, "A0", "We need to move the beta launch to November 17. The pilot will be limited to two regions.", "2");

        ApprovalResult afterEdit = await edited.ApproveAsync(FlowHarness.ClickOn(editedProposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.SourceChanged), (afterEdit.Outcome, afterEdit.Reason));
        Assert.Equal(0, edited.Documents.WriteCount);

        (FlowHarness deleted, ChangeProposal deletedProposal) = await PendingProposalAsync();
        deleted.Threads.Delete(ThreadAKey, "A0");

        ApprovalResult afterDelete = await deleted.ApproveAsync(FlowHarness.ClickOn(deletedProposal));

        Assert.Equal((ApprovalOutcome.Invalidated, InvalidationReason.SourceChanged), (afterDelete.Outcome, afterDelete.Reason));
        Assert.Equal(0, deleted.Documents.WriteCount);
        return Measure.Of(edited, editedProposal) + Measure.Of(deleted, deletedProposal);
    }

    private static async Task<Measure> TwoThreadsSameVersion()
    {
        (FlowHarness harness, ChangeProposal proposalA) = await PendingProposalAsync();

        // Thread C, in the same channel, proposes a different change against the same version of the document.
        ThreadKey threadC = Address("C0").Key;
        harness.Threads.Set(threadC,
        [
            Message("C0", "We need to move the beta launch to November 12.", 4, root: true, author: Alex),
            Message("C1", "Agreed.", 2, author: Sam),
        ]);
        FlowResult proposedInC = await harness.HandleAsync(Incoming("C1", "C0", senderObjectId: Sam));
        Assert.Equal(FlowOutcome.Proposal, proposedInC.Outcome);
        ChangeProposal proposalC = proposedInC.Proposal!;
        Assert.Equal(proposalA.DocumentVersion, proposalC.DocumentVersion);

        ApprovalResult approvedA = await harness.ApproveAsync(FlowHarness.ClickOn(proposalA));
        ApprovalResult approvedC = await harness.ApproveAsync(FlowHarness.ClickOn(proposalC));

        Assert.Equal(ApprovalOutcome.Written, approvedA.Outcome);
        Assert.Equal((ApprovalOutcome.Refused, ClickVerdict.NotPending), (approvedC.Outcome, approvedC.Verdict));
        Assert.Equal(InvalidationReason.DocumentChanged, harness.Proposals.ReasonOf(proposalC.ProposalId));
        Assert.Equal(1, harness.Documents.WriteCount);

        // No lost update: the document holds what thread A approved, and nothing of thread C.
        PlanDocumentSnapshot after = await harness.Documents.ReadAsync(harness.Binding, CancellationToken.None);
        Assert.Equal(["November 10", "2"], after.Fields.Select(f => f.RawValue));
        return Measure.Of(harness, proposalA);
    }
}
