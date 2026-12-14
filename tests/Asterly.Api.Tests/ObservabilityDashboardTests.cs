using System.Net;
using System.Text.Json;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class LogTailTests
{
    private const string Sample =
        "[2026-12-06 10:00:00.000 UTC] [Warning] MAFBot.Orchestration: LLM call failed; retry 2/5\n" +
        "[2026-12-06 10:01:00.000 UTC] [Error] Asterly.Plugins: Plugin 'git' crashed Bearer sk-abcdef1234567890abcdef1234567890\n" +
        "System.InvalidOperationException: boom\n   at Foo.Bar()\n" +
        "[2026-12-06 10:02:00.000 UTC] [Warning] Asterly.Requests: slow request\n";

    private static string WriteLog(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mafbot-logtail-{Guid.NewGuid():N}.log");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Parse_KeepsStackTraceLinesWithTheirEntry()
    {
        var entries = LogTail.Parse(Sample).ToList();

        Assert.Equal(3, entries.Count);
        Assert.Equal("Asterly.Plugins", entries[1].Category);
        Assert.Contains("at Foo.Bar()", entries[1].Message);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 10, 1, 0, TimeSpan.Zero), entries[1].Timestamp);
    }

    [Fact]
    public void Read_FiltersByLevelTextAndTime()
    {
        var file = WriteLog(Sample);
        try
        {
            var errors = LogTail.Read([file], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "error" }, null, null, 100);
            Assert.Equal("Asterly.Plugins", Assert.Single(errors).Category);

            var slow = LogTail.Read([file], null, "SLOW", null, 100);
            Assert.Equal("slow request", Assert.Single(slow).Message);

            var recent = LogTail.Read([file], null, null, new DateTimeOffset(2026, 12, 6, 10, 1, 30, TimeSpan.Zero), 100);
            Assert.Equal("slow request", Assert.Single(recent).Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Read_KeepsTheNewestEntriesOldestFirstAndRedactsSecrets()
    {
        var file = WriteLog(Sample);
        try
        {
            var entries = LogTail.Read([file], null, null, null, 2);

            Assert.Equal(["Asterly.Plugins", "Asterly.Requests"], entries.Select(e => e.Category));
            Assert.DoesNotContain("abcdef1234567890", entries[0].Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Read_MissingFile_IsEmpty() =>
        Assert.Empty(LogTail.Read([Path.Combine(Path.GetTempPath(), "does-not-exist.log")], null, null, null, 10));
}

public class RuntimeMetricsSnapshotTests
{
    [Fact]
    public void Snapshot_SumsCountersByTagAndCountsHistograms()
    {
        var meterFactory = new TestMeterFactory();
        using var snapshot = new RuntimeMetricsSnapshot(meterFactory);
        var metrics = new AsterlyMetrics(meterFactory);

        metrics.RunStarted();
        metrics.RunStarted();
        metrics.ToolCall("ok");
        metrics.ToolCall("ok");
        metrics.ToolCall("failed");
        metrics.RunFinished("completed", TimeSpan.FromSeconds(4));

        var rows = snapshot.Snapshot().ToDictionary(r => r.Name);
        Assert.Equal(2, rows["asterly.runs.started"].Total);
        Assert.Equal(3, rows["asterly.tool.calls"].Total);
        Assert.Equal(2, rows["asterly.tool.calls"].Parts.Single(p => p.Label == "status=ok").Value);
        var duration = rows["asterly.run.duration"];
        Assert.Equal("histogram", duration.Kind);
        Assert.Equal(1, duration.Total);
        Assert.Equal(4, duration.Sum);
    }

    private sealed class TestMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) =>
            new(options.Name, options.Version, options.Tags, this);

        public void Dispose()
        {
        }
    }
}

public class ObservabilityEndpointsTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-obs-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public ObservabilityEndpointsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}");
            builder.UseSetting("Support:LogsDirectory", Path.Combine(_root, "logs"));
        });
    }

    private async Task<JsonElement> GetAsync(string url)
    {
        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task Traces_ListRecentApiRequestsButNotTheDashboardItself()
    {
        using (var client = _factory.CreateAuthenticatedClient())
        {
            using var _ = await client.GetAsync("/api/audit");
            using var __ = await client.GetAsync("/api/observability/metrics");
        }

        var traces = await GetAsync("/api/observability/traces");

        var paths = traces.EnumerateArray().Select(t => t.GetProperty("path").GetString()).ToList();
        Assert.Contains("/api/audit", paths);
        Assert.DoesNotContain(paths, p => p!.StartsWith("/api/observability"));
        var audit = traces.EnumerateArray().First(t => t.GetProperty("path").GetString() == "/api/audit");
        Assert.Equal("GET", audit.GetProperty("method").GetString());
        Assert.Equal(200, audit.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task Metrics_ReturnsRowsAndStartTime()
    {
        var result = await GetAsync("/api/observability/metrics");

        Assert.True(result.TryGetProperty("startedAt", out _));
        Assert.Equal(JsonValueKind.Array, result.GetProperty("metrics").ValueKind);
    }

    [Fact]
    public async Task Logs_ReturnsFilteredEntriesFromTheApiLog()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_root, "logs", "api.log"),
            "[2026-12-06 10:00:00.000 UTC] [Warning] A: warn one\n[2026-12-06 10:01:00.000 UTC] [Error] B: bad thing\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "desktop.log"), "[2026-12-06T10:00:00+00:00] ignored\n");

        var result = await GetAsync("/api/observability/logs?level=Error");

        Assert.True(result.GetProperty("available").GetBoolean());
        var entry = Assert.Single(result.GetProperty("entries").EnumerateArray());
        Assert.Equal("bad thing", entry.GetProperty("message").GetString());
        Assert.Equal("Error", entry.GetProperty("level").GetString());
    }

    [Fact]
    public async Task Logs_IncludeTheRotatedFileOldestFirst()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "api.log.1"), "[2026-12-06 09:00:00.000 UTC] [Error] A: old failure\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "api.log"), "[2026-12-06 10:00:00.000 UTC] [Error] B: new failure\n");

        var result = await GetAsync("/api/observability/logs?level=Error&limit=10");

        var messages = result.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToList();
        Assert.Contains("old failure", messages);
        Assert.Contains("new failure", messages);
        Assert.True(messages.IndexOf("old failure") < messages.IndexOf("new failure"));
    }

    [Fact]
    public async Task Logs_WithoutLogFiles_ReportsUnavailable()
    {
        var result = await GetAsync("/api/observability/logs");

        Assert.False(result.GetProperty("available").GetBoolean());
        Assert.Empty(result.GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task InvalidSince_IsABadRequest()
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/observability/logs?since=yesterday-ish");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }
}
