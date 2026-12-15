using System.Net;
using System.Net.Http.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 581: the heartbeat prompt and the watchdog nudge become per-room text, editable from the room settings and
/// stored in the same JSON override row as the switches (no schema change). The app keeps adding the
/// "[heartbeat]"/"[watchdog]" prefixes, and the IDLE:/NEEDS-USER: markers stay required because the idle detection in
/// RoomAutomation.Decide reads them back out of the replies.
/// </summary>
public class RoomAutomationTextTests
{
    private static RoomAutomationRoom Room(
        string prompt = RoomAutomationOptions.DefaultHeartbeatPrompt,
        string? watchdog = null) =>
        new("MAFBot", 30, prompt, 10, 6, 6, watchdog);

    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-automation-text-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

    private static async Task<Guid> SeedRoomAsync(WebApplicationFactory<Program> factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = new ChatRoom { Id = Guid.NewGuid(), Name = name, AllowedFoldersJson = "[]" };
        db.ChatRooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    // The defaults are the only text a room without an override ever sends, so if one loses a marker the idle
    // detection silently stops working for every room.
    [Fact]
    public void TheDefaultTextsCarryTheMarkersTheAutomationReadsBack()
    {
        Assert.Contains(RoomAutomation.IdleMarker, RoomAutomationOptions.DefaultHeartbeatPrompt, StringComparison.Ordinal);
        Assert.Contains(RoomAutomation.IdleMarker, RoomAutomationOptions.DefaultWatchdogMessage, StringComparison.Ordinal);
        Assert.Contains(RoomAutomation.NeedsUserMarker, RoomAutomationOptions.DefaultWatchdogMessage, StringComparison.Ordinal);
        Assert.Contains(RoomAutomation.IdleMinutesPlaceholder, RoomAutomationOptions.DefaultWatchdogMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWatchdogStillReportsHowLongTheRoomHasBeenIdle()
    {
        var message = RoomAutomation.NudgeMessage(Room(), TimeSpan.FromMinutes(45));

        Assert.StartsWith(RoomAutomation.WatchdogPrefix + " ", message, StringComparison.Ordinal);
        Assert.Contains("idle for 45 minutes", message, StringComparison.Ordinal);
        Assert.DoesNotContain(RoomAutomation.IdleMinutesPlaceholder, message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACustomWatchdogMessageWithoutThePlaceholderIsPostedAsItIs()
    {
        var message = RoomAutomation.NudgeMessage(
            Room(watchdog: $"The room is stuck. Reply with '{RoomAutomation.IdleMarker}' if done."),
            TimeSpan.FromMinutes(90));

        Assert.Equal($"{RoomAutomation.WatchdogPrefix} The room is stuck. Reply with 'IDLE:' if done.", message);
    }

    [Fact]
    public void AnOverrideReplacesTheConfiguredText()
    {
        var resolved = RoomAutomationOverride.Resolve(
            Room(prompt: "configured prompt"),
            new RoomAutomationOverride(null, null, null, null, "check the board", null));

        Assert.Equal("check the board", resolved!.HeartbeatPrompt);
        Assert.Equal(RoomAutomationOptions.DefaultWatchdogMessage, resolved.WatchdogMessage);
    }

    [Fact]
    public void AnOverrideCanCarryOnlyTheWatchdogText()
    {
        var resolved = RoomAutomationOverride.Resolve(
            Room(prompt: "configured prompt"),
            new RoomAutomationOverride(null, null, null, null, null, "custom nudge"));

        Assert.Equal("configured prompt", resolved!.HeartbeatPrompt);
        Assert.Equal("custom nudge", resolved.WatchdogMessage);
    }

    // Blank means "no text chosen", the same rule 0 already carries for the intervals.
    [Fact]
    public void ABlankTextIsNotAStoredOverride()
    {
        var stored = RoomAutomationOverride.Normalized(new RoomAutomationOverride(null, null, null, null, "   ", ""));

        Assert.True(stored.IsEmpty);
        Assert.Null(RoomAutomationOverride.FromJson(new RoomAutomationOverride(null, null, null, null, "  \n ", null).ToJson()));
    }

    [Fact]
    public void ATextOverrideRoundTripsThroughItsJson()
    {
        var stored = new RoomAutomationOverride(true, null, null, null, "custom prompt", null);

        Assert.Equal(stored, RoomAutomationOverride.FromJson(stored.ToJson()));
    }

    [Fact]
    public async Task TheApiReportsTheEffectiveTextsAndSavesAChangedOne()
    {
        using var factory = Factory(
            ("Automation:Rooms:0:Name", "text-room"),
            ("Automation:Rooms:0:HeartbeatMinutes", "30"),
            ("Automation:Rooms:0:HeartbeatPrompt", "check the repository and reply IDLE: if nothing"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        var before = await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation");
        Assert.Equal("check the repository and reply IDLE: if nothing", before!.HeartbeatPrompt);
        Assert.Equal(RoomAutomationOptions.DefaultWatchdogMessage, before.WatchdogMessage);

        var saved = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new
        {
            heartbeatEnabled = true,
            heartbeatMinutes = 30,
            heartbeatPrompt = "look at the board and reply IDLE: if clear",
        });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var after = await saved.Content.ReadFromJsonAsync<RoomAutomationStateView>();
        Assert.Equal("look at the board and reply IDLE: if clear", after!.HeartbeatPrompt);
        Assert.Equal(RoomAutomationOptions.DefaultWatchdogMessage, after.WatchdogMessage);
        Assert.Equal(after!.HeartbeatPrompt,
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);
    }

    [Fact]
    public async Task AnEmptyTextRestoresTheDefaultInsteadOfSendingNothing()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        await client.PutAsJsonAsync($"/api/rooms/{id}/automation",
            new { heartbeatPrompt = "custom IDLE: prompt" });
        Assert.Equal("custom IDLE: prompt",
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);

        // What the "use the default" button sends: the field is present and blank, so it clears the stored text.
        var cleared = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { heartbeatPrompt = "" });

        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(RoomAutomationOptions.DefaultHeartbeatPrompt,
            (await cleared.Content.ReadFromJsonAsync<RoomAutomationStateView>())!.HeartbeatPrompt);
    }

    [Fact]
    public async Task ATextFieldOmittedFromTheBodyKeepsWhatIsStored()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");
        await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { heartbeatPrompt = "stored IDLE: prompt" });

        // A save that touches only the interval must not undo the text (the merge the switches already promise).
        await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { heartbeatMinutes = 45 });

        Assert.Equal("stored IDLE: prompt",
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);
    }

    [Theory]
    [InlineData("heartbeatPrompt", "do the repo check")]                  // no IDLE:
    [InlineData("watchdogMessage", "keep going IDLE:")]                   // no NEEDS-USER:
    public async Task ATextDroppingARequiredMarkerIsRefused(string field, string value)
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        var response = await client.PutAsJsonAsync($"/api/rooms/{id}/automation",
            new Dictionary<string, object> { [field] = value });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        // The message names the marker that has to come back, so the user can fix the text instead of guessing.
        Assert.Contains(field == "heartbeatPrompt" ? RoomAutomation.IdleMarker : RoomAutomation.NeedsUserMarker,
            error, StringComparison.Ordinal);
        // And nothing was stored: the room still follows the defaults.
        Assert.Equal(RoomAutomationOptions.DefaultHeartbeatPrompt,
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);
    }

