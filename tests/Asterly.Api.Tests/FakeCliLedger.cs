namespace Asterly.Api.Tests;

/// <summary>
/// Issue 915: <see cref="FakeCli.Delete"/> gives up after its retries and must not throw (#910), so a script
/// directory that survived teardown used to leak with nothing in the run observing the failure. The ledger is
/// the object that failure can be reported to: it lives for the whole <see cref="FakeCliCollection"/>, so it
/// accumulates one entry per give-up, and it surfaces them at collection disposal - the first point where a
/// directory still present is unambiguously a leak rather than a handle a running process still holds.
/// It is instance state on the collection fixture, not a static field: shared mutable state across a run is
/// exactly what #910 removed.
/// </summary>
public sealed class FakeCliLedger : IDisposable
{
    private static readonly TimeSpan SurvivorGrace = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private readonly List<string> _failedDeletes = [];

    /// <summary>Paths whose deletion gave up, in the order they failed.</summary>
    public IReadOnlyList<string> FailedDeletes
    {
        get
        {
            lock (_gate)
            {
                return [.. _failedDeletes];
            }
        }
    }

    internal void RecordFailedDelete(string path)
    {
        lock (_gate)
        {
            _failedDeletes.Add(path);
        }
    }

    /// <summary>
    /// Tries the recorded paths again and returns those still on disk. A test gives up after 250 ms, which on a busy
    /// machine can be less than Windows needs to release the handles of a process that has just exited, so a recorded
    /// failure alone is not yet a leak.
    /// </summary>
    internal IReadOnlyList<string> RemoveSurvivors()
    {
        var deadline = DateTime.UtcNow + SurvivorGrace;
        while (true)
        {
            var survivors = FailedDeletes.Where(path => !IsGone(path)).ToArray();
            if (survivors.Length == 0 || DateTime.UtcNow >= deadline)
            {
                return survivors;
            }

            Thread.Sleep(100);
        }
    }

    private static bool IsGone(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still held: the check below reports it.
        }

        return !Directory.Exists(path);
    }

    /// <summary>
    /// Runs after the last test in the collection. Throwing here is the loud half of #915: an undeleted
    /// directory is reported instead of returning silently.
    /// </summary>
    public void Dispose()
    {
        var leaked = RemoveSurvivors();
        if (leaked.Count > 0)
        {
            throw new InvalidOperationException(
                $"Fake CLI script directories survived teardown ({leaked.Count}): {string.Join(", ", leaked)} (#915).");
        }
    }
}
