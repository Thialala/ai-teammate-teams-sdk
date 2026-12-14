using System.Text.Json.Nodes;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// P8: the proposal card and its companions (review, "Launch plan updated."). What matters here is safety, not looks:
/// the buttons carry nothing but an opaque ID, values from people never become formatting or links, and a card that is
/// no longer pending offers no button at all.
/// </summary>
public class CardTests
{
    private const string ProposalId = "0123456789abcdef0123456789abcdef";
    private static readonly Uri PlanUrl = new("https://contoso.sharepoint.com/sites/launch/Shared%20Documents/Launch%20plan.docx");

    private static ChangeProposal Proposal(string label = "Beta launch", string proposed = "November 10", Uri? url = null) => new(
        ProposalId,
        Address("A0"),
        CardId: "card-1",
        DriveId,
        ItemId,
        DocumentVersion: "v1",
        EvidenceRevisions: ["A0=1", "A1=1"],
        Changes: [new PlanChange("beta-launch", label, "November 3", proposed, ["A0"], ["A1"])],
        ChangeSetKey: "key",
        CreatedAt: Now,
        ExpiresAt: Now.AddHours(24),
        DocumentUrl: url ?? PlanUrl);

    private static JsonObject Card(ReplyPayload payload) => JsonNode.Parse(payload.AdaptiveCardJson!)!.AsObject();

