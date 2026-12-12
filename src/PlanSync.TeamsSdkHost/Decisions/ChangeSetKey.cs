using System.Security.Cryptography;
using System.Text;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// A short fingerprint of "these exact changes, against this exact document version".
/// Two analyses of the same thread give the same key, which is how a repeated decision is recognised
/// and does not produce a second proposal. It does not depend on who wrote what, only on the proposed values.
/// </summary>
public static class ChangeSetKey
{
    public static string Compute(string documentVersion, IEnumerable<PlanChange> changes)
    {
        string canonical = string.Join(
            '\n',
            changes
                .OrderBy(c => c.FieldKey, StringComparer.Ordinal)
                .Select(c => $"{c.FieldKey}={c.Proposed.Trim().ToLowerInvariant()}")
                .Prepend($"version={documentVersion}"));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
