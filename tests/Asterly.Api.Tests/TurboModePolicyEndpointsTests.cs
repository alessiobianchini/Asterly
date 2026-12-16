using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

// Issue 584: an administrator must be able to forbid Turbo Mode from configuration, where no access-token holder
// can reach it. Today `PUT /api/rooms/{id}/turbo-mode` (RoomsEndpoints.cs:83-119) applies the flag unconditionally.
// These tests are the red part of #584 AC1-AC3 and the AC5 "not settable through any path" criterion.
public class TurboModePolicyEndpointsTests
{
    private const string TurboModeAllowedKey = "TurboMode:Allowed";

    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-turbo-policy-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

    private static async Task<ChatRoom> SeedRoomAsync(WebApplicationFactory<Program> factory, string name, bool turboMode)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Name = name,
            AllowedFoldersJson = "[]",
            TurboModeEnabled = turboMode,
        };
        db.ChatRooms.Add(room);
        await db.SaveChangesAsync();
        return room;
    }

    private static async Task<bool> StoredFlagAsync(WebApplicationFactory<Program> factory, Guid roomId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.ChatRooms.AsNoTracking().Where(r => r.Id == roomId).Select(r => r.TurboModeEnabled).FirstAsync();
    }

    private static async Task<int> TurboAuditCountAsync(WebApplicationFactory<Program> factory, Guid roomId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.AuditEntries.CountAsync(a => a.Action == "turbo.mode_changed" && a.ChatRoomId == roomId);
    }

    // AC1: the switch is refused, the stored flag is untouched, and a refusal is not an audit-worthy change.
    [Fact]
    public async Task PuttingTurboOnIsForbiddenWhenThePolicyDisallowsIt()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-forbidden-room", turboMode: false);

        var response = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        // The operator has to be able to find the key without grepping the source (same style as AccessControl.cs:141).
        Assert.Contains(TurboModeAllowedKey, body, StringComparison.Ordinal);
        Assert.False(await StoredFlagAsync(factory, room.Id));
        Assert.Equal(0, await TurboAuditCountAsync(factory, room.Id));
    }

    // Issue 680 AC3: the refusal itself must be visible to the operator, under its own action so it can never be
    // mistaken for a change that happened, and without any value that could carry a secret.
    [Fact]
    public async Task ARefusedEnableWritesItsOwnAuditAction()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-denied-audit-room", turboMode: false);

        var response = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var entry = Assert.Single(await db.AuditEntries.AsNoTracking()
                .Where(a => a.ChatRoomId == room.Id)
                .ToListAsync());
            Assert.Equal("turbo.policy_denied", entry.Action);
            Assert.NotEqual("turbo.mode_changed", entry.Action);
            Assert.Equal("denied", entry.Outcome);
            Assert.Equal("turbo-mode", entry.Target);
            // No secrets: the detail names the key and the fact nothing changed, and holds no configuration value.
            Assert.DoesNotContain("apikey", entry.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Bearer", entry.Detail, StringComparison.Ordinal);
        }

        // And a refusal still changes nothing about the room (#584 AC1 invariant, restated here so the audit change
        // cannot quietly become a write path).
        Assert.False(await StoredFlagAsync(factory, room.Id));
    }

    // A probe against an unknown room must not grow the audit table; the room is resolved before the refusal.
    [Fact]
    public async Task ARefusedEnableForAnUnknownRoomWritesNoAuditRow()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync($"/api/rooms/{Guid.NewGuid()}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Equal(0, await db.AuditEntries.CountAsync(a => a.Action == "turbo.policy_denied"));
    }

    // AC1 again through the read path, because the UI renders GET and must not show a room as Turbo-enabled.
    [Fact]
    public async Task TheRoomListAlsoReportsTurboOffWhenThePolicyDisallowsIt()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-list-room", turboMode: false);

        await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = true });

        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms");
        Assert.NotNull(rooms);
        var listed = Assert.Single(rooms, r => r.GetProperty("id").GetGuid() == room.Id);
        Assert.False(listed.GetProperty("turboModeEnabled").GetBoolean());
    }

    // AC1 boundary: forbidding Turbo must not strand a stale `true` that an operator wants cleared. Turning it
    // off is always allowed, otherwise the policy would itself be a way to lock a room into the forbidden state.
    [Fact]
    public async Task TurningTurboOffIsStillAllowedWhenThePolicyDisallowsIt()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-clear-room", turboMode: true);

        var response = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await StoredFlagAsync(factory, room.Id));
    }

    // AC2: the policy changes at startup, not by rewriting rows. A room that predates it keeps its stored flag so
    // that removing the policy restores the user's own choice; only its effective state and the run are clamped.
    [Fact]
    public async Task ARoomStoredTurboOnBeforeThePolicyReadsAsOffAndKeepsItsRow()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-predating-room", turboMode: true);

        var single = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{room.Id}");

        Assert.False(single.GetProperty("turboModeEnabled").GetBoolean());
        // The read must not silently "fix" the database: that would destroy the user's setting for a temporary policy.
        Assert.True(await StoredFlagAsync(factory, room.Id));
    }

    // AC3: absent key = today's behaviour. Local single-user installs see zero change.
    [Fact]
    public async Task WithTheKeyAbsentTurboIsToggleableExactlyAsToday()
    {
        using var factory = Factory();
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-default-room", turboMode: false);

        var response = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await StoredFlagAsync(factory, room.Id));
        Assert.Equal(1, await TurboAuditCountAsync(factory, room.Id));
    }

    // AC3 again for the explicit "true" case, so the default is not accidentally inverted by a `!= false` read.
    [Fact]
    public async Task WithThePolicyExplicitlyAllowedTurboIsToggleable()
    {
        using var factory = Factory((TurboModeAllowedKey, "true"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-allowed-room", turboMode: false);

        var response = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await StoredFlagAsync(factory, room.Id));
    }

    // AC5: the policy must not be liftable through the settings round-trip. Import is the other write path for this
    // flag (SettingsTransferEndpoints.cs:380-382), so it inherits the same clamp.
    [Fact]
    public async Task SettingsImportCannotGrantTurboToARoomWhenThePolicyDisallowsIt()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();
        var room = await SeedRoomAsync(factory, "policy-import-room", turboMode: false);

        // ExportedRoom (SettingsTransferEndpoints.cs:709-720) matches rooms by name, so the bundle uses that shape,
        // and the import validates schemaVersion 1 plus non-null collections (:512-539).
        var bundle = new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.UtcNow,
            includesSecrets = false,
            endpoints = Array.Empty<object>(),
            plugins = Array.Empty<object>(),
            bots = Array.Empty<object>(),
            rooms = new[]
            {
                new
                {
                    name = "policy-import-room",
                    maxConsecutiveTurns = 8,
                    botNames = Array.Empty<string>(),
                    pluginBindings = Array.Empty<string>(),
                    turboModeEnabled = true,
                },
            },
        };

        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });

        import.EnsureSuccessStatusCode();
        var single = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{room.Id}");
        Assert.False(single.GetProperty("turboModeEnabled").GetBoolean());
    }

    // The policy lives in configuration only. If it were ever writable through the settings API it would be
    // self-revoking, which is the exact hole #584 exists to close.
    [Fact]
    public async Task ThePolicyKeyIsNotWritableThroughTheAppSettingsEndpoint()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync("/api/app-settings", new { turboModeAllowed = true });

        // Unknown/extra fields are ignored by the binding (AppSettingsRequest has only KeepAwakeEnabled), and a body
        // without the known field is a 400 - either way nothing is stored. Asserting the status is the contract:
        // there is no route that accepts this key.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
