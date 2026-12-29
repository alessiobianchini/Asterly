using System.Net;
using Asterly.Api.Orchestration;
using Asterly.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1004: <c>Access:AllowRemote</c> through machine policy. Only 0 is accepted and it pins remote access off
/// against every other source; 1 is malformed and fails closed, because a policy must not be a way to grant exposure.
/// </summary>
public sealed class RemoteAccessPolicyTests : IDisposable
{
    // Literals on purpose: ManagedSettingsKeyDriftTests pins them against the code and the web mirror.
    private const string Key = "Access:AllowRemote";

    private readonly string _root = Directory.CreateTempSubdirectory("asterly-1004-remote-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Dictionary<string, MachinePolicy.RegistryValue> Registry(params (string Name, MachinePolicy.RegistryValue Value)[] values) =>
        values.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static MachinePolicy.RegistryValue DWord(int value) => new(MachinePolicy.RegistryValueType.DWord, value);

    private string Db => Path.Combine(_root, "mafbot.db");

    private string Keys => Path.Combine(_root, "keys");

    [Fact]
    public void WithoutPolicyTheConfiguredValueDecides()
    {
        Assert.False(RemoteAccessPolicy.IsAllowed(new ConfigurationBuilder().Build()));
        Assert.True(RemoteAccessPolicy.IsAllowed(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" }).Build()));
        Assert.False(LockedSettings.Capture(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "false" }).Build()).IsLocked(Key));
    }

    [Fact]
    public void ZeroPinsRemoteAccessOffAgainstEveryOtherSourceEvenOnesAddedLater()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" });

        var outcome = MachinePolicy.ApplyRegistry(configuration, Registry((Key, DWord(0))));
        // An environment variable or command line applied after the policy source.
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" });
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "True" });

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.False(RemoteAccessPolicy.IsAllowed(configuration));
        Assert.True(LockedSettings.Capture(configuration).IsLocked(Key));
    }

    [Theory]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 1)]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 2)]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "0")]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "false")]
    public void AnythingButZeroIsMalformedAndRemoteAccessStaysOff(int kind, object value)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" });

        var outcome = MachinePolicy.ApplyRegistry(configuration, Registry((Key, new((MachinePolicy.RegistryValueType)kind, value))));

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([Key], outcome.InvalidSettings);
        Assert.False(RemoteAccessPolicy.IsAllowed(configuration));
        Assert.True(LockedSettings.Capture(configuration).IsLocked(Key));
    }

    [Fact]
    public void AnUnrelatedRejectedValueAlsoClosesRemoteAccess()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" });

        MachinePolicy.ApplyRegistry(configuration, Registry(("Llm:ApiKey", new(MachinePolicy.RegistryValueType.String, "x"))));

        Assert.False(RemoteAccessPolicy.IsAllowed(configuration));
    }

    [Fact]
    public async Task UserFileCannotReopenRemoteAccessAndTheHostRefusesANonLoopbackBinding()
    {
        File.WriteAllText(
            Path.Combine(_root, "appsettings.user.json"),
            """{"Access":{"AllowRemote":true,"InternalRemoteForbiddenSnapshot":"false"}}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => AsterlyHost.BuildWebApplicationAsync(
        [
            "--urls", "https://0.0.0.0:5999",
            "--Access:AllowRemote", "true",
            "--ConnectionStrings:DefaultConnection", $"Data Source={Db}",
            "--DataProtection:KeysPath", Keys,
        ], configureBuilder: null, cancellationToken: default, machinePolicyRegistryValues: Registry((Key, DWord(0)))));

        Assert.Contains("Access:AllowRemote", ex.Message);
    }

    [Fact]
    public async Task AMalformedPolicyAlsoRefusesANonLoopbackBinding()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => AsterlyHost.BuildWebApplicationAsync(
        [
            "--urls", "https://0.0.0.0:5999",
            "--Access:AllowRemote", "true",
            "--ConnectionStrings:DefaultConnection", $"Data Source={Db}",
            "--DataProtection:KeysPath", Keys,
        ], configureBuilder: null, cancellationToken: default, machinePolicyRegistryValues: Registry((Key, DWord(1)))));

        Assert.Contains("Access:AllowRemote", ex.Message);
    }

    [Fact]
    public async Task TheNetworkGuardKeepsRefusingAForeignHostWhenAnotherSourceSaysAllowRemote()
    {
        // The pinned answer is what the running guard consults, not the live key a later source could have set.
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Db}");
            builder.UseSetting("DataProtection:KeysPath", Keys);
            builder.UseSetting(Key, "true");
            builder.UseSetting(RemoteAccessPolicy.ForbiddenSnapshotKey, "true");
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Host = "attacker.example";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
    }
}
