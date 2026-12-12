namespace PlanSync.Modules.Teams;

/// <summary>What the connectivity probe does with one inbound message.</summary>
public enum ProbeAction
{
    /// <summary>Answer with the fixed "PlanSync is connected" text, in the thread.</summary>
    Reply,

    IgnoreNoActivityId,
    IgnoreWrongTenant,
    IgnoreNotChannel,
    IgnoreSenderNotUser,
    IgnoreNoMention,
    IgnoreDuplicate,
}

/// <summary>The few facts the probe needs from an Activity. No message text: the probe never reads what people write.</summary>
public sealed record ProbeInput(string? ActivityId, string? TenantId, bool IsChannelConversation, bool SenderIsUser, bool MentionsThisApp);

/// <summary>
/// The rules of the P3 connectivity probe, with no SDK type in sight so they can be tested exhaustively.
/// The probe proves ONE thing: the Teams service reaches this process and this process can answer in the thread.
/// So it answers only a real @mention of this app, from a person, in a channel, of the expected tenant, once per delivery.
/// </summary>
public static class ConnectivityProbePolicy
{
    public static ProbeAction Decide(ProbeInput input, string expectedTenantId, ActivityDeduplicator seen)
    {
        if (string.IsNullOrEmpty(input.ActivityId))
        {
            return ProbeAction.IgnoreNoActivityId;
        }

        if (!string.Equals(input.TenantId, expectedTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return ProbeAction.IgnoreWrongTenant;
        }

        if (!input.IsChannelConversation)
        {
            return ProbeAction.IgnoreNotChannel;
        }

        if (!input.SenderIsUser)
        {
            return ProbeAction.IgnoreSenderNotUser;
        }

        if (!input.MentionsThisApp)
        {
            return ProbeAction.IgnoreNoMention;
        }

        // Last on purpose: only a delivery that would be answered is remembered.
        return seen.TryFirstSeen(input.ActivityId) ? ProbeAction.Reply : ProbeAction.IgnoreDuplicate;
    }
}
