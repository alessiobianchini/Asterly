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

        if (!await db.Bots.AnyAsync(cancellationToken))
        {
            var defaultEndpoint = await db.LlmEndpoints
                .OrderByDescending(e => e.IsDefault)
                .FirstOrDefaultAsync(cancellationToken);

            db.Bots.AddRange(
                new BotDefinition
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
                new BotDefinition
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
                });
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
                .OrderBy(b => b.Name == "Researcher" ? 0 : b.Name == "Critic" ? 1 : 2)
                .ThenBy(b => b.Name)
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
