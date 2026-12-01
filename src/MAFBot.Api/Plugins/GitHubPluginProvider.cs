using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Plugins;

/// <summary>
/// Built-in GitHub plugin exposing repo inspection, issue listing, and approval-gated issue creation tools.
/// </summary>
public sealed class GitHubPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:github";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, BotDefinition bot)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = NormalizeBaseUrl(entry.EndpointOrCommand, "https://api.github.com");
        var defaultOwner = config.GetValueOrDefault("owner", string.Empty);
        var defaultRepo = config.GetValueOrDefault("repo", string.Empty);
        var token = config.GetValueOrDefault("token", string.Empty);

        var listIssues = AIFunctionFactory.Create(
            async (string? state = null, string? repo = null, CancellationToken ct = default) =>
            {
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, repo);
                if (err is not null) return err;

                var effectiveState = string.IsNullOrWhiteSpace(state) ? "open" : state.Trim();
                using var client = CreateClient(token);
                using var resp = await client.GetAsync(
                    $"{baseUrl}/repos/{owner}/{repoName}/issues?state={Uri.EscapeDataString(effectiveState)}&per_page=10",
                    ct);

                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
                }

                using var doc = JsonDocument.Parse(body);
                var items = doc.RootElement.EnumerateArray()
                    .Select(i => new
                    {
                        number = i.TryGetProperty("number", out var n) ? n.GetInt32() : 0,
                        title = i.TryGetProperty("title", out var t) ? t.GetString() : string.Empty,
                        state = i.TryGetProperty("state", out var s) ? s.GetString() : string.Empty,
                        url = i.TryGetProperty("html_url", out var u) ? u.GetString() : string.Empty
                    });

                return JsonSerializer.Serialize(items);
            },
            name: "github_list_issues",
            description: "Lists issues/stories from the configured GitHub repository.");

        var getRepoInfo = AIFunctionFactory.Create(
            async (string? repo = null, CancellationToken ct = default) =>
            {
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, repo);
                if (err is not null) return err;

                using var client = CreateClient(token);
                using var resp = await client.GetAsync($"{baseUrl}/repos/{owner}/{repoName}", ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                return JsonSerializer.Serialize(new
                {
                    fullName = root.TryGetProperty("full_name", out var fn) ? fn.GetString() : $"{owner}/{repoName}",
                    description = root.TryGetProperty("description", out var d) ? d.GetString() : string.Empty,
                    defaultBranch = root.TryGetProperty("default_branch", out var db) ? db.GetString() : string.Empty,
                    stars = root.TryGetProperty("stargazers_count", out var st) ? st.GetInt32() : 0,
                    openIssues = root.TryGetProperty("open_issues_count", out var oi) ? oi.GetInt32() : 0
                });
            },
            name: "github_get_repo_info",
            description: "Gets metadata and open issue count for the configured GitHub repository.");

        var createIssueCore = AIFunctionFactory.Create(
            async (string title, string body, string? repo = null, CancellationToken ct = default) =>
            {
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, repo);
                if (err is not null) return err;

                using var client = CreateClient(token);
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { title, body }),
                    Encoding.UTF8,
                    "application/json");
                using var resp = await client.PostAsync($"{baseUrl}/repos/{owner}/{repoName}/issues", content, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(respBody)}", null, resp.StatusCode);
                }

                return respBody;
            },
            name: "github_create_issue",
            description: "Creates a new issue/story in the configured GitHub repository.");

        AITool createIssueTool = bot.ApprovalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(createIssueCore)
            : createIssueCore;

        return [listIssues, getRepoInfo, createIssueTool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var baseUrl = NormalizeBaseUrl(entry.EndpointOrCommand, "https://api.github.com");
        var owner = config.GetValueOrDefault("owner", string.Empty);
        var repo = config.GetValueOrDefault("repo", string.Empty);
        var token = config.GetValueOrDefault("token", string.Empty);

        var targetUrl = !string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(repo)
            ? $"{baseUrl}/repos/{owner}/{repo}"
            : $"{baseUrl}/user";

        try
        {
            using var client = CreateClient(token);
            using var resp = await client.GetAsync(targetUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                return new PluginTestResult(true, $"Connected to GitHub ({(int)resp.StatusCode}).");
            }

            return new PluginTestResult(false, $"GitHub returned HTTP {(int)resp.StatusCode}.");
        }
        catch (Polly.Timeout.TimeoutRejectedException) when (!ct.IsCancellationRequested)
        {
            return new PluginTestResult(false, "Connecting to GitHub timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new PluginTestResult(false, $"Failed to reach GitHub: {ex.Message}");
        }
    }

    private HttpClient CreateClient(string token)
    {
        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MAFBot/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static (string Owner, string Repo, string? Error) ResolveRepo(string defaultOwner, string defaultRepo, string? overrideRepo)
    {
        if (!string.IsNullOrWhiteSpace(overrideRepo) && overrideRepo.Contains('/'))
        {
            var parts = overrideRepo.Split('/', 2, StringSplitOptions.TrimEntries);
            if (!string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                return (parts[0], parts[1], null);
            }
        }

        if (string.IsNullOrWhiteSpace(defaultOwner) || string.IsNullOrWhiteSpace(defaultRepo))
        {
            return (string.Empty, string.Empty, "GitHub plugin is missing 'owner' or 'repo' configuration.");
        }

        return (defaultOwner, defaultRepo, null);
    }

    private static string NormalizeBaseUrl(string? raw, string fallback)
        => (string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim()).TrimEnd('/');
}
