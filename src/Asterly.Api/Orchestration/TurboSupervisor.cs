using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Plugins;

namespace Asterly.Api.Orchestration;

public sealed record TurboSupervisorOptions
{
    public int MaxToolCallsPerRun { get; init; } = 250;
    public int MaxRepeatedCalls { get; init; } = 3;
    public int RepeatedCallWindowSeconds { get; init; } = 60;
    public IReadOnlyList<string> BlockedCommands { get; init; } =
        ["rm -rf", "git reset --hard", "git push --force", "sudo", "drop table", "delete from", "truncate table"];
    public IReadOnlyList<string> BlockedPaths { get; init; } = [".env", "*.secret", "*.pem", "id_rsa"];
    public IReadOnlyList<string> AllowedExternalHosts { get; init; } =
        ["localhost", "127.0.0.1", "::1", "api.github.com"];
    public IReadOnlyDictionary<string, ApprovalTier> ApprovalOverrides { get; init; } =
        new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase);

    public static TurboSupervisorOptions Read(IConfiguration? configuration)
    {
        static int ReadPositiveInt(IConfiguration? configuration, string key, int fallback)
        {
            var raw = configuration?[key];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            if (!int.TryParse(raw, out var value) || value is < 1 or > 100_000)
            {
                throw new InvalidOperationException($"Configuration '{key}' must be an integer between 1 and 100000.");
            }

            return value;
        }

        var defaults = new TurboSupervisorOptions();
        var approvalOptions = ApprovalClassificationOptions.Read(configuration);
        var repeatWindowSeconds = ReadPositiveInt(
            configuration,
            "TurboMode:Supervisor:RepeatedCallWindowSeconds",
            defaults.RepeatedCallWindowSeconds);
        return defaults with
        {
            MaxToolCallsPerRun = ReadPositiveInt(configuration, "TurboMode:Supervisor:MaxToolCallsPerRun", defaults.MaxToolCallsPerRun),
            MaxRepeatedCalls = ReadPositiveInt(configuration, "TurboMode:Supervisor:MaxRepeatedCalls", defaults.MaxRepeatedCalls),
            RepeatedCallWindowSeconds = repeatWindowSeconds,
            BlockedCommands = ReadBlockedList(configuration, "TurboMode:Supervisor:BlockedCommands", defaults.BlockedCommands),
            BlockedPaths = ReadBlockedList(configuration, "TurboMode:Supervisor:BlockedPaths", defaults.BlockedPaths),
            AllowedExternalHosts = ReadList(configuration, "TurboMode:Supervisor:AllowedExternalHosts", defaults.AllowedExternalHosts),
            ApprovalOverrides = approvalOptions.Overrides
        };
    }

    private static IReadOnlyList<string> ReadBlockedList(
        IConfiguration? configuration,
        string key,
        IReadOnlyList<string> defaults) =>
        defaults.Concat(ReadList(configuration, key, []))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<string> ReadList(
        IConfiguration? configuration,
        string key,
        IReadOnlyList<string> fallback)
    {
        var configured = configuration?.GetSection(key).Get<string[]>();
        return configured is { Length: > 0 }
            ? configured.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToArray()
            : fallback;
    }
}

/// <param name="AgentReviewable">
/// True only for escalations caused by the tool's risk classification. Hard rules (limits, destructive commands,
/// protected paths, secrets) always go to a human and are never offered to the Tier 3 supervisor agent.
/// </param>
public sealed record TurboSupervisorDecision(bool AutoApprove, string Reason, bool AgentReviewable = false);

