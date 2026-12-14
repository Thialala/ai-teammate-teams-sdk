using System.Collections.Immutable;
using System.Security.Cryptography;
using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

/// <summary>Why a proposal stopped being approvable. It is shown to people and counted in the measurements.</summary>
public enum InvalidationReason
{
    /// <summary>A message used as evidence was edited or deleted.</summary>
    SourceChanged,

    /// <summary>Participants cancelled the decision in the thread.</summary>
    Withdrawn,

    /// <summary>Participants now disagree on the value.</summary>
    Conflicting,

    /// <summary>The Word file is no longer the version the proposal was compared with.</summary>
    DocumentChanged,

    /// <summary>A newer, different proposal replaced it in the same thread.</summary>
    Superseded,

    /// <summary>The document refused the write (protected, locked or no access).</summary>
    WriteRefused,

    /// <summary>On a second look, the thread no longer leads to exactly these changes.</summary>
    NoLongerSupported,

    /// <summary>The proposal could not be posted to the thread, so nobody ever saw it.</summary>
    NotPublished,
}

public enum RegistrationOutcome
{
    Created,

    /// <summary>The same changes against the same document version are already proposed or applied in this thread.</summary>
    Duplicate,
}

/// <param name="Proposal">The new proposal, or the existing one when the outcome is <see cref="RegistrationOutcome.Duplicate"/>.</param>
/// <param name="Superseded">The pending proposal this one replaced, if any.</param>
public sealed record Registration(RegistrationOutcome Outcome, ChangeProposal Proposal, ChangeProposal? Superseded);

