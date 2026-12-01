using MAFBot.Api.Plugins;
using Microsoft.Extensions.Configuration;

namespace MAFBot.Api.Orchestration;

/// <summary>Relative risk levels used by both normal and Turbo approval decisions.</summary>
public enum ApprovalTier
{
    Tier0,
    Tier1,
    Tier2,
    Tier3
}

public enum ApprovalMode
{
    Normal,
    Turbo
}

public sealed record ApprovalClassificationOptions(IReadOnlyDictionary<string, ApprovalTier> Overrides)
{
    public static ApprovalClassificationOptions Read(IConfiguration? configuration)
    {
        var overrides = new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in configuration?.GetSection("Approvals:ApprovalOverrides").GetChildren() ?? [])
        {
            if (string.IsNullOrWhiteSpace(section.Key) ||
                !Enum.TryParse<ApprovalTier>(section.Value, ignoreCase: true, out var tier) ||
                !Enum.IsDefined(tier))
            {
                throw new InvalidOperationException(
                    $"Configuration '{section.Path}' must map a non-empty tool name to Tier0, Tier1, Tier2, or Tier3.");
            }

            overrides.Add(section.Key.Trim(), tier);
        }

        return new ApprovalClassificationOptions(overrides);
    }
}

public static class ApprovalClassificationRegistry
{
    private static readonly System.Text.RegularExpressions.Regex PathTraversal = new(
        @"(?:^|[\s""'=])\.\.[\\/]|[\\/]\.\.(?:[\\/]|$)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex SensitiveToolName = new(
        @"(?:^|[_-])(?:secrets?|credentials?|passwords?|tokens?)(?:$|[_-])",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex AbsolutePath = new(
        @"(?:^|[\s""'=])(?:[A-Za-z]:[\\/]|/(?!/)|\\\\[^\\])",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex ForcePush = new(
        @"\bgit\s+push\b[^\r\n;|]*(?:--force(?:-with-lease)?|-f)(?:\s|$)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex DestructiveShell = new(
        @"(?:\brm\s+-[^\s]*r|\bremove-item\b[^\r\n;|]*-(?:recurse|r)\b|\brmdir\s+/s|\bdel\s+/s|\bsudo\b|\b(?:drop\s+(?:table|database)|delete\s+from|truncate\s+table)\b|\b(?:npm|pnpm|yarn)\s+publish\b|\bssh\b)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex WorkspaceDestructiveCommand = new(
        @"\bgit\s+(?:reset\s+--hard|clean\s+-[^\s]*f)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex ExternalMutation = new(
        @"(?:\bcurl\b[^\r\n;|]*(?:-X|--request)\s*(?:POST|PUT|DELETE)\b|\bcurl\b[^\r\n;|]*(?:-d|--data(?:-raw|-binary)?)\b|\bInvoke-(?:WebRequest|RestMethod)\b[^\r\n;|]*-Method\s+(?:POST|PUT|DELETE)\b|\b(?:POST|PUT|DELETE)\s+https?://)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex RoutineDevelopmentCommand = new(
        @"^\s*(?:dotnet\s+(?:test|build|restore|format)\b|(?:pnpm|npm|yarn)\b[^\r\n;|]*(?:test|lint|build|typecheck)\b|git\s+(?:add|commit)\b)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex RemoteGitMutation = new(
        @"\bgit\s+push\b",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex CommandSeparator = new(
        @"(?:;|&&|\|\||\||&|\r|\n|`|\$\()",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex WatchMode = new(
        @"(?:^|\s)(?:--watch|-w)(?:\s|$)",
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static ApprovalTier Classify(
        string toolName,
        IDictionary<string, object?>? arguments = null,
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var text = FlattenArguments(arguments);
        var command = GetCommand(arguments);
        var normalizedName = toolName.Trim().ToLowerInvariant();
        var defaultTier = IsTerminalTool(normalizedName)
            ? ApprovalTier.Tier0
            : ClassifyToolName(normalizedName);
        var tier = overrides is not null && overrides.TryGetValue(toolName.Trim(), out var overriddenTier)
            ? defaultTier >= ApprovalTier.Tier2
                ? Max(defaultTier, overriddenTier)
                : overriddenTier
            : defaultTier;

        if (PathTraversal.IsMatch(text) || ContainsOutOfWorkspaceAbsolutePath(arguments, command))
        {
            return ApprovalTier.Tier3;
        }

        if (ForcePush.IsMatch(command) || DestructiveShell.IsMatch(text) || ExternalMutation.IsMatch(text))
        {
            return Max(tier, ApprovalTier.Tier3);
        }

        if (WorkspaceDestructiveCommand.IsMatch(command))
        {
            return Max(tier, ApprovalTier.Tier2);
        }

        if (HasAnyToken(normalizedName, "test", "tests") && WatchMode.IsMatch(text))
        {
            return Max(tier, ApprovalTier.Tier1);
        }

        if (IsTerminalTool(normalizedName))
        {
            if (RemoteGitMutation.IsMatch(command))
            {
                return Max(tier, ApprovalTier.Tier2);
            }

            if (IsRoutineDevelopmentCommand(command))
            {
                return Max(tier, ApprovalTier.Tier1);
            }

            if (TerminalCommandClassifier.IsReadOnly(command))
            {
                return tier;
            }

            if (!CommandSeparator.IsMatch(command) && IsRoutineWorkspaceWrite(command))
            {
                return Max(tier, ApprovalTier.Tier1);
            }

            return Max(tier, ApprovalTier.Tier3);
        }

        if (normalizedName.StartsWith("file_", StringComparison.Ordinal) &&
            (normalizedName.Contains("delete", StringComparison.Ordinal) ||
             normalizedName.Contains("remove", StringComparison.Ordinal)))
        {
            return Max(tier, ApprovalTier.Tier2);
        }

        if (ExternalMutation.IsMatch(text))
        {
            return Max(tier, ApprovalTier.Tier3);
        }

        return tier;
    }

    public static bool RequiresApproval(
        string toolName,
        IDictionary<string, object?>? arguments,
        ApprovalMode mode,
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null)
    {
        var tier = Classify(toolName, arguments, overrides);
        return mode switch
        {
            ApprovalMode.Normal => tier >= ApprovalTier.Tier1,
            ApprovalMode.Turbo => tier >= ApprovalTier.Tier2,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown approval mode.")
        };
    }

    private static ApprovalTier ClassifyToolName(string toolName)
    {
        if (SensitiveToolName.IsMatch(toolName))
        {
            return ApprovalTier.Tier3;
        }

        if (toolName is "terminal_exec" or "terminal_exec_critical" or "shell")
        {
            return ApprovalTier.Tier3;
        }

        if (toolName is "cli_run_agent" or "propose_critical_decision" or "notify_webhook")
        {
            return ApprovalTier.Tier3;
        }

        if (toolName.StartsWith("file_", StringComparison.Ordinal))
        {
            if (toolName.Contains("delete", StringComparison.Ordinal) || toolName.Contains("remove", StringComparison.Ordinal))
            {
                return ApprovalTier.Tier2;
            }

            if (toolName.Contains("write", StringComparison.Ordinal) ||
                toolName.Contains("edit", StringComparison.Ordinal) ||
                toolName.Contains("create", StringComparison.Ordinal))
            {
                return ApprovalTier.Tier1;
            }

            return ApprovalTier.Tier0;
        }

        if (toolName.EndsWith("_file", StringComparison.Ordinal) &&
            (toolName.StartsWith("write_", StringComparison.Ordinal) ||
             toolName.StartsWith("edit_", StringComparison.Ordinal) ||
             toolName.StartsWith("create_", StringComparison.Ordinal)))
        {
            return ApprovalTier.Tier1;
        }

        if (toolName.Contains("publish", StringComparison.Ordinal) ||
            toolName.Contains("deploy", StringComparison.Ordinal) ||
            toolName.Contains("execute", StringComparison.Ordinal) ||
            toolName.Contains("mutate", StringComparison.Ordinal) ||
            toolName.Contains("create", StringComparison.Ordinal) ||
            toolName.Contains("update", StringComparison.Ordinal) ||
            toolName.Contains("delete", StringComparison.Ordinal) ||
            toolName.Contains("remove", StringComparison.Ordinal) ||
            toolName.Contains("send", StringComparison.Ordinal) ||
            toolName.Contains("post", StringComparison.Ordinal) ||
            toolName.Contains("put", StringComparison.Ordinal) ||
            toolName.Contains("write", StringComparison.Ordinal))
        {
            return ApprovalTier.Tier3;
        }

        if (HasAnyToken(toolName, "search", "grep", "glob", "list", "read", "get", "status", "diff", "log",
                "typecheck", "diagnostic", "symbol", "lint", "query", "test", "tests", "fetch"))
        {
            return ApprovalTier.Tier0;
        }

        return ApprovalTier.Tier3;
    }

    private static bool IsTerminalTool(string toolName) =>
        toolName == "shell" ||
        toolName.StartsWith("terminal_exec", StringComparison.Ordinal);

    private static bool IsRoutineWorkspaceWrite(string command) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            command,
            @"^\s*(?:Set-Content|Add-Content|Out-File|New-Item)\b|^\s*(?:echo|printf)\b[^;&|]*>\s*[^>]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsRoutineDevelopmentCommand(string command)
    {
        var segments = CommandSeparator.Split(command).Where(segment => !string.IsNullOrWhiteSpace(segment));
        return segments.Any() && segments.All(segment => RoutineDevelopmentCommand.IsMatch(segment));
    }

    private static bool ContainsOutOfWorkspaceAbsolutePath(
        IDictionary<string, object?>? arguments,
        string command)
    {
        var hasPathArgument = arguments?.Keys.Any(key =>
            key.Contains("path", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("file", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("directory", StringComparison.OrdinalIgnoreCase)) == true;
        return PathTraversal.IsMatch(command) ||
            AbsolutePath.IsMatch(command) ||
            (hasPathArgument && AbsolutePath.IsMatch(FlattenArguments(arguments)));
    }

    private static string GetCommand(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return string.Empty;
        }

        return arguments
            .Where(pair => pair.Key.Contains("command", StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.Contains("query", StringComparison.OrdinalIgnoreCase) ||
                           pair.Key.Contains("args", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
    }

    private static string FlattenArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return string.Empty;
        }

        return string.Join('\n', arguments.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty }));
    }

    private static bool HasAnyToken(string value, params string[] tokens) =>
        tokens.Any(token =>
            value == token ||
            value.StartsWith(token + "_", StringComparison.Ordinal) ||
            value.Contains("_" + token + "_", StringComparison.Ordinal) ||
            value.EndsWith("_" + token, StringComparison.Ordinal));

    private static ApprovalTier Max(ApprovalTier left, ApprovalTier right) => left >= right ? left : right;
}
