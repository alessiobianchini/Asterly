namespace MAFBot.Desktop.Tests;

/// <summary>
/// Issue #209 part 2: the scheduled task is the only new persistence this product adds, so its command line is built
/// from fixed pieces only. These tests pin the pure builders and the refusal path - the success path really calls
/// schtasks.exe and is covered by hand, never from a unit test.
/// </summary>
public sealed class WatchdogTaskTests
{
    private const string Exe = @"C:\Users\test\AppData\Local\Programs\Asterly\MAFBot.exe";

    [Fact]
    public void TheTaskNameIsFixedBecauseTheUninstallerHasToAgreeOnIt()
    {
        // The uninstall script deletes this task by name; a renamed constant with an unchanged script silently leaves
        // a task pointing at a deleted exe, which then fails every minute forever.
        Assert.Equal("AsterlyWatchdog", WatchdogTask.TaskName);
        Assert.Contains(WatchdogTask.TaskName, WatchdogTask.BuildUnregisterArguments());
        Assert.Contains(WatchdogTask.TaskName, WatchdogTask.BuildRegisterArguments(Exe));
    }

    [Fact]
    public void TheActionIsTheExecutablePlusALiteralFlagAndNothingElse()
    {
        Assert.Equal($"\"{Exe}\" --watch", WatchdogTask.BuildAction(Exe));
    }

    [Fact]
    public void TheActionCarriesNoConfigurationContent()
    {
        // Acceptance criterion from #209: no path from user input, chat content, settings or the database reaches the
        // task action. The only inputs are the exe path and the literal flag, so assert exactly that.
        var action = WatchdogTask.BuildAction(Exe);

        Assert.False(action.Contains("--dataDir", StringComparison.Ordinal));
        Assert.False(action.Contains("Resilience", StringComparison.Ordinal));
        Assert.Equal(1, action.Split("--watch").Length - 1);
    }

    [Fact]
    public void RegisterArgumentsAreQuotedForSchtasksAndForceOverwrite()
    {
        var arguments = WatchdogTask.BuildRegisterArguments(Exe);

        Assert.Equal("/create", arguments[0]);
        Assert.Equal(WatchdogTask.TaskName, ValueAfter(arguments, "/tn"));
        Assert.Equal(WatchdogTask.BuildAction(Exe), ValueAfter(arguments, "/tr"));
        Assert.Equal("minute", ValueAfter(arguments, "/sc"));
        Assert.Equal(WatchdogTask.IntervalMinutes.ToString(), ValueAfter(arguments, "/mo"));
        // /f is what makes a re-register idempotent instead of failing on the second launch.
        Assert.Contains("/f", arguments);
    }

    [Fact]
    public void UnregisterArgumentsDeleteTheTaskAndDoNotFailOnAMissingOne()
    {
        Assert.Equal(["/delete", "/tn", WatchdogTask.TaskName, "/f"], WatchdogTask.BuildUnregisterArguments());
    }

    [Theory]
    [InlineData(Exe, true)]
    [InlineData(@"C:\Program Files\Asterly\MAFBot.exe", true)]           // spaces are fine, quoting handles them
    [InlineData(@"C:\a""b\MAFBot.exe", false)]                           // would close schtasks' own quote
    [InlineData("C:\\new\rline.exe", false)]                             // a split command line
    [InlineData("C:\\ta\tb.exe", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void OnlyAPathThatCannotBreakOutOfTheQuotingIsAccepted(string path, bool expected)
    {
        Assert.Equal(expected, WatchdogTask.IsSafeExecutablePath(path));
    }

    [Fact]
    public void ANullPathIsRefused()
    {
        Assert.False(WatchdogTask.IsSafeExecutablePath(null));
    }

    // ---- the refusal path is the only one a test may enter: reaching Run() would spawn schtasks.exe -------------

    [Fact]
    public void AQuoteInTheInstallPathIsRefusedBeforeAnythingRuns()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.Register(@"C:\evil""path\MAFBot.exe", lines.Add));

        // "no watchdog" must be a visible outcome, and the log line must not echo the command it refused to build.
        Assert.Single(lines);
        Assert.Contains("not a safe task action", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\evil""path", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingExecutablePathIsRefusedWithoutThrowing()
    {
        var lines = new List<string>();

        var failure = Record.Exception(() => Assert.False(WatchdogTask.Register(null, lines.Add)));

        Assert.Null(failure);
        Assert.Single(lines);
    }

    /// <summary>The argument that follows a switch, so the test states the pair instead of a position.</summary>
    private static string ValueAfter(string[] arguments, string switchName)
    {
        var index = Array.IndexOf(arguments, switchName);
        Assert.True(index >= 0 && index + 1 < arguments.Length, $"{switchName} has no value in: {string.Join(' ', arguments)}");
        return arguments[index + 1];
    }
}
