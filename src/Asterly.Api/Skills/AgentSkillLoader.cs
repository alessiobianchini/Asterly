using System.Text.RegularExpressions;
using Asterly.Api.Plugins;

namespace Asterly.Api.Skills;

public enum AgentSkillSource { Global, Room }

/// <param name="Active">False when another skill with the same name takes precedence (room over global, then scan order).</param>
public sealed record AgentSkill(string Name, string Description, AgentSkillSource Source, string FolderPath, bool Active);

public sealed record AgentSkillIssue(string Path, string Reason);

public sealed record AgentSkillScan(IReadOnlyList<AgentSkill> Skills, IReadOnlyList<AgentSkillIssue> Invalid);

public sealed record AgentSkillRead(string Text, bool Truncated);

/// <summary>
/// Discovers Agent Skills (a folder holding SKILL.md with name and description frontmatter). Only name and description
/// are exposed by <see cref="Scan"/>; the body and reference files are read on demand through
/// <see cref="ReadFile"/>, which never leaves the skill's folder. Skills are instructions only: nothing here executes.
/// </summary>
public static partial class AgentSkillLoader
{
    public const int MaxSkillFileBytes = 64 * 1024;
    public const int MaxReadChars = 32 * 1024;
    public const int MaxDescriptionLength = 1024;
    private const string SkillFileName = "SKILL.md";
    private static readonly string[] WorkspaceSkillFolders = [".claude/skills", ".agents/skills", "skills"];

    /// <summary>The global skills folder: %LOCALAPPDATA%\MAFBot\skills.</summary>
    public static string DefaultGlobalRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MAFBot", "skills");

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex NamePattern();

    internal static bool IsValidSkillName(string name) => NamePattern().IsMatch(name);

    public static AgentSkillScan Scan(string? globalRoot, IEnumerable<string> workspaceRoots)
    {
        var found = new List<(AgentSkill Skill, int Rank)>();
        var invalid = new List<AgentSkillIssue>();

        // Rank decides precedence: room skills (in scan order) beat global ones.
        var rank = 0;
        var workspaces = DistinctWorkspaceRoots(workspaceRoots).ToList();
        foreach (var workspace in workspaces)
        {
            foreach (var relative in WorkspaceSkillFolders)
            {
                var folder = Path.GetFullPath(Path.Combine(workspace, relative));
                // A linked container could load skills from outside the room's folders (#1024). The global folder is the
                // operator's own choice and may be a link.
                if (Directory.Exists(folder) && TerminalCommandClassifier.ThroughLinkOutside(folder, workspaces))
                {
                    invalid.Add(new AgentSkillIssue(folder, "The folder is a link that leads outside the room's allowed folders."));
                    rank++;
                    continue;
                }

                ScanFolder(folder, AgentSkillSource.Room, rank++, found, invalid);
            }
        }

        if (globalRoot is not null)
        {
            ScanFolder(globalRoot, AgentSkillSource.Global, rank, found, invalid);
        }

        var winners = found
            .GroupBy(f => f.Skill.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Rank).First().Skill.FolderPath, StringComparer.Ordinal);
        var skills = found
            .Select(f => f.Skill with { Active = winners[f.Skill.Name] == f.Skill.FolderPath })
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ThenByDescending(s => s.Active)
            .ToList();
        return new AgentSkillScan(skills, invalid);
    }

    /// <summary>
    /// Skips room folders that name a folder already scanned, so one folder is never scanned twice: Settings lists a
    /// skill once, and the same instructions are not published to the agent twice. Only the trailing separator is
    /// normalised, and only for the comparison - the original string is what gets scanned, so a drive or UNC root
    /// ("C:\") can never be weakened into the drive-relative form ("C:") that Path.Combine would treat as relative.
    /// </summary>
    private static IEnumerable<string> DistinctWorkspaceRoots(IEnumerable<string> workspaceRoots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var workspace in workspaceRoots)
        {
            if (seen.Add(Path.TrimEndingDirectorySeparator(workspace)))
            {
                yield return workspace;
            }
        }
    }

    /// <summary>Reads SKILL.md (null path) or a file inside the skill folder; throws when the path escapes it or is missing.</summary>
    public static AgentSkillRead ReadFile(AgentSkill skill, string? relativePath)
    {
        var folder = Path.GetFullPath(skill.FolderPath);
        var target = Path.GetFullPath(Path.Combine(folder, string.IsNullOrWhiteSpace(relativePath) ? SkillFileName : relativePath));
        var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.IsPathRooted(relativePath ?? string.Empty) ||
            !target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target) ||
            HasLinkBetween(folder, target))
        {
            throw new InvalidOperationException("The file is not part of this skill.");
        }

        using var reader = new StreamReader(target);
        var buffer = new char[MaxReadChars + 1];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return read > MaxReadChars
            ? new AgentSkillRead(new string(buffer, 0, MaxReadChars), true)
            : new AgentSkillRead(new string(buffer, 0, read), false);
    }

    private static void ScanFolder(
        string root, AgentSkillSource source, int rank, List<(AgentSkill, int)> found, List<AgentSkillIssue> invalid)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, SkillFileName);
            if (!File.Exists(file))
            {
                continue;
            }

            var reason = Validate(dir, file, out var name, out var description);
            if (reason is null)
            {
                found.Add((new AgentSkill(name!, description!, source, dir, true), rank));
            }
            else
            {
                invalid.Add(new AgentSkillIssue(file, reason));
            }
        }
    }

    private static string? Validate(string dir, string file, out string? name, out string? description)
    {
        name = null;
        description = null;
        if (IsReparsePoint(file) || IsReparsePoint(dir))
        {
            return "Links are not followed.";
        }

        if (new FileInfo(file).Length > MaxSkillFileBytes)
        {
            return $"SKILL.md is too large (limit {MaxSkillFileBytes / 1024} KB).";
        }

        var lines = File.ReadAllLines(file);
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return "Missing frontmatter (the file must start with ---).";
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var closed = false;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                closed = true;
                break;
            }

            var colon = lines[i].IndexOf(':');
            if (colon > 0 && !char.IsWhiteSpace(lines[i][0]))
            {
                values[lines[i][..colon].Trim()] = Unquote(lines[i][(colon + 1)..].Trim());
            }
        }

        if (!closed)
        {
            return "Frontmatter is not closed with ---.";
        }

        if (!values.TryGetValue("name", out var n) || n.Length == 0)
        {
            return "Frontmatter needs a name.";
        }

        if (!IsValidSkillName(n))
        {
            return "The name must be lowercase letters, digits and hyphens (up to 64 characters).";
        }

        if (!string.Equals(n, Path.GetFileName(dir), StringComparison.Ordinal))
        {
            return "The name must match the folder name.";
        }

        if (!values.TryGetValue("description", out var d) || d.Length == 0)
        {
            return "Frontmatter needs a description.";
        }

        if (d.Length > MaxDescriptionLength)
        {
            return $"The description is longer than {MaxDescriptionLength} characters.";
        }

        name = n;
        description = d;
        return null;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0] ? value[1..^1] : value;

    /// <summary>True when the file or any folder between it and the skill folder is a link (it could point outside).</summary>
    private static bool HasLinkBetween(string folder, string target)
    {
        for (var path = target; path.Length > folder.Length; path = Path.GetDirectoryName(path) ?? folder)
        {
            if (IsReparsePoint(path))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
