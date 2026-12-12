using PlanSync.Contracts;

namespace PlanSync.Modules.Context;

public enum TriggerVerdict
{
    /// <summary>Go on: read the thread and analyse it.</summary>
    Process,

    /// <summary>The message did not mention the agent and passive analysis is not enabled. Nothing happens.</summary>
    NotTriggered,
}

/// <summary>
/// Decides whether an in-scope message starts an analysis.
/// RSC may deliver every channel message to the process, but delivery is not permission to analyse:
/// by default only a genuine mention of THIS agent counts, and passive analysis is behind a kill switch.
/// </summary>
public static class TriggerPolicy
{
    public static TriggerVerdict Evaluate(PlanSyncOptions options, IncomingMessage message)
    {
        if (message.MentionsThisAgent)
        {
            return TriggerVerdict.Process;
        }

        return !options.RequireMention && options.PassiveProcessingEnabled
            ? TriggerVerdict.Process
            : TriggerVerdict.NotTriggered;
    }
}
