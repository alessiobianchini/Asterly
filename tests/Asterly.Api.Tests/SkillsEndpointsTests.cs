using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public sealed class SkillsEndpointsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "asterly-skills-api-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void WriteSkill(string baseDir, string name, string? description)
    {
        var dir = Path.Combine(_root, baseDir, name);
        Directory.CreateDirectory(dir);
        var frontmatter = description is null ? $"name: {name}" : $"name: {name}\ndescription: {description}";
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\n{frontmatter}\n---\nBODY\n");
    }

    [Fact]
    public async Task GetSkills_ListsGlobalAndRoomSkillsWithSourceAndTheInvalidOnesWithAReason()
    {
        WriteSkill("global", "pdf-tools", "Work with PDFs.");
        WriteSkill("global", "broken", description: null);
        WriteSkill("ws/.claude/skills", "review", "Review code.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "dev-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { Path.Combine(_root, "ws") })
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");

        Assert.Equal(Path.Combine(_root, "global"), body.GetProperty("globalFolder").GetString());
        var skills = body.GetProperty("skills").EnumerateArray().ToList();
        var pdf = Assert.Single(skills, s => s.GetProperty("name").GetString() == "pdf-tools");
        Assert.Equal("global", pdf.GetProperty("source").GetString());
        Assert.Equal("Work with PDFs.", pdf.GetProperty("description").GetString());
        Assert.EndsWith("pdf-tools", pdf.GetProperty("path").GetString());
        var review = Assert.Single(skills, s => s.GetProperty("name").GetString() == "review");
        Assert.Equal("room", review.GetProperty("source").GetString());
        Assert.Equal("dev-room", review.GetProperty("room").GetString());
        Assert.DoesNotContain("BODY", body.GetRawText());
        var invalid = Assert.Single(body.GetProperty("invalid").EnumerateArray());
        Assert.Contains("description", invalid.GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetSkills_MarksTheGlobalSkillInactiveWhenARoomSkillHasTheSameName()
    {
        WriteSkill("global", "review", "Review code globally.");
        WriteSkill("ws/.claude/skills", "review", "Review code in this room.");
        WriteSkill("global", "pdf-tools", "Work with PDFs.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "dev-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { Path.Combine(_root, "ws") })
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");
        var skills = body.GetProperty("skills").EnumerateArray().ToList();

        // Same name in the global folder and in a room: the room one is what the bots see, like the runtime scan.
        var room = Assert.Single(skills, s => s.GetProperty("room").GetString() == "dev-room");
        Assert.True(room.GetProperty("active").GetBoolean());
        var overridden = Assert.Single(skills, s => s.GetProperty("source").GetString() == "global"
            && s.GetProperty("name").GetString() == "review");
        Assert.False(overridden.GetProperty("active").GetBoolean());
        var untouched = Assert.Single(skills, s => s.GetProperty("name").GetString() == "pdf-tools");
        Assert.True(untouched.GetProperty("active").GetBoolean());
        Assert.Equal(["dev-room"], overridden.GetProperty("overriddenInRooms").EnumerateArray().Select(e => e.GetString()));
    }

    // The "Overridden" badge must answer a per-room question: RuntimeAgentFactory.cs:130 scans the global folder with
    // ONE room's folders, so another room's skill never hides this room's copy.
    [Fact]
    public async Task GetSkills_KeepsSameNamedRoomSkillsActiveInEachRoomTheyBelongTo()
    {
        WriteSkill("global", "pdf-tools", "Work with PDFs.");
        WriteSkill("wsA/.claude/skills", "review", "Review code in alpha.");
        WriteSkill("wsB/.claude/skills", "review", "Review code in bravo.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "alpha-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { Path.Combine(_root, "wsA") })
            });
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "bravo-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { Path.Combine(_root, "wsB") })
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");
        var skills = body.GetProperty("skills").EnumerateArray().ToList();

        var alpha = Assert.Single(skills, s => s.GetProperty("room").GetString() == "alpha-room");
        Assert.True(alpha.GetProperty("active").GetBoolean(), "alpha-room's own review skill is listed as overridden");
        var bravo = Assert.Single(skills, s => s.GetProperty("room").GetString() == "bravo-room");
        Assert.True(bravo.GetProperty("active").GetBoolean(), "bravo-room's own review skill is listed as overridden");
        var pdf = Assert.Single(skills, s => s.GetProperty("name").GetString() == "pdf-tools");
        Assert.True(pdf.GetProperty("active").GetBoolean());
        Assert.Empty(pdf.GetProperty("overriddenInRooms").EnumerateArray());
    }

    // #545: one folder allowed twice in a room is still one folder, so each skill and each broken file inside it
    // must be listed once. Two rows with the same path also collide as React keys in the settings tab.
    [Fact]
    public async Task GetSkills_ListsEachSkillOnceWhenTheSameFolderIsAllowedTwice()
    {
        WriteSkill("ws/.claude/skills", "review", "Review code.");
        WriteSkill("ws/.claude/skills", "broken", description: null);
        var folder = Path.Combine(_root, "ws");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "odd-room",
                // Same string twice, and the same folder written with a trailing separator: all three are one folder.
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { folder, folder, folder + Path.DirectorySeparatorChar })
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");
        var skills = body.GetProperty("skills").EnumerateArray().ToList();

        var review = Assert.Single(skills, s => s.GetProperty("name").GetString() == "review");
        Assert.True(review.GetProperty("active").GetBoolean());
        Assert.Single(skills, s => s.GetProperty("path").GetString() == review.GetProperty("path").GetString());
        var invalid = Assert.Single(body.GetProperty("invalid").EnumerateArray());
        Assert.EndsWith("SKILL.md", invalid.GetProperty("path").GetString());
    }

    // #548: a room whose stored value is not a JSON array of strings must say so. An empty skills list for that room
    // is otherwise indistinguishable from a room that genuinely has no skills, so the operator debugs the wrong thing.
    [Fact]
    public async Task GetSkills_ReportsARoomWhoseAllowedFoldersJsonCannotBeRead()
    {
        WriteSkill("ws/.claude/skills", "review", "Review code.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "odd-room",
                AllowedFoldersJson = "{ not json"
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");

        Assert.DoesNotContain(body.GetProperty("skills").EnumerateArray(), s => s.GetProperty("room").GetString() == "odd-room");
        var issue = Assert.Single(body.GetProperty("invalid").EnumerateArray(), i => i.GetProperty("room").GetString() == "odd-room");
        Assert.Contains("allowed folders could not be read", issue.GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    // #548: one unusable entry must not take the room's other folders down with it - the good folder still loads and
    // the bad one gets its own row, naming the entry that could not be used.
    [Fact]
    public async Task GetSkills_ReportsAnUnusableAllowedFolderBesideTheOnesThatStillLoad()
    {
        WriteSkill("ws/.claude/skills", "review", "Review code.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "odd-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { "bad\0path", Path.Combine(_root, "ws") })
            });
            await db.SaveChangesAsync();
        }

        var body = await client.GetFromJsonAsync<JsonElement>("/api/skills");

        var review = Assert.Single(body.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "review");
        Assert.True(review.GetProperty("active").GetBoolean());
        var issue = Assert.Single(body.GetProperty("invalid").EnumerateArray(), i => i.GetProperty("room").GetString() == "odd-room");
        Assert.Equal("bad\0path", issue.GetProperty("path").GetString());
    }

    // A room allowed a drive or UNC root must keep it in a form Path.Combine can still resolve: trimming the trailing
    // separator turns "C:\" into the drive-relative "C:", which resolves against the process working directory and
    // makes the room silently list no skills. Duplicated spellings of that root are still one folder (#545).
    [Fact]
    public void RoomFolders_KeepsARootFolderRootableAndListsItOnce()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_root))!;
        var sibling = Path.Combine(_root, "extra");
        var json = JsonSerializer.Serialize(new[] { root, root, root + Path.DirectorySeparatorChar, sibling });

        var folders = RoomAllowedFolders.Read(json).Folders;

        var probe = Path.Combine(".claude", "skills");
        var rootFolder = Assert.Single(folders, f =>
            Path.TrimEndingDirectorySeparator(f).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase));

        // The drive-relative form would combine to "C:.claude\skills" and resolve against the process working directory.
        Assert.StartsWith(root, Path.Combine(rootFolder, probe), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(root, Path.GetFullPath(Path.Combine(rootFolder, probe)), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(sibling, folders, StringComparer.Ordinal);
        Assert.Equal(2, folders.Count);
    }

    [Fact]
    public async Task GetSkills_IgnoresAnUnusableAllowedFolderInsteadOfFailingTheWholeList()
    {
        WriteSkill("global", "pdf-tools", "Work with PDFs.");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-skills-api-{Guid.NewGuid():N}.db")}");
            builder.UseSetting("Skills:GlobalFolder", Path.Combine(_root, "global"));
        });
        using var client = factory.CreateAuthenticatedClient();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatRooms.Add(new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = "odd-room",
                AllowedFoldersJson = JsonSerializer.Serialize(new[] { "", "   ", "bad\0path" })
            });
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync("/api/skills");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(body.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "pdf-tools");
    }
}
