using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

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

/// <summary>A provider that must do asynchronous I/O (connect, list tools) before <see cref="IBotPluginProvider.CreateTools"/>.</summary>
public interface IAsyncToolPreloader
{
    Task PreloadAsync(PluginRegistryEntry entry, CancellationToken ct);
}

public interface ITurboModePluginProvider
{
    IReadOnlyList<AITool> CreateTurboModeTools(PluginRegistryEntry entry, BotDefinition bot);
}
