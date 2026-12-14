using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Decisions;
using PlanSync.TeamsSdkHost.Flow;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests.Support;

/// <summary>
/// The whole application core wired with fakes: the real flows, the real stores of proposals, the real .docx reader and
/// writer, and in-memory stand-ins for Graph, Teams and the model. Everything is local and deterministic.
/// This is the "composition root" of the offline tests; the real one (P3 onwards) swaps the fakes for the real adapters.
/// </summary>
public sealed class FlowHarness
{
    public const string SecondApprover = "oid-approver-2";

    private FlowHarness(PlanSyncOptions options, PlanBinding binding, IDecisionExtractor extractor)
    {
        Options = options;
        Binding = binding;
        Extractor = new CountingExtractor(extractor);
        Clock = new ManualTimeProvider(Now);
        Proposals = new ProposalStore(Clock, options.ProposalTimeToLive);

        ThreadAnalysisStep analysis = new(options, Threads, Extractor, Clock);
        Decisions = new ThreadDecisionFlow(options, binding, analysis, Documents, Proposals, Transport);
        Approvals = new ApprovalFlow(options, binding, analysis, Documents, Proposals, Transport, Clock);
        Reviews = new ReviewFlow(analysis, Proposals, Transport);
    }

    public PlanSyncOptions Options { get; }

    public PlanBinding Binding { get; }

    public FakeThreadStore Threads { get; } = new();

    public InMemoryPlanDocumentStore Documents { get; } = new();

    public RecordingReplyTransport Transport { get; } = new();

    public CountingExtractor Extractor { get; }

    public ManualTimeProvider Clock { get; }

    public ProposalStore Proposals { get; }

    public ThreadDecisionFlow Decisions { get; }

    public ApprovalFlow Approvals { get; }

    public ReviewFlow Reviews { get; }

    /// <summary>Calls the real app would make to Graph: thread reads, document reads, document writes.</summary>
    public int GraphCalls => Threads.ReadCount + Documents.ReadCount + Documents.WriteCount;

    /// <param name="passive">True: every message may be analysed (the pilot's passive mode). False: only a mention starts analysis.</param>
    /// <param name="writesEnabled">The write kill switch. Off means proposal-only.</param>
    public static FlowHarness Create(bool passive, bool writesEnabled = true, IDecisionExtractor? extractor = null)
    {
        PlanSyncOptions options = new()
        {
            RequireMention = !passive,
            PassiveProcessingEnabled = passive,
            WritesEnabled = writesEnabled,
        };
        PlanBinding binding = new(TenantId, TeamId, ChannelId, DriveId, ItemId, [Approver, SecondApprover]);

        return new FlowHarness(options, binding, extractor ?? new RuleBasedExtractor());
    }

    public Task<FlowResult> HandleAsync(IncomingMessage message) => Decisions.HandleAsync(message, CancellationToken.None);

    public Task<ApprovalResult> ApproveAsync(CardClick click) => Approvals.ApproveAsync(click, CancellationToken.None);

    public Task<ReviewResult> ReviewAsync(CardClick click) => Reviews.ReviewAsync(click, CancellationToken.None);

    /// <summary>
    /// The click a person makes on the ORIGINAL card of <paramref name="proposal"/>, in the thread where the card lives.
    /// The display name is only shown on the approved card.
    /// </summary>
    public static CardClick ClickOn(ChangeProposal proposal, string? by = Approver)
        => new(proposal.ProposalId, proposal.Thread.Key, by, proposal.CardId, by is null ? null : $"Person {by}");
}
