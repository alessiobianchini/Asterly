using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in Jira Cloud/Server plugin exposing issue search, retrieval, and approval-gated issue creation.
/// </summary>
public sealed class JiraPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:jira";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = entry.EndpointOrCommand?.Trim().TrimEnd('/') ?? string.Empty;
        var email = config.GetValueOrDefault("email", string.Empty);
        var token = config.GetValueOrDefault("token", string.Empty);
        var defaultProject = config.GetValueOrDefault("projectKey", string.Empty);

        var searchIssues = AIFunctionFactory.Create(
            async (string? jql, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    return "Jira plugin is missing base URL in EndpointOrCommand.";
                }

                var effectiveJql = string.IsNullOrWhiteSpace(jql) && !string.IsNullOrWhiteSpace(defaultProject)
                    ? $"project = {defaultProject} ORDER BY updated DESC"
                    : jql ?? "ORDER BY updated DESC";

                using var client = CreateClient(email, token);
                using var resp = await SafeEndpointClient.GetAsync(client,
                    $"{baseUrl}/rest/api/3/search/jql?jql={Uri.EscapeDataString(effectiveJql)}&maxResults=10",
                    ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                return resp.IsSuccessStatusCode ? body : throw new HttpRequestException(
                    $"Jira API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
            },
            name: "jira_search_issues",
            description: "Searches Jira issues/stories using JQL.");

        var getIssue = AIFunctionFactory.Create(
            async (string issueKey, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    return "Jira plugin is missing base URL in EndpointOrCommand.";
                }

                using var client = CreateClient(email, token);
                using var resp = await SafeEndpointClient.GetAsync(client, $"{baseUrl}/rest/api/3/issue/{Uri.EscapeDataString(issueKey)}", ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                return resp.IsSuccessStatusCode ? body : throw new HttpRequestException(
                    $"Jira API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
            },
            name: "jira_get_issue",
            description: "Gets full details of a Jira issue/story by key (e.g. PROJ-123).");

        var createIssueCore = AIFunctionFactory.Create(
            async (string summary, string description, string? projectKey, string? issueType, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    return "Jira plugin is missing base URL in EndpointOrCommand.";
                }

                var effectiveProject = string.IsNullOrWhiteSpace(projectKey) ? defaultProject : projectKey.Trim();
                if (string.IsNullOrWhiteSpace(effectiveProject))
                {
                    return "Jira projectKey is required.";
                }

                var payload = new
                {
                    fields = new
                    {
                        project = new { key = effectiveProject },
                        summary,
                        description = new
                        {
                            type = "doc",
                            version = 1,
                            content = new[]
                            {
                                new
                                {
                                    type = "paragraph",
                                    content = new[] { new { type = "text", text = description } }
                                }
                            }
                        },
                        issuetype = new { name = string.IsNullOrWhiteSpace(issueType) ? "Story" : issueType.Trim() }
                    }
                };

                using var client = CreateClient(email, token);
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await SafeEndpointClient.PostAsync(client, $"{baseUrl}/rest/api/3/issue", content, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                return resp.IsSuccessStatusCode ? body : throw new HttpRequestException(
                    $"Jira API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
            },
            name: "jira_create_issue",
            description: "Creates a new Jira story/issue in the configured project.");

        AITool createTool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(createIssueCore)
            : createIssueCore;

        return [searchIssues, getIssue, createTool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = entry.EndpointOrCommand?.Trim().TrimEnd('/') ?? string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new PluginTestResult(false, "Jira base URL is required.");
        }

        try
        {
            using var client = CreateClient(config.GetValueOrDefault("email", string.Empty), config.GetValueOrDefault("token", string.Empty));
            using var resp = await SafeEndpointClient.GetAsync(client, $"{baseUrl}/rest/api/3/myself", ct);
            return resp.IsSuccessStatusCode
                ? new PluginTestResult(true, $"Connected to Jira ({(int)resp.StatusCode}).")
                : new PluginTestResult(false, $"Jira returned HTTP {(int)resp.StatusCode}.");
        }
        catch (Polly.Timeout.TimeoutRejectedException) when (!ct.IsCancellationRequested)
        {
            return new PluginTestResult(false, "Connecting to Jira timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new PluginTestResult(false, ex is HttpRequestException
                ? "Could not reach Jira."
                : "Jira request timed out.");
        }
    }

    private HttpClient CreateClient(string email, string token)
    {
        var client = SafeEndpointClient.Create(httpClientFactory);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(token))
        {
            var bytes = Encoding.ASCII.GetBytes($"{email}:{token}");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(bytes));
        }
        return client;
    }
}
