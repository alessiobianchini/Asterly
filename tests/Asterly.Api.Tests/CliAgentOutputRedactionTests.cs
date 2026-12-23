using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 458 criterion 1: whatever cli_run_agent gets back from the process (stdout, stderr and the
/// detail of a failed exit) must pass through SecretRedactor before it reaches the model, the
/// transcript and the compaction prompt. Mirrors what LocalTerminalPluginProvider already does.
/// Issue 905: the fake CLI is now a generated script file (see FakeCli) instead of a cmd.exe
/// one-liner, so stream routing no longer depends on shell metacharacter sequencing.
/// Issue 910: the script directory belongs to this class and is disposed with it.
/// </summary>
[Collection(FakeCliCollection.Name)]
public sealed class CliAgentOutputRedactionTests : IDisposable
{
    // A shaped-but-fake GitHub token: the redactor turns it into "ghp_***" (see SecretRedactorTests).
    private const string FakeToken = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly FakeCli _cli = FakeCli.Create();
    private readonly FakeCliLedger _ledger;

    // Issue 915: teardown reports to the collection ledger, so a directory the delete could not remove is
    // counted instead of leaking in silence.
    public CliAgentOutputRedactionTests(FakeCliLedger ledger) => _ledger = ledger;

    public void Dispose() => FakeCli.Delete(_cli.WorkingDirectory, _ledger);

    [Fact]
    public async Task ExecuteProcess_Success_RedactsGitHubTokenFromStdout()
    {
        var (shell, args) = _cli.Command([$"echo {FakeToken}"], [$"echo {FakeToken}"]);

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("ghp_***", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteProcess_Success_RedactsGitHubTokenFromStderr()
    {
        var (shell, args) = _cli.Command([$"echo {FakeToken} 1>&2"], [$"echo {FakeToken} 1>&2"]);

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("[stderr] ghp_***", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteProcess_NonZeroExit_RedactsTokenInThrownDetail()
    {
        // The failed-exit path throws instead of returning, so redaction has to happen before the throw.
        var (shell, args) = _cli.Command(
            [$"echo {FakeToken}", "exit /b 7"],
            [$"echo {FakeToken}", "exit 7"]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None));

        Assert.DoesNotContain(FakeToken, ex.Message, StringComparison.Ordinal);
        Assert.Contains("ghp_***", ex.Message, StringComparison.Ordinal);
        Assert.StartsWith($"CLI '{shell}' exited with code 7", ex.Message);
    }

    [Fact]
    public async Task ExecuteProcess_RedactsBeforeTruncation()
    {
        // A secret cut in half by MaxOutputChars would otherwise match no rule: padding after the token
        // must not resurrect the raw value in the returned text.
        // 905: %%i, not %i - a FOR variable has to be doubled inside a batch script.
        var (shell, args) = _cli.Command(
            [$"echo {FakeToken}", "for /L %%i in (1,1,600) do @echo padding"],
            [$"echo {FakeToken}", "for i in $(seq 1 600); do echo padding; done"]);

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None);

        Assert.DoesNotContain(FakeToken, output, StringComparison.Ordinal);
        Assert.Contains("ghp_***", output, StringComparison.Ordinal);
        // Pins the fixture itself: the 600 lines have to be emitted by the script (in a .bat the FOR
        // variable is %%i, not %i), otherwise this test would pass against an empty output.
        Assert.Equal(600, output.Split("padding", StringSplitOptions.None).Length - 1);
    }
}
