using System.Data.Common;
using System.Text.Json.Serialization;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using MAFBot.Api.Endpoints;
using MAFBot.Api.Orchestration;
using MAFBot.Api.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MAFBot.Api;

/// <summary>
/// Builds and configures the MAFBot ASP.NET Core web application for both standalone API and embedded desktop hosting.
/// </summary>
public static class MafBotHost
{
    public static async Task<WebApplication> BuildWebApplicationAsync(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null,
        CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateBuilder(args);
        configureBuilder?.Invoke(builder);

        builder.AddServiceDefaults();

        var configuredConnection = builder.Configuration.GetConnectionString("DefaultConnection");
        var connectionString = string.IsNullOrWhiteSpace(configuredConnection)
            ? "Data Source=mafbot.db"
            : configuredConnection;

        EnsureSqliteDirectoryExists(connectionString);

        builder.Services.AddProblemDetails();
        builder.Services.AddDbContext<MafBotDbContext>(options =>
            options.UseSqlite(connectionString)
                .AddInterceptors(new SqliteBusyTimeoutInterceptor()));
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient(nameof(MultiProviderLlmClientFactory), client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
        }).ConfigureAdditionalHttpMessageHandlers((handlers, _) => handlers.Clear());
        builder.Services.AddSingleton<IBotPluginProvider, GitHubPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, AzureDevOpsPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, CliAgentPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, LocalTerminalPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, McpPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, WebSearchPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, JiraPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, SqlReadOnlyPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, NotifierPluginProvider>();
        builder.Services.AddSingleton<ILlmClientFactory, MultiProviderLlmClientFactory>();
        builder.Services.AddSingleton<IRuntimeAgentFactory, RuntimeAgentFactory>();
        builder.Services.AddSingleton<InMemoryRunRegistry>();
        builder.Services.AddSingleton<SpeakerSelector>();
        builder.Services.AddScoped<IGroupChatOrchestrator, GroupChatOrchestrator>();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? ["http://localhost:5173"];
        var isDev = builder.Environment.IsDevelopment();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("ViteDev", policy =>
                policy.SetIsOriginAllowed(origin =>
                    allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase) ||
                    (isDev && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback))
                    .AllowAnyHeader()
                    .AllowAnyMethod());
        });

        var app = builder.Build();

        var runRegistry = app.Services.GetRequiredService<InMemoryRunRegistry>();
        app.Lifetime.ApplicationStopping.Register(() => runRegistry.CancelAllRuns());

        app.UseExceptionHandler();
        app.UseStatusCodePages();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();
            await db.Database.EnsureCreatedAsync(cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatMessages",
                "ToolCallsJson",
                "ALTER TABLE \"ChatMessages\" ADD COLUMN \"ToolCallsJson\" TEXT NOT NULL DEFAULT '[]';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "LlmEndpoints",
                "Provider",
                "ALTER TABLE \"LlmEndpoints\" ADD COLUMN \"Provider\" TEXT NOT NULL DEFAULT 'OpenAiCompatible';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "LlmEndpoints",
                "ApiVersion",
                "ALTER TABLE \"LlmEndpoints\" ADD COLUMN \"ApiVersion\" TEXT NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "PluginBindingsJson",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"PluginBindingsJson\" TEXT NOT NULL DEFAULT '[]';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "IsDirect",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"IsDirect\" INTEGER NOT NULL DEFAULT 0;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "DirectBotId",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"DirectBotId\" TEXT NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "MemorySummary",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"MemorySummary\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "CompactedThroughCreatedAt",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"CompactedThroughCreatedAt\" INTEGER NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "MemoryUpdatedAt",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"MemoryUpdatedAt\" INTEGER NULL;",
                cancellationToken);
            if (!connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;",
                    cancellationToken);
            }
            var orphanedApprovals = await db.PendingApprovals
                .Where(a => a.Status == "Pending")
                .ToListAsync(cancellationToken);
            if (orphanedApprovals.Count > 0)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var approval in orphanedApprovals)
                {
                    approval.Status = "Cancelled";
                    approval.Comment = "Cancelled on server restart.";
                    approval.ResolvedAt = now;
                }
                await db.SaveChangesAsync(cancellationToken);
            }
            await DbSeeder.SeedAsync(db, cancellationToken);
        }

        app.UseCors("ViteDev");

        var webRoot = app.Environment.WebRootPath;
        var hasStaticSpa = !string.IsNullOrWhiteSpace(webRoot) && File.Exists(Path.Combine(webRoot, "index.html"));
        if (hasStaticSpa)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
        }

        app.MapDefaultEndpoints();

        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/api/health/ready", async (MafBotDbContext db, CancellationToken ct) =>
        {
            var canConnect = await db.Database.CanConnectAsync(ct);
            return canConnect
                ? Results.Ok(new { status = "ready", database = "connected" })
                : Results.Json(new { status = "unready", database = "disconnected" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        });
        app.MapBotsEndpoints();
        app.MapLlmEndpoints();
        app.MapRoomsEndpoints();
        app.MapPluginsEndpoints();
        app.MapSettingsTransferEndpoints();
        app.MapChatAguiEndpoints();

        if (hasStaticSpa)
        {
            app.MapFallbackToFile("index.html");
        }

        return app;
    }

    private static async Task EnsureColumnExistsAsync(
        MafBotDbContext db,
        string tableName,
        string columnName,
        string alterSql,
        CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info('{tableName}');";
            var hasColumn = false;
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                    {
                        hasColumn = true;
                        break;
                    }
                }
            }

            if (!hasColumn)
            {
                await db.Database.ExecuteSqlRawAsync(alterSql, ct);
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    private static void EnsureSqliteDirectoryExists(string connectionString)
    {
        if (connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var sb = new SqliteConnectionStringBuilder(connectionString);
            if (!string.IsNullOrWhiteSpace(sb.DataSource))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(sb.DataSource));
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
        }
        catch
        {
            // Let EF Core surface invalid connection strings during startup.
        }
    }

    private sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=5000;";
            cmd.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=5000;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
