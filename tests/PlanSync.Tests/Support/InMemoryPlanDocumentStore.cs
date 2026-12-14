using PlanSync.Contracts;
using PlanSync.Modules.PlanDocument;

namespace PlanSync.Tests.Support;

/// <summary>
/// An in-memory stand-in for the SharePoint file, working on REAL .docx bytes (the same reader and writer as production).
/// It behaves like the service it replaces: every successful write creates a new version, and a write that names an
/// old version is refused by the "service" itself (the If-Match guard), not by a check made beforehand.
/// </summary>
public sealed class InMemoryPlanDocumentStore : IPlanDocumentStore
{
    private readonly object gate = new();
    private byte[] bytes = LaunchPlanDocxBuilder.CreateBytes();
    private int version = 1;
    private int reads;
    private int writes;

    public int ReadCount => Volatile.Read(ref reads);

    /// <summary>Number of writes that produced a new version of the document.</summary>
    public int WriteCount => Volatile.Read(ref writes);

    public string CurrentVersion { get { lock (gate) { return $"v{version}"; } } }

    /// <summary>A protected or locked file: every write is refused.</summary>
    public bool IsProtected { get; set; }

    /// <summary>Runs just before the service checks the version, to simulate someone saving the file at the worst moment.</summary>
    public Action? BeforeWrite { get; set; }

    /// <summary>
    /// When set, the next write does NOT touch the file and returns this outcome instead (NotWritten, Unknown...): what the
    /// real store reports when the service was unreachable or its answer was lost.
    /// </summary>
    public DocumentWriteOutcome? NextWriteOutcome { get; set; }

    /// <summary>Where people open the file (Graph webUrl).</summary>
    public static readonly Uri WebUrl = new("https://contoso.sharepoint.com/sites/launch/Shared%20Documents/Launch%20plan.docx");

    public byte[] Bytes { get { lock (gate) { return [.. bytes]; } } }

    /// <summary>Someone edits the file in Word: new content, new version.</summary>
    public void EditByHand(IEnumerable<(string Field, string Value)> rows)
    {
        lock (gate)
        {
            bytes = LaunchPlanDocxBuilder.CreateBytes(rows);
            version++;
        }
    }

    public Task<PlanDocumentSnapshot> ReadAsync(PlanBinding binding, CancellationToken ct)
    {
        Interlocked.Increment(ref reads);
        lock (gate)
        {
            return Task.FromResult(PlanTableReader.Read(bytes, binding.DriveId, binding.ItemId, $"v{version}") with { WebUrl = WebUrl });
        }
    }

    public Task<DocumentWriteResult> ReplaceValuesAsync(
        PlanBinding binding, string expectedVersionId, IReadOnlyList<PlanValueEdit> edits, CancellationToken ct)
    {
        BeforeWrite?.Invoke();

        lock (gate)
        {
            if (NextWriteOutcome is { } forced)
            {
                NextWriteOutcome = null;
                return Task.FromResult(new DocumentWriteResult(forced, null));
            }

            if (IsProtected)
            {
                return Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.Refused, null));
            }

            if (expectedVersionId != $"v{version}")
            {
                return Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.VersionConflict, null));
            }

            try
            {
                bytes = PlanTableWriter.ApplyEdits(bytes, edits);
            }
            catch (PlanDocumentException e) when (e.Problem == PlanDocumentProblem.ValueMismatch)
            {
                return Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.CurrentValueMismatch, null));
            }
            catch (PlanDocumentException)
            {
                return Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.Refused, null));
            }

            version++;
            Interlocked.Increment(ref writes);
            return Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.Written, $"v{version}", $"{version}.0"));
        }
    }
}
