using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for exporting and importing full Asterly user settings and personalizations.
/// </summary>
public static partial class SettingsTransferEndpoints
{
    public const int CurrentSchemaVersion = 1;

    [GeneratedRegex("^[a-zA-Z0-9_-]{2,32}$")]
    private static partial Regex BotNameRegex();

    public static IEndpointRouteBuilder MapSettingsTransferEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/settings");

        group.MapGet("/export", async (
            bool? includeSecrets,
            AsterlyDbContext db,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var exportSecrets = includeSecrets ?? false;

            var endpoints = await db.LlmEndpoints
                .AsNoTracking()
                .OrderByDescending(e => e.IsDefault)
                .ThenBy(e => e.Name)
                .ToListAsync(ct);

            var plugins = await db.PluginRegistryEntries
                .AsNoTracking()
                .OrderBy(p => p.Name)
                .ToListAsync(ct);

            var bots = await db.Bots
                .AsNoTracking()
                .OrderBy(b => b.CreatedAt)
                .ThenBy(b => b.Name)
                .ToListAsync(ct);

            var rooms = await db.ChatRooms
                .AsNoTracking()
                .Where(r => !r.IsDirect)
                .Include(r => r.RoomBots)
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Name)
                .ToListAsync(ct);

            var endpointNameById = endpoints.ToDictionary(e => e.Id, e => e.Name);
            var pluginNameById = plugins.ToDictionary(p => p.Id.ToString(), p => p.Name, StringComparer.OrdinalIgnoreCase);
            var botNameById = bots.ToDictionary(b => b.Id, b => b.Name);

            var bundle = new SettingsExportBundle(
                SchemaVersion: CurrentSchemaVersion,
                ExportedAt: DateTimeOffset.UtcNow,
                IncludesSecrets: exportSecrets,
                Endpoints: endpoints.Select(e => new ExportedEndpoint(
                    e.Name,
                    e.Provider,
                    e.BaseUrl,
                    exportSecrets && !string.IsNullOrWhiteSpace(SecretProtector.Readable(e.ApiKey)) ? e.ApiKey : null,
                    e.ModelId,
                    e.ApiVersion,
                    e.IsDefault,
                    e.MaxTokensPerRun)).ToList(),
                Plugins: plugins.Select(p => new ExportedPlugin(
                    p.Name,
                    p.Kind,
                    exportSecrets ? p.EndpointOrCommand : PluginConfigHelper.MaskEndpoint(p.Kind, p.EndpointOrCommand),
                    p.IsEnabled,
                    exportSecrets
                        ? SecretProtector.RemoveUnreadableSecrets(p.ConfigJson)
                        : PluginConfigHelper.RedactConfigJson(p.ConfigJson))).ToList(),
                Bots: bots.Select(b => new ExportedBot(
                    b.Name,
                    b.RoleDescription,
                    b.SystemPrompt,
                    b.IsEnabled,
                    b.AvatarIcon,
                    b.AvatarColor,
                    b.LlmEndpointId.HasValue && endpointNameById.TryGetValue(b.LlmEndpointId.Value, out var epName) ? epName : null,
                    b.BaseUrlOverride,
                    exportSecrets && !string.IsNullOrWhiteSpace(SecretProtector.Readable(b.ApiKeyOverride)) ? b.ApiKeyOverride : null,
                    b.ModelIdOverride,
                    b.ApprovalPolicy,
                    MapBindingsToNames(b.PluginBindingsJson, pluginNameById),
                    MapBindingsToNames(b.McpServerIdsJson, pluginNameById),
                    b.SkillProfile,
                    b.DefaultSkillsEnabled,
                    b.SkillOverridesJson)).ToList(),
                Rooms: rooms.Select(r => new ExportedRoom(
                    r.Name,
                    r.MaxConsecutiveTurns,
                    r.RoomBots
                        .OrderBy(rb => rb.DisplayOrder)
                        .Select(rb => botNameById.TryGetValue(rb.BotDefinitionId, out var bn) ? bn : null)
                        .Where(bn => !string.IsNullOrWhiteSpace(bn))
                        .Select(bn => bn!)
                        .ToList(),
                    MapBindingsToNames(r.PluginBindingsJson, pluginNameById),
                    r.MaxTokensPerRun,
                    r.Rules,
                    r.TurboModeEnabled,
                    r.IsArchived,
                    r.ProjectContext,
                    r.ModelIdOverride ?? string.Empty,
                    r.RoomBots
                        .Where(rb => rb.ModelIdOverride is not null && botNameById.ContainsKey(rb.BotDefinitionId))
                        .ToDictionary(rb => botNameById[rb.BotDefinitionId], rb => rb.ModelIdOverride!))).ToList());

            // Issue 1063: this read hands back the whole bundle, decrypted credentials included when includeSecrets
            // is on, so it leaves the same kind of trace as the actions around it. Flag and counts only: no name and
            // no value from the bundle reaches the detail. Writing it before the response goes out means a failure to
            // record the read fails the read, rather than letting credentials leave untraced.
            db.AuditEntries.Add(AuditLog.Create(
                "settings.exported",
                roomId: null,
                botName: null,
                target: "settings",
                outcome: "exported",
                detail: $"includeSecrets: {(exportSecrets ? "true" : "false")}; endpoints: {endpoints.Count}; plugins: {plugins.Count}; bots: {bots.Count}; rooms: {rooms.Count}",
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
            // Not ct: a client that hangs up after the bundle is built must still leave the trace of the read.
            await db.SaveChangesAsync(CancellationToken.None);

            return Results.Ok(bundle);
        });

        // Dry run of /import: says what the bundle would create, update and (in replace mode) remove, writing nothing.
        group.MapPost("/import/preview", async (
            SettingsImportRequest request,
            AsterlyDbContext db,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            var validationError = ValidateImportRequest(request);
            if (validationError is not null)
            {
                return validationError;
            }

            // The dry run says what the real import would refuse, and writes nothing, the refusal audit included.
            if (FindLlmEndpointRefusal(request.Bundle!, configuration) is { } llmRefusal)
            {
                return Results.BadRequest(new { error = llmRefusal.Refusal });
            }

            var bundle = request.Bundle!;
            var isReplace = string.Equals(request.Mode?.Trim(), "replace", StringComparison.OrdinalIgnoreCase);

            // Replace mode deletes every room, direct chats included; merge only matches group rooms by name.
            var rooms = await db.ChatRooms.AsNoTracking().Where(r => isReplace || !r.IsDirect).Select(r => r.Name).ToListAsync(ct);
            return Results.Ok(new SettingsImportPreview(
                isReplace ? "replace" : "merge",
                Diff(bundle.Endpoints?.Select(e => e.Name), await db.LlmEndpoints.AsNoTracking().Select(e => e.Name).ToListAsync(ct), isReplace),
                Diff(bundle.Plugins?.Select(p => p.Name), await db.PluginRegistryEntries.AsNoTracking().Select(p => p.Name).ToListAsync(ct), isReplace),
                Diff(bundle.Bots?.Select(b => b.Name), await db.Bots.AsNoTracking().Select(b => b.Name).ToListAsync(ct), isReplace),
                Diff(bundle.Rooms?.Select(r => r.Name), rooms, isReplace),
                await FindMissingCredentialsAsync(bundle, db, ct)));
        });

        group.MapPost("/import", async (
            SettingsImportRequest request,
            AsterlyDbContext db,
            IConfiguration configuration,
            InMemoryRunRegistry runRegistry,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var validationError = ValidateImportRequest(request);
            if (validationError is not null)
            {
                return validationError;
            }

            var bundle = request.Bundle!;
            var isReplace = string.Equals(request.Mode?.Trim(), "replace", StringComparison.OrdinalIgnoreCase);

            // Issue 1004: every address the bundle would store is checked before anything is written, so a refused
            // bundle changes nothing, replace mode included.
            if (FindLlmEndpointRefusal(bundle, configuration) is { } llmRefusal)
            {
                await LlmEndpointPolicy.RecordDenialAsync(db, llmRefusal.BaseUrl, llmRefusal.Subject, llmRefusal.Refusal,
                    httpContext.Connection.RemoteIpAddress?.ToString(), ct);
                return Results.BadRequest(new { error = llmRefusal.Refusal });
            }

            var existingPlugins = await db.PluginRegistryEntries.AsNoTracking().ToListAsync(ct);
            foreach (var item in bundle.Plugins ?? [])
            {
                var kind = string.IsNullOrWhiteSpace(item.Kind) ? "MCP" : PluginConfigHelper.NormalizeKind(item.Kind);
                var existing = existingPlugins.FirstOrDefault(p => string.Equals(p.Name, item.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                var endpoint = PluginConfigHelper.MergeEndpoint(kind, existing?.EndpointOrCommand, item.EndpointOrCommand);
                if (string.Equals(kind, McpPluginProvider.PluginKind, StringComparison.OrdinalIgnoreCase) &&
                    !McpCommandPolicy.IsAllowed(configuration, endpoint))
                {
                    var refusal = McpCommandPolicy.RefusalReason(configuration, endpoint);
                    await McpCommandPolicy.RecordDenialAsync(db, endpoint, item.Name,
                        httpContext.Connection.RemoteIpAddress?.ToString(), ct, refusal);
                    return Results.BadRequest(new { error = refusal ?? McpCommandPolicy.RefusalMessage });
                }
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // Replace recreates every row, so the stored credentials are remembered by name first and put back on the
            // rows of the same name: a bundle exported without secrets must not wipe them (#393). Values stay as
            // stored (encrypted), so nothing is decrypted here.
            var keptEndpointKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keptBotKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keptPlugins = new Dictionary<string, (string Endpoint, string Config)>(StringComparer.OrdinalIgnoreCase);
            if (isReplace)
            {
                foreach (var e in await db.LlmEndpoints.AsNoTracking().ToListAsync(ct))
                {
                    keptEndpointKeys[e.Name] = e.ApiKey;
                }
                foreach (var b in await db.Bots.AsNoTracking().ToListAsync(ct))
                {
                    if (!string.IsNullOrEmpty(b.ApiKeyOverride))
                    {
                        keptBotKeys[b.Name] = b.ApiKeyOverride;
                    }
                }
                foreach (var p in await db.PluginRegistryEntries.AsNoTracking().ToListAsync(ct))
                {
                    keptPlugins[p.Name] = (p.EndpointOrCommand, p.ConfigJson);
                }
            }

            if (isReplace)
            {
                // Replace deletes every room: end their active runs first, as deleting a room does, so an
                // orphaned run cannot keep calling the model and tools or write to rows that are gone (#289).
                foreach (var roomId in await db.ChatRooms.AsNoTracking().Select(r => r.Id).ToListAsync(ct))
                {
                    await RoomsEndpoints.CancelActiveRunAndWaitAsync(runRegistry, roomId, ct);
                }

                db.ChatRooms.RemoveRange(await db.ChatRooms.ToListAsync(ct));
                db.Bots.RemoveRange(await db.Bots.ToListAsync(ct));
                db.PluginRegistryEntries.RemoveRange(await db.PluginRegistryEntries.ToListAsync(ct));
                db.LlmEndpoints.RemoveRange(await db.LlmEndpoints.ToListAsync(ct));
                await db.SaveChangesAsync(ct);
            }

            var endpointsList = await db.LlmEndpoints.ToListAsync(ct);
            var endpointsByName = endpointsList.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
            var hasNewDefault = (bundle.Endpoints ?? []).Any(e => e.IsDefault);
            if (hasNewDefault)
            {
                foreach (var ep in endpointsList)
                {
                    ep.IsDefault = false;
                }
            }

            var endpointsImported = 0;
            foreach (var item in bundle.Endpoints ?? [])
            {
                var name = item.Name.Trim();
                if (!endpointsByName.TryGetValue(name, out var entity))
                {
                    entity = new LlmEndpoint
                    {
                        Id = Guid.NewGuid(),
                        Name = name,
                        ApiKey = keptEndpointKeys.GetValueOrDefault(name) ?? string.Empty
                    };
                    db.LlmEndpoints.Add(entity);
                    endpointsByName[name] = entity;
                }

                entity.Provider = item.Provider;
                entity.BaseUrl = item.BaseUrl.Trim();
                if (!string.IsNullOrWhiteSpace(item.ApiKey))
                {
                    entity.ApiKey = item.ApiKey;
                }
                entity.ModelId = string.IsNullOrWhiteSpace(item.ModelId) ? "default" : item.ModelId.Trim();
                entity.ApiVersion = string.IsNullOrWhiteSpace(item.ApiVersion) ? null : item.ApiVersion.Trim();
                if (item.IsDefault)
                {
                    foreach (var other in endpointsByName.Values)
                    {
                        other.IsDefault = false;
                    }
                }
                entity.IsDefault = item.IsDefault;
                // Bundles exported before the endpoint budget existed omit it: keep the stored value.
                if (item.MaxTokensPerRun is { } endpointTokens)
                {
                    entity.MaxTokensPerRun = endpointTokens >= 0 ? endpointTokens : null;
                }
                endpointsImported++;
            }

            var pluginsList = await db.PluginRegistryEntries.ToListAsync(ct);
            var pluginsByName = pluginsList.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            var pluginsImported = 0;

            foreach (var item in bundle.Plugins ?? [])
            {
                var name = item.Name.Trim();
                if (!pluginsByName.TryGetValue(name, out var entity))
                {
                    keptPlugins.TryGetValue(name, out var keptPlugin);
                    entity = new PluginRegistryEntry
                    {
                        Id = Guid.NewGuid(),
                        Name = name,
                        EndpointOrCommand = keptPlugin.Endpoint ?? string.Empty,
                        ConfigJson = keptPlugin.Config ?? "{}"
                    };
                    db.PluginRegistryEntries.Add(entity);
                    pluginsByName[name] = entity;
                }

                entity.Kind = string.IsNullOrWhiteSpace(item.Kind) ? "MCP" : PluginConfigHelper.NormalizeKind(item.Kind);
                entity.EndpointOrCommand = PluginConfigHelper.MergeEndpoint(entity.Kind, entity.EndpointOrCommand, item.EndpointOrCommand);
                entity.IsEnabled = item.IsEnabled;
                entity.ConfigJson = PluginConfigHelper.MergeConfigJson(
                    entity.ConfigJson,
                    string.IsNullOrWhiteSpace(item.ConfigJson) ? "{}" : item.ConfigJson);
                pluginsImported++;
            }

            var botsList = await db.Bots.ToListAsync(ct);
            var botsByName = botsList.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            var botsImported = 0;

            foreach (var item in bundle.Bots ?? [])
            {
                var name = item.Name.Trim();
                if (!botsByName.TryGetValue(name, out var entity))
                {
                    entity = new BotDefinition
                    {
                        Id = Guid.NewGuid(),
                        Name = name,
                        ApiKeyOverride = keptBotKeys.GetValueOrDefault(name)
                    };
                    db.Bots.Add(entity);
                    botsByName[name] = entity;
                }

                entity.RoleDescription = item.RoleDescription ?? string.Empty;
                entity.SystemPrompt = item.SystemPrompt ?? string.Empty;
                entity.SkillProfile = item.SkillProfile ?? entity.SkillProfile;
                entity.DefaultSkillsEnabled = item.DefaultSkillsEnabled ?? entity.DefaultSkillsEnabled;
                entity.SkillOverridesJson = item.SkillOverridesJson ?? entity.SkillOverridesJson;
                entity.IsEnabled = item.IsEnabled;
                entity.AvatarIcon = string.IsNullOrWhiteSpace(item.AvatarIcon) ? "Bot" : item.AvatarIcon.Trim();
                entity.AvatarColor = string.IsNullOrWhiteSpace(item.AvatarColor) ? "#6366f1" : item.AvatarColor.Trim();
                entity.LlmEndpointId = !string.IsNullOrWhiteSpace(item.LlmEndpointName) &&
                                       endpointsByName.TryGetValue(item.LlmEndpointName.Trim(), out var resolvedEp)
                    ? resolvedEp.Id
                    : null;
                entity.BaseUrlOverride = string.IsNullOrWhiteSpace(item.BaseUrlOverride) ? null : item.BaseUrlOverride.Trim();
                if (!string.IsNullOrWhiteSpace(item.ApiKeyOverride))
                {
                    entity.ApiKeyOverride = item.ApiKeyOverride;
                }
                entity.ModelIdOverride = string.IsNullOrWhiteSpace(item.ModelIdOverride) ? null : item.ModelIdOverride.Trim();
                // The import is the third write path: a bundle carrying a below-floor policy must not plant a row
                // the floor then has to clamp at every run (#829 AC1b - the hole that made #584 incomplete).
                entity.ApprovalPolicy = ApprovalPolicyFloor.Effective(item.ApprovalPolicy, configuration);
                entity.PluginBindingsJson = ResolveNamesToPluginBindingsJson(item.PluginBindings, pluginsByName);
                entity.McpServerIdsJson = ResolveNamesToPluginBindingsJson(item.McpServerIds, pluginsByName);
                botsImported++;
            }

            var roomsList = await db.ChatRooms
                .Where(r => !r.IsDirect)
                .Include(r => r.RoomBots)
                .ToListAsync(ct);
            var roomsByName = roomsList.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            var roomsImported = 0;

            foreach (var item in bundle.Rooms ?? [])
            {
                var name = item.Name.Trim();
                if (!roomsByName.TryGetValue(name, out var entity))
                {
                    entity = new ChatRoom
                    {
                        Id = Guid.NewGuid(),
                        Name = name
                    };
                    db.ChatRooms.Add(entity);
                    roomsByName[name] = entity;
                }

                entity.MaxConsecutiveTurns = Math.Clamp(item.MaxConsecutiveTurns, 0, 100);
                // Bundles exported before MaxTokensPerRun existed omit it: keep the stored value (null for new rooms).
                // A room value overrides the endpoint and global budgets (0 = unlimited); a negative value means inherit.
                if (item.MaxTokensPerRun is { } maxTokens)
                {
                    entity.MaxTokensPerRun = maxTokens >= 0 ? maxTokens : null;
                }
                entity.PluginBindingsJson = ResolveNamesToPluginBindingsJson(item.PluginBindings, pluginsByName);
                if (item.Rules is not null)
                {
                    // Bundles exported before room rules existed omit them: keep the stored rules.
                    var newRules = item.Rules.Trim();
                    RoomsEndpoints.AuditRulesChange(db, entity.Id, entity.Rules, newRules, httpContext);
                    entity.Rules = newRules;
                }
                if (item.ProjectContext is not null)
                {
                    var newProjectContext = item.ProjectContext.Trim();
                    RoomsEndpoints.AuditProjectContextChange(
                        db, entity.Id, entity.ProjectContext, newProjectContext, httpContext);
                    entity.ProjectContext = newProjectContext;
                }
                if (item.ModelIdOverride is not null)
                {
                    // Bundles exported before model overrides existed omit it: keep the stored override.
                    entity.ModelIdOverride = RoomsEndpoints.NormalizeModelId(item.ModelIdOverride);
                }
                if (item.TurboModeEnabled is { } turboModeEnabled)
                {
                    // Issue 584: import is the other write path for this flag, so a bundle cannot grant Turbo that the
                    // policy forbids. Writing false rather than leaving the stored value alone is deliberate here -
                    // unlike a flag that predates the policy, this one is a fresh grant arriving through the bundle.
                    entity.TurboModeEnabled = TurboModePolicy.Effective(turboModeEnabled, configuration);
                }
                if (item.IsArchived is { } isArchived)
                {
                    entity.IsArchived = isArchived;
                }

                entity.RoomBots.Clear();
                var order = 0;
                foreach (var botName in (item.BotNames ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (botsByName.TryGetValue(botName.Trim(), out var resolvedBot))
                    {
                        entity.RoomBots.Add(new RoomBot
                        {
                            ChatRoomId = entity.Id,
                            BotDefinitionId = resolvedBot.Id,
                            DisplayOrder = order++,
                            ModelIdOverride = RoomsEndpoints.NormalizeModelId(
                                item.BotModelIdOverrides?.FirstOrDefault(kv =>
                                    string.Equals(kv.Key.Trim(), botName.Trim(), StringComparison.OrdinalIgnoreCase)).Value)
                        });
                    }
                }

                roomsImported++;
            }

            // Issue 583: one entry per import request, naming the mode and how many rows of each kind it touched.
            // Room rules and project context keep writing their own per-room entries (AuditRulesChange /
            // AuditProjectContextChange above), so a bundle with N rooms produces N of those plus this summary.
            db.AuditEntries.Add(AuditLog.Create(
                "settings.imported",
                roomId: null,
                botName: null,
                target: "settings",
                outcome: "imported",
                detail: $"mode: {(isReplace ? "replace" : "merge")}; endpoints: {endpointsImported}; plugins: {pluginsImported}; bots: {botsImported}; rooms: {roomsImported}",
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return Results.Ok(new SettingsImportResult(
                endpointsImported,
                pluginsImported,
                botsImported,
                roomsImported));
        });

        return routes;
    }

    /// <summary>
    /// Items that will have no usable credential after the import (issue 393): a bundle exported without secrets carries
    /// no endpoint key and a masked webhook URL or connection string, and only a stored item of the same name can fill them.
    /// </summary>
    private static async Task<IReadOnlyList<string>> FindMissingCredentialsAsync(SettingsExportBundle bundle, AsterlyDbContext db, CancellationToken ct)
    {
        var missing = new List<string>();
        var storedKeys = (await db.LlmEndpoints.AsNoTracking().Where(e => e.ApiKey != "").Select(e => e.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var storedPlugins = (await db.PluginRegistryEntries.AsNoTracking().Where(p => p.EndpointOrCommand != "").Select(p => p.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var endpoint in bundle.Endpoints ?? [])
        {
            if (string.IsNullOrEmpty(endpoint.ApiKey) && !storedKeys.Contains(endpoint.Name))
            {
                missing.Add($"endpoint: {endpoint.Name}");
            }
        }

        foreach (var plugin in bundle.Plugins ?? [])
        {
            if (PluginConfigHelper.IsEncryptedEndpointKind(plugin.Kind)
                && (string.IsNullOrEmpty(plugin.EndpointOrCommand) || plugin.EndpointOrCommand.Contains(PluginConfigHelper.RedactedPlaceholder, StringComparison.Ordinal))
                && !storedPlugins.Contains(plugin.Name))
            {
                missing.Add($"plugin: {plugin.Name}");
            }
        }

        return missing;
    }

    private static ImportChange Diff(IEnumerable<string>? incoming, IReadOnlyCollection<string> existing, bool replace)
    {
        var existingNames = existing.Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = (incoming ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (replace)
        {
            return new ImportChange(names.Count, 0, existingNames.Count);
        }

        var updates = names.Count(existingNames.Contains);
        return new ImportChange(names.Count - updates, updates, 0);
    }

    /// <summary>Path of the first null item in the bundle's collections (for example "rooms[0].botNames[1]"), or null (#292).</summary>
    private static string? FindNullEntry(SettingsExportBundle bundle)
    {
        static string? First<T>(string name, IReadOnlyList<T?>? items) where T : class
        {
            for (var i = 0; i < (items?.Count ?? 0); i++)
            {
                if (items![i] is null)
                {
                    return $"{name}[{i}]";
                }
            }

            return null;
        }

        var found = First("endpoints", bundle.Endpoints) ?? First("plugins", bundle.Plugins) ?? First("bots", bundle.Bots) ?? First("rooms", bundle.Rooms);
        if (found is not null)
        {
            return found;
        }

        for (var r = 0; r < (bundle.Rooms?.Count ?? 0); r++)
        {
            var inner = First($"rooms[{r}].botNames", bundle.Rooms![r].BotNames);
            if (inner is not null)
            {
                return inner;
            }
        }

        return null;
    }

    private sealed record LlmEndpointRefusal(string BaseUrl, string Subject, string Refusal);

    /// <summary>The first endpoint or bot override in the bundle whose host the machine policy does not allow, or null.</summary>
    private static LlmEndpointRefusal? FindLlmEndpointRefusal(SettingsExportBundle bundle, IConfiguration configuration)
    {
        foreach (var endpoint in bundle.Endpoints ?? [])
        {
            if (LlmEndpointPolicy.Evaluate(configuration, endpoint.BaseUrl) is { Allowed: false } decision)
            {
                return new(endpoint.BaseUrl, endpoint.Name, decision.Refusal ?? "The LLM endpoint host is not allowed.");
            }
        }

        foreach (var bot in bundle.Bots ?? [])
        {
            if (!string.IsNullOrWhiteSpace(bot.BaseUrlOverride) &&
                LlmEndpointPolicy.Evaluate(configuration, bot.BaseUrlOverride) is { Allowed: false } decision)
            {
                return new(bot.BaseUrlOverride, bot.Name, decision.Refusal ?? "The LLM endpoint host is not allowed.");
            }
        }

        return null;
    }

    private static IResult? ValidateImportRequest(SettingsImportRequest? request)
    {
        if (request?.Bundle is null)
        {
            return Results.BadRequest(new { error = "Settings bundle is required." });
        }

        if (request.Bundle.SchemaVersion != CurrentSchemaVersion)
        {
            return Results.BadRequest(new
            {
                error = $"Unsupported settings schemaVersion '{request.Bundle.SchemaVersion}'. Expected {CurrentSchemaVersion}."
            });
        }

        var nullEntry = FindNullEntry(request.Bundle);
        if (nullEntry is not null)
        {
            return Results.BadRequest(new { error = $"{nullEntry} is empty." });
        }

        var mode = request.Mode?.Trim();
        if (!string.IsNullOrEmpty(mode) &&
            !string.Equals(mode, "merge", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, "replace", StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "Import mode must be 'merge' or 'replace'." });
        }

        foreach (var ep in request.Bundle.Endpoints ?? [])
        {
            if (string.IsNullOrWhiteSpace(ep.Name))
            {
                return Results.BadRequest(new { error = "Every exported endpoint must have a non-empty name." });
            }
            if (string.IsNullOrWhiteSpace(ep.BaseUrl) ||
                !Uri.TryCreate(ep.BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.BadRequest(new { error = $"Endpoint '{ep.Name}' has an invalid BaseUrl." });
            }
        }

        foreach (var plugin in request.Bundle.Plugins ?? [])
        {
            if (string.IsNullOrWhiteSpace(plugin.Name))
            {
                return Results.BadRequest(new { error = "Every exported plugin must have a non-empty name." });
            }
            if (!JsonBindingHelpers.IsValidJsonObject(plugin.ConfigJson))
            {
                return Results.BadRequest(new { error = $"Plugin '{plugin.Name}' has invalid ConfigJson." });
            }
            if (!PluginConfigHelper.IsValidEndpointForKind(plugin.Kind, plugin.EndpointOrCommand))
            {
                return Results.BadRequest(new { error = $"Plugin '{plugin.Name}' needs an http or https EndpointOrCommand for its kind." });
            }
        }

        foreach (var bot in request.Bundle.Bots ?? [])
        {
            var skillError = DefaultSkillCatalog.Validate(bot.SkillProfile, bot.SkillOverridesJson);
            if (skillError is not null)
            {
                return Results.BadRequest(new { error = $"Bot '{bot.Name}': {skillError}" });
            }
            if (string.IsNullOrWhiteSpace(bot.Name) || !BotNameRegex().IsMatch(bot.Name.Trim()))
            {
                return Results.BadRequest(new { error = $"Bot '{bot.Name}' has an invalid name." });
            }

            if (!string.IsNullOrWhiteSpace(bot.BaseUrlOverride) &&
                (!Uri.TryCreate(bot.BaseUrlOverride.Trim(), UriKind.Absolute, out var baseUri) ||
                 (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)))
            {
                return Results.BadRequest(new { error = $"Bot '{bot.Name}' has an invalid BaseUrlOverride." });
            }
        }

        foreach (var room in request.Bundle.Rooms ?? [])
        {
            if (string.IsNullOrWhiteSpace(room.Name))
            {
                return Results.BadRequest(new { error = "Every exported room must have a non-empty name." });
            }

            if (room.Name.Trim().Length > RoomsEndpoints.MaxRoomNameLength)
            {
                return Results.BadRequest(new { error = $"Room names cannot exceed {RoomsEndpoints.MaxRoomNameLength} characters." });
            }

            if (room.Rules?.Trim().Length > RoomsEndpoints.MaxRoomRulesLength)
            {
                return Results.BadRequest(new { error = $"Room '{room.Name}' rules exceed {RoomsEndpoints.MaxRoomRulesLength} characters." });
            }

            if (room.ProjectContext?.Trim().Length > RoomsEndpoints.MaxRoomProjectContextLength)
            {
                return Results.BadRequest(new { error = $"Room '{room.Name}' project context exceeds {RoomsEndpoints.MaxRoomProjectContextLength} characters." });
            }
        }

        return null;
    }

    private static IReadOnlyList<string> MapBindingsToNames(
        string? rawJson,
        IReadOnlyDictionary<string, string> pluginNameById)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(rawJson) ?? [];
            return items
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => pluginNameById.TryGetValue(x.Trim(), out var name) ? name : x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string ResolveNamesToPluginBindingsJson(
        IReadOnlyList<string>? namesOrIds,
        IReadOnlyDictionary<string, PluginRegistryEntry> pluginsByName)
    {
        if (namesOrIds is null || namesOrIds.Count == 0)
        {
            return "[]";
        }

        var resolved = namesOrIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x =>
            {
                var trimmed = x.Trim();
                return pluginsByName.TryGetValue(trimmed, out var plugin)
                    ? plugin.Id.ToString()
                    : trimmed;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return JsonSerializer.Serialize(resolved);
    }

    public sealed record SettingsExportBundle(
        int SchemaVersion,
        DateTimeOffset ExportedAt,
        bool IncludesSecrets,
        IReadOnlyList<ExportedEndpoint> Endpoints,
        IReadOnlyList<ExportedPlugin> Plugins,
        IReadOnlyList<ExportedBot> Bots,
        IReadOnlyList<ExportedRoom> Rooms);

    public sealed record ExportedEndpoint(
        string Name,
        LlmProviderKind Provider,
        string BaseUrl,
        string? ApiKey,
        string ModelId,
        string? ApiVersion,
        bool IsDefault,
        long? MaxTokensPerRun = null);

    public sealed record ExportedPlugin(
        string Name,
        string Kind,
        string EndpointOrCommand,
        bool IsEnabled,
        string ConfigJson);

    public sealed record ExportedBot(
        string Name,
        string RoleDescription,
        string SystemPrompt,
        bool IsEnabled,
        string AvatarIcon,
        string AvatarColor,
        string? LlmEndpointName,
        string? BaseUrlOverride,
        string? ApiKeyOverride,
        string? ModelIdOverride,
        ApprovalPolicy ApprovalPolicy,
        IReadOnlyList<string> PluginBindings,
        IReadOnlyList<string> McpServerIds,
        string? SkillProfile = null,
        bool? DefaultSkillsEnabled = null,
        string? SkillOverridesJson = null);

    public sealed record ExportedRoom(
        string Name,
        int MaxConsecutiveTurns,
        IReadOnlyList<string> BotNames,
        IReadOnlyList<string> PluginBindings,
        int? MaxTokensPerRun = null,
        string? Rules = null,
        bool? TurboModeEnabled = null,
        bool? IsArchived = null,
        string? ProjectContext = null,
        string? ModelIdOverride = null,
        IReadOnlyDictionary<string, string>? BotModelIdOverrides = null);

    public sealed record SettingsImportRequest(
        SettingsExportBundle? Bundle,
        string? Mode = "merge");

    public sealed record ImportChange(int Create, int Update, int Remove);

    public sealed record SettingsImportPreview(
        string Mode,
        ImportChange Endpoints,
        ImportChange Plugins,
        ImportChange Bots,
        ImportChange Rooms,
        IReadOnlyList<string> CredentialsMissing);

    public sealed record SettingsImportResult(
        int EndpointsImported,
        int PluginsImported,
        int BotsImported,
        int RoomsImported);
}
