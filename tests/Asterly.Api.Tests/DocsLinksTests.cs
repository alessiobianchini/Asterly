using System.Text.RegularExpressions;

namespace Asterly.Api.Tests;

/// <summary>Issue 203: the docs wiki keeps working links, and every page is reachable from docs/README.md.</summary>
public sealed partial class DocsLinksTests
{
    [GeneratedRegex(@"\[[^\]]*\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new FileNotFoundException("Asterly.sln was not found above the test binaries.");
    }

    private static IEnumerable<string> DocPages(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}superpowers{Path.DirectorySeparatorChar}"));

    [Fact]
    public void EveryRelativeLinkInTheDocsPointsToAFileThatExists()
    {
        var root = RepoRoot();
        var broken = new List<string>();
        foreach (var page in DocPages(root))
        {
            foreach (Match match in MarkdownLink().Matches(File.ReadAllText(page)))
            {
                var target = match.Groups[1].Value;
                if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith('#'))
                {
                    continue;
                }

                var path = Uri.UnescapeDataString(target.Split('#')[0]);
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, path));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    broken.Add($"{Path.GetRelativePath(root, page)} -> {target}");
                }
            }
        }

        Assert.True(broken.Count == 0, "Broken links:\n" + string.Join('\n', broken));
    }

    [Fact]
    public void TheDocsIndexListsEveryTopLevelPage()
    {
        var root = RepoRoot();
        var indexPath = Path.Combine(root, "docs", "README.md");
        Assert.True(File.Exists(indexPath), "docs/README.md is the entry point of the docs wiki.");
        var index = File.ReadAllText(indexPath);

        var missing = Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md")
            .Select(Path.GetFileName)
            .Where(name => name is not "README.md" && !index.Contains($"]({name}", StringComparison.Ordinal))
            .ToList();

        Assert.True(missing.Count == 0, "Not listed in docs/README.md: " + string.Join(", ", missing));
    }
}
