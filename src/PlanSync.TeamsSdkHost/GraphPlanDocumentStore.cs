using PlanSync.Contracts;
using PlanSync.Modules.Graph;
using PlanSync.Modules.PlanDocument;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// The real <see cref="IPlanDocumentStore"/>: the bytes of the ONE bound file come from Graph (<see cref="GraphFileReader"/>),
/// and its "Field | Value" table is read by Open XML (<see cref="PlanTableReader"/>). No model reads the plan.
/// It lives in the host because it joins two modules that must not know each other (Graph and PlanDocument).
/// </summary>
internal sealed class GraphPlanDocumentStore(GraphFileReader files) : IPlanDocumentStore
{
    public async Task<PlanDocumentSnapshot> ReadAsync(PlanBinding binding, CancellationToken ct)
    {
        DownloadedFile file = await files.ReadAsync(binding.DriveId, binding.ItemId, ct);
        return PlanTableReader.Read(file.Content, binding.DriveId, binding.ItemId, file.VersionId);
    }

    /// <summary>
    /// P6 is read-only: the app holds a READ grant on the file and nothing is ever written. The write (with a service-side
    /// version guard) comes in P8, after its own approval. A refusal is returned, as the contract requires.
    /// </summary>
    public Task<DocumentWriteResult> ReplaceValuesAsync(
        PlanBinding binding, string expectedVersionId, IReadOnlyList<PlanValueEdit> edits, CancellationToken ct)
        => Task.FromResult(new DocumentWriteResult(DocumentWriteOutcome.Refused, null));
}
