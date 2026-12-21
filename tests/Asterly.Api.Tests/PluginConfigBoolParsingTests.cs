using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 866: ReadStringMap keeps only JSON string values, so the boolean spelling of a boolean setting
/// (skipPermissions: true, unquoted - the form docs/configuration.md tells admins to use) parsed as absent: the
/// plugin ran with the flag off and logged nothing. Both spellings must behave identically.
/// </summary>
public class PluginConfigBoolParsingTests
{
    [Theory]
    [InlineData("""{"skipPermissions":true}""", true)]           // the unquoted form admins write by hand
    [InlineData("""{"skipPermissions":"true"}""", true)]          // the quoted form the UI writes
    [InlineData("""{"skipPermissions":"TRUE"}""", true)]          // bool.TryParse is case-insensitive
    [InlineData("""{"skipPermissions":false}""", false)]
    [InlineData("""{"skipPermissions":"false"}""", false)]
    [InlineData("""{"skipPermissions":"yes"}""", false)]          // not a bool spelling: stays off, never guesses
    [InlineData("""{"skipPermissions":null}""", false)]
    [InlineData("""{"skipPermissions":1}""", false)]              // a number is not a truthy flag here
    [InlineData("""{"other":"true"}""", false)]
    [InlineData("""{"SkipPermissions":true}""", true)]            // keys are matched case-insensitively
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not json", false)]                              // malformed: endpoints validate on write
    public void SkipPermissions_ParsesBothSpellings(string? configJson, bool expected)
    {
        Assert.Equal(expected, CliAgentPluginProvider.ReadSkipPermissions(configJson));
    }

    [Fact]
    public void ReadStringMap_StillIgnoresNonStringValues()
    {
        // The shared helper's contract is unchanged on purpose: every other provider reads its keys as strings,
        // so widening it would silently flip unrelated settings. 866 is fixed at the seam that owns the bool.
        var map = PluginConfigHelper.ReadStringMap("""{"a":"1","b":true,"c":3,"d":null}""");
        Assert.Equal("1", Assert.Contains("a", map));
        Assert.False(map.ContainsKey("b"));
        Assert.False(map.ContainsKey("c"));
        Assert.False(map.ContainsKey("d"));
    }

    [Theory]
    [InlineData("""{"allowedWorkspaces":"{0}","timeoutSeconds":"2","skipPermissions":true}""")]
    [InlineData("""{"allowedWorkspaces":"{0}","timeoutSeconds":"2","skipPermissions":"true"}""")]
    public async Task BothSpellings_StartTheAgyCallTheSameWay(string configTemplate)
    {
        // The discriminating test: before 866 the unquoted row produced a vector without the bypass flag, so an
        // admin who configured the documented spelling still hit agy's own prompts.
        var tempDir = Directory.CreateTempSubdirectory("asterly-cli-866-");
        try
        {
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "CliAgent866",
                Kind = CliAgentPluginProvider.PluginKind,
                EndpointOrCommand = "agy",
                IsEnabled = true,
                ConfigJson = configTemplate.Replace("{0}", tempDir.FullName.Replace(@"\", @"\\")),
            };

            var tools = new CliAgentPluginProvider().CreateTools(entry, ApprovalPolicy.None);
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(tools));

            // The vector is never built by invoking the tool (that would launch the real CLI): the parsed opt-in is
            // asserted where the flag is decided, from the same config the tool closed over. None is the unbounded
            // floor, so the only thing that can still suppress the flag is the setting this issue is about.
            var skipPermissions = CliAgentPluginProvider.ReadSkipPermissions(entry.ConfigJson);
            var args = CliAgentPluginProvider.BuildProcessArguments("agy", ["-p", "hi"], skipPermissions, ApprovalPolicy.None);
            Assert.Contains(CliAgentPluginProvider.SkipPermissionsFlag, args);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void JsonBooleanWithFloor_StillLogsTheSuppression()
    {
        // 853's warning could only fire when skipPermissions parsed true, so the unquoted spelling hid the whole
        // reason: the admin saw neither the flag nor the floor message.
        var log = new ListLogger<CliAgentPluginProvider>();
        var entry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "CliAgent866Floor",
            Kind = CliAgentPluginProvider.PluginKind,
            EndpointOrCommand = "agy",
            IsEnabled = true,
            ConfigJson = """{"allowedWorkspaces":"C:\\tmp","timeoutSeconds":"2","skipPermissions":true}""",
        };

        new CliAgentPluginProvider(log).CreateTools(entry, ApprovalPolicy.Always);

        var line = Assert.Single(log.Lines);
        Assert.Contains("CliAgent866Floor", line, StringComparison.Ordinal);
        Assert.Contains("skipPermissions", line, StringComparison.Ordinal);
    }
}
