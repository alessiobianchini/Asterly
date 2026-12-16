using System.Reflection;
using System.Text;
using Asterly.Api;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

/// <summary>
/// Red tests for issue 680 (test-first per room rule 9; Developer owns the fix on this branch).
/// AC1: TurboModePolicy.IsAllowed must fail closed when the policy is *mentioned* but unreadable -
/// today TurboModePolicy.cs:20-22 reads a present-but-null value as "absent" and grants access,
/// contradicting its own doc comment at :16-18.
/// AC2: appsettings.user.json is user-writable (AsterlyHost.cs:486-491) and is added last (:39), so
/// it must never lift TurboMode:Allowed over what an admin forbade in a base source.
/// The two #584 regression guards (absent = allowed, "false" = forbidden) are included so the fix
/// cannot trade one hole for another.
/// </summary>
public class TurboModePolicyHardeningTests
{
    private static IConfiguration FromJson(params string[] jsonDocuments)
    {
        var builder = new ConfigurationManager();
        foreach (var json in jsonDocuments)
        {
            builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        }
        return builder;
    }

    // ---- AC1: present-but-unreadable must be forbidden, not ignored ----

    // "TurboMode": false is a scalar, so the key TurboMode:Allowed never materialises. The operator
    // meant to forbid Turbo Mode; today the indexer returns null, null is treated as absent, and the
    // policy opens. This is the fail-open hole.
    [Fact]
    public void AScalarTurboModeValueIsForbiddenNotIgnored()
    {
        Assert.False(TurboModePolicy.IsAllowed(FromJson("""{ "TurboMode": false }""")));
    }

    // Same shape with an explicit JSON null: mentioned, unreadable, must not grant access.
    [Fact]
    public void ANullTurboModeSectionIsForbidden()
    {
        Assert.False(TurboModePolicy.IsAllowed(FromJson("""{ "TurboMode": null }""")));
    }

    // A provider that stores the exact key with a null value (an empty <add key="TurboMode:Allowed" />)
    // must also read as forbidden.
    [Fact]
    public void APresentButNullAllowedValueIsForbidden()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TurboModePolicy.AllowedKey] = null })
            .Build();

        Assert.False(TurboModePolicy.IsAllowed(config));
    }

    // Empty value: already forbidden today; locked so the AC1 rewrite does not regress it.
    [Fact]
    public void AnEmptyAllowedValueIsForbidden()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TurboModePolicy.AllowedKey] = "" })
            .Build();

        Assert.False(TurboModePolicy.IsAllowed(config));
    }

    // ---- #584 regression guards on the same read path ----

    // #584 AC3: a never-mentioned key stays allowed (zero behaviour change for local installs).
    [Fact]
    public void AnAbsentKeyStaysAllowed()
    {
        Assert.True(TurboModePolicy.IsAllowed(FromJson("{}")));
        Assert.True(TurboModePolicy.IsAllowed(null));
    }

    // The documented string form must keep working exactly as before.
    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData("typo", false)]
    public void TheStringFormIsReadAsBefore(string value, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TurboModePolicy.AllowedKey] = value })
            .Build();

        Assert.Equal(expected, TurboModePolicy.IsAllowed(config));
    }

    // ---- AC2: the user-writable file cannot lift the admin's "false" ----

    [Fact]
    public void TheUserFileCannotLiftAKeyTheBaseSourceForbids()
    {
        var dir = Directory.CreateTempSubdirectory("asterly-680-userfile-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "appsettings.user.json"),
                """{ "TurboMode": { "Allowed": true }, "Transfer": { "Note": "from-user" } }""");

            // Base source: the admin forbids Turbo Mode. Then the same composition call startup makes
            // (AsterlyHost.cs:39) layers the user file on top of it.
            var configuration = FromJson("""{ "TurboMode": { "Allowed": false } }""");
            var addUserFile = typeof(AsterlyHost).GetMethod(
                "AddUserConfigurationFile", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(addUserFile); // The seam exists; if it is renamed the fix must update this test.
            addUserFile!.Invoke(null, new object[] { configuration, $"Data Source={Path.Combine(dir, "mafbot.db")}" });

            Assert.False(TurboModePolicy.IsAllowed(configuration));

            // The rest of the user file must still apply: the fix strips the key, it does not ignore
            // the file (AppSettingsNotifier, settings transfer and future readers rely on it).
            Assert.Equal("from-user", configuration["Transfer:Note"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
