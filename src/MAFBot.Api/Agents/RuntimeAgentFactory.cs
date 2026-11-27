using MAFBot.Api.Data;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Constructs runtime <see cref="ChatClientAgent"/> instances with per-bot overrides and approval-gated tools.
/// </summary>
public sealed class RuntimeAgentFactory(ILlmClientFactory clientFactory) : IRuntimeAgentFactory
{
    public AIAgent CreateAgent(BotDefinition bot, LlmEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(endpoint);

        var effectiveEndpoint = new LlmEndpoint
        {
            Id = endpoint.Id,
            Name = endpoint.Name,
            BaseUrl = !string.IsNullOrWhiteSpace(bot.BaseUrlOverride) ? bot.BaseUrlOverride : endpoint.BaseUrl,
            ApiKey = !string.IsNullOrWhiteSpace(bot.ApiKeyOverride) ? bot.ApiKeyOverride : endpoint.ApiKey,
            ModelId = !string.IsNullOrWhiteSpace(bot.ModelIdOverride) ? bot.ModelIdOverride : endpoint.ModelId,
            IsDefault = endpoint.IsDefault
        };

        var chatClient = clientFactory.CreateClient(effectiveEndpoint);

        var tools = new List<AITool>();
        if (bot.ApprovalPolicy != ApprovalPolicy.None)
        {
            tools.Add(CriticalDecisionTools.CreateProposeCriticalDecisionTool());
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
}
