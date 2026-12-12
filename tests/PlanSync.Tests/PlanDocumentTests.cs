using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PlanSync.Contracts;
using PlanSync.Modules.PlanDocument;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// The Word plan is the only thing the app can damage. These tests prove that it reads exactly one unambiguous table,
/// refuses everything else, and rewrites only the approved value cells.
/// </summary>
public class PlanDocumentTests
{
    private static PlanDocumentSnapshot Read(byte[] docx) => PlanTableReader.Read(docx, "drive", "item", "v1");

    private static PlanDocumentProblem ProblemOf(Action action)
        => Assert.Throws<PlanDocumentException>(action).Problem;

    // ---- Reading ---------------------------------------------------------------------------------

    [Fact]
    public void Reads_the_fields_of_the_real_benchmark_fixture()
    {
        byte[] docx = File.ReadAllBytes(WorkspaceRoot.Combine("benchmark", "fixtures", "Launch-plan.docx"));

        PlanDocumentSnapshot snapshot = Read(docx);

        Assert.Equal(["beta-launch", "pilot-regions"], snapshot.Fields.Select(f => f.Key));
        Assert.Equal(["November 3", "3"], snapshot.Fields.Select(f => f.RawValue));
        Assert.Equal(("drive", "item", "v1"), (snapshot.DriveId, snapshot.ItemId, snapshot.VersionId));
    }

    [Fact]
    public void Field_keys_ignore_case_spacing_and_punctuation()
    {
        Assert.Equal("beta-launch", PlanFieldKey.From("Beta launch"));
        Assert.Equal("beta-launch", PlanFieldKey.From("  beta   LAUNCH: "));
        Assert.Equal("pilot-regions-2", PlanFieldKey.From("Pilot regions (2)"));
        Assert.Equal("", PlanFieldKey.From("  --  "));
    }

