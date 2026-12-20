using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

public class SystemDoctorTests
{
    private const string SecretUrl = "https://user:sk-supersecret@llm.internal.example:8443/v1?key=abc";

    [Fact]
    public async Task Doctor_HealthySetup_ReportsOkChecksForEachArea()
    {
        // HEAD on base URL returns 200, GET /models returns 200 (credentials valid)
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", SecretUrl, isDefault: true, "sk-test-key"));
            db.PluginRegistryEntries.Add(Plugin("good-plugin", StubPluginProvider.OkKind));
        });

        var report = await fixture.GetDoctorAsync();

        Assert.Equal("ok", report.GetProperty("status").GetString());
        var checks = Checks(report);
        Assert.Equal("ok", Single(checks, "database").Status);
        Assert.Equal("ok", Single(checks, "keyring").Status);
        Assert.Equal("ok", Assert.Single(checks, c => c.Category == "llm").Status);
        Assert.Equal("ok", Assert.Single(checks, c => c.Category == "plugin").Status);
    }

    [Theory]
    [InlineData(499, "warn")]
    [InlineData(500, "ok")]
    public async Task Doctor_ReportsDiskSpaceAgainstConfiguredThreshold(long availableBytes, string expectedStatus)
    {
        await using var fixture = new DoctorFixture(
            new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK },
            availableDiskSpaceBytes: availableBytes,
            thresholdBytes: 500);
        await fixture.SeedAsync(_ => { });

        var report = await fixture.GetDoctorAsync();

        var storage = Single(Checks(report), "storage");
        Assert.Equal(expectedStatus, storage.Status);
        Assert.Contains("500", storage.Message);
        Assert.Contains(availableBytes.ToString(), storage.Message);
    }

    [Fact]
    public async Task Doctor_UnreachableEndpointAndFailingPlugin_AreErrorsWithoutLeakingUrlsOrSecrets()
    {
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK }, throwOnSend: true);
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", SecretUrl, isDefault: true, "sk-test-key"));
            db.PluginRegistryEntries.Add(Plugin("bad-plugin", StubPluginProvider.FailKind));
        });

        var raw = await fixture.GetDoctorRawAsync();
        var report = JsonDocument.Parse(raw).RootElement;

        Assert.Equal("error", report.GetProperty("status").GetString());
        var checks = Checks(report);
        var llm = Assert.Single(checks, c => c.Category == "llm");
        Assert.Equal("error", llm.Status);
        Assert.Contains("primary", llm.Message);
        var plugin = Assert.Single(checks, c => c.Category == "plugin");
        Assert.Equal("error", plugin.Status);
        Assert.Contains("bad-plugin", plugin.Message);
        Assert.DoesNotContain("llm.internal.example", raw);
        Assert.DoesNotContain("sk-supersecret", raw);
        Assert.DoesNotContain("plugin-secret-host", raw);
        Assert.DoesNotContain("key=", raw);
        Assert.DoesNotContain("sk-plugin", raw);
    }

    [Fact]
    public async Task Doctor_NoEndpointConfigured_Warns()
    {
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });

        var report = await fixture.GetDoctorAsync();

        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("warn", llm.Status);
        Assert.Equal("warn", report.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Doctor_DisabledPluginsAreNotChecked()
    {
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "http://localhost:9/v1", isDefault: true));
            var plugin = Plugin("off", StubPluginProvider.FailKind);
            plugin.IsEnabled = false;
            db.PluginRegistryEntries.Add(plugin);
        });

        var report = await fixture.GetDoctorAsync();

        Assert.DoesNotContain(Checks(report), c => c.Category == "plugin");
    }

    [Fact]
    public async Task Doctor_DirtyRoomWorkspace_Warns()
    {
        if (!GitAvailable())
        {
            return;
        }

        var folder = Directory.CreateTempSubdirectory("mafbot-doctor-").FullName;
        try
        {
            RunGit(folder, "init", "-q");
            await File.WriteAllTextAsync(Path.Combine(folder, "new.txt"), "x");
            await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });
            await fixture.SeedAsync(db =>
            {
                db.LlmEndpoints.Add(Endpoint("primary", "http://localhost:9/v1", isDefault: true));
                db.ChatRooms.Add(new ChatRoom
                {
                    Id = Guid.NewGuid(),
                    Name = "workspace-room",
                    AllowedFoldersJson = JsonSerializer.Serialize(new[] { folder })
                });
            });

            var report = await fixture.GetDoctorAsync();

            var workspace = Assert.Single(Checks(report), c => c.Category == "workspace");
            Assert.Equal("warn", workspace.Status);
            Assert.Contains("workspace-room", workspace.Message);
            Assert.Contains("1 uncommitted", workspace.Message);
        }
        finally
        {
            DeleteDirectory(folder);
        }
    }

    [Theory]
    [InlineData(0, "", "ok")]
    [InlineData(0, " M src/a.cs\n?? b.txt\n", "warn")]
    [InlineData(0, "UU src/a.cs\n M b.cs\n", "error")]
    [InlineData(0, "AA src/a.cs\n", "error")]
    [InlineData(128, "fatal: not a git repository", null)]
    public void ClassifyGitStatus_MapsPorcelainOutput(int exitCode, string output, string? expected)
    {
        var result = SystemDoctor.ClassifyGitStatus(exitCode, output);

        Assert.Equal(expected, result?.Status);
    }

    [Fact]
    public async Task Doctor_RequiresAuthentication()
    {
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });

        var response = await fixture.CreateAnonymousClient().GetAsync("/api/system/doctor");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_CredentialsValid_ReportsOk()
    {
        // HEAD on base URL returns 200, GET /models returns 200 (credentials valid)
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("ok", llm.Status);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_CredentialsRejected_401_ReturnsErrorWithHint()
    {
        // HEAD on base URL returns 200, GET /models returns 401 (credentials rejected)
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK,
            ["/v1/models"] = HttpStatusCode.Unauthorized
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("error", llm.Status);
        Assert.Contains("API key", llm.Message);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_CredentialsRejected_403_ReturnsErrorWithHint()
    {
        // HEAD on base URL returns 200, GET /models returns 403 (credentials rejected)
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK,
            ["/v1/models"] = HttpStatusCode.Forbidden
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("error", llm.Status);
        Assert.Contains("API key", llm.Message);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_ServerError_5xx_ReturnsError()
    {
        // HEAD on base URL returns 200, GET /models returns 500 (server error)
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK,
            ["/v1/models"] = HttpStatusCode.InternalServerError
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("error", llm.Status);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_KeylessEndpoint200_StaysOk()
    {
        // Keyless local endpoints (Ollama, LM Studio) are valid: GET /models without Authorization header returns 200 -> ok
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("local", "http://localhost:11434/v1", isDefault: true));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("ok", llm.Status);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_ModelsNotImplemented_404_ReportsOk()
    {
        // Providers without /models (HTTP 404) are still up: the server answered, so the endpoint is reachable.
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK,
            ["/v1/models"] = HttpStatusCode.NotFound
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("ok", llm.Status);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_ModelsNotImplemented_405_ReportsOk()
    {
        // Providers that reject the /models route (HTTP 405) are still up: the server answered, so the endpoint is reachable.
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode>
        {
            ["*"] = HttpStatusCode.OK,
            ["/v1/models"] = HttpStatusCode.MethodNotAllowed
        });
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("ok", llm.Status);
    }

    [Fact]
    public async Task Doctor_LlmEndpoint_NetworkFailure_ReturnsError()
    {
        // Both HEAD and GET /models fail with network error
        await using var fixture = new DoctorFixture(new Dictionary<string, HttpStatusCode> { ["*"] = HttpStatusCode.OK }, throwOnSend: true);
        await fixture.SeedAsync(db =>
        {
            db.LlmEndpoints.Add(Endpoint("primary", "https://api.example.com/v1", isDefault: true, "sk-test-key"));
        });

        var report = await fixture.GetDoctorAsync();
        var llm = Assert.Single(Checks(report), c => c.Category == "llm");
        Assert.Equal("error", llm.Status);
    }

    private static List<CheckDto> Checks(JsonElement report) =>
        report.GetProperty("checks").Deserialize<List<CheckDto>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static CheckDto Single(List<CheckDto> checks, string id) => Assert.Single(checks, c => c.Id == id);

    private static LlmEndpoint Endpoint(string name, string baseUrl, bool isDefault, string? apiKey = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        BaseUrl = baseUrl,
        ModelId = "m",
        ApiKey = apiKey ?? string.Empty,
        IsDefault = isDefault
    };

    private static PluginRegistryEntry Plugin(string name, string kind) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Kind = kind,
        EndpointOrCommand = "https://plugin-secret-host.example/api",
        IsEnabled = true
    };

    private static bool GitAvailable()
    {
        try
        {
            RunGit(Path.GetTempPath(), "--version");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RunGit(string workingDirectory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        process.WaitForExit();
    }

    private static void DeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    private sealed record CheckDto(string Id, string Category, string Name, string Status, string Message);

    private sealed class FixedDiskSpaceInfoProvider(long availableBytes) : IDiskSpaceInfoProvider
    {
        public long? GetAvailableFreeSpace(string path) => availableBytes;
    }

    private sealed class DoctorFixture : IAsyncDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-doctor-test-{Guid.NewGuid():N}.db");
        private readonly WebApplicationFactory<Program> factory;

        public DoctorFixture(HttpStatusCode status = HttpStatusCode.OK, bool throwOnSend = false)
            : this(new Dictionary<string, HttpStatusCode> { ["*"] = status }, throwOnSend)
        {
        }

        public DoctorFixture(
            Dictionary<string, HttpStatusCode> statusByPath,
            bool throwOnSend = false,
            long availableDiskSpaceBytes = long.MaxValue,
            long? thresholdBytes = null)
        {
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
                if (thresholdBytes is { } threshold)
                {
                    builder.UseSetting("SystemDoctor:LowDiskSpaceThresholdBytes", threshold.ToString(CultureInfo.InvariantCulture));
                }

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBotPluginProvider>();
                    services.AddSingleton<IBotPluginProvider>(new StubPluginProvider(StubPluginProvider.OkKind));
                    services.AddSingleton<IBotPluginProvider>(new StubPluginProvider(StubPluginProvider.FailKind));
                    services.RemoveAll<IDiskSpaceInfoProvider>();
                    services.AddSingleton<IDiskSpaceInfoProvider>(new FixedDiskSpaceInfoProvider(availableDiskSpaceBytes));
                    services.AddHttpClient(Observability.HealthProbeClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(statusByPath, throwOnSend));
                });
            });
        }

        public async Task SeedAsync(Action<AsterlyDbContext> seed)
        {
            seeded = true;
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.LlmEndpoints.RemoveRange(await db.LlmEndpoints.ToListAsync());
            db.PluginRegistryEntries.RemoveRange(await db.PluginRegistryEntries.ToListAsync());
            await db.SaveChangesAsync();
            seed(db);
            await db.SaveChangesAsync();
        }

        public async Task<string> GetDoctorRawAsync()
        {
            using var client = factory.CreateAuthenticatedClient();
            var response = await client.GetAsync("/api/system/doctor");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        public async Task<JsonElement> GetDoctorAsync()
        {
            if (!seeded)
            {
                await SeedAsync(_ => { });
            }

            return JsonDocument.Parse(await GetDoctorRawAsync()).RootElement;
        }

        private bool seeded;

        public HttpClient CreateAnonymousClient() => factory.CreateClient();

        public async ValueTask DisposeAsync()
        {
            await factory.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }

        private sealed class StubHandler(Dictionary<string, HttpStatusCode> statusByPath, bool throwOnSend) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (throwOnSend)
                {
                    throw new HttpRequestException($"No connection could be made to {request.RequestUri}");
                }

                var path = request.RequestUri?.AbsolutePath ?? "/";
                var method = request.Method.Method;

                // Prefer most specific match: exact "METHOD path" > exact path > wildcard "*"
                if (statusByPath.TryGetValue($"{method} {path}", out var methodPathStatus))
                {
                    return Task.FromResult(new HttpResponseMessage(methodPathStatus));
                }
                if (statusByPath.TryGetValue(path, out var pathStatus))
                {
                    return Task.FromResult(new HttpResponseMessage(pathStatus));
                }
                if (statusByPath.TryGetValue("*", out var wildcardStatus))
                {
                    return Task.FromResult(new HttpResponseMessage(wildcardStatus));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        }
    }

    private sealed class StubPluginProvider(string kind) : IBotPluginProvider
    {
        public const string OkKind = "test:ok";
        public const string FailKind = "test:fail";

        public string Kind => kind;

        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) => [];

        public Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            Task.FromResult(entry.Kind == OkKind
                ? new PluginTestResult(true, "Connected.")
                : new PluginTestResult(false, $"Failed to reach {entry.EndpointOrCommand} with token sk-plugin"));
    }
}