/// <summary>
/// The trusted, server-side memory of proposals. A card only carries a reference to an entry of this store.
/// (In memory for the pilot: a restart makes pending cards inert, which is the safe failure. See the ADR.)
///
/// Every state change happens under one lock, and moving from Pending to Applying (<see cref="TryClaim"/>) is atomic:
/// that single step is what guarantees one write for a duplicate delivery or two simultaneous approvers.
/// </summary>
public sealed class ProposalStore(TimeProvider time, TimeSpan timeToLive)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = [];

    private sealed class Entry(ChangeProposal proposal)
    {
        public ChangeProposal Proposal { get; set; } = proposal;

        public ProposalState State { get; set; } = ProposalState.Pending;

        public InvalidationReason? Reason { get; set; }

        public void Set(ProposalState state, InvalidationReason? reason)
        {
            State = state;
            Reason = reason;
        }
    }

    /// <summary>
    /// Registers a proposal for <paramref name="changes"/> unless the same change set already exists in this thread.
    /// A different proposal still pending in the same thread is replaced: only the latest can be approved.
    /// </summary>
    public Registration TryCreate(
        ThreadAddress thread,
        PlanDocumentSnapshot plan,
        ImmutableArray<PlanChange> changes,
        IReadOnlyCollection<ThreadMessage> window,
        string changeSetKey)
    {
        lock (gate)
        {
            ExpireOverdue();

            Entry? same = entries.Values.FirstOrDefault(e => e.Proposal.Thread.Key.Equals(thread.Key)
                                                            && e.Proposal.ChangeSetKey == changeSetKey
                                                            && e.State is ProposalState.Pending or ProposalState.Applying or ProposalState.Applied);
            if (same is not null)
            {
                return new Registration(RegistrationOutcome.Duplicate, same.Proposal, null);
            }

            Entry? pending = entries.Values.FirstOrDefault(e => e.Proposal.Thread.Key.Equals(thread.Key) && e.State == ProposalState.Pending);
            pending?.Set(ProposalState.Invalidated, InvalidationReason.Superseded);

            DateTimeOffset now = time.GetUtcNow();
            ChangeProposal proposal = new(
                ProposalId: Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                Thread: thread,
                CardId: null,
                DriveId: plan.DriveId,
                ItemId: plan.ItemId,
                DocumentVersion: plan.VersionId,
                EvidenceRevisions: EvidenceRevisions(changes, window),
                Changes: changes,
                ChangeSetKey: changeSetKey,
                CreatedAt: now,
                ExpiresAt: now + timeToLive,
                DocumentUrl: plan.WebUrl);

            entries[proposal.ProposalId] = new Entry(proposal);
            return new Registration(RegistrationOutcome.Created, proposal, pending?.Proposal);
        }
    }

    /// <summary>Remembers the ID of the card message once it is posted (needed later to update that same card).</summary>
    public void AttachCard(string proposalId, string cardId)
    {
        lock (gate)
        {
            if (entries.TryGetValue(proposalId, out Entry? entry))
            {
                entry.Proposal = entry.Proposal with { CardId = cardId };
            }
        }
    }

    public ChangeProposal? Find(string proposalId)
    {
        lock (gate)
        {
            return entries.TryGetValue(proposalId, out Entry? entry) ? entry.Proposal : null;
        }
    }

    public ProposalState? StateOf(string proposalId)
    {
        lock (gate)
        {
            ExpireOverdue();
            return entries.TryGetValue(proposalId, out Entry? entry) ? entry.State : null;
        }
    }

    public InvalidationReason? ReasonOf(string proposalId)
    {
        lock (gate)
        {
            return entries.TryGetValue(proposalId, out Entry? entry) ? entry.Reason : null;
        }
    }

    public IReadOnlyList<ChangeProposal> PendingIn(ThreadKey thread)
    {
        lock (gate)
        {
            ExpireOverdue();
            return [.. entries.Values.Where(e => e.State == ProposalState.Pending && e.Proposal.Thread.Key.Equals(thread)).Select(e => e.Proposal)];
        }
    }

    public int PendingCount()
    {
        lock (gate)
        {
            ExpireOverdue();
            return entries.Values.Count(e => e.State == ProposalState.Pending);
        }
    }

    /// <summary>
    /// Pending → Applying, for exactly one caller. Everyone else (a duplicate delivery, a second approver)
    /// gets false and must not write.
    /// </summary>
    public bool TryClaim(string proposalId)
    {
        lock (gate)
        {
            ExpireOverdue();
            if (entries.TryGetValue(proposalId, out Entry? entry) && entry.State == ProposalState.Pending)
            {
                entry.Set(ProposalState.Applying, null);
                return true;
            }

            return false;
        }
    }

    public void MarkApplied(string proposalId)
    {
        lock (gate)
        {
            if (entries.TryGetValue(proposalId, out Entry? entry) && entry.State == ProposalState.Applying)
            {
                entry.Set(ProposalState.Applied, null);
            }
        }
    }

    /// <summary>
    /// Applying → Pending, for a claim that could not be completed because nothing was written and nothing is wrong
    /// with the proposal (for example the model was unreachable during the last check). The approver may click again.
    /// </summary>
    public void Release(string proposalId)
    {
        lock (gate)
        {
            if (entries.TryGetValue(proposalId, out Entry? entry) && entry.State == ProposalState.Applying)
            {
                entry.Set(ProposalState.Pending, null);
            }
        }
    }

    /// <summary>Pending or Applying → Invalidated. An applied proposal is history and cannot be invalidated. Only the owner of the claim (the approval flow) should call this for an Applying proposal.</summary>
    public bool Invalidate(string proposalId, InvalidationReason reason)
    {
        lock (gate)
        {
            if (entries.TryGetValue(proposalId, out Entry? entry) && entry.State is ProposalState.Pending or ProposalState.Applying)
            {
                entry.Set(ProposalState.Invalidated, reason);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Pending → Invalidated, and nothing else. This is what a thread event uses: it must never overwrite a proposal
    /// that an approver has just claimed, because that approval continues (and is re-verified) on its own.
    /// </summary>
    public bool InvalidatePending(string proposalId, InvalidationReason reason)
    {
        lock (gate)
        {
            if (entries.TryGetValue(proposalId, out Entry? entry) && entry.State == ProposalState.Pending)
            {
                entry.Set(ProposalState.Invalidated, reason);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// After a write, every other pending proposal made against the same file is stale (the file changed): its card is
    /// closed at once. A proposal already being applied is not touched here; its own write is refused by the document
    /// store, which writes one file at a time and checks the version first.
    /// </summary>
    public IReadOnlyList<ChangeProposal> InvalidateOthersOnSameDocument(string appliedProposalId)
    {
        lock (gate)
        {
            ChangeProposal applied = entries[appliedProposalId].Proposal;
            List<ChangeProposal> stale = [];

            foreach (Entry entry in entries.Values.Where(e => e.State == ProposalState.Pending
                                                              && e.Proposal.ProposalId != appliedProposalId
                                                              && e.Proposal.DriveId == applied.DriveId
                                                              && e.Proposal.ItemId == applied.ItemId))
            {
                entry.Set(ProposalState.Invalidated, InvalidationReason.DocumentChanged);
                stale.Add(entry.Proposal);
            }

            return stale;
        }
    }

    /// <summary>Messages that were already evidence of an earlier proposal of this thread (applied or not).</summary>
    public IReadOnlySet<string> EvidenceUsedIn(ThreadKey thread)
    {
        lock (gate)
        {
            return entries.Values
                .Where(e => e.Proposal.Thread.Key.Equals(thread))
                .SelectMany(e => e.Proposal.EvidenceRevisions.Select(r => r[..r.IndexOf('=')]))
                .ToHashSet();
        }
    }

    private void ExpireOverdue()
    {
        DateTimeOffset now = time.GetUtcNow();
        foreach (Entry entry in entries.Values.Where(e => e.State == ProposalState.Pending && e.Proposal.ExpiresAt <= now))
        {
            entry.Set(ProposalState.Expired, null);
        }
    }

    /// <summary>"messageId=revision" for every message that supports a change, so an edit or deletion is detectable later.</summary>
    private static ImmutableArray<string> EvidenceRevisions(ImmutableArray<PlanChange> changes, IReadOnlyCollection<ThreadMessage> window)
    {
        Dictionary<string, string> revisionById = window.ToDictionary(m => m.Id, m => m.Revision);
        return
        [
            .. changes
                .SelectMany(c => c.SourceMessageIds.Concat(c.ConfirmationMessageIds))
                .Distinct()
                .Select(id => $"{id}={revisionById[id]}"),
        ];
    }
}
