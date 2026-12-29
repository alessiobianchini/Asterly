using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

/// <summary>
/// #355: docs/configuration.md shipped defaults that the code no longer uses (the drift that caused #309).
/// The "Default" column must be the value a fresh install actually gets - the shipped appsettings.json value when
/// the file sets the key, otherwise the fallback the code applies when the key is missing. A bump on either side
/// without the other fails <c>dotnet test</c>, and the coverage is bidirectional: a documented row that no
/// assertion classifies fails too, so deleting or adding a row cannot pass silently.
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

    /// <summary>Documented configuration keys that carry no section prefix, so the colon test below cannot see them.</summary>
    private static readonly string[] KeysWithoutColon = ["AllowedHosts"];

    /// <summary>True for a configuration table row: first cell is a single code span and that key is a configuration key.</summary>
    private static bool IsConfigurationRow(string line)
    {
        if (!line.TrimStart().StartsWith('|', StringComparison.Ordinal) || line.Split('|') is not { Length: >= 3 } cells
            || !Regex.IsMatch(cells[1], @"^\s*`[A-Za-z][\w.:]*`\s*$"))
        {
            return false;
        }

        var key = cells[1].Trim().Trim('`');

        // The colon separates Section:Key. Rows of the GitHub tool table are single identifiers as well, and a
        // keyless row is only configuration if it is one of the unprefixed keys the document actually lists.
        return key.Contains(':') || KeysWithoutColon.Contains(key, StringComparer.Ordinal);
    }

    /// <summary>Key to Default-cell text, for every "| `Key` | value | ... |" row of the document.</summary>
    private static Dictionary<string, string> DocumentedDefaults()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(DocPath()))
        {
            if (!IsConfigurationRow(line))
            {
                continue;
            }

            var cells = line.Split('|');
            result.TryAdd(cells[1].Trim().Trim('`'), cells[2].Trim());
        }

        return result;
    }

    /// <summary>
    /// The raw text of the row that documents <paramref name="key"/>, matched on its first cell only so prose in the
    /// Description column cannot select the wrong row, with an explicit message if the key is listed twice or absent.
    /// </summary>
    private static string DocumentedRow(string key)
    {
        var rows = File.ReadAllLines(DocPath())
            .Where(l => IsConfigurationRow(l) && l.Split('|')[1].Trim().Trim('`') == key)
            .ToList();
        Assert.True(rows.Count == 1, $"docs/configuration.md lists {rows.Count} rows for {key}; expected exactly one.");

        return rows[0];
    }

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

        // Automation needs one listed room, otherwise Read reports the master switch as off (NoRoomsMeansDisabled).
        var automation = RoomAutomationOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Automation:Rooms:0:Name"] = "MAFBot" })
            .Build());
        var automationRoom = automation.Rooms[0];
        var scheduledBackup = ScheduledBackupOptions.Read(null);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Audit:EventLog:Enabled"] = B(AuditForwarder.IsEnabled(new ConfigurationBuilder().Build())),
            ["Audit:EventLog:Source"] = EventLogAuditSink.DefaultSource,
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
            ["TurboMode:Allowed"] = B(TurboModePolicy.IsAllowed(null)),
            ["Automation:Enabled"] = B(automation.Enabled),
            ["Automation:TickSeconds"] = N(automation.TickInterval.TotalSeconds),
            ["Automation:Rooms:N:HeartbeatMinutes"] = N(automationRoom.HeartbeatMinutes),
            ["Automation:Rooms:N:StallMinutes"] = N(automationRoom.StallMinutes),
            ["Automation:Rooms:N:MaxNudgesPerWindow"] = N(automationRoom.MaxNudgesPerWindow),
            ["Automation:Rooms:N:WindowHours"] = N(automationRoom.WindowHours),
            ["Backup:Scheduled:Enabled"] = B(scheduledBackup.Enabled),
            ["Backup:Scheduled:IntervalHours"] = N((int)scheduledBackup.Interval.TotalHours),
            ["Backup:Scheduled:Keep"] = N(scheduledBackup.Keep),
            ["SystemDoctor:LowDiskSpaceThresholdBytes"] = N(SystemDoctor.DefaultLowDiskSpaceThresholdBytes),
            // #597: chat history is kept forever until the operator sets the key; 0 is the documented "keep" value.
            ["Chat:RetentionDays"] = N(Asterly.Api.Data.DatabaseMaintenance.DefaultChatRetentionDays),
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
        "TurboMode:Supervisor:BlockedCommands",
        "TurboMode:Supervisor:BlockedPaths",
        "TurboMode:Supervisor:AllowedExternalHosts",
        "Access:AllowRemote",
        "RateLimiting:ChatPermitsPerMinute",
        "RateLimiting:ApiPermitsPerMinute",
        "RateLimiting:HealthPermitsPerMinute",
        "Cors:AllowedOrigins",
        "Logging:LogLevel:Default",
        "Logging:LogLevel:Microsoft.AspNetCore",
        "Logging:Console:FormatterName",
        "Logging:Console:FormatterOptions:IncludeScopes",
        "Logging:Console:FormatterOptions:TimestampFormat",
        "Logging:Console:FormatterOptions:UseUtcTimestamp",
        "AllowedHosts",
    ];

    /// <summary>Values the shipped appsettings.json distributes; null for a key it does not set or sets as an object.</summary>
    private static Dictionary<string, string?> ShippedValues()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Asterly.Api", "appsettings.json")));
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

            result[key] = found ? Render(node) : null;
        }

        return result;

        static string? Render(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString(),
            // A list is documented as its items in order, each in its own code span.
            JsonValueKind.Array => element.EnumerateArray().Select(Item).Contains(null)
                ? null
                : string.Join(", ", element.EnumerateArray().Select(Item).Select(i => $"`{i}`")),
            _ => null,
        };

        static string? Item(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString(),
            _ => null,
        };
    }

    /// <summary>
    /// Rows whose Default column cannot be compared with a value read from the code. Each entry states why, so the
    /// coverage test below cannot pass on a row that was simply never classified.
    /// </summary>
    private static readonly Dictionary<string, string> NotMachineChecked = new(StringComparer.Ordinal)
    {
        ["ConnectionStrings:DefaultConnection"] = "appsettings.json ships no ConnectionStrings section; the fallback is a literal in AsterlyHost.",
        ["DataProtection:KeysPath"] = "Default is a path computed beside the database file, not a constant.",
        ["Support:LogsDirectory"] = "Default is a folder computed from the database location.",
        ["Approvals:ApprovalOverrides"] = "Object, not a scalar; its values and invalid tiers are covered by ApprovalClassificationDocTests.",
        ["ForwardedHeaders:KnownProxies"] = "No default value: the row says what unset means and appsettings.json does not set it.",
        ["ForwardedHeaders:KnownNetworks"] = "No default value: the row says what unset means and appsettings.json does not set it.",
        ["Automation:Rooms:N:Name"] = "Required field of a list entry, no default.",
        ["Automation:Rooms:N:HeartbeatPrompt"] = "Documented in prose; the exact text is pinned by RoomAutomationTests.",
        ["Automation:Rooms:N:WatchdogMessage"] = "Unset means null, i.e. the built-in nudge; its markers are pinned by RoomAutomationTextTests.",
        ["Compaction:DisableThinkingForEndpoints"] = "Documented as \"empty\"; the code default is an empty list.",
        ["Network:Proxy:UseDefaultCredentials"] = "The default is platform-dependent: the code follows OperatingSystem.IsWindows().",
        ["Network:Proxy:Url"] = "Optional override; an unset value delegates to the platform's default proxy configuration.",
        ["Plugins:Mcp:AllowedCommands"] = "Unset means unrestricted; MCP command policy tests cover the absent and empty-list cases.",
        ["Approval:MinimumPolicy"] = "Unset means no floor, i.e. the pre-829 behaviour; ApprovalPolicyFloorTests cover the absent, valid and unreadable-value cases.",
        ["Plugins:Mcp:AllowPrivateUrlEndpoints"] = "Unset means the rule is on wherever the allowlist is set; McpCommandPolicyTests cover the absent, true and unreadable-value cases.",
        ["Llm:AllowedEndpointHosts"] = "Machine policy value with no default: unset means no host is restricted; LlmEndpointPolicyTests cover the absent, empty and malformed-list cases.",
        ["Updates:Enabled"] = "Machine policy value with no default: unset means the update check behaves as before; UpdatePolicyTests cover the absent, 0, 1 and malformed cases.",
    };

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

            // A list is compared as the whole cell; a scalar only by its first code span, so a row may add a note.
            Assert.True(cell == expected || FirstDocumentedValue(cell!) == expected,
                $"{key}: documented default is \"{cell}\", a fresh install gets {expected}");
        }
    }

    [Fact]
    public void EveryDocumentedDefaultRowIsEitherMachineCheckedOrSaysWhy()
    {
        var documented = DocumentedDefaults();
        var checkedKeys = CodeFallbacks().Keys.Concat(ShippedValues().Keys).Concat(NotMachineChecked.Keys).ToHashSet(StringComparer.Ordinal);

        foreach (var key in documented.Keys)
        {
            Assert.True(checkedKeys.Contains(key), $"{key} has a Default column that no assertion compares with the code.");
        }

        // A key classified but no longer documented is stale bookkeeping, not coverage.
        foreach (var key in checkedKeys)
        {
            Assert.True(documented.ContainsKey(key), $"{key} is classified by this test but docs/configuration.md has no row for it.");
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
    public void EnvironmentVariableExamplesOverrideDocumentedKeysWithoutLoweringThem()
    {
        var documented = DocumentedDefaults();
        var examples = Regex.Matches(File.ReadAllText(DocPath()), @"`([A-Za-z][\w.:]*)__([A-Za-z][\w.]*)=([^`\s]+)`");
        Assert.True(examples.Count > 0, "the environment-variable example is missing from docs/configuration.md");

        foreach (var match in examples.Cast<Match>())
        {
            var key = $"{match.Groups[1].Value}:{match.Groups[2].Value}";
            Assert.True(documented.TryGetValue(key, out var cell),
                $"{key}: an example sets {match.Groups[3].Value} for a key the document does not list");
            if (!double.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exampleValue)
                || !double.TryParse(FirstDocumentedValue(cell!)?.Replace("_", string.Empty), NumberStyles.Integer, CultureInfo.InvariantCulture, out var defaultValue))
            {
                continue; // a non-numeric example (a path, a level) has nothing to compare
            }

            // Raising a global cap by environment is not what the document promises. An example far below the default is
            // also indistinguishable from a leftover of an older default, which is how 300000 survived the #309 bump.
            Assert.True(exampleValue < defaultValue, $"{key}: the example sets {exampleValue}, which is above the documented default {defaultValue}");
            Assert.True(exampleValue >= defaultValue / 10, $"{key}: the example sets {exampleValue}, more than 10x below the documented default {defaultValue}");
        }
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
