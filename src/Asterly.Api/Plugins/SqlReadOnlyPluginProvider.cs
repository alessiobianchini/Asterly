using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in read-only SQLite query plugin enforcing strict SELECT-only queries and row limits.
/// </summary>
public sealed partial class SqlReadOnlyPluginProvider : IBotPluginProvider
{
    public const string PluginKind = "builtin:sql-readonly";
    private const int MaxResultChars = 32_000;

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|REPLACE|TRUNCATE|PRAGMA|ATTACH|DETACH|VACUUM|REINDEX|EXEC|EXECUTE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MutatingKeywordRegex();

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var connString = string.IsNullOrWhiteSpace(entry.EndpointOrCommand)
            ? config.GetValueOrDefault("connectionString", string.Empty)
            : entry.EndpointOrCommand.Trim();
        var maxRows = int.TryParse(config.GetValueOrDefault("maxRows", "50"), out var parsed) && parsed > 0
            ? Math.Min(parsed, 500)
            : 50;
        var timeoutSeconds = int.TryParse(config.GetValueOrDefault("timeoutSeconds", "10"), out var parsedTimeout) && parsedTimeout > 0
            ? Math.Min(parsedTimeout, 120)
            : 10;

        var queryTool = AIFunctionFactory.Create(
            async (string sql, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(connString))
                {
                    return "Error: SQL Read-Only plugin requires an explicit SQLite connectionString or database path.";
                }

                if (TargetsInternalDatabase(connString))
                {
                    return "Rejected query: Access to Asterly's internal database is forbidden.";
                }

                if (!IsReadOnlySelect(sql, out var reason))
                {
                    return $"Rejected query: {reason}";
                }

                await using var conn = new SqliteConnection(EnsureReadOnlyConnectionString(connString));
                await conn.OpenAsync(ct);

                // CommandTimeout only bounds lock retries and the token does not stop a running
                // statement, so a hard deadline (or the run's cancellation) interrupts the connection.
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                using var interrupt = timeoutCts.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = timeoutSeconds;

                var rows = new List<Dictionary<string, object?>>();
                var truncated = false;
                try
                {
                    var size = 0L;
                    await using var reader = await cmd.ExecuteReaderAsync(timeoutCts.Token);
                    while (rows.Count < maxRows && await reader.ReadAsync(timeoutCts.Token))
                    {
                        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < reader.FieldCount; i++)
                        {
                            var value = await reader.IsDBNullAsync(i, timeoutCts.Token) ? null : reader.GetValue(i);
                            size += value switch { string s => s.Length, byte[] b => b.Length * 4L / 3, _ => 16 };
                            row[reader.GetName(i)] = value;
                        }
                        rows.Add(row);
                        if (size > MaxResultChars)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is SqliteException or OperationCanceledException && timeoutCts.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    return $"Error: query exceeded the {timeoutSeconds} s timeout and was cancelled.";
                }

                var json = JsonSerializer.Serialize(new { rowCount = rows.Count, rows });
                return truncated || json.Length > MaxResultChars
                    ? json[..Math.Min(json.Length, MaxResultChars)] + $"... [truncated: result exceeded {MaxResultChars} characters]"
                    : json;
            },
            name: "sql_query_readonly",
            description: "Executes a read-only SELECT query against the configured SQLite database.");

        return [queryTool];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var connString = string.IsNullOrWhiteSpace(entry.EndpointOrCommand)
            ? config.GetValueOrDefault("connectionString", string.Empty)
            : entry.EndpointOrCommand.Trim();
        if (string.IsNullOrWhiteSpace(connString))
        {
            return new PluginTestResult(false, "SQLite connectionString or database path is required.");
        }

        if (TargetsInternalDatabase(connString))
        {
            return new PluginTestResult(false, "Access to Asterly's internal database is forbidden.");
        }

        try
        {
            await using var conn = new SqliteConnection(EnsureReadOnlyConnectionString(connString));
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            await cmd.ExecuteScalarAsync(ct);
            return new PluginTestResult(true, "SQLite read-only connection succeeded.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PluginTestResult(false, $"SQLite connection failed: {ex.Message}");
        }
    }

    public static bool IsReadOnlySelect(string? sql, out string reason)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            reason = "SQL cannot be empty.";
            return false;
        }

        var trimmed = sql.Trim().TrimEnd(';').Trim();
        if (trimmed.Contains(';'))
        {
            reason = "Multiple SQL statements are not allowed.";
            return false;
        }

        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Only SELECT or WITH queries are permitted.";
            return false;
        }

        if (MutatingKeywordRegex().IsMatch(trimmed))
        {
            reason = "Mutating or administrative SQL keywords are not allowed.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static bool TargetsInternalDatabase(string raw)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(raw);
            var dataSource = builder.DataSource?.Trim();
            if (string.IsNullOrWhiteSpace(dataSource))
            {
                return false;
            }

            var fileName = Path.GetFileName(dataSource);
            return string.Equals(fileName, "mafbot.db", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return raw.Contains("mafbot.db", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string EnsureReadOnlyConnectionString(string raw)
    {
        var builder = new SqliteConnectionStringBuilder(raw)
        {
            Mode = SqliteOpenMode.ReadOnly
        };
        return builder.ConnectionString;
    }
}
