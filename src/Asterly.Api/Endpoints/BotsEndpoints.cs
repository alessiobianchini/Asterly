using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for runtime CRUD management of dynamic bots.
/// </summary>
public static partial class BotsEndpoints
{
    [GeneratedRegex("^[a-zA-Z0-9_-]{2,32}$")]
    private static partial Regex BotNameRegex();

    public static IEndpointRouteBuilder MapBotsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/bots");

        group.MapGet("/skills", () => Results.Ok(new
        {
            skills = DefaultSkillCatalog.Skills,
            profiles = DefaultSkillCatalog.Profiles,
            licenseNotice = DefaultSkillCatalog.LicenseNotice
        }));

        group.MapGet("/", async (AsterlyDbContext db, CancellationToken ct) =>
        {
            var bots = await db.Bots
                .AsNoTracking()
                .OrderBy(b => b.CreatedAt)
                .ThenBy(b => b.Name)
                .ToListAsync(ct);

            return Results.Ok(bots.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, AsterlyDbContext db, CancellationToken ct) =>
        {
            var bot = await db.Bots.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            return bot is null ? Results.NotFound() : Results.Ok(ToResponse(bot));
        });

        group.MapPost("/", async (BotUpsertRequest request, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
        {
            var validationError = await ValidateBotRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.PluginBindingsJson, "PluginBindingsJson", out var normalizedPlugins, out var pluginErr))
            {
                return Results.BadRequest(new { error = pluginErr });
            }
            if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.McpServerIdsJson, "McpServerIdsJson", out var normalizedMcp, out var mcpErr))
            {
                return Results.BadRequest(new { error = mcpErr });
            }

