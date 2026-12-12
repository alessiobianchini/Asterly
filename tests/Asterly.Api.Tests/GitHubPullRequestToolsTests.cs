using System.Net;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public class GitHubPullRequestToolsTests
{
    private sealed record Seen(HttpMethod Method, string PathAndQuery, string? Body);

    private sealed class Recorder
    {
        public List<Seen> Requests { get; } = [];
    }

    private sealed class RoutingFactory(Recorder recorder, Func<HttpRequestMessage, (HttpStatusCode, string)> route) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(recorder, route));
    }

    private sealed class Handler(Recorder recorder, Func<HttpRequestMessage, (HttpStatusCode, string)> route) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            recorder.Requests.Add(new Seen(request.Method, request.RequestUri!.PathAndQuery, body));
            var (status, json) = route(request);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static PluginRegistryEntry Entry() => new()
    {
        EndpointOrCommand = "https://api.github.test",
        ConfigJson = """{"owner":"acme","repo":"app","token":"ghp_supersecrettoken123456"}""",
    };

    private static IReadOnlyList<AITool> Tools(Recorder recorder, Func<HttpRequestMessage, (HttpStatusCode, string)> route, ApprovalPolicy policy = ApprovalPolicy.None) =>
        new GitHubPluginProvider(new RoutingFactory(recorder, route)).CreateTools(Entry(), new BotDefinition { ApprovalPolicy = policy });

    private static AIFunction Tool(IReadOnlyList<AITool> tools, string name)
    {
        var tool = tools.Single(t => t.Name == name);
        return tool as AIFunction ?? throw new InvalidOperationException($"{name} is approval-gated");
    }

    private static async Task<string> Invoke(AIFunction tool, params (string Key, object? Value)[] args) =>
        (await tool.InvokeAsync(new AIFunctionArguments(args.ToDictionary(a => a.Key, a => a.Value))))?.ToString() ?? string.Empty;

    [Fact]
    public async Task ListsPullRequestsWithTheHeadShaTheOwnerMustCheck()
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.OK,
            """[{"number":7,"title":"feat: x","state":"open","draft":false,"html_url":"https://github.test/pr/7","updated_at":"2026-12-07T10:00:00Z","head":{"ref":"feat/x","sha":"abc1234"}}]"""));

        var json = await Invoke(Tool(tools, "github_list_pull_requests"));

        using var doc = JsonDocument.Parse(json);
        var pr = doc.RootElement[0];
        Assert.Equal(7, pr.GetProperty("number").GetInt32());
        Assert.Equal("feat/x", pr.GetProperty("headRef").GetString());
        Assert.Equal("abc1234", pr.GetProperty("headSha").GetString());
        Assert.StartsWith("/repos/acme/app/pulls?state=open", recorder.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task GetsOnePullRequestWithMergeabilityAndSize()
    {
        var tools = Tools(new Recorder(), _ => (HttpStatusCode.OK,
            """{"number":7,"title":"t","state":"open","draft":false,"merged":false,"mergeable":true,"mergeable_state":"clean","additions":10,"deletions":2,"changed_files":3,"html_url":"u","head":{"ref":"b","sha":"abc1234"},"base":{"ref":"main"}}"""));

        using var doc = JsonDocument.Parse(await Invoke(Tool(tools, "github_get_pull_request"), ("number", 7)));

        var root = doc.RootElement;
        Assert.True(root.GetProperty("mergeable").GetBoolean());
        Assert.Equal("clean", root.GetProperty("mergeableState").GetString());
        Assert.Equal(10, root.GetProperty("additions").GetInt32());
        Assert.Equal("main", root.GetProperty("baseRef").GetString());
    }

    private static (HttpStatusCode, string) ChecksRoute(HttpRequestMessage request, string checkRuns, string status = """{"state":"success","statuses":[]}""") =>
        request.RequestUri!.AbsolutePath.EndsWith("/status") ? (HttpStatusCode.OK, status) : (HttpStatusCode.OK, checkRuns);

    [Fact]
    public async Task ChecksAreSuccessOnlyWhenEveryRunFinishedGreen()
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, r => ChecksRoute(r,
            """{"check_runs":[{"name":"build","status":"completed","conclusion":"success","html_url":"u1"},{"name":"lint","status":"completed","conclusion":"neutral","html_url":"u2"}]}""",
            """{"state":"success","statuses":[{"context":"GitGuardian","state":"success","target_url":"u3"}]}"""));

        using var doc = JsonDocument.Parse(await Invoke(Tool(tools, "github_get_checks"), ("sha", "abc1234")));

        Assert.Equal("success", doc.RootElement.GetProperty("state").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("checks").GetArrayLength());
        Assert.Contains(recorder.Requests, r => r.PathAndQuery.StartsWith("/repos/acme/app/commits/abc1234/check-runs"));
    }

    [Fact]
    public async Task AFailedRunMakesTheWholeStateFailure()
    {
        var tools = Tools(new Recorder(), r => ChecksRoute(r,
            """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"},{"name":"tests","status":"completed","conclusion":"failure"}]}"""));

        using var doc = JsonDocument.Parse(await Invoke(Tool(tools, "github_get_checks"), ("sha", "abc1234")));

        Assert.Equal("failure", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ARunStillInProgressIsPendingNotGreen()
    {
        var tools = Tools(new Recorder(), r => ChecksRoute(r,
            """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"},{"name":"tests","status":"in_progress","conclusion":null}]}"""));

        using var doc = JsonDocument.Parse(await Invoke(Tool(tools, "github_get_checks"), ("sha", "abc1234")));

        Assert.Equal("pending", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task NoChecksAtAllIsNotReportedAsGreen()
    {
        var tools = Tools(new Recorder(), r => ChecksRoute(r, """{"check_runs":[]}""", """{"state":"pending","statuses":[]}"""));

        using var doc = JsonDocument.Parse(await Invoke(Tool(tools, "github_get_checks"), ("sha", "abc1234")));

        Assert.Equal("none", doc.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../../etc/passwd")]
    [InlineData("abc 123")]
    [InlineData("abc?x=1")]
    public async Task RefsThatCouldRedirectTheRequestAreRefusedBeforeAnyCall(string sha)
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.OK, "{}"));

        var result = await Invoke(Tool(tools, "github_get_checks"), ("sha", sha));

        Assert.Contains("valid", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(recorder.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task NumbersMustBePositive(int number)
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.OK, "{}"));

        var result = await Invoke(Tool(tools, "github_get_pull_request"), ("number", number));

        Assert.Contains("positive", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task CommentPostsTheBodyToTheIssueOrPullRequest()
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.Created, """{"id":1,"html_url":"https://github.test/c/1"}"""));

        var result = await Invoke(Tool(tools, "github_comment"), ("number", 7), ("body", "Claiming this."));

        var request = recorder.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/repos/acme/app/issues/7/comments", request.PathAndQuery);
        Assert.Contains("Claiming this.", request.Body);
        Assert.Contains("https://github.test/c/1", result);
    }

    [Fact]
    public async Task EmptyCommentIsRefused()
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.Created, "{}"));

        var result = await Invoke(Tool(tools, "github_comment"), ("number", 7), ("body", "  "));

        Assert.Contains("empty", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task HttpErrorsSurfaceWithTheTokenRedacted()
    {
        var tools = Tools(new Recorder(), _ => (HttpStatusCode.Unauthorized, """{"message":"Bad credentials ghp_supersecrettoken123456"}"""));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Invoke(Tool(tools, "github_list_pull_requests")));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.DoesNotContain("ghp_supersecrettoken123456", error.Message);
    }

    [Fact]
    public void NoToolCanChangeRepositoryContentOrMerge()
    {
        var names = Tools(new Recorder(), _ => (HttpStatusCode.OK, "{}")).Select(t => t.Name).ToList();

        Assert.Contains("github_get_checks", names);
        Assert.DoesNotContain(names, n => n.Contains("merge") || n.Contains("push") || n.Contains("approve") || n.Contains("delete") || n.Contains("branch"));
    }

    [Fact]
    public void OnlyTheCommentToolIsGatedByTheApprovalPolicy()
    {
        var tools = Tools(new Recorder(), _ => (HttpStatusCode.OK, "{}"), ApprovalPolicy.CriticalOnly);

        Assert.IsNotType<ApprovalRequiredAIFunction>(tools.Single(t => t.Name == "github_list_pull_requests"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(tools.Single(t => t.Name == "github_get_pull_request"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(tools.Single(t => t.Name == "github_get_checks"));
        Assert.IsType<ApprovalRequiredAIFunction>(tools.Single(t => t.Name == "github_comment"));
    }

    [Fact]
    public void GithubCommentIsAnExternalWriteAndNeedsAHuman() =>
        Assert.False(ApprovalClassificationRegistry.IsKnownLowRiskTool("github_comment")); // Tier 3 since #284

    [Theory]
    [InlineData("github_list_pull_requests")]
    [InlineData("github_get_pull_request")]
    [InlineData("github_get_checks")]
    public void NewToolsAreKnownAndNotTreatedAsCritical(string toolName) =>
        Assert.True(ApprovalClassificationRegistry.IsKnownLowRiskTool(toolName));

    [Theory]
    [InlineData("x/../../user/emails")]
    [InlineData("acme/app/extra")]
    [InlineData("acme/app?x=1")]
    [InlineData("acme/app#frag")]
    [InlineData("acme/a%2e%2e")]
    [InlineData("./app")]
    [InlineData("acme/..")]
    public async Task RepoArgumentThatCouldChangeThePath_IsRefusedBeforeAnyRequest(string repo)
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.OK, """{"full_name":"x"}"""));

        var output = await Invoke(Tool(tools, "github_get_repo_info"), ("repo", repo));

        Assert.Empty(recorder.Requests);
        Assert.Contains("Invalid repo", output);
    }

    [Theory]
    [InlineData("octocat/hello-world", "/repos/octocat/hello-world")]
    [InlineData("a.b/c-d_e", "/repos/a.b/c-d_e")]
    public async Task ValidRepoArgument_StillReachesThatRepository(string repo, string expectedPath)
    {
        var recorder = new Recorder();
        var tools = Tools(recorder, _ => (HttpStatusCode.OK, """{"full_name":"x","private":false}"""));

        await Invoke(Tool(tools, "github_get_repo_info"), ("repo", repo));

        Assert.Equal(expectedPath, recorder.Requests.Single().PathAndQuery);
    }
}
