using System.Collections.Concurrent;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;
using PlanSync.Modules.PlanDocument;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// The real <see cref="IPlanDocumentStore"/>: the bytes of the ONE bound file come from Graph (<see cref="GraphFileReader"/>),
/// its "Field | Value" table is read and edited by Open XML (<see cref="PlanTableReader"/>, <see cref="PlanTableWriter"/>),
/// and the new bytes go back through Graph (<see cref="GraphFileWriter"/>). No model reads or writes the plan.
/// It lives in the host because it joins two modules that must not know each other (Graph and PlanDocument).
/// </summary>
/// <param name="writer">Null = read-only store: every write is refused (the pilot before the write grant).</param>
internal sealed class GraphPlanDocumentStore(GraphFileReader files, GraphFileWriter? writer = null) : IPlanDocumentStore
{
    /// <summary>
    /// One write at a time per file. SharePoint checks If-Match when the upload session OPENS, not when the bytes arrive:
    /// two approvals from two threads could both open a session on the same version, and the second upload would erase
    /// the first. Waiting here makes the second one read the file after the first write, see a newer version and stop.
    /// (The host builds one store, so every approval of this process goes through these locks.)
    /// </summary>
    private readonly ConcurrentDictionary<(string DriveId, string ItemId), SemaphoreSlim> writeLocks = new();

    public async Task<PlanDocumentSnapshot> ReadAsync(PlanBinding binding, CancellationToken ct)
    {
        DownloadedFile file = await files.ReadAsync(binding.DriveId, binding.ItemId, ct);
        return PlanTableReader.Read(file.Content, binding.DriveId, binding.ItemId, file.VersionId) with { WebUrl = file.WebUrl };
    }

    /// <summary>
    /// The ONE write of the app (P8, ADR 0012). Every step can stop it, and none of them guesses:
    /// <code>
    ///   0. wait for any other write of this file in this process to finish
    ///   1. read the file              another version than the proposal's?    -> VersionConflict (nothing sent)
    ///   2. edit the bytes (Open XML)  a cell no longer holds the old value?   -> CurrentValueMismatch (nothing sent)
    ///   3. upload, If-Match = the proposal's version (checked by SharePoint)
    ///        replaced                                                         -> Written
    ///        412 / 409                                                        -> VersionConflict
    ///        no right, gone                                                   -> Refused
    ///        423: open for editing in Word, or checked out                    -> Locked (nothing written, approve again later)
    ///        session not opened                                               -> NotWritten
    ///        answer lost after sending                                        -> 4. reconcile
    ///   4. read the file again (never upload again)
    ///        same version as before                                           -> NotWritten (provably unchanged)
    ///        every edited field holds its new value                           -> Written
    ///        anything else, or the read fails                                 -> Unknown (a person checks the history)
    /// </code>
    /// </summary>
    public async Task<DocumentWriteResult> ReplaceValuesAsync(
        PlanBinding binding, string expectedVersionId, IReadOnlyList<PlanValueEdit> edits, CancellationToken ct)
    {
        if (writer is null)
        {
            return new DocumentWriteResult(DocumentWriteOutcome.Refused, null);
        }

        SemaphoreSlim fileLock = writeLocks.GetOrAdd((binding.DriveId, binding.ItemId), _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync(ct);
        try
        {
            return await WriteAsync(writer, binding, expectedVersionId, edits, ct);
        }
        finally
        {
            fileLock.Release();
        }
    }

    private async Task<DocumentWriteResult> WriteAsync(
        GraphFileWriter writer, PlanBinding binding, string expectedVersionId, IReadOnlyList<PlanValueEdit> edits, CancellationToken ct)
    {
        // 1. The bytes the edit is applied to must be exactly the version the proposal was based on.
        DownloadedFile current;
        try
        {
            current = await files.ReadAsync(binding.DriveId, binding.ItemId, ct);
        }
        catch (PlanDocumentException e)
        {
            return new DocumentWriteResult(OutcomeOfReadFailure(e.Problem), null);
        }

        if (current.VersionId != expectedVersionId)
        {
            return new DocumentWriteResult(DocumentWriteOutcome.VersionConflict, null);
        }

        // 2. All or nothing, only the value cells, only if each still holds the value the proposal showed.
        byte[] updated;
        try
        {
            updated = PlanTableWriter.ApplyEdits(current.Content, edits);
        }
        catch (PlanDocumentException e)
        {
            return new DocumentWriteResult(
                e.Problem == PlanDocumentProblem.ValueMismatch ? DocumentWriteOutcome.CurrentValueMismatch : DocumentWriteOutcome.Refused,
                null);
        }

        // 3. One upload, guarded by the service.
        UploadResult upload = await writer.ReplaceAsync(binding.DriveId, binding.ItemId, expectedVersionId, updated, ct);
        DocumentWriteResult result = upload.Outcome switch
        {
            UploadOutcome.Replaced => new DocumentWriteResult(DocumentWriteOutcome.Written, upload.NewVersionId),
            UploadOutcome.PreconditionFailed => new DocumentWriteResult(DocumentWriteOutcome.VersionConflict, null),
            UploadOutcome.Refused => new DocumentWriteResult(DocumentWriteOutcome.Refused, null),
            UploadOutcome.Locked => new DocumentWriteResult(DocumentWriteOutcome.Locked, null),
            UploadOutcome.NotSent => new DocumentWriteResult(DocumentWriteOutcome.NotWritten, null),
            _ => await ReconcileAsync(binding, expectedVersionId, edits, ct),
        };

        // The label people see in the version history ("3.0"), when the app may list versions. Display only.
        return result.Outcome == DocumentWriteOutcome.Written
            ? result with { VersionLabel = await files.TryReadVersionLabelAsync(binding.DriveId, binding.ItemId, ct) }
            : result;
    }

    /// <summary>4. After a lost answer: what does the file say now? Reading is safe; uploading again is not.</summary>
    private async Task<DocumentWriteResult> ReconcileAsync(
        PlanBinding binding, string expectedVersionId, IReadOnlyList<PlanValueEdit> edits, CancellationToken ct)
    {
        try
        {
            DownloadedFile after = await files.ReadAsync(binding.DriveId, binding.ItemId, ct);
            if (after.VersionId == expectedVersionId)
            {
                return new DocumentWriteResult(DocumentWriteOutcome.NotWritten, null);
            }

            PlanDocumentSnapshot snapshot = PlanTableReader.Read(after.Content, binding.DriveId, binding.ItemId, after.VersionId);
            bool allApplied = edits.All(edit => snapshot.Fields.Any(
                field => field.Key == edit.FieldKey && string.Equals(field.RawValue.Trim(), edit.NewValue.Trim(), StringComparison.Ordinal)));
            return allApplied
                ? new DocumentWriteResult(DocumentWriteOutcome.Written, after.VersionId)
                : new DocumentWriteResult(DocumentWriteOutcome.Unknown, null);
        }
        catch (PlanDocumentException)
        {
            return new DocumentWriteResult(DocumentWriteOutcome.Unknown, null);
        }
    }

    /// <summary>Before anything is sent, a failed read is either a refusal (no access, wrong file) or "try again later".</summary>
    private static DocumentWriteOutcome OutcomeOfReadFailure(PlanDocumentProblem problem) => problem switch
    {
        PlanDocumentProblem.AccessDenied or PlanDocumentProblem.NotFound or PlanDocumentProblem.NotAPlanFile => DocumentWriteOutcome.Refused,
        PlanDocumentProblem.ChangedWhileReading => DocumentWriteOutcome.VersionConflict,
        _ => DocumentWriteOutcome.NotWritten,
    };
}
