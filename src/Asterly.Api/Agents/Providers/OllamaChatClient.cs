using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Agents.Providers;

/// <summary>
/// <see cref="IChatClient"/> implementation for Ollama's native <c>/api/chat</c> NDJSON endpoint.
/// </summary>
public sealed class OllamaChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly string _endpointUri;
    private readonly string? _apiKey;
    private readonly string _modelId;
    private readonly ChatClientMetadata _metadata;

    public OllamaChatClient(HttpClient httpClient, string baseUrl, string? apiKey, string modelId)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
        _modelId = modelId;
        var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(baseUrl, "/api", "/v1");
        _endpointUri = $"{cleanBase}/api/chat";
        _metadata = new ChatClientMetadata("Ollama", new Uri(cleanBase), modelId);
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
        var payload = BuildPayload(messages, options, stream: false);
        using var request = CreateRequest(payload);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Ollama", cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var contents = new List<AIContent>();
        if (doc.RootElement.TryGetProperty("message", out var msg))
        {
            ExtractMessageContents(msg, contents);
        }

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
        var payload = BuildPayload(messages, options, stream: true);
        using var request = CreateRequest(payload);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Ollama", cancellationToken);

        await foreach (var line in ProviderHttpHelpers.ReadNdjsonLinesAsync(response, cancellationToken))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("message", out var msg))
            {
                var contents = new List<AIContent>();
                ExtractMessageContents(msg, contents);
                if (contents.Count > 0)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, contents);
                }
            }

            if (doc.RootElement.TryGetProperty("done", out var doneEl) && doneEl.ValueKind == JsonValueKind.True)
            {
                break;
            }
        }
    }

    private static void ExtractMessageContents(JsonElement msg, List<AIContent> contents)
    {
        if (msg.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
        {
            var text = contentEl.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                contents.Add(new TextContent(text));
            }
        }

        if (msg.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCalls.EnumerateArray())
            {
                if (!tc.TryGetProperty("function", out var fn))
                {
                    continue;
                }

                var name = fn.GetProperty("name").GetString() ?? string.Empty;
                IDictionary<string, object?>? args = null;
                if (fn.TryGetProperty("arguments", out var argsEl))
                {
                    args = argsEl.ValueKind == JsonValueKind.Object
                        ? ProviderHttpHelpers.JsonElementToDictionary(argsEl)
                        : ProviderHttpHelpers.ParseToolArguments(argsEl.GetString());
                }

                contents.Add(new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args));
            }
        }
    }

    private HttpRequestMessage CreateRequest(JsonObject payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _endpointUri)
        {
            Content = new StringContent(payload.ToJsonString(ProviderHttpHelpers.JsonOptions), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }
        return request;
    }

    private JsonObject BuildPayload(IEnumerable<AiChatMessage> messages, ChatOptions? options, bool stream)
    {
        var msgArray = new JsonArray();

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            msgArray.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = options.Instructions
            });
        }

        foreach (var msg in messages)
        {
            var toolCalls = msg.Contents.OfType<FunctionCallContent>().ToList();
            var toolResults = msg.Contents.OfType<FunctionResultContent>().ToList();

            if (toolResults.Count > 0)
            {
                foreach (var res in toolResults)
                {
                    msgArray.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["content"] = ProviderHttpHelpers.SerializeToolResult(res.Result)
                    });
                }
                continue;
            }

            var obj = new JsonObject
            {
                ["role"] = msg.Role.Value,
                ["content"] = ProviderHttpHelpers.ExtractText(msg)
            };

            if (toolCalls.Count > 0)
            {
                var tcArray = new JsonArray();
                foreach (var call in toolCalls)
                {
                    tcArray.Add(new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = JsonSerializer.SerializeToNode(
                                call.Arguments ?? new Dictionary<string, object?>(),
                                ProviderHttpHelpers.JsonOptions)
                        }
                    });
                }
                obj["tool_calls"] = tcArray;
            }

            msgArray.Add(obj);
        }

        var payload = new JsonObject
        {
            ["model"] = _modelId,
            ["messages"] = msgArray,
            ["stream"] = stream
        };

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList();
        if (tools is { Count: > 0 })
        {
            var toolArray = new JsonArray();
            foreach (var tool in tools)
            {
                toolArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description ?? string.Empty,
                        ["parameters"] = JsonNode.Parse(ProviderHttpHelpers.GetSchemaOrDefault(tool).GetRawText())
                    }
                });
            }
            payload["tools"] = toolArray;
        }

        return payload;
    }
}
