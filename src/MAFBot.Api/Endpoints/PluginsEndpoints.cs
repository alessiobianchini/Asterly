using System.Text.Json;
using MAFBot.Api.Data;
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

        group.MapPut("/{id:guid}", async (Guid id, PluginUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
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
                plugin.EndpointOrCommand = request.EndpointOrCommand.Trim();
            }
            if (request.IsEnabled.HasValue)
            {
                plugin.IsEnabled = request.IsEnabled.Value;
            }
            if (request.ConfigJson is not null)
            {
                plugin.ConfigJson = string.IsNullOrWhiteSpace(request.ConfigJson) ? "{}" : request.ConfigJson;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(plugin));
        });

        group.MapDelete("/{id:guid}", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var plugin = await db.PluginRegistryEntries.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (plugin is null)
            {
                return Results.NotFound();
            }

            db.PluginRegistryEntries.Remove(plugin);
            await db.SaveChangesAsync(ct);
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

        var normalizedName = request.Name.Trim().ToLowerInvariant();
        var duplicateExists = await db.PluginRegistryEntries.AnyAsync(
            p => (existingId == null || p.Id != existingId.Value) && p.Name.ToLower() == normalizedName,
            ct);

        if (duplicateExists)
        {
            return Results.Conflict(new { error = $"A plugin named '{request.Name.Trim()}' already exists." });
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
        plugin.EndpointOrCommand,
        plugin.IsEnabled,
        plugin.ConfigJson,
        plugin.CreatedAt);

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
        DateTimeOffset CreatedAt);
}
