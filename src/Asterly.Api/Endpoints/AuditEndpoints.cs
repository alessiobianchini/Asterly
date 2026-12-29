using System.Globalization;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Read-only access to the append-only audit log (approval decisions and tool executions).
/// </summary>
public static class AuditEndpoints
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 1000;

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/audit", async (Guid? roomId, Guid? runId, int? limit, AsterlyDbContext db, CancellationToken ct) =>
        {
            var query = db.AuditEntries.AsNoTracking();
            if (roomId is { } id)
            {
                query = query.Where(a => a.ChatRoomId == id);
            }

            if (runId is { } run)
            {
                query = query.Where(a => a.RunId == run);
            }

            var entries = await query
                .OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit))
                .ToListAsync(ct);

            return Results.Ok(entries.Select(ToResponse).ToList());
        });

        routes.MapGet("/api/audit/export", async (
            string? format,
            string? from,
            string? to,
            string? actor,
            Guid? roomId,
            HttpContext http,
            AsterlyDbContext db,
            CancellationToken ct) =>
        {
            var asCsv = string.Equals(format ?? "csv", "csv", StringComparison.OrdinalIgnoreCase);
            if (!asCsv && !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "format must be csv or json." });
            }

            if (!TryParseInstant(from, out var fromAt) || !TryParseInstant(to, out var toAt))
            {
                return Results.BadRequest(new { error = "from and to must be ISO 8601 dates (e.g. 2026-12-01 or 2026-12-01T10:00:00Z)." });
            }

            if (fromAt is { } start && toAt is { } end && start > end)
            {
                return Results.BadRequest(new { error = "from must not be after to." });
            }

            var query = db.AuditEntries.AsNoTracking();
            if (fromAt is { } f) query = query.Where(a => a.CreatedAt >= f);
            if (toAt is { } t) query = query.Where(a => a.CreatedAt <= t);
            if (!string.IsNullOrWhiteSpace(actor)) query = query.Where(a => a.Actor == actor.Trim());
            if (roomId is { } room) query = query.Where(a => a.ChatRoomId == room);

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            http.Response.ContentType = asCsv ? "text/csv" : "application/json";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"asterly-audit-{stamp}.{(asCsv ? "csv" : "json")}\"";

            var rows = query.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).AsAsyncEnumerable();
            if (asCsv)
            {
                await WriteCsvAsync(http.Response.Body, rows, ct);
            }
            else
            {
                await WriteJsonAsync(http.Response.Body, rows, ct);
            }

            return Results.Empty;
        });

        routes.MapGet("/api/audit/plugin-usage", async (
            Guid? roomId,
            string? from,
            string? to,
            AsterlyDbContext db,
            CancellationToken ct) =>
        {
            if (!TryParseInstant(from, out var fromAt) || !TryParseInstant(to, out var toAt))
            {
                return Results.BadRequest(new { error = "from and to must be ISO 8601 dates (e.g. 2026-12-01 or 2026-12-01T10:00:00Z)." });
            }

            if (fromAt is { } start && toAt is { } end && start > end)
            {
                return Results.BadRequest(new { error = "from must not be after to." });
            }

            var calls = db.AuditEntries.AsNoTracking().Where(a => a.Action == "tool.call");
            if (roomId is { } room)
            {
                calls = calls.Where(a => a.ChatRoomId == room);
            }

            if (fromAt is { } f)
            {
                calls = calls.Where(a => a.CreatedAt >= f);
            }

            if (toAt is { } t)
            {
                calls = calls.Where(a => a.CreatedAt <= t);
            }

            // Only the fields the summary needs leave the database; detail stays raw here because the
            // grouping key is read below, and every value the response echoes goes through RedactOrNull.
            var rows = await calls
                .OrderBy(a => a.CreatedAt)
                .Select(a => new ToolCallRow(a.CreatedAt, a.BotName, a.Outcome, a.Detail))
                .ToListAsync(ct);

            // #808: the registry is what turns a recorded name into a plugin id, so rows written before the
            // id existed join the same group as the rows that carry it.
            var registry = new PluginRegistry((await db.PluginRegistryEntries.AsNoTracking()
                    .Select(p => new { p.Id, p.Name })
                    .ToListAsync(ct))
                .ToDictionary(entry => entry.Id, entry => entry.Name));

            return Results.Ok(new
            {
                byPlugin = SummarisePlugins(rows, registry),
                byBot = SummariseNames(rows, row => row.BotName is { Length: > 0 } bot ? bot : AuditLog.UnknownPlugin),
            });
        });

        return routes;
    }

    /// <summary>One <c>tool.call</c> row, projected so the summary does not materialise whole entities.</summary>
    private sealed record ToolCallRow(DateTimeOffset CreatedAt, string? BotName, string Outcome, string Detail);

    /// <summary>
    /// The registry as the usage summary sees it: the current id to name map, and the case-insensitive name to id
    /// map used to give pre-#808 rows (which recorded only the name) the same group as the id-keyed ones. Plugin
    /// names are unique case-insensitively (<c>PluginsEndpoints.ValidatePluginRequestAsync</c>), so the second map
    /// is deterministic. A delete followed by a re-create under the same name is the documented exception: the two
    /// plugins share a name, so the old rows join the new plugin's group.
    /// </summary>
    private sealed class PluginRegistry(IReadOnlyDictionary<Guid, string> byId)
    {
        public IReadOnlyDictionary<Guid, string> ById { get; } = byId;

        public Dictionary<string, Guid> IdByName { get; } =
            byId.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The grouping key of one <c>tool.call</c> row (#808): the plugin's id when the row carries one that is still
    /// registered, the id of the registered plugin that currently holds the recorded name otherwise, and the bare
    /// name when neither matches. Keying on the id is what keeps one usage series across a rename; resolving an
    /// unknown id or a name-only row through the registry is what keeps pre-#808 rows in that same series instead
    /// of splitting the plugin in two the day this ships.
    /// </summary>
    private static UsageKey PluginUsageKey(ToolCallRow row, PluginRegistry registry)
    {
        var (id, name) = PluginIdentity(row);
        if (id is { } pluginId && registry.ById.ContainsKey(pluginId))
        {
            return new UsageKey(pluginId, null);
        }

        if (!string.Equals(name, AuditLog.UnknownPlugin, StringComparison.Ordinal) &&
            registry.IdByName.TryGetValue(name, out var resolved))
        {
            return new UsageKey(resolved, null);
        }

        return new UsageKey(null, name);
    }

    /// <summary>Either a plugin id or, for rows that never carried one, the name the entry recorded.</summary>
    private sealed record UsageKey(Guid? PluginId, string? Name);

    private static List<PluginUsageRow> SummariseNames(
        List<ToolCallRow> rows,
        Func<ToolCallRow, string> nameOf) =>
        Ordered(rows.GroupBy(nameOf).Select(group => Count(group, group.Key)));

    /// <summary>Usage grouped by plugin identity (#808), reported under each plugin's current name.</summary>
    private static List<PluginUsageRow> SummarisePlugins(List<ToolCallRow> rows, PluginRegistry registry) =>
        Ordered(rows.GroupBy(row => PluginUsageKey(row, registry)).Select(group => Count(group, LabelOf(group, registry))));

    private static PluginUsageRow Count(IEnumerable<ToolCallRow> group, string name) => new(
        name,
        group.Count(),
        group.Count(row => row.Outcome.StartsWith("failed", StringComparison.OrdinalIgnoreCase)),
        group.Max(row => (DateTimeOffset?)row.CreatedAt));

    private static List<PluginUsageRow> Ordered(IEnumerable<PluginUsageRow> usage) => usage
        .OrderByDescending(entry => entry.Calls)
        .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
        .Select(entry => entry with { Name = SecretRedactor.Redact(entry.Name) })
        .ToList();

    /// <summary>
    /// The name a plugin group is reported under: the plugin's current name, so a renamed plugin's history reads as
    /// one series under the name the user sees today. A group whose plugin is gone falls back to the name its most
    /// recent entry recorded.
    /// </summary>
    private static string LabelOf(IGrouping<UsageKey, ToolCallRow> group, PluginRegistry registry) =>
        group.Key.PluginId is { } id && registry.ById.TryGetValue(id, out var current)
            ? current
            : group.Key.Name ?? group.OrderByDescending(row => row.CreatedAt).Select(PluginOf).First();

    /// <summary>One row of the #609 usage summary: a plugin or bot name with its call and failure counts.</summary>
    internal sealed record PluginUsageRow(string Name, int Calls, int Failures, DateTimeOffset? LastUsedAt);

    /// <summary>
    /// Reads the plugin id and name out of a <c>tool.call</c> detail. Entries written before #808 carry no
    /// <c>pluginId</c>, and an entry whose arguments exceeded <see cref="AuditLog.MaxDetailChars"/> is truncated
    /// mid-JSON, so a strict parse is tried first and the known prefix is scanned when it fails — the plugin name
    /// is written first (<c>AuditLog.ToolCallDetail</c>) precisely so it survives that truncation. A truncated
    /// entry therefore resolves by name only. Anything unreadable reports <see cref="AuditLog.UnknownPlugin"/>.
    /// </summary>
    private static (Guid? Id, string Name) PluginIdentity(ToolCallRow row)
    {
        var detail = row.Detail;
        if (string.IsNullOrEmpty(detail))
        {
            return (null, AuditLog.UnknownPlugin);
        }

        try
        {
            using var parsed = JsonDocument.Parse(detail);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, AuditLog.UnknownPlugin);
            }

            var name = root.TryGetProperty(AuditLog.PluginDetailKey, out var plugin) &&
                       plugin.ValueKind == JsonValueKind.String &&
                       plugin.GetString() is { Length: > 0 } pluginName
                ? pluginName
                : AuditLog.UnknownPlugin;

            Guid? id = root.TryGetProperty(AuditLog.PluginIdDetailKey, out var idElement) &&
                       idElement.ValueKind == JsonValueKind.String &&
                       Guid.TryParse(idElement.GetString(), out var parsedId) && parsedId != Guid.Empty
                ? parsedId
                : null;

            return (id, name);
        }
        catch (JsonException)
        {
            return (null, PrefixPlugin(detail) ?? AuditLog.UnknownPlugin);
        }
    }

    private static string PluginOf(ToolCallRow row) => PluginIdentity(row).Name;

    // Matches how AuditLog.ToolCallDetail serialises the first key, so a truncated detail is still attributed.
    private static readonly string PluginPrefix = "{\"" + AuditLog.PluginDetailKey + "\":\"";

    private static string? PrefixPlugin(string detail)
    {
        if (!detail.StartsWith(PluginPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = detail.IndexOf('"', PluginPrefix.Length);
        return end > PluginPrefix.Length ? detail[PluginPrefix.Length..end] : null;
    }

    private static bool TryParseInstant(string? value, out DateTimeOffset? instant)
    {
        instant = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return false;
        }

        instant = parsed.ToUniversalTime();
        return true;
    }

    private static readonly string[] ExportColumns =
        ["id", "createdAt", "action", "chatRoomId", "runId", "botName", "target", "outcome", "detail", "actor", "osUser", "clientIp", "deviceLabel"];

    // The list and the export both go through ToResponse, so they cannot diverge on what they mask.
    private static AuditEntryResponse ToResponse(AuditEntry a) => new(
        a.Id,
        a.CreatedAt,
        a.Action,
        a.ChatRoomId,
        a.RunId,
        RedactOrNull(a.BotName),
        Redact(a.Target),
        Redact(a.Outcome),
        Redact(a.Detail),
        RedactOrNull(a.Actor),
        RedactOrNull(a.OsUser),
        a.ClientIp,
        RedactOrNull(a.DeviceLabel));

    private static string[] ExportValues(AuditEntry entry)
    {
        var a = ToResponse(entry);
        return
        [
            a.Id.ToString(),
            a.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            a.Action,
            a.ChatRoomId?.ToString() ?? string.Empty,
            a.RunId?.ToString() ?? string.Empty,
            a.BotName ?? string.Empty,
            a.Target,
            a.Outcome,
            a.Detail,
            a.Actor ?? string.Empty,
            a.OsUser ?? string.Empty,
            a.ClientIp ?? string.Empty,
            a.DeviceLabel ?? string.Empty,
        ];
    }

    private static string? RedactOrNull(string? value) => string.IsNullOrEmpty(value) ? value : SecretRedactor.Redact(value);

    // Detail is redacted when written; redact again on the way out so an export never carries a secret.
    private static string Redact(string? value) => string.IsNullOrEmpty(value) ? string.Empty : SecretRedactor.Redact(value);

    private static async Task WriteCsvAsync(Stream body, IAsyncEnumerable<AuditEntry> rows, CancellationToken ct)
    {
        await using var writer = new StreamWriter(body, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n" };
        await writer.WriteLineAsync(string.Join(',', ExportColumns));
        await foreach (var row in rows.WithCancellation(ct))
        {
            await writer.WriteLineAsync(string.Join(',', ExportValues(row).Select(CsvCell)));
        }
    }

    /// <summary>RFC 4180 quoting, plus a leading quote on cells a spreadsheet would run as a formula.</summary>
    internal static string CsvCell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static async Task WriteJsonAsync(Stream body, IAsyncEnumerable<AuditEntry> rows, CancellationToken ct)
    {
        await using var writer = new Utf8JsonWriter(body, new JsonWriterOptions { Indented = false });
        writer.WriteStartArray();
        await foreach (var row in rows.WithCancellation(ct))
        {
            var values = ExportValues(row);
            writer.WriteStartObject();
            for (var i = 0; i < ExportColumns.Length; i++)
            {
                if (values[i].Length == 0 && ExportColumns[i] is "chatRoomId" or "runId" or "botName" or "actor" or "osUser" or "clientIp" or "deviceLabel")
                {
                    writer.WriteNull(ExportColumns[i]);
                }
                else
                {
                    writer.WriteString(ExportColumns[i], values[i]);
                }
            }

            writer.WriteEndObject();
            await writer.FlushAsync(ct);
        }

        writer.WriteEndArray();
    }

    public sealed record AuditEntryResponse(
        Guid Id,
        DateTimeOffset CreatedAt,
        string Action,
        Guid? ChatRoomId,
        Guid? RunId,
        string? BotName,
        string Target,
        string Outcome,
        string Detail,
        string? Actor,
        string? OsUser,
        string? ClientIp,
        string? DeviceLabel = null);
}
