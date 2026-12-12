using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Agents.Providers;

/// <summary>
/// <see cref="IChatClient"/> implementation for Google Gemini's <c>v1beta</c> REST &amp; SSE streaming API.
/// </summary>
public sealed class GoogleGeminiChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly string _generateUri;
    private readonly string _streamUri;
    private readonly string _apiKey;
    private readonly string _modelId;
    private readonly ChatClientMetadata _metadata;

    public GoogleGeminiChatClient(HttpClient httpClient, string baseUrl, string apiKey, string modelId)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
        _modelId = modelId.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? modelId["models/".Length..]
            : modelId;

        var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(baseUrl, "/v1beta");
        var modelPath = $"{cleanBase}/v1beta/models/{Uri.EscapeDataString(_modelId)}";
        _generateUri = $"{modelPath}:generateContent";
        _streamUri = $"{modelPath}:streamGenerateContent?alt=sse";
        _metadata = new ChatClientMetadata("GoogleGemini", new Uri(cleanBase), _modelId);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? _metadata :
        serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<AiChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildPayload(messages, options);
        using var request = CreateRequest(_generateUri, payload);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Google Gemini", cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var contents = new List<AIContent>();
        ExtractCandidateParts(doc.RootElement, contents);

        return new ChatResponse(new AiChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = _modelId
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<AiChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var payload = BuildPayload(messages, options);
        using var request = CreateRequest(_streamUri, payload);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Google Gemini", cancellationToken);

        await foreach (var data in ProviderHttpHelpers.ReadSseDataLinesAsync(response, cancellationToken))
        {
            using var doc = JsonDocument.Parse(data);
            var contents = new List<AIContent>();
            ExtractCandidateParts(doc.RootElement, contents);
            if (contents.Count > 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, contents);
            }
        }
    }

    private static void ExtractCandidateParts(JsonElement root, List<AIContent> contents)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
        {
            return;
        }

        var candidate = candidates[0];
        if (!candidate.TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                var text = textEl.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    contents.Add(new TextContent(text));
                }
            }

            if (part.TryGetProperty("functionCall", out var fnCall))
            {
                var name = fnCall.GetProperty("name").GetString() ?? string.Empty;
                var args = fnCall.TryGetProperty("args", out var argsEl)
                    ? ProviderHttpHelpers.JsonElementToDictionary(argsEl)
                    : new Dictionary<string, object?>();
                contents.Add(new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args));
            }
        }
    }

    private HttpRequestMessage CreateRequest(string uri, JsonObject payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(payload.ToJsonString(ProviderHttpHelpers.JsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);
        return request;
    }

    private static JsonObject BuildPayload(IEnumerable<AiChatMessage> messages, ChatOptions? options)
    {
        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            systemParts.Add(options.Instructions);
        }

        var callNamesById = new Dictionary<string, string>(StringComparer.Ordinal);
        var contents = new JsonArray();

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System)
            {
                var sysText = ProviderHttpHelpers.ExtractText(msg);
                if (!string.IsNullOrWhiteSpace(sysText))
                {
                    systemParts.Add(sysText);
                }
                continue;
            }

            var toolResults = msg.Contents.OfType<FunctionResultContent>().ToList();
            if (toolResults.Count > 0)
            {
                var fnParts = new JsonArray();
                foreach (var res in toolResults)
                {
                    var fnName = callNamesById.TryGetValue(res.CallId, out var mapped) ? mapped : res.CallId;
                    fnParts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = fnName,
                            ["response"] = new JsonObject
                            {
                                ["result"] = ProviderHttpHelpers.SerializeToolResult(res.Result)
                            }
                        }
                    });
                }

                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = fnParts
                });
                continue;
            }

            var parts = new JsonArray();
            var text = ProviderHttpHelpers.ExtractText(msg);
            if (!string.IsNullOrEmpty(text))
            {
                parts.Add(new JsonObject { ["text"] = text });
            }

            foreach (var call in msg.Contents.OfType<FunctionCallContent>())
            {
                callNamesById[call.CallId] = call.Name;
                parts.Add(new JsonObject
                {
                    ["functionCall"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["args"] = JsonSerializer.SerializeToNode(
                            call.Arguments ?? new Dictionary<string, object?>(),
                            ProviderHttpHelpers.JsonOptions)
                    }
                });
            }

            if (parts.Count == 0)
            {
                parts.Add(new JsonObject { ["text"] = string.Empty });
            }

            contents.Add(new JsonObject
            {
                ["role"] = msg.Role == ChatRole.Assistant ? "model" : "user",
                ["parts"] = parts
            });
        }

        var payload = new JsonObject
        {
            ["contents"] = contents
        };

        if (systemParts.Count > 0)
        {
            payload["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = string.Join("\n\n", systemParts) }
                }
            };
        }

        var generationConfig = new JsonObject();
        if (options?.Temperature is float temp)
        {
            generationConfig["temperature"] = temp;
        }
        if (options?.MaxOutputTokens is int maxTokens)
        {
            generationConfig["maxOutputTokens"] = maxTokens;
        }
        if (generationConfig.Count > 0)
        {
            payload["generationConfig"] = generationConfig;
        }

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList();
        if (tools is { Count: > 0 })
        {
            var declarations = new JsonArray();
            foreach (var tool in tools)
            {
                declarations.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description ?? string.Empty,
                    ["parameters"] = JsonNode.Parse(ProviderHttpHelpers.GetSchemaOrDefault(tool).GetRawText())
                });
            }

            payload["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["functionDeclarations"] = declarations
                }
            };
        }

        return payload;
    }
}
