using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

[Collection(FakeCliCollection.Name)]
public sealed class CliAgentArgumentTests : IDisposable
{
    // Issue 910: the script directory belongs to this class, so it is removed when the class finishes
    // instead of staying in TEMP for the lifetime of the machine.
    // Issue 915: deletion is reported to the collection ledger, so a directory that survives is counted.
    private readonly FakeCli _cli = FakeCli.Create();
    private readonly FakeCliLedger _ledger;

    public CliAgentArgumentTests(FakeCliLedger ledger) => _ledger = ledger;

    public void Dispose() => FakeCli.Delete(_cli.WorkingDirectory, _ledger);

    [Theory]
    [InlineData("-p \"fix the bug in D:\\Git\\x\"", new[] { "-p", "fix the bug in D:\\Git\\x" })]
    [InlineData("-p 'fix the bug'", new[] { "-p", "fix the bug" })]
    [InlineData("--version", new[] { "--version" })]
    [InlineData("  a   b  ", new[] { "a", "b" })]
    [InlineData("-p \"\"", new[] { "-p", "" })]
    [InlineData("", new string[0])]
    public void TokenizeArguments_GroupsQuotedWords(string input, string[] expected)
    {
        Assert.Equal(expected, CliAgentPluginProvider.TokenizeArguments(input));
    }

    [Fact]
    public void BuildArguments_Agy_WrapsFreeTextAsSinglePrompt()
    {
        var args = CliAgentPluginProvider.BuildArguments("agy", "Fix BUG A in AsterlyHost.cs");

        Assert.Equal(new[] { "-p", "Fix BUG A in AsterlyHost.cs" }, args);
    }

    [Fact]
    public void BuildArguments_Agy_KeepsExplicitFlagsAndQuotedPrompt()
    {
        var args = CliAgentPluginProvider.BuildArguments("agy", "-p \"Fix BUG A\"");

        Assert.Equal(new[] { "-p", "Fix BUG A" }, args);
    }

    [Fact]
    public async Task ExecuteProcess_NonZeroExit_ThrowsWithExitCodeAndStderr()
    {
        // 905: written as a two-line script instead of `a& b 1>&2& exit /b 3`, because the old form
        // let cmd.exe's metacharacter sequencing decide which stream each line landed on.
        var (shell, args) = _cli.Command(
            ["echo partial output", "echo something broke 1>&2", "exit /b 3"],
            ["echo partial output", "echo something broke 1>&2", "exit 3"]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None));

        Assert.StartsWith($"CLI '{shell}' exited with code 3", ex.Message);
        Assert.Contains("[stderr] something broke", ex.Message);
        Assert.Contains("partial output", ex.Message);
    }

    [Fact]
    public async Task ExecuteProcess_Timeout_Throws()
    {
        var (shell, args) = _cli.Command(
            ["ping -n 30 127.0.0.1 >nul"],
            ["sleep 30"]);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 1, CancellationToken.None));

        Assert.Equal($"CLI '{shell}' timed out after 1s.", ex.Message);
    }

    [Fact]
    public async Task ExecuteProcess_Success_ReturnsOutput()
    {
        var (shell, args) = _cli.Command(["echo all good"], ["echo all good"]);

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, _cli.WorkingDirectory, 30, CancellationToken.None);

        Assert.Equal("all good", output);
    }

    [Fact]
    public async Task ExecuteProcess_RunFromDirectoryWithSpace_FindsScript()
    {
        // 909 review: cmd.exe /c has its own quote-stripping rules, so an absolute script path under a
        // directory containing a space (an account like "C:\Users\John Smith\AppData\Local\Temp") could
        // fail on a developer machine while CI, whose TEMP has no space, stays green.
        var dir = Path.Combine(_cli.WorkingDirectory, "temp with space");
        Directory.CreateDirectory(dir);

        var (shell, args) = _cli.Command(["echo all good"], ["echo all good"], workingDirectory: dir);

        var output = await CliAgentPluginProvider.ExecuteProcessAsync(shell, args, dir, 30, CancellationToken.None);

        Assert.Equal("all good", output);
    }

    [Fact]
    public void CliTool_WorkingDirectory_IsOptional()
    {
        // Models usually omit it; a required parameter made every such call fail before the CLI ran.
        var tool = new CliAgentPluginProvider().CreateTools(
            new Asterly.Api.Data.PluginRegistryEntry { Name = "cli", Kind = CliAgentPluginProvider.PluginKind, EndpointOrCommand = "agy", ConfigJson = "{}" },
            Asterly.Api.Data.ApprovalPolicy.None).Single();

        var function = Assert.IsAssignableFrom<Microsoft.Extensions.AI.AIFunction>(tool);
        var required = function.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["promptOrArgs"], required);
    }

    [Fact]
    public void BuildArguments_Claude_StillPassesWholeTextAsPrompt()
    {
        var args = CliAgentPluginProvider.BuildArguments("claude", "do a thing");

        Assert.Equal(new[] { "-p", "do a thing" }, args);
    }
}
