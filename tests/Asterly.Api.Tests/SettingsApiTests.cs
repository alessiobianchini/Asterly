using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

public partial class SettingsApiTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static TestApiFixture CreateFixture(HttpMessageHandler? httpHandler = null)
        => new(httpHandler);

    [Fact]
    public async Task Bots_SkillPreferencesPersistAndRoundTripThroughSettings()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        const string overrides = """{"test-driven-development":"Team checklist","systematic-debugging":null,"agentSkills":["pdf-tools"]}""";
        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "CustomCoder",
            skillProfile = "developer",
            defaultSkillsEnabled = false,
            skillOverridesJson = overrides
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(created.TryGetProperty("skillProfile", out var profile));
        Assert.Equal("developer", profile.GetString());
        var id = created.GetProperty("id").GetGuid();

        // Old clients omitting the new fields must not erase preferences.
        var update = await client.PutAsJsonAsync($"/api/bots/{id}", new { name = "CustomCoder" });
        update.EnsureSuccessStatusCode();
        var saved = await client.GetFromJsonAsync<JsonElement>($"/api/bots/{id}");
        Assert.False(saved.GetProperty("defaultSkillsEnabled").GetBoolean());
        Assert.Equal(overrides, saved.GetProperty("skillOverridesJson").GetString());

        var bundle = await client.GetFromJsonAsync<JsonElement>("/api/settings/export");
        var oldBundle = System.Text.Json.Nodes.JsonNode.Parse(bundle.GetRawText())!;
        foreach (var bot in oldBundle["bots"]!.AsArray())
        {
            bot!.AsObject().Remove("skillProfile");
            bot.AsObject().Remove("defaultSkillsEnabled");
            bot.AsObject().Remove("skillOverridesJson");
        }
        var merge = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle = oldBundle });
        merge.EnsureSuccessStatusCode();
        saved = await client.GetFromJsonAsync<JsonElement>($"/api/bots/{id}");
        Assert.Equal("developer", saved.GetProperty("skillProfile").GetString());
        Assert.False(saved.GetProperty("defaultSkillsEnabled").GetBoolean());
        Assert.Equal(overrides, saved.GetProperty("skillOverridesJson").GetString());

        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "replace", bundle });
        import.EnsureSuccessStatusCode();
        var bots = await client.GetFromJsonAsync<JsonElement>("/api/bots");
        var restored = bots.EnumerateArray().Single(b => b.GetProperty("name").GetString() == "CustomCoder");
        Assert.Equal("developer", restored.GetProperty("skillProfile").GetString());
        Assert.False(restored.GetProperty("defaultSkillsEnabled").GetBoolean());
        Assert.Equal(overrides, restored.GetProperty("skillOverridesJson").GetString());
    }

    [Theory]
    [InlineData("not-a-profile", "{}")]
    [InlineData("general", "[]")]
    [InlineData("general", """{"missing-skill":"instructions"}""")]
    [InlineData("general", """{"verification-before-completion":42}""")]
    [InlineData("general", """{"verification-before-completion":""}""")]
    [InlineData("general", """{"verification-before-completion":"  "}""")]
    [InlineData("general", """{"verification-before-completion":"first","verification-before-completion":"duplicate"}""")]
    [InlineData("general", """{"agentSkills":["Invalid"]}""")]
    [InlineData("general", """{"agentSkills":["pdf-tools","pdf-tools"]}""")]
    [InlineData("general", """{"agentSkills":[42]}""")]
    [InlineData("general", """{"agentSkills":"pdf-tools"}""")]
    public async Task Bots_RejectInvalidSkillPreferences(string profile, string overrides)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "InvalidSkills",
            skillProfile = profile,
            skillOverridesJson = overrides
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(4000, 0, HttpStatusCode.Created)]
    [InlineData(4001, 0, HttpStatusCode.BadRequest)]
    [InlineData(20, DefaultSkillCatalog.MaxOverridesJsonLength, HttpStatusCode.BadRequest)]
    public async Task Bots_EnforceSkillInstructionAndJsonLimits(int textLength, int paddingLength, HttpStatusCode expected)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "OversizedSkills",
            skillOverridesJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["verification-before-completion"] = new('a', textLength)
            }) + new string(' ', paddingLength)
        });
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Bots_AcceptEverySkillAtItsOwnLimit()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        // A quote is one character to the user and six in the JSON this serializer writes (issue 1092).
        var overrides = DefaultSkillCatalog.Skills.ToDictionary(
            skill => skill.Id, object (_) => new string('"', DefaultSkillCatalog.MaxInstructionsLength));
        overrides["agentSkills"] = Enumerable.Range(0, 128).Select(index => $"{new string('a', 60)}-{index:D3}").ToArray();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "FullSkills",
            skillOverridesJson = JsonSerializer.Serialize(overrides)
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Bots_NameTheSkillWhoseInstructionsAreTooLong()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "LongSkill",
            skillOverridesJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["writing-plans"] = new('a', DefaultSkillCatalog.MaxInstructionsLength + 1)
            })
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("'writing-plans'", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Bots_RejectTooManyAgentSkillAssignments()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var overrides = JsonSerializer.Serialize(new
        {
            agentSkills = Enumerable.Range(0, 129).Select(index => $"skill-{index:D3}").ToArray()
        });

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "TooManySkills",
            skillOverridesJson = overrides
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Bots_SkillCatalogExposesInstructionsAndPinnedLicenseProvenance()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var response = await client.GetAsync("/api/bots/skills");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var catalog = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEmpty(catalog.GetProperty("profiles").EnumerateArray());
        var skills = catalog.GetProperty("skills").EnumerateArray().ToArray();
        Assert.Equal(8, skills.Length);
        Assert.All(skills, skill =>
        {
            Assert.Equal("MIT", skill.GetProperty("license").GetString());
            var source = skill.GetProperty("sourceUrl").GetString();
            // Asterly's own skills point at this repository; the adapted ones stay pinned to superpowers.
            Assert.True(
                source!.Contains("22f0b463e7a5e579904dd6211a520321035526f7") ||
                source.StartsWith("https://github.com/alessiobianchini/Asterly/"),
                $"Unexpected skill source: {source}");
            Assert.False(string.IsNullOrWhiteSpace(skill.GetProperty("instructions").GetString()));
        });
        var ids = skills.Select(s => s.GetProperty("id").GetString()).ToArray();
        Assert.Contains("asterly-conventions", ids);
        Assert.Contains("memory-first", ids);
    }

    [Fact]
    public async Task Bots_Crud_WorksAndPersistsCustomFields()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        // Seeded bots should be returned on GET
        var initial = await client.GetFromJsonAsync<List<BotDto>>("/api/bots", JsonOptions);
        Assert.NotNull(initial);
        Assert.Equal(10, initial.Count);

        // Create bot with secret override
        var createResp = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "Architect_01",
            roleDescription = "Designs systems",
            systemPrompt = "You are Architect.",
            isEnabled = true,
            avatarIcon = "Compass",
            avatarColor = "#10b981",
            apiKeyOverride = "bot-secret-key",
            approvalPolicy = "Always",
            pluginBindingsJson = "[\"github-mcp\"]",
            mcpServerIdsJson = "[\"server-1\"]"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var createdRawJson = await createResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("bot-secret-key", createdRawJson);
        Assert.DoesNotContain("\"apiKeyOverride\"", createdRawJson);

        var created = JsonSerializer.Deserialize<BotDto>(createdRawJson, JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("Architect_01", created.Name);
        Assert.Equal("Compass", created.AvatarIcon);
        Assert.Equal("#10b981", created.AvatarColor);
        Assert.True(created.HasApiKeyOverride);
        Assert.Equal("Always", created.ApprovalPolicy);
        Assert.Equal("[\"github-mcp\"]", created.PluginBindingsJson);
        Assert.Equal("[\"server-1\"]", created.McpServerIdsJson);

        // Update bot omitting apiKeyOverride preserves HasApiKeyOverride
        var updateResp = await client.PutAsJsonAsync($"/api/bots/{created.Id}", new
        {
            name = "Architect_02",
            roleDescription = "Designs distributed systems",
            systemPrompt = "Updated prompt.",
            isEnabled = false,
            avatarIcon = "Cpu",
            avatarColor = "#ec4899",
            approvalPolicy = "None",
            pluginBindingsJson = "[]",
            mcpServerIdsJson = "[]"
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        var updated = await updateResp.Content.ReadFromJsonAsync<BotDto>(JsonOptions);
        Assert.NotNull(updated);
        Assert.Equal("Architect_02", updated.Name);
        Assert.False(updated.IsEnabled);
        Assert.Equal("Cpu", updated.AvatarIcon);
        Assert.Equal("#ec4899", updated.AvatarColor);
        Assert.True(updated.HasApiKeyOverride);
        Assert.Equal("None", updated.ApprovalPolicy);

        // Clearing apiKeyOverride with empty string resets HasApiKeyOverride
        var clearKeyResp = await client.PutAsJsonAsync($"/api/bots/{created.Id}", new
        {
            name = "Architect_02",
            apiKeyOverride = ""
        });
        Assert.Equal(HttpStatusCode.OK, clearKeyResp.StatusCode);
        var cleared = await clearKeyResp.Content.ReadFromJsonAsync<BotDto>(JsonOptions);
        Assert.NotNull(cleared);
        Assert.False(cleared.HasApiKeyOverride);

        // Delete bot
        var deleteResp = await client.DeleteAsync($"/api/bots/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var afterDelete = await client.GetAsync($"/api/bots/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [Fact]
    public async Task Bots_DuplicateNameCaseInsensitive_Returns409Conflict()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        // Seeded bot is "Researcher"; creating "researcher" must return 409 Conflict
        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "researcher",
            roleDescription = "Duplicate",
            systemPrompt = "Duplicate"
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("invalid name")]
    [InlineData("bot@name")]
    [InlineData("this_bot_name_is_far_too_long_over_32")]
    public async Task Bots_InvalidName_Returns400BadRequest(string invalidName)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = invalidName,
            roleDescription = "Test",
            systemPrompt = "Test"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rooms_CrudAndBotAssignmentMessagesApprovals_Work()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var bots = await client.GetFromJsonAsync<List<BotDto>>("/api/bots", JsonOptions);
        Assert.NotNull(bots);
        Assert.True(bots.Count >= 2);

        // Create room
        var createResp = await client.PostAsJsonAsync("/api/rooms", new
        {
            name = "#architecture",
            maxConsecutiveTurns = 4
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var room = await createResp.Content.ReadFromJsonAsync<RoomDto>(JsonOptions);
        Assert.NotNull(room);
        Assert.Equal("#architecture", room.Name);
        Assert.Equal(4, room.MaxConsecutiveTurns);

        // Update room
        var updateResp = await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new
        {
            name = "#platform",
            maxConsecutiveTurns = 8
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
        var updatedRoom = await updateResp.Content.ReadFromJsonAsync<RoomDto>(JsonOptions);
        Assert.NotNull(updatedRoom);
        Assert.Equal("#platform", updatedRoom.Name);
        Assert.Equal(8, updatedRoom.MaxConsecutiveTurns);

        // Assign bots via PUT /api/rooms/{id}/bots
        var assignedBotIds = new[] { bots[1].Id, bots[0].Id };
        var assignResp = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/bots", new
        {
            botIds = assignedBotIds
        });
        Assert.Equal(HttpStatusCode.OK, assignResp.StatusCode);
        var roomWithBots = await assignResp.Content.ReadFromJsonAsync<RoomDto>(JsonOptions);
        Assert.NotNull(roomWithBots);
        Assert.Equal(assignedBotIds, roomWithBots.Bots.Select(b => b.Id).ToArray());

        // Re-order and subset bots on a second PUT /api/rooms/{id}/bots call
        var reorderedBotIds = new[] { bots[0].Id };
        var reorderResp = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/bots", new
        {
            botIds = reorderedBotIds
        });
        Assert.Equal(HttpStatusCode.OK, reorderResp.StatusCode);
        var reorderedRoom = await reorderResp.Content.ReadFromJsonAsync<RoomDto>(JsonOptions);
        Assert.NotNull(reorderedRoom);
        Assert.Equal(reorderedBotIds, reorderedRoom.Bots.Select(b => b.Id).ToArray());

        // Unknown bot ID returns 400 BadRequest
        var badAssignResp = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/bots", new
        {
            botIds = new[] { Guid.NewGuid() }
        });
        Assert.Equal(HttpStatusCode.BadRequest, badAssignResp.StatusCode);

        // Seed a message and an approval directly to verify GET messages & approvals endpoints
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatMessages.Add(new ChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = room.Id,
                Role = "user",
                SenderName = "User",
                Content = "Hello room"
            });
            db.PendingApprovals.Add(new PendingApproval
            {
                Id = Guid.NewGuid(),
                ChatRoomId = room.Id,
                BotDefinitionId = bots[0].Id,
                BotName = bots[0].Name,
                Title = "Run migration",
                Rationale = "Need schema update",
                Impact = "Tables altered",
                Status = "Pending"
            });
            await db.SaveChangesAsync();
        }

        var messages = await client.GetFromJsonAsync<List<ChatMessageDto>>($"/api/rooms/{room.Id}/messages", JsonOptions);
        Assert.NotNull(messages);
        Assert.Single(messages);
        Assert.Equal("Hello room", messages[0].Content);

        var approvals = await client.GetFromJsonAsync<List<PendingApprovalDto>>($"/api/rooms/{room.Id}/approvals", JsonOptions);
        Assert.NotNull(approvals);
        Assert.Single(approvals);
        Assert.Equal("Run migration", approvals[0].Title);
        Assert.Equal("Pending", approvals[0].Status);

        // Delete room
        var deleteResp = await client.DeleteAsync($"/api/rooms/{room.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
    }

    [Fact]
    public async Task RoomArchive_PersistsAndCanBeReversed()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var createResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "archive-test" });
        var created = await createResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = created.GetProperty("id").GetGuid();

        using var archivedResponse = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/archive",
            new { isArchived = true });
        Assert.Equal(HttpStatusCode.OK, archivedResponse.StatusCode);
        using var archivedJson = JsonDocument.Parse(await archivedResponse.Content.ReadAsStringAsync());
        Assert.True(archivedJson.RootElement.GetProperty("isArchived").GetBoolean());

        var listedRooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        Assert.NotNull(listedRooms);
        Assert.True(Assert.Single(listedRooms, room => room.GetProperty("id").GetGuid() == roomId)
            .GetProperty("isArchived").GetBoolean());

        using var unarchivedResponse = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/archive",
            new { isArchived = false });
        Assert.Equal(HttpStatusCode.OK, unarchivedResponse.StatusCode);
        using var unarchivedJson = JsonDocument.Parse(await unarchivedResponse.Content.ReadAsStringAsync());
        Assert.False(unarchivedJson.RootElement.GetProperty("isArchived").GetBoolean());
    }

    [Fact]
    public async Task RoomArchive_RejectsDirectChat()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var bots = await client.GetFromJsonAsync<List<BotDto>>("/api/bots", JsonOptions);
        var directRoomResponse = await client.PostAsync($"/api/rooms/direct/{bots![0].Id}", content: null);
        var directRoom = await directRoomResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = directRoom.GetProperty("id").GetGuid();

        using var archiveResponse = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}/archive",
            new { isArchived = true });

        Assert.Equal(HttpStatusCode.BadRequest, archiveResponse.StatusCode);
    }

    [Fact]
    public async Task Rooms_DuplicateNameCaseInsensitive_ReturnsConflict()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var createResponse = await client.PostAsJsonAsync("/api/rooms", new { name = "Ärea" });
        var created = await createResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = created.GetProperty("id").GetGuid();

        var duplicateResponse = await client.PostAsJsonAsync("/api/rooms", new { name = " äREA " });
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);

        var sameNameUpdate = await client.PutAsJsonAsync(
            $"/api/rooms/{roomId}",
            new { name = " äREA " });
        Assert.Equal(HttpStatusCode.OK, sameNameUpdate.StatusCode);
    }

    [Fact]
    public async Task RoomTurboMode_PersistsPreferenceAndAuditsChanges()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var roomId = rooms[0].GetProperty("id").GetGuid();

        using var enabledResponse = await client.PutAsJsonAsync($"/api/rooms/{roomId}/turbo-mode", new { enabled = true });

        Assert.Equal(HttpStatusCode.OK, enabledResponse.StatusCode);
        using var enabledJson = JsonDocument.Parse(await enabledResponse.Content.ReadAsStringAsync());
        Assert.True(enabledJson.RootElement.GetProperty("turboModeEnabled").GetBoolean());

        var persistedRooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        Assert.NotNull(persistedRooms);
        Assert.True(Assert.Single(persistedRooms, room => room.GetProperty("id").GetGuid() == roomId)
            .GetProperty("turboModeEnabled").GetBoolean());

        using var auditResponse = await client.GetAsync($"/api/audit?roomId={roomId}");
        auditResponse.EnsureSuccessStatusCode();
        using var auditJson = JsonDocument.Parse(await auditResponse.Content.ReadAsStringAsync());
        Assert.Contains(auditJson.RootElement.EnumerateArray(), entry =>
            entry.GetProperty("action").GetString() == "turbo.mode_changed" &&
            entry.GetProperty("outcome").GetString() == "enabled");
    }

    [Fact]
    public async Task Rooms_ModelOverridesPersistClearAndRoundTripThroughSettings()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var bots = await client.GetFromJsonAsync<List<JsonElement>>("/api/bots", JsonOptions);
        Assert.NotNull(bots);
        var botId = bots[0].GetProperty("id").GetGuid();
        var botName = bots[0].GetProperty("name").GetString()!;

        using var createResponse = await client.PostAsJsonAsync("/api/rooms", new
        {
            name = "#model-override-test",
            maxConsecutiveTurns = 2,
            botIds = new[] { botId },
            modelIdOverride = " room-model ",
            botModelIdOverrides = new Dictionary<Guid, string> { [botId] = "room-bot-model" }
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var room = await createResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = room.GetProperty("id").GetGuid();
        Assert.Equal("room-model", room.GetProperty("modelIdOverride").GetString());
        Assert.Equal("room-bot-model", room.GetProperty("bots")[0].GetProperty("modelIdOverride").GetString());

        var exported = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        var exportedRoom = Assert.Single(exported.GetProperty("rooms").EnumerateArray(), r =>
            r.GetProperty("name").GetString() == "#model-override-test");
        Assert.Equal("room-model", exportedRoom.GetProperty("modelIdOverride").GetString());
        Assert.Equal("room-bot-model", exportedRoom.GetProperty("botModelIdOverrides").GetProperty(botName).GetString());

        // Omitted overrides are kept; an empty override and a map without the bot clear them.
        using var keepResponse = await client.PutAsJsonAsync($"/api/rooms/{roomId}/bots", new { botIds = new[] { botId } });
        var kept = await keepResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("room-bot-model", kept.GetProperty("bots")[0].GetProperty("modelIdOverride").GetString());
        using var clearBotResponse = await client.PutAsJsonAsync($"/api/rooms/{roomId}/bots",
            new { botIds = new[] { botId }, botModelIdOverrides = new Dictionary<Guid, string>() });
        var clearedBot = await clearBotResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(JsonValueKind.Null, clearedBot.GetProperty("bots")[0].GetProperty("modelIdOverride").ValueKind);
        using var clearRoomResponse = await client.PutAsJsonAsync($"/api/rooms/{roomId}",
            new { name = "#model-override-test", maxConsecutiveTurns = 2, modelIdOverride = "" });
        var clearedRoom = await clearRoomResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(JsonValueKind.Null, clearedRoom.GetProperty("modelIdOverride").ValueKind);

        using var importResponse = await client.PostAsJsonAsync("/api/settings/import", new
        {
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                endpoints = Array.Empty<object>(),
                plugins = Array.Empty<object>(),
                bots = Array.Empty<object>(),
                rooms = new[] { exportedRoom }
            },
            mode = "merge"
        });
        Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);
        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        var imported = Assert.Single(rooms!, r => r.GetProperty("id").GetGuid() == roomId);
        Assert.Equal("room-model", imported.GetProperty("modelIdOverride").GetString());
        Assert.Equal("room-bot-model", imported.GetProperty("bots")[0].GetProperty("modelIdOverride").GetString());
    }

    [Fact]
    public async Task SettingsTransfer_PreservesTurboModePreference()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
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
                    name = "#turbo-settings-test",
                    maxConsecutiveTurns = 2,
                    botNames = Array.Empty<string>(),
                    pluginBindings = Array.Empty<string>(),
                    maxTokensPerRun = (int?)null,
                    rules = "",
                    turboModeEnabled = true,
                    isArchived = true
                }
            }
        };

        using var importResponse = await client.PostAsJsonAsync("/api/settings/import", new { bundle, mode = "merge" });
        Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);

        var exported = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        Assert.True(exported.TryGetProperty("rooms", out var exportedRooms));
        var importedRoom = Assert.Single(exportedRooms.EnumerateArray(), room =>
            room.GetProperty("name").GetString() == "#turbo-settings-test");
        Assert.True(importedRoom.GetProperty("turboModeEnabled").GetBoolean());
        Assert.True(importedRoom.GetProperty("isArchived").GetBoolean());
    }

    [Fact]
    public async Task Plugins_Crud_Works()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        // Create plugin
        var createResp = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "github-mcp",
            kind = "mcp",
            endpointOrCommand = "npx @modelcontextprotocol/server-github",
            isEnabled = true,
            configJson = "{\"readOnly\":true}"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var created = await createResp.Content.ReadFromJsonAsync<PluginDto>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("github-mcp", created.Name);
        Assert.Equal("mcp", created.Kind);
        Assert.True(created.IsEnabled);

        // List plugins
        var list = await client.GetFromJsonAsync<List<PluginDto>>("/api/plugins", JsonOptions);
        Assert.NotNull(list);
        Assert.Contains(list, p => p.Id == created.Id);

        // Update plugin
        var updateResp = await client.PutAsJsonAsync($"/api/plugins/{created.Id}", new
        {
            name = "github-mcp",
            kind = "mcp",
            endpointOrCommand = "npx @modelcontextprotocol/server-github --readonly",
            isEnabled = false,
            configJson = "{\"readOnly\":false}"
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
        var updated = await updateResp.Content.ReadFromJsonAsync<PluginDto>(JsonOptions);
        Assert.NotNull(updated);
        Assert.False(updated.IsEnabled);
        Assert.Equal("{\"readOnly\":false}", updated.ConfigJson);

        // Delete plugin
        var deleteResp = await client.DeleteAsync($"/api/plugins/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var afterDelete = await client.GetFromJsonAsync<List<PluginDto>>("/api/plugins", JsonOptions);
        Assert.NotNull(afterDelete);
        Assert.DoesNotContain(afterDelete, p => p.Id == created.Id);
    }

    [Fact]
    public async Task Endpoints_CrudAndDiscoverModels_NormalizesUrlAndSendsBearerAuth()
    {
        var handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "object": "list",
                      "data": [
                        { "id": "llama-3.3-70b", "object": "model" },
                        { "id": "qwen-2.5-coder", "object": "model" }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });

        await using var fixture = CreateFixture(handler);
        using var client = fixture.CreateClient();

        // Create endpoint with trailing slash and API key
        var createResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "custom-local",
            baseUrl = "http://localhost:8000/v1/",
            apiKey = "secret-token",
            modelId = "llama-3.3-70b",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var createRawJson = await createResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret-token", createRawJson);
        Assert.DoesNotContain("\"apiKey\"", createRawJson);

        var endpoint = JsonSerializer.Deserialize<LlmEndpointDto>(createRawJson, JsonOptions);
        Assert.NotNull(endpoint);
        Assert.True(endpoint.HasApiKey);

        // Update endpoint (without trailing slash)
        var updateResp = await client.PutAsJsonAsync($"/api/endpoints/{endpoint.Id}", new
        {
            name = "custom-local",
            baseUrl = "http://localhost:8000/v1",
            apiKey = "updated-token",
            modelId = "qwen-2.5-coder",
            isDefault = true
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        // Discover models
        var discoverResp = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        Assert.Equal(HttpStatusCode.OK, discoverResp.StatusCode);

        var discovered = await discoverResp.Content.ReadFromJsonAsync<DiscoverModelsDto>(JsonOptions);
        Assert.NotNull(discovered);
        Assert.Equal(["llama-3.3-70b", "qwen-2.5-coder"], discovered.Models);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("http://localhost:8000/v1/models", handler.LastRequest.RequestUri?.ToString());
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "updated-token"), handler.LastRequest.Headers.Authorization);

        // Delete endpoint
        var deleteResp = await client.DeleteAsync($"/api/endpoints/{endpoint.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
    }

    [Fact]
    public async Task Endpoints_DiscoverModels_OmitsAuthHeaderWhenApiKeyEmpty_AndReturns502OnUpstreamFailure()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            callCount++;
            return callCount == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"local-model"}]}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await using var fixture = CreateFixture(handler);
        using var client = fixture.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "no-key-local",
            baseUrl = "http://localhost:8001/v1",
            apiKey = "",
            modelId = "local-model",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var noKeyRawJson = await createResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"apiKey\"", noKeyRawJson);

        var endpoint = JsonSerializer.Deserialize<LlmEndpointDto>(noKeyRawJson, JsonOptions);
        Assert.NotNull(endpoint);
        Assert.False(endpoint.HasApiKey);

        // First call succeeds without Authorization header
        var okResp = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.NotNull(handler.LastRequest);
        Assert.Null(handler.LastRequest.Headers.Authorization);
        Assert.Equal("http://localhost:8001/v1/models", handler.LastRequest.RequestUri?.ToString());

        // Second call returns 502 BadGateway on upstream 500
        var errResp = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        Assert.Equal(HttpStatusCode.BadGateway, errResp.StatusCode);
    }

    [Fact]
    public async Task Endpoints_DiscoverModels_Returns502OnUpstreamTimeout_AndPropagatesCallerCancellation()
    {
        var simulateTimeout = true;
        using var callerCts = new CancellationTokenSource();

        var handler = new AsyncStubHttpMessageHandler((_, ct) =>
        {
            if (simulateTimeout)
            {
                // Simulated HttpClient timeout: TaskCanceledException while request ct is NOT cancelled
                throw new TaskCanceledException("The request timed out.");
            }

            callerCts.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new TaskCanceledException("Cancelled", null, ct);
        });

        await using var fixture = CreateFixture(handler);
        using var client = fixture.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "timeout-local",
            baseUrl = "http://localhost:8002/v1",
            apiKey = "",
            modelId = "local-model",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var endpoint = await createResp.Content.ReadFromJsonAsync<LlmEndpointDto>(JsonOptions);
        Assert.NotNull(endpoint);

        // Upstream timeout -> 502 BadGateway
        var timeoutResp = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        Assert.Equal(HttpStatusCode.BadGateway, timeoutResp.StatusCode);

        // Caller cancellation -> propagates OperationCanceledException (not converted to 502)
        simulateTimeout = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null, callerCts.Token));
    }

    [Fact]
    public async Task AppSettings_KeepAwakeDefaultsOffPersistsAndNotifies()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var notifier = fixture.Services.GetRequiredService<Asterly.Api.Endpoints.AppSettingsNotifier>();
        bool? notified = null;
        notifier.Changed += s => notified = s.KeepAwakeEnabled;

        var initial = await client.GetFromJsonAsync<JsonElement>("/api/app-settings");
        Assert.False(initial.GetProperty("keepAwakeEnabled").GetBoolean());

        var put = await client.PutAsJsonAsync("/api/app-settings", new { keepAwakeEnabled = true });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True(notified);

        var after = await client.GetFromJsonAsync<JsonElement>("/api/app-settings");
        Assert.True(after.GetProperty("keepAwakeEnabled").GetBoolean());
        Assert.True((await Asterly.Api.Endpoints.AppSettingsApi.ReadAsync(fixture.Services, CancellationToken.None)).KeepAwakeEnabled);
    }

    // #576 AC 1: the room header learns the app-wide master switch from the app-settings contract.
    [Fact]
    public async Task AppSettings_AutomationEnabledDefaultsOn()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var initial = await client.GetFromJsonAsync<JsonElement>("/api/app-settings");
        Assert.True(initial.GetProperty("automationEnabled").GetBoolean());
    }

    [Fact]
    public async Task AppSettings_AutomationEnabledReportsTheConfigurationMasterSwitch()
    {
        await using var fixture = new TestApiFixture(automationEnabled: false);
        using var client = fixture.CreateClient();

        var initial = await client.GetFromJsonAsync<JsonElement>("/api/app-settings");
        Assert.False(initial.GetProperty("automationEnabled").GetBoolean());
        Assert.False((await Asterly.Api.Endpoints.AppSettingsApi.ReadAsync(fixture.Services, CancellationToken.None)).AutomationEnabled);
    }

    private sealed class TestApiFixture : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly WebApplicationFactory<Program> _factory;

        public TestApiFixture(HttpMessageHandler? httpHandler = null, bool? automationEnabled = null)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-settings-test-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
                    if (automationEnabled is bool enabled)
                    {
                        builder.UseSetting("Automation:Enabled", enabled ? "true" : "false");
                    }

                    if (httpHandler is not null)
                    {
                        builder.ConfigureServices(services =>
                        {
                            services.RemoveAll<IHttpClientFactory>();
                            services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(httpHandler));
                        });
                    }
                });
        }

        public IServiceProvider Services => _factory.Services;

        public HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(responder(request));
        }
    }

    private sealed class AsyncStubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed record BotDto(
        Guid Id,
        string Name,
        string RoleDescription,
        string SystemPrompt,
        bool IsEnabled,
        string AvatarIcon,
        string AvatarColor,
        Guid? LlmEndpointId,
        string? BaseUrlOverride,
        bool HasApiKeyOverride,
        string? ModelIdOverride,
        string ApprovalPolicy,
        string PluginBindingsJson,
        string McpServerIdsJson,
        DateTimeOffset CreatedAt);

    private sealed record LlmEndpointDto(
        Guid Id,
        string Name,
        string BaseUrl,
        bool HasApiKey,
        string ModelId,
        bool IsDefault,
        DateTimeOffset CreatedAt);

    private sealed record DiscoverModelsDto(IReadOnlyList<string> Models);

    private sealed record RoomBotSummaryDto(Guid Id, string Name, int DisplayOrder);

    private sealed record RoomDto(
        Guid Id,
        string Name,
        int MaxConsecutiveTurns,
        DateTimeOffset CreatedAt,
        IReadOnlyList<RoomBotSummaryDto> Bots);

    private sealed record ChatMessageDto(
        Guid Id,
        Guid ChatRoomId,
        string Role,
        Guid? BotDefinitionId,
        string SenderName,
        string Content,
        DateTimeOffset CreatedAt);

    private sealed record PendingApprovalDto(
        Guid Id,
        Guid ChatRoomId,
        Guid? BotDefinitionId,
        string BotName,
        string Title,
        string Rationale,
        string Impact,
        string Status,
        string? Comment,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ResolvedAt);

    private sealed record PluginDto(
        Guid Id,
        string Name,
        string Kind,
        string EndpointOrCommand,
        bool IsEnabled,
        string ConfigJson,
        DateTimeOffset CreatedAt);
}
