using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using Asterly.Api.Agents.Providers;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Asterly.Api.Agents;

/// <summary>
/// Builds and caches <see cref="IChatClient"/> instances across supported LLM providers.
/// </summary>
public sealed class MultiProviderLlmClientFactory(
    IHttpClientFactory? httpClientFactory = null,
    IConfiguration? configuration = null,
    LlmEndpointDenialAuditor? denialAuditor = null) : ILlmClientFactory
{
    // #261: this fallback runs when no IHttpClientFactory is injected, so it needs the same redirect vetting as the
    // registered client: redirects off on the inner handler, replayed by EndpointRedirectPolicy after each hop is
    // checked. The default handler would happily chase a 302 from the configured BaseUrl into an internal address.
    private static readonly HttpClient SharedFallbackHttpClient = new(new EndpointRedirectPolicy
    {
        InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false }
    })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    private readonly ConcurrentDictionary<(LlmProviderKind Provider, string BaseUrl, string ApiKey, string ModelId, string ApiVersion), IChatClient> _cache = new();

    public IChatClient CreateClient(LlmEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.BaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.ModelId);

        var baseUrl = endpoint.BaseUrl.Trim();

        // Issue 1004: the allowlist is also enforced here, where every run, compaction, speaker selection and outage
        // probe obtains its client, because a row saved before the policy existed was never checked at save time.
        // Checked before the cache on purpose: a client built earlier must not outlive the answer. Nothing is sent.
        var decision = LlmEndpointPolicy.Evaluate(configuration, baseUrl);
        if (!decision.Allowed)
        {
            var refusal = decision.Refusal ?? "The LLM endpoint host is not allowed.";
            denialAuditor?.Record(baseUrl, endpoint.Name, refusal);
            throw new LlmEndpointPolicyException($"Endpoint '{endpoint.Name}' was refused: {refusal}");
        }

        var apiKey = SecretProtector.Readable(endpoint.ApiKey)?.Trim() ?? string.Empty;
        var modelId = endpoint.ModelId.Trim();
        var apiVersion = endpoint.ApiVersion?.Trim() ?? string.Empty;

        return _cache.GetOrAdd((endpoint.Provider, baseUrl, apiKey, modelId, apiVersion), key =>
        {
            var httpClient = httpClientFactory?.CreateClient(nameof(MultiProviderLlmClientFactory))
                ?? SharedFallbackHttpClient;

            return key.Provider switch
            {
                LlmProviderKind.AzureOpenAI => new AzureOpenAiChatClient(
                    httpClient,
                    key.BaseUrl,
                    key.ApiKey,
                    key.ModelId,
                    key.ApiVersion),
                LlmProviderKind.Anthropic => new AnthropicChatClient(
                    httpClient,
                    key.BaseUrl,
                    key.ApiKey,
                    key.ModelId),
                LlmProviderKind.GoogleGemini => new GoogleGeminiChatClient(
                    httpClient,
                    key.BaseUrl,
                    key.ApiKey,
                    key.ModelId),
                LlmProviderKind.Ollama => new OllamaChatClient(
                    httpClient,
                    key.BaseUrl,
                    key.ApiKey,
                    key.ModelId),
                _ => CreateOpenAiCompatibleClient(httpClient, key.BaseUrl, key.ApiKey, key.ModelId)
            };
        });
    }

    private static IChatClient CreateOpenAiCompatibleClient(HttpClient httpClient, string baseUrl, string apiKey, string modelId)
    {
        var effectiveKey = string.IsNullOrWhiteSpace(apiKey) ? "no-key" : apiKey;
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(baseUrl),
            // Same HttpClient (connect timeout) as the other providers; retries are done once, by the orchestrator.
            Transport = new HttpClientPipelineTransport(httpClient),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = TimeSpan.FromMinutes(10)
        };

        var client = new OpenAIClient(new ApiKeyCredential(effectiveKey), options);
        return new SingleSystemMessageChatClient(client.GetChatClient(modelId).AsIChatClient());
    }
}
