using System.Text.RegularExpressions;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// The application is ONE project and its modules are folders (docs/adr/0001). The compiler therefore no longer
/// stops a module from using another one, or from reaching for an SDK it must not know. These tests do it instead:
/// they scan the source of every folder and check its namespace, the modules it uses and the SDKs it uses.
///
/// The scan is text based, so it is less strict than a compiler: it exists to catch honest mistakes, not sabotage.
/// </summary>
public class ArchitectureTests
{
    private const string HostFolder = "(host)";
    private const string ContractsFolder = "Contracts";
    private const string TeamsSdk = "Teams SDK";
    private const string AgentFramework = "Agent Framework";
    private const string AzureSdk = "Azure SDK";
    private const string OpenXml = "Open XML";

    private static readonly string[] Modules = ["Teams", "Context", "Decisions", "PlanDocument", "Approval", "Progress", "Graph"];

    // Which external SDK each folder may use. Everything else is forbidden there.
    private static readonly Dictionary<string, string[]> AllowedSdks = new()
    {
        [ContractsFolder] = [],
        ["Teams"] = [TeamsSdk],
        ["Progress"] = [TeamsSdk],
        ["Context"] = [],
        ["Decisions"] = [AgentFramework, AzureSdk],
        ["PlanDocument"] = [OpenXml],
        ["Approval"] = [],
        ["Graph"] = [],
        [HostFolder] = [TeamsSdk, AgentFramework, AzureSdk],
    };

    private static readonly (string Name, Regex Pattern)[] SdkNamespaces =
    [
        (TeamsSdk, new Regex(@"(?<![\w.])Microsoft\.Teams\b")),
        (AgentFramework, new Regex(@"(?<![\w.])Microsoft\.(Agents|Extensions\.AI)\b")),

        // The OpenAI client (model calls with the resource's API key) counts as model access, like Agent Framework.
        (AgentFramework, new Regex(@"(?<![\w.])OpenAI\.[A-Z]\w*|\busing\s+OpenAI\s*;")),
        (AzureSdk, new Regex(@"(?<![\w.])Azure\.\w")),
        (OpenXml, new Regex(@"(?<![\w.])DocumentFormat\.OpenXml\b")),
    ];

    [Fact]
    public void Every_source_file_respects_the_rules_of_its_folder()
    {
        (string Folder, string RelativePath, string Source)[] files = [.. ReadApplicationSources()];

        // Guard against a vacuous test: the scan must really see the shared vocabulary and the host.
        Assert.Contains(files, f => f.Folder == ContractsFolder);
        Assert.Contains(files, f => f.Folder == HostFolder);

        string[] violations = [.. files.SelectMany(f => FindViolations(f.Folder, f.Source).Select(v => $"{f.RelativePath}: {v}"))];

        Assert.Empty(violations);
    }

    [Fact]
    public void Code_that_can_reach_the_teams_sdk_never_sends_a_message_that_could_land_at_channel_level()
    {
        // SendAsync (app level or turn level) posts to a conversation as given: without a reply chain it creates a new
        // message at channel level. PlanSync only REPLIES into a thread (guide §3), through ReplyAsync. The scan covers
        // the folders allowed to use the Teams SDK; elsewhere a SendAsync is an HTTP call (Graph). Comments are ignored.
        string[] teamsFolders = [.. AllowedSdks.Where(a => a.Value.Contains(TeamsSdk)).Select(a => a.Key)];
        (string Folder, string RelativePath, string Source)[] files = [.. ReadApplicationSources().Where(f => teamsFolders.Contains(f.Folder))];
        Assert.Contains(files, f => f.Folder == "Teams");

        string[] offenders = [.. files
            .Where(f => Regex.IsMatch(
                Regex.Replace(f.Source, @"/\*.*?\*/|//[^\r\n]*", string.Empty, RegexOptions.Singleline),
                @"\.Send(Activity)?Async\s*\("))
            .Select(f => f.RelativePath)];

        Assert.Empty(offenders);
    }

    [Fact]
    public void Every_module_folder_exists_and_explains_its_role()
    {
        foreach (string module in Modules)
        {
            string readme = WorkspaceRoot.Combine("src", "PlanSync.TeamsSdkHost", module, "README.md");
            Assert.True(File.Exists(readme), $"Module folder '{module}' must exist with a README.md describing its role.");
        }
    }

