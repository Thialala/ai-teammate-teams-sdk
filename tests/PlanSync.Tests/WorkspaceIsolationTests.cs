using System.Xml.Linq;
using PlanSync.Tests.Support;

namespace PlanSync.Tests;

/// <summary>
/// This workspace owns its whole solution: no project may reference a project outside of it
/// (no sibling workspace, no shared folder), and no nested repository may exist.
/// </summary>
public class WorkspaceIsolationTests
{
    [Fact]
    public void Every_project_reference_stays_inside_the_workspace()
    {
        string root = Path.GetFullPath(WorkspaceRoot.Path) + Path.DirectorySeparatorChar;

        foreach (string project in EnumerateProjects())
        {
            string folder = Path.GetDirectoryName(project)!;
            IEnumerable<string> references = XDocument.Load(project)
                .Descendants("ProjectReference")
                .Select(r => (string?)r.Attribute("Include"))
                .OfType<string>();

            foreach (string reference in references)
            {
                string target = Path.GetFullPath(Path.Combine(folder, reference.Replace('\\', Path.DirectorySeparatorChar)));
                Assert.True(target.StartsWith(root, StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetFileName(project)} references '{reference}', which is outside the workspace.");
            }
        }
    }

    [Fact]
    public void No_nested_git_repository_exists_below_the_workspace_root()
    {
        string[] nested = [.. Directory.EnumerateDirectories(WorkspaceRoot.Path, ".git", SearchOption.AllDirectories)
            .Where(d => !string.Equals(Path.GetDirectoryName(d), WorkspaceRoot.Path.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))];

        Assert.Empty(nested);
    }

    private static IEnumerable<string> EnumerateProjects()
        => Directory.EnumerateFiles(WorkspaceRoot.Path, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
}
