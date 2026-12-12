using Asterly.Api.Plugins;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Orchestration;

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

public sealed record ApprovalToolMetadata(ApprovalTier Tier, bool IsContextSensitive, string Source);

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
        @"^\s*(?:dotnet\s+(?:test|build|restore|format)\b|(?:pnpm|npm|yarn)\b[^\r\n;|]*(?:test|lint|build|typecheck)\b|git\s+(?:add|commit|checkout|switch|branch)\b|gh\s+(?:issue|pr|run|repo)\s+(?:list|view|status|create|comment|checks)\b|(?:cd|Set-Location|Push-Location)\s+)",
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
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null,
        IReadOnlyList<string>? allowedFolders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var text = FlattenArguments(arguments);
        var command = GetCommand(arguments);
        var normalizedName = toolName.Trim().ToLowerInvariant();
        var tier = GetToolMetadata(toolName, overrides).Tier;

        if (PathTraversal.IsMatch(text) || ContainsOutOfWorkspaceAbsolutePath(arguments, command, allowedFolders))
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

    public static ApprovalToolMetadata GetToolMetadata(
        string toolName,
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var normalizedName = toolName.Trim().ToLowerInvariant();
        var knownTier = ClassifyToolName(normalizedName);
        var tier = knownTier ?? ApprovalTier.Tier3;
        var source = knownTier.HasValue ? "built-in" : "fail-closed";
        if (overrides is not null && overrides.TryGetValue(toolName.Trim(), out var overriddenTier))
        {
            tier = knownTier >= ApprovalTier.Tier2
                ? Max(tier, overriddenTier)
                : overriddenTier;
            source = knownTier.HasValue ? "built-in+override" : "override";
        }

        return new ApprovalToolMetadata(
            tier,
            IsTerminalTool(normalizedName) ||
            normalizedName.StartsWith("file_", StringComparison.Ordinal) ||
            normalizedName.EndsWith("_file", StringComparison.Ordinal) ||
            normalizedName.StartsWith("http_", StringComparison.Ordinal) ||
            HasAnyToken(normalizedName, "test", "tests"),
            source);
    }

    public static bool RequiresApproval(
        string toolName,
        IDictionary<string, object?>? arguments,
        ApprovalMode mode,
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null,
        IReadOnlyList<string>? allowedFolders = null)
    {
        var tier = Classify(toolName, arguments, overrides, allowedFolders);
        return mode switch
        {
            ApprovalMode.Normal => tier >= ApprovalTier.Tier1,
            ApprovalMode.Turbo => tier >= ApprovalTier.Tier2,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown approval mode.")
        };
    }

    internal static bool IsKnownLowRiskTool(string toolName) =>
        ClassifyToolName(toolName.Trim().ToLowerInvariant()) is ApprovalTier.Tier0 or ApprovalTier.Tier1;

    /// <summary>
    /// Every tool name the registry classifies explicitly, with its default tier. One table, read by
    /// <see cref="ClassifyToolName"/> and by the test that keeps APPROVAL_CLASSIFICATION.md identical to it (#284).
    /// Terminal tools are listed at Tier 0 here but are contextual: their real tier comes from the command.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ApprovalTier> ExplicitToolTiers = BuildExplicitToolTiers();

    private static Dictionary<string, ApprovalTier> BuildExplicitToolTiers()
    {
        var tiers = new Dictionary<string, ApprovalTier>(StringComparer.Ordinal);
        void Add(ApprovalTier tier, params string[] names)
        {
            foreach (var name in names)
            {
                tiers.Add(name, tier);
            }
        }

        Add(ApprovalTier.Tier0,
            "terminal_exec", "terminal_exec_critical", "shell",
            "github_list_issues", "github_get_repo_info", "github_list_pull_requests", "github_get_pull_request", "github_get_checks",
            "jira_search_issues", "jira_get_issue",
            "devops_query_work_items", "devops_get_work_item",
            "web_search", "web_fetch", "sql_query_readonly",
            "read_file", "file_read", "run_tests",
            "room_list_directory", "room_read_file", "room_search_files", "room_search_code", "memory_search", "skill_load",
            "research_subtask");
        Add(ApprovalTier.Tier1,
            "write_file", "edit_file", "create_file", "file_write", "file_edit", "file_create",
            "room_write_file", "room_edit_file");
        Add(ApprovalTier.Tier2, "file_delete", "file_remove");
        // Decision 0007 (#284): a CLI agent runs arbitrary commands and a GitHub comment is public, so both need a human.
        Add(ApprovalTier.Tier3,
            "github_create_issue", "jira_create_issue", "devops_create_work_item",
            "propose_critical_decision", "notify_webhook", "cli_run_agent", "github_comment");
        return tiers;
    }

    private static ApprovalTier? ClassifyToolName(string toolName)
    {
        if (SensitiveToolName.IsMatch(toolName))
        {
            return ApprovalTier.Tier3;
        }

        return ExplicitToolTiers.TryGetValue(toolName, out var tier) ? tier : null;
    }

    internal static bool IsTerminalTool(string toolName) =>
        toolName.Trim().ToLowerInvariant() is "shell" or "terminal_exec" or "terminal_exec_critical";

    internal static bool HasTurboEscalationRisk(
        string toolName,
        IDictionary<string, object?>? arguments,
        IReadOnlyDictionary<string, ApprovalTier>? overrides = null,
        IReadOnlyList<string>? allowedFolders = null)
    {
        var text = FlattenArguments(arguments);
        var command = GetCommand(arguments);
        if (PathTraversal.IsMatch(text) ||
            ContainsOutOfWorkspaceAbsolutePath(arguments, command, allowedFolders) ||
            ForcePush.IsMatch(command) ||
            DestructiveShell.IsMatch(text) ||
            ExternalMutation.IsMatch(text) ||
            WorkspaceDestructiveCommand.IsMatch(command) ||
            RemoteGitMutation.IsMatch(command) ||
            System.Text.RegularExpressions.Regex.IsMatch(command, @"\b(?:rm|del|erase|rmdir|remove-item)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return true;
        }

        return overrides is not null &&
               overrides.TryGetValue(toolName.Trim(), out var overriddenTier) &&
               overriddenTier >= ApprovalTier.Tier2;
    }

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
        string command,
        IReadOnlyList<string>? allowedFolders)
    {
        if (PathTraversal.IsMatch(command))
        {
            return true;
        }

        var hasPathArgument = arguments?.Keys.Any(key =>
            key.Contains("path", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("file", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("directory", StringComparison.OrdinalIgnoreCase)) == true;

        var targets = new List<string>();
        if (AbsolutePath.IsMatch(command))
        {
            targets.Add(command);
        }
        if (hasPathArgument)
        {
            var flat = FlattenArguments(arguments);
            if (AbsolutePath.IsMatch(flat))
            {
                targets.Add(flat);
            }
        }

        if (targets.Count == 0)
        {
            return false;
        }

        if (allowedFolders is null || allowedFolders.Count == 0)
        {
            return true;
        }

        var fullPathRegex = new System.Text.RegularExpressions.Regex(
            @"(?:^|[\s""'=])((?:[A-Za-z]:[\\/]|/(?!/)|\\\\[^\\])[^\s""'`,;|)]*)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        foreach (var target in targets)
        {
            foreach (System.Text.RegularExpressions.Match match in fullPathRegex.Matches(target))
            {
                var matchedPath = match.Groups[1].Value.Trim('"', '\'', ',', ';');
                if (!IsPathInsideAllowedFolders(matchedPath, allowedFolders))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsPathInsideAllowedFolders(string candidatePath, IReadOnlyList<string>? allowedFolders)
    {
        if (allowedFolders is null || allowedFolders.Count == 0 || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(candidatePath.Trim());
        }
        catch
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var root in allowedFolders)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                var fullRoot = Path.GetFullPath(root.Trim());
                var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) || fullRoot.EndsWith(Path.AltDirectorySeparatorChar)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;

                if (string.Equals(fullCandidate, fullRoot, comparison) ||
                    fullCandidate.StartsWith(rootWithSep, comparison))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore malformed roots.
            }
        }

        return false;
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
