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

    /// <summary>
    /// Same as <see cref="CreateAgent"/> but also reports which plugin provided each tool, so a run can audit
    /// tool calls per plugin (#609). Implementations that cannot attribute tools return an empty map.
    /// </summary>
    RuntimeAgent CreateRuntimeAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        IReadOnlyList<string>? allowedFolders = null,
        Guid? roomId = null,
        string? roomBotModelIdOverride = null,
        string? roomModelIdOverride = null,
        Asterly.Api.Orchestration.RunTokenMeter? tokenMeter = null) =>
        new(CreateAgent(
            bot,
            endpoint,
            enabledPlugins,
            additionalPluginBindings,
            turboMode,
            allowedFolders,
            roomId,
            roomBotModelIdOverride,
            roomModelIdOverride,
            tokenMeter),
            RuntimeAgent.NoPluginByToolName);
}

/// <summary>
/// An agent plus the tool name to plugin name map used to attribute its tool calls (#609). Tools that are
/// built in (room files, <c>skill_load</c>, the research subagent) have no plugin and are absent from the map.
/// <see cref="PluginIdsByToolName"/> adds the rename-stable id of the plugin that provided each tool (#808);
/// it is null when the implementation cannot attribute tools at all.
/// </summary>
public sealed record RuntimeAgent(
    AIAgent Agent,
    IReadOnlyDictionary<string, string> PluginByToolName,
    IReadOnlyDictionary<string, Guid>? PluginIdsByToolName = null)
{
    internal static readonly IReadOnlyDictionary<string, string> NoPluginByToolName =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
