using System.Text.RegularExpressions;

namespace MAFBot.Api.Plugins;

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
        "status", "log", "diff", "show", "ls-files", "rev-parse", "blame", "shortlog", "describe", "remote", "config"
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
        "--no-pager", "-P", "--no-optional-locks"
    };

    // Per-command options that make an otherwise read-only command write files or run other programs.
    private static readonly Dictionary<string, string[]> WritingOptionPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find"] = ["-delete", "-exec", "-ok", "-fprint", "-fls"],
        ["sort"] = ["-o", "--output", "/o"],
        ["tree"] = ["-o"],
        ["git"] = ["--output"]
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

        var tokens = Separators.Split(command)
            .SelectMany(segment => segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.Trim('"', '\''));

        foreach (var token in tokens)
        {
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
    /// junction whose final target lies outside the allowed roots.
    /// </summary>
    private static bool ThroughLinkOutside(string fullPath, IReadOnlyList<string> allowedRoots)
    {
        var roots = allowedRoots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToList();
        for (var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
             !string.IsNullOrEmpty(current) && !roots.Contains(current, StringComparer.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current))
        {
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.Exists && info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null || !CliAgentPluginProvider.IsPathWithinAllowedRoots(target.FullName, allowedRoots))
                    {
                        return true;
                    }
                }
            }
            catch (IOException)
            {
                return true;
            }
        }

        return false;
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

            var tokens = segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var commandToken = tokens[0].Trim('"', '\'');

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

            if (WritingOptionPrefixes.TryGetValue(name, out var writingOptions) &&
                tokens.Skip(1).Any(t => writingOptions.Any(o => t.StartsWith(o, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }

            // "uniq input output" writes the output file.
            if (name.Equals("uniq", StringComparison.OrdinalIgnoreCase) && tokens.Skip(1).Count(t => !t.StartsWith('-')) > 1)
            {
                return false;
            }

            if (name.Equals("git", StringComparison.OrdinalIgnoreCase))
            {
                // Only allowlisted global options may precede the subcommand ("-c"/"--config-env" can run programs).
                var subIndex = 1;
                while (subIndex < tokens.Length && SafeGitGlobalOptions.Contains(tokens[subIndex]))
                {
                    subIndex++;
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
