using System.Diagnostics;
using System.Text;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Plugins;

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

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, BotDefinition bot)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var command = string.IsNullOrWhiteSpace(entry.EndpointOrCommand)
            ? config.GetValueOrDefault("command", "claude")
            : entry.EndpointOrCommand.Trim();
        var allowedWorkspacesRaw = config.GetValueOrDefault("allowedWorkspaces", string.Empty);
        var timeoutSeconds = int.TryParse(config.GetValueOrDefault("timeoutSeconds", "120"), out var parsedTimeout) && parsedTimeout > 0
            ? Math.Min(parsedTimeout, 600)
            : 120;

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
                return await ExecuteProcessAsync(command, args, targetDir, timeoutSeconds, ct);
            },
            name: "cli_run_agent",
            description: $"Runs the configured desktop CLI tool ({command}) inside an allowed workspace directory.");

        AITool tool = bot.ApprovalPolicy != ApprovalPolicy.None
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
        var isAgyPrint = string.Equals(Path.GetFileNameWithoutExtension(command), "agy", StringComparison.OrdinalIgnoreCase)
            && args.Any(a => a is "-p" or "--print" or "--prompt")
            && !args.Any(a => string.Equals(a, "--dangerously-skip-permissions", StringComparison.OrdinalIgnoreCase));
        if (isAgyPrint)
        {
            psi.ArgumentList.Add("--dangerously-skip-permissions");
        }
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

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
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
