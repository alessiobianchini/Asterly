using MAFBot.Api.Orchestration;

namespace MAFBot.Api.Tests;

/// <summary>
/// A bot may run up to ResearchSubagent.MaxConcurrent helpers at once, and a helper adds its own tokens to the run
/// meter, so Add has more than one writer. Every token must still be counted: a lost increment under-budgets the run,
/// and an unsynchronised Dictionary write can corrupt it or throw mid-run.
/// </summary>
public sealed class RunTokenMeterConcurrencyTests
{
    private const int Calls = 512;

    [Fact]
    public async Task ConcurrentAdds_AccountEveryToken_InTotalAndPerEndpoint()
    {
        var meter = new RunTokenMeter();
        using var release = new ManualResetEventSlim(false);

        var adds = Enumerable.Range(0, Calls).Select(i => Task.Run(() =>
        {
            release.Wait();
            // Alternate endpoints so both dictionary slots are contended, and mix provider/estimated calls.
            meter.Add(i % 2 == 0 ? 1L : null, 4, i % 3 == 0 ? "ep-a" : "ep-b");
        })).ToArray();

        release.Set();
        await Task.WhenAll(adds);

        var expectedEstimate = RunLimits.EstimateTokens(4);
        var expected = Calls / 2 * 1L + (Calls - Calls / 2) * expectedEstimate;

        Assert.Equal(expected, meter.Total);
        Assert.Equal(expected, meter.TotalFor("ep-a") + meter.TotalFor("ep-b"));
        Assert.True(meter.Estimated, "an estimated call was not marked, so the run total looks exact when it is not");
    }
}
