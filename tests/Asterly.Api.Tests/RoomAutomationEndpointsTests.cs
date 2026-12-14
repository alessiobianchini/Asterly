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
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-automation-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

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
}
