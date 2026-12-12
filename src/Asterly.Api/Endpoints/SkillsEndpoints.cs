using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Skills;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>Read-only list of the Agent Skills found on disk (global folder and each room's workspace folders).</summary>
public static class SkillsEndpoints
{
    public static IEndpointRouteBuilder MapSkillsEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/skills", async (AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var globalRoot = configuration["Skills:GlobalFolder"] is { Length: > 0 } configured
                ? configured
                : AgentSkillLoader.DefaultGlobalRoot();

            var rooms = await db.ChatRooms.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Name, r.AllowedFoldersJson }).ToListAsync(ct);

            // One scan, exactly like RuntimeAgentFactory: precedence (room over global) is only known when the global
            // and the room folders are looked at together, so scanning them apart reports an overridden skill as active.
            var ownerByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var workspaceRoots = new List<string>();
            foreach (var room in rooms)
            {
                foreach (var folder in ParseFolders(room.AllowedFoldersJson))
                {
                    // A blank or malformed entry in one room's list must not take the whole listing down.
                    if (!TryFullPath(folder, out var full))
                    {
                        continue;
                    }

                    if (ownerByFolder.TryAdd(full, room.Name))
                    {
                        workspaceRoots.Add(full);
                    }
                }
            }

            var scan = AgentSkillLoader.Scan(globalRoot, workspaceRoots);
            var skills = scan.Skills
                .Select(s => ToItem(s, s.Source == AgentSkillSource.Global ? null : OwnerOf(s.FolderPath, ownerByFolder)))
                .ToList();
            var invalid = scan.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, OwnerOf(i.Path, ownerByFolder))).ToList();

            return Results.Ok(new SkillsResponse(globalRoot, skills, invalid));
        });

        return routes;
    }

    private static SkillItem ToItem(AgentSkill skill, string? room) =>
        new(skill.Name, skill.Description, skill.Source == AgentSkillSource.Global ? "global" : "room", skill.FolderPath, skill.Active, room);

    /// <summary>The room whose allowed folder contains path, or null for the global folder. Longest match wins so a
    /// nested room folder is attributed to the room that actually owns it.</summary>
    private static string? OwnerOf(string path, IReadOnlyDictionary<string, string> ownerByFolder)
    {
        var full = Path.GetFullPath(path);
        string? owner = null;
        var ownerLength = -1;
        foreach (var (folder, room) in ownerByFolder)
        {
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && folder.Length > ownerLength)
            {
                owner = room;
                ownerLength = folder.Length;
            }
        }

        return owner;
    }

    private static bool TryFullPath(string path, out string full)
    {
        full = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            full = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static List<string> ParseFolders(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public sealed record SkillItem(string Name, string Description, string Source, string Path, bool Active, string? Room);

    public sealed record SkillIssueItem(string Path, string Reason, string? Room);

    public sealed record SkillsResponse(string GlobalFolder, IReadOnlyList<SkillItem> Skills, IReadOnlyList<SkillIssueItem> Invalid);
}
