using System.Diagnostics;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public class SqlReadOnlyPluginProviderTests
{
    private const string RunawayQuery =
        "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT count(*) FROM c";

    [Fact]
    public async Task RunawayQuery_ReturnsTimeoutErrorWithinTimeout()
    {
        var path = CreateDatabase();
        try
        {
            var tool = CreateTool(path, """{"timeoutSeconds":"1"}""");
            var sw = Stopwatch.StartNew();
            var result = await tool.InvokeAsync(Args(RunawayQuery), CancellationToken.None);

            Assert.Contains("exceeded", result?.ToString());
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task RunawayQuery_IsInterruptedWhenRunIsCancelled()
    {
        var path = CreateDatabase();
        try
        {
            var tool = CreateTool(path, """{"timeoutSeconds":"60"}""");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var sw = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await tool.InvokeAsync(Args(RunawayQuery), cts.Token));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task HugeResult_IsTruncated()
    {
        var path = CreateDatabase();
        try
        {
            var tool = CreateTool(path, "{}");
            var result = (await tool.InvokeAsync(Args("SELECT zeroblob(10000000) AS big"), CancellationToken.None))?.ToString();

            Assert.NotNull(result);
            Assert.True(result.Length < 100_000, $"length {result.Length}");
            Assert.Contains("truncated", result);
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static AIFunction CreateTool(string path, string configJson) =>
        (AIFunction)new SqlReadOnlyPluginProvider().CreateTools(
            new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "sql",
                Kind = SqlReadOnlyPluginProvider.PluginKind,
                EndpointOrCommand = $"Data Source={path}",
                IsEnabled = true,
                ConfigJson = configJson
            },
            new BotDefinition { Id = Guid.NewGuid(), Name = "Bot" })[0];

    private static AIFunctionArguments Args(string sql) =>
        new(new Dictionary<string, object?> { ["sql"] = sql });

    private static string CreateDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sqlro-{Guid.NewGuid():N}.db");
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE t(x INTEGER)";
        cmd.ExecuteNonQuery();
        return path;
    }

    private static void Cleanup(string path)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}
