using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 458 criterion 1: whatever cli_run_agent gets back from the process (stdout, stderr and the
/// detail of a failed exit) must pass through SecretRedactor before it reaches the model, the
/// transcript and the compaction prompt. Mirrors what LocalTerminalPluginProvider already does.
/// </summary>
public class CliAgentOutputRedactionTests
{
    // A shaped-but-fake GitHub token: the redactor turns it into "ghp_***" (see SecretRedactorTests).
    private const string FakeToken = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    [Fact]
    public async Task ExecuteProcess_Success_RedactsGitHubTokenFromStdout()
    {
        var (shell, args) = FakeCli($"echo {FakeToken}", $"echo {FakeToken}");

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, Path.GetTempPath(), 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("ghp_***", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteProcess_Success_RedactsGitHubTokenFromStderr()
    {
        var (shell, args) = FakeCli($"echo {FakeToken} 1>&2", $"echo {FakeToken} 1>&2");

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, Path.GetTempPath(), 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("[stderr] ghp_***", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteProcess_NonZeroExit_RedactsTokenInThrownDetail()
    {
        // The failed-exit path throws instead of returning, so redaction has to happen before the throw.
        var (shell, args) = FakeCli($"echo {FakeToken}& exit /b 7", $"echo {FakeToken}; exit 7");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliAgentPluginProvider.ExecuteProcessAsync(shell, args, Path.GetTempPath(), 30, CancellationToken.None));

        Assert.DoesNotContain(FakeToken, ex.Message, StringComparison.Ordinal);
        Assert.Contains("ghp_***", ex.Message, StringComparison.Ordinal);
        Assert.StartsWith($"CLI '{shell}' exited with code 7", ex.Message);
    }

    [Fact]
    public async Task ExecuteProcess_RedactsBeforeTruncation()
    {
        // A secret cut in half by MaxOutputChars would otherwise match no rule: padding after the token
        // must not resurrect the raw value in the returned text.
        var (shell, args) = FakeCli(
            $"echo {FakeToken}& for /L %i in (1,1,600) do @echo padding",
            $"echo {FakeToken}; for i in $(seq 1 600); do echo padding; done");

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, Path.GetTempPath(), 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("ghp_***", output, StringComparison.Ordinal);
    }

    private static (string Shell, IReadOnlyList<string> Args) FakeCli(string windowsScript, string posixScript) =>
        OperatingSystem.IsWindows() ? ("cmd.exe", ["/c", windowsScript]) : ("/bin/sh", ["-c", posixScript]);
}
