using System.Text;

namespace PlanSync.Contracts;

/// <summary>
/// The stable identifier of a plan field. The Word table, the model and the proposals all refer to a field by its
/// label ("Beta launch"); the key makes the comparison immune to case, spacing and punctuation differences.
/// </summary>
public static class PlanFieldKey
{
    /// <summary>"Beta launch" and "  beta   LAUNCH " both give "beta-launch". Returns "" for a label without letters or digits.</summary>
    public static string From(string label)
    {
        StringBuilder key = new();
        bool pendingSeparator = false;

        foreach (char c in label)
        {
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSeparator && key.Length > 0)
                {
                    key.Append('-');
                }

                key.Append(char.ToLowerInvariant(c));
                pendingSeparator = false;
            }
            else
            {
                pendingSeparator = true;
            }
        }

        return key.ToString();
    }
}
