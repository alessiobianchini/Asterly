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

    /// <summary>
    /// Builds the plugin's tools for a bot whose <paramref name="approvalPolicy"/> is the policy the run actually
    /// enforces, not necessarily the one stored: #829 lets an administrator floor it, and the tool shape a provider
    /// picks here has to match that floor, so the effective value is handed in and the stored row is never reachable
    /// from here.
    /// </summary>
    IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy);

    Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct);
}

/// <summary>A provider that must do asynchronous I/O (connect, list tools) before <see cref="IBotPluginProvider.CreateTools"/>.</summary>
public interface IAsyncToolPreloader
{
    Task PreloadAsync(PluginRegistryEntry entry, CancellationToken ct);
}

public interface ITurboModePluginProvider
{
    IReadOnlyList<AITool> CreateTurboModeTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy);
}
