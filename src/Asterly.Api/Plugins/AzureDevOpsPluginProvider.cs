using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in Azure DevOps plugin exposing work item/story queries and approval-gated work item creation tools.
/// </summary>
public sealed class AzureDevOpsPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:azure-devops";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = (string.IsNullOrWhiteSpace(entry.EndpointOrCommand) ? "https://dev.azure.com" : entry.EndpointOrCommand.Trim()).TrimEnd('/');
        var org = config.GetValueOrDefault("organization", string.Empty);
        var project = config.GetValueOrDefault("project", string.Empty);
        var pat = config.GetValueOrDefault("pat", string.Empty);

        var queryWorkItems = AIFunctionFactory.Create(
            async (string? wiqlFilter, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(project))
                {
                    return "Azure DevOps plugin is missing 'organization' or 'project' configuration.";
                }

                var where = string.IsNullOrWhiteSpace(wiqlFilter)
                    ? "[System.TeamProject] = @project AND [System.State] <> 'Closed'"
                    : wiqlFilter;
                var wiql = new { query = $"SELECT [System.Id], [System.Title], [System.State], [System.WorkItemType] FROM WorkItems WHERE {where} ORDER BY [System.ChangedDate] DESC" };

                using var client = CreateClient(pat);
                using var content = new StringContent(JsonSerializer.Serialize(wiql), Encoding.UTF8, "application/json");
                using var resp = await SafeEndpointClient.PostAsync(
                    client,
                    $"{baseUrl}/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/wiql?api-version=7.1&$top=10",
                    content,
                    ct);

                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"Azure DevOps API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
                }

                return body;
            },
            name: "devops_query_work_items",
            description: "Queries User Stories, Bugs, and Tasks in the configured Azure DevOps project.");

        var getWorkItem = AIFunctionFactory.Create(
            async (int id, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(project))
                {
                    return "Azure DevOps plugin is missing 'organization' or 'project' configuration.";
                }

                using var client = CreateClient(pat);
                using var resp = await SafeEndpointClient.GetAsync(client,
                    $"{baseUrl}/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/workitems/{id}?api-version=7.1",
                    ct);

                var body = await resp.Content.ReadAsStringAsync(ct);
                return resp.IsSuccessStatusCode ? body : throw new HttpRequestException(
                    $"Azure DevOps API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
            },
            name: "devops_get_work_item",
            description: "Gets full details of an Azure DevOps work item/story by ID.");

        var createWorkItemCore = AIFunctionFactory.Create(
            async (string type, string title, string description, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(project))
                {
                    return "Azure DevOps plugin is missing 'organization' or 'project' configuration.";
                }

                var effectiveType = string.IsNullOrWhiteSpace(type) ? "User Story" : type.Trim();
                var patch = new[]
                {
                    new { op = "add", path = "/fields/System.Title", value = title },
                    new { op = "add", path = "/fields/System.Description", value = description }
                };

                using var client = CreateClient(pat);
                using var content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json");
                using var resp = await SafeEndpointClient.PostAsync(
                    client,
                    $"{baseUrl}/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/workitems/${Uri.EscapeDataString(effectiveType)}?api-version=7.1",
                    content,
                    ct);

                var body = await resp.Content.ReadAsStringAsync(ct);
                return resp.IsSuccessStatusCode ? body : throw new HttpRequestException(
                    $"Azure DevOps API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
            },
            name: "devops_create_work_item",
            description: "Creates a new Azure DevOps work item (e.g. User Story, Task, Bug) in the configured project.");

        AITool createTool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(createWorkItemCore)
            : createWorkItemCore;

        return [queryWorkItems, getWorkItem, createTool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = (string.IsNullOrWhiteSpace(entry.EndpointOrCommand) ? "https://dev.azure.com" : entry.EndpointOrCommand.Trim()).TrimEnd('/');
        var org = config.GetValueOrDefault("organization", string.Empty);
        var pat = config.GetValueOrDefault("pat", string.Empty);

        if (string.IsNullOrWhiteSpace(org))
        {
            return new PluginTestResult(false, "Azure DevOps organization is required.");
        }

        try
        {
            using var client = CreateClient(pat);
            using var resp = await SafeEndpointClient.GetAsync(client,
                $"{baseUrl}/{Uri.EscapeDataString(org)}/_apis/projects?api-version=7.1",
                ct);

            if (resp.IsSuccessStatusCode)
            {
                return new PluginTestResult(true, $"Connected to Azure DevOps ({(int)resp.StatusCode}).");
            }

            return new PluginTestResult(false, $"Azure DevOps returned HTTP {(int)resp.StatusCode}.");
        }
        catch (Polly.Timeout.TimeoutRejectedException) when (!ct.IsCancellationRequested)
        {
            return new PluginTestResult(false, "Connecting to Azure DevOps timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new PluginTestResult(false, ex is HttpRequestException
                ? "Could not reach Azure DevOps."
                : "Azure DevOps request timed out.");
        }
    }

    private HttpClient CreateClient(string pat)
    {
        var client = SafeEndpointClient.Create(httpClientFactory);
        if (!string.IsNullOrWhiteSpace(pat))
        {
            var tokenBytes = Encoding.ASCII.GetBytes($":{pat}");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(tokenBytes));
        }
        return client;
    }
}
