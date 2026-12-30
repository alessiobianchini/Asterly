namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #1041: the watchdog must be able to see a Setup that is replacing the executable. The installer publishes a
/// mutex to state its presence and never owns it, so the probe has to answer on the name alone. These tests use the
/// real named object with a unique name per run - no scheduled task, no installer, nothing machine-wide to collide
/// with, and nothing left behind: a mutex disappears with the last handle.
/// </summary>
public sealed class SetupGuardTests
{
    [Fact]
    public void AnOwnedNameIsSeenWhileThePublisherLives()
    {
        // The exact case a P/Invoke that waits for ownership gets wrong: the name exists, nobody signals it, and a
        // zero-timeout wait returns "signalled" rather than "somebody owns it".
        var name = UniqueName();
        using var published = new Mutex(initiallyOwned: false, name);

        Assert.True(SetupGuard.NameIsTaken(name));
    }

    [Fact]
    public void TheNameStopsCountingAsSetupWhenItsLastHandleCloses()
    {
        // An installer that crashes or is killed cannot leave Asterly unwatched, because there is no state left behind.
        var name = UniqueName();
        var published = new Mutex(initiallyOwned: false, name);
        published.Dispose();

        Assert.False(SetupGuard.NameIsTaken(name));
    }

    [Fact]
    public void ANameNobodyCreatedMeansNoInstaller()
    {
        Assert.False(SetupGuard.NameIsTaken(UniqueName()));
    }

    [Fact]
    public void TheGuardChecksBothNamespacesOfTheInstallersName()
    {
        // A per-user install and a deployment tool running as SYSTEM do not land in the same namespace, so the probe
        // has to look in both. The list is what IsRunning walks, so pinning it pins the behaviour.
        Assert.Equal([Program.SetupMutexName, Program.GlobalSetupMutexName], SetupGuard.MutexNames);
        Assert.StartsWith(@"Global\", Program.GlobalSetupMutexName, StringComparison.Ordinal);
    }

    /// <summary>Session-local, unique per run: never a name a real Setup could be holding.</summary>
    private static string UniqueName() =>
        @"Local\Asterly.Tests." + Guid.NewGuid().ToString("N");
}
