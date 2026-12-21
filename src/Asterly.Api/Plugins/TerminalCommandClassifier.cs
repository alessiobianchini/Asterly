using System.Text.RegularExpressions;

namespace Asterly.Api.Plugins;

/// <summary>
/// Conservative allowlist classifier: a command is "read-only" only when every pipeline/sequence segment
/// starts with a known inspection command and the text contains no redirection or command substitution.
/// Anything not recognised is treated as state-changing (and therefore needs human approval).
/// </summary>
public static class TerminalCommandClassifier
{
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "pwd", "cat", "type", "head", "tail", "wc", "grep", "rg", "findstr", "find", "tree",
        "get-content", "get-childitem", "gci", "select-string", "get-location", "get-item", "test-path",
        "measure-object", "select-object", "sort-object", "where-object", "format-table", "format-list",
        "write-output", "echo", "sort", "uniq", "which", "where", "get-command", "git", "cd", "set-location", "gh"
    };

    private static readonly HashSet<string> ReadOnlyGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "ls-files", "rev-parse", "blame", "shortlog", "describe", "remote", "config",
        "worktree", "branch"
    };

    // "git worktree" and "git branch" inspect state only in these forms: "worktree add/remove/prune/lock" and
    // "branch <name>|-d|-D|-m|-M|-c|-C|--delete|--move|--track" change it (457). Matched exactly, so an option
    // bundle such as "-rd" is not read as the safe "-r".
    private static readonly HashSet<string> ListingBranchOptions = new(StringComparer.Ordinal)
    {
        "-a", "-r", "-l", "-v", "--all", "--remotes", "--list", "--verbose", "--show-current"
    };

    private static readonly HashSet<string> ReadOnlyGhResources = new(StringComparer.OrdinalIgnoreCase)
    {
        "run", "issue", "pr", "release", "repo", "workflow", "auth"
    };

    private static readonly HashSet<string> ReadOnlyGhActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "list", "view", "status", "checks"
    };

    // Git global options that cannot change what a read-only subcommand does.
    private static readonly HashSet<string> SafeGitGlobalOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--no-pager", "--no-optional-locks"
    };

    // Short options are matched with their exact case: "-P" is --no-pager, while "-p" is --paginate and sends
    // the output through the pager, which can exec programs (git-less "!..."). See IsSafeGitGlobalOption.
    private static bool IsSafeGitGlobalOption(string token) =>
        token.Equals("-P", StringComparison.Ordinal) || SafeGitGlobalOptions.Contains(token);

    // Per-command options that make an otherwise read-only command write files, run other programs or print
    // secrets. Single-letter options also match inside bundles ("-uo"); long options also match their GNU
    // abbreviations ("--outp"). See IsDeniedOption.
    private static readonly Dictionary<string, string[]> DeniedOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find"] = ["-delete", "-exec", "-ok", "-fprint", "-fls"],
        ["sort"] = ["-o", "--output", "/o", "--compress-program"],
        ["tree"] = ["-o"],
        ["git"] = ["--output"],
        ["rg"] = ["--pre"],
        ["gh"] = ["-t", "--show-token"]
    };

    // Characters/constructs that can write, chain unknown commands or evaluate code.
    // Parentheses and braces are PowerShell sub-expressions / script blocks (e.g. Where-Object { ... }).
    private static readonly Regex Forbidden = new(
        @">|`|\$\(|\$\{|<\(|[(){}]|\binvoke-expression\b|\biex\b|\bstart-process\b|\bout-file\b|\bset-content\b|\badd-content\b|\bremove-item\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Separators = new(@"\|\||&&|;|\||&|\r?\n", RegexOptions.Compiled);

    // Variables expand to paths/secrets the workspace check cannot see: $X / $env:X (PowerShell, POSIX), %X% (cmd).
    private static readonly Regex ShellVariable = new(@"\$(env:)?[A-Za-z_]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CmdVariable = new(@"%[A-Za-z_][A-Za-z0-9_]*%", RegexOptions.Compiled);

    // PowerShell provider drives expose environment variables, registry and certificates.
    private static readonly Regex PowerShellDrive = new(
        @"^(env|hklm|hkcu|cert|variable|function|alias|wsman|registry):",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // cmd.exe switches such as /s, /i, /a:h (not paths when the shell is cmd).
    private static readonly Regex CmdSwitch = new(@"^/[A-Za-z?][A-Za-z0-9:]*$", RegexOptions.Compiled);

    /// <summary>
    /// True when any segment of the command asks gh to merge despite failing checks (--admin), or asks an agent CLI
    /// to run with approvals off (--dangerously-skip-permissions). Branch protection runs here as the owner's admin
    /// login and does not enforce admins, so decision 0006's "red PRs cannot merge" needs code, not only
    /// instructions (455). Checked in every channel, including the approved/Turbo ones.
    /// </summary>
    public static bool HasPrivilegeBypass(string command) => FindPrivilegeBypass(command) is not null;

    /// <summary>
    /// The same check as <see cref="HasPrivilegeBypass"/>, but naming which bypass fired so the refusal a human
    /// reads is true for the command in front of them (#860): the predicate now covers two different flags, and a
    /// message that always says "--admin" would misdescribe an agent-CLI bypass attempt.
    /// </summary>
    public static string? FindPrivilegeBypass(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        foreach (var segment in Separators.Split(command))
        {
            var tokens = segment.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
            {
                continue;
            }

            // "gh", "gh.exe" and "C:\tools\gh.exe" all name the same trusted program, as in IsReadOnly.
            var name = Path.GetFileNameWithoutExtension(tokens[0].Trim('"', '\''));

            if (string.Equals(name, "gh", StringComparison.OrdinalIgnoreCase) &&
                CliAgentPluginProvider.IsMergeBypass("gh", tokens[1..]))
            {
                return "asks gh to merge despite failing checks (--admin, or the REST merge endpoint)";
            }

            // 860: the same binary the CLI plugin runs is reachable through a shell, where StripSkipPermissionFlags
            // never sees it. The flag is honoured only by the plugin's own opt-in, so naming it here is a bypass
            // attempt in every channel, and the refusal stays visible to the human (as --admin already does).
            if (CliAgentPluginProvider.IsAllowedCommand(name) &&
                tokens[1..].Any(CliAgentPluginProvider.IsSkipPermissionFlag))
            {
                return $"asks {name} to run with Asterly's approvals off ({CliAgentPluginProvider.SkipPermissionsFlag})";
            }
        }

        return null;
    }

    /// <summary>
    /// True when the command references something outside <paramref name="allowedRoots"/>: an absolute path
    /// outside them, a ".." that climbs out, the home directory ("~"), an environment variable, or a
    /// PowerShell provider drive. Relative paths are resolved against <paramref name="workingDirectory"/>.
    /// </summary>
    public static bool ReferencesOutsideWorkspace(
        string command,
        string workingDirectory,
        IReadOnlyList<string> allowedRoots,
        string shell)
    {
        var isCmd = string.Equals(Path.GetFileNameWithoutExtension(shell), "cmd", StringComparison.OrdinalIgnoreCase);
        if ((isCmd ? CmdVariable : ShellVariable).IsMatch(command))
        {
            return true;
        }

        // The shell removes quotes and escape characters inside a word ("'.''.'", "$'\x2e'", "\.\.", ".`.", ".^."),
        // so a token whose meaning depends on them cannot be checked lexically: fail closed.
        var shellName = Path.GetFileNameWithoutExtension(shell);
        var escape = isCmd ? '^'
            : shellName.Equals("powershell", StringComparison.OrdinalIgnoreCase) || shellName.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ? '`'
            : '\\';
        var tokens = Separators.Split(command)
            .SelectMany(segment => segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.Trim('"', '\''));

        foreach (var token in tokens)
        {
            if (token.IndexOfAny(['"', '\'', escape]) >= 0)
            {
                return true;
            }

            // "-Path:C:\x" / "--file=C:\x" carry the path inside the option token.
            var optionValueIndex = token.StartsWith('-') ? token.IndexOfAny(['=', ':']) : -1;
            var value = optionValueIndex > 0 ? token[(optionValueIndex + 1)..] : token;
            if (PathEscapes(value, workingDirectory, allowedRoots, isCmd))
            {
                return true;
            }

            // A short option with its value attached ("-f../x"): check the value too.
            if (token.Length > 2 && token[0] == '-' && token[1] != '-' &&
                PathEscapes(token[2..], workingDirectory, allowedRoots, isCmd))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PathEscapes(string value, string workingDirectory, IReadOnlyList<string> allowedRoots, bool isCmd)
    {
        if (value.Length == 0)
        {
            return false;
        }

        // "~", provider drives (Env:, HKLM:) and provider-qualified paths (FileSystem::C:\x).
        if (value.StartsWith('~') || PowerShellDrive.IsMatch(value) || value.Contains("::", StringComparison.Ordinal))
        {
            return true;
        }

        if (isCmd && CmdSwitch.IsMatch(value))
        {
            return false;
        }

        var segments = value.Split('/', '\\');
        if (segments.Any(MayMatchParent))
        {
            return true;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(value, workingDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        return !CliAgentPluginProvider.IsPathWithinAllowedRoots(fullPath, allowedRoots) ||
               ThroughLinkOutside(fullPath, allowedRoots);
    }

    // A wildcard segment made only of dots and wildcards (".?", ".*", "[.][.]") can expand to "..".
    private static bool MayMatchParent(string segment) =>
        segment.Length >= 2 &&
        segment.IndexOfAny(['?', '*', '[']) >= 0 &&
        segment.Any(c => c != '*') &&
        segment.All(c => c is '.' or '?' or '*' or '[' or ']');

    /// <summary>
    /// True when an existing component of <paramref name="fullPath"/> below its allowed root is a symlink or
    /// junction whose final target lies outside the allowed roots, or cannot be verified (fail closed).
    /// </summary>
    internal static bool ThroughLinkOutside(string fullPath, IReadOnlyList<string> allowedRoots) =>
        CheckLinks(fullPath, allowedRoots) != LinkCheck.Inside;

    /// <summary>
    /// Like <see cref="ThroughLinkOutside"/> but says why. <paramref name="finalLinkTarget"/> returns the final target of a
    /// link, or null when the path is not a link; it may throw <see cref="IOException"/>. Tests inject it.
    /// </summary>
    internal static LinkCheck CheckLinks(string fullPath, IReadOnlyList<string> allowedRoots, Func<string, string?>? finalLinkTarget = null)
    {
        finalLinkTarget ??= RealFinalLinkTarget;
        var roots = allowedRoots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToList();
        for (var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
             !string.IsNullOrEmpty(current) && !roots.Contains(current, StringComparer.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current))
        {
            try
            {
                var target = finalLinkTarget(current);
                if (target is not null && !CliAgentPluginProvider.IsPathWithinAllowedRoots(target, allowedRoots))
                {
                    return LinkCheck.Outside;
                }
            }
            catch (IOException)
            {
                return LinkCheck.Unresolvable;
            }
        }

        return LinkCheck.Inside;
    }

    private static string? RealFinalLinkTarget(string current)
    {
        FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
        if (!info.Exists || info.LinkTarget is null)
        {
            return null;
        }

        // A link that resolves to nothing leads nowhere we can vouch for: an empty path is outside every root.
        return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? string.Empty;
    }

    // "git branch" without a listing option creates a branch, so one is required. A bare word after it is a
    // pattern to filter by ("--list feature*"); before it, it is the name of the branch to create (457).
    private static bool IsListingBranch(IEnumerable<string> arguments)
    {
        var hasListingOption = false;
        foreach (var token in arguments)
        {
            if (!token.StartsWith('-'))
            {
                if (!hasListingOption)
                {
                    return false;
                }

                continue;
            }

            if (!ListingBranchOptions.Contains(token))
            {
                return false;
            }

            hasListingOption = true;
        }

        return hasListingOption;
    }

    private static bool IsDeniedOption(string token, string denied)    {
        // "-t" also matches bundled short options such as "-at" or "-uo".
        if (denied.Length == 2 && denied[0] == '-' && char.IsLetter(denied[1]))
        {
            return token.Length >= 2 && token[0] == '-' && token[1] != '-' && token.IndexOf(denied[1], 1) >= 0;
        }

        // "--output" also matches "--output=x" and GNU abbreviations such as "--outp=x".
        if (denied.StartsWith("--", StringComparison.Ordinal) && token.StartsWith("--", StringComparison.Ordinal))
        {
            var equals = token.IndexOf('=');
            var optionName = equals > 0 ? token[..equals] : token;
            return optionName.Length > 2 &&
                   (optionName.StartsWith(denied, StringComparison.OrdinalIgnoreCase) ||
                    denied.StartsWith(optionName, StringComparison.OrdinalIgnoreCase));
        }

        return token.StartsWith(denied, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsReadOnly(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        // Harmless stderr-to-stdout merge ("2>&1") does not write files or redirect to disk.
        var normalized = Regex.Replace(command, @"(?:^|\s)2>&1(?=\s|$)", " ");
        if (Forbidden.IsMatch(normalized))
        {
            return false;
        }

        foreach (var rawSegment in Separators.Split(normalized))
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            var tokens = segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim('"', '\''))
                .ToArray();

            // Quotes inside a word, or escape characters ahead of/inside an option, let the shell assemble a
            // denied option or subcommand ("--p're'", "$'-t'", "-e\xec", "-ex^ec") that the checks below cannot see.
            if (tokens.Any(t => t.IndexOfAny(['"', '\'']) >= 0 ||
                                (t.Length > 0 && (t[0] is '\\' or '^' || (t[0] == '-' && t.IndexOfAny(['\\', '^']) >= 0)))))
            {
                return false;
            }

            var commandToken = tokens[0];

            // A path-qualified program (".\cat.ps1", "C:\tools\git.exe") is not the trusted command it is named after.
            if (commandToken.Contains('/') || commandToken.Contains('\\'))
            {
                return false;
            }

            var name = Path.GetFileNameWithoutExtension(commandToken);
            if (!ReadOnlyCommands.Contains(name))
            {
                return false;
            }

            if (DeniedOptions.TryGetValue(name, out var deniedOptions) &&
                tokens.Skip(1).Any(t => deniedOptions.Any(o => IsDeniedOption(t, o))))
            {
                return false;
            }

            // "uniq input output" writes the output file; a lone "-" (stdin) is an operand too.
            if (name.Equals("uniq", StringComparison.OrdinalIgnoreCase) && tokens.Skip(1).Count(t => t == "-" || !t.StartsWith('-')) > 1)
            {
                return false;
            }

            if (name.Equals("git", StringComparison.OrdinalIgnoreCase))
            {
                // Only allowlisted global options may precede the subcommand ("-c"/"--config-env" can run programs).
                var subIndex = 1;
                while (subIndex < tokens.Length)
                {
                    var token = tokens[subIndex];
                    if (IsSafeGitGlobalOption(token))
                    {
                        subIndex++;
                        continue;
                    }

                    // "-C <path>" / "-C<path>" only picks which repository to inspect; the path itself is checked
                    // against the allowed workspaces by ReferencesOutsideWorkspace, so it cannot escape them (457).
                    if (token.Length > 2 && token.StartsWith("-C", StringComparison.Ordinal))
                    {
                        subIndex++;
                        continue;
                    }

                    // A "-" in the path slot means git consumed the next option as the repository path (or errored),
                    // so no repository is named and we cannot check containment: fail closed.
                    if (token.Equals("-C", StringComparison.Ordinal) && subIndex + 1 < tokens.Length &&
                        !tokens[subIndex + 1].StartsWith('-'))
                    {
                        subIndex += 2;
                        continue;
                    }

                    break;
                }

                var sub = subIndex < tokens.Length ? tokens[subIndex] : null;
                if (sub is null || !ReadOnlyGitSubcommands.Contains(sub))
                {
                    return false;
                }

                // "git remote add/remove/set-url" and "git config key value" change state.
                if (sub.Equals("remote", StringComparison.OrdinalIgnoreCase) &&
                    tokens.Skip(subIndex + 1).Any(t => !t.StartsWith('-') && !t.Equals("show", StringComparison.OrdinalIgnoreCase) && !t.Equals("get-url", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                if (sub.Equals("config", StringComparison.OrdinalIgnoreCase) &&
                    !tokens.Any(t => t is "--get" or "--list" or "-l" or "--get-all"))
                {
                    return false;
                }

                // "git worktree" inspects state only as "list"; "add", "remove", "prune", "lock" and "unlock" write.
                if (sub.Equals("worktree", StringComparison.OrdinalIgnoreCase) &&
                    tokens.Skip(subIndex + 1).Any(t => !t.StartsWith('-') && !t.Equals("list", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                if (sub.Equals("branch", StringComparison.OrdinalIgnoreCase) && !IsListingBranch(tokens.Skip(subIndex + 1)))
                {
                    return false;
                }
            }

            if (name.Equals("gh", StringComparison.OrdinalIgnoreCase))
            {
                if (tokens.Length == 2 && tokens[1].Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tokens.Length < 3 ||
                    !ReadOnlyGhResources.Contains(tokens[1]) ||
                    !ReadOnlyGhActions.Contains(tokens[2]))
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>Outcome of walking a path for symlinks and junctions below an allowed root.</summary>
internal enum LinkCheck
{
    Inside,
    Outside,
    /// <summary>A link's target could not be read, so it cannot be shown to stay inside.</summary>
    Unresolvable,
}
