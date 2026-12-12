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

            // Precedence is per room: RuntimeAgentFactory.cs scans the global folder together with ONE room's folders,
            // so a skill is shadowed only inside the room that overrides it. Scanning every room at once would let one
            // room's skill hide another room's identical name, which the runtime never does.
            var globalScan = AgentSkillLoader.Scan(globalRoot, []);
            var roomScans = rooms
                .Select(room => (room.Name, Scan: AgentSkillLoader.Scan(null, RoomFolders(room.AllowedFoldersJson))))
                .ToList();

            var overriddenBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (room, scan) in roomScans)
            {
                foreach (var skill in scan.Skills.Where(s => s.Active))
                {
                    if (!overriddenBy.TryGetValue(skill.Name, out var shadowers))
                    {
                        shadowers = [];
                        overriddenBy[skill.Name] = shadowers;
                    }

                    shadowers.Add(room);
                }
            }

            var skills = globalScan.Skills
                .Select(g => new SkillItem(g.Name, g.Description, "global", g.FolderPath,
                    !overriddenBy.ContainsKey(g.Name), null, overriddenBy.GetValueOrDefault(g.Name, [])))
                .Concat(roomScans.SelectMany(rs => rs.Scan.Skills
                    .Select(s => new SkillItem(s.Name, s.Description, "room", s.FolderPath, s.Active, rs.Name, []))))
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ThenByDescending(s => s.Active)
                .ThenBy(s => s.Room, StringComparer.Ordinal)
                .ToList();
            var invalid = globalScan.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, null)).Concat(
                roomScans.SelectMany(rs => rs.Scan.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, rs.Name)))).ToList();

            return Results.Ok(new SkillsResponse(globalRoot, skills, invalid));
        });

        return routes;
    }

    /// <summary>
    /// The room's usable allowed folders, each once. A blank or malformed entry must not take the whole listing down,
    /// and a folder listed twice must not be scanned twice: the same SKILL.md would be reported twice under one name,
    /// which shows up in the settings list as two identical rows (and as duplicate React keys). Two spellings of one
    /// folder are compared with the trailing separator dropped, because "C:\ws" and "C:\ws\" are the same folder but
    /// differ as strings - yet the folder that gets scanned is the full form, never the trimmed one. Trimming a drive
    /// or UNC root turns "C:\" into "C:", which Path.Combine reads as drive-relative and resolves against the process
    /// working directory, so the room would silently list no skills at all.
    /// </summary>
    internal static List<string> RoomFolders(string json)
    {
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        foreach (var folder in ParseFolders(json))
        {
            if (!TryFullPath(folder, out var full))
            {
                continue;
            }

            if (listed.Add(Path.TrimEndingDirectorySeparator(full)))
            {
                folders.Add(full);
            }
        }

        return folders;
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

    /// <param name="Active">False when at least one room shadows this global skill; see OverriddenInRooms.</param>
    /// <param name="OverriddenInRooms">The rooms whose own skill of the same name wins over this global one.</param>
    public sealed record SkillItem(string Name, string Description, string Source, string Path, bool Active, string? Room,
        IReadOnlyList<string> OverriddenInRooms);

    public sealed record SkillIssueItem(string Path, string Reason, string? Room);

    public sealed record SkillsResponse(string GlobalFolder, IReadOnlyList<SkillItem> Skills, IReadOnlyList<SkillIssueItem> Invalid);
}
