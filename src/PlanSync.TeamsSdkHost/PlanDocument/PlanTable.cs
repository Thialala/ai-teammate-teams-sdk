using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PlanSync.Contracts;

namespace PlanSync.Modules.PlanDocument;

/// <summary>One data row of the plan table, with the live Open XML cell so the writer can edit it.</summary>
internal sealed record PlanRow(int RowNumber, string Key, string Label, string Value, TableCell ValueCell);

/// <summary>
/// Finds the ONE "Field | Value" table of a Word document and validates its shape.
/// Reader and writer both go through here, so what is safe to read and what is safe to edit stay in sync.
/// Errors carry only a problem code and a row number, never a plan value.
/// </summary>
internal static class PlanTable
{
    public static Table Locate(WordprocessingDocument document)
    {
        Body? body = document.MainDocumentPart?.Document?.Body;
        Table[] candidates = body is null ? [] : [.. body.Elements<Table>().Where(HasFieldValueHeader)];

        return candidates.Length switch
        {
            0 => throw new PlanDocumentException(PlanDocumentProblem.NoPlanTable),
            1 => candidates[0],
            _ => throw new PlanDocumentException(PlanDocumentProblem.AmbiguousTables),
        };
    }

    public static IReadOnlyList<PlanRow> ReadRows(Table table)
    {
        // Content that makes the visible text unreliable or the structure ambiguous: refuse it rather than guess.
        if (table.Descendants<Table>().Any()
            || table.Descendants<InsertedRun>().Any()
            || table.Descendants<DeletedRun>().Any()
            || table.Descendants<DeletedText>().Any()
            || table.Descendants<MoveFromRun>().Any()
            || table.Descendants<MoveToRun>().Any())
        {
            throw new PlanDocumentException(PlanDocumentProblem.MalformedTable);
        }

        TableRow[] rows = [.. table.Elements<TableRow>()];
        List<PlanRow> result = [];
        HashSet<string> seenKeys = [];

        for (int i = 0; i < rows.Length; i++)
        {
            int rowNumber = i + 1;
            TableCell[] cells = [.. rows[i].Elements<TableCell>()];
            if (cells.Length != 2 || cells.Any(IsMerged))
            {
                throw new PlanDocumentException(PlanDocumentProblem.MalformedTable, rowNumber);
            }

            if (i == 0)
            {
                continue; // the "Field | Value" header
            }

            string label = CellText(cells[0]);
            string key = PlanFieldKey.From(label);
            if (key.Length == 0)
            {
                throw new PlanDocumentException(PlanDocumentProblem.EmptyLabel, rowNumber);
            }

            if (!seenKeys.Add(key))
            {
                throw new PlanDocumentException(PlanDocumentProblem.DuplicateKey, rowNumber);
            }

            result.Add(new PlanRow(rowNumber, key, label, CellText(cells[1]), cells[1]));
        }

        if (result.Count == 0)
        {
            throw new PlanDocumentException(PlanDocumentProblem.NoFieldRows);
        }

        return result;
    }

    /// <summary>Trims and collapses whitespace, so "November&#160; 3 " and "November 3" are the same value.</summary>
    public static string NormalizeSpaces(string text) => Regex.Replace(text.Trim(), @"\s+", " ");

    private static bool HasFieldValueHeader(Table table)
    {
        TableCell[]? header = table.Elements<TableRow>().FirstOrDefault()?.Elements<TableCell>().ToArray();
        return header is { Length: 2 }
               && string.Equals(CellText(header[0]), "Field", StringComparison.OrdinalIgnoreCase)
               && string.Equals(CellText(header[1]), "Value", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMerged(TableCell cell)
    {
        TableCellProperties? properties = cell.TableCellProperties;
        return properties?.GridSpan is not null
               || properties?.VerticalMerge is not null
               || properties?.HorizontalMerge is not null;
    }

    private static string CellText(TableCell cell)
        => NormalizeSpaces(string.Join(' ', cell.Elements<Paragraph>().Select(p => p.InnerText)));
}