    [Fact]
    public void Refuses_a_document_without_a_field_value_table()
    {
        byte[] docx = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body => body.Elements<Table>().Single().Remove());
        Assert.Equal(PlanDocumentProblem.NoPlanTable, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Refuses_two_candidate_tables_rather_than_guessing_which_is_the_plan()
    {
        byte[] docx = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body => body.AppendChild(body.Elements<Table>().Single().CloneNode(deep: true)));
        Assert.Equal(PlanDocumentProblem.AmbiguousTables, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Refuses_bytes_that_are_not_a_word_file()
        => Assert.Equal(PlanDocumentProblem.NoPlanTable, ProblemOf(() => Read([1, 2, 3, 4])));

    [Fact]
    public void Refuses_duplicate_field_keys()
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 3"), ("beta  LAUNCH", "November 4")]);
        Assert.Equal(PlanDocumentProblem.DuplicateKey, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Refuses_an_empty_field_label()
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes([("   ", "November 3")]);
        Assert.Equal(PlanDocumentProblem.EmptyLabel, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Refuses_a_table_with_a_header_only()
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes([]);
        Assert.Equal(PlanDocumentProblem.NoFieldRows, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Refuses_merged_cells_and_rows_that_do_not_have_two_cells()
    {
        byte[] merged = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
            Row(body, 1).Elements<TableCell>().First().TableCellProperties = new TableCellProperties(new GridSpan { Val = 2 }));
        byte[] threeCells = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
            Row(body, 1).AppendChild(new TableCell(new Paragraph())));

        Assert.Equal(PlanDocumentProblem.MalformedTable, ProblemOf(() => Read(merged)));
        Assert.Equal(PlanDocumentProblem.MalformedTable, ProblemOf(() => Read(threeCells)));
    }

    [Fact]
    public void Refuses_tracked_changes_inside_the_table()
    {
        byte[] docx = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
            ValueParagraph(body, 1).AppendChild(new InsertedRun(new Run(new Text("November 9")))));
        Assert.Equal(PlanDocumentProblem.MalformedTable, ProblemOf(() => Read(docx)));
    }

    [Fact]
    public void Exception_messages_never_contain_plan_values()
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 3"), ("beta launch", "SECRET-VALUE-9")]);

        PlanDocumentException error = Assert.Throws<PlanDocumentException>(() => Read(docx));

        Assert.DoesNotContain("SECRET-VALUE-9", error.Message);
        Assert.DoesNotContain("November", error.Message);
    }

    // ---- Writing ---------------------------------------------------------------------------------

    private static readonly PlanValueEdit[] BothEdits =
    [
        new("beta-launch", "November 3", "November 10"),
        new("pilot-regions", "3", "2"),
    ];

    [Fact]
    public void Writes_only_the_approved_value_cells()
    {
        byte[] original = LaunchPlanDocxBuilder.CreateBytes();

        byte[] updated = PlanTableWriter.ApplyEdits(original, BothEdits);

        Assert.Equal(["November 10", "2"], Read(updated).Fields.Select(f => f.RawValue));
        string text = BodyText(updated);
        Assert.Contains(LaunchPlanDocxBuilder.TitleText, text);
        Assert.Contains(LaunchPlanDocxBuilder.IntroText, text);
        Assert.Contains(LaunchPlanDocxBuilder.FooterText, text);
    }

    [Fact]
    public void Applying_the_inverse_edits_restores_every_part_of_the_document()
    {
        byte[] original = LaunchPlanDocxBuilder.CreateBytes();
        PlanValueEdit[] inverse = [.. BothEdits.Select(e => new PlanValueEdit(e.FieldKey, e.NewValue, e.ExpectedCurrent))];

        byte[] roundTrip = PlanTableWriter.ApplyEdits(PlanTableWriter.ApplyEdits(original, BothEdits), inverse);

        Assert.Equal(PartContents(original), PartContents(roundTrip));
    }

    [Fact]
    public void Edits_are_all_or_nothing()
    {
        byte[] original = LaunchPlanDocxBuilder.CreateBytes();
        PlanValueEdit[] oneStale =
        [
            new("beta-launch", "November 3", "November 10"),
            new("pilot-regions", "7", "2"), // the cell holds 3, not 7
        ];

        Assert.Equal(PlanDocumentProblem.ValueMismatch, ProblemOf(() => PlanTableWriter.ApplyEdits(original, oneStale)));

        // The input is untouched, and a fresh read still shows the original values.
        Assert.Equal(["November 3", "3"], Read(original).Fields.Select(f => f.RawValue));
    }

    [Fact]
    public void Refuses_an_edit_when_the_document_was_changed_by_hand()
    {
        byte[] editedByHand = LaunchPlanDocxBuilder.CreateBytes([("Beta launch", "November 5"), ("Pilot regions", "3")]);
        Assert.Equal(PlanDocumentProblem.ValueMismatch, ProblemOf(() => PlanTableWriter.ApplyEdits(editedByHand, BothEdits)));
    }

    [Fact]
    public void Refuses_unknown_fields_and_duplicate_edits()
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes();

        Assert.Equal(
            PlanDocumentProblem.UnknownField,
            ProblemOf(() => PlanTableWriter.ApplyEdits(docx, [new PlanValueEdit("budget", "1", "2")])));
        Assert.Equal(
            PlanDocumentProblem.DuplicateEdit,
            ProblemOf(() => PlanTableWriter.ApplyEdits(docx, [BothEdits[0], BothEdits[0]])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public void Refuses_a_new_value_that_could_break_the_cell(string newValue)
    {
        byte[] docx = LaunchPlanDocxBuilder.CreateBytes();
        Assert.Equal(
            PlanDocumentProblem.InvalidNewValue,
            ProblemOf(() => PlanTableWriter.ApplyEdits(docx, [new PlanValueEdit("pilot-regions", "3", newValue)])));
    }

    [Fact]
    public void Keeps_the_formatting_of_the_first_run()
    {
        byte[] bold = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
            ValueRun(body, 1).RunProperties = new RunProperties(new Bold()));

        byte[] updated = PlanTableWriter.ApplyEdits(bold, [BothEdits[0]]);

        Assert.NotNull(WithBody(updated, body => ValueRun(body, 1).RunProperties?.Bold));
    }

    [Fact]
    public void Merges_a_value_split_in_several_identical_runs_into_one_run()
    {
        // Word often splits "November 3" into "November " + "3". Same formatting, so the edit is safe.
        byte[] split = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
        {
            Paragraph paragraph = ValueParagraph(body, 1);
            paragraph.RemoveAllChildren<Run>();
            paragraph.Append(new Run(new Text("November ") { Space = SpaceProcessingModeValues.Preserve }), new Run(new Text("3")));
        });

        byte[] updated = PlanTableWriter.ApplyEdits(split, [BothEdits[0]]);

        Assert.Equal("November 10", Read(updated).Fields[0].RawValue);
        Assert.Equal(1, WithBody(updated, body => ValueParagraph(body, 1).Elements<Run>().Count()));
    }

    [Fact]
    public void Refuses_a_value_cell_whose_formatting_it_cannot_preserve()
    {
        byte[] mixedFormatting = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
        {
            Paragraph paragraph = ValueParagraph(body, 1);
            paragraph.RemoveAllChildren<Run>();
            paragraph.Append(
                new Run(new Text("November ") { Space = SpaceProcessingModeValues.Preserve }),
                new Run(new RunProperties(new Bold()), new Text("3")));
        });
        byte[] withHyperlink = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
        {
            Paragraph paragraph = ValueParagraph(body, 1);
            paragraph.RemoveAllChildren<Run>();
            paragraph.Append(new Hyperlink(new Run(new Text("November 3"))));
        });
        byte[] twoParagraphs = Mutate(LaunchPlanDocxBuilder.CreateBytes(), body =>
            ValueParagraph(body, 1).Parent!.AppendChild(new Paragraph()));

