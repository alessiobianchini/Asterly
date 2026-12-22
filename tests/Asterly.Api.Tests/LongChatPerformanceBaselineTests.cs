using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 607: the performance baseline for many rooms and long chats. It seeds 200 rooms and 10,000 messages into a
/// temporary database, times the two calls the web app makes on startup (room list, room history) and prints the
/// numbers. The assertions are deliberately generous upper bounds: they exist so a regression that makes the API
/// pathological (N+1 queries, a lost index) fails CI, not to track milliseconds on machines with different CPUs.
/// The measured values are recorded in docs/performance.md together with the hardware line printed here.
/// Issue 911: the bounds below are wall-clock, and the CI runner has 2 logical CPUs, so the suite's
/// database-heavy fixtures must not overlap this class - see <see cref="PerfBaselineCollection"/>.
/// </summary>
[Collection(PerfBaselineCollection.Name)]
public sealed class LongChatPerformanceBaselineTests : IDisposable
{
    /// <summary>Rooms in the fleet; the room list endpoint has to carry all of them in one response.</summary>
    private const int RoomCount = 200;

    /// <summary>Ordinary history per room: 200 x 25 = 5,000 messages spread over the fleet.</summary>
    private const int MessagesPerRoom = 25;

    /// <summary>The busy pilot room, which brings the seeded total to 10,000 messages.</summary>
    private const int LongRoomMessages = 5_000;

    /// <summary>Page size of the web client's history calls (useRoomChat.ts MESSAGE_PAGE_SIZE).</summary>
    private const int ClientPageSize = 200;

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-perf-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _output;

