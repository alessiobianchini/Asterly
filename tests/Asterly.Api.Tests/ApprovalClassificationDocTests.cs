using System.Text.RegularExpressions;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>#284: APPROVAL_CLASSIFICATION.md and the registry must say the same thing, and the sensitive tiers are pinned.</summary>
public sealed class ApprovalClassificationDocTests
{
    private static string DocPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "APPROVAL_CLASSIFICATION.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new FileNotFoundException("APPROVAL_CLASSIFICATION.md was not found above the test binaries."), "APPROVAL_CLASSIFICATION.md");
    }

    /// <summary>Tool name to tier for every row of the "Built-in tools" table that has a fixed tier.</summary>
    private static Dictionary<string, ApprovalTier> TableTiers()
    {
        var result = new Dictionary<string, ApprovalTier>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(DocPath()))
        {
            var cells = line.Split('|');
            if (cells.Length < 4)
            {
                continue;
            }

            var tierMatch = Regex.Match(cells[2], @"^\s*Tier ([0-3])\s*$");
            if (!tierMatch.Success)
            {
                continue;
            }

            foreach (Match name in Regex.Matches(cells[1], "`([a-z_]+)`"))
            {
                result[name.Groups[1].Value] = (ApprovalTier)int.Parse(tierMatch.Groups[1].Value);
            }
        }

        return result;
    }

    [Fact]
    public void EveryExplicitlyClassifiedToolIsInTheTableWithTheSameTier()
    {
        var table = TableTiers();

        foreach (var (name, tier) in ApprovalClassificationRegistry.ExplicitToolTiers)
        {
            if (name is "terminal_exec" or "terminal_exec_critical" or "shell")
            {
                continue; // contextual: the table row says so
            }

            Assert.True(table.TryGetValue(name, out var documented), $"'{name}' is classified in code but missing from APPROVAL_CLASSIFICATION.md");
            Assert.Equal(tier, documented);
        }
    }

    [Fact]
    public void EveryToolInTheTableIsClassifiedInCode()
    {
        foreach (var (name, documented) in TableTiers())
        {
            Assert.True(ApprovalClassificationRegistry.ExplicitToolTiers.TryGetValue(name, out var tier), $"'{name}' is in the table but not classified in code");
            Assert.Equal(tier, documented);
        }
    }

    [Theory]
    [InlineData("cli_run_agent", ApprovalTier.Tier3)]
    [InlineData("github_comment", ApprovalTier.Tier3)]
    [InlineData("room_write_file", ApprovalTier.Tier1)]
    [InlineData("room_edit_file", ApprovalTier.Tier1)]
    [InlineData("room_read_file", ApprovalTier.Tier0)]
    [InlineData("skill_load", ApprovalTier.Tier0)]
    [InlineData("notify_webhook", ApprovalTier.Tier3)]
    public void TheSensitiveTiersArePinned(string tool, ApprovalTier expected)
    {
        Assert.Equal(expected, ApprovalClassificationRegistry.ExplicitToolTiers[tool]);
    }
}
