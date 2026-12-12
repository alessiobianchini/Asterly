using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>#305: the room history can be read one bounded page at a time, newest page first.</summary>
public sealed class RoomMessagePagingTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-paging-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    public RoomMessagePagingTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    public void Dispose()
    {
        _factory.Dispose();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private async Task<Guid> SeedRoomAsync(int count)
    {
        using var client = _factory.CreateAuthenticatedClient();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = new ChatRoom { Id = Guid.NewGuid(), Name = "paging" };
        db.ChatRooms.Add(room);
        for (var i = 0; i < count; i++)
        {
            db.ChatMessages.Add(new ChatMessage { Id = Guid.NewGuid(), ChatRoomId = room.Id, Role = "user", SenderName = "u", Content = $"m{i}", CreatedAt = Start.AddMinutes(i) });
        }

        await db.SaveChangesAsync();
        return room.Id;
    }

    private async Task<string[]> ContentsAsync(Guid roomId, string query)
    {
        using var client = _factory.CreateAuthenticatedClient();
        var json = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}/messages{query}");
        return json.EnumerateArray().Select(e => e.GetProperty("content").GetString()!).ToArray();
    }

    [Fact]
    public async Task WithoutALimit_ReturnsTheWholeHistoryOldestFirst()
    {
        var id = await SeedRoomAsync(5);
        Assert.Equal(["m0", "m1", "m2", "m3", "m4"], await ContentsAsync(id, ""));
    }

    [Fact]
    public async Task Limit_ReturnsTheNewestMessagesOldestFirst()
    {
        var id = await SeedRoomAsync(5);
        Assert.Equal(["m3", "m4"], await ContentsAsync(id, "?limit=2"));
    }

    [Fact]
    public async Task Before_ReturnsTheMessagesOlderThanTheCursor()
    {
        var id = await SeedRoomAsync(5);
        var cursor = Uri.EscapeDataString(Start.AddMinutes(3).ToString("O"));
        Assert.Equal(["m1", "m2"], await ContentsAsync(id, $"?limit=2&before={cursor}"));
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=-1")]
    [InlineData("?before=not-a-date")]
    public async Task InvalidPagingParameters_AreRejected(string query)
    {
        var id = await SeedRoomAsync(1);
        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync($"/api/rooms/{id}/messages{query}");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task LimitIsCappedAtOneThousand()
    {
        var id = await SeedRoomAsync(3);
        Assert.Equal(3, (await ContentsAsync(id, "?limit=100000")).Length);
    }
}
