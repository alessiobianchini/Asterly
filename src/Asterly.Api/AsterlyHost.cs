using System.Data.Common;
using System.Text.Json.Serialization;
using Asterly.Api.Agents;
using Asterly.Api.Bridges;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;
using Asterly.Api.Network;
using Asterly.Api.Plugins;
using Asterly.Api.Security;
using Asterly.Api.Wiki;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Asterly.Api;

/// <summary>
/// Builds and configures the Asterly ASP.NET Core web application for both standalone API and embedded desktop hosting.
/// </summary>
public static class AsterlyHost
{
    private sealed record StartupConfigurationDiagnostics(
        string? SkippedUserSettingsPath,
        bool TurboModePinned,
        LockedSettings Locked);

    /// <summary>
    /// Convenience entry point for production callers. It forwards <c>machinePolicyRegistryValues: null</c>, which
    /// makes <see cref="MachinePolicy.ApplyRegistry"/> read the real HKLM\SOFTWARE\Policies\Asterly - correct for the
    /// product, never for a test. Tests use the overload below, which requires the values to be named; #906 and
    /// MachinePolicyTestIsolationTests enforce that, including a bare <c>null</c>.
    /// </summary>
    public static Task<WebApplication> BuildWebApplicationAsync(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null,
        CancellationToken cancellationToken = default)
        => BuildWebApplicationAsync(
            args, configureBuilder, cancellationToken, machinePolicyRegistryValues: null);

    internal static async Task<WebApplication> BuildWebApplicationAsync(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, MachinePolicy.RegistryValue>? machinePolicyRegistryValues)
    {
        var applicationStart = ApplicationStartInfo.CaptureFromCurrentProcess();
        var builder = WebApplication.CreateBuilder(args);
        configureBuilder?.Invoke(builder);

        builder.AddServiceDefaults();

        // #584: machine policy comes from the administrator-controlled HKLM key. It must stay before
        // AddUserConfigurationFile below, where the effective values are pinned against the user-writable file.
        var registryPolicy = MachinePolicy.ApplyRegistry(builder.Configuration, machinePolicyRegistryValues);

        var approvalOptions = ApprovalClassificationOptions.Read(builder.Configuration);
        var configuredConnection = builder.Configuration.GetConnectionString("DefaultConnection");
        var connectionString = string.IsNullOrWhiteSpace(configuredConnection)
            ? "Data Source=mafbot.db"
            : configuredConnection;

        EnsureSqliteDirectoryExists(connectionString);
        // Must stay the last configuration source added: the policy pin inside it is an override source, and one
        // added after it would win over the administrator policy it exists to protect (#698).
        var configurationDiagnostics = AddUserConfigurationFileWithMachinePolicy(
            builder.Configuration,
            connectionString,
            registryPolicy.McpCommandsSnapshot);
        var integrityFailure = await DatabaseStartupCheck.GetIntegrityFailureAsync(connectionString, cancellationToken);
        var recoveryMode = integrityFailure is not null;

        // Secrets at rest: Data Protection keyring next to the database, in a folder restricted to the
        // current user and, on Windows, with the keys themselves protected by DPAPI.
        var keysPath = ResolveKeysPath(builder.Configuration, connectionString);
        RestrictedDirectory.Ensure(keysPath);
        var dataProtection = builder.Services.AddDataProtection()
            .SetApplicationName("MAFBot")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }

        builder.Services.AddSingleton<SecretProtector>();
        builder.Services.AddHttpClient(nameof(TelegramChatBridgeProvider),
            client => client.Timeout = TimeSpan.FromSeconds(35))
            .RemoveAllLoggers();
        builder.Services.AddSingleton<TelegramChatBridgeProvider>();
        builder.Services.AddSingleton<IChatBridgeProvider>(sp =>
            sp.GetRequiredService<TelegramChatBridgeProvider>());
        builder.Services.AddSingleton<ChatBridgeConfigStore>();
        builder.Services.AddSingleton<IChatBridgeConfigStore>(sp =>
            sp.GetRequiredService<ChatBridgeConfigStore>());
        builder.Services.AddSingleton<ChatBridgeRoomReader>();
        builder.Services.AddSingleton<IChatBridgeRoomReader>(sp =>
            sp.GetRequiredService<ChatBridgeRoomReader>());
        builder.Services.AddSingleton<ChatBridgeRunManager>();
        builder.Services.AddSingleton<IChatBridgeAudit, ChatBridgeAudit>();
        builder.Services.AddSingleton<ChatBridgeMessageProcessor>();
        builder.Services.AddSingleton<ChatBridgeNotificationForwarder>();
        builder.AddAsterlyAccessControl(keysPath);

