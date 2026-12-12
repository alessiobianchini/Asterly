using Asterly.Api.Agents;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 496: the Role mapping table in docs/default-skills.md must agree with DefaultSkillCatalog.Profiles.
/// Issue 461 had to fix code, test and doc by hand; this pins them together so they cannot drift again.
/// </summary>
public sealed class DefaultSkillsDocTests
{
    /// <summary>The two skills every profile except the baseline gets, described in prose rather than in the table.</summary>
    private static readonly string[] SharedOwnSkills = ["asterly-conventions", "memory-first"];

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "default-skills.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("docs/default-skills.md was not found above the test binaries."), .. parts]);
    }

    private static Dictionary<string, string> IdsByDisplayName =>
        DefaultSkillCatalog.Skills.ToDictionary(s => s.Name, s => s.Id, StringComparer.Ordinal);

    /// <summary>Parses the "| `profile` | names | Additional skills |" rows of the Role mapping table.</summary>
    private static List<(string ProfileId, string[] AdditionalNames)> ReadRoleMappingTable()
    {
        var rows = new List<(string, string[])>();
        var inTable = false;
        foreach (var line in File.ReadAllLines(RepoFile("docs", "default-skills.md")))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inTable = line.StartsWith("## Role mapping", StringComparison.Ordinal);
                continue;
            }

            if (!inTable)
            {
                continue;
            }

            var cells = line.Split('|');
            if (cells.Length < 5)
            {
                continue;
            }

            var profile = cells[1].Trim();
            if (!profile.StartsWith('`') || !profile.EndsWith('`'))
            {
                // The header and separator rows, and any prose line, are not profile rows.
                continue;
            }

            rows.Add((profile.Trim('`'), SplitAdditional(cells[3])));
        }

        return rows;
    }

    private static string[] SplitAdditional(string cell)
    {
        cell = cell.Trim();
        return cell.Length == 0 || cell.Equals("None", StringComparison.OrdinalIgnoreCase)
            ? []
            : cell.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void RoleMappingTableCoversEveryCatalogProfile()
    {
        var documented = ReadRoleMappingTable();

        Assert.True(documented.Count > 0, "No role-mapping rows were parsed; the doc table no longer matches this parser.");
        Assert.Equal(
            DefaultSkillCatalog.Profiles.Select(p => p.Id).Order(StringComparer.Ordinal),
            documented.Select(d => d.ProfileId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DocumentedAdditionalSkillsMatchTheProfileSkillIds()
    {
        var idsByName = IdsByDisplayName;
        var mismatches = new List<string>();

        foreach (var (profileId, additionalNames) in ReadRoleMappingTable())
        {
            var profile = DefaultSkillCatalog.Profiles.Single(p => p.Id == profileId);
            var unknown = additionalNames.Where(n => !idsByName.ContainsKey(n)).ToArray();
            if (unknown.Length > 0)
            {
                mismatches.Add($"{profileId}: documented skill(s) {string.Join(", ", unknown)} are not in DefaultSkillCatalog.Skills");
                continue;
            }

            var expected = additionalNames.Select(n => idsByName[n]).ToHashSet(StringComparer.Ordinal);
            if (profileId != "general")
            {
                foreach (var own in SharedOwnSkills)
                {
                    expected.Add(own);
                }
            }

            var actual = profile.SkillIds.ToHashSet(StringComparer.Ordinal);
            if (!expected.SetEquals(actual))
            {
                var missing = actual.Except(expected).Order(StringComparer.Ordinal);
                var extra = expected.Except(actual).Order(StringComparer.Ordinal);
                mismatches.Add($"{profileId}: catalog [{string.Join(", ", actual.Order(StringComparer.Ordinal))}], "
                    + $"doc [{string.Join(", ", expected.Order(StringComparer.Ordinal))}]"
                    + (missing.Any() ? $" - undocumented in the table: {string.Join(", ", missing)}" : string.Empty)
                    + (extra.Any() ? $" - documented but not in the catalog: {string.Join(", ", extra)}" : string.Empty));
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }
}
