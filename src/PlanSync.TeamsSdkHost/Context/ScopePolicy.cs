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
    public static ScopeVerdict Evaluate(PlanBinding binding, IncomingMessage message) => Evaluate(binding.Scope, message);

    public static ScopeVerdict Evaluate(ChannelScope scope, IncomingMessage message)
    {
        if (message.Conversation != ConversationKind.StandardChannel)
        {
            return ScopeVerdict.NotStandardChannel; // private, shared, group chat and 1:1 are out of the pilot
        }

        // Tenant and team IDs are GUIDs, and Teams and configuration may not agree on their case. Channel IDs are exact.
        if (!string.Equals(message.Thread.TenantId, scope.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return ScopeVerdict.WrongTenant;
        }

        if (!string.Equals(message.Thread.TeamId, scope.TeamId, StringComparison.OrdinalIgnoreCase))
        {
            return ScopeVerdict.WrongTeam;
        }

        if (!string.Equals(message.Thread.ChannelId, scope.ChannelId, StringComparison.Ordinal))
        {
            return ScopeVerdict.WrongChannel;
        }

        // Bots (including this one), guests, external users and system events ("Sam was added") are never analysed.
        return message.Sender == SenderKind.InternalMember ? ScopeVerdict.InScope : ScopeVerdict.SenderNotInternalMember;
    }
}
