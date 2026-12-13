using System.Security.Cryptography;
using System.Text;
using PlanSync.Contracts;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// A short, stable, content-free name for a thread: the first 6 hex characters of a SHA-256 of its key.
/// It tells threads apart in Teams texts and in logs without showing their IDs.
/// </summary>
public static class ThreadTags
{
    public static string Of(ThreadKey thread)
    {
        string key = string.Join('|', thread.AppId, thread.TenantId, thread.TeamId, thread.ChannelId, thread.RootMessageId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..6];
    }
}
