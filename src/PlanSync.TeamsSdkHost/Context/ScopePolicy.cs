using PlanSync.Contracts;

namespace PlanSync.Modules.Context;

public enum ScopeVerdict
{
    InScope,
    NotStandardChannel,
    WrongTenant,
    WrongTeam,
    WrongChannel,
    SenderNotInternalMember,
}

/// <summary>
/// The very first gate: is this message even allowed to be looked at?
/// It uses only data that comes from the authenticated Activity, so a rejection costs no Graph call and no model call.
/// </summary>
public static class ScopePolicy
{
    public static ScopeVerdict Evaluate(PlanBinding binding, IncomingMessage message)
    {
        if (message.Conversation != ConversationKind.StandardChannel)
        {
            return ScopeVerdict.NotStandardChannel; // private, shared, group chat and 1:1 are out of the pilot
        }

        if (message.Thread.TenantId != binding.TenantId)
        {
            return ScopeVerdict.WrongTenant;
        }

        if (message.Thread.TeamId != binding.TeamId)
        {
            return ScopeVerdict.WrongTeam;
        }

        if (message.Thread.ChannelId != binding.ChannelId)
        {
            return ScopeVerdict.WrongChannel;
        }

        // Bots (including this one), guests, external users and system events ("Sam was added") are never analysed.
        return message.Sender == SenderKind.InternalMember ? ScopeVerdict.InScope : ScopeVerdict.SenderNotInternalMember;
    }
}
