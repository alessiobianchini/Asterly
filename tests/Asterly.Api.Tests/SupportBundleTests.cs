using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Asterly.Api.Tests;

public class SupportBundleTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-support-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public SupportBundleTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}");
            builder.UseSetting("Support:LogsDirectory", Path.Combine(_root, "logs"));
        });
    }

    private async Task<ZipArchive> DownloadAsync()
    {
        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/system/support-bundle");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("asterly-support-", response.Content.Headers.ContentDisposition?.ToString());
        return new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    // Uses the real POST /api/endpoints path so the value goes through the same encryption and
    // registration flow as a user-created endpoint; no production seams needed.
    private async Task AddEndpointNamedAsync(string name)
    {
        using var client = _factory.CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name,
            provider = "OpenAiCompatible",
            baseUrl = "http://localhost:8000/v1",
            apiKey = "probe-key-not-a-secret",
            modelId = "m"
        });

        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Bundle_ContainsEnvironmentAndDoctorReport()
    {
        using var zip = await DownloadAsync();

        using var info = JsonDocument.Parse(Read(zip, "info.json"));
        Assert.False(string.IsNullOrWhiteSpace(info.RootElement.GetProperty("version").GetString()));
        Assert.True(info.RootElement.TryGetProperty("os", out _));
        using var doctor = JsonDocument.Parse(Read(zip, "doctor.json"));
        Assert.True(doctor.RootElement.GetProperty("checks").GetArrayLength() > 0);
    }

    // An endpoint name is free text that SystemDoctor interpolates verbatim into the report
    // (SystemDoctorEndpoints.cs:117,126), so it is the realistic path for a secret-shaped value
    // to reach doctor.json. Logs are redacted (SupportBundleEndpoints.cs:59), the report must be too.
    [Fact]
    public async Task Bundle_RedactsSecretShapedValuesInTheDoctorReport()
    {
        await AddEndpointNamedAsync("sk-DoctorProbeSecret1234567");

        using var zip = await DownloadAsync();

        var doctor = Read(zip, "doctor.json");
        Assert.Contains("\"checks\"", doctor);
        Assert.DoesNotContain("DoctorProbeSecret1234567", doctor);
    }

    [Fact]
    public async Task Bundle_DoctorReportStaysValidJsonAfterRedaction()
    {
        await AddEndpointNamedAsync("sk-DoctorProbeSecret1234567");

        using var zip = await DownloadAsync();

        using var doctor = JsonDocument.Parse(Read(zip, "doctor.json"));
        var names = doctor.RootElement.GetProperty("checks").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString())
            .ToList();

        Assert.Contains(names, n => n is not null && n.Contains("sk-***"));
    }

    [Fact]
    public async Task Bundle_IncludesRedactedLogTails()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_root, "logs", "api.log"),
            "[Warning] request failed Bearer sk-abcdef1234567890abcdef1234567890\n[Warning] second line\n");

        using var zip = await DownloadAsync();

        var log = Read(zip, "logs/api.log");
        Assert.Contains("second line", log);
        Assert.DoesNotContain("abcdef1234567890", log);
    }

    [Fact]
    public async Task Bundle_IncludesTheRotatedLogRedacted()
    {
        // Issue 296: "*.log" never matched api.log.1, so a bundle taken right after a rotation missed the history.
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "api.log.1"), "[Warning] before rotation Bearer sk-abcdef1234567890abcdef1234567890\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "api.log"), "[Warning] after rotation\n");

        using var zip = await DownloadAsync();

        var rotated = Read(zip, "logs/api.log.1");
        Assert.Contains("before rotation", rotated);
        Assert.DoesNotContain("abcdef1234567890", rotated);
        Assert.Contains("after rotation", Read(zip, "logs/api.log"));
    }

    [Fact]
    public async Task Bundle_KeepsOnlyTheTailOfLargeLogs()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "api.log"), new string('a', 600_000) + "\nTHE-END\n");

        using var zip = await DownloadAsync();

        var log = Read(zip, "logs/api.log");
        Assert.True(log.Length < 300_000);
        Assert.Contains("THE-END", log);
    }

    [Fact]
    public async Task Bundle_WithoutLogsFolder_StillSucceeds()
    {
        Directory.Delete(Path.Combine(_root, "logs"));

        using var zip = await DownloadAsync();

        Assert.NotNull(zip.GetEntry("info.json"));
        Assert.Null(zip.GetEntry("logs/api.log"));
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }
}
