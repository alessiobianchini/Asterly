using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1017: the conditional write is what makes the automation PUT safe when two saves overlap, so its own
/// contract is tested directly, without timing. Each case is the same shape: a save reads some state, another save
/// changes the row before the first one writes, and the first one must notice. A write and a clear are the two
/// directions, and "the row moved" has three forms: changed, removed, created.
/// </summary>
public class RoomAutomationConditionalSaveTests
{
    private static readonly Guid RoomId = Guid.NewGuid();
    private static readonly string Key = RoomAutomationOverride.KeyFor(RoomId);

    /// <summary>A file database, so two contexts over it are two requests rather than one tracked copy.</summary>
    private static async Task<(string Path, DbContextOptions<AsterlyDbContext> Options)> CreateDatabaseAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"asterly-conditional-save-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={path};Default Timeout=30").Options;
        await using var db = new AsterlyDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (path, options);
    }

    /// <summary>What another save did to the row while this request was between its read and its write.</summary>
    private static async Task WriteRowAsync(DbContextOptions<AsterlyDbContext> options, string? json)
    {
        await using var db = new AsterlyDbContext(options);
        var row = await db.AppSettings.FindAsync(Key);
        if (json is null)
        {
            if (row is not null)
            {
                db.AppSettings.Remove(row);
            }
        }
        else if (row is null)
        {
            db.AppSettings.Add(new AppSetting { Key = Key, Value = json });
        }
        else
        {
            row.Value = json;
        }

        await db.SaveChangesAsync();
    }

    private static async Task<string?> ReadRowAsync(DbContextOptions<AsterlyDbContext> options)
    {
        await using var db = new AsterlyDbContext(options);
        return await db.AppSettings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).FirstOrDefaultAsync();
    }

    private static string Json(int heartbeatMinutes) =>
        new RoomAutomationOverride(true, heartbeatMinutes, true, 10).ToJson();

    private static Task<bool> TryWriteAsync(DbContextOptions<AsterlyDbContext> options, string? expected, int heartbeatMinutes = 21)
    {
        using var db = new AsterlyDbContext(options);
        return RoomAutomationOverride.TrySaveAsync(db, RoomId, new RoomAutomationOverride(true, heartbeatMinutes, true, 10), expected, default);
    }

    private static Task<bool> TryClearAsync(DbContextOptions<AsterlyDbContext> options, string? expected)
    {
        using var db = new AsterlyDbContext(options);
        return RoomAutomationOverride.TrySaveAsync(db, RoomId, Empty, expected, default);
    }

    private static readonly RoomAutomationOverride Empty = new(null, null, null, null);

    // --- A write against a row that moved -----------------------------------------------

    [Fact]
    public async Task WritingOverAChangedRowIsRefusedAndKeepsTheWinnersValue()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        await WriteRowAsync(options, Json(30));

        Assert.False(await TryWriteAsync(options, readByThisSave));
        Assert.Equal(Json(30), await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task WritingWhereTheRowWasRemovedIsRefusedAndCreatesNothing()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        await WriteRowAsync(options, null);

        Assert.False(await TryWriteAsync(options, readByThisSave));
        Assert.Null(await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task CreatingWhereARowAppearedInBetweenIsRefusedAndKeepsTheWinnersValue()
    {
        var (path, options) = await CreateDatabaseAsync();

        await WriteRowAsync(options, Json(30));

        // The read found no row, so the guard is the primary key rather than a value comparison.
        Assert.False(await TryWriteAsync(options, null));
        Assert.Equal(Json(30), await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task WritingTheRowItReadIsApplied()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        Assert.True(await TryWriteAsync(options, readByThisSave));
        Assert.Equal(Json(21), await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task CreatingTheFirstRowIsApplied()
    {
        var (path, options) = await CreateDatabaseAsync();

        Assert.True(await TryWriteAsync(options, null));
        Assert.Equal(Json(21), await ReadRowAsync(options));
        Finish(path);
    }

    // --- A clear against a row that moved -----------------------------------------------

    [Fact]
    public async Task ClearingAChangedRowIsRefusedAndKeepsTheWinnersValue()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        await WriteRowAsync(options, Json(30));

        Assert.False(await TryClearAsync(options, readByThisSave));
        Assert.Equal(Json(30), await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task ClearingARowThatWasAlreadyRemovedIsRefusedButItsRetrySucceeds()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        await WriteRowAsync(options, null);

        // The end state is already what this save wanted, yet the precondition it named no longer holds, so the
        // answer is the same refusal as everywhere else in this file. A client that reloads and retries gets
        // through: the next two lines are that retry, and it must not be a dead end.
        Assert.False(await TryClearAsync(options, readByThisSave));
        Assert.True(await TryClearAsync(options, await ReadRowAsync(options)));
        Assert.Null(await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task ClearingWhereARowAppearedInBetweenIsRefusedAndKeepsTheWinnersValue()
    {
        var (path, options) = await CreateDatabaseAsync();

        await WriteRowAsync(options, Json(30));

        // The read found no row, so the clear path has no value to condition the delete on. Returning true here
        // would report a cleared override while this row stays in place (issue 1017 review, point 2).
        Assert.False(await TryClearAsync(options, null));
        Assert.Equal(Json(30), await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task ClearingTheRowItReadIsApplied()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(15));
        var readByThisSave = await ReadRowAsync(options);

        Assert.True(await TryClearAsync(options, readByThisSave));
        Assert.Null(await ReadRowAsync(options));
        Finish(path);
    }

    [Fact]
    public async Task ClearingWithNoRowAnywhereIsApplied()
    {
        var (path, options) = await CreateDatabaseAsync();

        Assert.True(await TryClearAsync(options, null));
        Assert.Null(await ReadRowAsync(options));
        Finish(path);
    }

    // A refused insert must not leave the rejected row in the context, or the caller's next SaveChangesAsync re-runs
    // it, collides with the winner again, and turns this 409 into a 500.
    [Fact]
    public async Task ARefusedInsertLeavesNothingForTheCallerToSave()
    {
        var (path, options) = await CreateDatabaseAsync();
        await WriteRowAsync(options, Json(30));

        await using var db = new AsterlyDbContext(options);
        Assert.False(await RoomAutomationOverride.TrySaveAsync(db, RoomId, new RoomAutomationOverride(true, 21, true, 10), null, default));
        // Detached means out of the change tracker: nothing of the rejected insert is left to re-run.
        Assert.Empty(db.AppSettings.Local);

        // Whatever this request saves next goes through instead of failing on the rejected insert.
        db.AuditEntries.Add(new AuditEntry { Action = "probe", Target = RoomId.ToString() });
        await db.SaveChangesAsync();
        Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.Action == "probe").ToListAsync());
        Finish(path);
    }

    private static void Finish(string path)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}
