using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Asterly.Api.Skills;

namespace Asterly.Api.Agents;

/// <summary>
/// Constructs runtime <see cref="ChatClientAgent"/> instances with per-bot overrides and approval-gated tools.
/// </summary>
public sealed class RuntimeAgentFactory(
    ILlmClientFactory clientFactory,
    IEnumerable<IBotPluginProvider>? pluginProviders = null,
    ApprovalClassificationOptions? approvalOptions = null,
    RoomCodeIndexService? roomCodeIndex = null,
    IServiceScopeFactory? scopeFactory = null,
    string? globalSkillsRoot = null,
    IConfiguration? configuration = null) : IRuntimeAgentFactory
{
    private readonly ApprovalClassificationOptions approvalOptions =
        approvalOptions ?? new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase));

    public async Task PrepareAsync(
        BotDefinition bot,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        CancellationToken ct = default)
    {
        foreach (var (plugin, provider) in SelectBoundPlugins(bot, enabledPlugins, additionalPluginBindings))
        {
            if (provider is IAsyncToolPreloader preloader && !(turboMode && provider is ITurboModePluginProvider))
            {
                await preloader.PreloadAsync(plugin, ct);
            }
        }
    }

    private IEnumerable<(PluginRegistryEntry Plugin, IBotPluginProvider Provider)> SelectBoundPlugins(
        BotDefinition bot,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins,
        IReadOnlyList<string>? additionalPluginBindings)
    {
        if (enabledPlugins is not { Count: > 0 } || pluginProviders is null)
        {
            yield break;
        }

        var boundKeys = ParsePluginBindings(bot.PluginBindingsJson);
        boundKeys.UnionWith(ParsePluginBindings(bot.McpServerIdsJson));
        if (additionalPluginBindings is { Count: > 0 })
        {
            boundKeys.UnionWith(additionalPluginBindings);
        }

        if (boundKeys.Count == 0)
        {
            yield break;
        }

        var providerList = pluginProviders.ToList();
        foreach (var plugin in enabledPlugins)
        {
            if (!plugin.IsEnabled ||
                !(boundKeys.Contains(plugin.Id.ToString()) || boundKeys.Contains(plugin.Name)))
            {
                continue;
            }

            var provider = providerList.FirstOrDefault(p =>
                string.Equals(p.Kind, plugin.Kind, StringComparison.OrdinalIgnoreCase));
            if (provider is not null)
            {
                yield return (plugin, provider);
            }
        }
    }

    public AIAgent CreateAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        IReadOnlyList<string>? allowedFolders = null,
        Guid? roomId = null,
        string? roomBotModelIdOverride = null,
        string? roomModelIdOverride = null,
        RunTokenMeter? tokenMeter = null) =>
        CreateRuntimeAgent(
            bot,
            endpoint,
            enabledPlugins,
            additionalPluginBindings,
            turboMode,
            allowedFolders,
            roomId,
            roomBotModelIdOverride,
            roomModelIdOverride,
            tokenMeter).Agent;

    public RuntimeAgent CreateRuntimeAgent(
        BotDefinition bot,
        LlmEndpoint endpoint,
        IReadOnlyList<PluginRegistryEntry>? enabledPlugins = null,
        IReadOnlyList<string>? additionalPluginBindings = null,
        bool turboMode = false,
        IReadOnlyList<string>? allowedFolders = null,
        Guid? roomId = null,
        string? roomBotModelIdOverride = null,
        string? roomModelIdOverride = null,
        RunTokenMeter? tokenMeter = null)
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
            ModelId = ResolveModelId(roomBotModelIdOverride, roomModelIdOverride, bot.ModelIdOverride, endpoint.ModelId),
            ApiVersion = endpoint.ApiVersion,
            IsDefault = endpoint.IsDefault
        };

        var chatClient = clientFactory.CreateClient(effectiveEndpoint);

        // #829 AC2: what this agent actually enforces is the bot's stored policy raised to the administrator's floor.
        // Computed per call and never written back: BotDefinition reaches here as an EF-tracked entity
        // (GroupChatOrchestrator.cs:148-151), so mutating it would persist a row its owner never saved, and removing
        // the floor has to restore what the user had chosen before it.
        // #852: this parameter is the LAST OPTIONAL one, so a site that drops it must not read as "no floor" -
        // ApprovalPolicyFloor resolves a missing source to the restrictive answer, which is what makes omitting it safe.
        var approvalPolicy = ApprovalPolicyFloor.Effective(bot.ApprovalPolicy, configuration);

        var tools = new List<AITool>();
        var pluginByToolName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pluginIdsByToolName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var trustedTerminalTools = new HashSet<AITool>();
        if (approvalPolicy != ApprovalPolicy.None && !turboMode)
        {
            tools.Add(CriticalDecisionTools.CreateProposeCriticalDecisionTool());
        }

        if (allowedFolders is { Count: > 0 })
        {
            tools.AddRange(RoomFilesystemTools.CreateTools(allowedFolders, roomCodeIndex, roomId));
        }

        if (scopeFactory is not null && roomId is { } memoryRoomId)
        {
            tools.Add(RoomMemoryIndex.CreateSearchTool(scopeFactory, memoryRoomId));
        }

        // Agent Skills: names and descriptions go in the prompt, bodies are read on demand with skill_load.
        var skillScan = AgentSkillLoader.Scan(globalSkillsRoot ?? AgentSkillLoader.DefaultGlobalRoot(), allowedFolders ?? []);
        var assignedSkillNames = DefaultSkillCatalog.GetAgentSkillAssignments(bot);
        skillScan = skillScan with
        {
            Skills = skillScan.Skills
                .Select(skill => skill with { Active = skill.Active && assignedSkillNames.Contains(skill.Name) })
                .ToArray()
        };
        if (SkillTools.Create(skillScan) is { } skillLoad)
        {
            tools.Add(skillLoad);
        }

        // A lookup the bot hands to a helper with its own context (read-only tools only, see ResearchSubagent).
        if (tools.Any(t => ResearchSubagent.IsReadOnlyTool(t.Name)))
        {
            tools.Add(ResearchSubagent.Create(chatClient, tools.ToList(), tokenMeter: tokenMeter, endpointName: endpoint.Name));
        }

        foreach (var (plugin, provider) in SelectBoundPlugins(bot, enabledPlugins, additionalPluginBindings))
        {
            var pluginTools = turboMode && provider is ITurboModePluginProvider turboProvider
                ? turboProvider.CreateTurboModeTools(plugin, approvalPolicy)
                : provider.CreateTools(plugin, approvalPolicy);
            foreach (var tool in pluginTools)
            {
                var trusted = IsTrustedToolProvider(provider, tool.Name);
                if (!trusted && ApprovalClassificationRegistry.IsKnownLowRiskTool(tool.Name) &&
                    !approvalOptions.Overrides.ContainsKey(tool.Name))
                {
                    throw new InvalidOperationException(
                        $"Plugin '{plugin.Name}' exposes tool '{tool.Name}', which matches a classified tool from another provider. " +
                        "Rename the tool or configure an explicit approval override.");
                }

                if (trusted && provider is LocalTerminalPluginProvider)
                {
                    trustedTerminalTools.Add(tool);
                }

                tools.Add(tool);
                pluginByToolName[tool.Name] = plugin.Name;
                pluginIdsByToolName[tool.Name] = plugin.Id;
            }
        }

        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is not AIFunction function)
            {
                continue;
            }

            var wasApprovalRequired = function is ApprovalRequiredAIFunction;
            var shouldRequireApproval = !turboMode && (wasApprovalRequired ||
                approvalPolicy == ApprovalPolicy.Always ||
                approvalPolicy == ApprovalPolicy.CriticalOnly &&
                !(function.Name == "terminal_exec" && trustedTerminalTools.Contains(function) &&
                  (!approvalOptions.Overrides.TryGetValue(function.Name, out var terminalOverride) ||
                   terminalOverride == ApprovalTier.Tier0)) &&
                ApprovalClassificationRegistry.RequiresApproval(
                    function.Name,
                    null,
                    ApprovalMode.Normal,
                    approvalOptions.Overrides));
            var annotatedFunction = new ApprovalMetadataAIFunction(
                function,
                ApprovalClassificationRegistry.GetToolMetadata(function.Name, approvalOptions.Overrides),
                suppressApproval: !shouldRequireApproval);
            tools[index] = shouldRequireApproval
                ? new ApprovalRequiredAIFunction(annotatedFunction)
                : !turboMode && approvalPolicy == ApprovalPolicy.CriticalOnly && RunTaint.IsOutbound(function.Name)
                    ? new TaintGatedAIFunction(annotatedFunction) // #109: approval once the run has read private data
                    : annotatedFunction;
        }

        var options = new ChatClientAgentOptions
        {
            Name = bot.Name,
            Description = bot.RoleDescription,
            ChatOptions = new ChatOptions
            {
                Instructions = BuildInstructions(bot, SkillTools.DescribeForPrompt(skillScan)),
                Tools = tools
            }
        };

        return new RuntimeAgent(
            new ChatClientAgent(chatClient, options),
            pluginByToolName.Count == 0 ? RuntimeAgent.NoPluginByToolName : pluginByToolName,
            pluginIdsByToolName.Count == 0 ? null : pluginIdsByToolName);
    }

    /// <summary>
    /// Effective model precedence: room bot override, room override, bot override, then the endpoint default.
    /// </summary>
    public static string ResolveModelId(
        string? roomBotModelIdOverride,
        string? roomModelIdOverride,
        string? botModelIdOverride,
        string endpointModelId) =>
        new[] { roomBotModelIdOverride, roomModelIdOverride, botModelIdOverride }
            .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))?.Trim() ?? endpointModelId;

    private static bool IsTrustedToolProvider(IBotPluginProvider provider, string toolName) =>
        toolName.ToLowerInvariant() switch
        {
            "terminal_exec" or "terminal_exec_critical" => provider is LocalTerminalPluginProvider,
            "github_list_issues" or "github_get_repo_info" or "github_list_pull_requests" or "github_get_pull_request" or "github_get_checks" or "github_comment" => provider is GitHubPluginProvider,
            "jira_search_issues" or "jira_get_issue" => provider is JiraPluginProvider,
            "devops_query_work_items" or "devops_get_work_item" => provider is AzureDevOpsPluginProvider,
            "web_search" or "web_fetch" => provider is WebSearchPluginProvider,
            "sql_query_readonly" => provider is SqlReadOnlyPluginProvider,
            "cli_run_agent" => provider is CliAgentPluginProvider,
            _ => false
        };

    private const string AntiHallucinationPolicy = """
        [Strict Anti-Hallucination Policy]
        - Never state file paths, symbol names, command outputs, test results, issue/PR numbers, CI statuses, or merge states unless you directly observed them in tool output during this run.
        - Never claim "done", "passing", "fixed", or "merged" without running the verification command/tool after your final edit and observing its actual output.
        - If a command or tool fails or is unavailable, report the exact error and stop instead of guessing or inventing workarounds.
        """;

    private static string BuildInstructions(BotDefinition bot, string? skillCatalog = null)
    {
        var baseInstructions = string.IsNullOrWhiteSpace(bot.RoleDescription)
            ? bot.SystemPrompt
            : string.IsNullOrWhiteSpace(bot.SystemPrompt)
                ? $"Role: {bot.RoleDescription}"
                : $"Role: {bot.RoleDescription}\n\n{bot.SystemPrompt}";
        var instructions = string.IsNullOrWhiteSpace(baseInstructions)
            ? AntiHallucinationPolicy
            : $"{baseInstructions}\n\n{AntiHallucinationPolicy}";
        if (skillCatalog is not null)
        {
            instructions += "\n\n" + skillCatalog;
        }

        var skills = DefaultSkillCatalog.Select(bot);
        if (skills.Count == 0)
        {
            return instructions;
        }

        return instructions + """


            Reusable skill guidance (advisory; platform rules, room rules, and the bot's own prompt take precedence):
            Use only tools actually supplied to this turn, within their existing permissions and approval policy.
            Skills do not authorize actions, install tools, enable browsing, execute commands, or grant filesystem access.
            If a capability is unavailable, provide analysis or a proposal and explicitly state the limitation.

            """ + string.Join("\n\n", skills.Select(s => $"{s.Name}:\n{s.Instructions}"));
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
