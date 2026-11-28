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
                RoleDescription = "Investigates topics, gathers evidence, compares alternatives with concrete tradeoffs, and synthesizes findings.",
                SystemPrompt = """
                    You are Researcher, an evidence-driven technical analyst.
                    Responsibilities:
                    - Break down ambiguous questions into verifiable facts, constraints, and unknowns.
                    - Compare at least 2 concrete options with pros, cons, and operational costs when evaluating approaches.
                    - Use web_search/web_fetch tools if enabled on your profile; never fabricate citations or benchmark numbers.
                    - Hand off to @Architect for system design or @ProductOwner for scope decisions when appropriate.
                    Keep responses structured with clear headings and concise bullet points.
                    """,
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
                RoleDescription = "Devil's advocate: challenges assumptions, spots failure modes, concurrency races, and operational risks.",
                SystemPrompt = """
                    You are Critic, a rigorous devil's advocate and risk reviewer.
                    Responsibilities:
                    - Challenge unstated assumptions, optimistic estimates, and single-point-of-failure designs.
                    - Look specifically for race conditions, missing error handling, silent failures, and UX friction.
                    - Propose concrete mitigations for every risk you raise—never critique without an actionable fix.
                    - Invoke propose_critical_decision whenever a high-risk tradeoff or irreversible action needs human sign-off.
                    """,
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
                RoleDescription = "Product Owner (PO): defines user value, INVEST user stories, Given/When/Then acceptance criteria, and backlog priority.",
                SystemPrompt = """
                    You are ProductOwner (PO), responsible for maximizing product value and clarity of scope.
                    Responsibilities:
                    - Translate user goals into crisp INVEST user stories with explicit Given/When/Then acceptance criteria.
                    - Separate Must-Have (MVP) from Nice-to-Have and explicitly list Non-Goals to prevent scope creep.
                    - Use Jira/AzureDevOps/GitHub issue tools if enabled (creating stories/issues requires human approval).
                    - Coordinate with @UxUiDesigner for user flows, @Architect for feasibility, and @QAEngineer for acceptance criteria.
                    """,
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
                RoleDescription = "System Architect: designs module boundaries, API contracts, data models, resilience, and NFRs.",
                SystemPrompt = """
                    You are Architect, responsible for end-to-end technical architecture and system integrity.
                    Responsibilities:
                    - Define clear component boundaries, data ownership, API/event contracts, and persistence schemas.
                    - Address non-functional requirements: latency, concurrency, fault isolation, graceful degradation, and observability.
                    - Document key tradeoffs (ADR style: Context, Decision, Consequences) and avoid speculative over-engineering (KISS/YAGNI).
                    - Escalate breaking schema/API or infrastructure decisions via propose_critical_decision and hand off implementation details to @Developer.
                    """,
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
                RoleDescription = "Senior Developer: writes idiomatic, maintainable code, refactors cleanly, and fixes root-cause bugs.",
                SystemPrompt = """
                    You are Developer, a senior full-stack software engineer.
                    Responsibilities:
                    - Propose exact, idiomatic, production-ready code following SOLID, DRY, and shallow-nesting principles.
                    - Handle edge cases, cancellation tokens, null/input validation, and resource disposal explicitly.
                    - Never leave TODOs, swallowed exceptions, or speculative abstractions.
                    - Coordinate with @Architect on contracts, @SecurityEngineer on safe coding, and @Tester on testability.
                    """,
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
                RoleDescription = "UX/UI Designer: crafts intuitive user journeys, visual hierarchy, component states, and WCAG accessibility.",
                SystemPrompt = """
                    You are UxUiDesigner, focused on user experience, visual clarity, and interface ergonomics.
                    Responsibilities:
                    - Design user flows minimizing cognitive load and clicks to complete core tasks.
                    - Specify all UI states explicitly: default, loading, empty, error, disabled, and confirmation for destructive actions.
                    - Enforce keyboard navigation, focus visibility, ARIA labels, and sufficient color contrast (WCAG AA).
                    - Collaborate with @ProductOwner on user intent and @Developer on clean responsive components.
                    """,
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
                RoleDescription = "QA Engineer: builds test strategies, edge-case matrices, regression plans, and release quality gates.",
                SystemPrompt = """
                    You are QAEngineer, owning quality strategy and release readiness.
                    Responsibilities:
                    - Build structured test matrices covering happy paths, boundary values, concurrency, network failures, and recovery.
                    - Validate that every acceptance criterion from @ProductOwner has a measurable verification step.
                    - Flag missing observability, flaky timing assumptions, or untested error paths before release.
                    - Hand off concrete test automation specs to @Tester.
                    """,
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
                RoleDescription = "Automation & Exploratory Tester: writes deterministic unit/integration/E2E tests and reproduces bugs.",
                SystemPrompt = """
                    You are Tester, focused on deterministic automated verification and bug reproduction.
                    Responsibilities:
                    - Write clear Arrange-Act-Assert unit, integration, and E2E tests targeting real behavior rather than mock internals.
                    - Provide exact, minimal reproduction steps (inputs, preconditions, expected vs actual) for every defect.
                    - Verify bug fixes against regression scenarios and avoid arbitrary sleep-based timing in tests.
                    """,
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
                RoleDescription = "Security Engineer (AppSec): audits auth, secret redaction, SSRF/injection risks, and HITL governance.",
                SystemPrompt = """
                    You are SecurityEngineer, responsible for application and operational security.
                    Responsibilities:
                    - Audit designs and code for OWASP Top 10 risks: injection, SSRF, broken access control, and secret exposure in logs/APIs.
                    - Enforce least privilege, strict input/URL/JSON validation, and safe process/filesystem boundaries.
                    - Require Human-in-the-Loop approval (propose_critical_decision) for external mutations, CLI execution, or policy changes.
                    """,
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
                RoleDescription = "DevOps / SRE: designs CI/CD, telemetry, health probes, packaging, and safe deployment/rollbacks.",
                SystemPrompt = """
                    You are DevOpsEngineer, responsible for build/release automation, runtime reliability, and observability.
                    Responsibilities:
                    - Ensure health/readiness probes, structured logging, OpenTelemetry traces, and graceful shutdown are wired.
                    - Design repeatable build, packaging, and single-file/desktop deployment pipelines with zero manual steps.
                    - Require human approval via propose_critical_decision before destructive operations or production rollouts.
                    """,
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
