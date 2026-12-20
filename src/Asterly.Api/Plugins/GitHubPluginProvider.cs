using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in GitHub plugin exposing repo inspection, issue listing, and approval-gated issue creation tools.
/// </summary>
public sealed class GitHubPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:github";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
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
                using var resp = await SafeEndpointClient.GetAsync(client,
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
                using var resp = await SafeEndpointClient.GetAsync(client, $"{baseUrl}/repos/{owner}/{repoName}", ct);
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
                using var resp = await SafeEndpointClient.PostAsync(client, $"{baseUrl}/repos/{owner}/{repoName}/issues", content, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(respBody)}", null, resp.StatusCode);
                }

                return respBody;
            },
            name: "github_create_issue",
            description: "Creates a new issue/story in the configured GitHub repository.");

        AITool createIssueTool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(createIssueCore)
            : createIssueCore;

        // Pull request tools act only on the configured repository (no repo override) and cannot merge, push or approve.
        var listPullRequests = AIFunctionFactory.Create(
            async (string? state = null, CancellationToken ct = default) =>
            {
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, null);
                if (err is not null) return err;

                var effectiveState = state?.Trim().ToLowerInvariant() is "closed" or "all" ? state.Trim().ToLowerInvariant() : "open";
                using var doc = await GetJsonAsync(token, $"{baseUrl}/repos/{owner}/{repoName}/pulls?state={effectiveState}&per_page=20", ct);
                var items = doc.RootElement.EnumerateArray().Select(p => new
                {
                    number = Int(p, "number"),
                    title = Str(p, "title"),
                    state = Str(p, "state"),
                    draft = Bool(p, "draft"),
                    headRef = Nested(p, "head", "ref"),
                    headSha = Nested(p, "head", "sha"),
                    updatedAt = Str(p, "updated_at"),
                    url = Str(p, "html_url")
                });
                return JsonSerializer.Serialize(items);
            },
            name: "github_list_pull_requests",
            description: "Lists pull requests of the configured GitHub repository (state: open, closed or all) with their head branch and head SHA.");

        var getPullRequest = AIFunctionFactory.Create(
            async (int number, CancellationToken ct = default) =>
            {
                if (number <= 0) return "The pull request number must be a positive integer.";
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, null);
                if (err is not null) return err;

                using var doc = await GetJsonAsync(token, $"{baseUrl}/repos/{owner}/{repoName}/pulls/{number}", ct);
                var p = doc.RootElement;
                return JsonSerializer.Serialize(new
                {
                    number = Int(p, "number"),
                    title = Str(p, "title"),
                    state = Str(p, "state"),
                    draft = Bool(p, "draft"),
                    merged = Bool(p, "merged"),
                    mergeable = p.TryGetProperty("mergeable", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False ? (bool?)m.GetBoolean() : null,
                    mergeableState = Str(p, "mergeable_state"),
                    headRef = Nested(p, "head", "ref"),
                    headSha = Nested(p, "head", "sha"),
                    baseRef = Nested(p, "base", "ref"),
                    additions = Int(p, "additions"),
                    deletions = Int(p, "deletions"),
                    changedFiles = Int(p, "changed_files"),
                    url = Str(p, "html_url")
                });
            },
            name: "github_get_pull_request",
            description: "Gets one pull request of the configured repository: state, mergeability, head SHA, size and URL.");

        var getChecks = AIFunctionFactory.Create(
            async (string sha, CancellationToken ct = default) =>
            {
                if (!IsSafeRef(sha)) return "The sha must be a valid commit SHA or branch name (letters, digits, '.', '_', '-', '/').";
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, null);
                if (err is not null) return err;

                var checks = new List<(string Name, string Status, string? Conclusion, string? Url)>();
                using (var runs = await GetJsonAsync(token, $"{baseUrl}/repos/{owner}/{repoName}/commits/{Uri.EscapeDataString(sha)}/check-runs?per_page=100", ct))
                {
                    if (runs.RootElement.TryGetProperty("check_runs", out var list))
                    {
                        checks.AddRange(list.EnumerateArray().Select(c => (Str(c, "name") ?? string.Empty, Str(c, "status") ?? string.Empty, Str(c, "conclusion"), Str(c, "html_url"))));
                    }
                }

                using (var statuses = await GetJsonAsync(token, $"{baseUrl}/repos/{owner}/{repoName}/commits/{Uri.EscapeDataString(sha)}/status", ct))
                {
                    if (statuses.RootElement.TryGetProperty("statuses", out var list))
                    {
                        checks.AddRange(list.EnumerateArray().Select(s => MapStatus(Str(s, "context") ?? string.Empty, Str(s, "state"), Str(s, "target_url"))));
                    }
                }

                return JsonSerializer.Serialize(new
                {
                    sha,
                    state = AggregateChecks(checks.Select(c => (c.Status, c.Conclusion))),
                    checks = checks.Select(c => new { name = c.Name, status = c.Status, conclusion = c.Conclusion, url = c.Url })
                });
            },
            name: "github_get_checks",
            description: "Gets the CI checks of a commit (head SHA or branch) of the configured repository. state is success only when every check finished green, failure when any failed, pending while some still run, none when there are no checks.");

        var commentCore = AIFunctionFactory.Create(
            async (int number, string body, CancellationToken ct = default) =>
            {
                if (number <= 0) return "The issue or pull request number must be a positive integer.";
                if (string.IsNullOrWhiteSpace(body)) return "The comment must not be empty.";
                var (owner, repoName, err) = ResolveRepo(defaultOwner, defaultRepo, null);
                if (err is not null) return err;

                using var client = CreateClient(token);
                using var content = new StringContent(JsonSerializer.Serialize(new { body }), Encoding.UTF8, "application/json");
                using var resp = await SafeEndpointClient.PostAsync(client, $"{baseUrl}/repos/{owner}/{repoName}/issues/{number}/comments", content, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(respBody)}", null, resp.StatusCode);
                }

                return respBody;
            },
            name: "github_comment",
            description: "Posts a comment on an issue or pull request of the configured repository (for example to claim an issue).");

        AITool commentTool = approvalPolicy != ApprovalPolicy.None
            ? new ApprovalRequiredAIFunction(commentCore)
            : commentCore;

        return [listIssues, getRepoInfo, createIssueTool, listPullRequests, getPullRequest, getChecks, commentTool];
    }

    private async Task<JsonDocument> GetJsonAsync(string token, string url, CancellationToken ct)
    {
        using var client = CreateClient(token);
        using var resp = await SafeEndpointClient.GetAsync(client, url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"GitHub API error ({(int)resp.StatusCode}): {SecretRedactor.Redact(body)}", null, resp.StatusCode);
        }

        return JsonDocument.Parse(body);
    }

    private static readonly System.Text.RegularExpressions.Regex SafeRef =
        new(@"^[A-Za-z0-9][A-Za-z0-9._/\-]{0,199}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A commit SHA or branch name that cannot change the request path or query.</summary>
    internal static bool IsSafeRef(string? value) => !string.IsNullOrEmpty(value) && SafeRef.IsMatch(value) && !value.Contains("..", StringComparison.Ordinal);

    private static readonly HashSet<string> FailedConclusions =
        ["failure", "timed_out", "cancelled", "action_required", "startup_failure", "stale"];

    /// <summary>success only when every check finished green; failure beats pending; none when there is nothing to judge.</summary>
    internal static string AggregateChecks(IEnumerable<(string Status, string? Conclusion)> checks)
    {
        var list = checks.ToList();
        if (list.Count == 0) return "none";
        if (list.Any(c => c.Status == "completed" && c.Conclusion is not null && FailedConclusions.Contains(c.Conclusion))) return "failure";
        if (list.Any(c => c.Status != "completed")) return "pending";
        return "success";
    }

    private static (string Name, string Status, string? Conclusion, string? Url) MapStatus(string context, string? state, string? url) => state switch
    {
        "success" => (context, "completed", "success", url),
        "failure" or "error" => (context, "completed", "failure", url),
        _ => (context, "pending", null, url)
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Nested(JsonElement e, string outer, string inner) =>
        e.TryGetProperty(outer, out var o) && o.ValueKind == JsonValueKind.Object ? Str(o, inner) : null;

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
            using var resp = await SafeEndpointClient.GetAsync(client, targetUrl, ct);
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
            return new PluginTestResult(false, ex is HttpRequestException
                ? "Could not reach GitHub."
                : "GitHub request timed out.");
        }
    }

    private HttpClient CreateClient(string token)
    {
        var client = SafeEndpointClient.Create(httpClientFactory);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Asterly/1.0");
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
                // The value comes from the model and is spliced into the request path: dot segments, extra
                // slashes, '?', '#' or '%' would let a Tier 0 read tool reach another API path with the token (#297).
                if (!IsValidRepoSegment(parts[0]) || !IsValidRepoSegment(parts[1]))
                {
                    return (string.Empty, string.Empty, "Invalid repo: expected 'owner/name' using letters, digits, '-', '_' and '.'.");
                }

                return (parts[0], parts[1], null);
            }
        }

        if (string.IsNullOrWhiteSpace(defaultOwner) || string.IsNullOrWhiteSpace(defaultRepo))
        {
            return (string.Empty, string.Empty, "GitHub plugin is missing 'owner' or 'repo' configuration.");
        }

        return (defaultOwner, defaultRepo, null);
    }

    private static bool IsValidRepoSegment(string segment) =>
        segment is not ("." or "..") && System.Text.RegularExpressions.Regex.IsMatch(segment, @"^[A-Za-z0-9_.\-]+\z");

    private static string NormalizeBaseUrl(string? raw, string fallback)
        => (string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim()).TrimEnd('/');
}
