using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

// Issue 559: per-room heartbeat/watchdog switches that override appsettings without a restart.
public class RoomAutomationEndpointsTests
{
    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings)
        => FactoryOn(NewDatabasePath(), settings);

    /// <summary>
    /// A factory bound to an existing database file. appsettings is not part of that file, so two factories over the
    /// same database with different "Automation:Rooms" values are the same install before and after an admin edits the
    /// configuration (issue 1015).
    /// </summary>
    private static WebApplicationFactory<Program> FactoryOn(string dbPath, params (string Key, string Value)[] settings)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            // The busy timeout matters only for the concurrent-PUT test below, and is harmless for the rest: a
            // serialized request never waits on the write lock (issue 1017).
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath};Default Timeout=30");
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

    private static string NewDatabasePath() => Path.Combine(Path.GetTempPath(), $"asterly-automation-{Guid.NewGuid():N}.db");

    private static async Task<(Guid Id, string Name)> SeedRoomAsync(WebApplicationFactory<Program> factory, string name, bool isDirect = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = new ChatRoom { Id = Guid.NewGuid(), Name = name, IsDirect = isDirect, AllowedFoldersJson = "[]" };
        db.ChatRooms.Add(room);
        await db.SaveChangesAsync();
        return (room.Id, room.Name);
    }

    private static async Task<RoomAutomationView> PutAsync(HttpClient client, Guid roomId, object body)
    {
        var response = await client.PutAsJsonAsync($"/api/rooms/{roomId}/automation", body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RoomAutomationView>())!;
    }

    [Fact]
    public async Task GetReportsTheConfiguredValuesWhenTheRoomWasNeverChanged()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var view = await client.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation");

        Assert.Equal(new RoomAutomationView(true, 30, true, 10), view);
    }

    [Fact]
    public async Task GetReportsBothJobsOffForARoomAppsettingsNeverListed()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "some-other-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "unlisted-room");

        var view = await client.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation");

        Assert.Equal(new RoomAutomationView(false, 0, false, 0), view);
    }

    [Fact]
    public async Task TurningOneJobOffLeavesTheOtherFollowingAppsettings()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var view = await PutAsync(client, id, new { heartbeatEnabled = false });

        Assert.False(view.HeartbeatEnabled);
        Assert.True(view.WatchdogEnabled);
        Assert.Equal(10, view.StallMinutes);

        // And it survives a re-read, which is the "no restart" part of the story.
        Assert.Equal(view, await client.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));
    }

    [Fact]
    public async Task TurningAJobOnInARoomAppsettingsNeverListedStartsOnlyThatJob()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "some-other-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "unlisted-room");

        var view = await PutAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 15 });

        Assert.Equal(new RoomAutomationView(true, 15, false, 0), view);
    }

    [Fact]
    public async Task AListedRoomKeepsTheDefaultWatchdogWhenTheHeartbeatIsAdded()
    {
        // RoomAutomation.Read defaults StallMinutes to 10 (RoomAutomation.cs:46), so a room named in appsettings is
        // already watched; turning the heartbeat on must not silently switch that off.
        using var factory = Factory(("Automation:Rooms:0:Name", "watched-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "watched-room");

        var view = await PutAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 15 });

        Assert.Equal(new RoomAutomationView(true, 15, true, 10), view);
    }

    [Fact]
    public async Task SavingExactlyTheConfiguredValuesStoresNoOverride()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        await PutAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 30 });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Empty(await db.AppSettings.Where(s => s.Key.StartsWith("automation_override:")).ToListAsync());

        // A later edit of appsettings would therefore still reach this room; that is why no row is written.
        // StallMinutes defaults to 10 for any room named in appsettings (RoomAutomation.cs:46), so the watchdog is on.
        Assert.Equal(new RoomAutomationView(true, 30, true, 10),
            await client.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));
    }

    // 0 is not rejected: it is what a switched-off job reports, so it means "no interval chosen" (issue 575).
    [Theory]
    [InlineData(-1)]
    [InlineData(1441)]
    public async Task AnIntervalOutsideTheAllowedRangeIsRejected(int minutes)
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var response = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { heartbeatEnabled = true, heartbeatMinutes = minutes });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("between", (await response.Content.ReadAsStringAsync())!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUnknownRoomIsNotFoundAndADirectChatHasNoAutomation()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (directId, _) = await SeedRoomAsync(factory, "dm-room", isDirect: true);

        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PutAsJsonAsync($"/api/rooms/{Guid.NewGuid()}/automation", new { heartbeatEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/rooms/{Guid.NewGuid()}/automation")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync($"/api/rooms/{directId}/automation", new { heartbeatEnabled = false })).StatusCode);
    }

    // The UI sends the whole effective state on every save (RoomsSettingsTab.tsx), so a job that is off arrives as
    // "enabled: false" plus its effective interval, which is 0. Those zeroes are ignored by design and must not 400.
    [Fact]
    public async Task TheFullStateTheUiSendsForARoomAppsettingsNeverListedIsAccepted()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "some-other-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "unlisted-room");

        // Exactly what GET returned (all zeros) with the heartbeat switch ticked on; the interval is the default.
        var response = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new
        {
            heartbeatEnabled = true,
            heartbeatMinutes = 15,
            watchdogEnabled = false,
            stallMinutes = 0,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new RoomAutomationView(true, 15, false, 0), await response.Content.ReadFromJsonAsync<RoomAutomationView>());
    }

    [Fact]
    public async Task TurningAJobOnWithoutAnIntervalUsesTheDefaultInsteadOfDoingNothing()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "some-other-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "unlisted-room");

        var response = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new
        {
            heartbeatEnabled = true,
            heartbeatMinutes = 0,
            watchdogEnabled = false,
            stallMinutes = 0,
        });

        // A switch that reads "on" has to mean on; an inherited 0 interval would otherwise announce itself and never fire.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RoomAutomationOverride.DefaultHeartbeatMinutes,
            (await response.Content.ReadFromJsonAsync<RoomAutomationView>()!)!.HeartbeatMinutes);
    }

    [Fact]
    public async Task ChangingTheAutomationWritesAnAuditEntry()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        // 0 is not a valid interval (MinIntervalMinutes is 1); "off" is expressed by the switch alone.
        var view = await PutAsync(client, id, new { heartbeatEnabled = false });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Assert.Single(await db.AuditEntries.Where(a => a.Action == "room.automation_changed").ToListAsync());
        Assert.Equal(id, entry.ChatRoomId);
        // The room is still watched, so this is neither "enabled" nor "disabled" but a change.
        Assert.Equal("updated", entry.Outcome);
        Assert.Contains("Heartbeat off", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("watchdog on after 10 min idle", entry.Detail, StringComparison.Ordinal);
        Assert.False(view.HeartbeatEnabled);

        // Turning everything off is what the "disabled" outcome means.
        Assert.Equal(new RoomAutomationView(false, 0, false, 0),
            await PutAsync(client, id, new { watchdogEnabled = false }));
        Assert.Equal("disabled", (await db.AuditEntries.Where(a => a.Action == "room.automation_changed")
            .OrderByDescending(a => a.CreatedAt).FirstAsync()).Outcome);
    }

    // Issue 577: the PUT is a read-merge-write, so it has to know which state the client was editing. Without a
    // precondition the later save silently discards whatever the earlier one changed.
    private static async Task<string> VersionAsync(HttpClient client, Guid roomId) =>
        await ETagAsync(await client.GetAsync($"/api/rooms/{roomId}/automation"));

    private static async Task<string> ETagAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private static async Task<HttpResponseMessage> SaveAsync(
        HttpClient client, Guid roomId, object body, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Put, $"/api/rooms/{roomId}/automation") { Content = JsonContent.Create(body) };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task TwoTabsSavingDifferentFields_TheLoserIsRefusedInsteadOfOverwriting()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var tabA = factory.CreateAuthenticatedClient();
        using var tabB = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        // Both tabs open the editor and read the same state. The UI posts the whole effective state on every save,
        // so A's request carries its own (by then stale) copy of the field B is about to change.
        var seenByA = await VersionAsync(tabA, id);
        var seenByB = await VersionAsync(tabB, id);

        // Tab B turns the watchdog off.
        var savedByB = await SaveAsync(tabB, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 30, watchdogEnabled = false, stallMinutes = 10,
        }, seenByB);
        var writtenByB = await ETagAsync(savedByB);
        Assert.NotEqual(seenByA, writtenByB);

        // Tab A then saves its own change, still holding the state it read before B wrote.
        var conflict = await SaveAsync(tabA, id, new
        {
            heartbeatEnabled = false, heartbeatMinutes = 30, watchdogEnabled = true, stallMinutes = 10,
        }, seenByA);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("another", (await conflict.Content.ReadAsStringAsync())!, StringComparison.OrdinalIgnoreCase);

        // Nothing of B's save is lost: the refused write changed no state and logged no audit entry.
        Assert.Equal(new RoomAutomationView(true, 30, false, 0), await tabA.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Single(await db.AuditEntries.Where(a => a.Action == "room.automation_changed").ToListAsync());

        // A reload lets A finish its edit: both changes are then in effect.
        var retried = await SaveAsync(tabA, id, new
        {
            heartbeatEnabled = false, heartbeatMinutes = 0, watchdogEnabled = false, stallMinutes = 10,
        }, await VersionAsync(tabA, id));
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(new RoomAutomationView(false, 0, false, 0), await retried.Content.ReadFromJsonAsync<RoomAutomationView>());
        Assert.Equal(2, await db.AuditEntries.Where(a => a.Action == "room.automation_changed").CountAsync());
    }

    [Fact]
    public async Task SavingTheSameStateTwiceIsNotAConflictAndReportsNoSecondTransition()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");
        var version = await VersionAsync(client, id);

        var body = new { heartbeatEnabled = true, heartbeatMinutes = 15, watchdogEnabled = true, stallMinutes = 10 };
        var first = await SaveAsync(client, id, body, version);
        var second = await SaveAsync(client, id, body, await ETagAsync(first));

        // A client that only ever saves what it just read must not be told it conflicted with itself, and the tag it
        // ends up with is the one a fresh GET reports.
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(await VersionAsync(client, id), second.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task AClientThatNeverReadTheStateStillWrites()
    {
        // A script or an older client sends no If-Match: the write is unconditional rather than refused, so the
        // precondition cannot break a caller that has no tag to offer.
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var response = await SaveAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 20 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // StallMinutes is 10 for any room named in appsettings (see AListedRoomKeepsTheDefaultWatchdog...), so only
        // the heartbeat is a change here.
        Assert.Equal(new RoomAutomationView(true, 20, true, 10), await response.Content.ReadFromJsonAsync<RoomAutomationView>());
    }

    [Fact]
    public async Task SavingBackToTheConfiguredStateDeletesTheRowAndStillAgreesOnItsVersion()
    {
        // A save that lands exactly on appsettings drops the override row so the room follows the file again (issue
        // 559). The precondition has to keep working across that deletion: the tag the save answers with must be the
        // one a later read computes, or the very next save would be refused out of nowhere.
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        // First a real override, so there is a row to delete.
        var overridden = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 5, watchdogEnabled = true, stallMinutes = 10,
        }, await VersionAsync(client, id));
        var tagWithRow = await ETagAsync(overridden);

        // Back to exactly the configured state: the row goes away.
        var deleted = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 30, watchdogEnabled = true, stallMinutes = 10,
        }, tagWithRow);

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(await VersionAsync(client, id), deleted.Headers.ETag!.Tag);

        // The next save, starting from the tag of the now-absent row, is accepted rather than refused.
        var following = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 45, watchdogEnabled = true, stallMinutes = 10,
        }, deleted.Headers.ETag!.Tag);

        Assert.Equal(HttpStatusCode.OK, following.StatusCode);
        Assert.Equal(new RoomAutomationView(true, 45, true, 10), await following.Content.ReadFromJsonAsync<RoomAutomationView>());
    }

    [Fact]
    public async Task AListedRoomFollowsAppsettingsWithoutEverHavingABaselineConflict()
    {
        // A room the file already configures has no override row on its first GET. Saving from that read must work:
        // the tag of "no row" is a real tag, not a missing precondition.
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var response = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 12, watchdogEnabled = false, stallMinutes = 10,
        }, await VersionAsync(client, id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new RoomAutomationView(true, 12, false, 0), await response.Content.ReadFromJsonAsync<RoomAutomationView>());
    }

    [Fact]
    public async Task ChangingAValueMovesTheVersion()
    {
        // The whole precondition rests on this: different state, different tag. Asserted with two saves that differ
        // from each other rather than one save compared to the baseline, so no value can accidentally equal what
        // appsettings already configures for this room.
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");

        var first = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 21, watchdogEnabled = true, stallMinutes = 10,
        }, await VersionAsync(client, id));
        var second = await SaveAsync(client, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 27, watchdogEnabled = true, stallMinutes = 10,
        }, await ETagAsync(first));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.NotEqual((await ETagAsync(first))!, (await ETagAsync(second))!);
        // The tag the last save answered with is the one a fresh read computes.
        Assert.Equal(await ETagAsync(second), await VersionAsync(client, id));
    }

    [Fact]
    public async Task APreconditionThatNamesNoTagIsRefusedRatherThanAppliedToEverything()
    {
        // "If-Match: \"\"" carries a header, so the caller asked to be guarded, but it names no state. Treated as
        // unconditional it would overwrite a privileged setting with no precondition at all (issue 1017 review, F3).
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");
        await SaveAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 20 });

        var response = await SaveAsync(client, id, new { heartbeatEnabled = false }, "\"\"");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(new RoomAutomationView(true, 20, true, 10),
            await client.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));
    }

    [Fact]
    public async Task AWildcardPreconditionWritesWhateverIsStored()
    {
        // If-Match: * means "write regardless of the current state". It can never detect a lost write, so the
        // behaviour is pinned here instead of falling out of the order the merge happens to run in.
        using var factory = Factory(("Automation:Rooms:0:Name", "automation-room"));
        using var client = factory.CreateAuthenticatedClient();
        var (id, _) = await SeedRoomAsync(factory, "automation-room");
        await SaveAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 20 });

        var response = await SaveAsync(client, id, new { heartbeatEnabled = true, heartbeatMinutes = 40 }, "*");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new RoomAutomationView(true, 40, true, 10), await response.Content.ReadFromJsonAsync<RoomAutomationView>());
    }

    // Issue 1015: the tag names the state the body describes, and that state is appsettings *plus* the override. A tag
    // computed from the stored row alone lets a tab opened before a config edit write the values it read as an override,
    // which hides the edit permanently. Two factories over one database are the same install before and after the edit.
    [Fact]
    public async Task SavingStateReadBeforeAnAppsettingsEditIsRefusedAndPinsNothing()
    {
        var dbPath = NewDatabasePath();
        using var factoryBefore = FactoryOn(dbPath,
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        var (id, _) = await SeedRoomAsync(factoryBefore, "automation-room");
        using var tab = factoryBefore.CreateAuthenticatedClient();

        // The tab opens and reads: heartbeat every 30, exactly what appsettings says, no override row.
        var readBeforeTheEdit = await VersionAsync(tab, id);
        Assert.Equal(new RoomAutomationView(true, 30, true, 10),
            await tab.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));

        // The admin edits appsettings to 60 and the app restarts; the database, and the tab, are unchanged.
        using var factoryAfter = FactoryOn(dbPath,
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "60"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        using var anotherTab = factoryAfter.CreateAuthenticatedClient();
        Assert.Equal(new RoomAutomationView(true, 60, true, 10),
            await anotherTab.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));

        // The stale tab saves the whole state it read, changing nothing it knows about. After the restart that tab's
        // requests reach the new process, so the save is sent with the pre-restart client while still carrying the tag
        // read before the edit.
        using var restartedTab = factoryAfter.CreateAuthenticatedClient();
        var conflict = await SaveAsync(restartedTab, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 30, watchdogEnabled = true, stallMinutes = 10,
        }, readBeforeTheEdit);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("another", (await conflict.Content.ReadAsStringAsync())!, StringComparison.OrdinalIgnoreCase);

        // Nothing was pinned: the room still follows the edited file, no row was written and no audit entry logged.
        Assert.Equal(new RoomAutomationView(true, 60, true, 10),
            await anotherTab.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation"));
        await using var scope = factoryAfter.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Empty(await db.AppSettings.Where(s => s.Key.StartsWith("automation_override:")).ToListAsync());
        Assert.Empty(await db.AuditEntries.Where(a => a.Action == "room.automation_changed").ToListAsync());
    }

    // Issue 1017: the If-Match check above compares the tag each request recomputes from *its own* read, so two saves
    // whose reads both land before either write accept the same precondition and the second undoes the first with no
    // refusal. The write itself has to be conditioned on the stored value the merge started from.
    [Fact]
    public async Task TwoSavesThatOverlapFromTheSameRead_OnlyOneIsApplied()
    {
        // A file database with its own connection per scope: an in-memory database would serialise the two requests
        // and hide the window the test is about (see GroupChatOrchestratorApprovalRaceTests).
        var dbPath = NewDatabasePath();
        using var factory = FactoryOn(dbPath,
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:StallMinutes", "10"));
        var (id, _) = await SeedRoomAsync(factory, "automation-room");
        using var tabA = factory.CreateAuthenticatedClient();
        using var tabB = factory.CreateAuthenticatedClient();

        // Both tabs edit the same room, so both saves take the update path rather than racing to insert a first row.
        await SaveAsync(tabA, id, new
        {
            heartbeatEnabled = true, heartbeatMinutes = 15, watchdogEnabled = true, stallMinutes = 10,
        }, await VersionAsync(tabA, id));

        var appliedBoth = 0;
        for (var i = 0; i < 25; i++)
        {
            // The state both tabs were shown; each then saves a different interval built on top of it.
            var seenByBoth = await VersionAsync(tabA, id);

            var results = await Task.WhenAll(
                SaveAsync(tabA, id, new
                {
                    heartbeatEnabled = true, heartbeatMinutes = 21, watchdogEnabled = true, stallMinutes = 10,
                }, seenByBoth),
                SaveAsync(tabB, id, new
                {
                    heartbeatEnabled = true, heartbeatMinutes = 27, watchdogEnabled = true, stallMinutes = 10,
                }, seenByBoth));

            appliedBoth += results.Count(r => r.StatusCode == HttpStatusCode.OK) == 2 ? 1 : 0;
            // Refusing both every round would satisfy "not both" without ever applying a save, so the other half of
            // the contract is asserted here: this race always lets exactly one writer through (issue 1017 review).
            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));

            // Whatever the outcome, a refusal has to leave the winner's value in place rather than a mix of the two.
            var state = await tabA.GetFromJsonAsync<RoomAutomationView>($"/api/rooms/{id}/automation");
            Assert.Contains(state!.HeartbeatMinutes, new[] { 21, 27 });

            // Rewind to a value distinct from both, so the next round starts from a fresh tag.
            await SaveAsync(tabA, id, new
            {
                heartbeatEnabled = true, heartbeatMinutes = 15 + i % 3, watchdogEnabled = true, stallMinutes = 10,
            }, await VersionAsync(tabA, id));
        }

        Assert.Equal(0, appliedBoth);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
    }

    [Fact]
    public async Task TheTagOfARoomWithNoOverrideFollowsAppsettings()
    {
        // Same database, same untouched room, two configurations: the precondition cannot be the same tag, or a save
        // that read one of them cannot tell the other apart (issue 1015).
        var dbPath = NewDatabasePath();
        using var factoryBefore = FactoryOn(dbPath,
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"));
        var (id, _) = await SeedRoomAsync(factoryBefore, "automation-room");
        using var before = factoryBefore.CreateAuthenticatedClient();
        using var after = factoryBefore.CreateAuthenticatedClient();

        var tagBefore = await VersionAsync(before, id);

        using var factoryAfter = FactoryOn(dbPath,
            ("Automation:Rooms:0:Name", "automation-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "60"));
        using var reloaded = factoryAfter.CreateAuthenticatedClient();

        Assert.NotEqual(tagBefore, await VersionAsync(reloaded, id));
    }
}
