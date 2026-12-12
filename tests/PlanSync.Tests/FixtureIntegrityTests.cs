using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// The reference data of benchmark/ must be internally consistent before any phase builds on it:
/// the Word fixture holds the expected values, every case is well formed, and the results grid starts at NOT_RUN.
/// </summary>
public class FixtureIntegrityTests
{
    private static readonly string[] ValidModes = ["offline", "live-model", "teams-proposal-only", "teams-write"];
    private static readonly string[] ValidOutcomes = ["proposal", "silent", "abstain", "invalidate", "no_write", "refuse"];

    [Fact]
    public void Word_fixture_has_the_two_expected_plan_values()
    {
        using WordprocessingDocument document = WordprocessingDocument.Open(
            WorkspaceRoot.Combine("benchmark", "fixtures", "Launch-plan.docx"), isEditable: false);

        Table table = Assert.Single(document.MainDocumentPart!.Document!.Body!.Elements<Table>());
        string[][] rows = [.. table.Elements<TableRow>().Select(r => r.Elements<TableCell>().Select(c => c.InnerText).ToArray())];

        Assert.Equal(["Field", "Value"], rows[0]);
        Assert.Equal(["Beta launch", "November 3"], rows[1]);
        Assert.Equal(["Pilot regions", "3"], rows[2]);
        Assert.Equal(3, rows.Length);
    }

    [Fact]
    public void Builder_produces_a_readable_document_with_unrelated_content_to_preserve()
    {
        using MemoryStream stream = new(LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 10")]));
        using WordprocessingDocument document = WordprocessingDocument.Open(stream, isEditable: false);

        string text = document.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains(LaunchPlanDocxBuilder.TitleText, text);
        Assert.Contains(LaunchPlanDocxBuilder.FooterText, text);
        Assert.Contains("November 10", text);
    }

    [Fact]
    public void Cases_are_well_formed()
    {
        using JsonDocument cases = Load("cases.json");
        JsonElement root = cases.RootElement;

        string[] users = [.. root.GetProperty("users").EnumerateObject().Select(u => u.Name)];
        string[] channels = [.. root.GetProperty("channels").EnumerateObject().Select(c => c.Name)];
        JsonElement[] all = [.. root.GetProperty("cases").EnumerateArray()];

        Assert.NotEmpty(all);
        Assert.Equal(all.Length, all.Select(c => c.GetProperty("id").GetString()).Distinct().Count());

        foreach (JsonElement testCase in all)
        {
            string id = testCase.GetProperty("id").GetString()!;
            Assert.Contains(testCase.GetProperty("channel").GetString(), channels);
            Assert.All(testCase.GetProperty("modes").EnumerateArray(), m => Assert.Contains(m.GetString(), ValidModes));

            if (!testCase.TryGetProperty("messages", out JsonElement messages))
            {
                // Scenario cases (approval, document, Teams) describe steps in words and expect an outcome.
                Assert.True(testCase.TryGetProperty("scenario", out _), $"{id}: needs messages or a scenario.");
                continue;
            }

            string[] messageIds = [.. messages.EnumerateArray().Select(m => m.GetProperty("id").GetString()!)];
            Assert.Equal(messageIds.Length, messageIds.Distinct().Count());

            foreach (JsonElement message in messages.EnumerateArray())
            {
                if (message.TryGetProperty("author", out JsonElement author))
                {
                    Assert.Contains(author.GetString(), users);
                }
            }

            // Every cited evidence id must be a message of the same case.
            foreach (string mode in new[] { "whenPassive", "whenMentionOnly" })
            {
                JsonElement expected = testCase.GetProperty("expected").GetProperty(mode);
                if (expected.TryGetProperty("outcome", out JsonElement outcome))
                {
                    Assert.Contains(outcome.GetString(), ValidOutcomes);
                }

                if (expected.TryGetProperty("changes", out JsonElement changes))
                {
                    foreach (JsonElement change in changes.EnumerateArray())
                    {
                        Assert.All(change.GetProperty("evidence").EnumerateArray(), e => Assert.Contains(e.GetString(), messageIds));
                    }
                }
            }
        }
    }

    [Fact]
    public void Cases_start_from_the_values_of_the_word_fixture()
    {
        using JsonDocument cases = Load("cases.json");
        (string Label, string Value)[] fromCases = [.. cases.RootElement.GetProperty("plan").GetProperty("fields").EnumerateArray()
            .Select(f => (f.GetProperty("label").GetString()!, f.GetProperty("value").GetString()!))];

        Assert.Equal([.. LaunchPlanDocxBuilder.DefaultRows], fromCases);
    }

    [Fact]
    public void Extraction_contract_is_complete_and_forbids_extra_properties()
    {
        using JsonDocument contract = Load("extraction.json");
        JsonElement root = contract.RootElement;

        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("instructions").GetString()));
        Assert.Equal(0, root.GetProperty("settings").GetProperty("temperature").GetInt32());
        Assert.Equal(5, root.GetProperty("settings").GetProperty("runsPerCase").GetInt32());

        JsonElement candidate = root.GetProperty("outputSchema").GetProperty("properties").GetProperty("candidates").GetProperty("items");
        Assert.False(candidate.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            ["field", "proposedValue", "sourceMessageIds", "status"],
            candidate.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public void Results_grid_starts_at_NOT_RUN_and_covers_every_case_and_mode()
    {
        string[] lines = File.ReadAllLines(WorkspaceRoot.Combine("benchmark", "results.csv"));
        string[] header = lines[0].Split(',');
        int statusColumn = Array.IndexOf(header, "status");
        Assert.True(statusColumn >= 0);

        Assert.All(lines.Skip(1), line => Assert.Equal("NOT_RUN", line.Split(',')[statusColumn]));

        using JsonDocument cases = Load("cases.json");
        string[] expectedKeys = [.. cases.RootElement.GetProperty("cases").EnumerateArray().SelectMany(c =>
            c.GetProperty("modes").EnumerateArray().Select(m => $"{c.GetProperty("id").GetString()}|{m.GetString()}"))];
        string[] actualKeys = [.. lines.Skip(1).Select(l => { string[] p = l.Split(','); return $"{p[0]}|{p[1]}"; })];

        Assert.Equal(expectedKeys.OrderBy(k => k), actualKeys.OrderBy(k => k));
    }

    private static JsonDocument Load(string fileName)
        => JsonDocument.Parse(File.ReadAllText(WorkspaceRoot.Combine("benchmark", fileName)));
}
