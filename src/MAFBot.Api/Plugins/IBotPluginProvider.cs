using MAFBot.Api.Data;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Plugins;

public sealed record PluginTestResult(bool Ok, string Message);

/// <summary>
/// Provides runtime <see cref="AITool"/> instances and connectivity checks for a configured <see cref="PluginRegistryEntry"/>.
/// </summary>
public interface IBotPluginProvider
{
    string Kind { get; }

    IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, BotDefinition bot);

    Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct);
}

public interface ITurboModePluginProvider
{
    IReadOnlyList<AITool> CreateTurboModeTools(PluginRegistryEntry entry, BotDefinition bot);
}
