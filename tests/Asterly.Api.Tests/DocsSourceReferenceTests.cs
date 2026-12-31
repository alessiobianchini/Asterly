using System.Text.RegularExpressions;

namespace Asterly.Api.Tests;

/// <summary>
/// The guides name source files, never line numbers: nothing updates a number when the code above it moves, and most
/// of them ended up pointing at unrelated lines. Decision records are dated notes, so they keep theirs.
/// </summary>
public partial class DocsSourceReferenceTests
{
    [GeneratedRegex(@"\.(?:cs|ps1|yml|tsx?|mjs|json|iss|props|csproj|md):\d+|`:\d+(?:[-,]\d+)*`")]
    private static partial Regex LineReference();

    [Fact]
    public void Guides_NameSourceFilesWithoutLineNumbers()
    {
        var root = RepositoryRoot();
        string[] guides =
        [
            Path.Combine(root, "README.md"),
            Path.Combine(root, "SECURITY.md"),
            Path.Combine(root, "CONTRIBUTING.md"),
            .. Directory.GetFiles(Path.Combine(root, "docs"), "*.md")
        ];

        var found = guides.SelectMany(path => File.ReadLines(path)
            .Select((text, index) => (Match: LineReference().Match(text), Line: index + 1))
            .Where(hit => hit.Match.Success)
            .Select(hit => $"{Path.GetFileName(path)}:{hit.Line} cites {hit.Match.Value}"));

        Assert.Empty(found);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Asterly.sln was not found above the test output folder.");
    }
}
