using System.Net;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class AuditListRedactionTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-audit-list-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public AuditListRedactionTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private async Task SeedAsync(params AuditEntry[] entries)
    {
        using var client = _factory.CreateAuthenticatedClient(); // boots the host and the schema
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.AuditEntries.RemoveRange(db.AuditEntries);
        db.AuditEntries.AddRange(entries);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task List_MasksSecretsInEveryTextFieldLikeTheExport()
    {
        const string bearer = "sk-listleak1234567890abcdefghij";
        const string header = "listleak-header-value-98765";
        const string other = "listleak-target-secret-4242";
        await SeedAsync(
            new AuditEntry
            {
                Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Action = "tool.call",
                Target = $"password={other}", Outcome = $"token={other}", Actor = $"api_key={other}", OsUser = $"secret={other}",
                BotName = $"password={other}",
                Detail = $"Authorization: Bearer {bearer}; x-api-key: {header}",
            });
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/audit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(bearer, body);
        Assert.DoesNotContain(header, body);
        Assert.DoesNotContain(other, body);
    }

    public async ValueTask DisposeAsync()
    {
        _factory.Dispose();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }

        await Task.CompletedTask;
    }
}
