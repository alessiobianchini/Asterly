using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Asterly.Api.Tests;

/// <summary>Issue 243: the numeric Default in docs/configuration.md must equal the value appsettings.json ships.</summary>
public sealed class ConfigurationDocTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "configuration.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("docs/configuration.md was not found above the test binaries."), .. parts]);
    }

    private static JsonElement? Resolve(JsonElement root, string key)
    {
        var current = root;
        foreach (var part in key.Split(':'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }

        return current;
    }

    [Fact]
    public void NumericDefaultsMatchShippedAppsettings()
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(RepoFile("src", "Asterly.Api", "appsettings.json")));
        var mismatches = new List<string>();
        var checkedRows = 0;
        foreach (var line in File.ReadAllLines(RepoFile("docs", "configuration.md")))
        {
            var cells = line.Split('|');
            if (cells.Length < 4)
            {
                continue;
            }

            var key = Regex.Match(cells[1], @"^\s*`([A-Za-z0-9:]+)`\s*$");
            var documented = Regex.Match(cells[2], @"^\s*`(\d+(?:\.\d+)?)`");
            if (!key.Success || !documented.Success || Resolve(settings.RootElement, key.Groups[1].Value) is not { ValueKind: JsonValueKind.Number } shipped)
            {
                continue;
            }

            checkedRows++;
            if (shipped.GetDouble() != double.Parse(documented.Groups[1].Value, CultureInfo.InvariantCulture))
            {
                mismatches.Add($"{key.Groups[1].Value}: docs {documented.Groups[1].Value}, appsettings {shipped.GetRawText()}");
            }
        }

        Assert.True(checkedRows >= 10, $"Only {checkedRows} rows were compared; the table parser no longer matches the doc.");
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }
}
