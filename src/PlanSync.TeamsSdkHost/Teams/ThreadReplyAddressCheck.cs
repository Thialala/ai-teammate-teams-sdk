using PlanSync.Contracts;

namespace PlanSync.Modules.Teams;

/// <summary>Why a reply was refused BEFORE anything was sent. Content-free: safe to log and to count.</summary>
public enum ReplyAddressProblem
{
    /// <summary>The address belongs to another app's state: it must never be answered through this app.</summary>
    WrongApp,

    MissingTenant,

    MissingTeam,

    MissingChannel,

    /// <summary>No root message: without it a reply could only go to the channel itself, which is never allowed.</summary>
    MissingRoot,

    /// <summary>
    /// The channel ID looks like a full <c>conversation.id</c> ("19:...@thread.tacv2;messageid=..."). That value is opaque
    /// and is never parsed or reused as a channel: the channel comes from <c>channelData.channel.id</c> only.
    /// </summary>
    ConversationIdInsteadOfChannel,

    /// <summary>The service URL is not an absolute HTTPS URL taken from the authenticated Activity.</summary>
    InsecureServiceUrl,
}

/// <summary>A reply that was refused before sending. Nothing was posted, at any level of the channel.</summary>
public sealed class ThreadAddressException(ReplyAddressProblem problem)
    : InvalidOperationException($"The reply was refused before sending ({problem}). Nothing was posted.")
{
    public ReplyAddressProblem Problem { get; } = problem;
}

/// <summary>
/// The last check before a reply leaves the process. A reply goes ONLY to an existing thread (level L2 under its root).
/// When the address is not complete and consistent, the answer is "refuse", never "post somewhere else".
/// </summary>
public static class ThreadReplyAddressCheck
{
    /// <param name="appId">This app's client ID: the address must have been built for this app.</param>
    /// <returns>The first problem found, or null when the reply may be sent.</returns>
    public static ReplyAddressProblem? Find(ThreadAddress target, string appId)
    {
        if (!string.Equals(target.AppId, appId, StringComparison.OrdinalIgnoreCase))
        {
            return ReplyAddressProblem.WrongApp;
        }

        if (string.IsNullOrWhiteSpace(target.TenantId))
        {
            return ReplyAddressProblem.MissingTenant;
        }

        if (string.IsNullOrWhiteSpace(target.TeamId))
        {
            return ReplyAddressProblem.MissingTeam;
        }

        if (string.IsNullOrWhiteSpace(target.ChannelId))
        {
            return ReplyAddressProblem.MissingChannel;
        }

        if (string.IsNullOrWhiteSpace(target.RootMessageId))
        {
            return ReplyAddressProblem.MissingRoot;
        }

        if (target.ChannelId.Contains(';') || target.RootMessageId.Contains(';'))
        {
            return ReplyAddressProblem.ConversationIdInsteadOfChannel;
        }

        Uri serviceUrl = target.ServiceUrl;
        return serviceUrl is { IsAbsoluteUri: true } && serviceUrl.Scheme == Uri.UriSchemeHttps
            ? null
            : ReplyAddressProblem.InsecureServiceUrl;
    }

    /// <exception cref="ThreadAddressException">When <see cref="Find"/> reports a problem.</exception>
    public static void EnsureReplyable(ThreadAddress target, string appId)
    {
        if (Find(target, appId) is { } problem)
        {
            throw new ThreadAddressException(problem);
        }
    }
}
