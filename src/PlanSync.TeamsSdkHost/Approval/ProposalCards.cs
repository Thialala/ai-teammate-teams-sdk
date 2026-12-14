using System.Globalization;
using System.Text.Json.Nodes;
using PlanSync.Contracts;

namespace PlanSync.Modules.Approval;

/// <summary>Where a proposal card is in its life. Only <see cref="Pending"/> shows buttons.</summary>
public enum CardPhase
{
    /// <summary>Waiting for an approver.</summary>
    Pending,

    /// <summary>An approver clicked: the last checks and the write are running.</summary>
    Applying,

    /// <summary>The plan was updated: who approved, when, and which version.</summary>
    Approved,

    /// <summary>Nothing more can happen with this card (no longer valid, expired, or an outcome to check by hand).</summary>
    Closed,
}

/// <summary>What the proposal card says besides the changes. Use the factory methods: they hold the rules.</summary>
/// <param name="Note">A fixed sentence of <see cref="ProposalText"/> shown under the table (never free text).</param>
/// <param name="ApproveEnabled">Only meaningful while pending: false when writing is switched off (proposal-only).</param>
public sealed record CardStatus(
    CardPhase Phase,
    string? Note,
    bool ApproveEnabled = false,
    string? ApproverName = null,
    DateTimeOffset? ApprovedAt = null,
    string? VersionLabel = null)
{
    public static CardStatus Pending(bool writesEnabled)
        => new(CardPhase.Pending, writesEnabled ? null : ProposalText.ApproveUnavailable, ApproveEnabled: writesEnabled);

    /// <summary>The last check could not be made (model or Graph unreachable): nothing was written, the approver may click again.</summary>
    public static CardStatus PendingAfterFailedCheck() => new(CardPhase.Pending, ProposalText.RetryAfterFailedCheck, ApproveEnabled: true);

    /// <summary>The plan is open for editing in Word (locked): nothing was written, the approver may click again once it is closed.</summary>
    public static CardStatus PendingWhileLocked() => new(CardPhase.Pending, ProposalText.RetryWhenClosed, ApproveEnabled: true);

    public static CardStatus Applying() => new(CardPhase.Applying, ProposalText.Applying);

    public static CardStatus Approved(string? approverName, DateTimeOffset at, string? versionLabel)
        => new(CardPhase.Approved, Note: null, ApproverName: approverName, ApprovedAt: at, VersionLabel: versionLabel);

    public static CardStatus Closed(string note) => new(CardPhase.Closed, note);
}

/// <summary>
/// The three Adaptive Cards PlanSync posts, built from VERIFIED data only (guide §5):
/// <code>
///   Proposal   "Launch plan updates": Change | Current | Proposed, a summary, "Review changes" and "Approve"
///   Review     each change with the messages it is based on, and the link to the plan
///   Updated    "Launch plan updated." with the version and the link
/// </code>
/// Safety rules of every card:
///   - a button carries ONLY its verb and the opaque proposal ID; the values stay on the server (<see cref="ProposalStore"/>);
///   - a value that comes from the plan, the conversation or Teams (label, value, quote, name, version) is a TextRun.
///     Adaptive Cards never read Markdown in a TextRun, so no value can turn into a link or formatting;
///   - a TextBlock (which reads Markdown) only holds a fixed sentence of this app, or a date computed here.
/// Each method returns the card AND the same content as plain lines (<see cref="ReplyPayload.Text"/>), for tests and logs.
/// </summary>
public static class ProposalCards
{
    /// <summary>A quote longer than this is cut: the review shows evidence, not whole conversations.</summary>
    public const int MaxQuoteLength = 280;

