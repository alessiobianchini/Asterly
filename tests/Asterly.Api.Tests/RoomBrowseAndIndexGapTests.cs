using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Asterly.Api.Tests;

/// <summary>
/// #310: browse-folders and the room code index endpoints had no test at all, so a regression in the
/// file listing or in the index status contract would land green.
/// </summary>
public sealed class RoomBrowseAndIndexGapTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-310-{Guid.NewGuid():N}.db");
    private readonly string _treeRoot = Path.Combine(Path.GetTempPath(), $"mafbot-310-tree-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public RoomBrowseAndIndexGapTests()
    {
        Directory.CreateDirectory(Path.Combine(_treeRoot, "nested"));
        File.WriteAllText(Path.Combine(_treeRoot, "a-file.txt"), "not a folder");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
        try { Directory.Delete(_treeRoot, recursive: true); } catch (IOException) { }
    }

    private HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

    // Snapshot taken before the request: a drive that is mounted or ejected while the request is in
    // flight would otherwise make the listing count flap (#362 review, finding 1).
    private static string[] ReadyDriveRoots() => DriveInfo.GetDrives()
        .Where(d => d.IsReady)
        .Select(d => d.RootDirectory.FullName)
        .ToArray();

    private async Task<Guid> CreateRoomAsync(HttpClient client, string name)
    {
        var created = await client.PostAsJsonAsync("/api/rooms", new { name });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
    }

    // ---------------------------------------------------------- GET /api/rooms/browse-folders

    [Fact]
    public async Task BrowseFolders_NoPath_ListsReadyDriveRoots()
    {
        using var client = CreateClient();
        var expectedRoots = ReadyDriveRoots();

        var body = await (await client.GetAsync("/api/rooms/browse-folders")).Content
            .ReadFromJsonAsync<JsonElement>(JsonOptions);

        Assert.Equal(string.Empty, body.GetProperty("currentPath").GetString());
        Assert.False(body.GetProperty("parentPath").ValueKind is not JsonValueKind.Null);
        var drives = body.GetProperty("folders").EnumerateArray().ToList();
        Assert.Equal(expectedRoots.Length, drives.Count);
        foreach (var drive in drives)
        {
            Assert.Equal(drive.GetProperty("fullPath").GetString(), drive.GetProperty("name").GetString());
            Assert.Contains(drive.GetProperty("fullPath").GetString(), expectedRoots);
        }
    }

    [Fact]
    public async Task BrowseFolders_AnonymousRequest_IsRejectedBeforeAnyPathIsListed()
    {
        // browse-folders lists the whole filesystem, so it must never answer an unauthenticated caller.
        using var client = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/rooms/browse-folders")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.GetAsync($"/api/rooms/browse-folders?path={Uri.EscapeDataString(_treeRoot)}")).StatusCode);
    }

    [Fact]
    public async Task BrowseFolders_Folder_ListsOnlyDirectoriesSortedWithTheParent()
    {
        using var client = CreateClient();

        var response = await client.GetAsync($"/api/rooms/browse-folders?path={Uri.EscapeDataString(_treeRoot)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(Path.GetFullPath(_treeRoot), body.GetProperty("currentPath").GetString());
        Assert.Equal(Path.GetFullPath(_treeRoot)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar)[..^1].Aggregate((a, b) => a + Path.DirectorySeparatorChar + b),
            body.GetProperty("parentPath").GetString());

        var folders = body.GetProperty("folders").EnumerateArray().ToList();
        Assert.Single(folders);
        Assert.Equal("nested", folders[0].GetProperty("name").GetString());
        Assert.Equal(Path.Combine(_treeRoot, "nested"), folders[0].GetProperty("fullPath").GetString());
    }

    [Fact]
    public async Task BrowseFolders_MissingPath_ReturnsNotFound()
    {
        using var client = CreateClient();
        var missing = Path.Combine(_treeRoot, "does-not-exist");

        var response = await client.GetAsync($"/api/rooms/browse-folders?path={Uri.EscapeDataString(missing)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Directory not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BrowseFolders_FilePath_ReturnsNotFound()
    {
        using var client = CreateClient();
        var file = Path.Combine(_treeRoot, "a-file.txt");

        var response = await client.GetAsync($"/api/rooms/browse-folders?path={Uri.EscapeDataString(file)}");

        // Directory.Exists is false for a file, so the listing must not be served.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------- /api/rooms/{id}/index

    [Fact]
    public async Task GetIndex_UnknownRoom_ReturnsNotFound()
    {
        using var client = CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/rooms/{Guid.NewGuid()}/index")).StatusCode);
    }

    [Fact]
    public async Task GetIndex_RoomNeverIndexed_IsIdleWithNoFiles()
    {
        using var client = CreateClient();
        var roomId = await CreateRoomAsync(client, $"idx-{Guid.NewGuid():N}");

        var body = await (await client.GetAsync($"/api/rooms/{roomId}/index")).Content
            .ReadFromJsonAsync<JsonElement>(JsonOptions);

        Assert.Equal("Idle", body.GetProperty("state").GetString());
        Assert.Equal(0, body.GetProperty("indexedFileCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("errorMessage").ValueKind);
    }

    [Fact]
    public async Task PostIndex_RoomWithoutFolders_IsAnErrorNotEmptySuccess()
    {
        using var client = CreateClient();
        var roomId = await CreateRoomAsync(client, $"nofolders-{Guid.NewGuid():N}");

        var response = await client.PostAsync($"/api/rooms/{roomId}/index", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Error", body.GetProperty("state").GetString());
        Assert.Equal(0, body.GetProperty("indexedFileCount").GetInt32());
        Assert.Contains("No valid allowed folders", body.GetProperty("errorMessage").GetString());

        // The failure is what a later GET reports too, instead of silently looking un-indexed.
        var status = await (await client.GetAsync($"/api/rooms/{roomId}/index")).Content
            .ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Error", status.GetProperty("state").GetString());
    }
}
