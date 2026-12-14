using System.Collections.Immutable;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Tests.Support;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// The approval rules: who may click, what a proposal can become, and the guarantee that an approval writes at most once.
/// </summary>
public class ApprovalTests
{
    private static readonly TimeSpan TimeToLive = TimeSpan.FromHours(24);

    private static readonly PlanDocumentSnapshot Plan = new(
        DriveId, ItemId, "v1",
        [new PlanField("beta-launch", "Beta launch", "November 3"), new PlanField("pilot-regions", "Pilot regions", "3")]);

    private static readonly ImmutableArray<PlanChange> Changes =
    [
        new("beta-launch", "Beta launch", "November 3", "November 10", ["A0"], ["A1"]),
        new("pilot-regions", "Pilot regions", "3", "2", ["A0"], ["A1"]),
    ];

    private static readonly ThreadMessage[] Window =
    [
        Message("A0", "We need to move the beta launch to November 10.", 10, root: true, revision: "r0"),
        Message("A1", "Agreed.", 5, author: Sam, revision: "r1"),
    ];

    private readonly ManualTimeProvider clock = new(Now);

    private ProposalStore NewStore() => new(clock, TimeToLive);

    private static Registration Create(ProposalStore store, string root = "A0", string key = "key-1", PlanDocumentSnapshot? plan = null)
        => store.TryCreate(Address(root), plan ?? Plan, Changes, Window, key);

    private static CardClick Click(ChangeProposal proposal, string? by = Approver, ThreadKey? thread = null, string? card = null)
        => new(proposal.ProposalId, thread ?? proposal.Thread.Key, by, card ?? proposal.CardId);

    /// <summary>The proposal once its card is in the thread (the verifier needs the original card's message ID).</summary>
    private static ChangeProposal OnCard(ChangeProposal proposal) => proposal with { CardId = "card-1" };

    // ---- ProposalStore: creation -----------------------------------------------------------------

    [Fact]
    public void A_new_proposal_records_the_document_version_the_evidence_revisions_and_an_expiry()
    {
        ProposalStore store = NewStore();

        Registration registration = Create(store);

        Assert.Equal(RegistrationOutcome.Created, registration.Outcome);
        ChangeProposal proposal = registration.Proposal;
        Assert.Equal("v1", proposal.DocumentVersion);
        Assert.Equal(["A0=r0", "A1=r1"], proposal.EvidenceRevisions.ToArray());
        Assert.Equal(Now + TimeToLive, proposal.ExpiresAt);
        Assert.Null(proposal.CardId);
        Assert.Equal(ProposalState.Pending, store.StateOf(proposal.ProposalId));
    }

    [Fact]
    public void Attaching_the_card_id_keeps_the_rest_of_the_proposal()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;

        store.AttachCard(proposal.ProposalId, "card-1");