        foreach (byte[] docx in new[] { mixedFormatting, withHyperlink, twoParagraphs })
        {
            Assert.Equal(PlanDocumentProblem.UnsafeCell, ProblemOf(() => PlanTableWriter.ApplyEdits(docx, [BothEdits[0]])));
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    private static TableRow Row(Body body, int index) => body.Elements<Table>().Single().Elements<TableRow>().ElementAt(index);

    private static Paragraph ValueParagraph(Body body, int row) => Row(body, row).Elements<TableCell>().ElementAt(1).Elements<Paragraph>().First();

    private static Run ValueRun(Body body, int row) => ValueParagraph(body, row).Elements<Run>().First();

    private static byte[] Mutate(byte[] docx, Action<Body> change)
    {
        using MemoryStream stream = new();
        stream.Write(docx);
        stream.Position = 0;
        using (WordprocessingDocument document = WordprocessingDocument.Open(stream, isEditable: true))
        {
            change(document.MainDocumentPart!.Document!.Body!);
            document.MainDocumentPart.Document.Save();
        }

        return stream.ToArray();
    }

    private static T WithBody<T>(byte[] docx, Func<Body, T> read)
    {
        using MemoryStream stream = new(docx, writable: false);
        using WordprocessingDocument document = WordprocessingDocument.Open(stream, isEditable: false);
        return read(document.MainDocumentPart!.Document!.Body!);
    }

    private static string BodyText(byte[] docx) => WithBody(docx, body => body.InnerText);

    /// <summary>The content of every part of the package, by URI: what "the document is unchanged" means.</summary>
    private static ImmutableSortedDictionary<string, string> PartContents(byte[] docx)
    {
        using MemoryStream stream = new(docx, writable: false);
        using System.IO.Packaging.Package package = System.IO.Packaging.Package.Open(stream, FileMode.Open, FileAccess.Read);

        ImmutableSortedDictionary<string, string>.Builder parts = ImmutableSortedDictionary.CreateBuilder<string, string>();
        foreach (System.IO.Packaging.PackagePart part in package.GetParts())
        {
            using StreamReader reader = new(part.GetStream(), System.Text.Encoding.UTF8);
            parts[part.Uri.ToString()] = reader.ReadToEnd();
        }

        return parts.ToImmutable();
    }
}
