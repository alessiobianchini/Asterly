using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Asterly.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

/// <summary>Per-device access tokens (issue 1007, decision 0024).</summary>
public sealed class DeviceAccessTokenTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"asterly-devices-{Guid.NewGuid():N}");
    private readonly MutableTimeProvider _clock = new();

    public DeviceAccessTokenTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string DbPath => Path.Combine(_root, "asterly.db");

    private string KeysPath => Path.Combine(_root, "keys");

    private WebApplicationFactory<Program> CreateHost(Action<IServiceCollection>? configure = null, int? chatPermits = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            if (chatPermits is { } permits)
            {
                builder.UseSetting("RateLimiting:ChatPermitsPerMinute", permits.ToString());
            }

            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={DbPath}");
            builder.UseSetting("DataProtection:KeysPath", KeysPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                configure?.Invoke(services);
            });
        });

    private static HttpClient NewClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static HttpRequestMessage Request(HttpMethod method, string url, string? bearer = null, string? cookie = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string url, string? bearer = null, string? cookie = null)
    {
        using var request = Request(HttpMethod.Get, url, bearer, cookie);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private sealed record Created(Guid Id, string Token);

    private static async Task<Created> CreateTokenAsync(
        HttpClient client, string ownerToken, string label, DateTimeOffset? expiresAt = null)
    {
        using var request = Request(HttpMethod.Post, "/api/system/access-tokens", ownerToken, body: new { label, expiresAt });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        return new Created(json.GetProperty("info").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    private static async Task<string> SignInWithTokenAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token })
        };
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    private static async Task<HttpStatusCode> RevokeAsync(HttpClient client, string ownerToken, Guid id)
    {
        using var request = Request(HttpMethod.Delete, $"/api/system/access-tokens/{id}", ownerToken);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task DeviceToken_SignsInAsBearerAndWithASession_AndHasThePrefix()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;

        var device = await CreateTokenAsync(client, owner, "Laptop");

        Assert.StartsWith(DeviceTokenStore.Prefix, device.Token);
        Assert.True(device.Token.Length >= DeviceTokenStore.Prefix.Length + 43, "at least 256 bits of random data");
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        var cookie = await SignInWithTokenAsync(client, device.Token);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", cookie: cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token + "x"));
    }

    [Fact]
    public async Task Revoke_EndsThatDevicesBearerAndSessions_AndLeavesOwnerAndOtherDevicesAlone()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var phone = await CreateTokenAsync(client, owner, "Phone");
        var laptop = await CreateTokenAsync(client, owner, "Laptop");
        var phoneCookie = await SignInWithTokenAsync(client, phone.Token);
        var laptopCookie = await SignInWithTokenAsync(client, laptop.Token);
        var ownerCookie = await SignInWithTokenAsync(client, owner);

        Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, owner, phone.Id));

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: phone.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", cookie: phoneCookie));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: laptop.Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", cookie: laptopCookie));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: owner));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", cookie: ownerCookie));
        // Revoking twice is not an error, and an unknown id is a 404.
        Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, owner, phone.Id));
        Assert.Equal(HttpStatusCode.NotFound, await RevokeAsync(client, owner, Guid.NewGuid()));
    }

    [Fact]
    public async Task Restart_KeepsActiveTokens_AndNeverResurrectsARevokedOne()
    {
        Created kept;
        Created revoked;
        await using (var first = CreateHost())
        {
            using var client = NewClient(first);
            var owner = first.Services.GetRequiredService<AccessGate>().Token;
            kept = await CreateTokenAsync(client, owner, "Kept");
            revoked = await CreateTokenAsync(client, owner, "Revoked");
            Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, owner, revoked.Id));
        }

        await using var second = CreateHost();
        using var again = NewClient(second);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(again, "/api/rooms", bearer: kept.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: revoked.Token));
    }

    [Fact]
    public async Task ExpiredToken_IsRefusedAsBearerAndForItsSessions()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Guest", _clock.GetUtcNow().AddHours(1));
        var cookie = await SignInWithTokenAsync(client, device.Token);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: device.Token));

        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: owner));
    }

    [Fact]
    public async Task DeviceCredential_CannotCreateListRevokeOrRotate_ByBearerOrSession()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var gate = factory.Services.GetRequiredService<AccessGate>();
        var owner = gate.Token;
        var device = await CreateTokenAsync(client, owner, "Stolen");
        var cookie = await SignInWithTokenAsync(client, device.Token);

        foreach (var (bearer, sessionCookie) in new (string?, string?)[] { (device.Token, null), (null, cookie) })
        {
            foreach (var (method, url) in new[]
            {
                (HttpMethod.Get, "/api/system/access-tokens"),
                (HttpMethod.Post, "/api/system/access-tokens"),
                (HttpMethod.Delete, $"/api/system/access-tokens/{device.Id}"),
                (HttpMethod.Post, "/api/system/rotate-token"),
                (HttpMethod.Get, "/API/System/Access-Tokens"),
            })
            {
                using var request = Request(method, url, bearer, sessionCookie, method == HttpMethod.Post ? new { label = "Second" } : null);
                if (sessionCookie is not null)
                {
                    request.Headers.Add("Origin", "http://localhost");
                }

                using var response = await client.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {url} -> {response.StatusCode}");
            }
        }

        // Nothing happened: the owner token is unchanged and the device still works.
        Assert.Equal(owner, gate.Token);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        using var list = Request(HttpMethod.Get, "/api/system/access-tokens", owner);
        using var listed = await client.SendAsync(list);
        Assert.Single((await listed.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("tokens").EnumerateArray());
    }

    [Fact]
    public async Task RotatingTheOwnerToken_RevokesEveryDeviceTokenAndSession_AndItStaysRevokedAfterRestart()
    {
        string owner;
        Created device;
        await using (var factory = CreateHost())
        {
            using var client = NewClient(factory);
            owner = factory.Services.GetRequiredService<AccessGate>().Token;
            device = await CreateTokenAsync(client, owner, "Phone");
            var cookie = await SignInWithTokenAsync(client, device.Token);

            using var rotate = Request(HttpMethod.Post, "/api/system/rotate-token", owner);
            using var rotated = await client.SendAsync(rotate);
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", cookie: cookie));
            owner = factory.Services.GetRequiredService<AccessGate>().Token;
        }

        await using var restarted = CreateHost();
        using var again = NewClient(restarted);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: device.Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(again, "/api/rooms", bearer: owner));
    }

    [Fact]
    public async Task OwnerToken_StillWorks_WhenTheTokenTableCannotBeRead_AndDeviceTokensAreRefused()
    {
        string device;
        await using (var factory = CreateHost())
        {
            using var client = NewClient(factory);
            device = (await CreateTokenAsync(client, factory.Services.GetRequiredService<AccessGate>().Token, "Phone")).Token;
        }

        // The table keeps its name but loses its columns, so reading it fails while the rest of the database works.
        await ExecuteSqlAsync("DROP TABLE \"AccessTokens\"; CREATE TABLE \"AccessTokens\" (\"Id\" TEXT NOT NULL PRIMARY KEY);");

        await using var broken = CreateHost();
        using var again = NewClient(broken);
        var owner = broken.Services.GetRequiredService<AccessGate>().Token;
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(again, "/api/rooms", bearer: owner));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: device));
        // The owner is told, not silently ignored, when the list cannot be read.
        using var list = Request(HttpMethod.Get, "/api/system/access-tokens", owner);
        using var listed = await again.SendAsync(list);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, listed.StatusCode);
    }

    [Fact]
    public async Task Revoke_WhenTheRecordCannotBeSaved_StillDeniesTheTokenAndSaysSo()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");

        await ExecuteSqlAsync("DROP TABLE \"AccessTokens\";");

        using var revoke = Request(HttpMethod.Delete, $"/api/system/access-tokens/{device.Id}", owner);
        using var response = await client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: owner));
    }

    [Fact]
    public async Task DatabaseFile_HoldsTheHashOnly_NeverTheToken()
    {
        string token;
        await using (var factory = CreateHost())
        {
            using var client = NewClient(factory);
            token = (await CreateTokenAsync(client, factory.Services.GetRequiredService<AccessGate>().Token, "Phone")).Token;
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: token));
        }

        SqliteConnection.ClearAllPools();
        var raw = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                     .Where(f => !f.StartsWith(KeysPath, StringComparison.OrdinalIgnoreCase)))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            raw.Append(await reader.ReadToEndAsync());
        }

        var text = raw.ToString();
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(token[DeviceTokenStore.Prefix.Length..], text, StringComparison.Ordinal);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        Assert.Contains(hash, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OldDatabase_UpgradesInPlaceWithoutDataLoss_AndASecondStartIsClean()
    {
        var auditId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={DbPath}").Options;
        await using (var legacy = new AsterlyDbContext(options))
        {
            await legacy.Database.EnsureCreatedAsync();
            legacy.ChatRooms.Add(new ChatRoom { Id = roomId, Name = "old-room" });
            legacy.AuditEntries.Add(new AuditEntry { Id = auditId, Action = "tool.call", Target = "t", Outcome = "done", Detail = "d" });
            legacy.PendingApprovals.Add(new PendingApproval { Id = approvalId, ChatRoomId = roomId, BotName = "b", Title = "Deploy", Status = "Approved" });
            await legacy.SaveChangesAsync();
            // The schema of a 1.17.55 database: no token table and none of the two attribution columns.
            await legacy.Database.ExecuteSqlRawAsync("DROP TABLE \"AccessTokens\";");
            await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"AuditEntries\" DROP COLUMN \"DeviceLabel\";");
            await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE \"PendingApprovals\" DROP COLUMN \"ResolvedByDevice\";");
        }

        SqliteConnection.ClearAllPools();
        for (var start = 0; start < 2; start++)
        {
            await using var factory = CreateHost();
            using var client = NewClient(factory);
            var owner = factory.Services.GetRequiredService<AccessGate>().Token;
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: owner));
            if (start == 0)
            {
                await CreateTokenAsync(client, owner, "Phone");
            }

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var audit = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Id == auditId);
            Assert.Equal("d", audit.Detail);
            Assert.Null(audit.DeviceLabel);
            var approval = await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalId);
            Assert.Equal("Approved", approval.Status);
            Assert.Null(approval.ResolvedByDevice);
            Assert.Equal(1, await db.AccessTokens.CountAsync());
        }
    }

    [Fact]
    public async Task AuditEntries_RecordTheDeviceLabel_AndOwnerEntriesRecordNone()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Marco's phone");

        async Task CreateBotAsync(string name, string bearer)
        {
            using var request = Request(HttpMethod.Post, "/api/bots", bearer, body: new
            {
                name, roleDescription = "r", systemPrompt = "s", approvalPolicy = "Always"
            });
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        await CreateBotAsync("ByDevice", device.Token);
        await CreateBotAsync("ByOwner", owner);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.Action.StartsWith("bot.")).ToListAsync();
        Assert.Equal("Marco's phone", Assert.Single(entries, e => (e.Detail + e.Target).Contains("ByDevice")).DeviceLabel);
        Assert.Null(Assert.Single(entries, e => (e.Detail + e.Target).Contains("ByOwner")).DeviceLabel);

        // The list and the CSV export show it.
        using var listRequest = Request(HttpMethod.Get, "/api/audit?limit=200", device.Token);
        var list = await (await client.SendAsync(listRequest)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Contains(list.EnumerateArray(), e => e.GetProperty("deviceLabel").GetString() == "Marco's phone");
        using var csvRequest = Request(HttpMethod.Get, "/api/audit/export?format=csv", owner);
        var csv = await (await client.SendAsync(csvRequest)).Content.ReadAsStringAsync();
        Assert.StartsWith("id,createdAt,action,", csv);
        Assert.EndsWith(",deviceLabel", csv.Split("\r\n")[0]);
        Assert.Contains("Marco's phone", csv);
    }

    [Fact]
    public async Task ActiveDevice_RefusedByAnOwnerOnlyEndpoint_IsAuditedOnceAMinute_AndDoesNotHideItsLaterRejection()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Stolen");

        for (var i = 0; i < 5; i++)
        {
            using var mint = Request(HttpMethod.Post, "/api/system/access-tokens", device.Token, body: new { label = "Second" });
            using var refused = await client.SendAsync(mint);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var denied = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.Action == "auth.owner_only_denied").ToListAsync());
        Assert.Equal("denied", denied.Outcome);
        Assert.Equal($"device-token:{device.Id}", denied.Target);
        Assert.Equal("Stolen", denied.DeviceLabel);
        Assert.DoesNotContain(device.Token, denied.Detail + denied.Target);

        // The two kinds of refusal are limited separately: revoking the device within the minute must still show it in use.
        await RevokeAsync(client, owner, device.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == "auth.device_token_rejected"));

        // The owner's own calls are not refusals.
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/system/access-tokens", bearer: owner));
        Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == "auth.owner_only_denied"));
    }

    [Fact]
    public async Task CreateAndRevoke_AreAudited_WithoutTheTokenOrItsHash_AndARetryLoopIsRateLimited()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");
        await RevokeAsync(client, owner, device.Id);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.Action.StartsWith("auth.device_token")).ToListAsync();
        Assert.Single(entries, e => e.Action == "auth.device_token_created");
        Assert.Single(entries, e => e.Action == "auth.device_token_revoked");
        var rejected = Assert.Single(entries, e => e.Action == "auth.device_token_rejected");
        Assert.Equal("denied", rejected.Outcome);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(device.Token)));
        foreach (var entry in entries)
        {
            Assert.DoesNotContain(device.Token, entry.Detail + entry.Target);
            Assert.DoesNotContain(hash, entry.Detail + entry.Target);
        }

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
        Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Action == "auth.device_token_rejected"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    [InlineData("bidi\u202Eevil")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("asterly_dt_looksliketoken")]
    public async Task CreatingATokenWithAnUnsafeLabel_IsRefused(string label)
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;

        using var request = Request(HttpMethod.Post, "/api/system/access-tokens", owner, body: new { label });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task LabelAndExpiryRules_AreEnforced_AndARevokedLabelCanBeReused()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;

        using (var tooLong = Request(HttpMethod.Post, "/api/system/access-tokens", owner, body: new { label = new string('a', 65) }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(tooLong)).StatusCode);
        }

        var first = await CreateTokenAsync(client, owner, "Phone");
        using (var duplicate = Request(HttpMethod.Post, "/api/system/access-tokens", owner, body: new { label = "phone" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(duplicate)).StatusCode);
        }

        using (var past = Request(HttpMethod.Post, "/api/system/access-tokens", owner, body: new { label = "Other", expiresAt = _clock.GetUtcNow().AddDays(-1) }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(past)).StatusCode);
        }

        await RevokeAsync(client, owner, first.Id);
        await CreateTokenAsync(client, owner, "Phone");
    }

    [Fact]
    public async Task LoginWithAWrongDeviceToken_IsRateLimitedLikeTheOwnerToken()
    {
        await using var factory = CreateHost(chatPermits: 5);
        using var client = NewClient(factory);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 40; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = $"{DeviceTokenStore.Prefix}guess{i}" })
            };
            using var response = await client.SendAsync(request);
            statuses.Add(response.StatusCode);
        }

        Assert.DoesNotContain(HttpStatusCode.Redirect, statuses);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }

    [Fact]
    public async Task Revoke_CancelsTheStreamsOfThatDeviceOnly()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var store = factory.Services.GetRequiredService<DeviceTokenStore>();
        var phone = await CreateTokenAsync(client, owner, "Phone");
        var laptop = await CreateTokenAsync(client, owner, "Laptop");

        using var phoneStream = store.Track(phone.Id, null, CancellationToken.None);
        using var laptopStream = store.Track(laptop.Id, null, CancellationToken.None);
        Assert.False(phoneStream.Token.IsCancellationRequested);

        await RevokeAsync(client, owner, phone.Id);

        Assert.True(phoneStream.Token.IsCancellationRequested);
        Assert.False(laptopStream.Token.IsCancellationRequested);
        // Registering after the revocation is cancelled at once.
        using var late = store.Track(phone.Id, null, CancellationToken.None);
        Assert.True(late.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Stream_OpenedWithADeviceBearer_EndsWhenTheDeviceIsRevoked()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = CreateHost(services =>
        {
            services.RemoveAll<IGroupChatOrchestrator>();
            services.AddSingleton<IGroupChatOrchestrator>(new BlockingOrchestrator(started, ended));
        });
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");
        var roomId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom { Id = roomId, Name = "r" });
            await db.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var streaming = Task.Run(async () =>
        {
            using var request = Request(HttpMethod.Post, $"/api/rooms/{roomId}/chat", device.Token, body: new { message = "hello" });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await response.Content.ReadAsStringAsync(cts.Token);
        }, cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, owner, device.Id));

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await streaming.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ApprovalResolve_PassesTheDeviceThatDecided_AndNullForTheOwner()
    {
        var orchestrator = new RecordingOrchestrator();
        await using var factory = CreateHost(services =>
        {
            services.RemoveAll<IGroupChatOrchestrator>();
            services.AddSingleton<IGroupChatOrchestrator>(orchestrator);
        });
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");

        using var byDevice = Request(HttpMethod.Post, $"/api/approvals/{Guid.NewGuid()}/resolve", device.Token, body: new { approved = true });
        await client.SendAsync(byDevice);
        Assert.Equal("Phone", orchestrator.LastDevice);

        using var byOwner = Request(HttpMethod.Post, $"/api/approvals/{Guid.NewGuid()}/resolve", owner, body: new { approved = true });
        await client.SendAsync(byOwner);
        Assert.Null(orchestrator.LastDevice);
    }

    [Fact]
    public async Task TokenAndHash_AreAbsentFromTheSupportBundleAndTheSettingsExport()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(device.Token)));

        using var bundleRequest = Request(HttpMethod.Get, "/api/system/support-bundle", owner);
        using var bundle = await client.SendAsync(bundleRequest);
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        var zipBytes = await bundle.Content.ReadAsByteArrayAsync();
        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(zipBytes)))
        {
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = await reader.ReadToEndAsync();
                Assert.DoesNotContain(device.Token, text);
                Assert.DoesNotContain(hash, text);
            }
        }

        using var exportRequest = Request(HttpMethod.Get, "/api/settings/export", owner);
        using var export = await client.SendAsync(exportRequest);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var exported = await export.Content.ReadAsStringAsync();
        Assert.DoesNotContain(device.Token, exported);
        Assert.DoesNotContain(hash, exported);
        Assert.DoesNotContain("AccessTokens", exported, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ForwardedAuditEntry_CarriesTheRedactedDeviceLabel_AndNullWithoutOne()
    {
        var entry = new AuditEntry { Action = "tool.call", Target = "shell", Outcome = "done", DeviceLabel = "Marco's phone" };
        Assert.Equal("Marco's phone", AuditLog.Forwardable(entry).Device);

        entry.DeviceLabel = null;
        Assert.Null(AuditLog.Forwardable(entry).Device);
    }

    [Fact]
    public void Redactor_MasksADeviceToken_ByItsPrefix()
    {
        var token = DeviceTokenStore.Prefix + "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcde";
        var redacted = SecretRedactor.Redact($"the client sent {token} to the API");
        Assert.DoesNotContain("AbCdEfGhIj", redacted);
        Assert.Contains(DeviceTokenStore.Prefix, redacted);
    }

    [Fact]
    public async Task CredentialEndpoint_TellsOwnerFromDevice()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");

        using var asOwner = Request(HttpMethod.Get, "/api/system/credential", owner);
        var ownerJson = await (await client.SendAsync(asOwner)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("owner", ownerJson.GetProperty("kind").GetString());

        using var asDevice = Request(HttpMethod.Get, "/api/system/credential", device.Token);
        var deviceJson = await (await client.SendAsync(asDevice)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("device", deviceJson.GetProperty("kind").GetString());
        Assert.Equal("Phone", deviceJson.GetProperty("label").GetString());
    }

    [Fact]
    public async Task LastUsed_IsShownInTheList()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var device = await CreateTokenAsync(client, owner, "Phone");

        for (var i = 0; i < 20; i++)
        {
            await StatusAsync(client, "/api/rooms", bearer: device.Token);
        }

        using var list = Request(HttpMethod.Get, "/api/system/access-tokens", owner);
        var tokens = (await (await client.SendAsync(list)).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("tokens");
        var row = Assert.Single(tokens.EnumerateArray());
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("lastUsedAt").ValueKind);
        Assert.Equal("active", row.GetProperty("status").GetString());
    }

    private sealed class SaveSwitch
    {
        public volatile bool Fail;
    }

    private sealed class SwitchedDbContext(DbContextOptions<AsterlyDbContext> options, SaveSwitch gate) : AsterlyDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            gate.Fail && ChangeTracker.Entries<AccessToken>().Any(e => e.State == EntityState.Modified)
                ? throw new InvalidOperationException("the token table is read-only")
                : base.SaveChangesAsync(cancellationToken);
    }

    private WebApplicationFactory<Program> CreateSwitchedHost(SaveSwitch gate) => CreateHost(services =>
    {
        services.RemoveAll<AsterlyDbContext>();
        services.AddScoped<AsterlyDbContext>(sp => new SwitchedDbContext(
            sp.GetRequiredService<DbContextOptions<AsterlyDbContext>>(), gate));
    });

    [Fact]
    public async Task Revoke_RetryAfterAFailedSave_PersistsAndSurvivesARestart()
    {
        var gate = new SaveSwitch();
        Created device;
        string cookie;
        await using (var factory = CreateSwitchedHost(gate))
        {
            using var client = NewClient(factory);
            var owner = factory.Services.GetRequiredService<AccessGate>().Token;
            device = await CreateTokenAsync(client, owner, "Phone");
            cookie = await SignInWithTokenAsync(client, device.Token);

            gate.Fail = true;
            Assert.Equal(HttpStatusCode.InternalServerError, await RevokeAsync(client, owner, device.Id));
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", cookie: cookie));

            gate.Fail = false;
            Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, owner, device.Id));
        }

        await using var restarted = CreateHost();
        using var again = NewClient(restarted);
        var ownerAgain = restarted.Services.GetRequiredService<AccessGate>().Token;
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: device.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(again, "/api/rooms", bearer: ownerAgain));
    }

    [Fact]
    public async Task Rotation_WhoseDeviceRecordFailed_IsFinishedByARevokeAndSurvivesARestart()
    {
        var gate = new SaveSwitch();
        Created device;
        await using (var factory = CreateSwitchedHost(gate))
        {
            using var client = NewClient(factory);
            var owner = factory.Services.GetRequiredService<AccessGate>().Token;
            device = await CreateTokenAsync(client, owner, "Phone");

            gate.Fail = true;
            using var rotate = Request(HttpMethod.Post, "/api/system/rotate-token", owner);
            using var rotated = await client.SendAsync(rotate);
            Assert.Equal(HttpStatusCode.InternalServerError, rotated.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: device.Token));

            gate.Fail = false;
            var newOwner = factory.Services.GetRequiredService<AccessGate>().Token;
            Assert.Equal(HttpStatusCode.NoContent, await RevokeAsync(client, newOwner, device.Id));
        }

        await using var restarted = CreateHost();
        using var again = NewClient(restarted);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: device.Token));
    }

    [Fact]
    public async Task List_FinishesAPendingRevocation_SoARestartCannotBringTheTokenBack()
    {
        var gate = new SaveSwitch();
        Created device;
        await using (var factory = CreateSwitchedHost(gate))
        {
            using var client = NewClient(factory);
            var owner = factory.Services.GetRequiredService<AccessGate>().Token;
            device = await CreateTokenAsync(client, owner, "Phone");
            gate.Fail = true;
            Assert.Equal(HttpStatusCode.InternalServerError, await RevokeAsync(client, owner, device.Id));
            gate.Fail = false;

            using var list = Request(HttpMethod.Get, "/api/system/access-tokens", owner);
            var tokens = (await (await client.SendAsync(list)).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("tokens");
            Assert.Equal("revoked", Assert.Single(tokens.EnumerateArray()).GetProperty("status").GetString());
        }

        await using var restarted = CreateHost();
        using var again = NewClient(restarted);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(again, "/api/rooms", bearer: device.Token));
    }

    [Fact]
    public async Task ExpiredToken_NeitherCountsTowardTheCapNorKeepsItsLabel()
    {
        await using var factory = CreateHost();
        using var client = NewClient(factory);
        var owner = factory.Services.GetRequiredService<AccessGate>().Token;
        var old = await CreateTokenAsync(client, owner, "Guest", _clock.GetUtcNow().AddHours(1));
        _clock.Advance(TimeSpan.FromHours(2));

        var fresh = await CreateTokenAsync(client, owner, "Guest");

        Assert.NotEqual(old.Id, fresh.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/rooms", bearer: old.Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/rooms", bearer: fresh.Token));
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class BlockingOrchestrator(TaskCompletionSource started, TaskCompletionSource ended) : IGroupChatOrchestrator
    {
        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
            bool replaceActiveRun = false, string senderName = "User")
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                ended.TrySetResult();
            }

            yield break;
        }

        public Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }

    private sealed class RecordingOrchestrator : IGroupChatOrchestrator
    {
        public string? LastDevice { get; private set; } = "unset";

        public IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage, CancellationToken ct = default, bool replaceActiveRun = false, string senderName = "User") =>
            throw new NotSupportedException();

        public Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            ResolveApprovalAsync(approvalId, approved, comment, null, ct, clientIp);

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId, bool approved, string? comment, string? resolvedByDevice, CancellationToken ct = default, string? clientIp = null)
        {
            LastDevice = resolvedByDevice;
            return Task.FromResult(false);
        }

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
