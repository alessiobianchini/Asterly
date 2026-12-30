namespace Asterly.Desktop;

/// <summary>
/// Issue #1041: whether an Asterly Setup is replacing the executable right now. A silent install that starts after a
/// deployment tool killed the app used to be raced by the keeper: the tick that found the run vanished started the old
/// build again, Setup found <c>{app}\Asterly.exe</c> locked and exited 5. The installer publishes the mutexes named
/// <see cref="Program.SetupMutexName"/> and <see cref="Program.GlobalSetupMutexName"/> (the <c>SetupMutex</c> entry in
/// <c>installer/Asterly.iss</c>, pinned by a test), so the keeper skips a turn during an install; the next tick
/// re-reads the same evidence from disk, and nothing is written to the attempt log while Setup holds the folder.
/// </summary>
/// <remarks>
/// The question asked here is <em>existence</em>, not ownership: Setup creates the mutex to publish its presence and
/// never owns it, so waiting for a signal from it would answer "not installing" during every real install. A mutex is
/// destroyed when its last handle closes, so an installer that crashes or is killed cannot leave the app unwatched -
/// there is no state here that can go stale.
/// <para>
/// Access denied means the name exists under another account, which is the enterprise case this issue is about: a
/// deployment tool running Setup as SYSTEM. That answers "running". A name that does not exist, and any other failure
/// to ask, answers "not running", because switching automatic restarts off wherever the probe cannot run is the worse
/// failure - the keeper would quietly stop restarting in production and no test would notice.
/// </para>
/// </remarks>
internal static class SetupGuard
{
    /// <summary>The names an installer may publish itself under, one per namespace it can land in.</summary>
    internal static readonly string[] MutexNames = [Program.SetupMutexName, Program.GlobalSetupMutexName];

    /// <summary>True while a Setup process publishes its mutex, in this session or machine-wide.</summary>
    public static bool IsRunning()
    {
        foreach (var name in MutexNames)
        {
            if (NameIsTaken(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="name"/> is published by a live process. Separated from <see cref="IsRunning"/> and
    /// internal so the test can exercise this exact code with a unique name, instead of colliding with an install that
    /// happens to be running on the machine running the tests.
    /// </summary>
    internal static bool NameIsTaken(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var published))
            {
                return false; // No such name: nobody is installing.
            }

            published.Dispose(); // Existence was the proof. Holding the handle would itself publish the name.
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // The name exists under another account: an install we must not race.
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // A malformed or too-long name. Nothing was proved, so nothing is skipped, and nothing is logged: this
            // probe also runs from a test host, and #234 rules that a unit run must never append to the machine's
            // own desktop.log.
            return false;
        }
    }
}
