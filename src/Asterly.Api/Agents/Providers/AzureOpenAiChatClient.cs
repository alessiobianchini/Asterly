using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Agents.Providers;

/// <summary>
/// <see cref="IChatClient"/> implementation for Azure OpenAI deployments using <c>api-key</c> and <c>api-version</c>.
/// </summary>
public sealed class AzureOpenAiChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly string _endpointUri;
    private readonly string _apiKey;
    private readonly string _deploymentName;
    private readonly ChatClientMetadata _metadata;

    public AzureOpenAiChatClient(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string deploymentName,
        string? apiVersion)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
        _deploymentName = deploymentName;
        var version = string.IsNullOrWhiteSpace(apiVersion) ? "2024-10-21" : apiVersion.Trim();
        var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(baseUrl, "/openai");
        _endpointUri = $"{cleanBase}/openai/deployments/{Uri.EscapeDataString(deploymentName)}/chat/completions?api-version={Uri.EscapeDataString(version)}";
        _metadata = new ChatClientMetadata("AzureOpenAI", new Uri(cleanBase), deploymentName);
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
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Azure OpenAI", cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var contents = new List<AIContent>();
        if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var msg = choices[0].GetProperty("message");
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
                    var callId = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var fn = tc.GetProperty("function");
                    var name = fn.GetProperty("name").GetString() ?? string.Empty;
                    var argsJson = fn.TryGetProperty("arguments", out var argsEl) ? argsEl.GetString() : null;
                    contents.Add(new FunctionCallContent(callId, name, ProviderHttpHelpers.ParseToolArguments(argsJson)));
                }
            }
        }

        return new ChatResponse(new AiChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = _deploymentName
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
        await ProviderHttpHelpers.EnsureSuccessAsync(response, "Azure OpenAI", cancellationToken);

        var pendingToolCalls = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();

        await foreach (var data in ProviderHttpHelpers.ReadSseDataLinesAsync(response, cancellationToken))
        {
            if (data == "[DONE]")
            {
                break;
            }

            using var doc = JsonDocument.Parse(data);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta))
            {
                if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                {
                    var text = contentEl.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in toolCalls.EnumerateArray())
                    {
                        var idx = tc.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                        if (!pendingToolCalls.TryGetValue(idx, out var entry))
                        {
                            entry = (Guid.NewGuid().ToString("N"), string.Empty, new StringBuilder());
                        }

                        if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        {
                            entry.Id = idEl.GetString() ?? entry.Id;
                        }

                        if (tc.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            {
                                entry.Name = nameEl.GetString() ?? entry.Name;
                            }
                            if (fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                            {
                                entry.Args.Append(argsEl.GetString());
                            }
                        }

                        pendingToolCalls[idx] = entry;
                    }
                }
            }
        }

        if (pendingToolCalls.Count > 0)
        {
            var toolContents = new List<AIContent>(pendingToolCalls.Count);
            foreach (var (_, entry) in pendingToolCalls)
            {
                toolContents.Add(new FunctionCallContent(
                    entry.Id,
                    entry.Name,
                    ProviderHttpHelpers.ParseToolArguments(entry.Args.ToString())));
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, toolContents);
        }
    }

    private HttpRequestMessage CreateRequest(JsonObject payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _endpointUri)
        {
            Content = new StringContent(payload.ToJsonString(ProviderHttpHelpers.JsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("api-key", _apiKey);
        return request;
    }

    private static JsonObject BuildPayload(IEnumerable<AiChatMessage> messages, ChatOptions? options, bool stream)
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
                        ["tool_call_id"] = res.CallId,
                        ["content"] = ProviderHttpHelpers.SerializeToolResult(res.Result)
                    });
                }
                continue;
            }

            var obj = new JsonObject
            {
                ["role"] = msg.Role.Value
            };

            var text = ProviderHttpHelpers.ExtractText(msg);
            if (!string.IsNullOrEmpty(text) || toolCalls.Count == 0)
            {
                obj["content"] = text;
            }

            if (toolCalls.Count > 0)
            {
                var tcArray = new JsonArray();
                foreach (var call in toolCalls)
                {
                    tcArray.Add(new JsonObject
                    {
                        ["id"] = call.CallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), ProviderHttpHelpers.JsonOptions)
                        }
                    });
                }
                obj["tool_calls"] = tcArray;
            }

            msgArray.Add(obj);
        }

        var payload = new JsonObject
        {
            ["messages"] = msgArray,
            ["stream"] = stream
        };

        if (options?.Temperature is float temp)
        {
            payload["temperature"] = temp;
        }
        if (options?.MaxOutputTokens is int maxTokens)
        {
            payload["max_tokens"] = maxTokens;
        }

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
