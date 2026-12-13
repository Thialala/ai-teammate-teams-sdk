using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlanSync.Contracts;

namespace PlanSync.Modules.Graph;

/// <summary>
/// Turns one Graph <c>chatMessage</c> (JSON) into a <see cref="ThreadMessage"/>. Pure function: no network, no logging.
/// The sender kind decides whether a message may ever reach the analysis, so it is strict: only a person of the
/// channel's own tenant counts as an internal member; apps, system events, guests and anything unknown do not.
/// </summary>
public static class GraphMessageMapper
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex LineBreakTags = new(@"<\s*(br|/p|/div|/li)\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex AnyTag = new("<[^>]*>", RegexOptions.None, RegexTimeout);
    private static readonly Regex Spaces = new(@"[ \t\u00A0]+", RegexOptions.None, RegexTimeout);

    /// <param name="tenantId">The tenant of the channel: a person from another tenant is external.</param>
    /// <exception cref="FormatException">The message has no ID or no creation date: the read cannot be trusted.</exception>
    public static ThreadMessage ToThreadMessage(JsonElement message, bool isRoot, string tenantId)
    {
        string id = Text(message, "id") ?? throw new FormatException("A Graph message has no id.");
        string created = Text(message, "createdDateTime") ?? throw new FormatException("A Graph message has no createdDateTime.");
        bool deleted = Text(message, "deletedDateTime") is not null;
        (SenderKind sender, string? authorId) = SenderOf(message, tenantId);
        string text = deleted ? string.Empty : BodyText(message);

        return new ThreadMessage(
            id,
            isRoot,
            sender,
            authorId,
            text,
            DateTimeOffset.Parse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            Revision: Revision(Text(message, "lastEditedDateTime"), text),
            IsDeleted: deleted);
    }

    /// <summary>
    /// What makes a message "the same message" for a proposal: its words. The revision changes with an edit
    /// (<c>lastEditedDateTime</c>, the "Edited" flag in Teams) or with any change of the text, and with nothing else.
    /// Not <c>etag</c> or <c>lastModifiedDateTime</c>: Graph also changes them when someone adds a reaction, and Teams changes
    /// them when it attaches a progress plan to the message (seen on the tenant in P7, ADR 0011). With them, every mention
    /// would look edited while PlanSync is answering it, and a "thumbs up" would cancel a proposal.
    /// </summary>
    public static string Revision(string? lastEditedDateTime, string text)
        => $"{lastEditedDateTime ?? "not-edited"}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16]}";

    public static (SenderKind Kind, string? ObjectId) SenderOf(JsonElement message, string tenantId)
    {
        if (Text(message, "messageType") != "message"
            || !message.TryGetProperty("from", out JsonElement from) || from.ValueKind != JsonValueKind.Object)
        {
            return (SenderKind.System, null); // "Sam was added to the team", and anything else that is not a person's message
        }

        if (from.TryGetProperty("application", out JsonElement app) && app.ValueKind == JsonValueKind.Object)
        {
            return (SenderKind.Bot, null);
        }

        if (!from.TryGetProperty("user", out JsonElement user) || user.ValueKind != JsonValueKind.Object)
        {
            return (SenderKind.System, null);
        }

        string? objectId = Text(user, "id");
        string? userTenant = Text(user, "tenantId");
        bool sameTenant = userTenant is null || string.Equals(userTenant, tenantId, StringComparison.OrdinalIgnoreCase);

        SenderKind kind = Text(user, "userIdentityType") switch
        {
            "aadUser" or "onPremiseAadUser" when sameTenant && objectId is not null => SenderKind.InternalMember,
            "anonymousGuest" => SenderKind.Guest,
            _ => SenderKind.External,
        };

        return (kind, objectId);
    }

    /// <summary>Teams stores most messages as HTML. The analysis only needs the words, so tags are removed.</summary>
    public static string BodyText(JsonElement message)
    {
        if (!message.TryGetProperty("body", out JsonElement body) || body.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        string content = Text(body, "content") ?? string.Empty;
        return string.Equals(Text(body, "contentType"), "html", StringComparison.OrdinalIgnoreCase) ? HtmlToText(content) : content.Trim();
    }

    public static string HtmlToText(string html)
    {
        string withBreaks = LineBreakTags.Replace(html, "\n");
        string decoded = WebUtility.HtmlDecode(AnyTag.Replace(withBreaks, string.Empty));

        IEnumerable<string> lines = decoded.ReplaceLineEndings("\n").Split('\n')
            .Select(line => Spaces.Replace(line, " ").Trim())
            .Where(line => line.Length > 0);

        return string.Join('\n', lines);
    }

    private static string? Text(JsonElement element, string property)
        => element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
