using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in webhook notifier plugin (Slack, Microsoft Teams, Discord, or generic webhooks) gated by HITL approval.
/// </summary>
public sealed class NotifierPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:notifier";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var webhookUrl = entry.EndpointOrCommand?.Trim() ?? string.Empty;

        var notifyCore = AIFunctionFactory.Create(
            async (string message, string? title, CancellationToken ct) =>
            {
                if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return "Notifier plugin is missing a valid http/https webhook URL.";
                }

                var payload = new
                {
                    title = title ?? "Asterly Notification",
                    text = string.IsNullOrWhiteSpace(title) ? message : $"**{title}**\n{message}",
                    content = string.IsNullOrWhiteSpace(title) ? message : $"**{title}**\n{message}"
                };

                using var client = SafeEndpointClient.Create(httpClientFactory);
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await SafeEndpointClient.PostAsync(client, uri, content, ct);
                return resp.IsSuccessStatusCode
                    ? $"Notification sent (HTTP {(int)resp.StatusCode})."
                    : $"Webhook returned HTTP {(int)resp.StatusCode}.";
            },
            name: "notify_webhook",
            description: "Sends a notification message to the configured Slack, Teams, Discord, or custom webhook.");

        AITool tool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(notifyCore)
            : notifyCore;

        return [tool];
    }

    public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var url = entry.EndpointOrCommand?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.FromResult(new PluginTestResult(false, "Webhook URL must be a valid http or https URL."));
        }

        return Task.FromResult(new PluginTestResult(true, $"Webhook URL '{uri.Host}' is valid (live POST skipped on test)."));
    }
}