    [Fact]
    public async Task ATextOverTheLimitIsRefusedAndStoresNothing()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        var response = await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new
        {
            heartbeatPrompt = "IDLE: " + new string('x', RoomAutomationOverride.MaxTextLength),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"{RoomAutomationOverride.MaxTextLength}", await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Equal(RoomAutomationOptions.DefaultHeartbeatPrompt,
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);
    }

    [Fact]
    public async Task ChangingOnlyTheTextWritesOneAuditEntryNamingWhatChanged()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { watchdogMessage = "nudge IDLE: NEEDS-USER:" });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Assert.Single(await db.AuditEntries.Where(a => a.Action == "room.automation_changed").ToListAsync());
        Assert.Equal(id, entry.ChatRoomId);
        Assert.Contains("watchdog text", entry.Detail, StringComparison.OrdinalIgnoreCase);
    }

    // Issue 577's precondition must cover the text too: two tabs editing the prompt cannot silently overwrite
    // each other, and a stale save must change nothing.
    [Fact]
    public async Task AStaleTextSaveIsRefusedAndChangesNothing()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "text-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "text-room");

        using var first = await client.GetAsync($"/api/rooms/{id}/automation");
        var tag = first.Headers.ETag!.Tag;
        await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new { heartbeatPrompt = "landed first IDLE:" });

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/rooms/{id}/automation")
        {
            Content = JsonContent.Create(new { heartbeatPrompt = "landed second IDLE:" }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", tag);
        var conflict = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("landed first IDLE:",
            (await client.GetFromJsonAsync<RoomAutomationStateView>($"/api/rooms/{id}/automation"))!.HeartbeatPrompt);
    }

    // The acceptance asks for the applied text "through the real service": TickRoomAsync is the code a tick runs, and
    // it re-reads the stored override on every call (RoomAutomation.cs:259), so this is the no-restart path without
    // any dependence on a timer firing.
    [Fact]
    public async Task ACustomTextIsPostedOnTheNextTickWithoutARestart()
    {
        using var factory = Factory(("Automation:Rooms:0:Name", "tick-room"));
        using var client = factory.CreateAuthenticatedClient();
        var id = await SeedRoomAsync(factory, "tick-room");
        await client.PutAsJsonAsync($"/api/rooms/{id}/automation", new
        {
            heartbeatEnabled = true,
            heartbeatMinutes = 30,
            heartbeatPrompt = "review the inbox and reply IDLE: when empty",
        });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(CancellationToken.None);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = id,
            Role = "assistant",
            SenderName = "BotA",
            Content = "working",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-45),
        });
        await db.SaveChangesAsync();

        var turn = new TaskCompletionSource<(Guid, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddScoped(_ => new AsterlyDbContext(
            new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(connection).Options));
        services.AddSingleton<IGroupChatOrchestrator>(new RecordingOrchestrator(turn));
        var provider = services.BuildServiceProvider();
        var service = new RoomAutomationService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InMemoryRunRegistry(),
            new LlmOutageRegistry(),
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RoomAutomationService>.Instance,
            TimeProvider.System);

        await service.TickRoomAsync(RoomAutomationOverride.OffBase("tick-room"), CancellationToken.None);
        var (tickedRoomId, message) = await turn.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(id, tickedRoomId);
        Assert.Equal($"{RoomAutomation.HeartbeatPrefix} review the inbox and reply IDLE: when empty", message);
        service.Dispose();
        await provider.DisposeAsync();
    }

    private sealed class RecordingOrchestrator(TaskCompletionSource<(Guid, string)> turn) : IGroupChatOrchestrator
    {
        public IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage, CancellationToken ct = default, bool replaceActiveRun = false,
            string senderName = "User")
        {
            turn.TrySetResult((roomId, userMessage));
            return NoEvents();

            static async IAsyncEnumerable<OrchestratorEvent> NoEvents()
            {
                await Task.CompletedTask;
                yield break;
            }
        }

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
