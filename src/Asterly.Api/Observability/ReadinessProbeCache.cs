namespace Asterly.Api;

/// <summary>The expensive half of the readiness verdict: the three checks that touch disk or network.</summary>
internal sealed record ReadinessVerdict(string Database, string Keyring, string LlmEndpoint)
{
    public bool IsReady => Database == "connected" && Keyring == "ok" && LlmEndpoint == "reachable";
}

/// <summary>
/// Issue #678: <c>GET /api/health/ready</c> ran a SQLite connect check and an outbound HEAD to the
/// configured LLM endpoint on every call, so an unthrottled poller could turn a health check into a
/// denial-of-service against the very endpoint it monitors. The verdict is reused until it is older
/// than <see cref="Ttl"/>, which is the "cache the probe for a few seconds" the audit asked for.
/// </summary>
/// <remarks>
/// One instance per application (registered as a singleton): a static field would let a readiness call
/// in one test or host serve another's verdict, and would hide an endpoint outage behind a cached
/// "ready". Only the derived strings are stored, never a <c>DbContext</c> or an <see cref="HttpClient"/>.
/// A concurrent burst may evaluate more than once (the loser of the gate re-reads the winner's entry);
/// correctness of the verdict does not depend on that, only the probe count does.
/// </remarks>
internal sealed class ReadinessProbeCache : IDisposable
{
    /// <summary>Short enough that an endpoint outage is reported within seconds, long enough to absorb a poll loop.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Entry? _entry;

    public ReadinessProbeCache(TimeProvider timeProvider) => _timeProvider = timeProvider;

    private sealed record Entry(ReadinessVerdict Verdict, DateTimeOffset ExpiresAt);

    public async Task<ReadinessVerdict> GetAsync(
        Func<CancellationToken, Task<ReadinessVerdict>> evaluate,
        CancellationToken cancellationToken)
    {
        if (IsFresh(_entry))
        {
            return _entry!.Verdict;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Another request may have refreshed the entry while this one waited on the gate.
            if (IsFresh(_entry))
            {
                return _entry!.Verdict;
            }

            var verdict = await evaluate(cancellationToken);
            _entry = new Entry(verdict, _timeProvider.GetUtcNow().Add(Ttl));
            return verdict;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh(Entry? entry) => entry is not null && _timeProvider.GetUtcNow() < entry.ExpiresAt;

    public void Dispose() => _gate.Dispose();
}
