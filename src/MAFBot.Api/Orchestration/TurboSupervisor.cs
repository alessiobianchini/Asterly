using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MAFBot.Api.Plugins;

namespace MAFBot.Api.Orchestration;

public sealed record TurboSupervisorOptions
{
    public int MaxToolCallsPerRun { get; init; } = 50;
    public int MaxRepeatedCalls { get; init; } = 3;
    public int RepeatedCallWindowSeconds { get; init; } = 60;
    public IReadOnlyList<string> BlockedCommands { get; init; } =
        ["rm -rf", "git reset --hard", "git push --force", "sudo", "drop table", "delete from", "truncate table"];
    public IReadOnlyList<string> BlockedPaths { get; init; } = [".env", "*.secret", "*.pem", "id_rsa"];
    public IReadOnlyList<string> AllowedExternalHosts { get; init; } =
        ["localhost", "127.0.0.1", "::1", "api.github.com"];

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
            AllowedExternalHosts = ReadList(configuration, "TurboMode:Supervisor:AllowedExternalHosts", defaults.AllowedExternalHosts)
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

public sealed record TurboSupervisorDecision(bool AutoApprove, string Reason);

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
    private static readonly Regex ExternalHttpMutation = new(
        @"(?:\bcurl\b[^\r\n;|]*(?:-X|--request)\s*(?:POST|PUT|DELETE)\b|\bcurl\b[^\r\n;|]*(?:-d|--data(?:-raw|-binary)?)\b|\bInvoke-(?:WebRequest|RestMethod)\b[^\r\n;|]*-Method\s+(?:POST|PUT|DELETE)\b|\b(?:POST|PUT|DELETE)\s+https?://)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CommandSeparator = new(
        @"(?:;|&&|\|\||\||&|\r|\n|`|\$\()",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AbsoluteFilePath = new(
        @"(?:^|[\s""'=])(?:[A-Za-z]:[\\/]|/(?!/)|\\\\[^\\])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveToolName = new(
        @"(?:^|[_-])(?:secrets?|credentials?|passwords?|tokens?)(?:$|[_-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RoutineBuildCommand = new(
        @"^\s*(?:dotnet\s+(?:test|build|restore|format)\b|(?:pnpm|npm|yarn)\b[^\r\n;|]*(?:test|lint|build)\b|git\s+(?:status|diff|log|show|branch|rev-parse)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RoutineFileWrite = new(
        @"^\s*(?:Set-Content|Add-Content|Out-File|New-Item)\b|^\s*(?:echo|printf)\b[^;&|]*>\s*[^>]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ReadToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "search", "grep", "glob", "list", "read", "get", "status", "diff", "log"
    };

    private readonly List<(DateTimeOffset At, string Key)> recentCalls = [];
    private int toolCallCount;

    public TurboSupervisorDecision Evaluate(
        string toolName,
        IDictionary<string, object?>? arguments,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var timestamp = now ?? DateTimeOffset.UtcNow;
        var normalizedName = toolName.ToLowerInvariant();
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
        var command = arguments?.Where(pair =>
                pair.Key.Contains("command", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("query", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

        var isTerminalTool = normalizedName.StartsWith("terminal_exec", StringComparison.Ordinal) ||
            normalizedName.Contains("shell", StringComparison.Ordinal);
        if (normalizedName.Contains("critical", StringComparison.Ordinal) && !isTerminalTool)
        {
            return Escalate("Critical decision tools require human approval.");
        }

        if (SensitiveToolName.IsMatch(normalizedName))
        {
            return Escalate("Tools that access secrets or credentials require human approval.");
        }

        if (PathTraversal.IsMatch(text))
        {
            return Escalate("Path traversal is not allowed in Turbo Mode.");
        }

        if (normalizedName.StartsWith("file_", StringComparison.Ordinal) && AbsoluteFilePath.IsMatch(text))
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

        var isExternalHttpMutation = ExternalHttpMutation.IsMatch(text);
        var hasAllowedExternalHost = ReferencesAllowedExternalHost(text);
        if (isExternalHttpMutation && !hasAllowedExternalHost)
        {
            return Escalate("External HTTP mutations require human approval.");
        }

        if (isTerminalTool)
        {
            if (TerminalCommandClassifier.IsReadOnly(command) ||
                (!CommandSeparator.IsMatch(command) && RoutineBuildCommand.IsMatch(command)) ||
                (!CommandSeparator.IsMatch(command) &&
                 RoutineFileWrite.IsMatch(command) &&
                 !AbsoluteFilePath.IsMatch(command)))
            {
                return Allow("Routine workspace command.");
            }

            return Escalate("Unclassified terminal commands require human approval.");
        }

        if (IsExternalMutationTool(normalizedName))
        {
            if (hasAllowedExternalHost || IsAllowlistedProvider(normalizedName))
            {
                return Allow("External tool host is explicitly allowlisted.");
            }

            return Escalate("External or irreversible tool mutations require human approval.");
        }

        if (ReadToolNames.Any(readName =>
                normalizedName == readName ||
                normalizedName.StartsWith(readName + "_", StringComparison.Ordinal) ||
                normalizedName.Contains("_" + readName + "_", StringComparison.Ordinal) ||
                normalizedName.EndsWith("_" + readName, StringComparison.Ordinal)))
        {
            return Allow("Routine read-only tool.");
        }

        if (normalizedName.StartsWith("file_", StringComparison.Ordinal) &&
            !normalizedName.Contains("delete", StringComparison.Ordinal) &&
            !normalizedName.Contains("remove", StringComparison.Ordinal))
        {
            return Allow("Routine workspace file operation.");
        }

        return Escalate("Tool safety could not be established deterministically.");
    }

    private bool ContainsBlockedCommand(string text) =>
        options.BlockedCommands.Any(command =>
            !string.IsNullOrWhiteSpace(command) &&
            text.Contains(command, StringComparison.OrdinalIgnoreCase));

    private bool ReferencesAllowedExternalHost(string text)
    {
        var urls = Regex.Matches(text, @"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (urls.Count == 0)
        {
            return false;
        }

        foreach (Match match in urls)
        {
            if (!Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', ';'), UriKind.Absolute, out var uri) ||
                !options.AllowedExternalHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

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

    private static bool IsExternalMutationTool(string toolName)
    {
        return Regex.IsMatch(
            toolName,
            @"(?:create|update|delete|remove|send|post|put|execute|write|deploy|mutate)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private bool IsAllowlistedProvider(string toolName) =>
        toolName.StartsWith("github_", StringComparison.Ordinal) &&
        options.AllowedExternalHosts.Contains("api.github.com", StringComparer.OrdinalIgnoreCase);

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
