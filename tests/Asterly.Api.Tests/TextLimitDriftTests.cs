using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>Pins the text ceilings the settings forms show to the ones the API enforces (issue 1091).</summary>
public class TextLimitDriftTests
{
    [Theory]
    [InlineData("ROOM_RULES_MAX_LENGTH", RoomsEndpoints.MaxRoomRulesLength)]
    [InlineData("ROOM_PROJECT_CONTEXT_MAX_LENGTH", RoomsEndpoints.MaxRoomProjectContextLength)]
    [InlineData("AUTOMATION_TEXT_MAX_LENGTH", RoomAutomationOverride.MaxTextLength)]
    [InlineData("SKILL_INSTRUCTIONS_MAX_LENGTH", DefaultSkillCatalog.MaxInstructionsLength)]
    public void WebCeiling_MatchesTheApi(string name, int expected)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var source = File.ReadAllText(Path.Combine(
            dir.FullName, "src", "asterly-web", "src", "components", "settings", "textLimits.ts"));
        var match = Regex.Match(source, $@"export const {name} = (\d+)");

        Assert.True(match.Success, $"{name} is missing from textLimits.ts.");
        Assert.Equal(expected, int.Parse(match.Groups[1].Value));
    }
}
