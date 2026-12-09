using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MAFBot.Api.Endpoints;
using MAFBot.Api.Orchestration;

namespace MAFBot.Api.Tests;

/// <summary>
/// #355: docs/configuration.md shipped defaults that the code no longer uses (the drift that caused #309).
/// The "Default" column must be the value a fresh install actually gets - the shipped appsettings.json value when
/// the file sets the key, otherwise the fallback the code applies when the key is missing. A bump on either side
/// without the other fails <c>dotnet test</c>.
/// </summary>
public sealed class ConfigurationDefaultsDocTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new FileNotFoundException("Directory.Build.props was not found above the test binaries.");
    }

    private static string DocPath() => Path.Combine(RepoRoot(), "docs", "configuration.md");

    /// <summary>Key to Default-cell text, for every "| `Key` | value | ... |" row of the document.</summary>
    private static Dictionary<string, string> DocumentedDefaults()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(DocPath()))
        {
            var cells = line.Split('|');
            if (cells.Length < 3 || !Regex.IsMatch(cells[1], @"^\s*`[A-Za-z][\w.:]*`\s*$"))
            {
                continue;
            }

            var key = cells[1].Trim().Trim('`');
            if (key.Contains(':'))
            {
                result.TryAdd(key, cells[2].Trim());
            }
        }

        return result;
    }

    /// <summary>The raw text of a documented table row, so prose in the Description column counts as documentation.</summary>
    private static string DocumentedRow(string key) =>
        File.ReadAllLines(DocPath()).Single(l => l.Contains($"`{key}`", StringComparison.Ordinal) && l.TrimStart().StartsWith('|', StringComparison.Ordinal));

    /// <summary>The first code span of a Default cell: "`5` (`appsettings.json`)" -> "5".</summary>
    private static string? FirstDocumentedValue(string cell) => Regex.Match(cell, @"`([^`]+)`") is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>Value the code applies when the configuration key is missing (empty configuration).</summary>
    private static Dictionary<string, string> CodeFallbacks()
    {
        var limits = RunLimits.Read(null);
        var resilience = ResilienceOptions.Read(null);
        var outage = LlmOutageRecoveryOptions.Read(null);
        var restart = RestartPolicyOptions.Read(null);
        var compaction = CompactionSettings.Read(null);
        var turbo = new TurboSupervisorOptions();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Limits:MaxTurnsPerRun"] = N(limits.MaxTurnsPerRun),
            ["Limits:MaxTokensPerRun"] = N(limits.MaxTokensPerRun),
            ["Approvals:TimeoutMinutes"] = N(GroupChatOrchestrator.ReadApprovalTimeout(null).TotalMinutes),
            ["Watchdog:MaxResumes"] = N(GroupChatOrchestrator.ReadMaxWatchdogResumes(null)),
            ["Resilience:ConnectTimeoutSeconds"] = N((int)resilience.ConnectTimeout.TotalSeconds),
            ["Resilience:ResponseTimeoutSeconds"] = N((int)resilience.ResponseTimeout.TotalSeconds),
            ["Resilience:BaseDelayMilliseconds"] = N((int)resilience.BaseDelay.TotalMilliseconds),
            ["Resilience:MaxRetryDelaySeconds"] = N((int)resilience.MaxRetryDelay.TotalSeconds),
            ["Resilience:StreamIdleTimeoutSeconds"] = N((int)resilience.StreamIdleTimeout.TotalSeconds),
            ["Resilience:MaxAttempts"] = N(resilience.MaxAttempts),
            ["Resilience:OutageRecovery:Enabled"] = B(outage.Enabled),
            ["Resilience:OutageRecovery:ProbeIntervalSeconds"] = N((int)outage.ProbeInterval.TotalSeconds),
            ["Resilience:OutageRecovery:MaxWaitMinutes"] = N((int)outage.MaxWait.TotalMinutes),
            ["Resilience:OutageRecovery:MaxResumes"] = N(outage.MaxResumes),
            ["Resilience:AutoRestart:Enabled"] = B(restart.Enabled),
            ["Resilience:AutoRestart:MaxRestarts"] = N(restart.MaxRestarts),
            ["Resilience:AutoRestart:WindowMinutes"] = N((int)restart.Window.TotalMinutes),
            ["Compaction:TimeoutSeconds"] = N((int)compaction.Timeout.TotalSeconds),
            ["TurboMode:Supervisor:MaxToolCallsPerRun"] = N(turbo.MaxToolCallsPerRun),
            ["TurboMode:Supervisor:MaxRepeatedCalls"] = N(turbo.MaxRepeatedCalls),
            ["TurboMode:Supervisor:RepeatedCallWindowSeconds"] = N(turbo.RepeatedCallWindowSeconds),
        };

        static string N(double value) => value.ToString(CultureInfo.InvariantCulture);
        static string B(bool value) => value ? "true" : "false";
    }

    private static readonly string[] ShippedKeys =
    [
        "Approvals:TimeoutMinutes",
        "Limits:MaxTurnsPerRun",
        "Limits:MaxTokensPerRun",
        "Watchdog:MaxResumes",
        "Resilience:ConnectTimeoutSeconds",
        "Resilience:ResponseTimeoutSeconds",
        "Resilience:MaxAttempts",
        "Resilience:BaseDelayMilliseconds",
        "Resilience:MaxRetryDelaySeconds",
        "Resilience:StreamIdleTimeoutSeconds",
        "TurboMode:Tier3Supervisor:Enabled",
        "TurboMode:Tier3Supervisor:TimeoutSeconds",
        "TurboMode:Supervisor:MaxToolCallsPerRun",
        "TurboMode:Supervisor:MaxRepeatedCalls",
        "TurboMode:Supervisor:RepeatedCallWindowSeconds",
        "Access:AllowRemote",
        "RateLimiting:ChatPermitsPerMinute",
        "RateLimiting:ApiPermitsPerMinute",
        "Logging:LogLevel:Default",
        "Logging:LogLevel:Microsoft.AspNetCore",
        "Logging:Console:FormatterName",
        "Logging:Console:FormatterOptions:IncludeScopes",
        "Logging:Console:FormatterOptions:UseUtcTimestamp",
    ];

    /// <summary>Values the shipped appsettings.json distributes; null for a key it does not set or sets as a list/object.</summary>
    private static Dictionary<string, string?> ShippedValues()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "src", "MAFBot.Api", "appsettings.json")));
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in ShippedKeys)
        {
            var node = document.RootElement;
            var found = true;
            foreach (var segment in key.Split(':'))
            {
                if (node.TryGetProperty(segment, out var child))
                {
                    node = child;
                }
                else
                {
                    found = false;
                    break;
                }
            }

            result[key] = found ? node.ValueKind switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => node.GetRawText(),
                JsonValueKind.String => node.GetString(),
                _ => null,
            } : null;
        }

        return result;
    }

    [Fact]
    public void EveryDocumentedDefaultIsTheValueAFreshInstallGets()
    {
        var documented = DocumentedDefaults();
        var fallbacks = CodeFallbacks();
        var shipped = ShippedValues();

        foreach (var key in fallbacks.Keys.Concat(shipped.Keys).Distinct(StringComparer.Ordinal))
        {
            var expected = shipped.TryGetValue(key, out var s) && s is not null
                ? s
                : fallbacks.TryGetValue(key, out var f) ? f : null;
            Assert.NotNull(expected);
            Assert.True(documented.TryGetValue(key, out var cell), $"{key} is read by the code but missing from docs/configuration.md");
            Assert.NotNull(cell);
            var value = FirstDocumentedValue(cell!);
            Assert.NotNull(value);
            Assert.True(value == expected, $"{key}: documented default is \"{cell}\", a fresh install gets {expected}");
        }
    }

    [Fact]
    public void WhereTheShippedValueAndTheCodeFallbackDifferTheDocSaysSo()
    {
        var documented = DocumentedDefaults();
        var shipped = ShippedValues();
        foreach (var (key, fallback) in CodeFallbacks())
        {
            if (!shipped.TryGetValue(key, out var s) || s is null || s == fallback)
            {
                continue; // no divergence to explain
            }

            Assert.True(documented.TryGetValue(key, out _), $"{key} is missing from docs/configuration.md");
            Assert.True(DocumentedRow(key).Contains($"`{fallback}`", StringComparison.Ordinal),
                $"{key}: ships {s} but falls back to {fallback} when unset; the row must document both");
        }
    }

    [Fact]
    public void TheEnvironmentVariableExampleOverridesADocumentedKeyAndLowersIt()
    {
        var example = Regex.Match(File.ReadAllText(DocPath()), @"`(\w+)__(\w+)=([^`]+)`");
        Assert.True(example.Success, "the environment-variable example is missing from docs/configuration.md");
        var key = $"{example.Groups[1].Value}:{example.Groups[2].Value}";
        var documented = DocumentedDefaults();
        Assert.True(documented.TryGetValue(key, out var cell), $"the example overrides {key}, which the document does not list");
        if (!double.TryParse(example.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exampleValue)
            || !double.TryParse(FirstDocumentedValue(cell!)?.Replace("_", string.Empty), NumberStyles.Integer, CultureInfo.InvariantCulture, out var defaultValue))
        {
            return; // a non-numeric example (a path, a level) has nothing to compare
        }

        // Raising a global cap by environment is not what the document promises. An example far below the default is
        // also indistinguishable from a leftover of an older default, which is how 300000 survived the #309 bump.
        Assert.True(exampleValue < defaultValue, $"{key}: the example sets {exampleValue}, which is above the documented default {defaultValue}");
        Assert.True(exampleValue >= defaultValue / 10, $"{key}: the example sets {exampleValue}, more than 10x below the documented default {defaultValue}");
    }

    [Fact]
    public void TheChatMessageLengthRowMatchesTheEndpointConstant()
    {
        var row = File.ReadAllLines(DocPath()).Single(l => l.Contains("chat message length", StringComparison.Ordinal));
        var documented = Regex.Match(row, @"`(\d+)`");
        Assert.True(documented.Success, "the chat message length row lost its documented value");
        Assert.Equal(ChatAguiEndpoints.MaxMessageLength, int.Parse(documented.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheCodeConstantsTheAssertionsAboveRelyOnArePinned()
    {
        // If one of these changes, the docs test above only catches it for keys still listed there; pinning them here
        // keeps the drift visible in the diff even when a whole row is deleted from the document.
        Assert.Equal(50, RunLimits.DefaultMaxTurnsPerRun);
        Assert.Equal(5_000_000, RunLimits.DefaultMaxTokensPerRun);
        Assert.Equal(180, RoomMemoryCompactor.DefaultTimeout.TotalSeconds);
        Assert.Equal(2, GroupChatOrchestrator.ReadMaxWatchdogResumes(null));
        Assert.Equal(30, GroupChatOrchestrator.ReadApprovalTimeout(null).TotalMinutes);
        Assert.Equal(3, RestartPolicy.DefaultMaxRestarts);
        Assert.Equal(10, (int)RestartPolicy.DefaultWindow.TotalMinutes);
        Assert.Equal(100000, ChatAguiEndpoints.MaxMessageLength);
    }
}
