using System.Collections.Immutable;
using System.IO.Packaging;
using DocumentFormat.OpenXml.Packaging;
using PlanSync.Contracts;

namespace PlanSync.Modules.PlanDocument;

/// <summary>
/// Reads the plan from the bytes of a .docx. Deterministic: no model is involved in reading the plan.
/// It accepts exactly one unambiguous "Field | Value" table and refuses everything else with a
/// <see cref="PlanDocumentException"/> (see <see cref="PlanDocumentProblem"/>).
/// </summary>
public static class PlanTableReader
{
    /// <param name="versionId">The version the bytes were downloaded at. C# keeps it; the document does not say.</param>
    public static PlanDocumentSnapshot Read(byte[] docx, string driveId, string itemId, string versionId)
    {
        try
        {
            using MemoryStream stream = new(docx, writable: false);
            using WordprocessingDocument document = WordprocessingDocument.Open(stream, isEditable: false);

            ImmutableArray<PlanField> fields =
            [
                .. PlanTable.ReadRows(PlanTable.Locate(document)).Select(r => new PlanField(r.Key, r.Label, r.Value)),
            ];

            return new PlanDocumentSnapshot(driveId, itemId, versionId, fields);
        }
        catch (Exception e) when (e is OpenXmlPackageException or FileFormatException or InvalidDataException or IOException)
        {
            // Not a readable Word file at all: same answer as "no plan here", and nothing from the file in the error.
            throw new PlanDocumentException(PlanDocumentProblem.NoPlanTable);
        }
    }
}
