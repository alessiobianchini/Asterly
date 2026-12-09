using System.Text.Json;
using MAFBot.Api.Data;
using MAFBot.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for managing external plugin and MCP server registry entries.
/// </summary>
public static class PluginsEndpoints
{
    public static IEndpointRouteBuilder MapPluginsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/plugins");

        group.MapGet("/", async (MafBotDbContext db, CancellationToken ct) =>
        {
            var plugins = await db.PluginRegistryEntries
                .AsNoTracking()
                .OrderBy(p => p.Name)
                .ToListAsync(ct);

            return Results.Ok(plugins.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
            return plugin is null ? Results.NotFound() : Results.Ok(ToResponse(plugin));
        });

        group.MapPost("/", async (PluginUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            var validationError = await ValidatePluginRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            var plugin = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Kind = string.IsNullOrWhiteSpace(request.Kind) ? "mcp" : request.Kind.Trim(),
                EndpointOrCommand = request.EndpointOrCommand?.Trim() ?? string.Empty,
                IsEnabled = request.IsEnabled ?? true,
                ConfigJson = string.IsNullOrWhiteSpace(request.ConfigJson) ? "{}" : request.ConfigJson
            };

            db.PluginRegistryEntries.Add(plugin);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/plugins/{plugin.Id}", ToResponse(plugin));
        });

        group.MapPut("/{id:guid}", async (Guid id, PluginUpsertRequest request, MafBotDbContext db, McpClientPool mcpPool, CancellationToken ct) =>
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

            plugin.Name = request.Name.Trim();
            if (!string.IsNullOrWhiteSpace(request.Kind))
            {
                plugin.Kind = request.Kind.Trim();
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

            await db.SaveChangesAsync(ct);
            await mcpPool.InvalidateAsync(id);
            return Results.Ok(ToResponse(plugin));
        });

        group.MapPost("/{id:guid}/test", async (
            Guid id,
            MafBotDbContext db,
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
                return Results.Ok(result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return Results.Ok(new PluginTestResult(false, $"Connection test failed: {ex.Message}"));
            }
        });

        group.MapDelete("/{id:guid}", async (Guid id, MafBotDbContext db, McpClientPool mcpPool, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (plugin is null)
            {
                return Results.NotFound();
            }

            db.PluginRegistryEntries.Remove(plugin);
            await db.SaveChangesAsync(ct);
            await mcpPool.InvalidateAsync(id);
            return Results.NoContent();
        });

        return routes;
    }

    private static async Task<IResult?> ValidatePluginRequestAsync(
        MafBotDbContext db,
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
        var isHttpPlugin = kind is "builtin:github" or "builtin:azure-devops" or "builtin:jira" or "builtin:notifier" or "builtin:web-search";
        if (isHttpPlugin && !string.IsNullOrWhiteSpace(request.EndpointOrCommand))
        {
            if (!Uri.TryCreate(request.EndpointOrCommand.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.BadRequest(new { error = "EndpointOrCommand must be a valid http or https URL for this plugin kind." });
            }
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
        SecretProtector.HasUnreadableSecret(plugin.ConfigJson));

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
        bool SecretUnreadable = false);
}
