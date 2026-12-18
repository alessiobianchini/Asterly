using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Tests;

/// <summary>
/// #609 acceptance criterion 1 end to end: the plugin name in a tool.call entry comes from the map the agent
/// factory builds, not from anything the orchestrator guesses, so a tool a plugin provides is attributed to it
/// and a built-in tool is attributed to "unknown".
/// </summary>
public partial class GroupChatOrchestratorTests
{
    [Fact]
    public async Task RunRoomTurnAsync_ToolCallAudit_NamesThePluginThatProvidedTheTool()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        db.PluginRegistryEntries.Add(new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "writer",
            Kind = CountingWriteToolProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        });
        room.PluginBindingsJson = """["writer"]""";
        await db.SaveChangesAsync();
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text("Done."));
        var orchestrator = CreateOrchestrator(db, client, pluginProviders: [new CountingWriteToolProvider()], configuration: ResilienceConfig());

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA create the issue"))
        {
        }

        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().ToListAsync(), a => a.Action == "tool.call");
        Assert.Equal(CountingWriteToolProvider.ToolName, entry.Target);
        Assert.Contains("""{"plugin":"writer"}""", entry.Detail);
    }
}
