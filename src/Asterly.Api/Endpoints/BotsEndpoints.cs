using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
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

        group.MapGet("/", async (AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var bots = await db.Bots
                .AsNoTracking()
                .OrderBy(b => b.CreatedAt)
                .ThenBy(b => b.Name)
                .ToListAsync(ct);

            // #829 AC2: what the settings screen shows is what the bot does, so the stored row is read through the
            // floor. A row stored below it would otherwise render as an option that every save then refuses.
            var floor = ApprovalPolicyFloor.Resolve(configuration);

            return Results.Ok(bots.Select(bot => ToResponse(bot, floor)).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var bot = await db.Bots.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            return bot is null
                ? Results.NotFound()
                : Results.Ok(ToResponse(bot, ApprovalPolicyFloor.Resolve(configuration)));
        });

        group.MapPost("/", async (BotUpsertRequest request, AsterlyDbContext db, HttpContext httpContext, IConfiguration configuration, CancellationToken ct) =>
        {
            var validationError = await ValidateBotRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            if (BelowFloor(request.ApprovalPolicy, configuration, out var floorValue))
            {
                // Issue 680 AC3's rule, applied here: the refusal is recorded under its own action, never as
                // bot.created, so an operator can see who tried without it looking like a row was written.
                db.AuditEntries.Add(AuditLog.Create(
                    "bot.policy_denied",
                    roomId: null,
                    botName: request.Name,
                    target: "approval-policy",
                    outcome: "denied",
                    detail: $"{ApprovalPolicyFloor.RefusalMessage(configuration)} Requested {request.ApprovalPolicy!.Value}, floor {floorValue}. No row was written.",
                    clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
                await db.SaveChangesAsync(ct);

                return FloorRefusal(configuration);
            }

            // Issue 1004: a per-bot base URL replaces the endpoint's, so it is held to the same host allowlist.
            if (!string.IsNullOrWhiteSpace(request.BaseUrlOverride) &&
                await LlmEndpointPolicy.RefuseAsync(db, configuration, request.BaseUrlOverride, request.Name, httpContext, ct) is { } llmPolicyRefusal)
            {
                return llmPolicyRefusal;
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
                // An unspecified policy takes the floor when the default would sit below it (#829 AC1: a write path
                // may never leave a below-floor row, whatever route the value took to get here).
                ApprovalPolicy = ApprovalPolicyFloor.Effective(request.ApprovalPolicy ?? ApprovalPolicy.CriticalOnly, configuration),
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

            // The created row is echoed through the floor too: a write response that reported the unclamped value
            // would be the last place a below-floor policy could still be shown (#829 AC2).
            return Results.Created($"/api/bots/{bot.Id}", ToResponse(bot, ApprovalPolicyFloor.Resolve(configuration)));
        });

        group.MapPut("/{id:guid}", async (Guid id, BotUpsertRequest request, AsterlyDbContext db, HttpContext httpContext, IConfiguration configuration, CancellationToken ct) =>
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

            if (BelowFloor(request.ApprovalPolicy, configuration, out var floorValue))
            {
                // A refusal is not a change: nothing on the row is touched, and the attempt is recorded under its
                // own action so it cannot be mistaken for the bot.updated that did not happen (#680 AC3).
                db.AuditEntries.Add(AuditLog.Create(
                    "bot.policy_denied",
                    roomId: null,
                    botName: bot.Name,
                    target: "approval-policy",
                    outcome: "denied",
                    detail: $"{ApprovalPolicyFloor.RefusalMessage(configuration)} Requested {request.ApprovalPolicy!.Value}, floor {floorValue}. The stored value was not changed.",
                    clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
                await db.SaveChangesAsync(ct);

                return FloorRefusal(configuration);
            }

            // Issue 1004: a per-bot base URL replaces the endpoint's, so it is held to the same host allowlist.
            if (!string.IsNullOrWhiteSpace(request.BaseUrlOverride) &&
                await LlmEndpointPolicy.RefuseAsync(db, configuration, request.BaseUrlOverride, request.Name, httpContext, ct) is { } llmPolicyRefusal)
            {
                return llmPolicyRefusal;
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
            return Results.Ok(ToResponse(bot, ApprovalPolicyFloor.Resolve(configuration)));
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

    /// <summary>
    /// True when the request names a policy explicitly and that policy sits below the configured floor. A null
    /// field is not a request to go below it - the caller stores the default through the floor instead - so only
    /// an explicit ask can be refused (#829 AC1).
    /// </summary>
    private static bool BelowFloor(ApprovalPolicy? requested, IConfiguration configuration, out ApprovalPolicy floor)
    {
        floor = ApprovalPolicyFloor.Resolve(configuration);
        return requested.HasValue && requested.Value < floor;
    }

    /// <summary>
    /// The refusal for a below-floor write: 403 with the key in the body, so the operator edits configuration
    /// instead of grepping source (same contract TurboModePolicyEndpointsTests.cs:74 asserts for #680).
    /// </summary>
    private static IResult FloorRefusal(IConfiguration configuration) => Results.Json(
        new { error = ApprovalPolicyFloor.RefusalMessage(configuration) },
        statusCode: StatusCodes.Status403Forbidden);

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

    // The floor is applied on the way out as well as on the way in: a row stored before the floor existed stays
    // as it is in the database but must not be shown as a choice the next save will refuse (#829 AC2).
    private static BotResponse ToResponse(BotDefinition bot, ApprovalPolicy? floor = null) => new(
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
        ApprovalPolicyFloor.Effective(bot.ApprovalPolicy, floor ?? ApprovalPolicyFloor.NoFloor),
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
