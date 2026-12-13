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
            var roomReads = rooms
                .Select(room => (room.Name, Folders: RoomAllowedFolders.Read(room.AllowedFoldersJson)))
                .ToList();
            var roomScans = roomReads
                .Select(room => (room.Name, Scan: AgentSkillLoader.Scan(null, room.Folders.Folders)))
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
                roomScans.SelectMany(rs => rs.Scan.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, rs.Name)))).Concat(
                // #548: a stored value we could not use is reported with an empty path, because there is no file to point at.
                roomReads.SelectMany(rr => rr.Folders.Issues.Select(i => new SkillIssueItem(i.Path, i.Reason, rr.Name)))).ToList();

            return Results.Ok(new SkillsResponse(globalRoot, skills, invalid));
        });

        return routes;
    }

    /// <param name="Active">False when at least one room shadows this global skill; see OverriddenInRooms.</param>
    /// <param name="OverriddenInRooms">The rooms whose own skill of the same name wins over this global one.</param>
    public sealed record SkillItem(string Name, string Description, string Source, string Path, bool Active, string? Room,
        IReadOnlyList<string> OverriddenInRooms);

    public sealed record SkillIssueItem(string Path, string Reason, string? Room);

    public sealed record SkillsResponse(string GlobalFolder, IReadOnlyList<SkillItem> Skills, IReadOnlyList<SkillIssueItem> Invalid);
}
