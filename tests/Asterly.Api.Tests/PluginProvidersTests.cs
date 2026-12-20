using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

public class PluginProvidersTests
{
    [Fact]
    public void PluginConfigHelper_RedactsAndPreservesSecretsOnMerge()
    {
        var original = """{"owner":"octo","repo":"maf","token":"ghp_secret123"}""";
        var redacted = PluginConfigHelper.RedactConfigJson(original);

        Assert.DoesNotContain("ghp_secret123", redacted);
        Assert.Contains("***", redacted);
        Assert.Contains("octo", redacted);

        var merged = PluginConfigHelper.MergeConfigJson(original, """{"owner":"octo2","repo":"maf","token":"***"}""");
        var map = PluginConfigHelper.ReadStringMap(merged);
        Assert.Equal("octo2", map["owner"]);
        Assert.Equal("ghp_secret123", map["token"]);
    }

    [Fact]
    public void RuntimeAgentFactory_AttachesBoundEnabledPluginToolsWithApprovalGate()
    {
        var github = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "GitHub",
            Kind = GitHubPluginProvider.PluginKind,
            EndpointOrCommand = "https://api.github.com",
            IsEnabled = true,
            ConfigJson = """{"owner":"acme","repo":"app","token":"t"}"""
        };
        var devopsDisabled = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "AzureDevOps",
            Kind = AzureDevOpsPluginProvider.PluginKind,
            EndpointOrCommand = "https://dev.azure.com",
            IsEnabled = false,
            ConfigJson = """{"organization":"org","project":"proj","pat":"p"}"""
        };

        var bot = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = "PM",
            ApprovalPolicy = ApprovalPolicy.CriticalOnly,
            PluginBindingsJson = JsonSerializer.Serialize(new[] { github.Id.ToString(), devopsDisabled.Id.ToString() })
        };
        var endpoint = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "freellmapi",
            BaseUrl = "http://localhost:8000/v1",
            ApiKey = "k",
            ModelId = "default"
        };

        var httpFactory = new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var factory = new RuntimeAgentFactory(
            new OpenAiCompatibleClientFactory(),
            [new GitHubPluginProvider(httpFactory), new AzureDevOpsPluginProvider(httpFactory)]);

        var agent = factory.CreateAgent(bot, endpoint, [github, devopsDisabled]);
        var chatOptions = agent.GetService<ChatOptions>();

        Assert.NotNull(chatOptions?.Tools);
        var toolNames = chatOptions!.Tools.Select(t => t.Name).ToList();
        Assert.Contains("propose_critical_decision", toolNames);
        Assert.Contains("github_list_issues", toolNames);
        Assert.Contains("github_get_repo_info", toolNames);
        Assert.Contains("github_create_issue", toolNames);
        Assert.DoesNotContain("devops_query_work_items", toolNames);

        var createIssueTool = chatOptions.Tools.First(t => t.Name == "github_create_issue");
        Assert.IsType<ApprovalRequiredAIFunction>(createIssueTool);
    }

    [Fact]
    public void CliAgentPluginProvider_EnforcesAllowlistWorkspaceSandboxAndApprovalGate()
    {
        Assert.True(CliAgentPluginProvider.IsAllowedCommand("claude"));
        Assert.True(CliAgentPluginProvider.IsAllowedCommand("agy"));
        Assert.False(CliAgentPluginProvider.IsAllowedCommand("powershell"));

        var allowed = CliAgentPluginProvider.ParseAllowedWorkspaces(@"D:\Git\Ale\MAFBot");
        Assert.True(CliAgentPluginProvider.IsPathWithinAllowedRoots(@"D:\Git\Ale\MAFBot\src", allowed));
        Assert.False(CliAgentPluginProvider.IsPathWithinAllowedRoots(@"C:\Windows\System32", allowed));

        var provider = new CliAgentPluginProvider();
        var entry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "CliAgent",
            Kind = CliAgentPluginProvider.PluginKind,
            EndpointOrCommand = "agy",
            IsEnabled = true,
            ConfigJson = """{"allowedWorkspaces":"D:\\Git\\Ale\\MAFBot","timeoutSeconds":"60"}"""
        };
        var bot = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Coder",
            ApprovalPolicy = ApprovalPolicy.CriticalOnly
        };

        var tools = provider.CreateTools(entry, bot.ApprovalPolicy);
        var cliTool = Assert.Single(tools);
        Assert.Equal("cli_run_agent", cliTool.Name);
        Assert.IsType<ApprovalRequiredAIFunction>(cliTool);
    }

    [Fact]
    public void RecommendedPlugins_EnforceSecurityGuardsAndApprovalGates()
    {
        Assert.True(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri("http://127.0.0.1:8080")));
        Assert.True(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri("http://192.168.1.10/api")));
        Assert.False(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri("https://learn.microsoft.com")));

        Assert.True(SqlReadOnlyPluginProvider.IsReadOnlySelect("SELECT id, name FROM Bots", out _));
        Assert.False(SqlReadOnlyPluginProvider.IsReadOnlySelect("DROP TABLE Bots", out _));
        Assert.False(SqlReadOnlyPluginProvider.IsReadOnlySelect("SELECT 1; DELETE FROM Bots", out _));
        Assert.False(SqlReadOnlyPluginProvider.IsReadOnlySelect("PRAGMA table_info(Bots)", out _));

        var httpFactory = new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "PM", ApprovalPolicy = ApprovalPolicy.CriticalOnly };

        var jiraTools = new JiraPluginProvider(httpFactory).CreateTools(
            new PluginRegistryEntry { Name = "Jira", Kind = JiraPluginProvider.PluginKind, EndpointOrCommand = "https://acme.atlassian.net" },
            bot.ApprovalPolicy);
        Assert.IsType<ApprovalRequiredAIFunction>(jiraTools.First(t => t.Name == "jira_create_issue"));

        var notifierTools = new NotifierPluginProvider(httpFactory).CreateTools(
            new PluginRegistryEntry { Name = "Notifier", Kind = NotifierPluginProvider.PluginKind, EndpointOrCommand = "https://hooks.slack.com/services/x" },
            bot.ApprovalPolicy);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(notifierTools));
    }

    [Fact]
    public void RuntimeAgentFactory_ResolvesPerBotBindingsFromBothPluginAndMcpLists()
    {
        var webSearch = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "WebSearch",
            Kind = WebSearchPluginProvider.PluginKind,
            EndpointOrCommand = "https://api.duckduckgo.com",
            IsEnabled = true,
            ConfigJson = """{"provider":"duckduckgo"}"""
        };
        var mcpEntry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "CustomMcp",
            Kind = McpPluginProvider.PluginKind,
            EndpointOrCommand = "",
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var botWithWeb = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Researcher",
            ApprovalPolicy = ApprovalPolicy.None,
            PluginBindingsJson = JsonSerializer.Serialize(new[] { webSearch.Id.ToString() }),
            McpServerIdsJson = JsonSerializer.Serialize(new[] { mcpEntry.Id.ToString() })
        };
        var botWithoutPlugins = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = "PlainBot",
            ApprovalPolicy = ApprovalPolicy.None,
            PluginBindingsJson = "[]",
            McpServerIdsJson = "[]"
        };

        var endpoint = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "freellmapi",
            BaseUrl = "http://localhost:8000/v1",
            ApiKey = "k",
            ModelId = "default"
        };

        var httpFactory = new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var factory = new RuntimeAgentFactory(
            new OpenAiCompatibleClientFactory(),
            [new WebSearchPluginProvider(httpFactory), new StubMcpPluginProvider()],
            configuration: TestConfiguration.NoFloor());

        var withAgent = factory.CreateAgent(botWithWeb, endpoint, [webSearch, mcpEntry]);
        var withoutAgent = factory.CreateAgent(botWithoutPlugins, endpoint, [webSearch, mcpEntry]);

        Assert.Contains("web_search", withAgent.GetService<ChatOptions>()!.Tools!.Select(t => t.Name));
        Assert.Contains("mcp_test", withAgent.GetService<ChatOptions>()!.Tools!.Select(t => t.Name));
        Assert.Empty(withoutAgent.GetService<ChatOptions>()!.Tools!);
    }

    [Fact]
    public async Task PluginsApi_RejectsInvalidHttpEndpointUrl_AndSeederAddsMissingBuiltIns()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-seed-plugins-{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            });

            var client = factory.CreateAuthenticatedClient();
            var badResp = await client.PostAsJsonAsync("/api/plugins", new
            {
                name = "BadGitHub",
                kind = "builtin:github",
                endpointOrCommand = "not-a-valid-url",
                isEnabled = false,
                configJson = "{}"
            });
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            await DbSeeder.SeedAsync(db);
            Assert.False(db.PluginRegistryEntries.Any());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task PluginsApi_RedactsSecretsAndTestsConnection()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-plugins-{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(req =>
                    {
                        if (req.RequestUri?.AbsoluteUri.Contains("api.github.com/repos/acme/maf") == true)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("""{"full_name":"acme/maf"}""")
                            };
                        }
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }));
                });
            });

            var client = factory.CreateAuthenticatedClient();
            var createResp = await client.PostAsJsonAsync("/api/plugins", new
            {
                name = "GitHub",
                kind = "builtin:github",
                endpointOrCommand = "https://api.github.com",
                isEnabled = true,
                configJson = """{"owner":"acme","repo":"maf","token":"ghp_real_secret"}"""
            });
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var createdRaw = await createResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("ghp_real_secret", createdRaw);
            Assert.Contains("***", createdRaw);

            var gh = await createResp.Content.ReadFromJsonAsync<PluginDto>();
            Assert.NotNull(gh);

            var testResp = await client.PostAsync($"/api/plugins/{gh.Id}/test", null);
            testResp.EnsureSuccessStatusCode();
            var testResult = await testResp.Content.ReadFromJsonAsync<TestResultDto>();
            Assert.NotNull(testResult);
            Assert.True(testResult.Ok);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task PluginsApi_TestConnectionException_RedactsUrlCredentialsAndTokens()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-plugin-exception-{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBotPluginProvider>();
                    services.AddSingleton<IBotPluginProvider>(new ThrowingTestPluginProvider());
                });
            });

            using var client = factory.CreateAuthenticatedClient();
            var createResponse = await client.PostAsJsonAsync("/api/plugins", new
            {
                name = "Throwing MCP",
                kind = ThrowingTestPluginProvider.PluginKind,
                endpointOrCommand = "https://plugins.example.test",
                isEnabled = true,
                configJson = "{}"
            });
            Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
            var plugin = await createResponse.Content.ReadFromJsonAsync<PluginDto>();
            Assert.NotNull(plugin);

            using var testResponse = await client.PostAsync($"/api/plugins/{plugin.Id}/test", null);
            testResponse.EnsureSuccessStatusCode();
            var result = await testResponse.Content.ReadFromJsonAsync<TestResultDto>();

            Assert.NotNull(result);
            Assert.False(result.Ok);
            Assert.StartsWith("Connection test failed:", result.Message, StringComparison.Ordinal);
            Assert.Contains("https://alice:***@plugins.example.test", result.Message, StringComparison.Ordinal);
            Assert.Contains("token=***", result.Message, StringComparison.Ordinal);
            Assert.Contains("ghp_***", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ThrowingTestPluginProvider.Password, result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ThrowingTestPluginProvider.QueryToken, result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ThrowingTestPluginProvider.GitHubToken, result.Message, StringComparison.Ordinal);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData("github", "GitHub")]
    [InlineData("jira", "Jira")]
    [InlineData("devops", "Azure DevOps")]
    public async Task TestConnection_ResilienceTimeout_ReturnsReadableProviderFailure(string kind, string providerName)
    {
        var factory = new StubHttpClientFactory(_ => throw new Polly.Timeout.TimeoutRejectedException());
        IBotPluginProvider provider = kind switch
        {
            "github" => new GitHubPluginProvider(factory),
            "jira" => new JiraPluginProvider(factory),
            _ => new AzureDevOpsPluginProvider(factory)
        };
        var entry = new PluginRegistryEntry
        {
            EndpointOrCommand = "https://example.test",
            ConfigJson = """{"organization":"acme"}"""
        };

        var result = await provider.TestConnectionAsync(entry, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(providerName, result.Message);
        Assert.Contains("timed out", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("github", "github_list_issues", "GitHub")]
    [InlineData("github", "github_create_issue", "GitHub")]
    [InlineData("jira", "jira_get_issue", "Jira")]
    [InlineData("jira", "jira_create_issue", "Jira")]
    [InlineData("devops", "devops_get_work_item", "Azure DevOps")]
    [InlineData("devops", "devops_create_work_item", "Azure DevOps")]
    public async Task ProviderTool_HttpFailure_IsReportedAsFailure(string kind, string toolName, string providerName)
    {
        var factory = new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        IBotPluginProvider provider = kind switch
        {
            "github" => new GitHubPluginProvider(factory),
            "jira" => new JiraPluginProvider(factory),
            _ => new AzureDevOpsPluginProvider(factory)
        };
        var entry = new PluginRegistryEntry
        {
            EndpointOrCommand = "https://example.test",
            ConfigJson = """{"owner":"acme","repo":"repo","organization":"acme","project":"proj","projectKey":"PROJ"}"""
        };
        var tool = Assert.IsAssignableFrom<AIFunction>(provider.CreateTools(entry, ApprovalPolicy.None)
            .Single(t => t.Name == toolName));
        var args = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["title"] = "title",
            ["body"] = "body",
            ["summary"] = "summary",
            ["description"] = "description",
            ["projectKey"] = "PROJ",
            ["issueType"] = "Story",
            ["issueKey"] = "PROJ-1",
            ["id"] = 1,
            ["type"] = "Task"
        });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => tool.InvokeAsync(args).AsTask());

        Assert.Contains(providerName, error.Message);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Fact]
    public void McpPluginProvider_SplitCommandLine_PreservesQuotedPathsWithSpaces()
    {
        var parts = McpPluginProvider.SplitCommandLine(
            "npx -y @modelcontextprotocol/server-filesystem \"C:\\Users\\My Name\\Project Dir\"");

        Assert.Equal(
            ["npx", "-y", "@modelcontextprotocol/server-filesystem", "C:\\Users\\My Name\\Project Dir"],
            parts);
    }

    private sealed record PluginDto(Guid Id, string Name, string Kind, string EndpointOrCommand, bool IsEnabled, string ConfigJson);
    private sealed record TestResultDto(bool Ok, string Message);

    private sealed class StubMcpPluginProvider : IBotPluginProvider
    {
        public string Kind => McpPluginProvider.PluginKind;
        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
            [AIFunctionFactory.Create(() => "ok", "mcp_test")];
        public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            Task.FromResult(new PluginTestResult(true, "ok"));
    }

    private sealed class ThrowingTestPluginProvider : IBotPluginProvider
    {
        public const string PluginKind = "test:throwing-secrets";
        public const string Password = "url-password";
        public const string QueryToken = "query-token-value";
        public const string GitHubToken = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

        public string Kind => PluginKind;
        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) => [];
        public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            throw new InvalidOperationException(
                $"Connection refused for https://alice:{Password}@plugins.example.test/path?token={QueryToken}&auth=ghp_abcdefghijklmnopqrstuvwxyz0123456789");
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(handler));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
