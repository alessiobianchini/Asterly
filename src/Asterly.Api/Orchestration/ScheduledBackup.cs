using System.Data.Common;
using System.Globalization;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Orchestration;

/// <summary>Settings for scheduled backups ("Backup:Scheduled:*", issue 601).</summary>
public sealed record ScheduledBackupOptions(bool Enabled, TimeSpan Interval, int Keep)
{
    public const int DefaultIntervalHours = 24;
    public const int DefaultKeep = 7;

    /// <summary>
    /// Reads the section. The schedule is off unless it is switched on explicitly, and an interval of 0 turns it off
    /// too (the same "0 = off" rule the other numeric settings use). A keep below one copy would delete every backup
    /// on the first run, so it falls back to the default instead.
    /// </summary>
    public static ScheduledBackupOptions Read(IConfiguration? configuration)
    {
        var section = configuration?.GetSection(SectionName);
        var enabled = section?.GetValue<bool?>(EnabledKey) ?? false;
        // An explicit 0 turns the schedule off; an unparseable or missing value keeps the documented default, which
        // also keeps PeriodicTimer away from a zero due time.
        var hours = section?.GetValue<int?>(IntervalHoursKey) is int h ? h : DefaultIntervalHours;
        var keep = section?.GetValue<int?>(KeepKey) is int k and > 0 ? k : DefaultKeep;

        return new ScheduledBackupOptions(enabled && hours > 0, TimeSpan.FromHours(hours > 0 ? hours : DefaultIntervalHours), keep);
    }

    public const string SectionName = "Backup:Scheduled";
    public const string EnabledKey = "Enabled";
    public const string IntervalHoursKey = "IntervalHours";
    public const string KeepKey = "Keep";
}

/// <summary>
/// The scheduled half of online backups (#114): a <c>VACUUM INTO</c> copy labelled "scheduled", written once per
/// interval. The newest copy's own write time is the schedule, so nothing is added to the database and a machine that
/// was switched off past the interval catches up on start instead of waiting another interval.
/// </summary>
public static class ScheduledBackup
{
    public const string Label = "scheduled";

    /// <summary>Writes the next copy when one is due, or returns null when the schedule is satisfied.</summary>
    public static async Task<string?> RunIfDueAsync(DbConnection conn, ScheduledBackupOptions options, DateTimeOffset now, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return null;
        }

        var newest = NewestCopy(conn.DataSource);
        if (newest is not null && now - LastWriteUtc(newest) < options.Interval)
        {
            return null;
        }

        return await DatabaseMaintenance.BackupAsync(conn, Label, options.Keep, ct);
    }

    /// <summary>The newest scheduled copy, or null when the schedule has never written one.</summary>
    public static string? NewestCopy(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directory = Path.GetFullPath(dataSource) + ".backups";
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var files = Directory.GetFiles(directory, $"*-{Label}-*.db");
        return files.Length == 0 ? null : files.OrderBy(f => LastWriteUtc(f)).Last();
    }

    /// <summary>Status line for the doctor: what the schedule is set to and when it last wrote a copy.</summary>
    public static (string Status, string Message) CheckStatus(ScheduledBackupOptions options, string? dataSource, DateTimeOffset now)
    {
        if (!options.Enabled)
        {
            return ("ok", "Scheduled backups are disabled. Set Backup:Scheduled:Enabled to true to run them automatically.");
        }

        var newest = NewestCopy(dataSource);
        if (newest is null)
        {
            return ("warn", $"Scheduled backups are on every {Format(options.Interval)} but have never written a copy. Check disk space and the database folder permissions.");
        }

        var written = LastWriteUtc(newest);
        var age = now - written;
        var at = written.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        // One missed cycle is a machine that was switched off, not a broken schedule; twice the interval is.
        return age > 2 * options.Interval
            ? ("warn", $"Last scheduled backup {at} UTC ({Format(age)} ago), over twice the {Format(options.Interval)} interval. The app was stopped, or the backup is failing.")
            : ("ok", $"Last scheduled backup {at} UTC ({Format(age)} ago, every {Format(options.Interval)}).");
    }

    private static DateTimeOffset LastWriteUtc(string path) => new(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

    /// <summary>Short human age for the doctor message: "3 h", "2 days".</summary>
    private static string Format(TimeSpan age) => age.TotalHours < 1 ? $"{Math.Max(0, (int)age.TotalMinutes)} min"
        : age.TotalDays < 2 ? $"{(int)age.TotalHours} h"
        : $"{(int)age.TotalDays} days";
}

/// <summary>
/// Applies <c>Backup:Scheduled:Enabled</c> and its interval (default 24 h). The first tick runs at startup, so a
/// machine that was off during the interval backs up immediately; failures are logged and retried on the next tick.
/// </summary>
internal sealed class ScheduledBackupService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<ScheduledBackupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = ScheduledBackupOptions.Read(configuration);
        if (!options.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Interval, timeProvider);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
                var path = await ScheduledBackup.RunIfDueAsync(db.Database.GetDbConnection(), options, timeProvider.GetUtcNow(), stoppingToken);
                if (path is not null)
                {
                    logger.LogInformation("Scheduled backup written to {Path}.", path);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Scheduled backup failed; will retry in {Interval} hours.", options.Interval.TotalHours);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
