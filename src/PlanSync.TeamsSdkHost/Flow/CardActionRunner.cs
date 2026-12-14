using PlanSync.Contracts;
using PlanSync.Modules.Approval;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// The answer to a click, shown ONLY to the person who clicked (an Adaptive Card "message" response). Never posted in the thread.
/// </summary>
/// <param name="Code">Content-free code for logs and counters ("Claimed", "Refused.NotAnApprover"...).</param>
/// <param name="ThreadTag">The thread's tag when the click is in scope (null otherwise).</param>
public sealed record CardActionAnswer(string Message, string Code, string? ThreadTag = null);

/// <summary>What the background part of a click did. Codes, tags and numbers only: safe to log.</summary>
/// <param name="ActorTag">Pseudonymous tag of the approver (never the object ID, never a name). Null for a review.</param>
public sealed record CardRun(
    string ThreadTag,
    CardVerb Verb,
    string Outcome,
    TimeSpan Duration,
    string? Error,
    string? ActorTag,
    string Counters);

/// <summary>
/// P8: what happens to a card click, from the Teams handler's point of view.
/// <code>
///   in the turn (milliseconds, no Graph, no model)
///     1. allow-list        the click's tenant, team and channel are the binding's     otherwise: "not available here"
///     2. Review            ReviewFlow.Request: right thread and card, first click      -> queue PostAsync
///        Approve           ApprovalFlow.Claim: thread, card, approver, state, switch   -> queue ApplyAsync
///     3. answer            a private message to the clicker, at once
///   in the background, in the thread's queue (after any analysis already running there)
///     4. ReviewFlow.PostAsync or ApprovalFlow.ApplyAsync
/// </code>
/// A click never waits for Graph, the model or Word: Teams gets its answer within its deadline, and the thread sees the
/// result through the card (updated for everyone) and the replies.
/// </summary>
public sealed class CardActionRunner(
    PlanBinding binding,
    ThreadWorkQueue queue,
    ApprovalFlow approvals,
    ReviewFlow reviews,
    TimeProvider time,
    Action<CardRun> onRun)
{
    public DeliveryCounters Counters { get; } = new();

    public CardActionAnswer Handle(CardAction action)
    {
        ThreadKey thread = action.Click.Thread;
        bool inScope = string.Equals(thread.TenantId, binding.TenantId, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(thread.TeamId, binding.TeamId, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(thread.ChannelId, binding.ChannelId, StringComparison.Ordinal);
        if (!inScope)
        {
            Counters.Count("card.OutOfScope");
            return new CardActionAnswer(ProposalText.NotAvailableHere, "OutOfScope");
        }

        string tag = ThreadTags.Of(thread);
        return action.Verb == CardVerb.Approve ? Approve(action.Click, tag) : Review(action.Click, tag);
    }

    private CardActionAnswer Approve(CardClick click, string tag)
    {
        ClaimResult claimed = approvals.Claim(click);
        if (claimed.Claim is not { } claim)
        {
            ApprovalResult stop = claimed.Stop!;
            (string message, string code) = stop.Outcome == ApprovalOutcome.WritesDisabled
                ? (ProposalText.ApproveUnavailable, nameof(ApprovalOutcome.WritesDisabled))
                : (ProposalText.Refusal(stop.Verdict!.Value), $"Refused.{stop.Verdict}");
            return Answer("approve", message, code, tag);
        }

        string actor = ThreadTags.OfPerson(click.ClickerObjectId!);
        QueueAdmission admission;
        try
        {
            admission = queue.Enqueue(
                claim.Proposal.Thread.Key,
                ct => RunAsync(CardVerb.Approve, tag, actor, async () => (await approvals.ApplyAsync(claim, ct)).Outcome.ToString()));
        }
        catch
        {
            approvals.Abandon(claim); // the queue is gone (shutdown): the proposal goes back to Pending, nothing was written
            throw;
        }

        if (admission is QueueAdmission.QueueFull or QueueAdmission.Stopping)
        {
            approvals.Abandon(claim);
            return Answer("approve", ProposalText.Busy, admission.ToString(), tag);
        }

        return Answer("approve", ProposalText.ApprovalReceived, "Claimed", tag);
    }

    private CardActionAnswer Review(CardClick click, string tag)
    {
        ReviewRequest request = reviews.Request(click);
        if (request.Proposal is not { } proposal)
        {
            return request.Stop == ReviewOutcome.AlreadyRequested
                ? Answer("review", ProposalText.ReviewAlreadyPosted, nameof(ReviewOutcome.AlreadyRequested), tag)
                : Answer("review", ProposalText.ReviewRefusal(request.Verdict), $"Refused.{request.Verdict}", tag);
        }

        QueueAdmission admission;
        try
        {
            admission = queue.Enqueue(
                proposal.Thread.Key,
                ct => RunAsync(CardVerb.Review, tag, null, async () => (await reviews.PostAsync(proposal, ct)).Outcome.ToString()));
        }
        catch
        {
            reviews.Abandon(proposal);
            throw;
        }

        if (admission is QueueAdmission.QueueFull or QueueAdmission.Stopping)
        {
            reviews.Abandon(proposal);
            return Answer("review", ProposalText.Busy, admission.ToString(), tag);
        }

        return Answer("review", ProposalText.ReviewPosting, "Requested", tag);
    }

    private CardActionAnswer Answer(string verb, string message, string code, string tag)
    {
        Counters.Count($"{verb}.{code}");
        return new CardActionAnswer(message, code, tag);
    }

    private async Task RunAsync(CardVerb verb, string tag, string? actor, Func<Task<string>> work)
    {
        long started = time.GetTimestamp();
        string outcome;
        string? error = null;
        try
        {
            outcome = await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            outcome = "Failed";
            error = e.GetType().Name;
        }

        Counters.Count($"run.{verb}.{outcome}");
        onRun(new CardRun(tag, verb, outcome, time.GetElapsedTime(started), error, actor, Counters.Snapshot()));
    }
}
