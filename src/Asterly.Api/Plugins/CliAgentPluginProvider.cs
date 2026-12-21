using System.Diagnostics;
using System.Text;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Plugins;

/// <summary>
/// Desktop CLI agent plugin (claude, agy, codex, gh) with executable allowlist, workspace sandboxing, and HITL gating.
/// </summary>
public sealed class CliAgentPluginProvider : IBotPluginProvider
{
    public const string PluginKind = "builtin:cli-agent";
    private const int MaxOutputChars = 16_000;
    private const int MaxErrorChars = 2_000;

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude",
        "agy",
        "codex",
        "gh"
    };

    public string Kind => PluginKind;

    // #860: a dropped bypass flag has to be visible server-side, otherwise "the model never tried" and "the model
    // tried and was silently blocked" are indistinguishable in the logs. Optional so the 4 existing construction
    // sites and the DI registration (AsterlyHost.cs:159) keep working unchanged.
    private readonly ILogger _logger;

    public CliAgentPluginProvider(ILogger<CliAgentPluginProvider>? logger = null)
        => _logger = logger ?? NullLogger<CliAgentPluginProvider>.Instance;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var command = string.IsNullOrWhiteSpace(entry.EndpointOrCommand)
            ? config.GetValueOrDefault("command", "claude")
            : entry.EndpointOrCommand.Trim();
        var allowedWorkspacesRaw = config.GetValueOrDefault("allowedWorkspaces", string.Empty);
        var timeoutSeconds = ReadTimeoutSeconds(entry.ConfigJson);
        // 458: the approval-bypass flag is opt-in per plugin, never implied by print mode.
        var skipPermissions = ReadSkipPermissions(entry.ConfigJson);
        if (skipPermissions && approvalPolicy != ApprovalPolicy.None)
        {
            // 853: the administrator opted the plugin into an approval-free CLI session, but the effective floor
            // wins - that flag is what turns Asterly's approvals off inside the child process. Logged once per bot
            // build, not once per call: the conflict is a property of the configuration, and a test of it must not
            // need to launch the CLI. Without this line an admin sees approvals fire and cannot tell why.
            _logger.LogWarning(
                "Plugin {PluginName} sets skipPermissions, but the effective approval policy ({Policy}) is stricter, so {Flag} is not passed to {Command}.",
                entry.Name, approvalPolicy.ToString(), SkipPermissionsFlag, command);
        }

        var runCliCore = AIFunctionFactory.Create(
            async (string promptOrArgs, string? workingDirectory = null, CancellationToken ct = default) =>
            {
                if (!IsAllowedCommand(command))
                {
                    return $"CLI command '{command}' is not in the allowed list ({string.Join(", ", AllowedCommands)}).";
                }

                var allowedRoots = ParseAllowedWorkspaces(allowedWorkspacesRaw);
                if (allowedRoots.Count == 0)
                {
                    return "CLI plugin has no 'allowedWorkspaces' configured.";
                }

                var targetDir = string.IsNullOrWhiteSpace(workingDirectory)
                    ? allowedRoots[0]
                    : Path.GetFullPath(workingDirectory.Trim());

                if (!IsPathWithinAllowedRoots(targetDir, allowedRoots))
                {
                    return $"Working directory '{targetDir}' is outside configured allowedWorkspaces.";
                }

                if (!Directory.Exists(targetDir))
                {
                    return $"Working directory '{targetDir}' does not exist.";
                }

                var args = BuildArguments(command, promptOrArgs);
                if (IsCredentialDump(command, args))
                {
                    return $"Refused: '{command} {string.Join(' ', args)}' prints a credential into the transcript. "
                        + "Run it from the terminal plugin instead.";
                }

                if (IsMergeBypass(command, args))
                {
                    return $"Refused: '{command} {string.Join(' ', args)}' merges despite failing checks. "
                        + "Only the supervisor may do that (decision 0006).";
                }

                var processArgs = BuildProcessArguments(command, args, skipPermissions, approvalPolicy);
                var modelNamedTheFlag = args.Any(IsSkipPermissionFlag);
                if (modelNamedTheFlag)
                {
                    // #860: the model named the bypass flag itself. It is gone from the vector, but the attempt
                    // must leave a trace naming the plugin, or the gate looks like it was never tested. Comparing
                    // vector lengths would miss the case where the plugin's own opt-in re-adds the flag.
                    _logger.LogWarning(
                        "Dropped a model-supplied {Flag} from plugin {PluginName}; the flag is only honoured from the plugin's own skipPermissions setting.",
                        SkipPermissionsFlag, entry.Name);
                }

                if (modelNamedTheFlag && IsUnrunnableAfterStrip(processArgs))
                {
                    // #860: an emptied vector would start the CLI with nothing to do, and the call would end as an
                    // unexplained timeout. Say why instead.
                    return $"Refused: after the approval-bypass flag was dropped, '{command}' would receive no arguments to run.";
                }

                return await ExecuteProcessAsync(command, processArgs, targetDir, timeoutSeconds, ct);
            },
            name: "cli_run_agent",
            description: $"Runs the configured desktop CLI tool ({command}) inside an allowed workspace directory.");

        AITool tool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(runCliCore)
            : runCliCore;

        return [tool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var command = string.IsNullOrWhiteSpace(entry.EndpointOrCommand)
            ? config.GetValueOrDefault("command", "claude")
            : entry.EndpointOrCommand.Trim();

        if (!IsAllowedCommand(command))
        {
            return new PluginTestResult(false, $"Command '{command}' is not in the allowed list ({string.Join(", ", AllowedCommands)}).");
        }

        try
        {
            var output = await ExecuteProcessAsync(command, ["--version"], Environment.CurrentDirectory, 10, ct);
            return new PluginTestResult(true, $"CLI '{command}' is available: {output.Split('\n')[0].Trim()}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PluginTestResult(false, $"CLI '{command}' check failed: {ex.Message}");
        }
    }

    public static bool IsAllowedCommand(string command)
        => !string.IsNullOrWhiteSpace(command) && AllowedCommands.Contains(command.Trim());

    /// <summary>
    /// 866: accepts both spellings of the opt-in - the string "true" the UI writes and the bare JSON true the
    /// docs phrase it as. ReadStringMap drops non-string values, so the unquoted form used to mean "off" silently.
    /// </summary>
    internal static bool ReadSkipPermissions(string? configJson)
        => PluginConfigHelper.ReadBool(configJson, "skipPermissions");

    /// <summary>
    /// 872: 120 s default, 600 s ceiling. Read from the document rather than the string map so the unquoted
    /// spelling an admin writes by hand (timeoutSeconds: 300) is not silently replaced by the default.
    /// </summary>
    internal static int ReadTimeoutSeconds(string? configJson)
        => PluginConfigHelper.ReadInt(configJson, "timeoutSeconds", 120, 600);

    public static List<string> ParseAllowedWorkspaces(string raw)
        => raw.Split([';', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static bool IsPathWithinAllowedRoots(string targetPath, IReadOnlyList<string> allowedRoots)
    {
        var fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var root in allowedRoots)
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullTarget, fullRoot, StringComparison.OrdinalIgnoreCase) ||
                fullTarget.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static IReadOnlyList<string> BuildArguments(string command, string promptOrArgs)
    {
        var trimmed = promptOrArgs?.Trim() ?? string.Empty;
        if (string.Equals(command, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return ["-p", trimmed];
        }

        // agy reads prompts only from -p/--print, so free text (no leading flag) is sent as a single -p value.
        if (string.Equals(command, "agy", StringComparison.OrdinalIgnoreCase)
            && trimmed.Length > 0
            && !trimmed.StartsWith('-'))
        {
            return ["-p", trimmed];
        }

        // Split whitespace-delimited arguments for agy/codex/gh without invoking a shell.
        // Single or double quotes group words into one argument (e.g. -p "fix the bug").
        return TokenizeArguments(trimmed);
    }

    /// <summary>
    /// Commands that print a live credential to stdout, which would then reach the model, the transcript and the
    /// compaction prompt. Refused here (458) because <c>gh</c> is allowlisted and its arguments pass through.
    /// </summary>
    public static bool IsCredentialDump(string command, IReadOnlyList<string> args)
    {
        if (!string.Equals(Path.GetFileNameWithoutExtension(command), "gh", StringComparison.OrdinalIgnoreCase)
            || args.Count == 0)
        {
            return false;
        }

        // gh accepts global flags before the subcommand ("gh -R owner/repo auth token"), so the subcommand is
        // looked for among the non-flag tokens instead of args[0]; a flag never hides a credential dump (458 review).
        var subcommands = args.Where(a => !a.StartsWith('-')).ToList();

        if (Adjacent(subcommands, "auth", "token"))
        {
            return true;
        }

        // gh auth status -t / --show-token prints the token; plain "gh auth status" only says whether one exists.
        return subcommands.Contains("auth", StringComparer.OrdinalIgnoreCase)
            && args.Any(a => a is "-t" or "--show-token");
    }

    /// <summary>
    /// gh invocations that ask GitHub to merge despite failing checks. Decision 0006 states "red PRs cannot merge",
    /// but branch protection does not enforce admins, so the flag never reaches gh from a bot (455). The merge
    /// subcommand is matched among the non-flag tokens because gh accepts global flags before it.
    /// </summary>
    public static bool IsMergeBypass(string command, IReadOnlyList<string> args)
    {
        if (!string.Equals(Path.GetFileNameWithoutExtension(command), "gh", StringComparison.OrdinalIgnoreCase)
            || args.Count == 0)
        {
            return false;
        }

        var tokens = args.Select(StripShellQuotes).ToList();
        if (tokens.Any(t => string.Equals(t, "merge", StringComparison.OrdinalIgnoreCase))
            && tokens.Any(t => t.StartsWith("--admin", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // gh api <endpoint> merges through the REST endpoint, which needs no --admin flag when the token is an admin:
        // a bot never calls it (reads go through pr view / pr checks), so any merge-shaped endpoint is refused (455).
        return tokens.Any(t => !t.StartsWith('-') && string.Equals(t, "api", StringComparison.OrdinalIgnoreCase))
            && tokens.Any(t => !t.StartsWith('-') && IsMergeEndpoint(t));
    }

    /// <summary>
    /// True when a gh api positional is a merge endpoint: its last path segment is "merge" or "merges".
    /// </summary>
    private static bool IsMergeEndpoint(string token)
    {
        var slash = token.LastIndexOf('/');
        var lastSegment = slash < 0 ? token : token[(slash + 1)..];
        return string.Equals(lastSegment, "merge", StringComparison.OrdinalIgnoreCase)
            || string.Equals(lastSegment, "merges", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes the quotes the shell itself would remove inside a word, so "--ad''min" cannot hide a flag (455).
    /// </summary>
    internal static string StripShellQuotes(string token) => token.Replace("'", string.Empty).Replace("\"", string.Empty);

    // The one flag that turns Asterly's approvals off inside the external CLI. Spelled here once so every channel
    // that can start a process checks the same thing (#858, #860).
    internal const string SkipPermissionsFlag = "--dangerously-skip-permissions";

    private static readonly string[] PromptFlags = ["-p", "--print", "--prompt"];

    /// <summary>
    /// True when a token names the approval-bypass flag: the bare flag, or it carrying a value in the
    /// <c>name=value</c> / <c>name:value</c> form Go-style CLIs accept. Compared after shell-quote removal so a
    /// split token cannot hide it (#455), and a longer name such as <c>--dangerously-skip-permissions-later</c>
    /// does not match, so widening the check cannot swallow an unrelated flag (#860).
    /// </summary>
    public static bool IsSkipPermissionFlag(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var name = StripShellQuotes(token);
        if (!name.StartsWith(SkipPermissionsFlag, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Length == SkipPermissionsFlag.Length || name[SkipPermissionsFlag.Length] is '=' or ':';
    }

    /// <summary>
    /// True when an argument vector cannot do anything: empty, or ending in a prompt flag whose value a strip
    /// removed. Launching such a vector starts the CLI with nothing to do, and the run then hangs until the
    /// timeout and reports only "timed out" (#860 review).
    /// </summary>
    public static bool IsUnrunnableAfterStrip(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return true;
        }

        var last = StripShellQuotes(args[^1]);
        return PromptFlags.Any(f => string.Equals(f, last, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when <paramref name="second"/> follows <paramref name="first"/>, not necessarily adjacently: a flag value such as
    /// <c>--hostname github.com</c> may sit between them ("gh auth --hostname github.com token").
    /// </summary>
    private static bool Adjacent(IReadOnlyList<string> tokens, string first, string second)
    {
        var firstIndex = tokens.ToList().FindIndex(t => string.Equals(t, first, StringComparison.OrdinalIgnoreCase));
        return firstIndex >= 0
            && tokens.Skip(firstIndex + 1).Any(t => string.Equals(t, second, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The final argument vector for the process. The approval-bypass flag is added only when the plugin explicitly
    /// opts in (458) and no stricter approval policy is in force (853); it never comes from the model-supplied
    /// arguments alone.
    /// </summary>
    /// <remarks>
    /// <paramref name="approvalPolicy"/> is the *effective* policy, i.e. the bot's value after
    /// <see cref="ApprovalPolicyFloor"/> has clamped it, and it is required rather than optional on purpose: a
    /// default of <see cref="ApprovalPolicy.None"/> here would let a new caller silently re-open the bypass.
    /// </remarks>
    public static IReadOnlyList<string> BuildProcessArguments(
        string command, IReadOnlyList<string> args, bool skipPermissions, ApprovalPolicy approvalPolicy)
    {
        // 858/860: promptOrArgs is model-supplied and a leading '-' token passes straight through
        // TokenizeArguments, so any copy of the flag - bare or with a =value - is dropped here and re-added only
        // from the plugin's own opt-in. IsSkipPermissionFlag strips quotes, covering the --dangerously-skip'-'
        // permissions evasion already handled for --ad''min (455).
        var stripped = StripSkipPermissionFlags(args);
        var isAgyPrint = string.Equals(Path.GetFileNameWithoutExtension(command), "agy", StringComparison.OrdinalIgnoreCase)
            && stripped.Any(a => IsPromptFlag(a));
        if (!skipPermissions || !isAgyPrint || approvalPolicy != ApprovalPolicy.None)
        {
            return stripped;
        }

        return [SkipPermissionsFlag, .. stripped];
    }

    /// <summary>
    /// Removes every approval-bypass flag from a model-supplied vector, comparing after shell-quote removal so a
    /// quoted fragment cannot hide it.
    /// </summary>
    internal static IReadOnlyList<string> StripSkipPermissionFlags(IReadOnlyList<string> args)
        => args.Where(t => !IsSkipPermissionFlag(t)).ToList();

    private static bool IsPromptFlag(string token)
        => PromptFlags.Any(f => string.Equals(StripShellQuotes(token), f, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<string> TokenizeArguments(string input)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var hasToken = false;
        char quote = '\0';
        foreach (var ch in input)
        {
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"' || ch == '\'')
            {
                quote = ch;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    internal static async Task<string> ExecuteProcessAsync(
        string command,
        IReadOnlyList<string> args,
        string workingDirectory,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // 458: the bypass flag is decided by BuildProcessArguments from plugin config, never implied here.
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{command}'.");
        process.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            // Throwing (not returning text) makes the tool call end as "failed" in the UI and audit log.
            throw new TimeoutException($"CLI '{command}' timed out after {timeoutSeconds}s.");
        }

        // 458: redact before truncation and before any throw, so a secret cannot reach the model, the transcript
        // or the compaction prompt (the same protection LocalTerminalPluginProvider already applies).
        var stdout = SecretRedactor.Redact(await stdoutTask);
        var stderr = SecretRedactor.Redact(await stderrTask);
        var combined = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout)) combined.AppendLine(stdout.Trim());
        if (!string.IsNullOrWhiteSpace(stderr)) combined.AppendLine($"[stderr] {stderr.Trim()}");

        var text = combined.ToString().Trim();
        if (text.Length > MaxOutputChars)
        {
            text = text[..MaxOutputChars] + "\n...[truncated]";
        }

        if (process.ExitCode != 0)
        {
            // A non-zero exit is a failed tool call (UI status and audit outcome), not a normal result.
            var detail = string.IsNullOrEmpty(text) ? "no output" : text.Length > MaxErrorChars ? text[..MaxErrorChars] + "\n...[truncated]" : text;
            throw new InvalidOperationException($"CLI '{command}' exited with code {process.ExitCode}: {detail}");
        }

        return string.IsNullOrEmpty(text) ? "Process exited with code 0." : text;
    }
}
