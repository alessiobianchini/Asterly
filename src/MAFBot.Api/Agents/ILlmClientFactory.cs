using MAFBot.Api.Data;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Creates <see cref="IChatClient"/> instances for configured LLM endpoints.
/// </summary>
public interface ILlmClientFactory
{
    IChatClient CreateClient(LlmEndpoint endpoint);
}
