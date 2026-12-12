using System.ClientModel;
using System.Collections.Concurrent;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Asterly.Api.Agents;

/// <summary>
/// Builds and caches OpenAI-compatible <see cref="IChatClient"/> instances pointing at custom base URLs.
/// </summary>
public sealed class OpenAiCompatibleClientFactory : ILlmClientFactory
{
    private readonly ConcurrentDictionary<(string BaseUrl, string ApiKey, string ModelId), IChatClient> _cache = new();

    public IChatClient CreateClient(LlmEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.BaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.ModelId);

        var baseUrl = endpoint.BaseUrl.Trim();
        var readableKey = SecretProtector.Readable(endpoint.ApiKey);
        var apiKey = string.IsNullOrWhiteSpace(readableKey) ? "no-key" : readableKey;
        var modelId = endpoint.ModelId.Trim();

        return _cache.GetOrAdd((baseUrl, apiKey, modelId), static key =>
        {
            var options = new OpenAIClientOptions
            {
                Endpoint = new Uri(key.BaseUrl),
                NetworkTimeout = TimeSpan.FromMinutes(10)
            };

            var client = new OpenAIClient(new ApiKeyCredential(key.ApiKey), options);
            return client.GetChatClient(key.ModelId).AsIChatClient();
        });
    }
}
