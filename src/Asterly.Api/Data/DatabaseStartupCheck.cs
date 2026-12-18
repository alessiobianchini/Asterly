using Microsoft.Data.Sqlite;

namespace Asterly.Api.Data;

internal static class DatabaseStartupCheck
{
    // Primary SQLite result codes for SQLITE_CORRUPT and SQLITE_NOTADB.
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    public static async Task<string?> GetIntegrityFailureAsync(string connectionString, CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.GetFullPath(dataSource)))
        {
            return null;
        }

        builder.Mode = SqliteOpenMode.ReadOnly;
        try
        {
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check;";
            await using var reader = await command.ExecuteReaderAsync(ct);

            var foundResult = false;
            while (await reader.ReadAsync(ct))
            {
                foundResult = true;
                var result = reader.GetString(0);
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return result;
                }
            }

            return foundResult ? null : "PRAGMA quick_check returned no results.";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            return ex.Message;
        }
    }
}
