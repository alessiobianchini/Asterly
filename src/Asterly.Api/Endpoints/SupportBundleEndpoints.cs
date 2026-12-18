using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// GET /api/system/support-bundle: one zip an operator can attach to a support request: version and environment,
/// the redacted doctor report, entity counts and the redacted tail of each log file. It never contains the
/// database, keys, chat messages or secrets.
/// </summary>
public static class SupportBundle
{
    /// <summary>Most of each log file that goes into the bundle (the tail is kept).</summary>
    internal const int MaxLogBytes = 200_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static void MapSupportBundleEndpoint(this WebApplication app) =>
        app.MapGet("/api/system/support-bundle", async (
            HttpContext http,
            AsterlyDbContext db,
            SecretProtector protector,
            IHttpClientFactory httpClientFactory,
            IEnumerable<IBotPluginProvider> providers,
            IConfiguration configuration,
            IDiskSpaceInfoProvider diskSpaceInfoProvider,
            CancellationToken ct) =>
        {
            var doctor = await SystemDoctor.RunAsync(
                db, protector, httpClientFactory, providers, configuration, ct, diskSpaceInfoProvider);
            var info = new
            {
                version = typeof(SupportBundle).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                generatedAt = DateTimeOffset.UtcNow,
                os = RuntimeInformation.OSDescription,
                runtime = RuntimeInformation.FrameworkDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                counts = new
                {
                    bots = await db.Bots.CountAsync(ct),
                    rooms = await db.ChatRooms.CountAsync(ct),
                    endpoints = await db.LlmEndpoints.CountAsync(ct),
                    plugins = await db.PluginRegistryEntries.CountAsync(ct),
                    auditEntries = await db.AuditEntries.CountAsync(ct),
                },
            };

            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddText(zip, "info.json", JsonSerializer.Serialize(info, Json));
                AddText(zip, "doctor.json", SecretRedactor.RedactJson(doctor, Json));
                foreach (var file in LogFiles(db, configuration))
                {
                    AddText(zip, $"logs/{Path.GetFileName(file)}", SecretRedactor.Redact(ReadTail(file)));
                }
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            return Results.File(buffer.ToArray(), "application/zip", $"asterly-support-{stamp}.zip");
        });

    private static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    internal static IEnumerable<string> LogFiles(AsterlyDbContext db, IConfiguration configuration)
    {
        var directory = configuration["Support:LogsDirectory"];
        if (string.IsNullOrWhiteSpace(directory))
        {
            var dataSource = db.Database.GetDbConnection().DataSource;
            if (string.IsNullOrWhiteSpace(dataSource) || dataSource.StartsWith(':') || Path.GetDirectoryName(Path.GetFullPath(dataSource)) is not { } dataDir)
            {
                return [];
            }

            directory = Path.Combine(dataDir, "logs");
        }

        if (!Directory.Exists(directory))
        {
            return [];
        }

        // "*.log" alone never matched the rotated "api.log.1" (RollingFileLoggerProvider), so the history from just
        // before a rotation was missing from the viewer and the bundle (#296).
        return Directory.EnumerateFiles(directory, "*.log")
            .Concat(Directory.EnumerateFiles(directory, "*.log.1"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    private static string ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxLogBytes)
        {
            stream.Seek(-MaxLogBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