    [Theory]
    [InlineData("Decisions", "namespace PlanSync.Modules.Decisions;\nusing PlanSync.Modules.PlanDocument;", "module 'PlanDocument'")]
    [InlineData("Decisions", "namespace PlanSync.Modules.Decisions;\nusing DocumentFormat.OpenXml;", "Open XML")]
    [InlineData("Contracts", "namespace PlanSync.Contracts;\nusing Microsoft.Teams.Apps;", "Teams SDK")]
    [InlineData("Context", "namespace PlanSync.Modules.Context;\nvar c = new Azure.Identity.AzureCliCredential();", "Azure SDK")]
    [InlineData("Teams", "namespace PlanSync.Modules.Teams;\nusing Microsoft.Agents.AI;", "Agent Framework")]
    [InlineData("Approval", "namespace PlanSync.Modules.Approval;\nusing Microsoft.Extensions.AI;", "Agent Framework")]
    [InlineData("Graph", "namespace PlanSync.Modules.Graph;\nusing OpenAI;", "Agent Framework")]
    [InlineData("Context", "namespace PlanSync.Modules.Context;\nvar c = new OpenAI.Chat.ChatClient(\"m\", \"k\");", "Agent Framework")]
    [InlineData("Approval", "namespace PlanSync.Modules.Context;", "namespace")]
    [InlineData("Progress", "namespace PlanSync.Modules.Progress;\nvar h = PlanSync.TeamsSdkHost.SocketHost.RunAsync;", "host")]
    [InlineData("PlanDocument", "namespace PlanSync.Modules.PlanDocument;\nusing Microsoft.Teams.Apps;", "Teams SDK")]
    [InlineData("(host)", "using DocumentFormat.OpenXml;", "Open XML")]
    public void Detector_flags_forbidden_dependencies(string folder, string source, string expectedFragment)
    {
        IReadOnlyList<string> violations = FindViolations(folder, source);

        Assert.Contains(violations, v => v.Contains(expectedFragment, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Progress", "namespace PlanSync.Modules.Progress;\nusing Microsoft.Teams.Apps;\nusing PlanSync.Contracts;")]
    [InlineData("Decisions", "namespace PlanSync.Modules.Decisions.Extraction;\nusing Azure.Identity;\nusing Microsoft.Agents.AI;")]
    [InlineData("PlanDocument", "namespace PlanSync.Modules.PlanDocument;\nusing DocumentFormat.OpenXml.Packaging;")]
    [InlineData("(host)", "using PlanSync.Modules.Teams;\nusing PlanSync.Modules.Decisions;\nusing Microsoft.Teams.Apps;")]
    [InlineData("Decisions", "namespace PlanSync.Modules.Decisions;\n// using DocumentFormat.OpenXml;  (a comment is not a dependency)")]
    public void Detector_accepts_allowed_dependencies(string folder, string source)
        => Assert.Empty(FindViolations(folder, source));

    private static IReadOnlyList<string> FindViolations(string folder, string source)
    {
        string code = Regex.Replace(source, @"/\*.*?\*/|//[^\r\n]*", string.Empty, RegexOptions.Singleline);
        List<string> problems = [];

        // 1. The namespace must match the folder; otherwise the checks below could be bypassed.
        if (folder != HostFolder)
        {
            string expected = folder == ContractsFolder ? "PlanSync.Contracts" : $"PlanSync.Modules.{folder}";
            Match declared = Regex.Match(code, @"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline);
            string? actual = declared.Success ? declared.Groups[1].Value : null;
            if (actual != expected && actual?.StartsWith(expected + ".", StringComparison.Ordinal) != true)
            {
                problems.Add($"namespace must be '{expected}' (or below it), found '{actual ?? "none"}'");
            }
        }

        // 2. A module only knows the shared vocabulary, never another module. The host may wire all of them.
        if (folder != HostFolder)
        {
            foreach (string other in Regex.Matches(code, @"PlanSync\.Modules\.(\w+)").Select(m => m.Groups[1].Value).Distinct())
            {
                if (other != folder)
                {
                    problems.Add($"must not use module '{other}'");
                }
            }

            if (Regex.IsMatch(code, @"PlanSync\.TeamsSdkHost\b"))
            {
                problems.Add("must not depend on the host (the host depends on the modules, never the reverse)");
            }
        }

        // 3. Each external SDK is confined to the folders that need it.
        string[] allowed = AllowedSdks[folder];
        foreach ((string name, Regex pattern) in SdkNamespaces)
        {
            if (!allowed.Contains(name) && pattern.IsMatch(code))
            {
                problems.Add($"must not use the {name}");
            }
        }

        return problems;
    }

    private static IEnumerable<(string Folder, string RelativePath, string Source)> ReadApplicationSources()
    {
        string root = WorkspaceRoot.Combine("src", "PlanSync.TeamsSdkHost");
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            string[] parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts[0] is "bin" or "obj")
            {
                continue;
            }

            bool inModuleFolder = parts.Length > 1 && (parts[0] == ContractsFolder || Modules.Contains(parts[0]));
            yield return (inModuleFolder ? parts[0] : HostFolder, relative, File.ReadAllText(file));
        }
    }
}