    public LongChatPerformanceBaselineTests(ITestOutputHelper output)
    {
        _output = output;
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

    [Fact]
    public async Task ManyRoomsAndLongHistory_StayWithinTheSeededBaseline()
    {
        var machine = $"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical CPUs, " +
                      $".NET {Environment.Version}";
        _output.WriteLine($"[baseline] machine: {machine}");

        var seed = await TimeAsync("seed 200 rooms / 10,000 messages", SeedAsync);

        // The host seeds its own rooms (#general) before this test runs, so the expected room count is read from the
        // database rather than hardcoded: what the baseline asserts is that the list endpoint returns every room in
        // one bounded round trip, whatever the fleet on this machine happens to be.
        int seededRooms;
        using (var scope = _factory.Services.CreateAsyncScope())
        {
            seededRooms = await scope.ServiceProvider.GetRequiredService<AsterlyDbContext>().ChatRooms.CountAsync();
        }

        _output.WriteLine($"[baseline] rooms in database: {seededRooms}");

        using var client = _factory.CreateAuthenticatedClient();

        var roomList = await TimeAsync($"GET /api/rooms ({RoomCount} rooms + seeded ones)", async () =>
        {
            using var response = await client.GetAsync("/api/rooms");
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return json.RootElement.GetArrayLength();
        });

        var unpaged = await TimeAsync($"GET /api/rooms/{{id}}/messages (whole history, {LongRoomMessages} rows)", async () =>
        {
            using var response = await client.GetAsync($"/api/rooms/{LongRoomId}/messages");
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return json.RootElement.GetArrayLength();
        });

        // The first screen the web app shows for that room, and one further page the "load older" control asks for.
        var firstPage = await TimeAsync($"GET /api/rooms/{{id}}/messages?limit={ClientPageSize}", async () =>
        {
            using var response = await client.GetAsync($"/api/rooms/{LongRoomId}/messages?limit={ClientPageSize}");
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return json.RootElement.GetArrayLength();
        });

        var oldest = Start.AddMinutes(4_500).ToString("O");
        var olderPage = await TimeAsync($"GET /api/rooms/{{id}}/messages?limit={ClientPageSize}&before=...", async () =>
        {
            using var response = await client.GetAsync(
                $"/api/rooms/{LongRoomId}/messages?limit={ClientPageSize}&before={Uri.EscapeDataString(oldest)}");
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return json.RootElement.GetArrayLength();
        });

        _output.WriteLine($"[baseline] process working set now: {Environment.WorkingSet / 1024 / 1024:F0} MiB");
        _output.WriteLine($"[baseline] total seeding: {seed.TotalSeconds:F2} s");

        // Bounds with a wide margin over the measured numbers in docs/performance.md: an order of magnitude slower
        // than the baseline is a regression, a slightly slower machine is not.
        Assert.True(seed < TimeSpan.FromSeconds(120), $"Seeding took {seed.TotalSeconds:F1} s (bound 120 s).");
        Assert.Equal(seededRooms, roomList.Items);
        Assert.True(roomList.Elapsed < TimeSpan.FromSeconds(10),
            $"GET /api/rooms took {roomList.Elapsed.TotalMilliseconds:F0} ms for {roomList.Items} rooms (bound 10 s).");
        Assert.Equal(LongRoomMessages, unpaged.Items);
        Assert.True(unpaged.Elapsed < TimeSpan.FromSeconds(10),
            $"Whole-history read took {unpaged.Elapsed.TotalMilliseconds:F0} ms for {unpaged.Items} messages (bound 10 s).");
        Assert.Equal(ClientPageSize, firstPage.Items);
        Assert.True(firstPage.Elapsed < TimeSpan.FromSeconds(2),
            $"Paged history read took {firstPage.Elapsed.TotalMilliseconds:F0} ms (bound 2 s).");
        Assert.Equal(ClientPageSize, olderPage.Items);
        Assert.True(olderPage.Elapsed < TimeSpan.FromSeconds(2),
            $"Cursor-paged history read took {olderPage.Elapsed.TotalMilliseconds:F0} ms (bound 2 s).");
    }

    /// <summary>Id of the 5,000-message room, set by <see cref="SeedAsync"/>.</summary>
    private Guid LongRoomId { get; set; }

    private async Task SeedAsync()
    {
        // The factory creates the database through the host on the first request; ask for it once here so the
        // measured calls do not pay for migrations.
        using (var probe = _factory.CreateAuthenticatedClient())
        {
            await probe.GetStringAsync("/api/rooms");
        }

        LongRoomId = Guid.NewGuid();
        var rows = RoomCount * MessagesPerRoom + LongRoomMessages;
        const int chunk = 500;
        var message = new string('x', 120);

        // The fleet's room rows first: the messages below point at them.
        for (var offset = 0; offset < RoomCount + 1; offset += chunk)
        {
            using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            for (var i = offset; i < Math.Min(offset + chunk, RoomCount + 1); i++)
            {
                var isLongRoom = i == RoomCount;
                db.ChatRooms.Add(new ChatRoom
                {
                    Id = isLongRoom ? LongRoomId : FleetRoomId(i),
                    Name = isLongRoom ? "#perf-long" : $"#perf-{i:x4}",
                });
            }

            await db.SaveChangesAsync();
        }

        for (var offset = 0; offset < rows; offset += chunk)
        {
            using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var take = Math.Min(chunk, rows - offset);
            for (var i = 0; i < take; i++)
            {
                var n = offset + i;
                // The first RoomCount * MessagesPerRoom messages fill the fleet; the rest belong to the long room,
                // so its CreatedAt ordering matches a room that kept growing for weeks.
                var isLongRoom = n >= RoomCount * MessagesPerRoom;
                var index = isLongRoom ? n - RoomCount * MessagesPerRoom : n;
                db.ChatMessages.Add(new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    ChatRoomId = isLongRoom ? LongRoomId : FleetRoomId(index % RoomCount),
                    Role = index % 2 == 0 ? "user" : "assistant",
                    SenderName = index % 2 == 0 ? "User" : "Researcher",
                    Content = isLongRoom ? $"long room message {index} {message}" : $"room message {index}",
                    CreatedAt = isLongRoom ? Start.AddMinutes(index) : Start.AddMinutes(index % MessagesPerRoom),
                });
            }

            await db.SaveChangesAsync();
        }
    }

    private async Task<(T Items, TimeSpan Elapsed)> TimeAsync<T>(string label, Func<Task<T>> action)
    {
        var stopwatch = Stopwatch.StartNew();
        var items = await action();
        stopwatch.Stop();
        _output.WriteLine($"[baseline] {label}: {stopwatch.Elapsed.TotalMilliseconds:F0} ms, {items} items");
        return (items, stopwatch.Elapsed);
    }

    private async Task<TimeSpan> TimeAsync(string label, Func<Task> action)
    {
        var stopwatch = Stopwatch.StartNew();
        await action();
        stopwatch.Stop();
        _output.WriteLine($"[baseline] {label}: {stopwatch.Elapsed.TotalMilliseconds:F0} ms");
        return stopwatch.Elapsed;
    }

    /// <summary>Deterministic per-room ids, so the seeded fleet looks the same on every machine.</summary>
    private static Guid FleetRoomId(int index) => new($"00000000-0000-4000-8000-{index:x12}");
}
