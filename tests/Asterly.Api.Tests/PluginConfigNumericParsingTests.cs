using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 872: the same bug class as 866, different value type. ReadStringMap keeps only JSON string values
/// (PluginConfigHelper.cs:336-341), so "timeoutSeconds": 300 - the natural way an admin writes a number - was
/// dropped and the provider silently used its default (120 for the CLI plugin, 60 for the terminal one). The call
/// then timed out earlier than configured with no log line, while the plugin UI round-trip showed the typed value.
/// </summary>
public class PluginConfigNumericParsingTests
{
    [Theory]
    // The two spellings must behave identically - that is the whole point of the issue.
    [InlineData("""{"timeoutSeconds":300}""", 300)]     // unquoted: what an admin writes by hand
    [InlineData("""{"timeoutSeconds":"300"}""", 300)]   // quoted: what the plugin UI round-trips
    [InlineData("""{"timeoutSeconds":" 45 "}""", 45)]   // whitespace tolerated, as int.TryParse already did
    [InlineData("""{"TimeoutSeconds":45}""", 45)]       // keys are matched case-insensitively
    // Absent or unusable: the default the provider had before this issue, never a guess.
    [InlineData("""{}""", 120)]
    [InlineData("""{"other":300}""", 120)]
    [InlineData("""{"timeoutSeconds":null}""", 120)]
    [InlineData("""{"timeoutSeconds":true}""", 120)]
    [InlineData("""{"timeoutSeconds":"yes"}""", 120)]
    [InlineData("""{"timeoutSeconds":""}""", 120)]
    [InlineData("""{"timeoutSeconds":0}""", 120)]
    [InlineData("""{"timeoutSeconds":-5}""", 120)]
    [InlineData("""{"timeoutSeconds":"-5"}""", 120)]
    [InlineData("", 120)]
    [InlineData(null, 120)]
    [InlineData("not json", 120)]
    public void CliAgentTimeout_ReadsBothSpellingsOrFallsBack(string? configJson, int expected)
    {
        Assert.Equal(expected, CliAgentPluginProvider.ReadTimeoutSeconds(configJson));
    }

    [Theory]
    [InlineData("""{"timeoutSeconds":300}""", 300)]
    [InlineData("""{"timeoutSeconds":"300"}""", 300)]
    [InlineData("""{"timeoutSeconds":1000}""", 300)]   // clamped to the existing max, as Math.Min already did
    [InlineData("""{"timeoutSeconds":"1000"}""", 300)]
    [InlineData("""{}""", 60)]
    [InlineData("""{"timeoutSeconds":0}""", 60)]
    [InlineData("""{"timeoutSeconds":"1e9"}""", 60)]   // not an int spelling: default, no throw
    public void TerminalTimeout_ReadsBothSpellingsOrFallsBack(string? configJson, int expected)
    {
        Assert.Equal(expected, LocalTerminalPluginProvider.ReadTimeoutSeconds(configJson));
    }

    [Fact]
    public void Helper_PreservesWhatTheStringMapAlreadyAccepted()
    {
        // The clamp and the default are the ones the providers used before 872, so a config written as a string
        // cannot change behaviour with this fix - only the previously-ignored number spelling starts working.
        Assert.Equal(600, PluginConfigHelper.ReadInt("""{"timeoutSeconds":"9999"}""", "timeoutSeconds", 120, 600));
        Assert.Equal(120, PluginConfigHelper.ReadInt("""{"timeoutSeconds":"9999"}""", "missing", 120, 600));
    }
}
