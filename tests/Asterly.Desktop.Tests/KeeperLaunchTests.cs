namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #209 part 2 asks for one thing no other test in this project could prove: the keeper is a mode of the same
/// exe, and starting that mode must never take <c>Local\MAFBot.Desktop.SingleInstance</c>. If it did, every launch by
/// the user would open a browser window and quit, and the task could no longer tell a healthy tray from a wedged one.
/// The lock is injected rather than named so these run identically on a machine where Asterly is actually up - the
/// first version of this file asserted on real mutexes and failed here for exactly that reason.
/// </summary>
public sealed class KeeperLaunchTests
{
    /// <summary>Records every name startup asked for and hands out one shared fake lock per name.</summary>
    private sealed class LockRecorder
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        /// <summary>Handles released, including those handed out by a failed acquire; a leak here is a handle leak.</summary>
        public int GuardsReleased { get; private set; }

        public bool AlreadyHeld(string name) => _held.Contains(name);

        /// <summary>Stands in for a lock this test process already holds from another run; records no request.</summary>
        public void PreHold(string name) => _held.Add(name);

        /// <summary>Simulates the other process exiting.</summary>
        public void Release(string name) => _held.Remove(name);

        public bool TryAcquireLock(string name, out IDisposable? guard)
        {
            Requested.Add(name);
            // Mirrors new Mutex(initiallyOwned: true, name, out acquired): a handle always comes back, and the one from
            // a failed acquire has to be closed without releasing whoever already owns the name.
            var owned = _held.Add(name);
            guard = new Releaser(this, name, owned);
            return owned;
        }

