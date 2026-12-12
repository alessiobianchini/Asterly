using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Asterly.Api.Agents;
using Asterly.Api.Agents.Providers;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Tests;

public class MultiProviderLlmTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void Factory_CreatesAndCachesClientsPerProviderAndConfig()
    {
        var factory = new MultiProviderLlmClientFactory(new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        var anthropic = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "claude",
            Provider = LlmProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            ApiKey = "ant-key",
            ModelId = "claude-sonnet-4-20250514"
        };

        var gemini = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "gemini",
            Provider = LlmProviderKind.GoogleGemini,
            BaseUrl = "https://generativelanguage.googleapis.com",
            ApiKey = "gem-key",
            ModelId = "gemini-2.5-flash"
        };

        var azure = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "azure",
            Provider = LlmProviderKind.AzureOpenAI,
            BaseUrl = "https://contoso.openai.azure.com",
            ApiKey = "az-key",
            ModelId = "gpt-4o",
            ApiVersion = "2024-10-21"
        };

        var ollama = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "ollama",
            Provider = LlmProviderKind.Ollama,
            BaseUrl = "http://localhost:11434",
            ApiKey = string.Empty,
            ModelId = "llama3.2"
        };

        var c1 = factory.CreateClient(anthropic);
        var c1Cached = factory.CreateClient(anthropic);
        Assert.Same(c1, c1Cached);
        Assert.IsType<AnthropicChatClient>(c1);

        Assert.IsType<GoogleGeminiChatClient>(factory.CreateClient(gemini));
        Assert.IsType<AzureOpenAiChatClient>(factory.CreateClient(azure));
        Assert.IsType<OllamaChatClient>(factory.CreateClient(ollama));
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task OpenAiCompatibleClient_UsesFactoryHttpClient_WithoutSdkRetries_AndExposesRetryAfter()
    {
        var calls = 0;
        var handler = new RecordingHandler(_ =>
        {
            Interlocked.Increment(ref calls);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"rate limited"}}""", Encoding.UTF8, "application/json")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return Task.FromResult(response);
        });
        var factory = new MultiProviderLlmClientFactory(new SingleHandlerHttpClientFactory(handler));
        var client = factory.CreateClient(new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "compat",
            Provider = LlmProviderKind.OpenAiCompatible,
            BaseUrl = "https://llm.example.test/v1",
            ApiKey = "k",
            ModelId = "m"
        });

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Hi")]))
            {
            }
        });

        // One request: the SDK's own retry policy is off, so retries are counted and bounded by the orchestrator only.
        Assert.Equal(1, calls);
        var failure = Asterly.Api.Orchestration.LlmResilience.Classify(ex);
        Assert.NotNull(failure);
        Assert.Equal(429, failure.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), failure.RetryAfter);
    }

    [Fact]
    public async Task CustomProviderClient_HttpError_CarriesStatusAndRetryAfter()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("overloaded") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return Task.FromResult(response);
        }));
        var client = new AnthropicChatClient(httpClient, "https://api.anthropic.com", "ant-secret", "claude-sonnet-4-20250514");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Hi")]))
            {
            }
        });

        var failure = Asterly.Api.Orchestration.LlmResilience.Classify(ex);
        Assert.NotNull(failure);
        Assert.Equal(503, failure.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(3), failure.RetryAfter);
    }

    [Fact]
    public async Task AnthropicChatClient_StreamsTextAndToolCalls()
    {
        string? capturedBody = null;
        string? capturedApiKey = null;
        string? capturedVersion = null;
        Uri? capturedUri = null;

        var sse = string.Join("\n", [
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hello \"}}",
            "",
            "event: content_block_start",
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"call_1\",\"name\":\"ping\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"host\\\":\\\"localhost\\\"}\"}}",
            "",
            "event: content_block_stop",
            "data: {\"type\":\"content_block_stop\",\"index\":1}",
            "",
            "event: message_stop",
            "data: {\"type\":\"message_stop\"}",
            ""
        ]);

        using var httpClient = new HttpClient(new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedApiKey = req.Headers.TryGetValues("x-api-key", out var k) ? k.FirstOrDefault() : null;
            capturedVersion = req.Headers.TryGetValues("anthropic-version", out var v) ? v.FirstOrDefault() : null;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }));

        var client = new AnthropicChatClient(httpClient, "https://api.anthropic.com", "ant-secret", "claude-sonnet-4-20250514");
        var tool = AIFunctionFactory.Create((string host) => host, "ping", "Ping host");
        var options = new ChatOptions { Instructions = "Be concise.", Tools = [tool] };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Hi")], options))
        {
            updates.Add(update);
        }

        Assert.Equal("https://api.anthropic.com/v1/messages", capturedUri?.ToString());
        Assert.Equal("ant-secret", capturedApiKey);
        Assert.Equal("2023-06-01", capturedVersion);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"system\":\"Be concise.\"", capturedBody);
        Assert.Contains("\"input_schema\"", capturedBody);

        Assert.Equal("Hello ", string.Concat(updates.Select(u => u.Text)));
        var toolCall = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("call_1", toolCall.CallId);
        Assert.Equal("ping", toolCall.Name);
        Assert.Equal("localhost", toolCall.Arguments?["host"]?.ToString());
    }

    [Fact]
    public async Task GoogleGeminiChatClient_StreamsTextAndFunctionCall()
    {
        string? capturedKey = null;
        string? capturedBody = null;
        Uri? capturedUri = null;

        var sse = string.Join("\n", [
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Gemini reply\"}]}}]}",
            "",
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"lookup\",\"args\":{\"id\":\"42\"}}}]}}]}",
            ""
        ]);

        using var httpClient = new HttpClient(new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedKey = req.Headers.TryGetValues("x-goog-api-key", out var k) ? k.FirstOrDefault() : null;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }));

        var client = new GoogleGeminiChatClient(httpClient, "https://generativelanguage.googleapis.com", "gem-secret", "gemini-2.5-flash");
        var tool = AIFunctionFactory.Create((string id) => id, "lookup", "Lookup item");
        var options = new ChatOptions { Instructions = "System prompt", Tools = [tool] };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Test")], options))
        {
            updates.Add(update);
        }

        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse", capturedUri?.ToString());
        Assert.Equal("gem-secret", capturedKey);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"systemInstruction\"", capturedBody);
        Assert.Contains("\"functionDeclarations\"", capturedBody);

        Assert.Equal("Gemini reply", string.Concat(updates.Select(u => u.Text)));
        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("lookup", call.Name);
        Assert.Equal("42", call.Arguments?["id"]?.ToString());
    }

    [Fact]
    public async Task AzureOpenAiChatClient_StreamsTextAndToolCalls()
    {
        string? capturedKey = null;
        Uri? capturedUri = null;

        var sse = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"Azure ok\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"az_1\",\"function\":{\"name\":\"status\",\"arguments\":\"{\\\"env\\\":\\\"prod\\\"}\"}}]}}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        using var httpClient = new HttpClient(new RecordingHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            }), req =>
            {
                capturedUri = req.RequestUri;
                capturedKey = req.Headers.TryGetValues("api-key", out var k) ? k.FirstOrDefault() : null;
            }));

        var client = new AzureOpenAiChatClient(httpClient, "https://contoso.openai.azure.com", "az-secret", "gpt-4o", "2024-10-21");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Check")]))
        {
            updates.Add(update);
        }

        Assert.Equal("https://contoso.openai.azure.com/openai/deployments/gpt-4o/chat/completions?api-version=2024-10-21", capturedUri?.ToString());
        Assert.Equal("az-secret", capturedKey);
        Assert.Equal("Azure ok", string.Concat(updates.Select(u => u.Text)));
        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("az_1", call.CallId);
        Assert.Equal("status", call.Name);
        Assert.Equal("prod", call.Arguments?["env"]?.ToString());
    }

    [Fact]
    public async Task OllamaChatClient_StreamsNdjsonAndToolCalls()
    {
        Uri? capturedUri = null;
        var ndjson = string.Join("\n", [
            "{\"message\":{\"role\":\"assistant\",\"content\":\"Local \"}}",
            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"disk\",\"arguments\":{\"path\":\"/\"}}}]}}",
            "{\"done\":true}"
        ]);

        using var httpClient = new HttpClient(new RecordingHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
            }), req => capturedUri = req.RequestUri));

        var client = new OllamaChatClient(httpClient, "http://localhost:11434", null, "llama3.2");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "Disk?")]))
        {
            updates.Add(update);
        }

        Assert.Equal("http://localhost:11434/api/chat", capturedUri?.ToString());
        Assert.Equal("Local ", string.Concat(updates.Select(u => u.Text)));
        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("disk", call.Name);
        Assert.Equal("/", call.Arguments?["path"]?.ToString());
    }

    [Fact]
    public async Task AnthropicChatClient_CoalescesConsecutiveSameRoleMessages_AndNormalizesBaseUrl()
    {
        string? capturedBody = null;
        Uri? capturedUri = null;

        using var httpClient = new HttpClient(new RecordingHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"content":[{"type":"text","text":"Merged ok"}]}""", Encoding.UTF8, "application/json")
            };
        }));

        var client = new AnthropicChatClient(httpClient, "https://api.anthropic.com/v1/", "ant-secret", "claude-sonnet-4-20250514");
        var response = await client.GetResponseAsync([
            new AiChatMessage(ChatRole.User, "First user"),
            new AiChatMessage(ChatRole.User, "Second user")
        ]);

        Assert.Equal("https://api.anthropic.com/v1/messages", capturedUri?.ToString());
        Assert.Equal("Merged ok", response.Text);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(1, messages.GetArrayLength());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal(2, messages[0].GetProperty("content").GetArrayLength());
    }

    [Fact]
    public async Task AzureOpenAi_DiscoverModels_FallsBackToModelsWhenDeploymentsReturns404()
    {
        var handler = new RecordingHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/openai/deployments"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (url.Contains("/openai/models"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"gpt-4o-fallback"}]}""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });

        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "azure-fallback",
            provider = "AzureOpenAI",
            baseUrl = "https://contoso.openai.azure.com/openai",
            apiKey = "az-key",
            modelId = "gpt-4o",
            apiVersion = "2024-10-21",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var id = created.GetProperty("id").GetGuid();

        var discoverResp = await client.PostAsync($"/api/endpoints/{id}/discover-models", content: null);
        Assert.Equal(HttpStatusCode.OK, discoverResp.StatusCode);
        var discovered = await discoverResp.Content.ReadFromJsonAsync<DiscoverModelsDto>(JsonOptions);
        Assert.NotNull(discovered);
        Assert.Contains(expected: "gpt-4o-fallback", discovered.Models);
    }

    [Fact]
    public async Task RoomsApi_UpdatePlugins_PersistsPluginBindings()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var roomId = rooms[0].GetProperty("id").GetGuid();

        var pluginId = Guid.NewGuid().ToString();
        var putResp = await client.PutAsJsonAsync($"/api/rooms/{roomId}/plugins", new
        {
            pluginIds = new[] { pluginId, pluginId }
        });
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        var updated = await putResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var bindingsJson = updated.GetProperty("pluginBindingsJson").GetString();
        Assert.NotNull(bindingsJson);
        Assert.Contains(pluginId, bindingsJson);
    }

    [Fact]
    public async Task RoomsApi_DirectBotRoom_IsIdempotent()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var bots = await client.GetFromJsonAsync<List<JsonElement>>("/api/bots", JsonOptions);
        Assert.NotNull(bots);
        var botId = bots[0].GetProperty("id").GetGuid();
        var botName = bots[0].GetProperty("name").GetString();

        var firstResp = await client.PostAsync($"/api/rooms/direct/{botId}", content: null);
        Assert.Equal(HttpStatusCode.Created, firstResp.StatusCode);
        var first = await firstResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.True(first.GetProperty("isDirect").GetBoolean());
        Assert.Equal(botId, first.GetProperty("directBotId").GetGuid());
        Assert.Equal(botName, first.GetProperty("name").GetString());

        var secondResp = await client.PostAsync($"/api/rooms/direct/{botId}", content: null);
        Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);
        var second = await secondResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task BotsApi_RenameAndDelete_SyncsAndCleansUpDirectRoom_AndValidatesJsonBindings()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        // Invalid PluginBindingsJson rejected
        var invalidBotResp = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "BadBot",
            pluginBindingsJson = "{not-an-array}"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidBotResp.StatusCode);

        // Invalid ConfigJson on plugin rejected
        var invalidPluginResp = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "bad-plugin",
            kind = "MCP",
            configJson = "not-json"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidPluginResp.StatusCode);

        // Create bot and open its direct room
        var botResp = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "TempHelper",
            roleDescription = "Helper"
        });
        Assert.Equal(HttpStatusCode.Created, botResp.StatusCode);
        var bot = await botResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var botId = bot.GetProperty("id").GetGuid();

        var directResp = await client.PostAsync($"/api/rooms/direct/{botId}", content: null);
        Assert.Equal(HttpStatusCode.Created, directResp.StatusCode);
        var directId = (await directResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        // Rename bot -> direct room name updates
        var putResp = await client.PutAsJsonAsync($"/api/bots/{botId}", new
        {
            name = "RenamedHelper"
        });
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        var directAfterRename = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{directId}", JsonOptions);
        Assert.Equal("RenamedHelper", directAfterRename.GetProperty("name").GetString());

        // Delete bot -> direct room is cleaned up
        var delResp = await client.DeleteAsync($"/api/bots/{botId}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        var directAfterDelete = await client.GetAsync($"/api/rooms/{directId}");
        Assert.Equal(HttpStatusCode.NotFound, directAfterDelete.StatusCode);
    }

    [Fact]
    public async Task ApiResponsesAndExport_NeverLeakSecretsUnlessIncludeSecretsIsSet()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        const string endpointKey = "sk-endpoint-secret-123";
        const string botKey = "sk-bot-override-secret-456";
        const string pluginToken = "ghp_plugin_secret_789";

        var epResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "secret-ep",
            provider = "OpenAiCompatible",
            baseUrl = "https://llm.example.com/v1",
            apiKey = endpointKey,
            modelId = "m1",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, epResp.StatusCode);
        var epId = (await epResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        var botResp = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "SecretBot",
            roleDescription = "role",
            systemPrompt = "You are SecretBot.",
            apiKeyOverride = botKey
        });
        Assert.Equal(HttpStatusCode.Created, botResp.StatusCode);
        var botId = (await botResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        var pluginResp = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "GitHubSecret",
            kind = "builtin:github",
            endpointOrCommand = "https://api.github.com",
            isEnabled = true,
            configJson = $$"""{"owner":"acme","repo":"maf","token":"{{pluginToken}}"}"""
        });
        Assert.Equal(HttpStatusCode.Created, pluginResp.StatusCode);
        var pluginId = (await pluginResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        string[] urls =
        [
            "/api/endpoints", $"/api/endpoints/{epId}",
            "/api/bots", $"/api/bots/{botId}",
            "/api/plugins", $"/api/plugins/{pluginId}",
            "/api/settings/export", "/api/settings/export?includeSecrets=false"
        ];
        foreach (var url in urls)
        {
            var raw = await client.GetStringAsync(url);
            Assert.DoesNotContain(endpointKey, raw);
            Assert.DoesNotContain(botKey, raw);
            Assert.DoesNotContain(pluginToken, raw);
        }

        var fullExport = await client.GetStringAsync("/api/settings/export?includeSecrets=true");
        Assert.Contains(endpointKey, fullExport);
        Assert.Contains(botKey, fullExport);
        Assert.Contains(pluginToken, fullExport);
    }

    [Fact]
    public async Task ApprovalsApi_ListsApprovalsAcrossRooms_FilteredByStatusOldestFirst()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var roomA = (await (await client.PostAsJsonAsync("/api/rooms", new { name = "room-a" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
        var roomB = (await (await client.PostAsJsonAsync("/api/rooms", new { name = "room-b" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        var now = DateTimeOffset.UtcNow;
        PendingApproval Make(Guid roomId, string status, int minutesAgo) => new()
        {
            Id = Guid.NewGuid(),
            ChatRoomId = roomId,
            BotName = "Deployer",
            Title = $"{status}-{minutesAgo}",
            Rationale = "r",
            Impact = "i",
            Status = status,
            CreatedAt = now.AddMinutes(-minutesAgo)
        };

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.PendingApprovals.AddRange(
                Make(roomB, "Pending", 1),
                Make(roomA, "Pending", 5),
                Make(roomA, "Approved", 10));
            await db.SaveChangesAsync();
        }

        var pending = await client.GetFromJsonAsync<List<JsonElement>>("/api/approvals?status=Pending", JsonOptions);
        Assert.NotNull(pending);
        Assert.Equal(["Pending-5", "Pending-1"], pending.Select(a => a.GetProperty("title").GetString()));
        Assert.Equal([roomA, roomB], pending.Select(a => a.GetProperty("chatRoomId").GetGuid()));

        var all = await client.GetFromJsonAsync<List<JsonElement>>("/api/approvals", JsonOptions);
        Assert.Equal(3, all!.Count);
    }

    [Fact]
    public async Task AuditApi_ListsNewestFirst_FiltersByRoom_ClampsLimit_AndSurvivesRoomDeletion()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var roomId = (await (await client.PostAsJsonAsync("/api/rooms", new { name = "audited" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
        var otherRoomId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.AuditEntries.AddRange(
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-3), Action = "tool.call", ChatRoomId = roomId, Target = "old", Outcome = "done", Detail = "{}" },
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-1), Action = "approval.resolved", ChatRoomId = roomId, Target = "new", Outcome = "Approved", Detail = "" },
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-2), Action = "tool.call", ChatRoomId = otherRoomId, Target = "other", Outcome = "done", Detail = "{}" });
            await db.SaveChangesAsync();
        }

        var all = await client.GetFromJsonAsync<List<JsonElement>>("/api/audit", JsonOptions);
        Assert.Equal(["new", "other", "old"], all!.Select(e => e.GetProperty("target").GetString()));

        var limited = await client.GetFromJsonAsync<List<JsonElement>>("/api/audit?limit=0", JsonOptions);
        Assert.Single(limited!);

        // Append-only: deleting the room keeps its audit trail.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{roomId}")).StatusCode);
        var forRoom = await client.GetFromJsonAsync<List<JsonElement>>($"/api/audit?roomId={roomId}", JsonOptions);
        // The audit trail outlives the room and now also records the deletion itself (newest first).
        Assert.Equal(["audited", "new", "old"], forRoom!.Select(e => e.GetProperty("target").GetString()));
        Assert.Equal("room.deleted", forRoom![0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task AuditApi_FiltersByRunId_AndReturnsIt()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.AuditEntries.AddRange(
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-3), Action = "tool.call", RunId = runA, Target = "a1", Outcome = "done", Detail = "{}" },
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-2), Action = "run.limit_reached", RunId = runA, Target = "a2", Outcome = "x", Detail = "{}" },
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now.AddMinutes(-1), Action = "tool.call", RunId = runB, Target = "b1", Outcome = "done", Detail = "{}" },
                new AuditEntry { Id = Guid.NewGuid(), CreatedAt = now, Action = "room.instructions_changed", Target = "none", Outcome = "updated", Detail = "x" });
            await db.SaveChangesAsync();
        }

        var forA = (await client.GetFromJsonAsync<List<JsonElement>>($"/api/audit?runId={runA}", JsonOptions))!;
        Assert.Equal(["a2", "a1"], forA.Select(e => e.GetProperty("target").GetString()));
        Assert.All(forA, e => Assert.Equal(runA, e.GetProperty("runId").GetGuid()));

        var all = await client.GetFromJsonAsync<List<JsonElement>>("/api/audit", JsonOptions);
        Assert.Equal(4, all!.Count);
        Assert.Equal(JsonValueKind.Null, all[0].GetProperty("runId").ValueKind);
    }

    [Theory]
    [InlineData(6, -2, "MaxTokensPerRun")]
    [InlineData(15, null, "10")]
    [InlineData(-1, null, "MaxConsecutiveTurns")]
    public async Task RoomsApi_RejectsTurnLimitsAboveTheGlobalCapAndTokenLimitsBelowMinusOne(int turns, int? tokens, string expectedInError)
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler, new Dictionary<string, string?>
        {
            ["Limits:MaxTurnsPerRun"] = "10",
            ["Limits:MaxTokensPerRun"] = "5000"
        });
        using var client = fixture.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/rooms", new { name = "limited", maxConsecutiveTurns = turns, maxTokensPerRun = tokens });
        Assert.Equal(HttpStatusCode.BadRequest, createResp.StatusCode);
        Assert.Contains(expectedInError, await createResp.Content.ReadAsStringAsync());

        var okResp = await client.PostAsJsonAsync("/api/rooms", new { name = "ok-room", maxConsecutiveTurns = 8, maxTokensPerRun = 4000 });
        Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
        var created = await okResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(4000, created.GetProperty("maxTokensPerRun").GetInt32());
        var roomId = created.GetProperty("id").GetGuid();

        var updateResp = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ok-room", maxConsecutiveTurns = turns, maxTokensPerRun = tokens });
        Assert.Equal(HttpStatusCode.BadRequest, updateResp.StatusCode);

        // A room may raise the budget above the global cap, 0 means unlimited, -1 resets it to inherit (stored as null).
        var raised = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ok-room", maxTokensPerRun = 9000 });
        Assert.Equal(9000, (await raised.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("maxTokensPerRun").GetInt32());
        var unlimited = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ok-room", maxTokensPerRun = 0 });
        Assert.Equal(0, (await unlimited.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("maxTokensPerRun").GetInt32());
        var resetResp = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ok-room", maxTokensPerRun = -1 });
        Assert.Equal(JsonValueKind.Null, (await resetResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("maxTokensPerRun").ValueKind);
    }

    [Fact]
    public async Task SettingsTransfer_RoundTripsRoomTokenBudget_AndAcceptsOldBundlesWithoutIt()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler, new Dictionary<string, string?>
        {
            ["Limits:MaxTokensPerRun"] = "5000"
        });
        using var client = fixture.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/rooms", new { name = "budgeted", maxTokensPerRun = 4000 })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/rooms", new { name = "kept", maxTokensPerRun = 3000 })).StatusCode);

        var export = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        var exportedRoom = export.GetProperty("rooms").EnumerateArray().First(r => r.GetProperty("name").GetString() == "budgeted");
        Assert.Equal(4000, exportedRoom.GetProperty("maxTokensPerRun").GetInt32());

        // Old bundles have no maxTokensPerRun: new rooms inherit (null), existing rooms keep their value.
        // A room value is an override and is not clamped to the global cap; 0 is unlimited.
        var importResp = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                rooms = new object[]
                {
                    new { name = "old-file-room", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "kept", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "new-budget", maxConsecutiveTurns = 4, maxTokensPerRun = 2500, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "over-cap", maxConsecutiveTurns = 4, maxTokensPerRun = 9000, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);

        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        JsonElement Budget(string name) => rooms!.First(r => r.GetProperty("name").GetString() == name).GetProperty("maxTokensPerRun");
        Assert.Equal(JsonValueKind.Null, Budget("old-file-room").ValueKind);
        Assert.Equal(3000, Budget("kept").GetInt32());
        Assert.Equal(2500, Budget("new-budget").GetInt32());
        Assert.Equal(9000, Budget("over-cap").GetInt32());
    }

    [Fact]
    public async Task EndpointsApi_TokenBudget_IsValidatedPersistedAndRoundTripsThroughSettingsTransfer()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var bad = await client.PostAsJsonAsync("/api/endpoints", new { name = "bad", baseUrl = "http://localhost:8000/v1", maxTokensPerRun = -2 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("MaxTokensPerRun", await bad.Content.ReadAsStringAsync());

        var created = await (await client.PostAsJsonAsync("/api/endpoints", new { name = "local-vllm", baseUrl = "http://localhost:8000/v1", maxTokensPerRun = 0 }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(0, created.GetProperty("maxTokensPerRun").GetInt64());
        var id = created.GetProperty("id").GetGuid();

        var inherit = await (await client.PostAsJsonAsync("/api/endpoints", new { name = "plain", baseUrl = "http://localhost:8001/v1" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(JsonValueKind.Null, inherit.GetProperty("maxTokensPerRun").ValueKind);

        // Omitted on update: kept. A positive value replaces it. -1 resets to inherit.
        var kept = await (await client.PutAsJsonAsync($"/api/endpoints/{id}", new { name = "local-vllm", baseUrl = "http://localhost:8000/v1" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(0, kept.GetProperty("maxTokensPerRun").GetInt64());
        var set = await (await client.PutAsJsonAsync($"/api/endpoints/{id}", new { name = "local-vllm", baseUrl = "http://localhost:8000/v1", maxTokensPerRun = 500000 }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(500000, set.GetProperty("maxTokensPerRun").GetInt64());

        var export = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        var exported = export.GetProperty("endpoints").EnumerateArray().First(e => e.GetProperty("name").GetString() == "local-vllm");
        Assert.Equal(500000, exported.GetProperty("maxTokensPerRun").GetInt64());

        // Bundles from before the field existed leave the stored value alone.
        var importResp = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                endpoints = new object[] { new { name = "local-vllm", provider = "OpenAiCompatible", baseUrl = "http://localhost:8000/v1", modelId = "m", isDefault = false } }
            }
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>($"/api/endpoints/{id}", JsonOptions);
        Assert.Equal(500000, after.GetProperty("maxTokensPerRun").GetInt64());

        var reset = await (await client.PutAsJsonAsync($"/api/endpoints/{id}", new { name = "local-vllm", baseUrl = "http://localhost:8000/v1", maxTokensPerRun = -1 }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("maxTokensPerRun").ValueKind);
    }

    [Fact]
    public async Task SettingsImport_ReplaceWithANoSecretsBundle_KeepsStoredCredentialsAndNeverStoresThePlaceholder()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();
        const string hook = "https://hooks.example.test/services/neutral-value";
        const string conn = "Data Source=db.example.test;User Id=reader;Password=neutral-pass";

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/endpoints", new { name = "keyed", baseUrl = "http://localhost:8000/v1", apiKey = "neutral-key" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/plugins", new { name = "hook", kind = "builtin:notifier", endpointOrCommand = hook, isEnabled = true, configJson = "{}" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/plugins", new { name = "sql", kind = "builtin:sql-readonly", endpointOrCommand = conn, isEnabled = true, configJson = "{}" })).StatusCode);

        var bundle = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "replace", bundle });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var full = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=true", JsonOptions);
        string Plugin(string name) => full.GetProperty("plugins").EnumerateArray().First(p => p.GetProperty("name").GetString() == name).GetProperty("endpointOrCommand").GetString()!;
        Assert.Equal(hook, Plugin("hook"));
        Assert.Equal(conn, Plugin("sql"));
        Assert.Equal("neutral-key", full.GetProperty("endpoints").EnumerateArray().First(e => e.GetProperty("name").GetString() == "keyed").GetProperty("apiKey").GetString());
    }

    [Fact]
    public async Task SettingsImport_ReplaceOfANameThatDidNotExist_StoresNoPlaceholderCredential()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var import = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "replace",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                plugins = new object[] { new { name = "sql", kind = "builtin:sql-readonly", endpointOrCommand = "Data Source=db.example.test;Password=***", isEnabled = true, configJson = "{}" } }
            }
        });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var full = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=true", JsonOptions);
        var stored = full.GetProperty("plugins").EnumerateArray().First().GetProperty("endpointOrCommand").GetString()!;
        Assert.DoesNotContain("***", stored);
    }

    [Fact]
    public async Task RoomsApi_Rules_PersistKeepClearAndAreValidated()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var created = await (await client.PostAsJsonAsync("/api/rooms", new { name = "ruled", rules = "  Answer in Italian.  " }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Answer in Italian.", created.GetProperty("rules").GetString());
        var roomId = created.GetProperty("id").GetGuid();

        // Omitted on update: kept.
        var kept = await (await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ruled-renamed" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Answer in Italian.", kept.GetProperty("rules").GetString());

        var tooLong = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ruled-renamed", rules = new string('x', 4001) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("4000", await tooLong.Content.ReadAsStringAsync());

        // Empty string clears them.
        var cleared = await (await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "ruled-renamed", rules = "" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(string.Empty, cleared.GetProperty("rules").GetString());

        var plain = await (await client.PostAsJsonAsync("/api/rooms", new { name = "unruled" })).Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(string.Empty, plain.GetProperty("rules").GetString());
    }

    [Fact]
    public async Task RoomsApi_ProjectContext_PersistsKeepClearAndIsAuditedSafely()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var created = await (await client.PostAsJsonAsync("/api/rooms", new
        {
            name = "project-room",
            projectContext = "  Stack: .NET 11.  "
        })).Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = created.GetProperty("id").GetGuid();
        Assert.Equal("Stack: .NET 11.", created.GetProperty("projectContext").GetString());

        var kept = await (await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "project-room" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Stack: .NET 11.", kept.GetProperty("projectContext").GetString());

        var tooLong = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new
        {
            name = "project-room",
            projectContext = new string('x', 4001)
        });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("4000", await tooLong.Content.ReadAsStringAsync());

        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new
        {
            name = "project-room",
            projectContext = "Uses api_key=project-secret-value."
        });
        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "project-room", projectContext = "" });

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == "room.instructions_changed" && a.ChatRoomId == roomId)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync();
        Assert.Equal(3, entries.Count);
        Assert.All(entries, entry => Assert.Equal("project-context", entry.Target));
        Assert.Equal("Stack: .NET 11.", entries[0].Detail);
        Assert.DoesNotContain("project-secret-value", entries[1].Detail);
        Assert.StartsWith("Uses api_key=***", entries[1].Detail);
        Assert.Equal("(cleared)", entries[2].Detail);
    }

    [Fact]
    public async Task RoomsApi_RulesChanges_AreAuditedRedactedAndTruncated()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        async Task<List<AuditEntry>> RulesAuditAsync(Guid roomId)
        {
            using var scope = fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            return (await db.AuditEntries.AsNoTracking()
                    .Where(a => a.Action == "room.instructions_changed" && a.ChatRoomId == roomId)
                    .ToListAsync())
                .OrderBy(a => a.CreatedAt)
                .ToList();
        }

        // Create with rules: audited.
        var roomId = (await (await client.PostAsJsonAsync("/api/rooms", new { name = "audited-rules", rules = "Answer in Italian." }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
        var entry = Assert.Single(await RulesAuditAsync(roomId));
        Assert.Equal("rules", entry.Target);
        Assert.Equal("updated", entry.Outcome);
        Assert.Equal("Answer in Italian.", entry.Detail);

        // Same text (also after trimming) or rules omitted: no new entry.
        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "audited-rules", rules = "  Answer in Italian.  " });
        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "audited-rules-renamed" });
        Assert.Single(await RulesAuditAsync(roomId));

        // Changed text with an embedded secret: redacted, first 200 characters only.
        var secretRules = "Deploy with api_key=supersecretvalue123 only.\n" + new string('x', 300);
        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "audited-rules", rules = secretRules });
        var changed = (await RulesAuditAsync(roomId))[^1];
        Assert.DoesNotContain("supersecretvalue123", changed.Detail);
        Assert.StartsWith("Deploy with api_key=***", changed.Detail);
        Assert.Equal(Asterly.Api.Plugins.SecretRedactor.Redact(secretRules[..200]), changed.Detail);

        // Cleared.
        await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "audited-rules", rules = "" });
        var all = await RulesAuditAsync(roomId);
        Assert.Equal(3, all.Count);
        Assert.Equal("(cleared)", all[^1].Detail);

        // Create without rules: nothing to audit.
        var plainId = (await (await client.PostAsJsonAsync("/api/rooms", new { name = "no-rules" }))
            .Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
        Assert.Empty(await RulesAuditAsync(plainId));
    }

    [Fact]
    public async Task SettingsTransfer_RoundTripsRoomRules_AndOldBundlesKeepThem()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/rooms", new { name = "ruled", rules = "Be brief." })).StatusCode);
        var export = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        Assert.Equal("Be brief.", export.GetProperty("rooms").EnumerateArray().First(r => r.GetProperty("name").GetString() == "ruled").GetProperty("rules").GetString());

        var import = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                rooms = new object[]
                {
                    new { name = "ruled", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "imported-ruled", maxConsecutiveTurns = 4, rules = "Use English.", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        string? RulesOf(string name) => rooms!.First(r => r.GetProperty("name").GetString() == name).GetProperty("rules").GetString();
        Assert.Equal("Be brief.", RulesOf("ruled"));
        Assert.Equal("Use English.", RulesOf("imported-ruled"));
    }

    [Fact]
    public async Task SettingsTransfer_RoundTripsProjectContext_AndOldBundlesKeepIt()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        await client.PostAsJsonAsync("/api/rooms", new { name = "projected", projectContext = "Stack: React." });
        var export = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        Assert.Equal(
            "Stack: React.",
            export.GetProperty("rooms").EnumerateArray().First(r => r.GetProperty("name").GetString() == "projected")
                .GetProperty("projectContext").GetString());

        var import = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                rooms = new object[]
                {
                    new { name = "projected", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "imported-project", maxConsecutiveTurns = 4, projectContext = "Run pnpm test.", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var rooms = await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions);
        string? ContextOf(string name) => rooms!.First(r => r.GetProperty("name").GetString() == name).GetProperty("projectContext").GetString();
        Assert.Equal("Stack: React.", ContextOf("projected"));
        Assert.Equal("Run pnpm test.", ContextOf("imported-project"));
    }

    [Fact]
    public async Task SettingsImport_AuditsRoomRulesOnlyWhenCreatedWithRulesOrChanged()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        Guid IdOf(List<JsonElement> rooms, string name) => rooms.First(r => r.GetProperty("name").GetString() == name).GetProperty("id").GetGuid();
        await client.PostAsJsonAsync("/api/rooms", new { name = "changed", rules = "Be brief." });
        await client.PostAsJsonAsync("/api/rooms", new { name = "same", rules = "Keep it." });
        await client.PostAsJsonAsync("/api/rooms", new { name = "omitted", rules = "Old bundle keeps me." });
        await client.PostAsJsonAsync("/api/rooms", new { name = "cleared", rules = "Remove me." });

        var import = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                rooms = new object[]
                {
                    new { name = "changed", maxConsecutiveTurns = 4, rules = "Use token=abcdef123456 in English.", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "same", maxConsecutiveTurns = 4, rules = "  Keep it.  ", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "omitted", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "cleared", maxConsecutiveTurns = 4, rules = "", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "new-ruled", maxConsecutiveTurns = 4, rules = "Imported rules.", botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() },
                    new { name = "new-plain", maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var rooms = (await client.GetFromJsonAsync<List<JsonElement>>("/api/rooms", JsonOptions))!;
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.Action == "room.instructions_changed").ToListAsync();
        List<string> DetailsOf(string name) => entries.Where(e => e.ChatRoomId == IdOf(rooms, name)).OrderBy(e => e.CreatedAt).Select(e => e.Detail).ToList();

        Assert.Equal(["Be brief.", "Use token=*** in English."], DetailsOf("changed"));
        Assert.Equal(["Keep it."], DetailsOf("same"));
        Assert.Equal(["Old bundle keeps me."], DetailsOf("omitted"));
        Assert.Equal(["Remove me.", "(cleared)"], DetailsOf("cleared"));
        Assert.Equal(["Imported rules."], DetailsOf("new-ruled"));
        Assert.Empty(DetailsOf("new-plain"));
        Assert.All(entries, e => Assert.Equal(("rules", "updated"), (e.Target, e.Outcome)));
    }

    [Fact]
    public async Task RoomsApi_CreateAndUpdate_PersistsMentionOnly()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/rooms", new { name = "mention-room", mentionOnly = true });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.True(created.GetProperty("mentionOnly").GetBoolean());
        var roomId = created.GetProperty("id").GetGuid();

        var fetched = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}", JsonOptions);
        Assert.True(fetched.GetProperty("mentionOnly").GetBoolean());

        // Omitting mentionOnly on update keeps the stored value.
        var keepResp = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "renamed" });
        Assert.True((await keepResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("mentionOnly").GetBoolean());

        var offResp = await client.PutAsJsonAsync($"/api/rooms/{roomId}", new { name = "renamed", mentionOnly = false });
        Assert.False((await offResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("mentionOnly").GetBoolean());
    }

    [Fact]
    public async Task SettingsTransfer_ExportAndImport_PreservesSecretsAndResolvesNames()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        // Create a custom endpoint with secret key and a plugin with token
        var epResp = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "claude-prod",
            provider = "Anthropic",
            baseUrl = "https://api.anthropic.com",
            apiKey = "sk-ant-supersecret",
            modelId = "claude-sonnet-4-20250514",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, epResp.StatusCode);

        // Export without secrets -> apiKey is omitted, plugin tokens redacted
        var exportRedacted = await client.GetFromJsonAsync<JsonElement>("/api/settings/export", JsonOptions);
        Assert.Equal(1, exportRedacted.GetProperty("schemaVersion").GetInt32());
        Assert.False(exportRedacted.GetProperty("includesSecrets").GetBoolean());
        var exportedEp = exportRedacted.GetProperty("endpoints").EnumerateArray()
            .First(e => e.GetProperty("name").GetString() == "claude-prod");
        Assert.True(exportedEp.GetProperty("apiKey").ValueKind == JsonValueKind.Null);

        // Export with secrets -> apiKey is included
        var exportFull = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=true", JsonOptions);
        Assert.True(exportFull.GetProperty("includesSecrets").GetBoolean());
        var exportedFullEp = exportFull.GetProperty("endpoints").EnumerateArray()
            .First(e => e.GetProperty("name").GetString() == "claude-prod");
        Assert.Equal("sk-ant-supersecret", exportedFullEp.GetProperty("apiKey").GetString());

        // Import redacted bundle in merge mode -> existing secret is preserved, new bot/room created
        var importBundle = new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.UtcNow,
            includesSecrets = false,
            endpoints = new[]
            {
                new
                {
                    name = "claude-prod",
                    provider = "Anthropic",
                    baseUrl = "https://api.anthropic.com",
                    apiKey = (string?)null,
                    modelId = "claude-sonnet-4-20250514",
                    apiVersion = (string?)null,
                    isDefault = false
                }
            },
            plugins = new[]
            {
                new
                {
                    name = "custom-mcp",
                    kind = "MCP",
                    endpointOrCommand = "https://mcp.example.com",
                    isEnabled = true,
                    configJson = "{}"
                }
            },
            bots = new[]
            {
                new
                {
                    name = "ImportedBot",
                    roleDescription = "Imported specialist",
                    systemPrompt = "You are imported.",
                    isEnabled = true,
                    avatarIcon = "Bot",
                    avatarColor = "#6366f1",
                    llmEndpointName = "claude-prod",
                    baseUrlOverride = (string?)null,
                    apiKeyOverride = (string?)null,
                    modelIdOverride = (string?)null,
                    approvalPolicy = "CriticalOnly",
                    pluginBindings = new[] { "custom-mcp" },
                    mcpServerIds = Array.Empty<string>()
                }
            },
            rooms = new[]
            {
                new
                {
                    name = "#imported-room",
                    maxConsecutiveTurns = 7,
                    botNames = new[] { "ImportedBot" },
                    pluginBindings = new[] { "custom-mcp" }
                }
            }
        };

        var importResp = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = importBundle
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        var importResult = await importResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(1, importResult.GetProperty("botsImported").GetInt32());
        Assert.Equal(1, importResult.GetProperty("roomsImported").GetInt32());

        // Verify endpoint secret was preserved (hasApiKey still true) and bot/room resolved references
        var endpointsAfter = await client.GetFromJsonAsync<List<JsonElement>>("/api/endpoints", JsonOptions);
        var claudeEp = Assert.Single(endpointsAfter!, e => e.GetProperty("name").GetString() == "claude-prod");
        Assert.True(claudeEp.GetProperty("hasApiKey").GetBoolean());

        var botsAfter = await client.GetFromJsonAsync<List<JsonElement>>("/api/bots", JsonOptions);
        var importedBot = Assert.Single(botsAfter!, b => b.GetProperty("name").GetString() == "ImportedBot");
        Assert.Equal(claudeEp.GetProperty("id").GetGuid(), importedBot.GetProperty("llmEndpointId").GetGuid());

        // Reject unsupported schemaVersion
        var badSchemaResp = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new { schemaVersion = 99 }
        });
        Assert.Equal(HttpStatusCode.BadRequest, badSchemaResp.StatusCode);

        // Replace mode cleans up orphaned direct rooms and enforces a single default endpoint
        var replaceResp = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "replace",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                endpoints = new[]
                {
                    new { name = "ep-1", provider = "OpenAiCompatible", baseUrl = "https://a.example/v1", apiKey = (string?)"k1", modelId = "m1", apiVersion = (string?)null, isDefault = true },
                    new { name = "ep-2", provider = "Ollama", baseUrl = "http://localhost:11434", apiKey = (string?)null, modelId = "llama3.2", apiVersion = (string?)null, isDefault = true }
                },
                plugins = Array.Empty<object>(),
                bots = new[]
                {
                    new { name = "SoloReplaced", roleDescription = "Replaced bot", systemPrompt = "Hi", isEnabled = true, avatarIcon = "Bot", avatarColor = "#6366f1", llmEndpointName = "ep-2", baseUrlOverride = (string?)null, apiKeyOverride = (string?)null, modelIdOverride = (string?)null, approvalPolicy = "None", pluginBindings = Array.Empty<string>(), mcpServerIds = Array.Empty<string>() }
                },
                rooms = new[]
                {
                    new { name = "#replaced-room", maxConsecutiveTurns = 4, botNames = new[] { "SoloReplaced" }, pluginBindings = Array.Empty<string>() }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, replaceResp.StatusCode);

        var replacedEndpoints = await client.GetFromJsonAsync<List<JsonElement>>("/api/endpoints", JsonOptions);
        Assert.NotNull(replacedEndpoints);
        Assert.Equal(2, replacedEndpoints.Count);
        Assert.Single(replacedEndpoints, e => e.GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task EndpointsApi_ProvidersAndDiscoverModels_WorkAcrossProviders()
    {
        var handler = new RecordingHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            string json = url switch
            {
                var u when u.Contains("/v1/models") => """{"data":[{"id":"claude-sonnet-4-20250514"},{"id":"claude-3-5-haiku-latest"}]}""",
                var u when u.Contains("/v1beta/models") => """{"models":[{"name":"models/gemini-2.5-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/embedding-001","supportedGenerationMethods":["embedContent"]}]}""",
                var u when u.Contains("/api/tags") => """{"models":[{"name":"llama3.2:latest"},{"name":"qwen2.5-coder:7b"}]}""",
                var u when u.Contains("/openai/deployments") => """{"data":[{"id":"gpt-4o-deploy"}]}""",
                _ => """{"data":[]}"""
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        await using var fixture = new TestApiFixture(handler);
        using var client = fixture.CreateClient();

        var providers = await client.GetFromJsonAsync<List<LlmProviderDescriptor>>("/api/endpoints/providers", JsonOptions);
        Assert.NotNull(providers);
        Assert.Equal(5, providers.Count);
        Assert.Contains(providers, p => p.Id == LlmProviderKind.Anthropic);
        Assert.Contains(providers, p => p.Id == LlmProviderKind.AzureOpenAI && p.RequiresApiVersion);
        Assert.Contains(providers, p => p.Id == LlmProviderKind.GoogleGemini);
        Assert.Contains(providers, p => p.Id == LlmProviderKind.Ollama && !p.RequiresApiKey);

        var cases = new[]
        {
            new { Name = "ant", Provider = "Anthropic", BaseUrl = "https://api.anthropic.com", ApiVersion = (string?)null, Expected = "claude-sonnet-4-20250514" },
            new { Name = "gem", Provider = "GoogleGemini", BaseUrl = "https://generativelanguage.googleapis.com", ApiVersion = (string?)null, Expected = "gemini-2.5-flash" },
            new { Name = "oll", Provider = "Ollama", BaseUrl = "http://localhost:11434", ApiVersion = (string?)null, Expected = "llama3.2:latest" },
            new { Name = "az", Provider = "AzureOpenAI", BaseUrl = "https://contoso.openai.azure.com", ApiVersion = (string?)"2024-10-21", Expected = "gpt-4o-deploy" }
        };

        foreach (var item in cases)
        {
            var createResp = await client.PostAsJsonAsync("/api/endpoints", new
            {
                name = item.Name,
                provider = item.Provider,
                baseUrl = item.BaseUrl,
                apiKey = "test-key",
                modelId = item.Expected,
                apiVersion = item.ApiVersion,
                isDefault = false
            });
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            var id = created.GetProperty("id").GetGuid();
            Assert.Equal(item.Provider, created.GetProperty("provider").GetString());

            var discoverResp = await client.PostAsync($"/api/endpoints/{id}/discover-models", content: null);
            Assert.Equal(HttpStatusCode.OK, discoverResp.StatusCode);
            var discovered = await discoverResp.Content.ReadFromJsonAsync<DiscoverModelsDto>(JsonOptions);
            Assert.NotNull(discovered);
            Assert.Contains(item.Expected, discovered.Models);
        }
    }

    private sealed record DiscoverModelsDto(List<string> Models);

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RecordingHandler(req => Task.FromResult(responder(req))));
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder,
        Action<HttpRequestMessage>? onRequest = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest?.Invoke(request);
            return responder(request);
        }
    }

    private sealed class TestApiFixture : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly HttpMessageHandler _handler;
        private readonly IReadOnlyDictionary<string, string?> _settings;

        public TestApiFixture(HttpMessageHandler handler, IReadOnlyDictionary<string, string?>? settings = null)
        {
            _handler = handler;
            _settings = settings ?? new Dictionary<string, string?>();
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();
        }

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            foreach (var (key, value) in _settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AsterlyDbContext>>();
                services.AddDbContext<AsterlyDbContext>(options => options.UseSqlite(_connection));
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new HandlerHttpClientFactory(_handler));
            });
        }

        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            TestAuth.Authorize(client, Services);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await _connection.DisposeAsync();
        }

        private sealed class HandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        }
    }
}
