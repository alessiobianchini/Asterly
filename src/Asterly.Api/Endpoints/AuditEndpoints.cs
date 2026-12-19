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

            return Results.Ok(new
            {
                byPlugin = Summarise(rows, row => PluginOf(row)),
                byBot = Summarise(rows, row => row.BotName is { Length: > 0 } bot ? bot : AuditLog.UnknownPlugin),
            });
        });

        return routes;
    }

    /// <summary>One <c>tool.call</c> row, projected so the summary does not materialise whole entities.</summary>
    private sealed record ToolCallRow(DateTimeOffset CreatedAt, string? BotName, string Outcome, string Detail);

    private static List<PluginUsageRow> Summarise(List<ToolCallRow> rows, Func<ToolCallRow, string> keyOf) =>
        rows.GroupBy(keyOf)
            .Select(group => new PluginUsageRow(
                group.Key,
                group.Count(),
                group.Count(row => row.Outcome.StartsWith("failed", StringComparison.OrdinalIgnoreCase)),
                group.Max(row => (DateTimeOffset?)row.CreatedAt)))
            .OrderByDescending(usage => usage.Calls)
            .ThenBy(usage => usage.Name, StringComparer.OrdinalIgnoreCase)
            .Select(usage => usage with { Name = SecretRedactor.Redact(usage.Name) })
            .ToList();

    /// <summary>One row of the #609 usage summary: a plugin or bot name with its call and failure counts.</summary>
    internal sealed record PluginUsageRow(string Name, int Calls, int Failures, DateTimeOffset? LastUsedAt);

    /// <summary>
    /// Reads the plugin out of a <c>tool.call</c> detail. Entries written before #609 have no such key, and an
    /// entry whose arguments exceeded <see cref="AuditLog.MaxDetailChars"/> is truncated mid-JSON, so a strict
    /// parse is tried first and the known prefix is scanned when it fails — the plugin is written first
    /// (<c>AuditLog.ToolCallDetail</c>) precisely so it survives that truncation. Anything unreadable groups
    /// as <c>unknown</c> rather than dropping the row.
    /// </summary>
    private static string PluginOf(ToolCallRow row)
    {
        var detail = row.Detail;
        if (string.IsNullOrEmpty(detail))
        {
            return AuditLog.UnknownPlugin;
        }

        try
        {
            using var parsed = JsonDocument.Parse(detail);
            return parsed.RootElement.ValueKind == JsonValueKind.Object &&
                   parsed.RootElement.TryGetProperty(AuditLog.PluginDetailKey, out var plugin) &&
                   plugin.ValueKind == JsonValueKind.String &&
                   plugin.GetString() is { Length: > 0 } name
                ? name
                : AuditLog.UnknownPlugin;
        }
        catch (JsonException)
        {
            return PrefixPlugin(detail) ?? AuditLog.UnknownPlugin;
        }
    }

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
        ["id", "createdAt", "action", "chatRoomId", "runId", "botName", "target", "outcome", "detail", "actor", "osUser", "clientIp"];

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
        a.ClientIp);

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
                if (values[i].Length == 0 && ExportColumns[i] is "chatRoomId" or "runId" or "botName" or "actor" or "osUser" or "clientIp")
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
        string? ClientIp);
}
