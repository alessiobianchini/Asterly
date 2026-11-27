using System.ClientModel;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;
using OpenAI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Builds OpenAI-compatible <see cref="IChatClient"/> instances pointing at custom base URLs.
/// </summary>
public sealed class OpenAiCompatibleClientFactory : ILlmClientFactory
{
    public IChatClient CreateClient(LlmEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.BaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.ModelId);

        var apiKey = string.IsNullOrWhiteSpace(endpoint.ApiKey) ? "no-key" : endpoint.ApiKey;
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint.BaseUrl)
        };

        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options);
        return client.GetChatClient(endpoint.ModelId).AsIChatClient();
    }
}
