using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MAFBot.Api.Agents;
using MAFBot.Api.Agents.Providers;
using MAFBot.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MAFBot.Api.Tests;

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

        public TestApiFixture(HttpMessageHandler handler)
        {
            _handler = handler;
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();
        }

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<MafBotDbContext>>();
                services.AddDbContext<MafBotDbContext>(options => options.UseSqlite(_connection));
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new HandlerHttpClientFactory(_handler));
            });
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
