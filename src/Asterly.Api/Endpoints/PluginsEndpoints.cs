using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for managing external plugin and MCP server registry entries.
/// </summary>
public static class PluginsEndpoints
{
    public static IEndpointRouteBuilder MapPluginsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/plugins");

        group.MapGet("/", async (AsterlyDbContext db, CancellationToken ct) =>
        {
            var plugins = await db.PluginRegistryEntries
                .AsNoTracking()
                .OrderBy(p => p.Name)
                .ToListAsync(ct);

            return Results.Ok(plugins.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, AsterlyDbContext db, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
            return plugin is null ? Results.NotFound() : Results.Ok(ToResponse(plugin));
        });

        group.MapPost("/", async (PluginUpsertRequest request, AsterlyDbContext db, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
        {
            var validationError = await ValidatePluginRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            var kind = string.IsNullOrWhiteSpace(request.Kind) ? "mcp" : PluginConfigHelper.NormalizeKind(request.Kind);
            if (string.Equals(kind, McpPluginProvider.PluginKind, StringComparison.OrdinalIgnoreCase) &&
                !McpCommandPolicy.IsAllowed(configuration, request.EndpointOrCommand))
            {
                // Which rule refused is published with the refusal (#942): a 400 quoting the command key for an
                // address the egress rule rejected sends the user, and any operator reading the audit, to the wrong setting.
                var refusal = McpCommandPolicy.RefusalReason(configuration, request.EndpointOrCommand);
                await McpCommandPolicy.RecordDenialAsync(
                    db, request.EndpointOrCommand, request.Name.Trim(),
                    httpContext.Connection.RemoteIpAddress?.ToString(), ct, refusal);
                return Results.BadRequest(new { error = refusal ?? McpCommandPolicy.RefusalMessage });
            }

            var plugin = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Kind = string.IsNullOrWhiteSpace(request.Kind) ? "mcp" : PluginConfigHelper.NormalizeKind(request.Kind),
                EndpointOrCommand = request.EndpointOrCommand?.Trim() ?? string.Empty,
                IsEnabled = request.IsEnabled ?? true,
                ConfigJson = string.IsNullOrWhiteSpace(request.ConfigJson) ? "{}" : request.ConfigJson
            };

            db.PluginRegistryEntries.Add(plugin);
            // Issue 583: a registered plugin can run any executable, so its command line is audited on creation.
            db.AuditEntries.Add(ConfigAudit.Change(
                "plugin.created", plugin.Name,
                before: new Dictionary<string, string?>(),
                after: ConfigAudit.Snapshot(plugin),
                httpContext, outcome: "created"));
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/plugins/{plugin.Id}", ToResponse(plugin));
        });

        group.MapPut("/{id:guid}", async (Guid id, PluginUpsertRequest request, AsterlyDbContext db, McpClientPool mcpPool, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (plugin is null)
            {
                return Results.NotFound();
            }

            var validationError = await ValidatePluginRequestAsync(db, request, existingId: id, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            var kind = string.IsNullOrWhiteSpace(request.Kind) ? plugin.Kind : PluginConfigHelper.NormalizeKind(request.Kind);
            var endpoint = request.EndpointOrCommand is null
                ? plugin.EndpointOrCommand
                : PluginConfigHelper.MergeEndpoint(kind, plugin.EndpointOrCommand, request.EndpointOrCommand);
            if (string.Equals(kind, McpPluginProvider.PluginKind, StringComparison.OrdinalIgnoreCase) &&
                !McpCommandPolicy.IsAllowed(configuration, endpoint))
            {
                var refusal = McpCommandPolicy.RefusalReason(configuration, endpoint);
                await McpCommandPolicy.RecordDenialAsync(
                    db, endpoint, plugin.Name, httpContext.Connection.RemoteIpAddress?.ToString(), ct, refusal);
                return Results.BadRequest(new { error = refusal ?? McpCommandPolicy.RefusalMessage });
            }

            var beforePlugin = ConfigAudit.Snapshot(plugin);

            plugin.Name = request.Name.Trim();
            if (!string.IsNullOrWhiteSpace(request.Kind))
            {
                plugin.Kind = PluginConfigHelper.NormalizeKind(request.Kind);
            }
            if (request.EndpointOrCommand is not null)
            {
                plugin.EndpointOrCommand = PluginConfigHelper.MergeEndpoint(plugin.Kind, plugin.EndpointOrCommand, request.EndpointOrCommand);
            }
            if (request.IsEnabled.HasValue)
            {
                plugin.IsEnabled = request.IsEnabled.Value;
            }
            if (request.ConfigJson is not null)
            {
                plugin.ConfigJson = PluginConfigHelper.MergeConfigJson(
                    plugin.ConfigJson,
                    string.IsNullOrWhiteSpace(request.ConfigJson) ? "{}" : request.ConfigJson);
            }

            db.AuditEntries.Add(ConfigAudit.Change(
                "plugin.updated", plugin.Name, beforePlugin, ConfigAudit.Snapshot(plugin), httpContext));
            await db.SaveChangesAsync(ct);
            await mcpPool.InvalidateAsync(id);
            return Results.Ok(ToResponse(plugin));
        });

        group.MapPost("/{id:guid}/test", async (
            Guid id,
            AsterlyDbContext db,
            IEnumerable<IBotPluginProvider> providers,
            CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
            if (plugin is null)
            {
                return Results.NotFound();
            }

            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.Kind, plugin.Kind, StringComparison.OrdinalIgnoreCase));

            if (provider is null)
            {
                return Results.Ok(new PluginTestResult(false, $"No live connection tester registered for kind '{plugin.Kind}'."));
            }

            try
            {
                var result = await provider.TestConnectionAsync(plugin, ct);
                return Results.Ok(new PluginTestResult(result.Ok, SecretRedactor.Redact(result.Message)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return Results.Ok(new PluginTestResult(false,
                    SecretRedactor.Redact($"Connection test failed: {ex.Message}")));
            }
        });

        group.MapDelete("/{id:guid}", async (Guid id, AsterlyDbContext db, McpClientPool mcpPool, HttpContext httpContext, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (plugin is null)
            {
                return Results.NotFound();
            }

            var removedPlugin = ConfigAudit.Snapshot(plugin);
            var removedPluginName = plugin.Name;

            db.PluginRegistryEntries.Remove(plugin);
            db.AuditEntries.Add(ConfigAudit.Removed("plugin.deleted", removedPluginName, removedPlugin, httpContext));
            await db.SaveChangesAsync(ct);
            await mcpPool.InvalidateAsync(id);
            return Results.NoContent();
        });

        return routes;
    }

    private static async Task<IResult?> ValidatePluginRequestAsync(
        AsterlyDbContext db,
        PluginUpsertRequest request,
        Guid? existingId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = "Plugin name is required." });
        }

        if (!JsonBindingHelpers.IsValidJsonObject(request.ConfigJson))
        {
            return Results.BadRequest(new { error = "ConfigJson must be a valid JSON object." });
        }

        var normalizedName = request.Name.Trim().ToLowerInvariant();
        var duplicateExists = await db.PluginRegistryEntries.AnyAsync(
            p => (existingId == null || p.Id != existingId.Value) && p.Name.ToLower() == normalizedName,
            ct);

        if (duplicateExists)
        {
            return Results.Conflict(new { error = $"A plugin named '{request.Name.Trim()}' already exists." });
        }

        var kind = string.IsNullOrWhiteSpace(request.Kind) ? "mcp" : request.Kind.Trim();
        if (!PluginConfigHelper.IsValidEndpointForKind(kind, request.EndpointOrCommand))
        {
            return Results.BadRequest(new { error = "EndpointOrCommand must be a valid http or https URL for this plugin kind." });
        }

        if (!string.IsNullOrWhiteSpace(request.ConfigJson))
        {
            try
            {
                using var _ = JsonDocument.Parse(request.ConfigJson);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "ConfigJson must be valid JSON." });
            }
        }

        return null;
    }

    private static PluginResponse ToResponse(PluginRegistryEntry plugin) => new(
        plugin.Id,
        plugin.Name,
        plugin.Kind,
        PluginConfigHelper.MaskEndpoint(plugin.Kind, plugin.EndpointOrCommand),
        plugin.IsEnabled,
        PluginConfigHelper.RedactConfigJson(plugin.ConfigJson),
        plugin.CreatedAt,
        SecretProtector.HasUnreadableSecret(plugin.ConfigJson),
        PluginConfigHelper.IsSecretMissing(plugin.Kind, plugin.EndpointOrCommand));

    public sealed record PluginUpsertRequest(
        string Name,
        string? Kind,
        string? EndpointOrCommand,
        bool? IsEnabled,
        string? ConfigJson);

    public sealed record PluginResponse(
        Guid Id,
        string Name,
        string Kind,
        string EndpointOrCommand,
        bool IsEnabled,
        string ConfigJson,
        DateTimeOffset CreatedAt,
        bool SecretUnreadable = false,
        bool SecretMissing = false);
}
