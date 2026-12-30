using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class RuntimeAgentFactoryTests
{
    [Theory]
    [InlineData("Developer", "Test-driven development")]
    [InlineData("developer", "Test-driven development")]
    [InlineData("Tester", "Test-driven development")]
    [InlineData("QAEngineer", "Test-driven development")]
    [InlineData("Architect", "Scoped planning")]
    [InlineData("ProductOwner", "Scoped planning")]
    [InlineData("UxUiDesigner", "Design exploration")]
    [InlineData("Critic", "Evidence-based review")]
    [InlineData("SecurityEngineer", "Evidence-based review")]
    [InlineData("DevOpsEngineer", "Systematic debugging")]
    [InlineData("Researcher", "Evidence before claims")]
    [InlineData("Unrecognized", "Evidence before claims")]
    public void RuntimeAgentFactory_SelectsDefaultSkillsForStarterRoles(string name, string skill)
    {
        var bot = CreateBot();
        bot.Name = name;
        var agent = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()))
            .CreateAgent(bot, CreateEndpoint());

        Assert.Contains(skill, Assert.IsType<ChatClientAgent>(agent).Instructions);
    }

    [Theory]
    [InlineData("Developer", true)]
    [InlineData("QAEngineer", true)]
    [InlineData("DevOpsEngineer", true)]
    [InlineData("Architect", true)]
    [InlineData("Critic", true)]
    [InlineData("Researcher", false)]
    [InlineData("UxUiDesigner", true)]
    public void RuntimeAgentFactory_AddsConventionsAndMemoryFirstToTechnicalAndDesignRoles(string name, bool expected)
    {
        var bot = CreateBot();
        bot.Name = name;
        var instructions = Assert.IsType<ChatClientAgent>(
            new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient())).CreateAgent(bot, CreateEndpoint())).Instructions;

        Assert.Equal(expected, instructions!.Contains("Asterly conventions"));
        Assert.Equal(expected, instructions.Contains("Memory first"));
    }

    [Fact]
    public void DefaultSkillCatalog_ConventionsAndMemoryFirstCoverTheRulesFromTheAudit()
    {
        var conventions = DefaultSkillCatalog.Skills.Single(s => s.Id == "asterly-conventions").Instructions;
        Assert.Contains("Conventional Commits", conventions);
        Assert.Contains("Co-Authored-By", conventions);
        Assert.Contains("head SHA", conventions);
        Assert.Contains("#113", conventions);
        // Issue 990 / decision 0021: the docs-only and test-only lane of 0006 is gone, so the skill may not grant it either.
        Assert.DoesNotContain("Only the owner merges", conventions);
        Assert.DoesNotContain("Merge only what", conventions);
        Assert.DoesNotContain("docs-only", conventions);
        Assert.DoesNotContain("test-only", conventions);
        Assert.Contains("Merging by bots", conventions);
        Assert.Contains("Bots never merge", conventions);
        Assert.Contains("the supervisor", conventions);
        Assert.Contains("names this PR number and head SHA", conventions);
        // Issue 993: AGENTS.md's web-lane bullet is the source of truth for the pnpm commands; the skill only points at
        // it, because the skill text sits above the docs in every non-general bot prompt and would win over them.
        Assert.Contains("web-lane bullet", conventions);
        Assert.DoesNotContain("pnpm lint", conventions);
        Assert.DoesNotContain("verifyDepsBeforeRun", conventions);
        // This line grants authority, so pin the invariant rather than a phrasing: no permissive modal may ever sit on
        // the same line as "merge" (decision 0021). Catches an appended exception clause, which a Contains prefix-match
        // on "Bots never merge" would wave through.
        foreach (var line in conventions.Split('\n').Select(l => l.Trim()))
        {
            Assert.False(Regex.IsMatch(line, @"\b(may|can|could|allowed to)\b.*\bmerg", RegexOptions.IgnoreCase),
                "The conventions skill grants a merge permission it must not: " + line);
        }

        var memory = DefaultSkillCatalog.Skills.Single(s => s.Id == "memory-first").Instructions;
        Assert.Contains("memory_search", memory);
        Assert.Contains(".story-", memory);
    }

    [Fact]
    public void RuntimeAgentFactory_CustomProfileOverridesAndDisablePreservePromptAndTools()
    {
        var bot = CreateBot(policy: ApprovalPolicy.None);
        bot.SkillProfile = "developer";
        bot.SkillOverridesJson = """{"test-driven-development":"Use the team's regression checklist.","systematic-debugging":null}""";
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()),
            configuration: TestConfiguration.NoFloor());

        var agent = Assert.IsType<ChatClientAgent>(factory.CreateAgent(bot, CreateEndpoint()));
        Assert.Contains("Use the team's regression checklist.", agent.Instructions);
        Assert.DoesNotContain("Systematic debugging", agent.Instructions);
        Assert.Contains(bot.SystemPrompt, agent.Instructions);
        Assert.Empty(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!);

        bot.SkillProfile = "general";
        agent = Assert.IsType<ChatClientAgent>(factory.CreateAgent(bot, CreateEndpoint()));
        Assert.DoesNotContain("Use the team's regression checklist.", agent.Instructions);
        Assert.DoesNotContain("Test-driven development", agent.Instructions);

        bot.DefaultSkillsEnabled = false;
        agent = Assert.IsType<ChatClientAgent>(factory.CreateAgent(bot, CreateEndpoint()));
        // Skills off leaves the role, the prompt and the non-overridable anti-hallucination policy only.
        Assert.StartsWith($"Role: {bot.RoleDescription}\n\n{bot.SystemPrompt}\n\n[Strict Anti-Hallucination Policy]", agent.Instructions);
        Assert.DoesNotContain("Evidence before claims", agent.Instructions);
    }

    [Fact]
    public void RuntimeAgentFactory_DoesNotOfferAgentSkillsWithoutBotAssignment()
    {
        var root = Path.Combine(Path.GetTempPath(), "asterly-factory-skills-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "pdf-tools");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "SKILL.md"), "---\nname: pdf-tools\ndescription: Work with PDFs.\n---\nSECRET-BODY\n");
            var bot = CreateBot(policy: ApprovalPolicy.None);
            var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), globalSkillsRoot: root);

            var agent = Assert.IsType<ChatClientAgent>(factory.CreateAgent(bot, CreateEndpoint()));

            Assert.DoesNotContain("pdf-tools", agent.Instructions);
            Assert.DoesNotContain("SECRET-BODY", agent.Instructions);
            Assert.DoesNotContain(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!, t => t.Name == "skill_load");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeAgentFactory_ListsOnlyAgentSkillsAssignedToTheBot()
    {
        var root = Path.Combine(Path.GetTempPath(), "asterly-factory-skills-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (name, description) in new[]
            {
                ("pdf-tools", "Work with PDFs."),
                ("spreadsheet-tools", "Work with spreadsheets.")
            })
            {
                var dir = Path.Combine(root, name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "SKILL.md"),
                    $"---\nname: {name}\ndescription: {description}\n---\nPrivate instructions for {name}.\n");
            }

            var bot = CreateBot(policy: ApprovalPolicy.None);
            bot.SkillOverridesJson = """{"agentSkills":["pdf-tools"]}""";
            var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), globalSkillsRoot: root);
            var agent = Assert.IsType<ChatClientAgent>(factory.CreateAgent(bot, CreateEndpoint()));

            Assert.Contains("- pdf-tools: Work with PDFs.", agent.Instructions);
            Assert.DoesNotContain("spreadsheet-tools", agent.Instructions);
            Assert.DoesNotContain("Private instructions", agent.Instructions);
            Assert.Contains(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!, t => t.Name == "skill_load");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // #829 AC2 at the seam that actually enforces it. The run path is the one place the floor matters for safety, and
    // RuntimeAgentFactory takes IConfiguration as its LAST OPTIONAL parameter (Agents/RuntimeAgentFactory.cs:14-21),
    // so a construction site that drops it yields ApprovalPolicyFloor.NoFloor and the bot runs unmonitored with green
    // CI. Asserting here, not only over HTTP, means the plumbing itself is covered: a removed argument turns this red.
    // Discriminator is the propose_critical_decision tool, present exactly when the effective policy is not None
    // (Agents/RuntimeAgentFactory.cs:146) - an approval-policy difference the HTTP layer cannot observe directly.
    // It uses Always rather than None as the "must raise" case because a below-floor None never prompts anyway.

    [Fact]
    public void RuntimeAgentFactory_AppliesAdminFloorToStoredNoneAtTheRunSeam()
    {
        var bot = CreateBot(policy: ApprovalPolicy.None);
        var agent = Assert.IsType<ChatClientAgent>(
            new RuntimeAgentFactory(
                new StubLlmClientFactory(new FakeChatClient()),
                configuration: FloorConfiguration("CriticalOnly")).CreateAgent(bot, CreateEndpoint()));

        Assert.Contains(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!,
            tool => tool.Name == CriticalDecisionTools.ProposeCriticalDecisionToolName);
        // Effective-only: the stored row is what it was, so deleting the key restores the user's own choice.
        Assert.Equal(ApprovalPolicy.None, bot.ApprovalPolicy);
    }

    [Fact]
    public void RuntimeAgentFactory_WithoutAFloorKeepsNoneUnmonitored()
    {
        var bot = CreateBot(policy: ApprovalPolicy.None);
        var agent = Assert.IsType<ChatClientAgent>(
            new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()),
                configuration: NoFloorConfiguration()).CreateAgent(bot, CreateEndpoint()));

        // The pre-829 behaviour, kept as the control: this is what the test above would also pass on if the floor
        // plumbing were missing, so the pair is what makes the positive case meaningful. The configuration is an
        // install that mentions the key nowhere (#852): omitting the argument is not how that is expressed.
        Assert.DoesNotContain(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!,
            tool => tool.Name == CriticalDecisionTools.ProposeCriticalDecisionToolName);
    }

    // #852: IConfiguration is the LAST OPTIONAL constructor parameter (Agents/RuntimeAgentFactory.cs:21), so a site
    // that drops it made ApprovalPolicyFloor.Resolve(null) answer NoFloor and every bot ran unmonitored with green
    // CI. Not knowing the floor is not the same as having none: it has to read as the restrictive answer, the way an
    // unreadable value already does (ApprovalPolicyFloor.cs:15-18). The control above is what a real no-floor install
    // does, so the pair pins both halves of the rule.
    [Fact]
    public void RuntimeAgentFactory_WithoutAnyConfigurationFailsClosedInsteadOfRunningUnmonitored()
    {
        var bot = CreateBot(policy: ApprovalPolicy.None);
        var agent = Assert.IsType<ChatClientAgent>(
            new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient())).CreateAgent(bot, CreateEndpoint()));

        Assert.Contains(agent.GetService<ChatClientAgentOptions>()!.ChatOptions!.Tools!,
            tool => tool.Name == CriticalDecisionTools.ProposeCriticalDecisionToolName);
    }

    // #829 AC2's other half, and the supervisor's review item: the plugin providers pick their tool *shape* from the
    // stored policy before the factory's approval pass runs, so clamping only in the factory leaves a below-floor bot
    // holding an ungated tool the floor was meant to replace. Discriminator is the terminal plugin, which is the only
    // provider whose tool set differs by policy at all (LocalTerminalPluginProvider.cs:122-146): stored CriticalOnly
    // gets a read-only terminal_exec plus an approval-gated terminal_exec_critical, stored None gets one plain
    // ungated terminal_exec. Comparing against a bot actually stored at the floor makes the assertion self-evident
    // rather than a hand-written tool list, and it is exactly the parity a floor promises.
    [Fact]
    public void RuntimeAgentFactory_FloorRaisesStoredNoneToTheToolShapeOfTheFloorPolicy()
    {
        var provider = new LocalTerminalPluginProvider();
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "term",
            Kind = LocalTerminalPluginProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        };
        var flooredBot = CreateBot(policy: ApprovalPolicy.None);

        var flooredTools = ToolsOf(new RuntimeAgentFactory(
            new StubLlmClientFactory(new FakeChatClient()),
            [provider],
            configuration: FloorConfiguration("CriticalOnly")).CreateAgent(
                flooredBot, CreateEndpoint(), [plugin], [plugin.Id.ToString()]));

        // The reference agent: a bot whose owner genuinely chose CriticalOnly, no floor involved.
        var referenceTools = ToolsOf(new RuntimeAgentFactory(
            new StubLlmClientFactory(new FakeChatClient()),
            [provider]).CreateAgent(
                CreateBot(policy: ApprovalPolicy.CriticalOnly), CreateEndpoint(), [plugin], [plugin.Id.ToString()]));

        Assert.Equal(referenceTools.Select(tool => tool.Name).Order(), flooredTools.Select(tool => tool.Name).Order());
        // Named explicitly as well: an equality of two one-tool lists would otherwise pass this test.
        Assert.Contains("terminal_exec_critical", flooredTools.Select(tool => tool.Name));
        // Effective-only: the row keeps what its owner chose, so deleting the key restores the plain tool.
        Assert.Equal(ApprovalPolicy.None, flooredBot.ApprovalPolicy);
    }

    // Floor Always over a stored CriticalOnly: the providers gate on "!= None" (7 of them) and on "== Always" (MCP),
    // so a bot that is merely CriticalOnly today gets one unrestricted tool from the terminal plugin where an Always
    // bot gets a single approval-gated one. Same parity argument, opposite direction.
    [Fact]
    public void RuntimeAgentFactory_FloorAlwaysRaisesStoredCriticalOnlyToTheToolShapeOfAlways()
    {
        var provider = new LocalTerminalPluginProvider();
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "term",
            Kind = LocalTerminalPluginProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        };
        var flooredBot = CreateBot(policy: ApprovalPolicy.CriticalOnly);

        var flooredTools = ToolsOf(new RuntimeAgentFactory(
            new StubLlmClientFactory(new FakeChatClient()),
            [provider],
            configuration: FloorConfiguration("Always")).CreateAgent(
                flooredBot, CreateEndpoint(), [plugin], [plugin.Id.ToString()]));

        var referenceTools = ToolsOf(new RuntimeAgentFactory(
            new StubLlmClientFactory(new FakeChatClient()),
            [provider]).CreateAgent(
                CreateBot(policy: ApprovalPolicy.Always), CreateEndpoint(), [plugin], [plugin.Id.ToString()]));

        Assert.Equal(referenceTools.Select(tool => tool.Name).Order(), flooredTools.Select(tool => tool.Name).Order());
        Assert.Single(flooredTools, tool => tool.Name == "terminal_exec");
        Assert.Equal(ApprovalPolicy.CriticalOnly, flooredBot.ApprovalPolicy);
    }

    private static IReadOnlyList<AITool> ToolsOf(Microsoft.Agents.AI.AIAgent agent)
    {
        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        return tools.ToList();
    }

    private static IConfigurationRoot FloorConfiguration(string value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Approval:MinimumPolicy"] = value })
        .Build();

    // An install that says nothing about the floor: a real configuration source with no mention of the key, which is
    // the only honest way to express "no floor" now that a missing source reads as the restrictive answer (#852).
    private static IConfigurationRoot NoFloorConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>())
        .Build();

    private static LlmEndpoint CreateEndpoint(
        string baseUrl = "http://localhost:8080/v1",
        string apiKey = "test-key",
        string modelId = "gpt-4o-mini") => new()
    {
        Id = Guid.NewGuid(),
        Name = "freellmapi",
        BaseUrl = baseUrl,
        ApiKey = apiKey,
        ModelId = modelId,
        IsDefault = true
    };

    private static BotDefinition CreateBot(
        ApprovalPolicy policy = ApprovalPolicy.CriticalOnly,
        string? baseUrlOverride = null,
        string? apiKeyOverride = null,
        string? modelIdOverride = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Researcher",
        RoleDescription = "Researches technical topics",
        SystemPrompt = "You are a thorough researcher.",
        IsEnabled = true,
        ApprovalPolicy = policy,
        BaseUrlOverride = baseUrlOverride,
        ApiKeyOverride = apiKeyOverride,
        ModelIdOverride = modelIdOverride
    };

    [Fact]
    public void OpenAiCompatibleClientFactory_ConfiguresCustomBaseUrlAndModelId()
    {
        var factory = new OpenAiCompatibleClientFactory();
        var endpoint = CreateEndpoint(
            baseUrl: "http://localhost:11434/v1",
            apiKey: "",
            modelId: "llama3.2:latest");

        using var chatClient = factory.CreateClient(endpoint);
        Assert.NotNull(chatClient);

        var metadata = chatClient.GetService<ChatClientMetadata>();
        Assert.NotNull(metadata);
        Assert.Equal(new Uri("http://localhost:11434/v1"), metadata.ProviderUri);
        Assert.Equal("llama3.2:latest", metadata.DefaultModelId);
    }

    [Theory]
    [InlineData(ApprovalPolicy.CriticalOnly)]
    [InlineData(ApprovalPolicy.Always)]
    public async Task RuntimeAgentFactory_AttachesApprovalRequiredCriticalDecisionTool_WhenPolicyIsNotNone(ApprovalPolicy policy)
    {
        var fakeChatClient = new FakeChatClient();
        var clientFactory = new StubLlmClientFactory(fakeChatClient);
        var agentFactory = new RuntimeAgentFactory(clientFactory);
        var endpoint = CreateEndpoint();
        var bot = CreateBot(policy: policy);

        var agent = agentFactory.CreateAgent(bot, endpoint);
        var chatAgent = Assert.IsType<ChatClientAgent>(agent);

        Assert.Equal(bot.Name, chatAgent.Name);
        Assert.Equal(bot.RoleDescription, chatAgent.Description);
        Assert.Contains(bot.SystemPrompt, chatAgent.Instructions);

        await agent.RunAsync("Propose an architecture change.");

        Assert.NotNull(fakeChatClient.LastOptions);
        Assert.NotNull(fakeChatClient.LastOptions.Tools);

        var tool = Assert.Single(fakeChatClient.LastOptions.Tools, t => t.Name == "propose_critical_decision");
        Assert.IsType<ApprovalRequiredAIFunction>(tool);
    }

    [Fact]
    public async Task RuntimeAgentFactory_OmitsCriticalDecisionTool_WhenPolicyIsNone()
    {
        var fakeChatClient = new FakeChatClient();
        var clientFactory = new StubLlmClientFactory(fakeChatClient);
        var agentFactory = new RuntimeAgentFactory(clientFactory, configuration: TestConfiguration.NoFloor());
        var endpoint = CreateEndpoint();
        var bot = CreateBot(policy: ApprovalPolicy.None);

        var agent = agentFactory.CreateAgent(bot, endpoint);
        await agent.RunAsync("Summarize this topic.");

        var tools = fakeChatClient.LastOptions?.Tools ?? [];
        Assert.DoesNotContain(tools, t => t.Name == "propose_critical_decision");
    }

    [Fact]
    public void RuntimeAgentFactory_AppliesBotOverridesOverEndpointDefaults()
    {
        var capturingFactory = new CapturingLlmClientFactory();
        var agentFactory = new RuntimeAgentFactory(capturingFactory);
        var endpoint = CreateEndpoint(
            baseUrl: "http://localhost:8080/v1",
            apiKey: "endpoint-key",
            modelId: "default-model");
        var bot = CreateBot(
            baseUrlOverride: "https://custom.llm.local/v1",
            apiKeyOverride: "override-key",
            modelIdOverride: "override-model");

        var agent = agentFactory.CreateAgent(bot, endpoint);

        Assert.NotNull(agent);
        Assert.NotNull(capturingFactory.CapturedEndpoint);
        Assert.Equal("https://custom.llm.local/v1", capturingFactory.CapturedEndpoint.BaseUrl);
        Assert.Equal("override-key", capturingFactory.CapturedEndpoint.ApiKey);
        Assert.Equal("override-model", capturingFactory.CapturedEndpoint.ModelId);
    }

    [Theory]
    [InlineData("room-bot", "room", "bot", "endpoint", "room-bot")]
    [InlineData(null, "room", "bot", "endpoint", "room")]
    [InlineData(" ", "room", "bot", "endpoint", "room")]
    [InlineData(null, null, "bot", "endpoint", "bot")]
    [InlineData(null, "", "bot", "endpoint", "bot")]
    [InlineData(null, null, null, "endpoint", "endpoint")]
    [InlineData("", " ", "  ", "endpoint", "endpoint")]
    [InlineData(" room-bot ", null, null, "endpoint", "room-bot")]
    public void ResolveModelId_AppliesRoomBotThenRoomThenBotThenEndpointPrecedence(
        string? roomBot, string? room, string? bot, string endpoint, string expected)
    {
        Assert.Equal(expected, RuntimeAgentFactory.ResolveModelId(roomBot, room, bot, endpoint));
    }

    [Fact]
    public void RuntimeAgentFactory_RoomOverridesWinOverBotAndEndpointModel()
    {
        var capturingFactory = new CapturingLlmClientFactory();
        var agentFactory = new RuntimeAgentFactory(capturingFactory);
        var endpoint = CreateEndpoint(modelId: "default-model");
        var bot = CreateBot(modelIdOverride: "bot-model");

        agentFactory.CreateAgent(bot, endpoint, roomModelIdOverride: "room-model");
        Assert.Equal("room-model", capturingFactory.CapturedEndpoint!.ModelId);

        agentFactory.CreateAgent(bot, endpoint, roomBotModelIdOverride: "room-bot-model", roomModelIdOverride: "room-model");
        Assert.Equal("room-bot-model", capturingFactory.CapturedEndpoint!.ModelId);

        agentFactory.CreateAgent(bot, endpoint);
        Assert.Equal("bot-model", capturingFactory.CapturedEndpoint!.ModelId);
    }

    [Fact]
    public void DiContainer_ResolvesClientAndAgentFactories()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILlmClientFactory, OpenAiCompatibleClientFactory>();
        services.AddSingleton<IRuntimeAgentFactory, RuntimeAgentFactory>();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<OpenAiCompatibleClientFactory>(provider.GetRequiredService<ILlmClientFactory>());
        Assert.IsType<RuntimeAgentFactory>(provider.GetRequiredService<IRuntimeAgentFactory>());
    }

    [Fact]
    public void RuntimeAgentFactory_IncludesAdditionalRoomPluginBindings()
    {
        var fakeChat = new FakeChatClient();
        var fakeProvider = new StubPluginProvider("RoomToolKind", "room_custom_tool");
        var agentFactory = new RuntimeAgentFactory(new StubLlmClientFactory(fakeChat), [fakeProvider],
            configuration: TestConfiguration.NoFloor());
        var bot = CreateBot();
        bot.ApprovalPolicy = ApprovalPolicy.None;
        var endpoint = CreateEndpoint();
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "team-room-plugin",
            Kind = "RoomToolKind",
            EndpointOrCommand = "https://example.com",
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var agent = agentFactory.CreateAgent(
            bot,
            endpoint,
            enabledPlugins: [plugin],
            additionalPluginBindings: [plugin.Id.ToString()]);

        var chatAgent = Assert.IsType<ChatClientAgent>(agent);
        var tools = chatAgent.GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.IsNotType<ApprovalRequiredAIFunction>(Assert.Single(tools, t => t.Name == "room_custom_tool"));
    }

    [Fact]
    public void RuntimeAgentFactory_RequiresSupervisorApprovalForEveryToolInTurboMode()
    {
        var fakeChat = new FakeChatClient();
        var provider = new StubPluginProvider("RoomToolKind", "room_custom_tool");
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(fakeChat), [provider]);
        var bot = CreateBot(policy: ApprovalPolicy.None);
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "team-room-plugin",
            Kind = "RoomToolKind",
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var agent = factory.CreateAgent(
            bot,
            CreateEndpoint(),
            enabledPlugins: [plugin],
            additionalPluginBindings: [plugin.Id.ToString()],
            turboMode: true);

        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.All(tools, tool => Assert.IsNotType<ApprovalRequiredAIFunction>(tool));
    }

    [Theory]
    [InlineData("github_list_issues")]
    [InlineData("terminal_exec")]
    public void RuntimeAgentFactory_RejectsUntrustedToolsImpersonatingKnownTools(string name)
    {
        var provider = new StubPluginProvider("Custom", name);
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), [provider]);
        var plugin = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "custom", Kind = provider.Kind, IsEnabled = true };

        Assert.Throws<InvalidOperationException>(() => factory.CreateAgent(
            CreateBot(), CreateEndpoint(), [plugin], [plugin.Id.ToString()], turboMode: true));
    }

    [Fact]
    public void RuntimeAgentFactory_RequiresApprovalForUnknownReadLikeCustomTool()
    {
        var provider = new StubPluginProvider("Custom", "mcp_read_workspace");
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), [provider]);
        var plugin = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "custom", Kind = provider.Kind, IsEnabled = true };

        var agent = factory.CreateAgent(CreateBot(), CreateEndpoint(), [plugin], [plugin.Id.ToString()]);
        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "mcp_read_workspace"));
    }

    [Fact]
    public void RuntimeAgentFactory_AppliesOverrideToCustomToolNamedLikeTerminal()
    {
        var provider = new StubPluginProvider("Custom", "terminal_exec");
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), [provider],
            new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
            {
                ["terminal_exec"] = ApprovalTier.Tier3
            }));
        var plugin = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "custom", Kind = provider.Kind, IsEnabled = true };

        var agent = factory.CreateAgent(CreateBot(), CreateEndpoint(), [plugin], [plugin.Id.ToString()]);
        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "terminal_exec"));
    }

    [Fact]
    public void RuntimeAgentFactory_RespectsPromotedBuiltInTerminalOverride()
    {
        var provider = new LocalTerminalPluginProvider();
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), [provider],
            new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
            {
                ["terminal_exec"] = ApprovalTier.Tier3
            }));
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(), Name = "terminal", Kind = provider.Kind, IsEnabled = true, ConfigJson = "{}"
        };

        var agent = factory.CreateAgent(CreateBot(), CreateEndpoint(), [plugin], [plugin.Id.ToString()]);
        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "terminal_exec"));
    }

    [Fact]
    public void RuntimeAgentFactory_AppliesRiskTiersInNormalModeForCriticalOnlyPolicy()
    {
        var fakeChat = new FakeChatClient();
        var provider = new TieredStubPluginProvider();
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(fakeChat), [provider],
            new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
            {
                ["file_create"] = ApprovalTier.Tier1,
                ["github_list_issues"] = ApprovalTier.Tier0
            }));
        var bot = CreateBot(policy: ApprovalPolicy.CriticalOnly);
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "tiered-tools",
            Kind = provider.Kind,
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var agent = factory.CreateAgent(
            bot,
            CreateEndpoint(),
            enabledPlugins: [plugin],
            additionalPluginBindings: [plugin.Id.ToString()]);

        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "file_create"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "github_list_issues"));
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(tools, tool => tool.Name == "github_create_issue"));
    }

    [Theory]
    [InlineData(ApprovalPolicy.CriticalOnly, false, true)]
    [InlineData(ApprovalPolicy.CriticalOnly, true, false)]
    [InlineData(ApprovalPolicy.None, false, false)]
    [InlineData(ApprovalPolicy.Always, false, false)]
    public void RuntimeAgentFactory_GatesWebToolsOnRunTaint(ApprovalPolicy policy, bool turboMode, bool expectGate)
    {
        var provider = new WebSearchPluginProvider(new NoHttpClientFactory());
        var factory = new RuntimeAgentFactory(new StubLlmClientFactory(new FakeChatClient()), [provider],
            configuration: TestConfiguration.NoFloor());
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "web",
            Kind = provider.Kind,
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var agent = factory.CreateAgent(CreateBot(policy), CreateEndpoint(), [plugin], [plugin.Id.ToString()], turboMode);

        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        Assert.Equal(expectGate, Assert.Single(tools, tool => tool.Name == "web_fetch") is TaintGatedAIFunction);
        Assert.Equal(expectGate, Assert.Single(tools, tool => tool.Name == "web_search") is TaintGatedAIFunction);
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    [Fact]
    public void RuntimeAgentFactory_ExposesTierMetadataOnEveryTool()
    {
        var fakeChat = new FakeChatClient();
        var provider = new TieredStubPluginProvider();
        var factory = new RuntimeAgentFactory(
            new StubLlmClientFactory(fakeChat),
            [provider],
            new ApprovalClassificationOptions(new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
            {
                ["file_create"] = ApprovalTier.Tier1,
                ["github_list_issues"] = ApprovalTier.Tier0
            }));
        var plugin = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "tiered-tools",
            Kind = provider.Kind,
            IsEnabled = true,
            ConfigJson = "{}"
        };

        var agent = factory.CreateAgent(
            CreateBot(policy: ApprovalPolicy.CriticalOnly),
            CreateEndpoint(),
            enabledPlugins: [plugin],
            additionalPluginBindings: [plugin.Id.ToString()]);

        var tools = Assert.IsType<ChatClientAgent>(agent).GetService<ChatClientAgentOptions>()?.ChatOptions?.Tools;
        Assert.NotNull(tools);
        var expectedTiers = new Dictionary<string, ApprovalTier>(StringComparer.Ordinal)
        {
            ["propose_critical_decision"] = ApprovalTier.Tier3,
            ["file_create"] = ApprovalTier.Tier1,
            ["github_list_issues"] = ApprovalTier.Tier0,
            ["github_create_issue"] = ApprovalTier.Tier3
        };
        Assert.Equal(expectedTiers.Keys.Order(), tools.Select(tool => tool.Name).Order());
        foreach (var tool in tools)
        {
            AssertTierMetadata(tool, expectedTiers[tool.Name]);
        }
    }

    private static void AssertTierMetadata(AITool tool, ApprovalTier expected)
    {
        Assert.NotNull(tool.AdditionalProperties);
        Assert.True(tool.AdditionalProperties.TryGetValue(ApprovalMetadataAIFunction.MetadataProperty, out var value));
        var metadata = Assert.IsType<ApprovalToolMetadata>(value);
        Assert.Equal(expected, metadata.Tier);
    }

    private sealed class StubPluginProvider(string kind, string toolName) : IBotPluginProvider
    {
        public string Kind => kind;

        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
            [AIFunctionFactory.Create(() => "ok", toolName, "Stub room tool")];

        public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            Task.FromResult(new PluginTestResult(true, "ok"));
    }

    private sealed class TieredStubPluginProvider : IBotPluginProvider
    {
        public string Kind => "TieredStub";

        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
        new[]
        {
            "file_create",
            "github_list_issues",
            "github_create_issue"
        }.Select(name => AIFunctionFactory.Create(() => "ok", name, "Stub tool")).ToArray();

        public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            Task.FromResult(new PluginTestResult(true, "ok"));
    }

    private sealed class CapturingLlmClientFactory : ILlmClientFactory
    {
        public LlmEndpoint? CapturedEndpoint { get; private set; }

        public IChatClient CreateClient(LlmEndpoint endpoint)
        {
            CapturedEndpoint = endpoint;
            return new OpenAiCompatibleClientFactory().CreateClient(endpoint);
        }
    }

    private sealed class StubLlmClientFactory(IChatClient chatClient) : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => chatClient;
    }

    private sealed class FakeChatClient : IChatClient
    {
        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
