using System.Text.Json;
using MAFBot.Api.Data;
using MAFBot.Api.Orchestration;
using MAFBot.Api.Plugins;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Constructs runtime <see cref="ChatClientAgent"/> instances with per-bot overrides and approval-gated tools.
/// </summary>
public sealed class RuntimeAgentFactory(
    ILlmClientFactory clientFactory,
    IEnumerable<IBotPluginProvider>? pluginProviders = null,
    ApprovalClassificationOptions? approvalOptions = null) : IRuntimeAgentFactory
{
    private readonly ApprovalClassificationOptions approvalOptions =
        approvalOptions ?? new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase));

    public AIAgent CreateAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(endpoint);

        var effectiveEndpoint = new LlmEndpoint
        {
            Id = endpoint.Id,
            Name = endpoint.Name,
            Provider = endpoint.Provider,
            BaseUrl = !string.IsNullOrWhiteSpace(bot.BaseUrlOverride) ? bot.BaseUrlOverride : endpoint.BaseUrl,
            ApiKey = SecretProtector.Readable(bot.ApiKeyOverride) is { } overrideKey && !string.IsNullOrWhiteSpace(overrideKey)
                ? overrideKey
                : SecretProtector.Readable(endpoint.ApiKey) ?? string.Empty,
            ModelId = !string.IsNullOrWhiteSpace(bot.ModelIdOverride) ? bot.ModelIdOverride : endpoint.ModelId,
            ApiVersion = endpoint.ApiVersion,
            IsDefault = endpoint.IsDefault
        };

        var chatClient = clientFactory.CreateClient(effectiveEndpoint);

        var tools = new List<AITool>();
        if (bot.ApprovalPolicy != ApprovalPolicy.None)
        {
            tools.Add(CriticalDecisionTools.CreateProposeCriticalDecisionTool());
        }

        if (enabledPlugins is { Count: > 0 } && pluginProviders is not null)
        {
            var boundKeys = ParsePluginBindings(bot.PluginBindingsJson);
            boundKeys.UnionWith(ParsePluginBindings(bot.McpServerIdsJson));
            if (additionalPluginBindings is { Count: > 0 })
            {
                boundKeys.UnionWith(additionalPluginBindings);
            }
            if (boundKeys.Count > 0)
            {
                var providerList = pluginProviders.ToList();
                foreach (var plugin in enabledPlugins)
                {
                    if (!plugin.IsEnabled)
                    {
                        continue;
                    }

                    if (!boundKeys.Contains(plugin.Id.ToString()) && !boundKeys.Contains(plugin.Name))
                    {
                        continue;
                    }

                    var provider = providerList.FirstOrDefault(p =>
                        string.Equals(p.Kind, plugin.Kind, StringComparison.OrdinalIgnoreCase));
                    if (provider is not null)
                    {
                        tools.AddRange(turboMode && provider is ITurboModePluginProvider turboProvider
                            ? turboProvider.CreateTurboModeTools(plugin, bot)
                            : provider.CreateTools(plugin, bot));
                    }
                }
            }
        }

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is not AIFunction function || tools[index] is ApprovalRequiredAIFunction)
            {
                continue;
            }

            if (turboMode ||
                bot.ApprovalPolicy == ApprovalPolicy.Always ||
                bot.ApprovalPolicy == ApprovalPolicy.CriticalOnly &&
                function.Name != "terminal_exec" &&
                ApprovalClassificationRegistry.RequiresApproval(
                    function.Name,
                    null,
                    ApprovalMode.Normal,
                    approvalOptions.Overrides))
            {
                tools[index] = new ApprovalRequiredAIFunction(function);
            }
        }

        var options = new ChatClientAgentOptions
        {
            Name = bot.Name,
            Description = bot.RoleDescription,
            ChatOptions = new ChatOptions
            {
                Instructions = BuildInstructions(bot),
                Tools = tools
            }
        };

        return new ChatClientAgent(chatClient, options);
    }

    private static string BuildInstructions(BotDefinition bot)
    {
        if (string.IsNullOrWhiteSpace(bot.RoleDescription))
        {
            return bot.SystemPrompt;
        }

        if (string.IsNullOrWhiteSpace(bot.SystemPrompt))
        {
            return $"Role: {bot.RoleDescription}";
        }

        return $"Role: {bot.RoleDescription}\n\n{bot.SystemPrompt}";
    }

    private static HashSet<string> ParsePluginBindings(string? pluginBindingsJson)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(pluginBindingsJson))
        {
            return keys;
        }

        try
        {
            using var doc = JsonDocument.Parse(pluginBindingsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return keys;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var val = item.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        keys.Add(val.Trim());
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON; endpoints validate on write.
        }

        return keys;
    }
}
