namespace Asterly.Api.Orchestration;

/// <summary>
/// Settings for restarting Asterly after an unexpected exit ("Resilience:AutoRestart:*"). A zero cap turns automatic
/// restarts off while keeping the shutdown-reason logging, so a crash loop can be stopped without losing the diagnosis.
/// </summary>
public sealed record RestartPolicyOptions(bool Enabled, int MaxRestarts, TimeSpan Window)
{
    public static RestartPolicyOptions Read(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("Resilience:AutoRestart");
        var minutes = section?.GetValue<int?>("WindowMinutes") is int m and > 0 ? m : (int)RestartPolicy.DefaultWindow.TotalMinutes;
        var restarts = section?.GetValue<int?>("MaxRestarts") is int r and >= 0 ? r : RestartPolicy.DefaultMaxRestarts;
        return new RestartPolicyOptions(
            section?.GetValue<bool?>("Enabled") ?? true,
            restarts,
            TimeSpan.FromMinutes(minutes));
    }

    /// <summary>Whether this run should start another one; a deliberate Exit always wins over a crash.</summary>
    public bool ShouldRestart(DateTimeOffset now, IReadOnlyList<DateTimeOffset> recentRestarts, bool deliberateExit) =>
        Enabled && RestartPolicy.ShouldRestart(
            now, recentRestarts, deliberateExit, MaxRestarts, Window);
}

/// <summary>
/// The restart decision as a pure function (issue #209: the process disappeared for 70+ minutes and nothing said so).
/// It holds no state and touches no process: the caller keeps the timestamps of the restarts it already attempted and
/// whether the previous run ended because the user asked for it.
/// </summary>
public static class RestartPolicy
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);
    public const int DefaultMaxRestarts = 3;

    /// <summary>
    /// Restarts are allowed while fewer than <paramref name="maxRestarts"/> of them fall inside the sliding window, so a
    /// crash loop stops spinning but a problem that only shows up every hour keeps getting retried. Timestamps in the
    /// future (a clock change, or another instance writing the same file) are never counted as attempts.
    /// </summary>
    public static bool ShouldRestart(
        DateTimeOffset now,
        IReadOnlyList<DateTimeOffset> recentRestarts,
        bool deliberateExit,
        int maxRestarts = DefaultMaxRestarts,
        TimeSpan? window = null)
    {
        if (deliberateExit || maxRestarts <= 0)
        {
            return false;
        }

        return CountAttemptsInWindow(now, recentRestarts, window ?? DefaultWindow) < maxRestarts;
    }

    /// <summary>Restarts already attempted since <paramref name="now"/> minus <paramref name="window"/>.</summary>
    public static int CountAttemptsInWindow(
        DateTimeOffset now, IReadOnlyList<DateTimeOffset> recentRestarts, TimeSpan window)
    {
        var oldestAccepted = now - window;
        var count = 0;
        foreach (var attempt in recentRestarts)
        {
            if (attempt > oldestAccepted && attempt <= now)
            {
                count++;
            }
        }

        return count;
    }
}
