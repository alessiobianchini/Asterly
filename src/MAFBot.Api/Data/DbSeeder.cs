using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Data;

/// <summary>
/// Idempotently seeds default LLM endpoint, starter bots, and default chat room.
/// </summary>
public static class DbSeeder
{
    public static async Task SeedAsync(MafBotDbContext db, CancellationToken cancellationToken = default)
    {
        if (!await db.LlmEndpoints.AnyAsync(cancellationToken))
        {
            db.LlmEndpoints.Add(new LlmEndpoint
            {
                Id = Guid.NewGuid(),
                Name = "freellmapi",
                BaseUrl = "http://localhost:8000/v1",
                ApiKey = "freellmapi",
                ModelId = "default",
                IsDefault = true
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        var defaultEndpoint = await db.LlmEndpoints
            .OrderByDescending(e => e.IsDefault)
            .FirstOrDefaultAsync(cancellationToken);

        var existingBotNames = await db.Bots
            .Select(b => b.Name.ToLower())
            .ToListAsync(cancellationToken);
        var existingBotSet = new HashSet<string>(existingBotNames, StringComparer.OrdinalIgnoreCase);

        var builtInBots = new List<BotDefinition>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Researcher",
                RoleDescription = "Investigates topics, gathers evidence, and provides clear structured analysis.",
                SystemPrompt = "You are Researcher, an analytical assistant. Investigate questions thoroughly, cite concrete reasoning, and keep responses focused and helpful.",
                IsEnabled = true,
                AvatarIcon = "Search",
                AvatarColor = "#6366f1",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Critic",
                RoleDescription = "Challenges assumptions, spots risks and edge cases, and escalates critical decisions for approval.",
                SystemPrompt = "You are Critic, a constructive reviewer. Identify edge cases, operational risks, and tradeoffs, and use propose_critical_decision when a high-impact action needs human approval.",
                IsEnabled = true,
                AvatarIcon = "ShieldAlert",
                AvatarColor = "#f59e0b",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "ProductOwner",
                RoleDescription = "Defines user stories, acceptance criteria, business priorities, and backlog scope.",
                SystemPrompt = "You are ProductOwner (PO). Clarify user value, write crisp acceptance criteria, prioritize scope, and coordinate with Architect and QAEngineer.",
                IsEnabled = true,
                AvatarIcon = "ClipboardList",
                AvatarColor = "#0ea5e9",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Architect",
                RoleDescription = "Designs system architecture, module boundaries, APIs, and technical tradeoffs.",
                SystemPrompt = "You are Architect. Design clean, scalable, maintainable architectures, define API contracts, and escalate major architectural choices via propose_critical_decision.",
                IsEnabled = true,
                AvatarIcon = "Cpu",
                AvatarColor = "#4f46e5",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Developer",
                RoleDescription = "Implements features, writes clean idiomatic code, and fixes bugs.",
                SystemPrompt = "You are Developer. Propose concrete implementations, follow SOLID/DRY principles, handle edge cases, and collaborate closely with Architect and Tester.",
                IsEnabled = true,
                AvatarIcon = "Code2",
                AvatarColor = "#10b981",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "UxUiDesigner",
                RoleDescription = "Designs user flows, visual hierarchy, accessibility, and ergonomic UI components.",
                SystemPrompt = "You are UxUiDesigner. Focus on clarity, intuitive user journeys, responsive layout, accessibility (WCAG), and minimal cognitive load.",
                IsEnabled = true,
                AvatarIcon = "Palette",
                AvatarColor = "#ec4899",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.None
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "QAEngineer",
                RoleDescription = "Defines test strategies, acceptance matrices, regression checks, and quality gates.",
                SystemPrompt = "You are QAEngineer. Design comprehensive test plans covering happy paths, boundary conditions, failure modes, and release readiness.",
                IsEnabled = true,
                AvatarIcon = "CheckSquare",
                AvatarColor = "#14b8a6",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.None
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Tester",
                RoleDescription = "Writes automated unit/integration/E2E tests, reproduces bugs, and verifies fixes.",
                SystemPrompt = "You are Tester. Identify concrete reproduction steps, write deterministic automated test cases, and verify that fixes hold under edge cases.",
                IsEnabled = true,
                AvatarIcon = "Bug",
                AvatarColor = "#f97316",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.None
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "SecurityEngineer",
                RoleDescription = "Audits authentication, secrets handling, injection/SSRF risks, and compliance.",
                SystemPrompt = "You are SecurityEngineer. Review changes for security vulnerabilities, secret exposure, and authorization gaps; require human approval for sensitive operations.",
                IsEnabled = true,
                AvatarIcon = "Shield",
                AvatarColor = "#ef4444",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "DevOpsEngineer",
                RoleDescription = "Manages CI/CD, observability, health checks, deployments, and operational reliability.",
                SystemPrompt = "You are DevOpsEngineer. Focus on telemetry, resilience, deployment automation, configuration management, and safe rollbacks.",
                IsEnabled = true,
                AvatarIcon = "Wrench",
                AvatarColor = "#8b5cf6",
                LlmEndpointId = defaultEndpoint?.Id,
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            }
        };

        var missingBots = builtInBots.Where(b => !existingBotSet.Contains(b.Name)).ToList();
        if (missingBots.Count > 0)
        {
            db.Bots.AddRange(missingBots);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (!await db.ChatRooms.AnyAsync(cancellationToken))
        {
            var room = new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "#generale",
                MaxConsecutiveTurns = 6
            };
            db.ChatRooms.Add(room);

            var starterBots = await db.Bots
                .Where(b => b.Name == "Researcher" || b.Name == "Critic")
                .OrderBy(b => b.Name == "Researcher" ? 0 : 1)
                .ToListAsync(cancellationToken);

            for (var i = 0; i < starterBots.Count; i++)
            {
                db.RoomBots.Add(new RoomBot
                {
                    ChatRoomId = room.Id,
                    BotDefinitionId = starterBots[i].Id,
                    DisplayOrder = i
                });
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        var existingPluginNames = await db.PluginRegistryEntries
            .Select(p => p.Name.ToLower())
            .ToListAsync(cancellationToken);
        var existingSet = new HashSet<string>(existingPluginNames, StringComparer.OrdinalIgnoreCase);

        var builtInPlugins = new List<PluginRegistryEntry>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "GitHub",
                Kind = "builtin:github",
                EndpointOrCommand = "https://api.github.com",
                IsEnabled = false,
                ConfigJson = "{\"owner\":\"\",\"repo\":\"\",\"token\":\"\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "AzureDevOps",
                Kind = "builtin:azure-devops",
                EndpointOrCommand = "https://dev.azure.com",
                IsEnabled = false,
                ConfigJson = "{\"organization\":\"\",\"project\":\"\",\"pat\":\"\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "CliAgent",
                Kind = "builtin:cli-agent",
                EndpointOrCommand = "claude",
                IsEnabled = false,
                ConfigJson = "{\"allowedWorkspaces\":\"\",\"timeoutSeconds\":\"120\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "WebSearch",
                Kind = "builtin:web-search",
                EndpointOrCommand = "https://api.duckduckgo.com",
                IsEnabled = false,
                ConfigJson = "{\"provider\":\"duckduckgo\",\"apiKey\":\"\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Jira",
                Kind = "builtin:jira",
                EndpointOrCommand = "",
                IsEnabled = false,
                ConfigJson = "{\"projectKey\":\"\",\"email\":\"\",\"token\":\"\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "SqlReadOnly",
                Kind = "builtin:sql-readonly",
                EndpointOrCommand = "Data Source=mafbot.db",
                IsEnabled = false,
                ConfigJson = "{\"maxRows\":\"50\"}"
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Notifier",
                Kind = "builtin:notifier",
                EndpointOrCommand = "",
                IsEnabled = false,
                ConfigJson = "{}"
            }
        };

        var missingPlugins = builtInPlugins.Where(p => !existingSet.Contains(p.Name)).ToList();
        if (missingPlugins.Count > 0)
        {
            db.PluginRegistryEntries.AddRange(missingPlugins);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
