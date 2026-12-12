using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace PlanSync.Tests.Support;

/// <summary>
/// Builds the SYNTHETIC launch plan used everywhere in the tests: a short document with a two-column
/// "Field | Value" table, plus unrelated paragraphs that a correct update must leave untouched.
/// It contains no real data.
/// </summary>
public static class LaunchPlanDocxBuilder
{
    /// <summary>The values of the acceptance fixture (guide section 5).</summary>
    public static readonly IReadOnlyList<(string Field, string Value)> DefaultRows =
    [
        ("Beta launch", "November 3"),
        ("Pilot regions", "3"),
    ];

    public const string TitleText = "Launch plan";
    public const string IntroText = "Synthetic document used to test PlanSync. It contains no real data.";
    public const string FooterText = "Owner: launch team (synthetic).";

    public static byte[] CreateBytes(IEnumerable<(string Field, string Value)>? rows = null)
    {
        using MemoryStream stream = new();
        using (WordprocessingDocument document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(
                BuildParagraph(TitleText, bold: true),
                BuildParagraph(IntroText),
                BuildTable(rows ?? DefaultRows),
                BuildParagraph(FooterText)));
            main.Document.Save();
        }

        return stream.ToArray();
    }

    public static void Create(string path, IEnumerable<(string Field, string Value)>? rows = null)
        => File.WriteAllBytes(path, CreateBytes(rows));

    private static Paragraph BuildParagraph(string text, bool bold = false)
    {
        Run run = new(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        if (bold)
        {
            run.RunProperties = new RunProperties(new Bold());
        }

        return new Paragraph(run);
    }

    private static Table BuildTable(IEnumerable<(string Field, string Value)> rows)
    {
        Table table = new(new TableProperties(new TableBorders(
            new TopBorder { Val = BorderValues.Single, Size = 4 },
            new BottomBorder { Val = BorderValues.Single, Size = 4 },
            new LeftBorder { Val = BorderValues.Single, Size = 4 },
            new RightBorder { Val = BorderValues.Single, Size = 4 },
            new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
            new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));

        table.Append(BuildRow("Field", "Value", bold: true));
        foreach ((string field, string value) in rows)
        {
            table.Append(BuildRow(field, value));
        }

        return table;
    }

    private static TableRow BuildRow(string left, string right, bool bold = false)
        => new(BuildCell(left, bold), BuildCell(right, bold));

    private static TableCell BuildCell(string text, bool bold)
        => new(BuildParagraph(text, bold));
}
