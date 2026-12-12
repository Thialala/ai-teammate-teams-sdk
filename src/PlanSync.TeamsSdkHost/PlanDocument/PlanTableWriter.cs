using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PlanSync.Contracts;

namespace PlanSync.Modules.PlanDocument;

/// <summary>
/// Applies approved value changes to the bytes of a .docx.
///
/// Safety rules, all enforced here:
/// - ALL edits are validated before the first one is applied (all or nothing);
/// - an edit only succeeds if the cell currently holds exactly the value the proposal was based on;
/// - only the text of value cells changes; the first run keeps its formatting; nothing else in the document is touched;
/// - a value cell that is not a single plain run of text is refused, because editing it could damage formatting.
/// This class works on bytes only. Choosing WHEN to write, and the service-side concurrency guard, belong to the caller.
/// </summary>
public static class PlanTableWriter
{
    public static byte[] ApplyEdits(byte[] docx, IReadOnlyList<PlanValueEdit> edits)
    {
        using MemoryStream stream = new();
        stream.Write(docx);
        stream.Position = 0;

        using (WordprocessingDocument document = WordprocessingDocument.Open(stream, isEditable: true))
        {
            IReadOnlyList<PlanRow> rows = PlanTable.ReadRows(PlanTable.Locate(document));
            (PlanRow Row, string NewValue)[] plan = [.. Validate(rows, edits)];

            foreach ((PlanRow row, string newValue) in plan)
            {
                SetCellText(row.ValueCell, newValue);
            }

            document.MainDocumentPart!.Document!.Save();
        }

        return stream.ToArray();
    }

    private static IEnumerable<(PlanRow Row, string NewValue)> Validate(IReadOnlyList<PlanRow> rows, IReadOnlyList<PlanValueEdit> edits)
    {
        HashSet<string> editedKeys = [];

        foreach (PlanValueEdit edit in edits)
        {
            PlanRow row = rows.FirstOrDefault(r => r.Key == edit.FieldKey)
                          ?? throw new PlanDocumentException(PlanDocumentProblem.UnknownField);

            if (!editedKeys.Add(edit.FieldKey))
            {
                throw new PlanDocumentException(PlanDocumentProblem.DuplicateEdit, row.RowNumber);
            }

            if (string.IsNullOrWhiteSpace(edit.NewValue) || edit.NewValue.Any(char.IsControl))
            {
                throw new PlanDocumentException(PlanDocumentProblem.InvalidNewValue, row.RowNumber);
            }

            if (row.Value != PlanTable.NormalizeSpaces(edit.ExpectedCurrent))
            {
                throw new PlanDocumentException(PlanDocumentProblem.ValueMismatch, row.RowNumber);
            }

            EnsureSimpleCell(row);
            yield return (row, PlanTable.NormalizeSpaces(edit.NewValue));
        }
    }

    /// <summary>One paragraph made only of runs that hold plain text and share the same formatting.</summary>
    private static void EnsureSimpleCell(PlanRow row)
    {
        Paragraph[] paragraphs = [.. row.ValueCell.Elements<Paragraph>()];
        bool simple = paragraphs.Length == 1
                      && paragraphs[0].ChildElements.All(c => c is ParagraphProperties or Run)
                      && paragraphs[0].Elements<Run>().All(r => r.ChildElements.All(c => c is RunProperties or Text))
                      && paragraphs[0].Elements<Run>().Select(r => r.RunProperties?.OuterXml).Distinct().Count() <= 1;

        if (!simple)
        {
            throw new PlanDocumentException(PlanDocumentProblem.UnsafeCell, row.RowNumber);
        }
    }

    private static void SetCellText(TableCell cell, string text)
    {
        Paragraph paragraph = cell.Elements<Paragraph>().Single();
        Run[] runs = [.. paragraph.Elements<Run>()];
        Text newText = new(text) { Space = SpaceProcessingModeValues.Preserve };

        if (runs.Length == 0)
        {
            paragraph.Append(new Run(newText));
            return;
        }

        // Keep the first run (and therefore its formatting); drop the others, which EnsureSimpleCell proved identical.
        foreach (Run extra in runs.Skip(1))
        {
            extra.Remove();
        }

        foreach (Text oldText in runs[0].Elements<Text>().ToArray())
        {
            oldText.Remove();
        }

        runs[0].Append(newText);
    }
}