        private sealed class Releaser(KeeperLaunchTests.LockRecorder owner, string name, bool owned) : IDisposable
        {
            public void Dispose()
            {
                owner.GuardsReleased++;
                if (owned)
                {
                    owner._held.Remove(name);
                }
            }
        }
    }

    [Fact]
    public void TheWatchModeNeverAsksForTheAppsSingleInstanceLock()
    {
        var locks = new LockRecorder();
        var watched = 0;

        Program.RunDesktop(
            [Program.WatchArgument],
            runTray: () => Assert.Fail("a watcher must not start a second tray"),
            acquire: locks.TryAcquireLock,
            watch: _ => watched++,
            showExistingWindow: () => Assert.Fail("a watcher must not open a browser window"));

        Assert.Equal(1, watched);
        Assert.Equal([Program.WatchdogMutexName, Program.LegacyWatchdogMutexName], locks.Requested);
        Assert.DoesNotContain(Program.SingleInstanceMutexName, locks.Requested);
        Assert.DoesNotContain(Program.LegacySingleInstanceMutexName, locks.Requested);
    }

    [Fact]
    public void TwoWatchersAtOnceLeavetheSecondOneDoingNothing()
    {
        // The overlap guard is what stops a per-minute task from stacking 360 live watchers after a night of sleep.
        var locks = new LockRecorder();
        locks.PreHold(Program.WatchdogMutexName);

        var watched = 0;
        Program.RunDesktop(
            [Program.WatchArgument],
            runTray: () => Assert.Fail("a duplicate watcher must not start a tray"),
            acquire: locks.TryAcquireLock,
            watch: _ => watched++,
            showExistingWindow: () => Assert.Fail("a duplicate watcher must fall through to nothing"));

        Assert.Equal(0, watched);
        Assert.Equal([Program.WatchdogMutexName], locks.Requested);
    }

    [Fact]
    public void TheDuplicateWatcherReleasesNothingItDidNotOwn()
    {
        // If the losing run released the winner's guard, the next minute's task would believe it is the only watcher.
        var locks = new LockRecorder();
        locks.PreHold(Program.WatchdogMutexName);
        Program.RunDesktop([Program.WatchArgument], runTray: () => { }, acquire: locks.TryAcquireLock, watch: _ => { });

        Assert.True(locks.AlreadyHeld(Program.WatchdogMutexName), "the loser released the winner's guard");
        Assert.Equal(1, locks.GuardsReleased);
        locks.Release(Program.WatchdogMutexName);
        Assert.False(locks.AlreadyHeld(Program.WatchdogMutexName), "the winner's guard must free when it ends");
    }

    [Fact]
    public void TheWatchModeReleasesItsGuardWhenItFinishes()
    {
        var locks = new LockRecorder();
        Program.RunDesktop([Program.WatchArgument], runTray: () => { }, acquire: locks.TryAcquireLock, watch: _ => { });

        Assert.False(locks.AlreadyHeld(Program.WatchdogMutexName));
    }

    [Fact]
    public void TheUninstallHookAsksForNoLockAtAll()
    {
        // Reachable without the tray, and it must not contend with a running instance: the uninstaller calls it while
        // the app may still be up.
        var locks = new LockRecorder();
        var unregistered = 0;
        Program.RunDesktop(
            [Program.UnregisterArgument],
            runTray: () => Assert.Fail("unregister must not start a tray"),
            acquire: locks.TryAcquireLock,
            watch: _ => Assert.Fail("unregister must not watch"),
            unregister: () => unregistered++);

        Assert.Equal(1, unregistered);
        Assert.Empty(locks.Requested);
    }

    [Fact]
    public void APlainLaunchStillTakesTheAppLockAndRunsTheTray()
    {
        // The refactor that made the keeper testable must not change the everyday path: one lock, one tray.
        var locks = new LockRecorder();
        var trays = 0;
        Program.RunDesktop([], runTray: () => trays++, acquire: locks.TryAcquireLock);

        Assert.Equal(1, trays);
        Assert.Equal([Program.SingleInstanceMutexName, Program.LegacySingleInstanceMutexName], locks.Requested);
    }

    [Fact]
    public void ASecondPlainLaunchOpensTheWindowOfTheRunAlreadyUp()
    {
        var locks = new LockRecorder();
        locks.PreHold(Program.SingleInstanceMutexName);

        var trays = 0;
        var shown = 0;
        Program.RunDesktop([], runTray: () => trays++, acquire: locks.TryAcquireLock, showExistingWindow: () => shown++);

        Assert.Equal(0, trays);
        Assert.Equal(1, shown);
    }

    [Fact]
    public void ABuildFromBeforeTheRenameStillHoldingItsLockStopsTheNewTrayAndReleasesTheNewName()
    {
        var locks = new LockRecorder();
        locks.PreHold(Program.LegacySingleInstanceMutexName);

        var trays = 0;
        var shown = 0;
        Program.RunDesktop([], runTray: () => trays++, acquire: locks.TryAcquireLock, showExistingWindow: () => shown++);

        Assert.Equal(0, trays);
        Assert.Equal(1, shown);
        Assert.False(locks.AlreadyHeld(Program.SingleInstanceMutexName), "the new name must not stay held when the old copy owns the app");
    }

    [Fact]
    public void AWatcherFromBeforeTheRenameStopsANewWatcher()
    {
        var locks = new LockRecorder();
        locks.PreHold(Program.LegacyWatchdogMutexName);
        var watched = 0;

        Program.RunDesktop(
            [Program.WatchArgument],
            runTray: () => Assert.Fail("a watcher must not start a tray"),
            acquire: locks.TryAcquireLock,
            watch: _ => watched++);

        Assert.Equal(0, watched);
        Assert.False(locks.AlreadyHeld(Program.WatchdogMutexName));
    }

    [Fact]
    public void BothModesAreNotOneMutex()
    {
        // The whole safety argument depends on these two names being different; reusing one would make the watcher
        // look like a second tray, which is the failure this issue exists to avoid.
        Assert.NotEqual(Program.SingleInstanceMutexName, Program.WatchdogMutexName);
        Assert.NotEqual(Program.LegacySingleInstanceMutexName, Program.LegacyWatchdogMutexName);
    }

    [Fact]
    public void TheWatchLoopGetsATokenItCanObserve()
    {
        var cancelledBetweenTicks = false;
        Program.RunDesktop(
            [Program.WatchArgument],
            runTray: () => { },
            acquire: new LockRecorder().TryAcquireLock,
            watch: token => cancelledBetweenTicks = token.CanBeCanceled);

        Assert.True(cancelledBetweenTicks, "the loop got CancellationToken.None, so a dying process cannot stop between ticks");
    }

    [Fact]
    public void AWatchArgumentIsRecognisedWhateverItsCase()
    {
        // schtasks quotes the action itself; a case-sensitive comparison would silently disable the keeper.
        var watched = 0;
        Program.RunDesktop(
            ["--WATCH"],
            runTray: () => Assert.Fail("must not start a tray"),
            acquire: new LockRecorder().TryAcquireLock,
            watch: _ => watched++);
        Assert.Equal(1, watched);
    }

    /// <summary>
    /// Stands in for <c>AppDomain.CurrentDomain.ProcessExit</c>, which no test can raise on demand. Like the real event
    /// it runs every still-bound callback and nothing else, so a keeper that never unsubscribed stays reachable after its
    /// own scope ends - which is precisely the #628 failure this file needs to be able to show.
    /// </summary>
    private sealed class ExitEvent
    {
        private readonly List<Action> _bound = [];

        /// <summary>Callbacks bound so far and never released. A leaked binding is the bug.</summary>
        public int Live => _bound.Count;

        public IDisposable Bind(Action onExit)
        {
            _bound.Add(onExit);
            return new Unbind(this, onExit);
        }

        /// <summary>Everything the bound callbacks threw, i.e. what would land in desktop.log on a real exit.</summary>
        public List<Exception> Raise()
        {
            var thrown = new List<Exception>();
            foreach (var callback in _bound.ToArray())
            {
                try
                {
                    callback();
                }
                catch (Exception ex)
                {
                    thrown.Add(ex);
                }
            }

            return thrown;
        }

        private sealed class Unbind(ExitEvent owner, Action callback) : IDisposable
        {
            public void Dispose() => owner._bound.Remove(callback);
        }
    }

    private static ExitEvent RunKeeperWatching(ExitEvent exit)
    {
        // The keeper's watch loop is injected as a no-op: what is under test is what it leaves bound behind it.
        Program.TryRunKeeperEntry(
            [Program.WatchArgument],
            new LockRecorder().TryAcquireLock,
            watch: _ => { },
            bindExit: exit.Bind);
        return exit;
    }

    [Fact]
    public void TheKeeperReleasesItsProcessExitBindingBeforeItReturns()
    {
        var exit = RunKeeperWatching(new ExitEvent());

        Assert.Equal(0, exit.Live);
    }

    [Fact]
    public void AProcessExitAfterTheKeeperLoggedNothing()
    {
        var exit = RunKeeperWatching(new ExitEvent());

        // The reported symptom: desktop.log gained "Unhandled exception (ObjectDisposedException)" on the exit path,
        // because the source the callback cancels had already been disposed by the keeper's own using.
        Assert.Empty(exit.Raise());
    }

    [Fact]
    public void AnExitWhileTheKeeperIsWatchingCancelsItsWatch()
    {
        // QA finding on #636: the two tests above only prove nothing is left bound afterwards, so a keeper that never
        // bound the exit event at all would pass them while losing the shutdown the handler exists for. This is the
        // case that pins the behaviour itself: the process is asked to stop while the loop is between ticks.
        var exit = new ExitEvent();
        var cancelledWhileLive = false;

        Program.TryRunKeeperEntry(
            [Program.WatchArgument],
            new LockRecorder().TryAcquireLock,
            watch: token =>
            {
                cancelledWhileLive = exit.Raise().Count == 0 && token.IsCancellationRequested;
            },
            bindExit: exit.Bind);

        Assert.True(cancelledWhileLive, "a process exit while the keeper was live did not cancel its watch token");
        Assert.Equal(0, exit.Live);
    }
}
