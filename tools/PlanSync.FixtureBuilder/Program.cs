using System.Text.Json;
using PlanSync.TestSupport;

// Creates the reference files of benchmark/ that are generated rather than hand-written.
// Both outputs are create-only: an existing file is NEVER overwritten (the originals are immutable,
// and results.csv may already contain measured results).

string benchmark = WorkspaceRoot.Combine("benchmark");
string docxPath = Path.Combine(benchmark, "fixtures", "Launch-plan.docx");
string gridPath = Path.Combine(benchmark, "results.csv");

CreateOnce(docxPath, () =>
{
    Directory.CreateDirectory(Path.GetDirectoryName(docxPath)!);
    LaunchPlanDocxBuilder.Create(docxPath);
});

CreateOnce(gridPath, () => File.WriteAllLines(gridPath, BuildEmptyGrid(Path.Combine(benchmark, "cases.json"))));

static void CreateOnce(string path, Action create)
{
    string relative = Path.GetRelativePath(WorkspaceRoot.Path, path);
    if (File.Exists(path))
    {
        Console.WriteLine($"SKIP    {relative} already exists (reference files are never overwritten).");
        return;
    }

    create();
    Console.WriteLine($"CREATED {relative}");
}

// One NOT_RUN row per case and per execution mode that the case declares. Runs and measurements are filled in later.
static IEnumerable<string> BuildEmptyGrid(string casesPath)
{
    string[] columns =
    [
        "case_id", "execution_mode", "run", "start_type", "status", "evidence_refs",
        "setup_ms", "first_progress_ms", "time_to_card_ms", "approval_to_confirmation_ms",
        "graph_calls", "model_calls", "input_tokens", "output_tokens", "est_model_cost_usd",
        "writes", "manual_approvals", "notes",
    ];

    yield return string.Join(',', columns);

    using JsonDocument cases = JsonDocument.Parse(File.ReadAllText(casesPath));
    foreach (JsonElement testCase in cases.RootElement.GetProperty("cases").EnumerateArray())
    {
        string id = testCase.GetProperty("id").GetString()!;
        foreach (JsonElement mode in testCase.GetProperty("modes").EnumerateArray())
        {
            string[] row = new string[columns.Length];
            Array.Fill(row, string.Empty);
            row[0] = id;
            row[1] = mode.GetString()!;
            row[4] = "NOT_RUN";
            yield return string.Join(',', row);
        }
    }
}
