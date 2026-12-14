using System.Diagnostics.Metrics;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>
/// Regression for #612. <see cref="RuntimeMetricsSnapshot"/> enables every instrument whose meter is named
/// "Asterly", so while one snapshot is alive, measurements recorded through any other "Asterly" meter in the
/// process - typically the meter of a test host created by a class running in parallel - are summed into this
/// snapshot's cells too. That is what makes the absolute-total assertions of
/// <c>RuntimeMetricsSnapshotTests.Snapshot_SumsCountersByTagAndCountsHistograms</c> pass in isolation and flake
/// in the full suite. A snapshot must only ever see the instruments of the meter factory it belongs to, the way
/// <see cref="MetricCapture"/> already isolates by <c>instrument.Meter.Scope</c>.
/// </summary>
public class RuntimeMetricsSnapshotIsolationTests
{
    [Fact]
    public void Snapshot_IgnoresMeasurementsOfAnotherMeterFactory()
    {
        // The snapshot under test and the metrics it is supposed to observe.
        using var ownFactory = new TestMeterFactory();
        using var snapshot = new RuntimeMetricsSnapshot(ownFactory);
        var ownMetrics = new AsterlyMetrics(ownFactory);

        // A second factory + metrics pair stands in for another live host in the same test run.
        using var otherFactory = new TestMeterFactory();
        var otherMetrics = new AsterlyMetrics(otherFactory);

        ownMetrics.RunStarted();

        otherMetrics.RunStarted();
        otherMetrics.ToolCall("ok");
        otherMetrics.RunFinished("completed", TimeSpan.FromSeconds(7));

        var rows = snapshot.Snapshot().ToDictionary(r => r.Name);

        Assert.Equal(1, rows["asterly.runs.started"].Total);
        Assert.DoesNotContain("asterly.tool.calls", rows.Keys);
        Assert.DoesNotContain("asterly.run.duration", rows.Keys);
    }

    /// <summary>Meter factory whose meters are tagged with itself as their scope, so listeners can tell factories apart.</summary>
    internal sealed class TestMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version, options.Tags, this);

        public void Dispose()
        {
        }
    }
}
