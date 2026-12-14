using System.Security.Cryptography;
using System.Text;
using PlanSync.Contracts;

namespace PlanSync.TeamsSdkHost.Flow;

/// <summary>
/// Short, stable, content-free names: the first 6 hex characters of a SHA-256. They tell threads (and approvers) apart in
/// Teams texts and in logs without showing their IDs.
/// </summary>
public static class ThreadTags
{
    public static string Of(ThreadKey thread)
    {
        string key = string.Join('|', thread.AppId, thread.TenantId, thread.TeamId, thread.ChannelId, thread.RootMessageId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..6];
    }

    /// <summary>A pseudonymous tag for a person (guide §5: the approver is logged under a pseudonymous identifier).</summary>
    public static string OfPerson(string entraObjectId)
        => "p-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("person|" + entraObjectId.ToLowerInvariant())))[..6];
}
