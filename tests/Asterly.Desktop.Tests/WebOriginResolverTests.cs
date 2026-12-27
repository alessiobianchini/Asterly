namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #960: a fallback to an ephemeral port moved the whole UI into a different browser storage origin, so
/// everything the app remembers (theme, drafts, the #954/#955 verdicts) read as unset. These tests pin the resolution
/// order - preferred port, then remembered port, then ephemeral - without binding a single real socket: both the probe
/// and the ephemeral pick are injected, which is the same reason #234/#239 made every other desktop sink injectable.
/// </summary>
public sealed class WebOriginResolverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-origin-tests-").FullName;

    void IDisposable.Dispose() => Directory.Delete(_dir, recursive: true);

    // Derived from production rather than hard-coded (#960 review): every case below then exercises the file the host
    // actually writes, so a renamed file cannot keep these green while docs/admin-guide.md goes stale.
    private string PortPath => Path.Combine(_dir, Path.GetFileName(Program.GetRememberedPortFilePath()));

    /// <summary>Same root-walk as ConfigurationDocTests: a doc row that no longer matches the code must fail here.</summary>
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "admin-guide.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("docs/admin-guide.md was not found above the test binaries."), .. parts]);
    }

    private static (int Port, WebOriginResolver.PortChoice Choice) Resolve(
        int? remembered,
        params int[] freePorts) =>
        WebOriginResolver.Resolve(remembered, WebOriginResolver.PreferredPort,
            port => freePorts.Contains(port),
            () => 49152);

    [Fact]
    public void TheFreePreferredPortWinsAndNothingElseIsProbed()
    {
        var probed = new List<int>();

        var (port, choice) = WebOriginResolver.Resolve(
            rememberedPort: 5300,
            preferredPort: WebOriginResolver.PreferredPort,
            isAvailable: p => { probed.Add(p); return p == WebOriginResolver.PreferredPort; },
            pickEphemeralPort: () => throw new InvalidOperationException("must not be reached"));

        Assert.Equal(WebOriginResolver.PreferredPort, port);
        Assert.Equal(WebOriginResolver.PortChoice.Preferred, choice);
        Assert.Equal(new[] { WebOriginResolver.PreferredPort }, probed);
    }

    [Fact]
    public void ARememberedPortIsReusedWhenThePreferredOneIsBusy()
    {
        var (port, choice) = Resolve(remembered: 5300, freePorts: new[] { 5300 });

        Assert.Equal(5300, port);
        Assert.Equal(WebOriginResolver.PortChoice.Remembered, choice);
    }

    [Fact]
    public void TheEphemeralPortIsTheLastResortAndIsNamedInTheLog()
    {
        var (port, choice) = Resolve(remembered: 5300, freePorts: Array.Empty<int>());

        Assert.Equal(49152, port);
        Assert.Equal(WebOriginResolver.PortChoice.Ephemeral, choice);
        Assert.Contains("will look reset", WebOriginResolver.DescribeChoice(port, choice));
    }

    [Fact]
    public void ARememberedPortAlreadyTriedIsNotProbedTwice()
    {
        var probed = new List<int>();

        WebOriginResolver.Resolve(
            rememberedPort: WebOriginResolver.PreferredPort,
            preferredPort: WebOriginResolver.PreferredPort,
            isAvailable: p => { probed.Add(p); return false; },
            pickEphemeralPort: () => 49152);

        Assert.Equal(new[] { WebOriginResolver.PreferredPort }, probed);
    }

    [Fact]
    public void NoRememberedPortSkipsStraightPastTheSecondProbe()
    {
        var probed = new List<int>();

        var (port, choice) = WebOriginResolver.Resolve(
            rememberedPort: null,
            preferredPort: WebOriginResolver.PreferredPort,
            isAvailable: p => { probed.Add(p); return false; },
            pickEphemeralPort: () => 49152);

        Assert.Equal(new[] { WebOriginResolver.PreferredPort }, probed);
        Assert.Equal(49152, port);
        Assert.Equal(WebOriginResolver.PortChoice.Ephemeral, choice);
    }

    [Fact]
    public void TheChosenUrlIsTheLoopbackFormTheCorsEntryAlreadyExpects()
    {
        Assert.Equal("http://127.0.0.1:5288", WebOriginResolver.UrlFor(WebOriginResolver.PreferredPort));
        Assert.Equal(Program.DefaultUrl, WebOriginResolver.UrlFor(WebOriginResolver.PreferredPort));
    }

    [Fact]
    public void APreferredLaunchLogsNothingBecauseNothingMoved()
    {
        Assert.Null(WebOriginResolver.DescribeChoice(
            WebOriginResolver.PreferredPort, WebOriginResolver.PortChoice.Preferred));
    }

    [Fact]
    public void ARememberedLaunchNamesThePortItSettledOn()
    {
        Assert.Contains("5300", WebOriginResolver.DescribeChoice(5300, WebOriginResolver.PortChoice.Remembered));
    }

    [Theory]
    [InlineData("5300", 5300)]
    [InlineData("  5300\r\n", 5300)]
    [InlineData("0", null)]
    [InlineData("65536", null)]
    [InlineData("-1", null)]
    [InlineData("", null)]
    [InlineData("http://127.0.0.1:5300", null)]
    [InlineData("5300abc", null)]
    public void OnlyABarePortNumberIsATRememberedPort(string? text, int? expected)
    {
        Assert.Equal(expected, WebOriginResolver.ParsePort(text));
    }

    [Fact]
    public void APortRoundTripsThroughTheFileItIsStoredIn()
    {
        WebOriginResolver.WriteRememberedPort(PortPath, 5300);

        Assert.Equal(5300, WebOriginResolver.ReadRememberedPort(PortPath));
    }

    [Fact]
    public void TheNewestLaunchIsWhatTheNextOneRemembers()
    {
        WebOriginResolver.WriteRememberedPort(PortPath, 5300);
        WebOriginResolver.WriteRememberedPort(PortPath, 49152);

        Assert.Equal(49152, WebOriginResolver.ReadRememberedPort(PortPath));
    }

    [Fact]
    public void AMissingFileIsNoRememberedPortRatherThanAFailure()
    {
        Assert.Null(WebOriginResolver.ReadRememberedPort(Path.Combine(_dir, "never-written.txt")));
    }

    [Fact]
    public void ACorruptFileIsNoRememberedPortRatherThanAFailure()
    {
        // A half-written file from a machine that lost power mid-launch must not stop the next start (#654 hygiene
        // aside, this is the only file the desktop host writes that a user could ever see as "settings").
        File.WriteAllText(PortPath, "not-a-port");

        Assert.Null(WebOriginResolver.ReadRememberedPort(PortPath));
    }

    [Fact]
    public void AFileThatCannotBeWrittenDoesNotThrowOutOfALaunch()
    {
        // A folder can be read-only or gone; the port preference is a convenience, never a precondition.
        var blocked = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocked, "occupied");

        var exception = Record.Exception(() =>
            WebOriginResolver.WriteRememberedPort(Path.Combine(blocked, "preferred-port.txt"), 5300));

        Assert.Null(exception);
    }

    // Issue #963: the ephemeral path moves the origin, which is exactly when the user must be told in the tray and not
    // only in desktop.log. Remembered must stay quiet, because reusing the remembered port keeps the storage where it
    // was - warning there would announce a move that did not happen. All three balloon parameters are derived from the
    // choice here, so the tray keeps no wording of its own that could drift (#947/#949 precedent).
    [Fact]
    public void AnEphemeralLaunchSaysTheSameThingAsTheLogInFrontOfTheUser()
    {
        var body = WebOriginResolver.BalloonBody("http://127.0.0.1:49152", WebOriginResolver.PortChoice.Ephemeral);
        var log = WebOriginResolver.DescribeChoice(49152, WebOriginResolver.PortChoice.Ephemeral);

        // One shared sentence is the anti-drift pin: both surfaces have to quote it.
        Assert.Contains(WebOriginResolver.OriginMovedNotice, body, StringComparison.Ordinal);
        Assert.Contains(WebOriginResolver.OriginMovedNotice, log, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEphemeralBalloonStillNamesTheAddressItIsServing()
    {
        var body = WebOriginResolver.BalloonBody("http://127.0.0.1:49152", WebOriginResolver.PortChoice.Ephemeral);

        Assert.Contains("http://127.0.0.1:49152", body, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEphemeralWarningSaysHowToGetTheStateBack()
    {
        // #961's lesson inverted: a user told their settings look reset needs the recovery action, not only the loss.
        var body = WebOriginResolver.BalloonBody("http://127.0.0.1:49152", WebOriginResolver.PortChoice.Ephemeral);

        Assert.Contains("restart", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnEphemeralBalloonIsATitledWarningRatherThanAQuietInfo()
    {
        Assert.Equal("Asterly started on a different address",
            WebOriginResolver.BalloonTitle(WebOriginResolver.PortChoice.Ephemeral));
        Assert.True(WebOriginResolver.WarnsThatOriginMoved(WebOriginResolver.PortChoice.Ephemeral));
    }

    [Fact]
    public void APreferredLaunchChangesNothingTheUserSees()
        => AssertQuietLaunch(WebOriginResolver.PortChoice.Preferred);

    [Fact]
    public void ARememberedLaunchChangesNothingTheUserSees()
        => AssertQuietLaunch(WebOriginResolver.PortChoice.Remembered);

    // PortChoice is internal, so a [Theory] cannot take it as a parameter (CS0051); one private helper keeps the
    // two cases from duplicating their assertions.
    private static void AssertQuietLaunch(WebOriginResolver.PortChoice choice)
    {
        var body = WebOriginResolver.BalloonBody("http://127.0.0.1:5288", choice);

        Assert.Equal("Asterly Ready", WebOriginResolver.BalloonTitle(choice));
        Assert.False(WebOriginResolver.WarnsThatOriginMoved(choice));
        Assert.DoesNotContain(WebOriginResolver.OriginMovedNotice, body, StringComparison.Ordinal);
        Assert.Contains("Double-click the tray icon to open.", body, StringComparison.Ordinal);
    }

    // The balloon parameters above are worthless if the tray stops using them - that is the gap #960 review left open
    // (QA finding 2: reordering or reverting the wiring kept all resolver tests green). Critic's F2 on #964 rejected the
    // first version of this pin, which asserted three full call expressions: it failed on behaviour-preserving edits
    // (renaming _portChoice, wrapping an argument) while passing on real breaks (a flipped ToolTipIcon). Asserting the
    // tray holds NO copy of its own catches any hand-rolled wording instead, and the method-name guard keeps the
    // resolver as the single source - refactor-safe in both directions.
    [Fact]
    public void TheTrayKeepsNoBalloonWordingOfItsOwn()
    {
        var source = File.ReadAllText(RepoFile("src", "Asterly.Desktop", "TrayApplicationContext.cs"));

        Assert.DoesNotContain("Asterly Ready", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Running at", source, StringComparison.Ordinal);
        Assert.Contains("WebOriginResolver.BalloonBody(", source, StringComparison.Ordinal);
        Assert.Contains("WebOriginResolver.BalloonTitle(", source, StringComparison.Ordinal);
        // The icon and the toast duration both come from this one call; without the assertion a hand-set
        // ToolTipIcon.Info would show a moved origin as ordinary good news.
        Assert.Contains("WebOriginResolver.WarnsThatOriginMoved(", source, StringComparison.Ordinal);
    }

    // Critic's F1 on #964: #209's auto-restart balloon used to win outright, so the one launch most likely to hit port
    // contention - the crashed instance still holding the port - was the one launch that never said the origin moved.
    // Composing it here makes that case a resolver input rather than an unreachable branch.
    [Fact]
    public void AnOriginThatMovedDuringAnAutomaticRestartStillSaysSo()
    {
        const string restart = "Asterly stopped unexpectedly and was restarted at 14:03. See desktop.log for the reason.";

        var moved = WebOriginResolver.BalloonBody(
            "http://127.0.0.1:49152", WebOriginResolver.PortChoice.Ephemeral, restart);

        Assert.Contains(restart, moved, StringComparison.Ordinal);
        Assert.Contains(WebOriginResolver.OriginMovedTail, moved, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrdinaryAutomaticRestartBalloonIsUnchangedByTheOriginCopy()
    {
        const string restart = "Asterly stopped unexpectedly and was restarted at 14:03. See desktop.log for the reason.";

        Assert.Equal(restart, WebOriginResolver.BalloonBody(
            "http://127.0.0.1:5288", WebOriginResolver.PortChoice.Preferred, restart));
        Assert.Equal(restart, WebOriginResolver.BalloonBody(
            "http://127.0.0.1:5300", WebOriginResolver.PortChoice.Remembered, restart));
    }

    [Fact]
    public void AMovedOriginBalloonFitsOneLineOfToastText()
    {
        // Critic's F3: Windows surfaces NotifyIcon text as a toast, where embedded newlines and long bodies are handled
        // inconsistently, and nobody here has rendered the ephemeral path on a live install. A newline is therefore a
        // bug, and the length bound is what makes "short enough to survive the collapse" an assertion rather than a hope.
        var body = WebOriginResolver.BalloonBody("http://127.0.0.1:49152", WebOriginResolver.PortChoice.Ephemeral);

        Assert.DoesNotContain("\n", body, StringComparison.Ordinal);
        Assert.True(body.Length <= 140, $"balloon body is {body.Length} characters: {body}");
    }

    [Fact]
    public void TheRememberedPortFileIsTheOneDocumentedInTheAdminGuide()
    {
        // The whole file's purpose is to be found by the next launch, and admin-guide.md is where a support engineer is
        // told where it lives. Asserting the name the test itself built (as this case first did) proved nothing, so both
        // halves are pinned here - and the write stays in the temp folder, never %LocalAppData% (#234/#239).
        var fileName = Path.GetFileName(Program.GetRememberedPortFilePath());

        WebOriginResolver.WriteRememberedPort(PortPath, 5300);
        var documentedRow = File.ReadAllLines(RepoFile("docs", "admin-guide.md"))
            .FirstOrDefault(line => line.Contains(fileName, StringComparison.Ordinal));

        Assert.NotNull(documentedRow);
        Assert.Contains("%LocalAppData%\\MAFBot", documentedRow!, StringComparison.Ordinal);
    }
}