        Assert.Equal("card-1", store.Find(proposal.ProposalId)!.CardId);
        Assert.Equal(proposal.ChangeSetKey, store.Find(proposal.ProposalId)!.ChangeSetKey);
    }

    [Fact]
    public void The_same_change_set_in_the_same_thread_is_a_duplicate()
    {
        ProposalStore store = NewStore();
        ChangeProposal first = Create(store).Proposal;

        Registration again = Create(store);

        Assert.Equal(RegistrationOutcome.Duplicate, again.Outcome);
        Assert.Equal(first.ProposalId, again.Proposal.ProposalId);
        Assert.Equal(1, store.PendingCount());
    }

    [Fact]
    public void A_different_change_set_replaces_the_pending_proposal_of_the_thread()
    {
        ProposalStore store = NewStore();
        ChangeProposal old = Create(store, key: "key-1").Proposal;

        Registration newer = Create(store, key: "key-2");

        Assert.Equal(RegistrationOutcome.Created, newer.Outcome);
        Assert.Equal(old.ProposalId, newer.Superseded!.ProposalId);
        Assert.Equal(ProposalState.Invalidated, store.StateOf(old.ProposalId));
        Assert.Equal(InvalidationReason.Superseded, store.ReasonOf(old.ProposalId));
        Assert.Equal(1, store.PendingCount());
    }

    [Fact]
    public void An_invalidated_or_expired_proposal_can_be_proposed_again()
    {
        ProposalStore store = NewStore();
        ChangeProposal first = Create(store).Proposal;
        store.Invalidate(first.ProposalId, InvalidationReason.Withdrawn);
        Assert.Equal(RegistrationOutcome.Created, Create(store).Outcome);

        clock.Advance(TimeToLive + TimeSpan.FromSeconds(1)); // the second one expires
        Assert.Equal(RegistrationOutcome.Created, Create(store).Outcome);
    }

    [Fact]
    public void Proposals_of_different_threads_do_not_interfere()
    {
        ProposalStore store = NewStore();

        Registration a = Create(store, root: "A0");
        Registration c = Create(store, root: "C0");

        Assert.Equal(RegistrationOutcome.Created, c.Outcome);
        Assert.Null(c.Superseded);
        Assert.Equal(2, store.PendingCount());
        Assert.Single(store.PendingIn(a.Proposal.Thread.Key));
    }

    // ---- ProposalStore: life cycle ---------------------------------------------------------------

    [Fact]
    public void A_pending_proposal_expires_lazily()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;

        clock.Advance(TimeToLive - TimeSpan.FromSeconds(1));
        Assert.Equal(ProposalState.Pending, store.StateOf(proposal.ProposalId));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ProposalState.Expired, store.StateOf(proposal.ProposalId));
        Assert.False(store.TryClaim(proposal.ProposalId));
    }

    [Fact]
    public void Only_a_pending_proposal_can_be_claimed_and_only_once()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;

        Assert.True(store.TryClaim(proposal.ProposalId));
        Assert.False(store.TryClaim(proposal.ProposalId));
        Assert.Equal(ProposalState.Applying, store.StateOf(proposal.ProposalId));

        store.MarkApplied(proposal.ProposalId);
        Assert.Equal(ProposalState.Applied, store.StateOf(proposal.ProposalId));
        Assert.False(store.TryClaim(proposal.ProposalId));
        Assert.False(store.Invalidate(proposal.ProposalId, InvalidationReason.SourceChanged)); // history stays history
    }

    [Fact]
    public void A_thread_event_can_invalidate_a_pending_proposal_but_never_one_an_approver_has_claimed()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;
        Assert.True(store.TryClaim(proposal.ProposalId));

        Assert.False(store.InvalidatePending(proposal.ProposalId, InvalidationReason.SourceChanged));
        Assert.Equal(ProposalState.Applying, store.StateOf(proposal.ProposalId)); // the approval goes on and is re-verified by its owner

        store.MarkApplied(proposal.ProposalId);
        Assert.Equal(ProposalState.Applied, store.StateOf(proposal.ProposalId));
    }

    [Fact]
    public void A_pending_proposal_is_invalidated_by_a_thread_event()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;

        Assert.True(store.InvalidatePending(proposal.ProposalId, InvalidationReason.Withdrawn));

        Assert.Equal(ProposalState.Invalidated, store.StateOf(proposal.ProposalId));
        Assert.Equal(InvalidationReason.Withdrawn, store.ReasonOf(proposal.ProposalId));
    }

    [Fact]
    public async Task Sixty_four_simultaneous_claims_produce_exactly_one_winner()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;

        bool[] results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => store.TryClaim(proposal.ProposalId))));

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public void A_write_makes_every_other_pending_proposal_on_the_same_file_stale()
    {
        ProposalStore store = NewStore();
        ChangeProposal a = Create(store, root: "A0", key: "key-a").Proposal;
        ChangeProposal c = Create(store, root: "C0", key: "key-c").Proposal;
        ChangeProposal otherFile = Create(store, root: "D0", key: "key-d", plan: Plan with { ItemId = "item-2" }).Proposal;

        store.TryClaim(a.ProposalId);
        store.MarkApplied(a.ProposalId);
        IReadOnlyList<ChangeProposal> stale = store.InvalidateOthersOnSameDocument(a.ProposalId);

        Assert.Equal([c.ProposalId], stale.Select(p => p.ProposalId));
        Assert.Equal(InvalidationReason.DocumentChanged, store.ReasonOf(c.ProposalId));
        Assert.Equal(ProposalState.Pending, store.StateOf(otherFile.ProposalId));
    }

    [Fact]
    public void Evidence_used_by_earlier_proposals_is_remembered_per_thread()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = Create(store).Proposal;
        store.Invalidate(proposal.ProposalId, InvalidationReason.DocumentChanged);

        Assert.Equal(["A0", "A1"], store.EvidenceUsedIn(proposal.Thread.Key).Order());
        Assert.Empty(store.EvidenceUsedIn(Address("C0").Key));
    }

    // ---- ClickVerifier ---------------------------------------------------------------------------

    [Fact]
    public void An_approver_clicking_in_the_right_thread_is_allowed()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = OnCard(Create(store).Proposal);

        Assert.Equal(
            ClickVerdict.Allowed,
            ClickVerifier.VerifyApprove(Binding, proposal, store.StateOf(proposal.ProposalId), Click(proposal)));
    }

    [Theory]
    [InlineData(Other)] // someone who is not named
    [InlineData(null)] // no identity at all
    [InlineData("OID-APPROVER-WITH-OTHER-NAME")]
    public void Only_a_named_approver_can_approve(string? clicker)
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = OnCard(Create(store).Proposal);

        Assert.Equal(
            ClickVerdict.NotAnApprover,
            ClickVerifier.VerifyApprove(Binding, proposal, ProposalState.Pending, Click(proposal, by: clicker)));
    }

    [Fact]
    public void Approver_ids_are_compared_without_regard_to_case()
    {
        ChangeProposal proposal = OnCard(Create(NewStore()).Proposal);

        Assert.Equal(
            ClickVerdict.Allowed,
            ClickVerifier.VerifyApprove(Binding, proposal, ProposalState.Pending, Click(proposal, by: Approver.ToUpperInvariant())));
    }

    [Fact]
    public void A_click_from_another_thread_is_refused_even_for_an_approver()
    {
        ProposalStore store = NewStore();
        ChangeProposal proposal = OnCard(Create(store, root: "A0").Proposal);
        ThreadKey otherThread = Address("B0").Key;

        Assert.Equal(ClickVerdict.WrongThread, ClickVerifier.VerifyApprove(Binding, proposal, ProposalState.Pending, Click(proposal, thread: otherThread)));
        Assert.Equal(ClickVerdict.WrongThread, ClickVerifier.VerifyReview(proposal, Click(proposal, thread: otherThread)));
    }

    [Fact]
    public void An_unknown_proposal_is_inert()
        => Assert.Equal(
            ClickVerdict.UnknownProposal,
            ClickVerifier.VerifyApprove(Binding, null, null, new CardClick("nope", Address().Key, Approver, "card-1")));

    [Theory]
    [InlineData("card-2")] // the same button data, copied into another message of the same thread
    [InlineData(null)] // Teams said nothing about which message was clicked
    public void Only_the_original_card_counts_even_in_the_right_thread(string? clickedCard)
    {
        ChangeProposal proposal = OnCard(Create(NewStore()).Proposal);
        CardClick click = Click(proposal) with { CardMessageId = clickedCard };

        Assert.Equal(ClickVerdict.WrongCard, ClickVerifier.VerifyApprove(Binding, proposal, ProposalState.Pending, click));
        Assert.Equal(ClickVerdict.WrongCard, ClickVerifier.VerifyReview(proposal, click));
    }

    [Fact]
    public void A_proposal_whose_card_was_never_posted_cannot_be_clicked()
    {
        ChangeProposal proposal = Create(NewStore()).Proposal; // no CardId yet

        Assert.Equal(ClickVerdict.WrongCard, ClickVerifier.VerifyApprove(Binding, proposal, ProposalState.Pending, Click(proposal, card: "card-1")));
    }

    [Theory]
    [InlineData(ProposalState.Expired, ClickVerdict.Expired)]
    [InlineData(ProposalState.Applying, ClickVerdict.NotPending)]
    [InlineData(ProposalState.Applied, ClickVerdict.NotPending)]
    [InlineData(ProposalState.Invalidated, ClickVerdict.NotPending)]
    public void A_proposal_that_is_no_longer_pending_cannot_be_approved(ProposalState state, ClickVerdict expected)
    {
        ChangeProposal proposal = OnCard(Create(NewStore()).Proposal);

        Assert.Equal(expected, ClickVerifier.VerifyApprove(Binding, proposal, state, Click(proposal)));
    }

    [Fact]
    public void A_non_approver_learns_nothing_about_the_state_of_a_proposal()
    {
        ChangeProposal proposal = OnCard(Create(NewStore()).Proposal);

        Assert.All(
            new[] { ProposalState.Expired, ProposalState.Applied, ProposalState.Invalidated },
            state => Assert.Equal(ClickVerdict.NotAnApprover, ClickVerifier.VerifyApprove(Binding, proposal, state, Click(proposal, by: Other))));
    }

    [Fact]
    public void Review_needs_only_the_right_thread()
    {
        ChangeProposal proposal = OnCard(Create(NewStore()).Proposal);

        Assert.Equal(ClickVerdict.Allowed, ClickVerifier.VerifyReview(proposal, Click(proposal, by: Other)));
    }

    // ---- ProposalText ----------------------------------------------------------------------------

    [Theory]
    [InlineData(1, "I found one difference between this discussion and the launch plan.")]
    [InlineData(2, "I found two differences between this discussion and the launch plan.")]
    [InlineData(12, "I found 12 differences between this discussion and the launch plan.")]
    public void The_announcement_counts_the_differences(int count, string expected)
        => Assert.Equal(expected, ProposalText.Announcement(count));

    [Fact]
    public void Change_lines_and_citations_come_from_verified_data()
    {
        Assert.Equal(["Beta launch: November 3 → November 10", "Pilot regions: 3 → 2"], ProposalText.ChangeLines(Changes).ToArray());
        Assert.Equal(["A0", "A1"], ProposalText.CitedMessageIds(Changes).ToArray());
    }
}
