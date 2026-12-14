namespace PlanSync.Contracts;

/// <summary>
/// Why a Word plan could not be read or edited safely.
/// Exceptions carry only this code and a row number: never a plan value, so they are safe to log.
/// </summary>
public enum PlanDocumentProblem
{
    /// <summary>No table whose header is exactly "Field | Value".</summary>
    NoPlanTable,

    /// <summary>More than one "Field | Value" table: we refuse to guess which one is the plan.</summary>
    AmbiguousTables,

    /// <summary>A row without exactly two cells, merged cells, a nested table or tracked changes.</summary>
    MalformedTable,

    /// <summary>The header is there but no field follows.</summary>
    NoFieldRows,

    EmptyLabel,

    /// <summary>Two rows normalize to the same field key.</summary>
    DuplicateKey,

    /// <summary>An edit targets a field that is not in the table.</summary>
    UnknownField,

    /// <summary>The same field appears twice in one edit request.</summary>
    DuplicateEdit,

    /// <summary>The cell currently holds something other than the value the edit expects.</summary>
    ValueMismatch,

    /// <summary>The value cell is not a single plain run of text: editing it could damage formatting.</summary>
    UnsafeCell,

    /// <summary>The new value is empty or contains control characters (line breaks, tabs...).</summary>
    InvalidNewValue,

    // ---- Reading the file through Graph (P6). Same rule: a code, never a byte of the file. ----

    /// <summary>Graph refused this app the file (401 or 403): no grant on it, or the consent was revoked.</summary>
    AccessDenied,

    /// <summary>The file does not exist for this identity (404): deleted, or moved to another library.</summary>
    NotFound,

    /// <summary>The file could not be fetched now: throttled, network error, or an unexpected answer.</summary>
    Unavailable,

    /// <summary>The file changed while it was downloaded: the bytes may not match the version, so they are not used.</summary>
    ChangedWhileReading,

    /// <summary>The item is a folder, not a Word document, or larger than the read budget.</summary>
    NotAPlanFile,
}

public sealed class PlanDocumentException(PlanDocumentProblem problem, int? row = null)
    : Exception(row is null ? problem.ToString() : $"{problem} (table row {row})")
{
    public PlanDocumentProblem Problem { get; } = problem;
}

/// <summary>One approved cell change. <see cref="ExpectedCurrent"/> is what the cell must hold right now.</summary>
public sealed record PlanValueEdit(string FieldKey, string ExpectedCurrent, string NewValue);

public enum DocumentWriteOutcome
{
    /// <summary>Exactly one new version of the document was produced.</summary>
    Written,

    /// <summary>The service refused because the file is no longer at the expected version (the If-Match guard).</summary>
    VersionConflict,

    /// <summary>The file holds other values than the ones the proposal was based on.</summary>
    CurrentValueMismatch,

    /// <summary>Protected or no access: the app stays proposal-only.</summary>
    Refused,

    /// <summary>
    /// The file is open for editing in Word or checked out (HTTP 423, observed in P8c): nothing was written.
    /// Unlike <see cref="Refused"/> it goes away by itself once the file is closed, so an approver may click again.
    /// </summary>
    Locked,

    /// <summary>
    /// The replacement did not happen, and a read PROVES the file is unchanged (for example the service was unreachable).
    /// Nothing is retried automatically; an approver may click again.
    /// </summary>
    NotWritten,

    /// <summary>
    /// The replacement may or may not have happened, and reading the file could not tell. Nothing is retried: a person
    /// checks the file's version history.
    /// </summary>
    Unknown,
}

/// <param name="NewVersionId">The version (eTag) produced by the write. Only for <see cref="DocumentWriteOutcome.Written"/>.</param>
/// <param name="VersionLabel">The version people see in the file's history ("3.0"), when the service shows it to the app.</param>
public sealed record DocumentWriteResult(DocumentWriteOutcome Outcome, string? NewVersionId, string? VersionLabel = null);

/// <summary>
/// Reads and replaces the ONE bound Word document. The real implementation uses Graph with a token limited to that
/// file (P6 for read, P8 for write). Reads and writes count as Graph calls in the measurements.
/// </summary>
public interface IPlanDocumentStore
{
    /// <exception cref="PlanDocumentException">The document is not a safely readable plan.</exception>
    Task<PlanDocumentSnapshot> ReadAsync(PlanBinding binding, CancellationToken ct);

    /// <summary>
    /// Changes ONLY the listed value cells, in one replacement, and only if the file is still at
    /// <paramref name="expectedVersionId"/>. The version check must be enforced by the service, not by a prior read.
    /// A refusal (stale version, changed values, protected or locked file, unsafe edit) must be RETURNED as a
    /// <see cref="DocumentWriteOutcome"/> other than <see cref="DocumentWriteOutcome.Written"/>, not thrown. When the outcome
    /// of the replacement is uncertain, the store reconciles by READING the file (never by sending again) and returns
    /// <see cref="DocumentWriteOutcome.Written"/>, <see cref="DocumentWriteOutcome.NotWritten"/> or
    /// <see cref="DocumentWriteOutcome.Unknown"/>. An exception after the write has started is treated as Unknown.
    /// </summary>
    Task<DocumentWriteResult> ReplaceValuesAsync(
        PlanBinding binding,
        string expectedVersionId,
        IReadOnlyList<PlanValueEdit> edits,
        CancellationToken ct);
}
