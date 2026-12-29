using Microsoft.AspNetCore.Hosting;
using System.Net.Http.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class PersistenceTests
{
    private static async Task<(SqliteConnection Connection, DbContextOptions<AsterlyDbContext> Options)> CreateInMemorySqliteAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<AsterlyDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new AsterlyDbContext(options);
        await db.Database.EnsureCreatedAsync();

        return (connection, options);
    }

    [Fact]
    public async Task SeedAsync_DefaultEndpointKeyIsNotItsName_SoErrorsKeepNamingTheEndpoint()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;

        await using (var db = new AsterlyDbContext(options))
        {
            await DbSeeder.SeedAsync(db);
        }

        await using var verifyDb = new AsterlyDbContext(options);
        var endpoint = await verifyDb.LlmEndpoints.SingleAsync();
        // A key equal to the name is registered as a known secret, so every error message masks the endpoint's name (#412).
        // (Not asserted through SecretRedactor: its known-secret list is process-wide and other tests fill it.)
        Assert.NotEqual(endpoint.Name, endpoint.ApiKey);
    }

    [Fact]
    public async Task SeedAsync_CreatesDefaultEndpointRoomAndStarterBots()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;

        await using (var db = new AsterlyDbContext(options))
        {
            await DbSeeder.SeedAsync(db);
        }

        await using (var verifyDb = new AsterlyDbContext(options))
        {
            var endpoint = await verifyDb.LlmEndpoints.SingleAsync();
            Assert.Equal("freellmapi", endpoint.Name);
            Assert.True(endpoint.IsDefault);
            Assert.False(string.IsNullOrWhiteSpace(endpoint.BaseUrl));
            Assert.False(string.IsNullOrWhiteSpace(endpoint.ModelId));

            var room = await verifyDb.ChatRooms
                .Include(r => r.RoomBots)
                .ThenInclude(rb => rb.BotDefinition)
                .SingleAsync();
            Assert.Equal("#general", room.Name);
            Assert.Equal(50, room.MaxConsecutiveTurns);

            var botNames = room.RoomBots
                .OrderBy(rb => rb.DisplayOrder)
                .Select(rb => rb.BotDefinition.Name)
                .ToList();
            Assert.Equal(["Researcher", "Critic"], botNames);

            foreach (var rb in room.RoomBots)
            {
                Assert.True(rb.BotDefinition.IsEnabled);
                Assert.False(string.IsNullOrWhiteSpace(rb.BotDefinition.AvatarIcon));
                Assert.False(string.IsNullOrWhiteSpace(rb.BotDefinition.AvatarColor));
                Assert.Equal(endpoint.Id, rb.BotDefinition.LlmEndpointId);
            }
        }
    }

    [Fact]
    public async Task SeedAsync_IsIdempotentOnSecondCall()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;

        await using (var db = new AsterlyDbContext(options))
        {
            await DbSeeder.SeedAsync(db);
            await DbSeeder.SeedAsync(db);
        }

        await using (var verifyDb = new AsterlyDbContext(options))
        {
            Assert.Equal(1, await verifyDb.LlmEndpoints.CountAsync());
            Assert.Equal(1, await verifyDb.ChatRooms.CountAsync());
            Assert.Equal(10, await verifyDb.Bots.CountAsync());
            Assert.Equal(2, await verifyDb.RoomBots.CountAsync());
        }
    }

    /// <summary>Issue 1001: no bundled bot may start with tool approvals off.</summary>
    [Fact]
    public async Task SeedAsync_EveryBundledBotAsksForApproval()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;
        await using var db = new AsterlyDbContext(options);

        await DbSeeder.SeedAsync(db);

        var withoutApproval = await db.Bots
            .Where(b => b.ApprovalPolicy == ApprovalPolicy.None)
            .Select(b => b.Name)
            .ToListAsync();
        Assert.Empty(withoutApproval);
    }

    [Fact]
    public async Task PendingApproval_PersistsLinkedToChatRoomAndBot()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;

        Guid roomId;
        Guid botId;
        Guid approvalId = Guid.NewGuid();

        await using (var db = new AsterlyDbContext(options))
        {
            await DbSeeder.SeedAsync(db);
            var room = await db.ChatRooms.SingleAsync(r => r.Name == "#general");
            var critic = await db.Bots.SingleAsync(b => b.Name == "Critic");
            roomId = room.Id;
            botId = critic.Id;

            db.PendingApprovals.Add(new PendingApproval
            {
                Id = approvalId,
                ChatRoomId = roomId,
                BotDefinitionId = botId,
                BotName = critic.Name,
                Title = "Deploy database migration",
                Rationale = "Schema change requires supervisor review",
                Impact = "Alters production users table",
                Status = "Pending"
            });
            await db.SaveChangesAsync();
        }

        await using (var verifyDb = new AsterlyDbContext(options))
        {
            var saved = await verifyDb.PendingApprovals
                .Include(a => a.ChatRoom)
                .Include(a => a.BotDefinition)
                .SingleAsync(a => a.Id == approvalId);

            Assert.Equal(roomId, saved.ChatRoomId);
            Assert.Equal("#general", saved.ChatRoom.Name);
            Assert.Equal(botId, saved.BotDefinitionId);
            Assert.Equal("Critic", saved.BotName);
            Assert.Equal("Deploy database migration", saved.Title);
            Assert.Equal("Schema change requires supervisor review", saved.Rationale);
            Assert.Equal("Alters production users table", saved.Impact);
            Assert.Equal("Pending", saved.Status);
            Assert.Null(saved.Comment);
            Assert.Null(saved.ResolvedAt);
        }
    }

    [Fact]
    public async Task Entities_PersistBotCustomizationPluginsAndOrderedMessages()
    {
        var (connection, options) = await CreateInMemorySqliteAsync();
        await using var _ = connection;

        var now = DateTimeOffset.UtcNow;

        await using (var db = new AsterlyDbContext(options))
        {
            await DbSeeder.SeedAsync(db);
            var room = await db.ChatRooms.SingleAsync();

            var customBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "CustomArchitect",
                RoleDescription = "Designs system architecture",
                SystemPrompt = "You design clean architectures.",
                IsEnabled = true,
                AvatarIcon = "Compass",
                AvatarColor = "#10b981",
                ApprovalPolicy = ApprovalPolicy.Always,
                PluginBindingsJson = "[\"github-mcp\"]",
                McpServerIdsJson = "[\"11111111-1111-1111-1111-111111111111\"]"
            };
            db.Bots.Add(customBot);

            db.PluginRegistryEntries.Add(new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "github-mcp",
                Kind = "mcp",
                EndpointOrCommand = "npx @modelcontextprotocol/server-github",
                IsEnabled = true,
                ConfigJson = "{\"readOnly\":true}"
            });

            db.ChatMessages.AddRange(
                new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    ChatRoomId = room.Id,
                    Role = "assistant",
                    BotDefinitionId = customBot.Id,
                    SenderName = customBot.Name,
                    Content = "Second message",
                    CreatedAt = now.AddSeconds(5)
                },
                new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    ChatRoomId = room.Id,
                    Role = "user",
                    SenderName = "User",
                    Content = "First message",
                    CreatedAt = now
                });

            await db.SaveChangesAsync();
        }

        await using (var verifyDb = new AsterlyDbContext(options))
        {
            var bot = await verifyDb.Bots.SingleAsync(b => b.Name == "CustomArchitect");
            Assert.Equal("Compass", bot.AvatarIcon);
            Assert.Equal("#10b981", bot.AvatarColor);
            Assert.Equal(ApprovalPolicy.Always, bot.ApprovalPolicy);
            Assert.Equal("[\"github-mcp\"]", bot.PluginBindingsJson);
            Assert.Equal("[\"11111111-1111-1111-1111-111111111111\"]", bot.McpServerIdsJson);

            var plugin = await verifyDb.PluginRegistryEntries.SingleAsync(p => p.Name == "github-mcp");
            Assert.Equal("mcp", plugin.Kind);
            Assert.True(plugin.IsEnabled);
            Assert.Equal("{\"readOnly\":true}", plugin.ConfigJson);

            var orderedMessages = await verifyDb.ChatMessages
                .OrderBy(m => m.CreatedAt)
                .Select(m => m.Content)
                .ToListAsync();
            Assert.Equal(["First message", "Second message"], orderedMessages);
        }
    }

    [Fact]
    public async Task AppStartup_AddsAuditTableToExistingDatabaseThatLacksIt()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-legacy-{Guid.NewGuid():N}.db");
        try
        {
            // Simulate a database created before the audit log existed.
            var legacyOptions = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            await using (var legacyDb = new AsterlyDbContext(legacyOptions))
            {
                await legacyDb.Database.EnsureCreatedAsync();
                await legacyDb.Database.ExecuteSqlRawAsync("DROP TABLE \"AuditEntries\";");
            }

            SqliteConnection.ClearAllPools();

            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}"));

            using var client = factory.CreateAuthenticatedClient();
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            Assert.Equal($"Data Source={dbPath}", db.Database.GetConnectionString());

            // The EF model must round-trip through the hand-written DDL.
            var entry = new AuditEntry
            {
                Id = Guid.NewGuid(),
                Action = "approval.resolved",
                ChatRoomId = Guid.NewGuid(),
                Target = "Deploy",
                Outcome = "Approved",
                Detail = "ok",
                OsUser = "tester",
                ClientIp = "127.0.0.1"
            };
            db.AuditEntries.Add(entry);
            await db.SaveChangesAsync();

            var loaded = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Id == entry.Id);
            Assert.Equal("Approved", loaded.Outcome);
            Assert.Equal(entry.ChatRoomId, loaded.ChatRoomId);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/api/audit")).StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task AppStartup_AddsSkillColumnsToExistingDatabaseWithoutChangingPromptOrBindings()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-legacy-skills-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var botId = Guid.NewGuid();
            await using (var legacyDb = new AsterlyDbContext(options))
            {
                await legacyDb.Database.EnsureCreatedAsync();
                legacyDb.Bots.Add(new BotDefinition
                {
                    Id = botId, Name = "ExistingBot", SystemPrompt = "Keep my prompt.",
                    PluginBindingsJson = """["existing-plugin"]""", ApprovalPolicy = ApprovalPolicy.Always
                });
                await legacyDb.SaveChangesAsync();
                await legacyDb.Database.ExecuteSqlRawAsync("ALTER TABLE \"Bots\" DROP COLUMN \"SkillProfile\";");
                await legacyDb.Database.ExecuteSqlRawAsync("ALTER TABLE \"Bots\" DROP COLUMN \"DefaultSkillsEnabled\";");
                await legacyDb.Database.ExecuteSqlRawAsync("ALTER TABLE \"Bots\" DROP COLUMN \"SkillOverridesJson\";");
            }

            SqliteConnection.ClearAllPools();
            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}"));
            using var client = factory.CreateAuthenticatedClient();
            var bot = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/bots/{botId}");
            Assert.Equal("auto", bot.GetProperty("skillProfile").GetString());
            Assert.True(bot.GetProperty("defaultSkillsEnabled").GetBoolean());
            Assert.Equal("{}", bot.GetProperty("skillOverridesJson").GetString());
            Assert.Equal("Keep my prompt.", bot.GetProperty("systemPrompt").GetString());
            Assert.Equal("""["existing-plugin"]""", bot.GetProperty("pluginBindingsJson").GetString());
            Assert.Equal("Always", bot.GetProperty("approvalPolicy").GetString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task AppStartup_AddsRoomRulesColumnToExistingDatabase()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-legacy-rules-{Guid.NewGuid():N}.db");
        try
        {
            var legacyOptions = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var roomId = Guid.NewGuid();
            await using (var legacyDb = new AsterlyDbContext(legacyOptions))
            {
                await legacyDb.Database.EnsureCreatedAsync();
                legacyDb.ChatRooms.Add(new ChatRoom { Id = roomId, Name = "old-room" });
                await legacyDb.SaveChangesAsync();
                // Simulate a database created before room rules existed.
                await legacyDb.Database.ExecuteSqlRawAsync("ALTER TABLE \"ChatRooms\" DROP COLUMN \"Rules\";");
            }

            SqliteConnection.ClearAllPools();

            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}"));
            using var client = factory.CreateAuthenticatedClient();

            var room = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/rooms/{roomId}");
            Assert.Equal(string.Empty, room.GetProperty("rules").GetString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task AppStartup_AddsAuditRunIdColumnToExistingDatabase_KeepingOldEntries()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-legacy-audit-{Guid.NewGuid():N}.db");
        try
        {
            var legacyOptions = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            await using (var legacyDb = new AsterlyDbContext(legacyOptions))
            {
                await legacyDb.Database.EnsureCreatedAsync();
                // Simulate a database whose audit table predates RunId.
                await legacyDb.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"IX_AuditEntries_RunId\";");
                await legacyDb.Database.ExecuteSqlRawAsync("ALTER TABLE \"AuditEntries\" DROP COLUMN \"RunId\";");
                await legacyDb.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"AuditEntries\" (\"Id\", \"CreatedAt\", \"Action\", \"Target\", \"Outcome\", \"Detail\") " +
                    "VALUES ('6a1f0c1e-0000-0000-0000-000000000001', 0, 'tool.call', 'legacy', 'done', 'none');");
            }

            SqliteConnection.ClearAllPools();

            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder
                    .UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}")
                    .UseSetting("Audit:RetentionDays", "0")); // the legacy row is dated 1970
            using var client = factory.CreateAuthenticatedClient();

            var entries = await client.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/audit");
            var legacy = Assert.Single(entries!, e => e.GetProperty("target").GetString() == "legacy");
            Assert.Equal(System.Text.Json.JsonValueKind.Null, legacy.GetProperty("runId").ValueKind);
            Assert.Empty((await client.GetFromJsonAsync<List<System.Text.Json.JsonElement>>($"/api/audit?runId={Guid.NewGuid()}"))!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task AppStartup_RegistersSqliteAndSeedsDefaultData()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-test-{Guid.NewGuid():N}.db");
        try
        {
            // UseSetting, not ConfigureAppConfiguration: AsterlyHost reads the connection string while building,
            // before ConfigureAppConfiguration sources apply, so the test would otherwise hit the default mafbot.db.
            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}"));

            using var client = factory.CreateAuthenticatedClient();
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();

            Assert.Equal($"Data Source={dbPath}", db.Database.GetConnectionString());
            Assert.True(await db.LlmEndpoints.AnyAsync(e => e.Name == "freellmapi"));
            Assert.True(await db.ChatRooms.AnyAsync(r => r.Name == "#general"));
            Assert.Equal(10, await db.Bots.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }
}
