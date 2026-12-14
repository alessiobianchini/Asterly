using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Asterly.Api.Orchestration;

namespace Asterly.Api;

/// <summary>One counter or histogram of the "Asterly" meter, summed since the process started.</summary>
public sealed record MetricRow(string Name, string Kind, double Total, double? Sum, IReadOnlyList<MetricPart> Parts);

/// <summary>The share of a metric for one tag combination (for example outcome=completed).</summary>
public sealed record MetricPart(string Label, double Value);

/// <summary>
/// Accumulates the values the "Asterly" meter reports, in memory, so the Settings dashboard can show run, token, tool
/// and LLM retry counts without an external metrics backend. Counts start at zero when the process starts.
/// </summary>
public sealed class RuntimeMetricsSnapshot : IHostedService, IDisposable
{
    private readonly record struct Key(string Instrument, string Kind, string Tags);

    private readonly record struct Cell(long Count, double Sum);

    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Key, Cell> _cells = new();

    public RuntimeMetricsSnapshot(IMeterFactory meterFactory)
    {
        // #612: match the factory, not just the meter name. Name-only matching sums the measurements of every
        // "Asterly" meter in the process, so a second host (a test running in parallel, or the tray) inflated
        // these counts. IMeterFactory is a DI singleton, so production keeps observing its own meters exactly
        // as before - the same isolation MetricCapture already uses.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AsterlyMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, meterFactory))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var label = string.Join(", ", tags.ToArray().Select(t => $"{t.Key}={t.Value}"));
        var kind = instrument.GetType().IsGenericType && instrument.GetType().GetGenericTypeDefinition() == typeof(Histogram<>)
            ? "histogram"
            : "counter";
        _cells.AddOrUpdate(
            new Key(instrument.Name, kind, label),
            _ => new Cell(1, value),
            (_, cell) => new Cell(cell.Count + 1, cell.Sum + value));
    }

    public IReadOnlyList<MetricRow> Snapshot() =>
        [.. _cells
            .GroupBy(c => (c.Key.Instrument, c.Key.Kind))
            .OrderBy(g => g.Key.Instrument, StringComparer.Ordinal)
            .Select(g =>
            {
                var histogram = g.Key.Kind == "histogram";
                MetricPart Part(KeyValuePair<Key, Cell> c) => new(c.Key.Tags.Length == 0 ? "total" : c.Key.Tags, histogram ? c.Value.Count : c.Value.Sum);
                var parts = g.Where(c => c.Key.Tags.Length > 0).OrderBy(c => c.Key.Tags, StringComparer.Ordinal).Select(Part).ToList();
                return new MetricRow(
                    g.Key.Instrument,
                    g.Key.Kind,
                    histogram ? g.Sum(c => c.Value.Count) : g.Sum(c => c.Value.Sum),
                    histogram ? g.Sum(c => c.Value.Sum) : null,
                    parts);
            })];

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _listener.Dispose();
}