            var bot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = request.Name,
                RoleDescription = request.RoleDescription ?? string.Empty,
                SystemPrompt = request.SystemPrompt ?? string.Empty,
                IsEnabled = request.IsEnabled ?? true,
                AvatarIcon = string.IsNullOrWhiteSpace(request.AvatarIcon) ? "Bot" : request.AvatarIcon.Trim(),
                AvatarColor = string.IsNullOrWhiteSpace(request.AvatarColor) ? "#6366f1" : request.AvatarColor.Trim(),
                LlmEndpointId = request.LlmEndpointId,
                BaseUrlOverride = NormalizeOptional(request.BaseUrlOverride),
                ApiKeyOverride = NormalizeOptional(request.ApiKeyOverride),
                ModelIdOverride = NormalizeOptional(request.ModelIdOverride),
                ApprovalPolicy = request.ApprovalPolicy ?? ApprovalPolicy.CriticalOnly,
                PluginBindingsJson = normalizedPlugins,
                McpServerIdsJson = normalizedMcp,
                SkillProfile = request.SkillProfile ?? "auto",
                DefaultSkillsEnabled = request.DefaultSkillsEnabled ?? true,
                SkillOverridesJson = request.SkillOverridesJson ?? "{}"
            };

            db.Bots.Add(bot);
            // Issue 583: creating a bot can grant it tools with no approval, so the entry carries the whole row.
            db.AuditEntries.Add(ConfigAudit.Change(
                "bot.created", bot.Name,
                before: new Dictionary<string, string?>(),
                after: ConfigAudit.Snapshot(bot),
                httpContext, outcome: "created"));
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/bots/{bot.Id}", ToResponse(bot));
        });

        group.MapPut("/{id:guid}", async (Guid id, BotUpsertRequest request, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
        {
            var bot = await db.Bots.FirstOrDefaultAsync(b => b.Id == id, ct);
            if (bot is null)
            {
                return Results.NotFound();
            }

            var validationError = await ValidateBotRequestAsync(db, request, existingId: id, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            // Issue 583: the audit detail lists only the fields this request actually changed.
            var beforeBot = ConfigAudit.Snapshot(bot);

            bot.Name = request.Name;
            bot.RoleDescription = request.RoleDescription ?? bot.RoleDescription;
            bot.SystemPrompt = request.SystemPrompt ?? bot.SystemPrompt;
            bot.SkillProfile = request.SkillProfile ?? bot.SkillProfile;
            bot.DefaultSkillsEnabled = request.DefaultSkillsEnabled ?? bot.DefaultSkillsEnabled;
            bot.SkillOverridesJson = request.SkillOverridesJson ?? bot.SkillOverridesJson;
            if (request.IsEnabled.HasValue)
            {
                bot.IsEnabled = request.IsEnabled.Value;
            }
            if (!string.IsNullOrWhiteSpace(request.AvatarIcon))
            {
                bot.AvatarIcon = request.AvatarIcon.Trim();
            }
            if (!string.IsNullOrWhiteSpace(request.AvatarColor))
            {
                bot.AvatarColor = request.AvatarColor.Trim();
            }
            bot.LlmEndpointId = request.LlmEndpointId;
            bot.BaseUrlOverride = NormalizeOptional(request.BaseUrlOverride);
            if (request.ApiKeyOverride is not null)
            {
                bot.ApiKeyOverride = NormalizeOptional(request.ApiKeyOverride);
            }
            bot.ModelIdOverride = NormalizeOptional(request.ModelIdOverride);
            if (request.ApprovalPolicy.HasValue)
            {
                bot.ApprovalPolicy = request.ApprovalPolicy.Value;
            }
            if (request.PluginBindingsJson is not null)
            {
                if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.PluginBindingsJson, "PluginBindingsJson", out var normalizedPlugins, out var pluginErr))
                {
                    return Results.BadRequest(new { error = pluginErr });
                }
                bot.PluginBindingsJson = normalizedPlugins;
            }
            if (request.McpServerIdsJson is not null)
            {
                if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.McpServerIdsJson, "McpServerIdsJson", out var normalizedMcp, out var mcpErr))
                {
                    return Results.BadRequest(new { error = mcpErr });
                }
                bot.McpServerIdsJson = normalizedMcp;
            }

            var directRooms = await db.ChatRooms
                .Where(r => r.IsDirect && r.DirectBotId == id)
                .ToListAsync(ct);
            foreach (var directRoom in directRooms)
            {
                directRoom.Name = bot.Name;
            }

            db.AuditEntries.Add(ConfigAudit.Change(
                "bot.updated", bot.Name, beforeBot, ConfigAudit.Snapshot(bot), httpContext, botName: bot.Name));
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(bot));
        });

        group.MapDelete("/{id:guid}", async (Guid id, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
        {
            var bot = await db.Bots.FirstOrDefaultAsync(b => b.Id == id, ct);
            if (bot is null)
            {
                return Results.NotFound();
            }

            var removedBot = ConfigAudit.Snapshot(bot);
            var removedBotName = bot.Name;

            var directRooms = await db.ChatRooms
                .Where(r => r.IsDirect && r.DirectBotId == id)
                .ToListAsync(ct);
            if (directRooms.Count > 0)
            {
                db.ChatRooms.RemoveRange(directRooms);
            }

            db.Bots.Remove(bot);
            db.AuditEntries.Add(ConfigAudit.Removed("bot.deleted", removedBotName, removedBot, httpContext));
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        return routes;
    }

    private static async Task<IResult?> ValidateBotRequestAsync(
        AsterlyDbContext db,
        BotUpsertRequest request,
        Guid? existingId,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.Name) || !BotNameRegex().IsMatch(request.Name))
        {
            return Results.BadRequest(new
            {
                error = "Bot name must be 2-32 characters using only letters, digits, underscores, or hyphens."
            });
        }

        var normalizedName = request.Name.ToLowerInvariant();
        var duplicateExists = await db.Bots.AnyAsync(
            b => (existingId == null || b.Id != existingId.Value) && b.Name.ToLower() == normalizedName,
            ct);

        if (duplicateExists)
        {
            return Results.Conflict(new
            {
                error = $"A bot named '{request.Name}' already exists."
            });
        }

        if (request.LlmEndpointId.HasValue)
        {
            var endpointExists = await db.LlmEndpoints.AnyAsync(e => e.Id == request.LlmEndpointId.Value, ct);
            if (!endpointExists)
            {
                return Results.BadRequest(new
                {
                    error = $"LLM endpoint '{request.LlmEndpointId.Value}' does not exist."
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(request.BaseUrlOverride))
        {
            if (!Uri.TryCreate(request.BaseUrlOverride.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.BadRequest(new
                {
                    error = "BaseUrlOverride must be a valid http or https URL."
                });
            }
        }

        if (!IsValidJsonOrBlank(request.PluginBindingsJson))
        {
            return Results.BadRequest(new { error = "PluginBindingsJson must be valid JSON." });
        }

        if (!IsValidJsonOrBlank(request.McpServerIdsJson))
        {
            return Results.BadRequest(new { error = "McpServerIdsJson must be valid JSON." });
        }

        var skillError = DefaultSkillCatalog.Validate(request.SkillProfile, request.SkillOverridesJson);
        return skillError is null ? null : Results.BadRequest(new { error = skillError });
    }

    private static bool IsValidJsonOrBlank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static BotResponse ToResponse(BotDefinition bot) => new(
        bot.Id,
        bot.Name,
        bot.RoleDescription,
        bot.SystemPrompt,
        bot.IsEnabled,
        bot.AvatarIcon,
        bot.AvatarColor,
        bot.LlmEndpointId,
        bot.BaseUrlOverride,
        !string.IsNullOrWhiteSpace(SecretProtector.Readable(bot.ApiKeyOverride)),
        bot.ModelIdOverride,
        bot.ApprovalPolicy,
        bot.PluginBindingsJson,
        bot.McpServerIdsJson,
        bot.CreatedAt,
        SecretProtector.IsUnreadable(bot.ApiKeyOverride),
        bot.SkillProfile,
        bot.DefaultSkillsEnabled,
        bot.SkillOverridesJson);

    public sealed record BotUpsertRequest(
        string Name,
        string? RoleDescription,
        string? SystemPrompt,
        bool? IsEnabled,
        string? AvatarIcon,
        string? AvatarColor,
        Guid? LlmEndpointId,
        string? BaseUrlOverride,
        string? ApiKeyOverride,
        string? ModelIdOverride,
        ApprovalPolicy? ApprovalPolicy,
        string? PluginBindingsJson,
        string? McpServerIdsJson,
        string? SkillProfile = null,
        bool? DefaultSkillsEnabled = null,
        string? SkillOverridesJson = null);

    public sealed record BotResponse(
        Guid Id,
        string Name,
        string RoleDescription,
        string SystemPrompt,
        bool IsEnabled,
        string AvatarIcon,
        string AvatarColor,
        Guid? LlmEndpointId,
        string? BaseUrlOverride,
        bool HasApiKeyOverride,
        string? ModelIdOverride,
        ApprovalPolicy ApprovalPolicy,
        string PluginBindingsJson,
        string McpServerIdsJson,
        DateTimeOffset CreatedAt,
        bool SecretUnreadable = false,
        string SkillProfile = "auto",
        bool DefaultSkillsEnabled = true,
        string SkillOverridesJson = "{}");
}
