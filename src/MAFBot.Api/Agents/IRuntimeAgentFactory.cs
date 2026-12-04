using MAFBot.Api.Data;
using Microsoft.Agents.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Builds runtime <see cref="AIAgent"/> instances from persisted <see cref="BotDefinition"/> and <see cref="LlmEndpoint"/> configurations.
/// </summary>
public interface IRuntimeAgentFactory
{
    AIAgent CreateAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        IReadOnlyList<string>? allowedFolders = null,
        Guid? roomId = null,
        string? roomBotModelIdOverride = null,
        string? roomModelIdOverride = null);
}