/// <summary>Deterministic, per-run gate for tool calls that would otherwise pause for approval.</summary>
public sealed class TurboSupervisor(TurboSupervisorOptions options)
{
    private static readonly Regex PathTraversal = new(
        @"(?:^|[\s""'=])\.\.[\\/]|[\\/]\.\.(?:[\\/]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RecursiveDelete = new(
        @"\b(?:rm\s+-[^\s]*r|remove-item\b[^\r\n;|]*-(?:recurse|r)\b|rmdir\s+/s|del\s+/s)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ForcePush = new(
        @"\bgit\s+push\b[^\r\n;|]*(?:--force(?:-with-lease)?|-f)(?:\s|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PrivilegeEscalation = new(
        @"(^|[;&|]\s*)sudo\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SqlMutation = new(
        @"\b(?:drop\s+(?:table|database)|delete\s+from|truncate\s+table)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AbsoluteFilePath = new(
        @"(?:^|[\s""'=])(?:[A-Za-z]:[\\/]|/(?!/)|\\\\[^\\])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveToolName = new(
        @"(?:^|[_-])(?:secrets?|credentials?|passwords?|tokens?)(?:$|[_-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly List<(DateTimeOffset At, string Key)> recentCalls = [];
    private int toolCallCount;

    public TurboSupervisorDecision Evaluate(
        string toolName,
        IDictionary<string, object?>? arguments,
        DateTimeOffset? now = null,
        IReadOnlyList<string>? allowedFolders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var timestamp = now ?? DateTimeOffset.UtcNow;
        toolCallCount++;
        if (toolCallCount > options.MaxToolCallsPerRun)
        {
            return Escalate($"Run tool-call limit exceeded ({toolCallCount}/{options.MaxToolCallsPerRun}).");
        }

        var key = BuildCallKey(toolName, arguments);
        var window = TimeSpan.FromSeconds(options.RepeatedCallWindowSeconds);
        recentCalls.RemoveAll(call => timestamp - call.At > window);

        var repeats = recentCalls.Count(call => string.Equals(call.Key, key, StringComparison.Ordinal));
        recentCalls.Add((timestamp, key));

        if (repeats >= options.MaxRepeatedCalls)
        {
            return Escalate($"Repeated tool call exceeded the limit ({repeats + 1} calls in {window.TotalSeconds:0} seconds).");
        }

        var values = GetStringValues(arguments);
        var text = string.Join('\n', values);
        if (SensitiveToolName.IsMatch(toolName))
        {
            return Escalate("Tools that access secrets or credentials require human approval.");
        }

        if (PathTraversal.IsMatch(text))
        {
            return Escalate("Path traversal is not allowed in Turbo Mode.");
        }

        if (toolName.StartsWith("file_", StringComparison.OrdinalIgnoreCase) &&
            AbsoluteFilePath.IsMatch(text) &&
            !values.Where(v => AbsoluteFilePath.IsMatch(v)).All(v => ApprovalClassificationRegistry.IsPathInsideAllowedFolders(v, allowedFolders)))
        {
            return Escalate("Absolute file paths require human approval.");
        }

        if (options.BlockedPaths.Any(path => ContainsBlockedPath(text, path)))
        {
            return Escalate("The tool references a protected secret or credential path.");
        }

        if (ContainsBlockedCommand(text) ||
            RecursiveDelete.IsMatch(text) ||
            ForcePush.IsMatch(text) ||
            PrivilegeEscalation.IsMatch(text) ||
            SqlMutation.IsMatch(text))
        {
            return Escalate("The tool call matches a destructive command or database mutation rule.");
        }

        if (ApprovalClassificationRegistry.IsTerminalTool(toolName) &&
            !ApprovalClassificationRegistry.HasTurboEscalationRisk(toolName, arguments, options.ApprovalOverrides, allowedFolders))
        {
            return Allow("Non-destructive terminal command auto-approved in Turbo Mode.");
        }

        var classification = ApprovalClassificationRegistry.Classify(toolName, arguments, options.ApprovalOverrides, allowedFolders);
        if (ApprovalClassificationRegistry.RequiresApproval(
                toolName,
                arguments,
                ApprovalMode.Turbo,
                options.ApprovalOverrides,
                allowedFolders))
        {
            return new TurboSupervisorDecision(false, $"{classification} tool calls require human approval in Turbo Mode.", AgentReviewable: true);
        }

        return Allow($"{classification} tool call auto-approved in Turbo Mode.");
    }

    private bool ContainsBlockedCommand(string text) =>
        options.BlockedCommands.Any(command =>
            !string.IsNullOrWhiteSpace(command) &&
            text.Contains(command, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsBlockedPath(string text, string configuredPath)
    {
        var path = configuredPath.Trim();
        if (path.StartsWith("*.", StringComparison.Ordinal))
        {
            return Regex.IsMatch(text, Regex.Escape(path[1..]) + @"(?:\b|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return Regex.IsMatch(
            text,
            $@"(?:^|[\\/""'\s]){Regex.Escape(path)}(?:[\\/""'\s]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static List<string> GetStringValues(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return [];
        }

        return arguments.SelectMany(pair => new[] { pair.Key }.Concat(Flatten(pair.Value))).ToList();

        static IEnumerable<string> Flatten(object? value)
        {
            if (value is null)
            {
                yield break;
            }

            if (value is string text)
            {
                yield return text;
                yield break;
            }

            if (value is IDictionary<string, object?> dictionary)
            {
                foreach (var pair in dictionary)
                {
                    yield return pair.Key;
                    foreach (var item in Flatten(pair.Value))
                    {
                        yield return item;
                    }
                }

                yield break;
            }

            if (value is System.Collections.IEnumerable sequence)
            {
                foreach (var item in sequence)
                {
                    foreach (var nested in Flatten(item))
                    {
                        yield return nested;
                    }

                }

                yield break;
            }

            yield return value.ToString() ?? string.Empty;
        }
    }

    private static string BuildCallKey(string toolName, IDictionary<string, object?>? arguments)
    {
        var canonicalArguments = arguments is null
            ? "{}"
            : JsonSerializer.Serialize(arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{toolName}\n{canonicalArguments}")));
    }

    private TurboSupervisorDecision Allow(string reason) => new(true, reason);

    private TurboSupervisorDecision Escalate(string reason) => new(false, reason);
}
