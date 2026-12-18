using System.Net;
using System.Text;
using System.Text.Json;
using Asterly.Api.Bridges;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Asterly.Api.Tests;

public sealed class DatabaseRecoveryTests
{
    [Fact]
    public async Task CorruptDatabase_StartsRecoveryModeAndNamesNewestBackupWithoutRestoring()
    {
        var root = Directory.CreateTempSubdirectory("mafbot-recovery-").FullName;
        var databasePath = Path.Combine(root, "mafbot.db");
        var originalDatabase = Encoding.UTF8.GetBytes("deliberately corrupt sqlite database");
        await File.WriteAllBytesAsync(databasePath, originalDatabase);
        var backupsPath = databasePath + ".backups";
        Directory.CreateDirectory(backupsPath);
        var oldBackup = Path.Combine(backupsPath, "mafbot-backup-20261217-100000-000.db");
        var newestBackup = Path.Combine(backupsPath, "mafbot-backup-20261218-100000-000.db");
        await File.WriteAllTextAsync(oldBackup, "older backup");
        await File.WriteAllTextAsync(newestBackup, "newest backup");
        File.SetLastWriteTimeUtc(oldBackup, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(newestBackup, DateTime.UtcNow);

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={databasePath}"));
        try
        {
            using var client = factory.CreateAuthenticatedClient();
            Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), service => service is ChatBridgeService);
            using var response = await client.GetAsync("/api/system/recovery");
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var detail = document.RootElement.GetProperty("detail").GetString()!;

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(newestBackup, detail, StringComparison.Ordinal);
            Assert.Contains("recovery", detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalDatabase, await File.ReadAllBytesAsync(databasePath));
        }
        finally
        {
            await factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
