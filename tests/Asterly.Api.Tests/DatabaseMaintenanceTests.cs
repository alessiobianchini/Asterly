using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>#114: online backup and audit retention.</summary>
public class DatabaseMaintenanceTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mafbot-maint-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program> _factory = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "mafbot.db");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Backup_WritesConsistentCopyAndKeepsLastBackups()
    {
        using var client = _factory.CreateAuthenticatedClient();

        string? lastPath = null;
        for (var i = 0; i < DatabaseMaintenance.BackupsToKeep + 2; i++)
        {
            var response = await client.PostAsync("/api/system/backup", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            lastPath = body.GetProperty("path").GetString();
            Assert.True(body.GetProperty("sizeBytes").GetInt64() > 0);
        }

        Assert.True(File.Exists(lastPath));
        Assert.Equal(DatabaseMaintenance.BackupsToKeep, Directory.GetFiles(Path.GetDirectoryName(lastPath)!, "mafbot-backup-*.db").Length);

        await using var copy = new SqliteConnection($"Data Source={lastPath};Mode=ReadOnly;Pooling=False");
        await copy.OpenAsync();
        await using var cmd = copy.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'ChatRooms';";
        Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(0, 2)] // 0 keeps everything
    public async Task AuditRetention_DeletesOnlyEntriesOlderThanRetention(int retentionDays, int expectedRemaining)
    {
        _ = _factory.Services; // start the host so the schema exists
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.AuditEntries.RemoveRange(db.AuditEntries);
        db.AuditEntries.Add(new AuditEntry { Action = "tool.call", CreatedAt = now.AddDays(-31) });
        db.AuditEntries.Add(new AuditEntry { Action = "tool.call", CreatedAt = now.AddDays(-1) });
        await db.SaveChangesAsync();

        await DatabaseMaintenance.PurgeAuditAsync(db, retentionDays, now, CancellationToken.None);

        Assert.Equal(expectedRemaining, await db.AuditEntries.CountAsync());
    }
}
