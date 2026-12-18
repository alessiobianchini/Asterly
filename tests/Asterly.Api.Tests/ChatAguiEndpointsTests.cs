using Asterly.Api.Orchestration;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

public class ChatAguiEndpointsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PostChat_ValidRoom_StreamsAguiSseEventsAndSupportsCors()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Hello ", "from Researcher!"])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher please introduce yourself" })
        };
        request.Headers.Add("Origin", "http://localhost:5173");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var corsValues));
        Assert.Contains("http://localhost:5173", corsValues);

        var events = await ReadAllSseEventsAsync(response);

        var runStarted = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_STARTED");
        var threadId = runStarted.GetProperty("threadId").GetGuid();
        var runId = runStarted.GetProperty("runId").GetGuid();
        Assert.Equal(room.Id, threadId);
        Assert.NotEqual(Guid.Empty, runId);

        var msgStart = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_START");
        var messageId = msgStart.GetProperty("messageId").GetGuid();
        Assert.Equal("assistant", msgStart.GetProperty("role").GetString());
        Assert.Equal(researcher.Id, msgStart.GetProperty("botId").GetGuid());
        Assert.Equal("Researcher", msgStart.GetProperty("botName").GetString());
        Assert.False(string.IsNullOrWhiteSpace(msgStart.GetProperty("avatarIcon").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(msgStart.GetProperty("avatarColor").GetString()));

        var deltas = events
            .Where(e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_CONTENT")
            .ToList();
        Assert.Equal(2, deltas.Count);
        Assert.All(deltas, d => Assert.Equal(messageId, d.GetProperty("messageId").GetGuid()));
        Assert.Equal("Hello from Researcher!", string.Concat(deltas.Select(d => d.GetProperty("delta").GetString())));

        var msgEnd = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_END");
        Assert.Equal(messageId, msgEnd.GetProperty("messageId").GetGuid());
        // The final, saved text: lets the client replace what it streamed (e.g. after reasoning was stripped).
        Assert.Equal("Hello from Researcher!", msgEnd.GetProperty("content").GetString());

        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal(room.Id, runFinished.GetProperty("threadId").GetGuid());
        Assert.Equal(runId, runFinished.GetProperty("runId").GetGuid());
        Assert.Equal("Orchestrator finished", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostChat_WhenLlmFails_StreamsRunErrorEvent()
    {
        await using var fixture = new AguiTestFixture(new ThrowingChatClient());
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        using var response = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new
        {
            message = "@Researcher trigger failure"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var events = await ReadAllSseEventsAsync(response);
        var runError = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_ERROR");
        Assert.Contains("LLM endpoint unavailable", runError.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PostChat_EmptyMessage_ReturnsBadRequest()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(["DONE"]));
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        using var response = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new
        {
            message = "   "
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostStop_ActiveAndInactiveRun_CancelsStreamAndReturnsCancelledFlag()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowClient = new SlowStreamingChatClient(streamingStarted);

        await using var fixture = new AguiTestFixture(slowClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        // No active run yet -> cancelled: false
        var idleStopResp = await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, idleStopResp.StatusCode);
        var idleBody = await idleStopResp.Content.ReadFromJsonAsync<StopResponseDto>(JsonOptions);
        Assert.NotNull(idleBody);
        Assert.False(idleBody.Cancelled);

        // Start active run
        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopResp = await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
        var stopBody = await stopResp.Content.ReadFromJsonAsync<StopResponseDto>(JsonOptions);
        Assert.NotNull(stopBody);
        Assert.True(stopBody.Cancelled);

        var events = await ReadAllSseEventsAsync(chatResponse);
        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal("Cancelled", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostResolveApproval_PendingAndMissing_ResumesStreamOrReturnsNotFound()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Proposed critical plan."])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        // Non-existent approval -> 404 NotFound
        var missingResp = await client.PostAsJsonAsync($"/api/approvals/{Guid.NewGuid()}/resolve", new
        {
            approved = true,
            comment = "ok"
        });
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

        // Configure Researcher to require Always approval
        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        var updateBotResp = await client.PutAsJsonAsync($"/api/bots/{researcher.Id}", new
        {
            name = "Researcher",
            approvalPolicy = "Always"
        });
        Assert.Equal(HttpStatusCode.OK, updateBotResp.StatusCode);

        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher draft plan" })
        };
        using var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

        await using var stream = await chatResponse.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var events = new List<JsonElement>();
        Guid? approvalId = null;

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
            if (evt.GetProperty("type").GetString() == "CUSTOM" &&
                evt.GetProperty("name").GetString() == "APPROVAL_REQUIRED")
            {
                var value = evt.GetProperty("value");
                approvalId = value.GetProperty("approvalId").GetGuid();
                Assert.Equal(room.Id, value.GetProperty("roomId").GetGuid());
                Assert.Equal(researcher.Id, value.GetProperty("botId").GetGuid());
                Assert.Equal("Researcher", value.GetProperty("botName").GetString());
                Assert.False(string.IsNullOrWhiteSpace(value.GetProperty("title").GetString()));
                break;
            }
        }

        Assert.NotNull(approvalId);

        var resolveResp = await client.PostAsJsonAsync($"/api/approvals/{approvalId}/resolve", new
        {
            approved = true,
            comment = "Approved by integration test"
        });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
        }

        Assert.Contains(events, e =>
            e.GetProperty("type").GetString() == "CUSTOM" &&
            e.GetProperty("name").GetString() == "ORCHESTRATOR_STATUS" &&
            e.GetProperty("value").GetProperty("status").GetString() == "waiting_approval");

        var msgEnd = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_END");
        Assert.NotEqual(Guid.Empty, msgEnd.GetProperty("messageId").GetGuid());

        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal("Orchestrator finished", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostChat_ClientDisconnectDuringPendingApproval_PreservesPendingAndResumesOnResolve()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Proposed critical plan after refresh."])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        var updateBotResp = await client.PutAsJsonAsync($"/api/bots/{researcher.Id}", new
        {
            name = "Researcher",
            approvalPolicy = "Always"
        });
        Assert.Equal(HttpStatusCode.OK, updateBotResp.StatusCode);

        using var sseCts = new CancellationTokenSource();
        Guid? approvalId = null;

        using (var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher draft plan" })
        })
        using (var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead, sseCts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

            await using var stream = await chatResponse.Content.ReadAsStreamAsync(sseCts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (await ReadNextSseEventAsync(reader) is { } evt)
            {
                if (evt.GetProperty("type").GetString() == "CUSTOM" &&
                    evt.GetProperty("name").GetString() == "APPROVAL_REQUIRED")
                {
                    approvalId = evt.GetProperty("value").GetProperty("approvalId").GetGuid();
                    break;
                }
            }

            // Simulate browser refresh / SSE HTTP disconnect while approval is pending.
            sseCts.Cancel();
        }

        Assert.NotNull(approvalId);
        await Task.Delay(100);

        var approvalsBeforeResolve = await client.GetFromJsonAsync<List<ApprovalDto>>(
            $"/api/rooms/{room.Id}/approvals",
            JsonOptions);
        Assert.NotNull(approvalsBeforeResolve);
        var pending = Assert.Single(approvalsBeforeResolve, a => a.Id == approvalId.Value);
        Assert.Equal("Pending", pending.Status);

        var resolveResp = await client.PostAsJsonAsync($"/api/approvals/{approvalId}/resolve", new
        {
            approved = true,
            comment = "Approved after browser refresh"
        });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);

        List<ChatMessageDto>? messages = null;
        for (var i = 0; i < 40; i++)
        {
            messages = await client.GetFromJsonAsync<List<ChatMessageDto>>(
                $"/api/rooms/{room.Id}/messages",
                JsonOptions);
            if (messages?.Any(m => m.Role == "assistant" && m.Content == "Proposed critical plan after refresh.") == true)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(messages);
        Assert.Contains(messages, m =>
            m.Role == "assistant" &&
            m.SenderName == "Researcher" &&
            m.Content == "Proposed critical plan after refresh.");
    }

    private static async Task<List<JsonElement>> ReadAllSseEventsAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var events = new List<JsonElement>();

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
        }

        return events;
    }

    private static async Task<JsonElement?> ReadNextSseEventAsync(StreamReader reader)
    {
        var dataLines = new List<string>();

        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
            {
                if (dataLines.Count == 0)
                {
                    return null;
                }

                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines.Add(line["data:".Length..].TrimStart());
            }
        }

        var json = string.Join('\n', dataLines);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("done", null)]
    [InlineData("failed", "tool boom")]
    [InlineData("refused", "blocked by policy")]
    public void MapToAguiPayload_ToolCallEnd_CarriesStatusAndError(string status, string? error)
    {
        var evt = new Asterly.Api.Orchestration.ToolCallEndEvent(
            Guid.NewGuid(), Guid.NewGuid(), "call-1", "explode", DateTimeOffset.UtcNow, status, error);

        var payload = Asterly.Api.Endpoints.ChatAguiEndpoints.MapToAguiPayload(evt, Guid.NewGuid());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));

        Assert.Equal("TOOL_CALL_END", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("explode", json.RootElement.GetProperty("toolCallName").GetString());
        Assert.Equal(status, json.RootElement.GetProperty("status").GetString());
        Assert.Equal(error, json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void MapToAguiPayload_ToolCallEnd_CarriesRedactedArgumentsAndDuration()
    {
        var args = Asterly.Api.Orchestration.ToolCallArguments.Format(
            new Dictionary<string, object?> { ["command"] = "dir", ["token"] = "sk-secret-value" });
        var evt = new Asterly.Api.Orchestration.ToolCallEndEvent(
            Guid.NewGuid(), Guid.NewGuid(), "call-1", "terminal_exec", DateTimeOffset.UtcNow, "done", null,
            args.Json, args.Truncated, 1234);

        var payload = Asterly.Api.Endpoints.ChatAguiEndpoints.MapToAguiPayload(evt, Guid.NewGuid());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));

        var text = json.RootElement.GetProperty("arguments").GetString()!;
        Assert.Contains("dir", text);
        Assert.DoesNotContain("sk-secret-value", text);
        Assert.False(json.RootElement.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Equal(1234, json.RootElement.GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public void ToolCallArguments_CapsLongValuesAndMarksThemTruncated()
    {
        var args = Asterly.Api.Orchestration.ToolCallArguments.Format(
            new Dictionary<string, object?> { ["content"] = new string('x', 50_000) });

        Assert.True(args.Truncated);
        Assert.True(args.Json.Length <= Asterly.Api.Orchestration.ToolCallArguments.MaxLength);
    }

    [Fact]
    public async Task DeleteMessages_AlsoResetsRoomMemory()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        var roomId = Assert.Single(rooms!).Id;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var room = await db.ChatRooms.SingleAsync(r => r.Id == roomId);
            room.MemorySummary = "## Current goal\nOld memory";
            room.CompactedThroughCreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            room.MemoryUpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var before = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}", JsonOptions);
        Assert.Equal("## Current goal\nOld memory", before.GetProperty("memorySummary").GetString());

        var deleteResp = await client.DeleteAsync($"/api/rooms/{roomId}/messages");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var after = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}", JsonOptions);
        Assert.Equal(string.Empty, after.GetProperty("memorySummary").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("memoryUpdatedAt").ValueKind);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var cleared = await verifyDb.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
        Assert.Null(cleared.CompactedThroughCreatedAt);
    }

    [Fact]
    public async Task DeleteMessages_IsAudited()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{roomId}/messages")).StatusCode);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "room.history.cleared");
        Assert.Equal(roomId, entry.ChatRoomId);
        Assert.Equal("cleared", entry.Outcome);
    }

    [Fact]
    public async Task DeleteMessages_DuringActiveRun_WaitsForTheRunAndAuditsTheCancellation()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new AguiTestFixture(new SlowStreamingChatClient(streamingStarted));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.RoomMemoryChunks.Add(new RoomMemoryChunk { Id = Guid.NewGuid(), ChatRoomId = roomId, Content = "old fact" });
            db.PendingApprovals.Add(new PendingApproval { Id = Guid.NewGuid(), ChatRoomId = roomId, BotName = "Researcher", Title = "t" });
            await db.SaveChangesAsync();
        }

        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{roomId}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var chat = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{roomId}/messages")).StatusCode);

        // The clear waited for the run to end, so nothing is left to race the deletion.
        Assert.False((await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}/status", JsonOptions)).GetProperty("isRunning").GetBoolean());
        using var verify = fixture.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Empty(await verifyDb.RoomMemoryChunks.AsNoTracking().Where(c => c.ChatRoomId == roomId).ToListAsync());
        Assert.Empty(await verifyDb.PendingApprovals.AsNoTracking().Where(a => a.ChatRoomId == roomId).ToListAsync());
        var entry = await verifyDb.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "room.history.cleared");
        Assert.Equal("cancelled_active_run", entry.Outcome);
        Assert.NotNull(entry.RunId);
    }

    [Fact]
    public async Task ReplaceImport_DuringActiveRun_CancelsTheRunBeforeDeletingTheRooms()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new AguiTestFixture(new SlowStreamingChatClient(streamingStarted));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;

        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{roomId}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var chat = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var registry = fixture.Services.GetRequiredService<InMemoryRunRegistry>();
        Assert.True(registry.IsRunActive(roomId));

        using var import = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "replace",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                endpoints = Array.Empty<object>(),
                plugins = Array.Empty<object>(),
                bots = Array.Empty<object>(),
                rooms = Array.Empty<object>()
            }
        });

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.False(registry.IsRunActive(roomId));
    }

    [Fact]
    public async Task DeleteRoom_IsAudited()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{roomId}")).StatusCode);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "room.deleted");
        Assert.Equal(roomId, entry.ChatRoomId);
        Assert.Equal("deleted", entry.Outcome);
    }

    [Fact]
    public async Task UpdateRoom_ChangingAllowedFolders_IsAuditedOnceAndUnchangedWritesNothing()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        var widen = await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new { name = room.Name, allowedFoldersJson = "[\"C:\\\\\"]" });
        Assert.Equal(HttpStatusCode.OK, widen.StatusCode);
        var same = await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new { name = room.Name, allowedFoldersJson = "[\"C:\\\\\"]" });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "room.folders.changed");
        Assert.Equal(room.Id, entry.ChatRoomId);
        Assert.Contains("C:", entry.Detail);
    }

    [Fact]
    public async Task UpdateRoom_ChangingPluginBindings_IsAudited()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        var viaUpdate = await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new { name = room.Name, pluginBindingsJson = "[\"terminal-a\"]" });
        Assert.Equal(HttpStatusCode.OK, viaUpdate.StatusCode);
        var viaPlugins = await client.PutAsJsonAsync($"/api/rooms/{room.Id}/plugins", new { pluginIds = new[] { "terminal-a", "github-b" } });
        Assert.Equal(HttpStatusCode.OK, viaPlugins.StatusCode);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.Action == "room.plugins.changed").ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Detail.Contains("github-b"));
    }

    [Fact]
    public async Task CreateRoom_WithAllowedFolders_IsAudited()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/api/rooms", new { name = "scoped", allowedFoldersJson = "[\"D:/work\"]" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "room.folders.changed");
        Assert.Contains("work", entry.Detail);
    }

    [Fact]
    public async Task PostChat_MessageAboveTheLimit_Returns400AndStoresNothing()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;

        using var response = await client.PostAsJsonAsync($"/api/rooms/{roomId}/chat", new { message = "@Researcher " + new string('a', 100_000) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("error").GetString();
        Assert.Contains("too long", error);
        Assert.Contains("100000", error);
        var stored = await client.GetFromJsonAsync<List<JsonElement>>($"/api/rooms/{roomId}/messages", JsonOptions);
        Assert.Empty(stored!);
    }

    [Fact]
    public async Task PostChat_MessageExactlyAtTheLimit_IsAccepted()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new AguiTestFixture(new SlowStreamingChatClient(streamingStarted));
        using var client = fixture.CreateClient();
        var roomId = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!).Id;
        const string mention = "@Researcher ";

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{roomId}/chat")
        {
            Content = JsonContent.Create(new { message = mention + new string('a', 100_000 - mention.Length) })
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await client.PostAsync($"/api/rooms/{roomId}/stop", content: null);
    }

    [Fact]
    public async Task PostChat_WhileRunIsActive_QueuesTheMessageUnlessReplaceIsRequested()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new AguiTestFixture(new SlowStreamingChatClient(streamingStarted));
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A second message while the run is active is stored and queued, the running run is untouched (issue 375).
        using var queued = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new { message = "@Researcher from tab 2" });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        var queuedBody = await queued.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.True(queuedBody.GetProperty("queued").GetBoolean());
        var queuedId = queuedBody.GetProperty("messageId").GetGuid();
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{room.Id}/messages", JsonOptions);
        Assert.Contains(history.EnumerateArray(), m => m.GetProperty("id").GetGuid() == queuedId);
        Assert.True((await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{room.Id}/status", JsonOptions)).GetProperty("isRunning").GetBoolean());

        // Explicit replace: the old run ends as Cancelled and the new one starts.
        using var replaceRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher replace", replaceActiveRun = true })
        };
        using var replaced = await client.SendAsync(replaceRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var firstEvents = await ReadAllSseEventsAsync(first);
        Assert.Equal("Cancelled", Assert.Single(firstEvents, e => e.GetProperty("type").GetString() == "RUN_FINISHED").GetProperty("reason").GetString());

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    [Fact]
    public async Task PostChat_WhileRunIsActive_QueuedMessageReachesTheNextTurn()
    {
        var client0 = new GatedChatClient();
        await using var fixture = new AguiTestFixture(client0);
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher start" })
        };
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead);
        await client0.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var queued = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new { message = "steer-me-to-the-left" });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);

        client0.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        Assert.True(client0.StreamingCalls.Count >= 2, "the queued message should trigger another turn");
        Assert.Contains("steer-me-to-the-left", string.Join("\n", client0.StreamingCalls[1]));
        Assert.DoesNotContain("steer-me-to-the-left", string.Join("\n", client0.StreamingCalls[0]));
    }

    [Fact]
    public void MapToAguiPayload_RunEnd_CarriesTheQueuedMessagesItNeverRead()
    {
        var id = Guid.NewGuid();
        var finished = new RunFinishedEvent(Guid.NewGuid(), "Approval rejected", 1, DateTimeOffset.UtcNow);
        var failed = new RunErrorEvent(Guid.NewGuid(), "boom", DateTimeOffset.UtcNow);

        var finishedJson = JsonSerializer.Serialize(Asterly.Api.Endpoints.ChatAguiEndpoints.MapToAguiPayload(finished, Guid.NewGuid(), [id]), JsonOptions);
        var errorJson = JsonSerializer.Serialize(Asterly.Api.Endpoints.ChatAguiEndpoints.MapToAguiPayload(failed, Guid.NewGuid(), [id]), JsonOptions);

        Assert.Contains($"\"unreadQueuedMessageIds\":[\"{id}\"]", finishedJson, StringComparison.Ordinal);
        Assert.Contains($"\"unreadQueuedMessageIds\":[\"{id}\"]", errorJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostChat_QueuedDuringADirectChat_GetsAnotherTurn()
    {
        var gated = new GatedChatClient();
        await using var fixture = new AguiTestFixture(gated);
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);
        var botId = Assert.Single(room.Bots, b => b.Name == "Researcher").Id;
        using var created = await client.PostAsync($"/api/rooms/direct/{botId}", content: null);
        var direct = await created.Content.ReadFromJsonAsync<RoomDto>(JsonOptions);

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{direct!.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "first question" })
        };
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead);
        await gated.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queued = await client.PostAsJsonAsync($"/api/rooms/{direct.Id}/chat", new { message = "DIRECT-QUEUED follow-up" });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        gated.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        Assert.True(gated.StreamingCalls.Count >= 2, "the queued message must get its own turn, even with a turn cap of 1");
        Assert.Contains("DIRECT-QUEUED follow-up", string.Join("\n", gated.StreamingCalls[1]));
    }

    [Fact]
    public async Task PostChat_QueuedMessageMentioningTheBotThatJustSpoke_GetsAnotherTurn()
    {
        var gated = new GatedChatClient();
        await using var fixture = new AguiTestFixture(gated);
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher first" })
        };
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead);
        await gated.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queued = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new { message = "@Researcher SECOND-QUEUED" });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        gated.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        Assert.True(gated.StreamingCalls.Count >= 2, "a queued mention of the last speaker must not be ignored");
        Assert.Contains("SECOND-QUEUED", string.Join("\n", gated.StreamingCalls[1]));
    }

    [Fact]
    public async Task PutRoomRules_DuringActiveRun_AuditEntryCarriesThatRunId()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new AguiTestFixture(new SlowStreamingChatClient(streamingStarted));
        using var client = fixture.CreateClient();
        var room = Assert.Single((await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!);

        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var chat = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await chat.Content.ReadAsStreamAsync());
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null && !line.StartsWith("data:", StringComparison.Ordinal))
        {
        }

        var runStarted = JsonSerializer.Deserialize<JsonElement>(line!["data:".Length..], JsonOptions);
        Assert.Equal("RUN_STARTED", runStarted.GetProperty("type").GetString());
        var runId = runStarted.GetProperty("runId").GetGuid();
        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new { name = room.Name, rules = "Changed during the run." });
        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
        for (var i = 0; i < 50 && (await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{room.Id}/status", JsonOptions)).GetProperty("isRunning").GetBoolean(); i++)
        {
            await Task.Delay(100);
        }

        await client.PutAsJsonAsync($"/api/rooms/{room.Id}", new { name = room.Name, rules = "Changed with no run." });

        var entries = await client.GetFromJsonAsync<List<JsonElement>>($"/api/audit?roomId={room.Id}", JsonOptions);
        var changes = entries!.Where(e => e.GetProperty("action").GetString() == "room.instructions_changed").ToList();
        Assert.Equal(runId, changes.Single(e => e.GetProperty("detail").GetString() == "Changed during the run.").GetProperty("runId").GetGuid());
        Assert.Equal(JsonValueKind.Null, changes.Single(e => e.GetProperty("detail").GetString() == "Changed with no run.").GetProperty("runId").ValueKind);
    }

    private sealed class AguiTestFixture : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly WebApplicationFactory<Program> _factory;

        public AguiTestFixture(IChatClient chatClient)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-agui-test-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<ILlmClientFactory>();
                        services.AddSingleton<ILlmClientFactory>(new StubLlmClientFactory(chatClient));
                    });
                });
        }

        public HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

        public IServiceProvider Services => _factory.Services;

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

    private sealed class StubLlmClientFactory(IChatClient chatClient) : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => chatClient;
    }

    private sealed class ScriptedChatClient(
        IEnumerable<string> selectorResponses,
        Dictionary<string, Queue<string>>? botResponses = null) : IChatClient
    {
        private readonly Queue<string> _selectorQueue = new(selectorResponses);
        private readonly Dictionary<string, Queue<string>> _botResponses = botResponses ?? [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = _selectorQueue.Count > 0 ? _selectorQueue.Dequeue() : "DONE";
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, next)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var botName = ExtractBotName(options?.Instructions);

            if (botName != null && _botResponses.TryGetValue(botName, out var chunks) && chunks.Count > 0)
            {
                while (chunks.Count > 0)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, chunks.Dequeue());
                    await Task.Yield();
                }

                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private static string? ExtractBotName(string? instructions)
        {
            if (string.IsNullOrWhiteSpace(instructions))
            {
                return null;
            }

            const string prefix = "You are ";
            var idx = instructions.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
            {
                return null;
            }

            var rest = instructions[(idx + prefix.Length)..];
            var commaOrDot = rest.IndexOfAny(['.', ',']);
            return commaOrDot > 0 ? rest[..commaOrDot].Trim() : rest.Trim();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SlowStreamingChatClient(TaskCompletionSource streamingStarted) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "DONE")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            streamingStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "never reached");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class GatedChatClient : IChatClient
    {
        private int _selectorCalls;
        public TaskCompletionSource FirstTurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<List<string>> StreamingCalls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // The first selection (after the first turn) picks the bot again, later ones end the run.
            var next = Interlocked.Increment(ref _selectorCalls) == 1 ? "Researcher" : "DONE";
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, next)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = messages.Select(m => m.Text).ToList();
            bool isFirst;
            lock (StreamingCalls)
            {
                StreamingCalls.Add(call);
                isFirst = StreamingCalls.Count == 1;
            }

            if (isFirst)
            {
                FirstTurnStarted.TrySetResult();
                await ReleaseFirstTurn.Task.WaitAsync(cancellationToken);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM endpoint unavailable");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM endpoint unavailable");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed record RoomBotSummaryDto(Guid Id, string Name, int DisplayOrder);
    private sealed record RoomDto(Guid Id, string Name, int MaxConsecutiveTurns, IReadOnlyList<RoomBotSummaryDto> Bots);
    private sealed record StopResponseDto(bool Cancelled);
    private sealed record ApprovalDto(Guid Id, string Status);
    private sealed record ChatMessageDto(Guid Id, string Role, string SenderName, string Content);
}
