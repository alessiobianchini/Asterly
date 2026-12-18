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
        HttpStatusCode statusCode;
        string body;
        try
        {
            using var client = factory.CreateAuthenticatedClient();
            Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), service => service is ChatBridgeService);
            using var response = await client.GetAsync("/api/system/recovery");
            statusCode = response.StatusCode;
            body = await response.Content.ReadAsStringAsync();

            // Assert the status before releasing the host: an exception from DisposeAsync must not
            // mask the result of the request that this test is about.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, statusCode);

            // Release the host, and with it the SQLite file handle, before the database bytes are read.
            await factory.DisposeAsync();
            SqliteConnection.ClearAllPools();

            using var document = JsonDocument.Parse(body);
            var detail = document.RootElement.GetProperty("detail").GetString()!;

            Assert.Contains(newestBackup, detail, StringComparison.Ordinal);
            Assert.Contains("recovery", detail, StringComparison.OrdinalIgnoreCase);
            // The database was named but not restored: the file still holds the corrupt bytes.
            // Read it with FileShare.ReadWrite so a lingering handle cannot fail the assertion.
            Assert.Equal(originalDatabase, await ReadAllBytesSharedAsync(databasePath));
        }
        finally
        {
            await factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // File.ReadAllBytesAsync opens with FileShare.Read, which throws when SQLite still holds the
    // file; a pooled connection can keep that handle until the pools are cleared.
    private static async Task<byte[]> ReadAllBytesSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