    /// <summary>Every JSON object of the card, at any depth.</summary>
    private static IEnumerable<JsonObject> Elements(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                yield return obj;
                foreach (JsonObject child in obj.SelectMany(p => Elements(p.Value)))
                {
                    yield return child;
                }

                break;
            case JsonArray array:
                foreach (JsonObject child in array.SelectMany(Elements))
                {
                    yield return child;
                }

                break;
        }
    }

    private static IEnumerable<string> Texts(ReplyPayload payload, string elementType)
        => Elements(Card(payload)).Where(e => (string?)e["type"] == elementType).Select(e => (string)e["text"]!);

    // ---- The proposal card -------------------------------------------------------------------------

    [Fact]
    public void The_buttons_carry_only_the_opaque_proposal_id()
    {
        JsonObject card = Card(ProposalCards.Proposal(Proposal(), CardStatus.Pending(writesEnabled: true)));

        Assert.Equal("1.5", (string?)card["version"]); // Action.Execute and Table need 1.5
        JsonArray actions = card["actions"]!.AsArray();
        Assert.Equal(["review", "approve"], actions.Select(a => (string)a!["verb"]!));
        Assert.All(actions, action =>
        {
            Assert.Equal("Action.Execute", (string?)action!["type"]);
            JsonObject data = action["data"]!.AsObject();
            Assert.Equal([CardProtocol.ProposalKey], data.Select(p => p.Key)); // no value, no field, no identity
            Assert.Equal(ProposalId, (string?)data[CardProtocol.ProposalKey]);
            Assert.Null(action["isEnabled"]);
        });
    }

    [Fact]
    public void With_writes_off_approve_is_shown_disabled_with_the_reason()
    {
        ReplyPayload payload = ProposalCards.Proposal(Proposal(), CardStatus.Pending(writesEnabled: false));

        JsonNode approve = Card(payload)["actions"]!.AsArray().Single(a => (string?)a!["verb"] == CardProtocol.ApproveVerb)!;
        Assert.False((bool)approve["isEnabled"]!);
        Assert.Contains(ProposalText.ApproveUnavailable, Texts(payload, "TextBlock"));
        Assert.EndsWith(ProposalText.ApproveUnavailable, payload.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_table_shows_each_change_with_its_current_and_proposed_value()
    {
        ReplyPayload payload = ProposalCards.Proposal(Proposal(), CardStatus.Pending(writesEnabled: true));

        JsonObject table = Elements(Card(payload)).Single(e => (string?)e["type"] == "Table");
        Assert.True((bool)table["firstRowAsHeaders"]!);
        Assert.Equal(["Change", "Current", "Proposed", "Beta launch", "November 3", "November 10"],
            Elements(table).Where(e => (string?)e["type"] is "TextBlock" or "TextRun").Select(e => (string)e["text"]!));
        Assert.Equal(
            "I found one difference between this discussion and the launch plan.\nBeta launch: November 3 → November 10",
            payload.Text);
    }

    [Theory]
    [InlineData("applying")]
    [InlineData("approved")]
    [InlineData("closed")]
    public void A_card_that_is_no_longer_pending_has_no_button(string phase)
    {
        CardStatus status = phase switch
        {
            "applying" => CardStatus.Applying(),
            "approved" => CardStatus.Approved("Sam Rivera", Now, "4.0"),
            _ => CardStatus.Closed(ProposalText.NoLongerValid(InvalidationReason.DocumentChanged)),
        };

        Assert.Null(Card(ProposalCards.Proposal(Proposal(), status))["actions"]);
    }

    [Fact]
    public void The_approved_card_names_the_approver_the_time_for_each_reader_and_the_version()
    {
        DateTimeOffset at = new(2025, 11, 4, 9, 30, 0, TimeSpan.FromHours(1));

        ReplyPayload payload = ProposalCards.Proposal(Proposal(), CardStatus.Approved("Sam Rivera", at, "4.0"));

        Assert.Contains("Approved by Sam Rivera at 2025-11-04T08:30:00Z", payload.Text, StringComparison.Ordinal);
        Assert.Contains("Version: 4.0", payload.Text, StringComparison.Ordinal);
        Assert.Contains("Sam Rivera", Texts(payload, "TextRun")); // a name is a value: never in a TextBlock
        // Teams formats DATE/TIME in each reader's own time zone and language.
        Assert.Contains("{{DATE(2025-11-04T08:30:00Z, SHORT)}} {{TIME(2025-11-04T08:30:00Z)}}", Texts(payload, "TextBlock"));
    }

    [Fact]
    public void Values_from_people_and_from_the_plan_are_never_read_as_markdown()
    {
        const string link = "[Open me](https://evil.example/steal)";
        const string bold = "**Beta** launch";
        ChangeProposal proposal = Proposal(label: bold, proposed: link);
        Dictionary<string, ThreadMessage> thread = new()
        {
            ["A0"] = Message("A0", $"Move it to {link} please", 10, root: true),
            ["A1"] = Message("A1", "Agreed.", 5, author: Sam),
        };

        ReplyPayload[] payloads =
        [
            ProposalCards.Proposal(proposal, CardStatus.Pending(writesEnabled: true)),
            ProposalCards.Proposal(proposal, CardStatus.Approved(link, Now, "4.0")),
            ProposalCards.Review(proposal, thread),
        ];

        Assert.All(payloads, payload =>
        {
            // A TextBlock reads Markdown: it only ever holds this app's own sentences.
            Assert.All(Texts(payload, "TextBlock"), text => Assert.DoesNotContain("evil.example", text, StringComparison.Ordinal));
            Assert.All(Texts(payload, "TextBlock"), text => Assert.DoesNotContain("**", text, StringComparison.Ordinal));
            Assert.Contains(Texts(payload, "TextRun"), text => text.Contains("evil.example", StringComparison.Ordinal));
            Assert.DoesNotContain("evil.example", Card(payload)["actions"]?.ToJsonString() ?? string.Empty, StringComparison.Ordinal);
        });
    }

    // ---- Review and confirmation -------------------------------------------------------------------

    [Fact]
    public void The_review_quotes_the_cited_messages_cut_to_a_readable_length_and_links_the_plan()
    {
        string longText = "We need to move the beta launch to November 10. " + new string('x', 400);
        Dictionary<string, ThreadMessage> thread = new()
        {
            ["A0"] = Message("A0", longText, 10, root: true),
            ["A1"] = Message("A1", "Agreed.\n\nLet's do it.", 5, author: Sam),
        };

        ReplyPayload review = ProposalCards.Review(Proposal(), thread);

        string[] lines = review.Text.Split('\n');
        Assert.Equal(ProposalText.ReviewTitle, lines[0]);
        Assert.Equal("Beta launch: November 3 → November 10", lines[1]);
        Assert.StartsWith("Source: “We need to move the beta launch to November 10.", lines[2], StringComparison.Ordinal);
        Assert.Equal(ProposalCards.MaxQuoteLength, lines[2]["Source: “".Length..^1].Length);
        Assert.EndsWith("…”", lines[2], StringComparison.Ordinal);
        Assert.Equal("Confirmed: “Agreed. Let's do it.”", lines[3]); // one line per quote
        Assert.Equal($"Launch plan: {PlanUrl}", lines[4]);
        JsonNode open = Assert.Single(Card(review)["actions"]!.AsArray())!;
        Assert.Equal(("Action.OpenUrl", PlanUrl.AbsoluteUri), ((string?)open["type"], (string?)open["url"]));
    }

    [Fact]
    public void The_confirmation_gives_the_version_and_the_link()
    {
        ReplyPayload updated = ProposalCards.Updated(PlanUrl, "4.0");

        Assert.Equal($"Launch plan updated.\nVersion: 4.0\nLaunch plan: {PlanUrl}", updated.Text);
        Assert.Equal("Action.OpenUrl", (string?)Assert.Single(Card(updated)["actions"]!.AsArray())!["type"]);
    }

    [Theory]
    [InlineData("http://contoso.sharepoint.com/plan.docx")]
    [InlineData("file:///C:/plans/plan.docx")]
    public void A_link_that_is_not_https_is_never_offered(string raw)
    {
        Uri url = new(raw);

        ReplyPayload review = ProposalCards.Review(Proposal(url: url), new Dictionary<string, ThreadMessage>());
        ReplyPayload updated = ProposalCards.Updated(url, null);

        Assert.Null(Card(review)["actions"]);
        Assert.DoesNotContain("Launch plan:", review.Text, StringComparison.Ordinal);
        Assert.Equal(ProposalText.Updated, updated.Text);
        Assert.Null(Card(updated)["actions"]);
    }
}