    /// <summary>The proposal card, in any phase of its life. Steps are listed only when Teams could not show them natively.</summary>
    public static ReplyPayload Proposal(ChangeProposal proposal, CardStatus status, IReadOnlyList<string>? listedSteps = null)
    {
        string summary = ProposalText.Announcement(proposal.Changes.Length);
        List<string> lines = [summary, .. ProposalText.ChangeLines(proposal.Changes)];
        JsonArray body = [Heading(ProposalText.CardTitle), Fixed(summary), ChangeTable(proposal.Changes)];

        if (status.Phase == CardPhase.Approved)
        {
            AddApproval(body, lines, status);
        }
        else if (status.Note is not null)
        {
            body.Add(Fixed(status.Note, subtle: true));
            lines.Add(status.Note);
        }

        if (listedSteps is { Count: > 0 })
        {
            body.Add(Fixed("Steps", bold: true));
            foreach (string step in listedSteps)
            {
                body.Add(Runs([new("✓ " + step)]));
            }

            lines.AddRange(["", "Steps:", .. listedSteps.Select(step => "✓ " + step)]);
        }

        JsonArray actions = status.Phase == CardPhase.Pending
            ?
            [
                Execute("Review changes", CardProtocol.ReviewVerb, proposal.ProposalId, enabled: true),
                Execute("Approve", CardProtocol.ApproveVerb, proposal.ProposalId, enabled: status.ApproveEnabled),
            ]
            : [];

        return new ReplyPayload(string.Join('\n', lines), Card(body, actions));
    }

    /// <summary>
    /// "Review changes": each change, then the messages that state it and the ones that confirm it, quoted from the thread
    /// as it is NOW (the caller checked that none of them changed since the proposal), then the link to the plan.
    /// </summary>
    /// <param name="messages">The thread's messages by ID. A cited message missing from it is skipped.</param>
    public static ReplyPayload Review(ChangeProposal proposal, IReadOnlyDictionary<string, ThreadMessage> messages)
    {
        List<string> lines = [ProposalText.ReviewTitle];
        JsonArray body = [Heading(ProposalText.ReviewTitle)];

        foreach (PlanChange change in proposal.Changes)
        {
            JsonObject title = Runs([new(change.Label, Bold: true), new(": " + change.Current + " → " + change.Proposed)]);
            title["separator"] = true;
            body.Add(title);
            lines.Add(ProposalText.ChangeLine(change));

            foreach ((string kind, string id) in change.SourceMessageIds.Select(id => ("Source", id))
                         .Concat(change.ConfirmationMessageIds.Select(id => ("Confirmed", id))))
            {
                if (messages.TryGetValue(id, out ThreadMessage? message))
                {
                    string quote = "“" + Excerpt(message.Text) + "”";
                    body.Add(Runs([new(kind + ": ", Subtle: true), new(quote, Italic: true)]));
                    lines.Add($"{kind}: {quote}");
                }
            }
        }

        JsonArray actions = [];
        if (IsWebLink(proposal.DocumentUrl))
        {
            actions.Add(OpenUrl(ProposalText.OpenPlan, proposal.DocumentUrl!));
            lines.Add($"Launch plan: {proposal.DocumentUrl}");
        }

        return new ReplyPayload(string.Join('\n', lines), Card(body, actions));
    }

    /// <summary>"Launch plan updated.", with the version people see in the file's history and the link, when known.</summary>
    public static ReplyPayload Updated(Uri? documentUrl, string? versionLabel)
    {
        List<string> lines = [ProposalText.Updated];
        JsonArray body = [Fixed(ProposalText.Updated, bold: true)];

        if (!string.IsNullOrWhiteSpace(versionLabel))
        {
            body.Add(Runs([new("Version ", Subtle: true), new(versionLabel)]));
            lines.Add($"Version: {versionLabel}");
        }

        JsonArray actions = [];
        if (IsWebLink(documentUrl))
        {
            actions.Add(OpenUrl(ProposalText.OpenPlan, documentUrl!));
            lines.Add($"Launch plan: {documentUrl}");
        }

        return new ReplyPayload(string.Join('\n', lines), Card(body, actions));
    }

    // ---- Building blocks -------------------------------------------------------------------------------------------

    private readonly record struct Run(string Text, bool Bold = false, bool Italic = false, bool Subtle = false);

    private static string Card(JsonArray body, JsonArray actions)
    {
        JsonObject card = new()
        {
            ["type"] = "AdaptiveCard",
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["version"] = "1.5", // Action.Execute and Table need 1.5
            ["msteams"] = new JsonObject { ["width"] = "Full" },
            ["body"] = body,
        };

        if (actions.Count > 0)
        {
            card["actions"] = actions;
        }

        return card.ToJsonString();
    }

    private static JsonObject Heading(string fixedText) => new()
    {
        ["type"] = "TextBlock",
        ["text"] = fixedText,
        ["weight"] = "Bolder",
        ["size"] = "Medium",
        ["wrap"] = true,
    };

