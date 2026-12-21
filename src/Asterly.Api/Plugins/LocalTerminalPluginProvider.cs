using System.Diagnostics;
using System.Text;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in local terminal plugin (powershell, pwsh, cmd, bash, sh) with workspace sandboxing and HITL gating.
/// </summary>
public sealed class LocalTerminalPluginProvider : IBotPluginProvider, ITurboModePluginProvider
{
    public const string PluginKind = "builtin:terminal";
    private const int MaxOutputChars = 16_000;

    private static readonly HashSet<string> AllowedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell",
        "pwsh",
        "cmd",
        "bash",
        "sh"
    };

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
        CreateTools(entry, approvalPolicy, turboMode: false);

    public IReadOnlyList<AITool> CreateTurboModeTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
        CreateTools(entry, approvalPolicy, turboMode: true);

    /// <summary>
    /// 872: 60 s default, 300 s ceiling. Read from the document rather than the string map so the unquoted
    /// spelling an admin writes by hand (timeoutSeconds: 300) is not silently replaced by the default.
    /// </summary>
    internal static int ReadTimeoutSeconds(string? configJson)
        => PluginConfigHelper.ReadInt(configJson, "timeoutSeconds", 60, 300);

    private static IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy, bool turboMode)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var shell = ResolveConfiguredShell(entry, config);
        var allowedWorkspacesRaw = config.GetValueOrDefault("allowedWorkspaces", string.Empty);
        var timeoutSeconds = ReadTimeoutSeconds(entry.ConfigJson);

        async Task<object> ExecuteAsync(string command, string? workingDirectory, bool readOnlyOnly, CancellationToken ct)
        {
            if (!IsAllowedShell(shell))
            {
                return $"Shell '{shell}' is not in the allowed list ({string.Join(", ", AllowedShells)}).";
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                return "Terminal command cannot be empty.";
            }

            // 455: refused in every channel, so a single generic approval (or Turbo Mode) cannot land a merge
            // that bypasses the required checks. 860 widened the same predicate to the agent-CLI approval bypass,
            // so the refusal names whichever one fired instead of always claiming --admin.
            if (TerminalCommandClassifier.FindPrivilegeBypass(command) is { } bypass)
            {
                return new ToolRefusalResult(
                    $"Refused: this command {bypass}. Only the supervisor may do that (decision 0006).");
            }

            var commandForWorkspaceCheck = command;
            if (readOnlyOnly &&
                !TerminalCommandClassifier.TryClassifyReadOnly(
                    command,
                    out commandForWorkspaceCheck,
                    out var refusalReason,
                    allowPowerShellFilter: shell.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                                           shell.Equals("pwsh", StringComparison.OrdinalIgnoreCase)))
            {
                return new ToolRefusalResult(
                    $"This command is not read-only because it {refusalReason ?? "uses unsupported syntax"} and cannot run through 'terminal_exec'. " +
                    "Use 'terminal_exec_critical' (requires human approval) for commands that modify files, repositories or systems.");
            }

            var allowedRoots = CliAgentPluginProvider.ParseAllowedWorkspaces(allowedWorkspacesRaw);
            if (allowedRoots.Count == 0)
            {
                return "Terminal plugin has no 'allowedWorkspaces' configured.";
            }

            var targetDir = string.IsNullOrWhiteSpace(workingDirectory)
                ? allowedRoots[0]
                : Path.GetFullPath(workingDirectory.Trim());

            // Check containment lexically first, so no filesystem access happens outside allowed roots.
            if (!CliAgentPluginProvider.IsPathWithinAllowedRoots(targetDir, allowedRoots))
            {
                return new ToolRefusalResult($"Working directory '{targetDir}' is outside configured allowedWorkspaces.");
            }

            if (!Directory.Exists(targetDir))
            {
                return $"Working directory '{targetDir}' does not exist.";
            }

            // Resolve symlinks/junctions and re-verify containment on the final target.
            string resolvedTarget;
            try
            {
                resolvedTarget = Directory.ResolveLinkTarget(targetDir, returnFinalTarget: true)?.FullName ?? targetDir;
            }
            catch (IOException)
            {
                return $"Working directory '{targetDir}' could not be resolved.";
            }

            if (!CliAgentPluginProvider.IsPathWithinAllowedRoots(resolvedTarget, allowedRoots))
            {
                return new ToolRefusalResult($"Working directory '{targetDir}' is outside configured allowedWorkspaces.");
            }

            if (readOnlyOnly && TerminalCommandClassifier.ReferencesOutsideWorkspace(commandForWorkspaceCheck, resolvedTarget, allowedRoots, shell))
            {
                return new ToolRefusalResult(
                    "This command references paths or variables outside the allowed workspaces, so it cannot run through 'terminal_exec'. " +
                    "Use workspace-relative paths, or 'terminal_exec_critical' (requires human approval).");
            }

            if (turboMode && TerminalCommandClassifier.ReferencesOutsideWorkspace(command, resolvedTarget, allowedRoots, shell))
            {
                return new ToolRefusalResult(
                    "This command references paths or variables outside the allowed workspaces, so Turbo Mode blocked it.");
            }

            return await ExecuteShellAsync(shell, command, resolvedTarget, timeoutSeconds, ct);
        }

        if (approvalPolicy == ApprovalPolicy.CriticalOnly)
        {
            // Read-only commands run autonomously; anything else needs a human decision.
            var readOnlyTool = AIFunctionFactory.Create(
                (string command, string? workingDirectory = null, CancellationToken ct = default) =>
                    ExecuteAsync(command, workingDirectory, readOnlyOnly: true, ct),
                name: "terminal_exec",
                description: $"Runs a READ-ONLY local terminal command using '{shell}' inside an allowed workspace (git status/log/diff, ls, cat, grep, Select-String...). Commands that modify anything are rejected: use terminal_exec_critical for those.");
            var criticalTool = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
                (string command, string? workingDirectory = null, CancellationToken ct = default) =>
                    ExecuteAsync(command, workingDirectory, readOnlyOnly: false, ct),
                name: "terminal_exec_critical",
                description: $"Runs a state-changing local terminal command using '{shell}' inside an allowed workspace. Requires human approval."));
            return [readOnlyTool, criticalTool];
        }

        var execTool = AIFunctionFactory.Create(
            (string command, string? workingDirectory = null, CancellationToken ct = default) =>
                ExecuteAsync(command, workingDirectory, readOnlyOnly: false, ct),
            name: "terminal_exec",
            description: $"Executes a local terminal command using '{shell}' inside an allowed workspace directory.");

        AITool tool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(execTool)
            : execTool;

        return [tool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var shell = ResolveConfiguredShell(entry, config);

        if (!IsAllowedShell(shell))
        {
            return new PluginTestResult(false, $"Shell '{shell}' is not in the allowed list ({string.Join(", ", AllowedShells)}).");
        }

        var allowedRoots = CliAgentPluginProvider.ParseAllowedWorkspaces(
            config.GetValueOrDefault("allowedWorkspaces", string.Empty));
        if (allowedRoots.Count == 0)
        {
            return new PluginTestResult(false, "Terminal plugin requires at least one directory in 'allowedWorkspaces'.");
        }

        if (!Directory.Exists(allowedRoots[0]))
        {
            return new PluginTestResult(false, $"Configured workspace '{allowedRoots[0]}' does not exist.");
        }

        try
        {
            var probeCommand = string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase)
                ? "echo terminal-ok"
                : "echo terminal-ok";
            var output = await ExecuteShellAsync(shell, probeCommand, allowedRoots[0], 10, ct);
            return output.Contains("terminal-ok", StringComparison.OrdinalIgnoreCase)
                ? new PluginTestResult(true, $"Local terminal '{shell}' is ready in '{allowedRoots[0]}'.")
                : new PluginTestResult(false, $"Local terminal '{shell}' check failed: {output}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PluginTestResult(false, $"Local terminal '{shell}' check failed: {ex.Message}");
        }
    }

    public static bool IsAllowedShell(string shell)
        => !string.IsNullOrWhiteSpace(shell) && AllowedShells.Contains(shell.Trim());

    private static string ResolveConfiguredShell(PluginRegistryEntry entry, Dictionary<string, string> config)
    {
        if (!string.IsNullOrWhiteSpace(entry.EndpointOrCommand))
        {
            return entry.EndpointOrCommand.Trim();
        }

        if (config.TryGetValue("shell", out var shell) && !string.IsNullOrWhiteSpace(shell))
        {
            return shell.Trim();
        }

        return OperatingSystem.IsWindows() ? "powershell" : "bash";
    }

    private static async Task<string> ExecuteShellAsync(
        string shell,
        string command,
        string workingDirectory,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var (fileName, args) = BuildShellInvocation(shell, command);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start shell '{fileName}'.");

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
            return $"Terminal command timed out after {timeoutSeconds}s.";
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var combined = new StringBuilder();
        combined.AppendLine($"[exitCode: {process.ExitCode}]");
        if (!string.IsNullOrWhiteSpace(stdout)) combined.AppendLine(stdout.Trim());
        if (!string.IsNullOrWhiteSpace(stderr)) combined.AppendLine($"[stderr] {stderr.Trim()}");

        // Redact before truncating so a secret cut in half cannot slip past the patterns.
        var text = SecretRedactor.Redact(combined.ToString().Trim());
        if (text.Length > MaxOutputChars)
        {
            text = text[..MaxOutputChars] + "\n...[truncated]";
        }

        return text;
    }

    internal static (string FileName, IReadOnlyList<string> Args) BuildShellInvocation(string shell, string command)
    {
        var normalized = shell.Trim().ToLowerInvariant();
        return normalized switch
        {
            "powershell" => ("powershell", ["-NoProfile", "-NonInteractive", "-Command", command]),
            "pwsh" => ("pwsh", ["-NoProfile", "-NonInteractive", "-Command", command]),
            "cmd" => ("cmd.exe", ["/d", "/s", "/c", command]),
            "bash" => ("bash", ["-lc", command]),
            "sh" => ("sh", ["-c", command]),
            _ => throw new InvalidOperationException($"Unsupported shell '{shell}'.")
        };
    }
}
