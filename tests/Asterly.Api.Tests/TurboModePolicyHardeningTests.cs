using System.Reflection;
using System.Text;
using Asterly.Api;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    [Fact]
    public async Task StartupLogsMalformedUserFilePathWithoutLoggingItsContents()
    {
        var logs = new ScopeCapturingLoggerProvider();
        var dir = Directory.CreateTempSubdirectory("asterly-697-malformed-").FullName;
        try
        {
            var userSettingsPath = Path.Combine(dir, "appsettings.user.json");
            await File.WriteAllTextAsync(userSettingsPath, """{"Secret":"must-not-be-logged","Turbo":{"Allowed":true}""");

            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "mafbot.db")}",
                        ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                    });
                    builder.Services.AddLogging(logging => logging.AddProvider(logs));
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);

            var warning = Assert.Single(logs.Entries, entry =>
                entry.Level == LogLevel.Warning &&
                entry.Message.Contains("user configuration", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(userSettingsPath, warning.Message);
            Assert.DoesNotContain("must-not-be-logged", warning.Message);
            await app.DisposeAsync();
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task StartupLogsResolvedTurboPolicyAndPin()
    {
        var logs = new ScopeCapturingLoggerProvider();
        var dir = Directory.CreateTempSubdirectory("asterly-697-turbo-policy-").FullName;
        try
        {
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "mafbot.db")}",
                        ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                        [TurboModePolicy.AllowedKey] = "false",
                    });
                    builder.Services.AddLogging(logging => logging.AddProvider(logs));
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);

            var policyLog = Assert.Single(logs.Entries, entry =>
                entry.Level == LogLevel.Information &&
                entry.Message.Contains("TurboMode policy resolved", StringComparison.Ordinal));
            Assert.Contains("forbidden", policyLog.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("pin", policyLog.Message, StringComparison.OrdinalIgnoreCase);
            await app.DisposeAsync();
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task StartupLogsAllowedTurboPolicyWithoutInventingPin()
    {
        var logs = new ScopeCapturingLoggerProvider();
        var dir = Directory.CreateTempSubdirectory("asterly-697-turbo-allowed-").FullName;
        try
        {
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "mafbot.db")}",
                        ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                        [TurboModePolicy.AllowedKey] = "true",
                    });
                    builder.Services.AddLogging(logging => logging.AddProvider(logs));
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);

            var policyLog = Assert.Single(logs.Entries, entry =>
                entry.Level == LogLevel.Information &&
                entry.Message.Contains("TurboMode policy resolved", StringComparison.Ordinal));
            Assert.Contains("allowed", policyLog.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("pin not applied", policyLog.Message, StringComparison.OrdinalIgnoreCase);
            await app.DisposeAsync();
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // ConfigurationManager, not IConfigurationRoot: it is the type startup passes to AddUserConfigurationFile
    // (AsterlyHost.cs:39), and the seam rejects anything else.
    private static ConfigurationManager FromJson(params string[] jsonDocuments)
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

    // Same rule for a base source that mentions the policy without storing a readable value. The pin in
    // AsterlyHost.AddUserConfigurationFile decides whether to add the in-memory source by reading the key,
    // so a mention that yields null - "TurboMode": null - pins nothing and the user file wins, even though
    // TurboModePolicy.IsAllowed forbids that exact shape (#691).
    [Fact]
    public void TheUserFileCannotLiftAValuelessNullSectionMentionInTheBaseSource()
    {
        AssertUserFileLiftIsForbidden(baseJson: """{ "TurboMode": null }""");
    }

    // An empty environment variable (<add key="TurboMode:Allowed" value="" /> is how it composes) reads as
    // forbidden on its own, and must stay forbidden against the user file.
    [Fact]
    public void TheUserFileCannotLiftAnEmptyAllowedValueInTheBaseSource()
    {
        var builder = new ConfigurationManager();
        builder.AddInMemoryCollection(new Dictionary<string, string?> { [TurboModePolicy.AllowedKey] = "" });
        AssertUserFileLiftIsForbidden(builder);
    }

    // ---- Residuals of the pin, found in review of #692 ----

    // An install where nobody mentions the policy must stay that way. Pinning in the *allowed* direction writes a
    // TurboMode:Allowed value no administrator set, which is the state #584 AC3 promises local installs never enter.
    [Fact]
    public void ThePinDoesNotInventAnAllowedKeyNobodySet()
    {
        var configuration = FromJson("{}");
        LayerUserFile(configuration, """{ "Transfer": { "Note": "from-user" } }""");

        Assert.True(TurboModePolicy.IsAllowed(configuration));
        Assert.DoesNotContain(configuration.AsEnumerable(), entry =>
            entry.Key.Equals(TurboModePolicy.AllowedKey, StringComparison.OrdinalIgnoreCase));
    }

    // A malformed user file is the more likely failure than an invalid connection string, and it must not take the
    // process down: the file is optional and user-edited, while every admin source is already composed.
    [Fact]
    public void AMalformedUserFileDoesNotBreakTheComposition()
    {
        var configuration = FromJson("""{ "TurboMode": { "Allowed": false } }""");

        LayerUserFile(configuration, """{ "Transfer": { "Note": "unclosed""");

        Assert.False(TurboModePolicy.IsAllowed(configuration));
    }

    // The two residuals combined: the base source forbids by *mention without a value* (so the pin is the only
    // thing that can enforce it) and the user file is malformed *while containing* the lift. The pin is computed
    // before AddJsonFile and applied after it, so if adding the file throws after registering its source, the
    // catch swallows the throw and the pin is skipped - and the file's "true" wins (#696 review).
    [Fact]
    public void AMalformedUserFileCannotLiftAValuelessNullSectionMentionInTheBaseSource()
    {
        var configuration = FromJson("""{ "TurboMode": null }""");

        LayerUserFile(configuration, """{ "TurboMode": { "Allowed": true }, "Transfer": { "Note": "unclosed""");

        Assert.False(TurboModePolicy.IsAllowed(configuration));
    }

    // A file that exists but cannot be opened is the other way an optional file can break startup, and the
    // likeliest one on a desktop install: another process holding it, a sync folder mid-conflict, or a path
    // the owner denied. AddJsonFile reads the file while the source is added (AsterlyHost.cs:516 - which is why
    // the malformed-file test above fails at that line, not later), so the throw leaves this seam here and, with
    // a filter that lists only the parse errors, takes the app down (#698).
    [Fact]
    public void AnUnreadableUserFileDoesNotBreakTheComposition()
    {
        // A mention without a readable value, so the pin is the only thing that can enforce it.
        var configuration = FromJson("""{ "TurboMode": null }""");
        var dir = Directory.CreateTempSubdirectory("asterly-698-unreadable-").FullName;
        try
        {
            using (File.Open(Path.Combine(dir, "appsettings.user.json"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(TurboModePolicy.IsAllowed(configuration)); // forbidden before the seam, so the pin is what must apply
                InvokeAddUserConfigurationFile(configuration, dir);
            }

            Assert.False(TurboModePolicy.IsAllowed(configuration));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // The seam needs the concrete ConfigurationManager that startup uses (AsterlyHost.cs:39), and it is reached by
    // reflection because it is private: renaming or moving it fails these tests on purpose, as startup is the
    // only caller.
    private static void InvokeAddUserConfigurationFile(ConfigurationManager configuration, string directory)
    {
        var addUserFile = typeof(AsterlyHost).GetMethod(
            "AddUserConfigurationFile", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(addUserFile);
        addUserFile!.Invoke(null, new object[] { configuration, $"Data Source={Path.Combine(directory, "mafbot.db")}" });
    }

    // The other shape of "unreadable": a directory left under the file's name (a sync or restore accident). It is not
    // an exception - the provider reports the path as missing - so this pins the behaviour instead of crashing: the
    // administrator's answer still holds and startup survives.
    [Fact]
    public void ADirectoryInTheUserFilePathDoesNotBreakTheComposition()
    {
        var configuration = FromJson("""{ "TurboMode": { "Allowed": false } }""");
        var dir = Directory.CreateTempSubdirectory("asterly-698-dir-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "appsettings.user.json"));
            InvokeAddUserConfigurationFile(configuration, dir);

            Assert.False(TurboModePolicy.IsAllowed(configuration));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Runs AsterlyHost's real composition-root seam against a user file with the given contents.
    private static void LayerUserFile(ConfigurationManager configuration, string userFileJson)
    {
        var dir = Directory.CreateTempSubdirectory("asterly-692-pin-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.user.json"), userFileJson);
            InvokeAddUserConfigurationFile(configuration, dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertUserFileLiftIsForbidden(string baseJson) =>
        AssertUserFileLiftIsForbidden(FromJson(baseJson));

    // The seam needs the concrete ConfigurationManager that startup uses (AsterlyHost.cs:39), so every base
    // above is built with one rather than ConfigurationBuilder.
    private static void AssertUserFileLiftIsForbidden(ConfigurationManager configuration)
    {
        var dir = Directory.CreateTempSubdirectory("asterly-691-userfile-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "appsettings.user.json"),
                """{ "TurboMode": { "Allowed": true } }""");

            // IsAllowed must have said "forbidden" before the file was layered on, otherwise the test proves
            // nothing about precedence.
            Assert.False(TurboModePolicy.IsAllowed(configuration));

            var addUserFile = typeof(AsterlyHost).GetMethod(
                "AddUserConfigurationFile", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(addUserFile);
            addUserFile!.Invoke(null, new object[] { configuration, $"Data Source={Path.Combine(dir, "mafbot.db")}" });

            Assert.False(TurboModePolicy.IsAllowed(configuration));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