    /// <summary>A TextBlock: ONLY for a fixed sentence of this app (a TextBlock reads Markdown).</summary>
    private static JsonObject Fixed(string fixedText, bool bold = false, bool subtle = false)
    {
        JsonObject block = new() { ["type"] = "TextBlock", ["text"] = fixedText, ["wrap"] = true };
        if (bold)
        {
            block["weight"] = "Bolder";
        }

        if (subtle)
        {
            block["isSubtle"] = true;
        }

        return block;
    }

    /// <summary>A RichTextBlock of TextRuns: the ONLY place for values that come from outside this app.</summary>
    private static JsonObject Runs(IEnumerable<Run> runs)
    {
        JsonArray inlines = [];
        foreach (Run run in runs)
        {
            JsonObject inline = new() { ["type"] = "TextRun", ["text"] = run.Text };
            if (run.Bold)
            {
                inline["weight"] = "Bolder";
            }

            if (run.Italic)
            {
                inline["italic"] = true;
            }

            if (run.Subtle)
            {
                inline["isSubtle"] = true;
            }

            inlines.Add(inline);
        }

        return new JsonObject { ["type"] = "RichTextBlock", ["inlines"] = inlines };
    }

    private static JsonObject ChangeTable(IEnumerable<PlanChange> changes)
    {
        JsonArray rows = [Row(Fixed("Change", bold: true), Fixed("Current", bold: true), Fixed("Proposed", bold: true))];
        foreach (PlanChange change in changes)
        {
            rows.Add(Row(Runs([new(change.Label)]), Runs([new(change.Current)]), Runs([new(change.Proposed, Bold: true)])));
        }

        return new JsonObject
        {
            ["type"] = "Table",
            ["firstRowAsHeaders"] = true,
            ["showGridLines"] = true,
            ["columns"] = new JsonArray(Column(), Column(), Column()),
            ["rows"] = rows,
        };

        static JsonObject Column() => new() { ["width"] = 1 };

        static JsonObject Row(params JsonObject[] cells)
            => new()
            {
                ["type"] = "TableRow",
                ["cells"] = new JsonArray([.. cells.Select(cell => (JsonNode)new JsonObject { ["type"] = "TableCell", ["items"] = new JsonArray(cell) })]),
            };
    }

    /// <summary>"Approved by {name}", then the time (each viewer sees it in their own time zone), then the version.</summary>
    private static void AddApproval(JsonArray body, List<string> lines, CardStatus status)
    {
        DateTimeOffset at = status.ApprovedAt ?? throw new ArgumentException("An approved card needs the time of the approval.", nameof(status));
        string name = string.IsNullOrWhiteSpace(status.ApproverName) ? "an approver" : status.ApproverName;
        string iso = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        body.Add(Runs([new("Approved by "), new(name, Bold: true)]));
        body.Add(Fixed($"{{{{DATE({iso}, SHORT)}}}} {{{{TIME({iso})}}}}", subtle: true));
        lines.Add($"Approved by {name} at {iso}");

        if (!string.IsNullOrWhiteSpace(status.VersionLabel))
        {
            body.Add(Runs([new("Version ", Subtle: true), new(status.VersionLabel)]));
            lines.Add($"Version: {status.VersionLabel}");
        }
    }

    private static JsonObject Execute(string title, string verb, string proposalId, bool enabled)
    {
        JsonObject action = new()
        {
            ["type"] = "Action.Execute",
            ["title"] = title,
            ["verb"] = verb,
            ["data"] = new JsonObject { [CardProtocol.ProposalKey] = proposalId },
        };

        if (verb == CardProtocol.ApproveVerb)
        {
            action["style"] = "positive";
        }

        if (!enabled)
        {
            action["isEnabled"] = false;
        }

        return action;
    }

    private static JsonObject OpenUrl(string title, Uri url)
        => new() { ["type"] = "Action.OpenUrl", ["title"] = title, ["url"] = url.AbsoluteUri };

    /// <summary>Only an absolute https link becomes a button: anything else (javascript:, file:, relative) is dropped.</summary>
    private static bool IsWebLink(Uri? url) => url is { IsAbsoluteUri: true } && url.Scheme == Uri.UriSchemeHttps;

    /// <summary>One line, at most <see cref="MaxQuoteLength"/> characters.</summary>
    private static string Excerpt(string text)
    {
        string oneLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= MaxQuoteLength ? oneLine : oneLine[..(MaxQuoteLength - 1)].TrimEnd() + "…";
    }
}
