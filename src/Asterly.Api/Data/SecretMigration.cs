using System.Data.Common;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Data;

/// <summary>
/// Encrypts legacy plaintext secrets in place at startup. Idempotent: values already carrying
/// <see cref="SecretProtector.Prefix"/> are left untouched. Before the first change it writes a
/// <c>VACUUM INTO</c> backup to a folder restricted to the current user.
/// </summary>
internal static class SecretMigration
{
    private static readonly (string Table, string Column, bool IsJson)[] SecretColumns =
    [
        ("LlmEndpoints", "ApiKey", false),
        ("Bots", "ApiKeyOverride", false),
        ("PluginRegistryEntries", "ConfigJson", true)
    ];

    public static async Task RunAsync(AsterlyDbContext db, SecretProtector protector, ILogger logger, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            var updates = new List<(string Table, string Column, object Id, string Value)>();
            var unreadable = 0;
            foreach (var (table, column, isJson) in SecretColumns)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT \"Id\", \"{column}\" FROM \"{table}\" WHERE \"{column}\" IS NOT NULL AND \"{column}\" <> '';";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var stored = reader.GetString(1);
                    var protectedValue = isJson ? protector.ProtectConfigJson(stored) : protector.Protect(stored)!;
                    if (!string.Equals(protectedValue, stored, StringComparison.Ordinal))
                    {
                        updates.Add((table, column, reader.GetValue(0), protectedValue));
                    }

                    var loaded = isJson ? protector.UnprotectConfigJson(protectedValue) : protector.Unprotect(protectedValue);
                    if (isJson ? SecretProtector.HasUnreadableSecret(loaded) : SecretProtector.IsUnreadable(loaded))
                    {
                        unreadable++;
                    }
                }
            }

            // Webhook URLs of notifier plugins and SQL connection strings are credentials too (issues 283, 383).
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT \"Id\", \"EndpointOrCommand\" FROM \"PluginRegistryEntries\" WHERE lower(trim(\"Kind\")) IN ('builtin:notifier', 'builtin:sql-readonly') AND \"EndpointOrCommand\" <> '';";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var stored = reader.GetString(1);
                    var protectedValue = protector.Protect(stored)!;
                    if (!string.Equals(protectedValue, stored, StringComparison.Ordinal))
                    {
                        updates.Add(("PluginRegistryEntries", "EndpointOrCommand", reader.GetValue(0), protectedValue));
                    }

                    if (SecretProtector.IsUnreadable(protector.Unprotect(protectedValue)))
                    {
                        unreadable++;
                    }
                }
            }

            if (unreadable > 0)
            {
                logger.LogWarning(
                    "{Count} stored secret(s) cannot be decrypted with the current keyring (database moved or keyring lost). " +
                    "They are kept unchanged and treated as missing: re-enter them, or restore the original keyring to read them again.",
                    unreadable);
            }

            if (updates.Count == 0)
            {
                return;
            }

            var backupPath = await BackupAsync(conn, ct);
            logger.LogWarning(
                "Encrypting {Count} plaintext secret value(s) at rest. Database backup taken before the migration: {BackupPath}. " +
                "The backup contains secrets in plaintext: store it securely or delete it.",
                updates.Count,
                backupPath ?? "(none: in-memory database)");

            await using var tx = await conn.BeginTransactionAsync(ct);
            foreach (var (table, column, id, value) in updates)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"UPDATE \"{table}\" SET \"{column}\" = $value WHERE \"Id\" = $id;";
                AddParameter(cmd, "$value", value);
                AddParameter(cmd, "$id", id);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            logger.LogInformation("Encrypted {Count} secret value(s) at rest.", updates.Count);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    private static Task<string?> BackupAsync(DbConnection conn, CancellationToken ct) =>
        DatabaseMaintenance.BackupAsync(conn, "pre-encryption", keep: int.MaxValue, ct);

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }
}

/// <summary>
/// Creates folders (keyring, backups) readable only by the current OS user.
/// </summary>
internal static class RestrictedDirectory
{
    public static void Ensure(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                CurrentUser(),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }
}
