using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>Issue 601: backups on a schedule, reusing the existing <c>VACUUM INTO</c> routine (#114).</summary>
public sealed class ScheduledBackupTests
{
    [Fact]
    public void TheDefaultKeepsScheduledBackupsOff()
    {
        var options = ScheduledBackupOptions.Read(null);

        Assert.False(options.Enabled);
        Assert.Equal(TimeSpan.FromHours(24), options.Interval);
        Assert.Equal(7, options.Keep);
    }

    [Fact]
    public void TheDocumentedKeyNamesBind()
    {
        // Regression (#601): a section-relative GetSection combined with absolute key constants silently read
        // nothing, so "Enabled = true" never switched the schedule on. The other tests pass in that state too.
        var options = ScheduledBackupOptions.Read(Settings(
            ("Backup:Scheduled:Enabled", "true"),
            ("Backup:Scheduled:IntervalHours", "6"),
            ("Backup:Scheduled:Keep", "3")));

        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromHours(6), options.Interval);
        Assert.Equal(3, options.Keep);
    }

    [Fact]
    public void AnIntervalOfZeroTurnsSchedulingOffEvenWhenEnabled()
    {
        var options = ScheduledBackupOptions.Read(Settings(("Backup:Scheduled:Enabled", "true"), ("Backup:Scheduled:IntervalHours", "0")));

        Assert.False(options.Enabled);
    }

    [Theory]
    [InlineData(0)]  // a mistake below one copy must not delete every backup on the next run
    [InlineData(-5)]
    public void AnInvalidKeepFallsBackInsteadOfPruningEverything(int keep)
    {
        var options = ScheduledBackupOptions.Read(Settings(("Backup:Scheduled:Keep", keep.ToString())));

        Assert.Equal(7, options.Keep);
    }

    [Fact]
    public async Task CreatesTheFirstScheduledCopyNextToTheDatabase()
    {
        var (db, conn) = await FileDbAsync();
        await using var _ = db;
        await using var __ = conn;

        var path = await ScheduledBackup.RunIfDueAsync(conn, On(), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.Contains("-scheduled-", Path.GetFileName(path)!, StringComparison.Ordinal);
        Assert.Equal(Path.GetFullPath(conn.DataSource) + ".backups", Path.GetDirectoryName(path));
    }

    [Fact]
    public async Task SkipsWhileTheLastScheduledCopyIsFreshAndRunsAfterTheInterval()
    {
        var (db, conn) = await FileDbAsync();
        await using var _ = db;
        await using var __ = conn;
        var options = ScheduledBackupOptions.Read(Settings(("Backup:Scheduled:Enabled", "true"), ("Backup:Scheduled:IntervalHours", "24")));
        Assert.NotNull(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Null(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow.AddHours(23), CancellationToken.None));
        Assert.NotNull(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow.AddHours(25), CancellationToken.None));
        Assert.Equal(2, Copies(conn).Length);
    }

    [Fact]
    public async Task RunsOnStartWhenTheMachineWasOffPastTheInterval()
    {
        var (db, conn) = await FileDbAsync();
        await using var _ = db;
        await using var __ = conn;
        var first = await ScheduledBackup.RunIfDueAsync(conn, On(), DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(first);
        File.SetLastWriteTimeUtc(first!, DateTime.UtcNow.AddDays(-2).Date);

        var second = await ScheduledBackup.RunIfDueAsync(conn, On(), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task PruningTouchesOnlyScheduledCopies()
    {
        var (db, conn) = await FileDbAsync();
        await using var _ = db;
        await using var __ = conn;
        var manual = await DatabaseMaintenance.BackupAsync(conn, "backup", 10, CancellationToken.None);
        Assert.NotNull(manual);
        var options = ScheduledBackupOptions.Read(Settings(("Backup:Scheduled:Enabled", "true"), ("Backup:Scheduled:Keep", "2")));
        for (var i = 0; i < 4; i++)
        {
            // The clock used for the run must stay past the interval of the copy just written, so age the files.
            foreach (var file in Copies(conn))
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3).Date);
            }

            Assert.NotNull(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow, CancellationToken.None));
        }

        Assert.Equal(2, Copies(conn).Length);
        Assert.True(File.Exists(manual));
        Assert.Single(Copies(conn, "backup"));
    }

    [Fact]
    public async Task AnInMemoryDatabaseWritesNothing()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        Assert.Null(await ScheduledBackup.RunIfDueAsync(conn, On(), DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task DoctorReportsTheScheduleDisabled()
    {
        using var directory = new TempDirectory();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(directory.Path, "mafbot.db")}"));
        using var client = factory.CreateAuthenticatedClient();

        var (status, message) = await ScheduledCheckAsync(client);

        Assert.Equal("ok", status);
        Assert.Contains("disabled", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DoctorReportsTheTimeOfTheLastScheduledCopy()
    {
        using var directory = new TempDirectory();
        // The copy the doctor must find, written before the host starts: the hosted service sees it as fresh and
        // stays out of the way, so the assertion cannot race the first tick.
        var written = DateTime.UtcNow.AddMinutes(-90);
        var copy = Path.Combine(Path.GetFullPath(Path.Combine(directory.Path, "mafbot.db")) + ".backups",
            $"mafbot-scheduled-{written:yyyyMMdd-HHmmss-fff}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "x");
        File.SetLastWriteTimeUtc(copy, written);

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(directory.Path, "mafbot.db")}");
            builder.UseSetting("Backup:Scheduled:Enabled", "true");
        });
        using var client = factory.CreateAuthenticatedClient();

        var (status, message) = await ScheduledCheckAsync(client);

        Assert.Equal("ok", status);
        Assert.Contains(written.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), message, StringComparison.Ordinal);
    }

    private static async Task<(string Status, string Message)> ScheduledCheckAsync(HttpClient client)
    {
        var report = await client.GetFromJsonAsync<JsonElement>("/api/system/doctor");
        var check = Assert.Single(report.GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("id").GetString() == "backup:scheduled");
        return (check.GetProperty("status").GetString()!, check.GetProperty("message").GetString()!);
    }

    [Fact]
    public void OneMissedIntervalStaysOkAndTwiceWarns()
    {
        using var directory = new TempDirectory();
        var database = Path.Combine(directory.Path, "mafbot.db");
        var options = new ScheduledBackupOptions(true, TimeSpan.FromHours(24), ScheduledBackupOptions.DefaultKeep);
        var now = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero);

        // Nothing written yet: the schedule cannot have run, which is a warning, not a silent ok.
        Assert.Equal("warn", ScheduledBackup.CheckStatus(options, database, now).Status);

        var copies = database + ".backups";
        Directory.CreateDirectory(copies);
        var copy = Path.Combine(copies, "mafbot-scheduled-20260119-120000-000.db");
        File.WriteAllText(copy, "x");
        File.SetLastWriteTimeUtc(copy, now.AddDays(-1).UtcDateTime);

        // A day old on a 24 h interval: the machine was simply switched off at some point, not a broken schedule.
        var (fresh, freshMessage) = ScheduledBackup.CheckStatus(options, database, now);
        Assert.Equal("ok", fresh);
        Assert.Contains("2026-01-19 12:00", freshMessage, StringComparison.Ordinal);

        File.SetLastWriteTimeUtc(copy, now.AddHours(-50).UtcDateTime);
        Assert.Equal("warn", ScheduledBackup.CheckStatus(options, database, now).Status);
    }

    [Fact]
    public async Task TheHostedServiceWritesOnStartAndSkipsWhileACopyIsFresh()
    {
        var (db, conn) = await FileDbAsync();
        await using var _ = db;
        await using var __ = conn;
        var options = ScheduledBackupOptions.Read(Settings(("Backup:Scheduled:Enabled", "true"), ("Backup:Scheduled:IntervalHours", "24")));

        // The first tick is the service's own; the second proves the schedule is satisfied without another write.
        Assert.NotNull(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Null(await ScheduledBackup.RunIfDueAsync(conn, options, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Single(Copies(conn));
    }

    private static ScheduledBackupOptions On() => new(true, TimeSpan.FromHours(24), ScheduledBackupOptions.DefaultKeep);

    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value, StringComparer.Ordinal)).Build();

    private static string[] Copies(SqliteConnection conn, string label = "scheduled") =>
        Directory.Exists(CopyDirectory(conn)) ? Directory.GetFiles(CopyDirectory(conn), $"*-{label}-*.db") : [];

    private static string CopyDirectory(SqliteConnection conn) => Path.GetFullPath(conn.DataSource) + ".backups";

    private static async Task<(AsterlyDbContext Db, SqliteConnection Conn)> FileDbAsync()
    {
        var directory = Directory.CreateTempSubdirectory("mafbot-scheduled-backup-").FullName;
        var conn = new SqliteConnection($"Data Source={Path.Combine(directory, "mafbot.db")}");
        await conn.OpenAsync();
        var db = new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, conn);
    }

    /// <summary>A temporary database folder, cleaned up after the test.</summary>
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory() => Path = Directory.CreateTempSubdirectory("mafbot-scheduled-doctor-").FullName;

        public string Path { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
