using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MAFBot.Api.Tests;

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