        builder.Services.AddProblemDetails();
        builder.Services.Configure<WikiOptions>(builder.Configuration.GetSection("Wiki"));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(applicationStart);
        builder.Services.AddSingleton<Asterly.Api.Endpoints.AppSettingsNotifier>();
        // #881: what the settings API reports as "managed" is the answer captured here, from the sources that hold
        // against the user file, so the screen can never advertise a lock that editing appsettings.user.json lifts.
        builder.Services.AddSingleton(configurationDiagnostics.Locked);
        builder.Services.AddSingleton<ReadinessProbeCache>();
        builder.Services.AddSingleton<IWikiService, WikiService>();
        builder.Services.AddSingleton<IEventLogWriter, WindowsEventLogWriter>();
        builder.Services.AddSingleton<IAuditSink, EventLogAuditSink>();
        builder.Services.AddSingleton<AuditForwarder>();
        builder.Services.AddScoped<AuditForwardingState>();
        builder.Services.AddScoped<AuditSaveInterceptor>();
        builder.Services.AddScoped<AuditTransactionInterceptor>();
        builder.Services.AddDbContext<AsterlyDbContext>((services, options) =>
            options.UseSqlite(connectionString)
                .AddInterceptors(new SqliteBusyTimeoutInterceptor(), SecretProtectionInterceptor.Instance,
                    new DeviceAttributionInterceptor(services.GetRequiredService<RequestCredentialAccessor>()),
                    services.GetRequiredService<AuditSaveInterceptor>(), services.GetRequiredService<AuditTransactionInterceptor>()));
        builder.Services.AddSingleton<IDiskSpaceInfoProvider, DriveInfoDiskSpaceProvider>();
        builder.Services.AddHttpClient(string.Empty)
            .ConfigurePrimaryHttpMessageHandler(() =>
                ConfigureNetworkHandler(new SocketsHttpHandler(), builder.Configuration));
        // Model discovery (#248): the default client follows redirects inside the handler, which lets a
        // configured BaseUrl point the API process at an internal address. Redirects are off here so the
        // vetted hop-walk in LlmEndpointsApi is the only thing that follows them.
        builder.Services.AddHttpClient(LlmEndpointsApi.DiscoveryHttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => ConfigureNetworkHandler(
                new SocketsHttpHandler { AllowAutoRedirect = false },
                builder.Configuration))
            // Issue 1004: every request this client sends is held to Llm:AllowedEndpointHosts, hop by hop.
            .ConfigureAdditionalHttpMessageHandlers((handlers, services) =>
                handlers.Add(new LlmEndpointPolicyHandler(services.GetRequiredService<IConfiguration>(), services.GetService<LlmEndpointDenialAuditor>())));
        // Built-in plugin providers (#256): same reason as model discovery - a configured endpoint must not be able
        // to aim the API process at an internal address through a redirect it chases inside its own handler. The
        // vetted hop-walk in SafeEndpointClient is the only thing that follows them.
        builder.Services.AddHttpClient(SafeEndpointClient.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => ConfigureNetworkHandler(
                new SocketsHttpHandler { AllowAutoRedirect = false },
                builder.Configuration));
        builder.Services.AddHttpClient(Observability.HealthProbeClientName, client =>
            {
                client.Timeout = Observability.HealthProbeTimeout;
            })
            .ConfigurePrimaryHttpMessageHandler(() => ConfigureNetworkHandler(
                new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = Observability.HealthProbeTimeout
                },
                builder.Configuration))
            .ConfigureAdditionalHttpMessageHandlers((handlers, services) =>
            {
                handlers.Clear();
                // Issue 1004: the readiness and doctor probes send the endpoint's API key, so they obey the allowlist.
                handlers.Add(new LlmEndpointPolicyHandler(services.GetRequiredService<IConfiguration>(), services.GetService<LlmEndpointDenialAuditor>()));
            });
        // LLM calls: no handler-level retries (the orchestrator retries only before the first token); the connect
        // timeout comes from Resilience:ConnectTimeoutSeconds, the 10-minute cap bounds a whole streamed answer.
        var llmConnectTimeout = ResilienceOptions.Read(builder.Configuration).ConnectTimeout;
        builder.Services.AddHttpClient(nameof(MultiProviderLlmClientFactory), client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
        })
            // #261: the inference requests are built by the provider SDKs, so unlike #248/#256 there is no application
            // call site that could walk their redirects, and SocketsHttpHandler exposes no per-hop callback on this
            // runtime (measured by reflection: no OnRedirect property). Redirects are off on the inner handler and
            // replayed by EndpointRedirectPolicy, which vets each hop and keeps the POST body the default replay drops.
            .ConfigurePrimaryHttpMessageHandler(() => ConfigureNetworkHandler(
                new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = llmConnectTimeout
                },
                builder.Configuration))
            // Added after handlers.Clear() on purpose: the Clear stays authoritative (no handler-level retries),
            // and the vetting handler is the only thing that survives it.
            .ConfigureAdditionalHttpMessageHandlers((handlers, services) =>
            {
                handlers.Clear();
                // #265: the vetting handler is the one thing that survives the Clear, and it gets the app logger so a
                // refused hop leaves a server-side trace instead of only an opaque SDK error in the chat.
                handlers.Add(new EndpointRedirectPolicy(services.GetRequiredService<ILoggerFactory>().CreateLogger<EndpointRedirectPolicy>()));
                // Inside the redirect handler, so a replayed hop is checked as well as the first request (issue 1004).
                handlers.Add(new LlmEndpointPolicyHandler(services.GetRequiredService<IConfiguration>(), services.GetService<LlmEndpointDenialAuditor>()));
            });
        builder.Services.AddSingleton<IBotPluginProvider, GitHubPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, AzureDevOpsPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, CliAgentPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, LocalTerminalPluginProvider>();
        builder.Services.AddSingleton<McpClientPool>();
        builder.Services.AddSingleton<IBotPluginProvider, McpPluginProvider>();
        builder.Services.AddSingleton<RoomCodeIndexService>();
        builder.Services.AddSingleton<IBotPluginProvider, WebSearchPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, JiraPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, SqlReadOnlyPluginProvider>();
        builder.Services.AddSingleton<IBotPluginProvider, NotifierPluginProvider>();
        builder.Services.AddSingleton<LlmEndpointDenialAuditor>();
        builder.Services.AddSingleton<ILlmClientFactory, MultiProviderLlmClientFactory>();
        builder.Services.AddSingleton(approvalOptions);
        builder.Services.AddSingleton<IRuntimeAgentFactory>(sp => new RuntimeAgentFactory(
            sp.GetRequiredService<ILlmClientFactory>(),
            sp.GetService<IEnumerable<IBotPluginProvider>>(),
            sp.GetService<ApprovalClassificationOptions>(),
            sp.GetService<RoomCodeIndexService>(),
            sp.GetService<IServiceScopeFactory>(),
            sp.GetRequiredService<IConfiguration>()["Skills:GlobalFolder"],
            sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<InMemoryRunRegistry>();
        builder.Services.AddSingleton<LiveTurnTracker>();
        builder.Services.AddSingleton<RuntimeMetricsSnapshot>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RuntimeMetricsSnapshot>());
        builder.Services.AddSingleton<RequestTraceBuffer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RequestTraceBuffer>());
        builder.Services.AddSingleton<SpeakerSelector>();
        builder.Services.AddSingleton<ITier3Supervisor, LlmTier3Supervisor>();
        builder.Services.AddSingleton<AsterlyMetrics>();
        if (!recoveryMode)
        {
            builder.Services.AddHostedService<ChatBridgeService>();
            builder.Services.AddHostedService<AuditRetentionService>();
            builder.Services.AddHostedService<ScheduledBackupService>();
            builder.Services.AddHostedService<ChatRetentionService>();
        }
        builder.Services.AddSingleton(_ => new LlmOutageRegistry(enabled: LlmOutageRecoveryOptions.Read(builder.Configuration).Enabled));
        if (!recoveryMode)
        {
            builder.Services.AddHostedService<LlmOutageRecoveryService>();
            builder.Services.AddHostedService<RoomAutomationService>();
        }
        builder.Services.AddSingleton<RunNotificationFeed>();
        builder.Services.AddScoped<IGroupChatOrchestrator, GroupChatOrchestrator>();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

        // Issue 892: the Development branch used to trust *any* absolute loopback origin together with
        // AllowCredentials(), so a page served by any other local process could credentialed-read the
        // unauthenticated endpoints (including the locked-key names). Nothing needs that escape: the web app
        // is proxied by Vite (src/asterly-web/vite.config.ts) and calls the API same-origin, so the configured
        // list is the whole policy in every environment.
        var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        // A configured list of only blanks (the section exists, so nothing falls back above) would throw from
        // WithOrigins and stop startup; treat it as the documented default instead.
        var allowedOrigins = configuredOrigins.Where(origin => !string.IsNullOrWhiteSpace(origin)).ToArray();
        if (allowedOrigins.Length == 0)
        {
            allowedOrigins = ["http://localhost:5173"];
        }

        builder.Services.AddCors(options =>
        {
            options.AddPolicy("ViteDev", policy =>
                policy.WithOrigins(allowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials()
                    .WithExposedHeaders(Observability.CorrelationHeader));
        });

        var app = builder.Build();

        if (registryPolicy.Result is MachinePolicy.RegistryStatus.RejectedUnknownSettings)
        {
            app.Logger.LogError(
                "The machine policy registry key names unsupported settings: {UnknownSettings}. Its supported settings fail closed.",
                string.Join(", ", registryPolicy.UnknownSettings ?? []));
        }
        else if (registryPolicy.Result is MachinePolicy.RegistryStatus.Malformed)
        {
            app.Logger.LogError(
                "The machine policy registry key has unsupported values for: {InvalidSettings}. Its supported settings fail closed.",
                string.Join(", ", registryPolicy.InvalidSettings ?? []));
        }
        else if (registryPolicy.Result is MachinePolicy.RegistryStatus.Unreadable)
        {
            app.Logger.LogError(
                "The machine policy registry key could not be read. Its supported settings fail closed.");
        }

        if (configurationDiagnostics.SkippedUserSettingsPath is not null)
        {
            app.Logger.LogWarning(
                "Skipped user configuration file {UserSettingsPath}; startup continues with the remaining configuration sources.",
                configurationDiagnostics.SkippedUserSettingsPath);
        }

        app.Logger.LogInformation(
            "TurboMode policy resolved to {TurboModeVerdict}; administrator pin {TurboModePinState}.",
            TurboModePolicy.IsAllowed(builder.Configuration) ? "allowed" : "forbidden",
            configurationDiagnostics.TurboModePinned ? "applied" : "not applied");

        // #829 finding 1 from @Critic: a floor that is mentioned but unreadable still restricts (to CriticalOnly),
        // and the substitution has to be visible in the log rather than silent, because the administrator who wrote
        // the key asked for something else.
        if (!ApprovalPolicyFloor.TryResolve(builder.Configuration, out var appliedApprovalFloor))
        {
            app.Logger.LogWarning(
                "The approval floor {ApprovalFloorKey} could not be read as a policy; the applied floor is {AppliedApprovalFloor}.",
                ApprovalPolicyFloor.MinimumPolicyKey,
                appliedApprovalFloor);
        }

        // Plugin providers reach SafeEndpointClient statically, so its refusals are traced through this logger (#281).
        SafeEndpointClient.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(SafeEndpointClient));

        var runRegistry = app.Services.GetRequiredService<InMemoryRunRegistry>();
        app.Lifetime.ApplicationStopping.Register(() => runRegistry.CancelAllRuns());

        app.UseAsterlyCorrelationId();
        // Network guards run on the socket peer, before forwarded headers can rewrite it.
        app.UseAsterlyNetworkGuards();
        app.UseAsterlyForwardedHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        string? newestBackupPath = null;
        if (recoveryMode)
        {
            try
            {
                newestBackupPath = DatabaseMaintenance.FindNewestBackupPath(
                    new SqliteConnectionStringBuilder(connectionString).DataSource);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogWarning(ex, "Unable to enumerate database recovery backups.");
            }

            app.Logger.LogError(
                "SQLite integrity check failed ({IntegrityFailure}); Asterly is starting in database recovery mode. " +
                "Newest backup: {BackupPath}.",
                integrityFailure,
                newestBackupPath ?? "(none found)");
        }

        if (!recoveryMode)
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            await db.Database.EnsureCreatedAsync(cancellationToken);
            await EnsureColumnExistsAsync(db, "Bots", "SkillProfile",
                "ALTER TABLE \"Bots\" ADD COLUMN \"SkillProfile\" TEXT NOT NULL DEFAULT 'auto';", cancellationToken);
            await EnsureColumnExistsAsync(db, "Bots", "DefaultSkillsEnabled",
                "ALTER TABLE \"Bots\" ADD COLUMN \"DefaultSkillsEnabled\" INTEGER NOT NULL DEFAULT 1;", cancellationToken);
            // ExecuteSqlRawAsync interprets braces as composite-format placeholders.
            await EnsureColumnExistsAsync(db, "Bots", "SkillOverridesJson",
                "ALTER TABLE \"Bots\" ADD COLUMN \"SkillOverridesJson\" TEXT NOT NULL DEFAULT '{{}}';", cancellationToken);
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
                "AllowedFoldersJson",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"AllowedFoldersJson\" TEXT NOT NULL DEFAULT '[]';",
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
                "TurboModeEnabled",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"TurboModeEnabled\" INTEGER NOT NULL DEFAULT 0;",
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
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "MentionOnly",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"MentionOnly\" INTEGER NOT NULL DEFAULT 0;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "LlmEndpoints",
                "MaxTokensPerRun",
                "ALTER TABLE \"LlmEndpoints\" ADD COLUMN \"MaxTokensPerRun\" INTEGER NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "MaxTokensPerRun",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"MaxTokensPerRun\" INTEGER NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "Rules",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"Rules\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "IsArchived",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"IsArchived\" INTEGER NOT NULL DEFAULT 0;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "ProjectContext",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"ProjectContext\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "ChatRooms",
                "ModelIdOverride",
                "ALTER TABLE \"ChatRooms\" ADD COLUMN \"ModelIdOverride\" TEXT NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "RoomBots",
                "ModelIdOverride",
                "ALTER TABLE \"RoomBots\" ADD COLUMN \"ModelIdOverride\" TEXT NULL;",
                cancellationToken);
            // EnsureCreated never adds tables to an existing database; mirror the EF model idempotently.
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "AuditEntries" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AuditEntries" PRIMARY KEY,
                    "CreatedAt" INTEGER NOT NULL,
                    "Action" TEXT NOT NULL,
                    "ChatRoomId" TEXT NULL,
                    "BotName" TEXT NULL,
                    "Target" TEXT NOT NULL,
                    "Outcome" TEXT NOT NULL,
                    "Detail" TEXT NOT NULL,
                    "Actor" TEXT NULL,
                    "OsUser" TEXT NULL,
                    "ClientIp" TEXT NULL,
                    "RunId" TEXT NULL);
                CREATE INDEX IF NOT EXISTS "IX_AuditEntries_CreatedAt" ON "AuditEntries" ("CreatedAt");
                """,
                cancellationToken);
            // Audit tables created before RunId existed: add the column (old entries stay null), then its index.
            await EnsureColumnExistsAsync(
                db,
                "AuditEntries",
                "RunId",
                "ALTER TABLE \"AuditEntries\" ADD COLUMN \"RunId\" TEXT NULL;",
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS \"IX_AuditEntries_RunId\" ON \"AuditEntries\" (\"RunId\");",
                cancellationToken);
            // Issue 1007: device attribution (nullable, old rows stay null) and the per-device token table.
            await EnsureColumnExistsAsync(
                db,
                "AuditEntries",
                "DeviceLabel",
                "ALTER TABLE \"AuditEntries\" ADD COLUMN \"DeviceLabel\" TEXT NULL;",
                cancellationToken);
            await EnsureColumnExistsAsync(
                db,
                "PendingApprovals",
                "ResolvedByDevice",
                "ALTER TABLE \"PendingApprovals\" ADD COLUMN \"ResolvedByDevice\" TEXT NULL;",
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "AccessTokens" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AccessTokens" PRIMARY KEY,
                    "Label" TEXT NOT NULL,
                    "TokenHash" TEXT NOT NULL,
                    "CreatedAt" INTEGER NOT NULL,
                    "LastUsedAt" INTEGER NULL,
                    "ExpiresAt" INTEGER NULL,
                    "RevokedAt" INTEGER NULL);
                """,
                cancellationToken);
            await RoomMemoryIndex.EnsureSchemaAsync(db, cancellationToken);
            if (!connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;",
                    cancellationToken);
            }
            // AppSettings table for global runtime flags (keep-awake).
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "AppSettings" (
                    "Key" TEXT NOT NULL CONSTRAINT "PK_AppSettings" PRIMARY KEY,
                    "Value" TEXT NOT NULL,
                    "UpdatedAt" INTEGER NOT NULL);
                """,
                cancellationToken);
            await SecretMigration.RunAsync(
                db,
                scope.ServiceProvider.GetRequiredService<SecretProtector>(),
                app.Logger,
                cancellationToken);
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
            // Device tokens (issue 1007): read once; a failure leaves them refused and never blocks the owner token.
            await app.Services.GetRequiredService<DeviceTokenStore>().LoadAsync(cancellationToken);
        }

        app.Logger.LogInformation(
            "API access token file: {TokenPath}. Open Asterly from the tray icon, or sign in at /auth/login with that token.",
            app.Services.GetRequiredService<AccessGate>().TokenPath);

        app.UseCors("ViteDev");

        var webRoot = app.Environment.WebRootPath;
        var hasStaticSpa = !string.IsNullOrWhiteSpace(webRoot) && File.Exists(Path.Combine(webRoot, "index.html"));
        if (hasStaticSpa && !recoveryMode)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
        }

        app.UseRouting();
        app.UseRateLimiter();
        app.UseAsterlyAuthentication();

        app.MapDefaultEndpoints();
        app.MapAuthEndpoints();

        if (recoveryMode)
        {
            var recoveryDetail = integrityFailure is null
                ? "The database failed its SQLite integrity check."
                : $"SQLite quick_check found an integrity problem: {integrityFailure}";
            var recoveryInstructions = newestBackupPath is null
                ? $"{recoveryDetail} No database backup was found. Check docs/troubleshooting.md for recovery steps."
                : $"{recoveryDetail} The newest backup is at: {newestBackupPath}. Asterly has not restored it. " +
                  "Stop Asterly and follow the database-corrupt steps in docs/troubleshooting.md.";

            app.MapGet("/api/health", () => Results.Problem(
                title: "Database recovery required",
                detail: "Asterly is running in read-only recovery mode. Open /api/system/recovery for instructions.",
                statusCode: StatusCodes.Status503ServiceUnavailable));
            app.MapGet("/api/system/recovery", () => Results.Problem(
                title: "Database recovery required",
                detail: recoveryInstructions,
                statusCode: StatusCodes.Status503ServiceUnavailable));
            app.MapGet("/", () => Results.Content(
                """
                <!doctype html>
                <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
                <title>Database recovery required - Asterly</title></head>
                <body><main><h1>Database recovery required</h1>
                <p>Asterly could not verify its database and has not changed or restored it.</p>
                <p><a href="/auth/login?returnUrl=%2Fapi%2Fsystem%2Frecovery">
                Sign in to view recovery instructions and the newest backup</a>.</p>
                </main></body></html>
                """,
                "text/html; charset=utf-8"));
            app.MapFallback("/api/{**path}", () => Results.Problem(
                title: "Database recovery required",
                detail: "Asterly is running in read-only recovery mode. Open /api/system/recovery for instructions.",
                statusCode: StatusCodes.Status503ServiceUnavailable));
            app.MapFallback(() => Results.Content(
                "<!doctype html><html lang=\"en\"><title>Database recovery required</title>" +
                "<p>Asterly is in recovery mode. Open <a href=\"/api/system/recovery\">recovery instructions</a>.</p>",
                "text/html; charset=utf-8"));
            return app;
        }

        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        app.MapReadinessEndpoint();
        app.MapSystemDoctorEndpoints();
        app.MapSystemAboutEndpoint();
        app.MapAccessTokenRotationEndpoint();
        app.MapAccessTokenEndpoints();
        app.MapSupportBundleEndpoint();
        app.MapObservabilityEndpoints();
        app.MapBotsEndpoints();
        app.MapSkillsEndpoints();
        app.MapLlmEndpoints();
        app.MapRoomsEndpoints();
        app.MapPluginsEndpoints();
        app.MapSettingsTransferEndpoints();
        app.MapAppSettingsApi();
        app.MapChatBridgeEndpoints();
        app.MapChatAguiEndpoints();
        app.MapAuditEndpoints();
        app.MapSystemBackupEndpoint();
        app.MapWikiEndpoints();

        // Unknown API routes must answer 404 JSON instead of falling through to the SPA's index.html.
        app.MapFallback("/api/{**path}", () => Results.NotFound(new { error = "Not found." }));

        if (hasStaticSpa)
        {
            app.MapFallbackToFile("index.html");
        }

        return app;
    }

    private static async Task EnsureColumnExistsAsync(
        AsterlyDbContext db,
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

    /// <summary>
    /// "DataProtection:KeysPath" when set, otherwise a "&lt;database file&gt;.keys" folder next to the database.
    /// </summary>
    private static string ResolveKeysPath(IConfiguration configuration, string connectionString)
    {
        var configured = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        try
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (!string.IsNullOrWhiteSpace(dataSource) && !dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(dataSource) + ".keys";
            }
        }
        catch (ArgumentException)
        {
            // Fall back below; EF Core reports invalid connection strings at startup.
        }

        return Path.Combine(AppContext.BaseDirectory, "mafbot.keys");
    }

    /// <summary>
    /// Optional "appsettings.user.json" next to the database: settings that survive reinstalls and upgrades, which
    /// replace the "appsettings.json" in the install folder. It is read last, so it overrides the other sources,
    /// except that <see cref="TurboModePolicy.AllowedKey"/> keeps whatever the sources added before it said (#680).
    /// </summary>
    private static StartupConfigurationDiagnostics AddUserConfigurationFile(
        ConfigurationManager configuration,
        string connectionString) =>
        AddUserConfigurationFileWithMachinePolicy(configuration, connectionString, machineMcpCommandsSnapshot: null);

    private static StartupConfigurationDiagnostics AddUserConfigurationFileWithMachinePolicy(
        ConfigurationManager configuration,
        string connectionString,
        string? machineMcpCommandsSnapshot)
    {
        var skippedUserSettingsPath = (string?)null;
        try
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return new StartupConfigurationDiagnostics(null, false, LockedSettings.Capture(configuration));
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            if (string.IsNullOrWhiteSpace(dir))
            {
                return new StartupConfigurationDiagnostics(null, false, LockedSettings.Capture(configuration));
            }

            // This file sits next to the database where the local user can write it, and it is read last, so it must
            // not be able to lift an administrator's TurboMode:Allowed (#680, #691). What is pinned is the answer the
            // earlier sources gave - "appsettings.json", the environment, the command line - resolved through
            // TurboModePolicy.IsAllowed itself, so a policy that is mentioned without a readable value fails closed
            // here exactly as it does everywhere else. Pinning the resolved answer also keeps a child path out of the
            // value, which is all a raw read of the section could have produced.
            var adminForbidsTurboMode = !TurboModePolicy.IsAllowed(configuration);
            // Same rule for the approval floor (#829 AC3): what is pinned is the answer the earlier sources gave,
            // resolved through ApprovalPolicyFloor itself so a mentioned-but-unreadable key fails closed here
            // exactly as it does everywhere else.
            var adminApprovalFloor = ApprovalPolicyFloor.Resolve(configuration);
            var adminMcpCommands = machineMcpCommandsSnapshot ?? McpCommandPolicy.Capture(configuration);
            // #942: the escape hatch for the new URL rule is pinned exactly like the allowlist it relaxes. A live read
            // of the opt-out key would let whoever can write appsettings.user.json undo an administrator's egress
            // restriction, so what holds is the answer these sources gave at this moment - "false" included, because
            // an administrator who never mentioned it still decided that private endpoints stay refused.
            var adminAllowsPrivateUrlEndpoints = McpCommandPolicy.CapturePrivateUrlOptOut(configuration);
            // Issue 1004: the LLM endpoint host allowlist is pinned the same way. The machine policy's own snapshot
            // wins when it wrote one; otherwise what the earlier sources say now ("null" when they say nothing).
            var adminLlmHosts = configuration[LlmEndpointPolicy.SnapshotKey] ?? LlmEndpointPolicy.Capture(configuration);
            // The machine policy's own internal answers (update switch, remote access, audit forwarding), put back
            // after the user file below.
            var machinePins = MachinePolicy.CapturePins(configuration);
            // #881: captured from these same sources at this same moment - before the user file is layered in - and
            // through the same policies that decide the pins below, so the contract the UI renders can never disagree
            // with what enforcement actually holds against the user.
            var locked = LockedSettings.Capture(configuration);
            try
            {
                var userSettingsPath = Path.Combine(dir, "appsettings.user.json");
                configuration.AddJsonFile(userSettingsPath, optional: true, reloadOnChange: false);
                if (Directory.Exists(userSettingsPath))
                {
                    skippedUserSettingsPath = userSettingsPath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException
                or IOException or UnauthorizedAccessException)
            {
                skippedUserSettingsPath = Path.Combine(dir, "appsettings.user.json");
            }

            if (adminApprovalFloor != ApprovalPolicyFloor.NoFloor)
            {
                // Restrict-only, like the Turbo pin below: a floor of None needs no pin, and writing one would put a
                // policy key in the source that no administrator set. The raw name round-trips through
                // ApprovalPolicyFloor's own parser, so the pin and the reader cannot disagree.
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [ApprovalPolicyFloor.MinimumPolicyKey] = adminApprovalFloor.ToString(),
                });
            }
            if (adminForbidsTurboMode)
            {
                // Only ever in the restrictive direction. Pinning "true" would write a policy key no administrator
                // set - the state #584 AC3 promises a never-mentioned install never enters - and a user file that
                // forbids itself needs no pin to be obeyed.
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [TurboModePolicy.AllowedKey] = "false",
                });
            }
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [McpCommandPolicy.SnapshotKey] = adminMcpCommands,
                [McpCommandPolicy.PrivateUrlOptOutSnapshotKey] = adminAllowsPrivateUrlEndpoints,
                [LlmEndpointPolicy.SnapshotKey] = adminLlmHosts,
            });
            if (machinePins.Count > 0)
            {
                configuration.AddInMemoryCollection(machinePins);
            }
            return new StartupConfigurationDiagnostics(skippedUserSettingsPath, adminForbidsTurboMode, locked);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException)
        {
            // An invalid connection string is reported by EF Core at startup.
            return new StartupConfigurationDiagnostics(skippedUserSettingsPath, false, LockedSettings.None);
        }
    }

    private static SocketsHttpHandler ConfigureNetworkHandler(
        SocketsHttpHandler handler,
        IConfiguration configuration)
    {
        NetworkProxyConfiguration.Configure(handler, configuration);
        return handler;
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

    /// <summary>
    /// Every connection EF Core opens gets the same two settings. <c>secure_delete</c> is per connection and must be
    /// in place before any delete (#598), which is why it lives here rather than in a startup script: a connection
    /// string cannot express it, and a connection opened later would miss it.
    /// </summary>
    private sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
    {
        private const string Pragma = "PRAGMA busy_timeout=5000; PRAGMA secure_delete=ON;";

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = Pragma;
            cmd.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = Pragma;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
