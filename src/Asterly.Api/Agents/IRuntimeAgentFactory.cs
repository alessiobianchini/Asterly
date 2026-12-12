using Asterly.Api.Data;
using Microsoft.Agents.AI;

namespace Asterly.Api.Agents;

/// <summary>
/// Builds runtime <see cref="AIAgent"/> instances from persisted <see cref="BotDefinition"/> and <see cref="LlmEndpoint"/> configurations.
/// </summary>
public interface IRuntimeAgentFactory
{
    /// <summary>Loads asynchronously whatever <see cref="CreateAgent"/> needs from plugins bound to the bot (e.g. MCP tool lists).</summary>
    Task PrepareAsync(
        BotDefinition bot,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        CancellationToken ct = default) => Task.CompletedTask;

    AIAgent CreateAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        IReadOnlyList<string>? allowedFolders = null,
        Guid? roomId = null,
        string? roomBotModelIdOverride = null,
        string? roomModelIdOverride = null,
        Asterly.Api.Orchestration.RunTokenMeter? tokenMeter = null);
}
