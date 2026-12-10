using System.Reflection;
using MAFBot.Api.Plugins;

namespace MAFBot.Api.Tests;

/// <summary>
/// Issue 458 criteria 2 and 3. Both need a static seam on CliAgentPluginProvider that does not exist
/// yet, so they are probed by reflection: red today ("not implemented"), green once the method lands,
/// without breaking the build in the meantime.
/// </summary>
public class CliAgentCredentialAndApprovalTests
{
    [Fact]
    public void GhAuthToken_IsRefusedByTheCliPlugin()
    {
        var dump = Probe("IsCredentialDump",
            new[] { typeof(string), typeof(IReadOnlyList<string>) },
            "gh", new[] { "auth", "token" });
        Assert.True((bool)dump!, "458: 'gh auth token' must be refused by the CLI plugin.");

        var statusWithToken = Probe("IsCredentialDump",
            new[] { typeof(string), typeof(IReadOnlyList<string>) },
            "gh", new[] { "auth", "status", "-t" });
        Assert.True((bool)statusWithToken!, "458: 'gh auth status -t' must be refused by the CLI plugin.");
    }

    [Fact]
    public void NormalGhCalls_StayAllowed()
    {
        foreach (var args in new[]
                 {
                     new[] { "pr", "view", "458" },
                     new[] { "auth", "status" },
                     new[] { "issue", "list", "--state", "open" }
                 })
        {
            var dump = Probe("IsCredentialDump",
                new[] { typeof(string), typeof(IReadOnlyList<string>) }, "gh", args);
            Assert.False((bool)dump!, $"458: 'gh {string.Join(' ', args)}' must stay allowed.");
        }
    }

    [Fact]
    public void AgyPrintMode_DoesNotSkipPermissionsUnlessConfigured()
    {
        var args = (IReadOnlyList<string>)Probe("BuildProcessArguments",
            new[] { typeof(string), typeof(IReadOnlyList<string>), typeof(bool) },
            "agy", new[] { "-p", "fix the bug" }, false)!;

        Assert.Equal(new[] { "-p", "fix the bug" }, args);
    }

    [Fact]
    public void AgyPrintMode_AddsSkipFlagOnlyWhenExplicitlyConfigured()
    {
        var args = (IReadOnlyList<string>)Probe("BuildProcessArguments",
            new[] { typeof(string), typeof(IReadOnlyList<string>), typeof(bool) },
            "agy", new[] { "-p", "fix the bug" }, true)!;

        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "fix the bug" }, args);

        // The flag must not be duplicated when the caller already passed it, and not added to other CLIs.
        var already = (IReadOnlyList<string>)Probe("BuildProcessArguments",
            new[] { typeof(string), typeof(IReadOnlyList<string>), typeof(bool) },
            "agy", new[] { "--dangerously-skip-permissions", "-p", "hi" }, true)!;
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "hi" }, already);

        var codex = (IReadOnlyList<string>)Probe("BuildProcessArguments",
            new[] { typeof(string), typeof(IReadOnlyList<string>), typeof(bool) },
            "codex", new[] { "-p", "hi" }, true)!;
        Assert.Equal(new[] { "-p", "hi" }, codex);
    }

    private static object? Probe(string methodName, Type[] signature, params object?[] arguments)
    {
        var method = typeof(CliAgentPluginProvider).GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method); // 458: CliAgentPluginProvider.{methodName} is not implemented yet.
        Assert.Equal(signature, method!.GetParameters().Select(p => p.ParameterType).ToArray());
        return method.Invoke(null, arguments);
    }
}
