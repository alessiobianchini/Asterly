using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Agents.Providers;

/// <summary>
/// <see cref="IChatClient"/> implementation for Anthropic's Messages API (<c>/v1/messages</c>).
/// </summary>
public sealed class AnthropicChatClient : IChatClient
{
    private const string AnthropicVersion = "2023-06-01";

    private static int GetDefaultMaxTokens(string modelId) =>
        modelId.StartsWith("claude-3-haiku-", StringComparison.OrdinalIgnoreCase) ||
        modelId.StartsWith("claude-3-opus-", StringComparison.OrdinalIgnoreCase) ||
        modelId.StartsWith("claude-3-sonnet-", StringComparison.OrdinalIgnoreCase)
            ? 4096
            : 8192;

    private readonly HttpClient _httpClient;
    private readonly string _endpointUri;
    private readonly string _apiKey;
    private readonly string _modelId;
    private readonly ChatClientMetadata _metadata;

    public AnthropicChatClient(HttpClient httpClient, string baseUrl, string apiKey, string modelId)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
        _modelId = modelId;
        var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(baseUrl, "/v1");
        _endpointUri = $"{cleanBase}/v1/messages";
        _metadata = new ChatClientMetadata("Anthropic", new Uri(cleanBase), modelId);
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
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Anthropic", cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var contents = new List<AIContent>();
        if (doc.RootElement.TryGetProperty("content", out var contentArray) && contentArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArray.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                if (type == "text" && block.TryGetProperty("text", out var textEl))
                {
                    var text = textEl.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        contents.Add(new TextContent(text));
                    }
                }
                else if (type == "tool_use")
                {
                    var callId = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var name = block.GetProperty("name").GetString() ?? string.Empty;
                    var input = block.TryGetProperty("input", out var inputEl)
                        ? ProviderHttpHelpers.JsonElementToDictionary(inputEl)
                        : new Dictionary<string, object?>();
                    contents.Add(new FunctionCallContent(callId, name, input));
                }
            }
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
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Anthropic", cancellationToken);

        var pendingToolBlocks = new Dictionary<int, (string Id, string Name, StringBuilder InputJson)>();

        await foreach (var data in ProviderHttpHelpers.ReadSseDataLinesAsync(response, cancellationToken))
        {
            using var doc = JsonDocument.Parse(data);
            var eventType = doc.RootElement.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;

            switch (eventType)
            {
                case "content_block_start":
                {
                    var index = doc.RootElement.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    if (doc.RootElement.TryGetProperty("content_block", out var block) &&
                        block.TryGetProperty("type", out var bt) &&
                        bt.GetString() == "tool_use")
                    {
                        var id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                        var name = block.GetProperty("name").GetString() ?? string.Empty;
                        pendingToolBlocks[index] = (id, name, new StringBuilder());
                    }
                    break;
                }
                case "content_block_delta":
                {
                    var index = doc.RootElement.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    if (doc.RootElement.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("type", out var dt))
                    {
                        var deltaType = dt.GetString();
                        if (deltaType == "text_delta" && delta.TryGetProperty("text", out var textEl))
                        {
                            var text = textEl.GetString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                yield return new ChatResponseUpdate(ChatRole.Assistant, text);
                            }
                        }
                        else if (deltaType == "input_json_delta" &&
                                 delta.TryGetProperty("partial_json", out var jsonEl) &&
                                 pendingToolBlocks.TryGetValue(index, out var entry))
                        {
                            entry.InputJson.Append(jsonEl.GetString());
                        }
                    }
                    break;
                }
                case "content_block_stop":
                {
                    var index = doc.RootElement.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    if (pendingToolBlocks.Remove(index, out var entry))
                    {
                        var args = ProviderHttpHelpers.ParseToolArguments(entry.InputJson.ToString());
                        yield return new ChatResponseUpdate(
                            ChatRole.Assistant,
                            [new FunctionCallContent(entry.Id, entry.Name, args)]);
                    }
                    break;
                }
                case "message_stop":
                    yield break;
            }
        }
    }

    private HttpRequestMessage CreateRequest(JsonObject payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _endpointUri)
        {
            Content = new StringContent(payload.ToJsonString(ProviderHttpHelpers.JsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        return request;
    }

    private JsonObject BuildPayload(IEnumerable<AiChatMessage> messages, ChatOptions? options, bool stream)
    {
        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            systemParts.Add(options.Instructions);
        }

        var msgArray = new JsonArray();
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
                var blocks = new JsonArray();
                foreach (var res in toolResults)
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = res.CallId,
                        ["content"] = ProviderHttpHelpers.SerializeToolResult(res.Result)
                    });
                }
                AppendOrCoalesceMessage(msgArray, "user", blocks);
                continue;
            }

            var contentBlocks = new JsonArray();
            var text = ProviderHttpHelpers.ExtractText(msg);
            if (!string.IsNullOrEmpty(text))
            {
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                });
            }

            foreach (var call in msg.Contents.OfType<FunctionCallContent>())
            {
                contentBlocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call.CallId,
                    ["name"] = call.Name,
                    ["input"] = JsonSerializer.SerializeToNode(
                        call.Arguments ?? new Dictionary<string, object?>(),
                        ProviderHttpHelpers.JsonOptions)
                });
            }

            if (contentBlocks.Count == 0)
            {
                contentBlocks.Add(new JsonObject { ["type"] = "text", ["text"] = string.Empty });
            }

            AppendOrCoalesceMessage(
                msgArray,
                msg.Role == ChatRole.Assistant ? "assistant" : "user",
                contentBlocks);
        }

        var payload = new JsonObject
        {
            ["model"] = _modelId,
            ["max_tokens"] = options?.MaxOutputTokens ?? GetDefaultMaxTokens(_modelId),
            ["messages"] = msgArray,
            ["stream"] = stream
        };

        if (systemParts.Count > 0)
        {
            payload["system"] = string.Join("\n\n", systemParts);
        }

        if (options?.Temperature is float temp)
        {
            payload["temperature"] = temp;
        }

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList();
        if (tools is { Count: > 0 })
        {
            var toolArray = new JsonArray();
            foreach (var tool in tools)
            {
                toolArray.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description ?? string.Empty,
                    ["input_schema"] = JsonNode.Parse(ProviderHttpHelpers.GetSchemaOrDefault(tool).GetRawText())
                });
            }
            payload["tools"] = toolArray;
        }

        return payload;
    }

    private static void AppendOrCoalesceMessage(JsonArray msgArray, string role, JsonArray blocks)
    {
        if (msgArray.Count > 0 &&
            msgArray[^1] is JsonObject lastMsg &&
            string.Equals(lastMsg["role"]?.GetValue<string>(), role, StringComparison.Ordinal) &&
            lastMsg["content"] is JsonArray existingBlocks)
        {
            var nodesToMove = blocks.ToList();
            blocks.Clear();
            foreach (var node in nodesToMove)
            {
                existingBlocks.Add(node);
            }
            return;
        }

        msgArray.Add(new JsonObject
        {
            ["role"] = role,
            ["content"] = blocks
        });
    }
}
