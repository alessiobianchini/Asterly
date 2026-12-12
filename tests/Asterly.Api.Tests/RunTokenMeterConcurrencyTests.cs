using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>
/// A bot may run up to ResearchSubagent.MaxConcurrent helpers at once, and a helper adds its own tokens to the run
/// meter, so Add has more than one writer. Every token must still be counted: a lost increment under-budgets the run,
/// and an unsynchronised Dictionary write can corrupt it or throw mid-run.
/// </summary>
public sealed class RunTokenMeterConcurrencyTests
{
    // Mirrors ResearchSubagent.MaxConcurrent: the product never has more than 2 writers, so the test stresses exactly
    // that shape instead of hundreds of tasks (which would depend on thread-pool injection and could stall).
    private const int Writers = 2;
    private const int AddsPerWriter = 256;

    [Fact]
    public async Task ConcurrentAdds_AccountEveryToken_InTotalAndPerEndpoint()
    {
        var meter = new RunTokenMeter();
        using var barrier = new Barrier(Writers);

        var adds = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < AddsPerWriter; i++)
            {
                // Release the writers together and keep them in lockstep, so the increments genuinely overlap.
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                var isProviderReported = (i + w) % 2 == 0;
                // Alternate endpoints so both dictionary slots are contended by both writers.
                meter.Add(isProviderReported ? 1L : null, 4, (i + w) % 4 < 2 ? "ep-a" : "ep-b");
            }
        })).ToArray();

        await Task.WhenAll(adds);

        var expectedEstimate = RunLimits.EstimateTokens(4);
        var providerAdds = Writers * AddsPerWriter / 2;
        var expected = providerAdds * 1L + (Writers * AddsPerWriter - providerAdds) * expectedEstimate;

        Assert.Equal(expected, meter.Total);
        Assert.Equal(expected, meter.TotalFor("ep-a") + meter.TotalFor("ep-b"));
        Assert.True(meter.Estimated, "an estimated call was not marked, so the run total looks exact when it is not");
    }
}
