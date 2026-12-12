using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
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
