// The Teams plan API is experimental (ADR 0002): the diagnostic is acknowledged here, in the only file that uses it.
#pragma warning disable ExperimentalTeamsPlan

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core;
using PlanSync.Contracts;

namespace PlanSync.Modules.Progress;

/// <summary>
/// <see cref="IProgressPlan"/> on top of the Teams SDK plan (<c>Microsoft.Teams.Apps.Plan</c>, public preview).
///
/// How a plan is bound (docs: "Plans and steps for Teams agents", ADR 0011):
///   - created IN the turn from the message's context (<see cref="FromContext"/>), then driven from the background run;
///   - rebuilt with ONLY the conversation route and the triggering message ID: no chat reply-chain binding on a channel plan.
///     In a channel, the conversation route already names the thread, so the answer lands under its root (L2);
///   - the steps appear under the triggering message; the answer closes the plan ("Completed steps").
///
/// Every call translates Teams' 409 <c>PlanConflict</c> (someone pressed Stop, or the plan is already over) into
/// <see cref="ProgressStoppedException"/>. Nothing here retries.
/// </summary>
public sealed class SdkProgressPlan : IProgressPlan
{
    private readonly Plan plan;

    private SdkProgressPlan(Plan plan) => this.plan = plan;

    /// <summary>
    /// The plan for <paramref name="message"/>, built from its turn context. Called in the turn (the context's scoped API
    /// client carries the authenticated service URL); the plan itself sends nothing until the background run starts it.
    /// When the context's route does not belong to the message's validated channel and message, the indicator is refused
    /// and the run falls back to listing the steps in its answer.
    /// </summary>
    public static IProgressPlan FromContext(Context<MessageActivity> context, IncomingMessage message)
    {
        Plan fromContext;
        try
        {
            fromContext = Plan.CreateFromContext(context);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return new UnavailableProgressPlan("The plan could not be created from the turn's context.");
        }

        string? problem = RouteProblem(fromContext.ConversationId, fromContext.ReplyToId, message);
        return problem is null
            ? new SdkProgressPlan(new Plan(context.Api, fromContext.ConversationId, fromContext.ReplyToId))
            : new UnavailableProgressPlan(problem);
    }

    /// <summary>
    /// Checks the plan's route against the trusted message, without parsing it: the opaque conversation ID must be the
    /// validated channel ID itself or start with it followed by ';' (the channel thread suffix), and the plan must answer
    /// the triggering message. Returns a fixed sentence (never an ID) when it does not.
    /// </summary>
    internal static string? RouteProblem(string? conversationId, string? replyToId, IncomingMessage message)
    {
        string channelId = message.Thread.ChannelId;
        bool sameChannel = conversationId is not null
            && (conversationId == channelId || conversationId.StartsWith(channelId + ";", StringComparison.Ordinal));
        if (!sameChannel)
        {
            return "The plan's conversation is not the message's validated channel.";
        }

        return replyToId == message.MessageId ? null : "The plan does not answer the triggering message.";
    }

    public Task StartAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct)
        => GuardAsync(() => plan.StartAsync(ToSdk(steps), ct));

    public Task UpdateAsync(IReadOnlyList<ProgressStep> steps, CancellationToken ct)
        => GuardAsync(() => plan.UpdateAsync(ToSdk(steps), ct));

    public async Task<string> CompleteAsync(ReplyPayload finalAnswer, CancellationToken ct)
    {
        SendActivityResponse? response = null;
        try
        {
            await GuardAsync(async () => response = await plan.CompleteAsync(ToMessage(finalAnswer), ct));
        }
        catch (HttpRequestException e) when (finalAnswer.AdaptiveCardJson is not null && e.StatusCode == HttpStatusCode.BadRequest)
        {
            // Teams did not take the card as the plan's answer. Nothing was posted: the caller closes the plan in text,
            // then posts the card in the thread (Flow/ThreadDecisionFlow.CompleteWithCardAsync).
            throw new ProgressCardRefusedException(e);
        }

        return string.IsNullOrEmpty(response?.Id)
            ? throw new InvalidOperationException("Teams accepted the answer but returned no message ID: its place cannot be verified.")
            : response.Id;
    }

    /// <summary>The answer as Teams receives it: the card alone, or the escaped text (same rules as the reply transport).</summary>
    internal static MessageActivityInput ToMessage(ReplyPayload content)
    {
        if (content.AdaptiveCardJson is null)
        {
            return new MessageActivityInput().WithText(content.ForTeams, TextFormats.ExtendedMarkdown);
        }

        using JsonDocument card = JsonDocument.Parse(content.AdaptiveCardJson);
        return new MessageActivityInput().WithAdaptiveCardAttachment(card.RootElement.Clone(), null);
    }

    public Task StopAsync(CancellationToken ct) => GuardAsync(() => plan.StopAsync(ct));

    public Task FailAsync(CancellationToken ct) => GuardAsync(() => plan.ErrorAsync(ct));

    /// <summary>Our step → the SDK step. Teams accepts sources only on a completed step: anything else is refused here.</summary>
    internal static PlanStep[] ToSdk(IReadOnlyList<ProgressStep> steps)
        => [.. steps.Select(step =>
        {
            ImmutableArray<SourceLink> sources = step.Sources.IsDefault ? [] : step.Sources;
            if (!sources.IsEmpty && step.State != StepState.Completed)
            {
                throw new ArgumentException($"Step '{step.Id}' has sources but is not completed: Teams allows sources only on completed steps.");
            }

            return new PlanStep
            {
                Id = step.Id,
                Version = step.Version,
                Title = step.Title,
                Status = step.State switch
                {
                    StepState.Proposed => PlanStepStatuses.Proposed,
                    StepState.Active => PlanStepStatuses.Active,
                    _ => PlanStepStatuses.Completed,
                },
                Description = step.Description,
                Sources = sources.IsEmpty ? null : [.. sources.Select(s => new StepSource { Title = s.Title, Url = s.Url })],
            };
        })];

    /// <summary>Teams' "the plan is over" (409 PlanConflict) becomes <see cref="ProgressStoppedException"/>; nothing else changes.</summary>
    internal static async Task GuardAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (PlanConflictException e)
        {
            throw new ProgressStoppedException(e);
        }
    }
}
