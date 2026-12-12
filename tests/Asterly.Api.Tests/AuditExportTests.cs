using System.Net;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class AuditExportTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-audit-export-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public AuditExportTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private static readonly DateTimeOffset Day1 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private async Task SeedAsync(params AuditEntry[] entries)
    {
        using var client = _factory.CreateAuthenticatedClient(); // boots the host and the schema
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.AuditEntries.RemoveRange(db.AuditEntries);
        db.AuditEntries.AddRange(entries);
        await db.SaveChangesAsync();
    }

    private static AuditEntry Entry(DateTimeOffset at, string action, string? actor, string detail = "", string target = "t") => new()
    {
        Id = Guid.NewGuid(), CreatedAt = at, Action = action, Actor = actor, Target = target, Outcome = "done", Detail = detail,
    };

    [Fact]
    public async Task Csv_ExportsOldestFirstWithHeaderAndAttachmentName()
    {
        await SeedAsync(Entry(Day1.AddDays(1), "tool.call", "bob"), Entry(Day1, "approval.resolved", "alice"));
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/audit/export?format=csv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("attachment", response.Content.Headers.ContentDisposition?.ToString());
        Assert.Contains(".csv", response.Content.Headers.ContentDisposition?.ToString());
        var lines = (await response.Content.ReadAsStringAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("id,createdAt,action,", lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Contains("approval.resolved", lines[1]);
        Assert.Contains("tool.call", lines[2]);
    }

    [Fact]
    public async Task Json_ExportsAnArrayOfEntries()
    {
        await SeedAsync(Entry(Day1, "tool.call", "alice", "x"));
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/audit/export?format=json");

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToList();
        var item = Assert.Single(items);
        Assert.Equal("tool.call", item.GetProperty("action").GetString());
        Assert.Equal("alice", item.GetProperty("actor").GetString());
    }

    [Fact]
    public async Task Filters_ByDateRangeAndActor()
    {
        await SeedAsync(
            Entry(Day1, "a.one", "alice"),
            Entry(Day1.AddDays(1), "a.two", "alice"),
            Entry(Day1.AddDays(1).AddMinutes(1), "a.three", "bob"),
            Entry(Day1.AddDays(5), "a.four", "alice"));
        using var client = _factory.CreateAuthenticatedClient();

        var byRange = await ExportActionsAsync(client, $"from={Day1.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}&to={Day1.AddDays(2):yyyy-MM-ddTHH:mm:ssZ}");
        var byActor = await ExportActionsAsync(client, "actor=alice");
        var both = await ExportActionsAsync(client, $"actor=alice&from={Day1.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}&to={Day1.AddDays(2):yyyy-MM-ddTHH:mm:ssZ}");

        Assert.Equal(["a.two", "a.three"], byRange);
        Assert.Equal(["a.one", "a.two", "a.four"], byActor);
        Assert.Equal(["a.two"], both);
    }

    [Fact]
    public async Task Export_RedactsSecretsAndNeutralizesSpreadsheetFormulas()
    {
        await SeedAsync(Entry(Day1, "tool.call", "alice", detail: "Authorization: Bearer sk-abcdefghijklmnopqrstuvwxyz0123456789", target: "=HYPERLINK(\"http://evil\")"));
        using var client = _factory.CreateAuthenticatedClient();

        var csv = await client.GetStringAsync("/api/audit/export?format=csv");
        var json = await client.GetStringAsync("/api/audit/export?format=json");

        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz0123456789", csv);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz0123456789", json);
        Assert.Contains("'=HYPERLINK", csv);
        Assert.DoesNotContain(",=HYPERLINK", csv);
        Assert.DoesNotContain(",\"=HYPERLINK", csv);
    }

    [Fact]
    public async Task EmptyResult_IsAHeaderOnlyCsvAndAnEmptyJsonArray()
    {
        await SeedAsync();
        using var client = _factory.CreateAuthenticatedClient();

        var csv = (await client.GetStringAsync("/api/audit/export?format=csv")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var json = await client.GetStringAsync("/api/audit/export?format=json");

        Assert.Single(csv);
        Assert.Equal("[]", json.Trim());
    }

    [Theory]
    [InlineData("format=xml")]
    [InlineData("format=csv&from=not-a-date")]
    [InlineData("format=csv&from=2026-12-05T00:00:00Z&to=2026-12-01T00:00:00Z")]
    public async Task InvalidRequests_AreRejected(string query)
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync($"/api/audit/export?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<List<string>> ExportActionsAsync(HttpClient client, string query)
    {
        var json = await client.GetStringAsync($"/api/audit/export?format=json&{query}");
        return JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.GetProperty("action").GetString()!).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
