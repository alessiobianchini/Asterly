using System.Text.Json;
using MAFBot.Api.Data;
using MAFBot.Api.Skills;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>Read-only list of the Agent Skills found on disk (global folder and each room's workspace folders).</summary>
public static class SkillsEndpoints
{
    public static IEndpointRouteBuilder MapSkillsEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/skills", async (MafBotDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var globalRoot = configuration["Skills:GlobalFolder"] is { Length: > 0 } configured
                ? configured
                : AgentSkillLoader.DefaultGlobalRoot();

            var skills = new List<SkillItem>();
            var invalid = new List<SkillIssueItem>();
            var global = AgentSkillLoader.Scan(globalRoot, []);
            skills.AddRange(global.Skills.Select(s => ToItem(s, null)));
            invalid.AddRange(global.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, null)));

            var rooms = await db.ChatRooms.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Name, r.AllowedFoldersJson }).ToListAsync(ct);
            foreach (var room in rooms)
            {
                var folders = ParseFolders(room.AllowedFoldersJson);
                if (folders.Count == 0)
                {
                    continue;
                }

                var scan = AgentSkillLoader.Scan(null, folders);
                skills.AddRange(scan.Skills.Select(s => ToItem(s, room.Name)));
                invalid.AddRange(scan.Invalid.Select(i => new SkillIssueItem(i.Path, i.Reason, room.Name)));
            }

            return Results.Ok(new SkillsResponse(globalRoot, skills, invalid));
        });

        return routes;
    }

    private static SkillItem ToItem(AgentSkill skill, string? room) =>
        new(skill.Name, skill.Description, skill.Source == AgentSkillSource.Global ? "global" : "room", skill.FolderPath, skill.Active, room);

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
