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

    private string PortPath => Path.Combine(_dir, "preferred-port.txt");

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

    [Fact]
    public void ARememberedPortFileKeepsTheNameItIsDocumentedBy()
    {
        WebOriginResolver.WriteRememberedPort(PortPath, 5300);

        Assert.Equal("preferred-port.txt", Path.GetFileName(PortPath));
        Assert.True(File.Exists(PortPath));
    }
}
