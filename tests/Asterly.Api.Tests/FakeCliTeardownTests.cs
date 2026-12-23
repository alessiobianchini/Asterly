using System.Reflection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 910: the fake CLI fixture added in PR #909 created a directory under the system temp path per test
/// class and wrote one script per call, with nothing deleting either, so every run permanently accumulated
/// directories. These tests pin the two halves of the fix: disposing a fixture removes its directory and
/// leaves nothing new behind, and every class that uses the fixture is serialized in
/// <see cref="FakeCliCollection"/> so a teardown cannot overlap another class's writes.
/// </summary>
[Collection(FakeCliCollection.Name)]
public sealed class FakeCliTeardownTests
{
    [Fact]
    public void Dispose_RemovesTheScriptDirectoryItCreated()
    {
        var cli = FakeCli.Create();
        cli.Command(["echo one"], ["echo one"]);

        Assert.True(Directory.Exists(cli.WorkingDirectory));

        cli.Dispose();

        Assert.False(Directory.Exists(cli.WorkingDirectory));
    }

    [Fact]
    public void RepeatedRuns_LeaveNoNewDirectories()
    {
        // AC2: counted before and after, not asserted empty, because a sibling class in this collection may
        // legitimately hold its own directory while this test runs.
        var probe = FakeCli.Create();
        Assert.Contains(probe.WorkingDirectory, FakeCli.Leftovers());

        var before = FakeCli.Leftovers().Length;

        for (var run = 0; run < 3; run++)
        {
            var cli = FakeCli.Create();
            cli.Command(["echo loop"], ["echo loop"]);
            cli.Dispose();
        }

        Assert.Equal(before, FakeCli.Leftovers().Length);

        probe.Dispose();
    }

    [Fact]
    public void FakeCliUsers_AreMembersOfTheSerializedCollection()
    {
        // A class that used FakeCli outside this collection would parallelize against the ones that do, so
        // its teardown could delete a directory another class is writing into - and Dispose would run on an
        // instance it never owned. Membership is the contract that keeps per-test disposal safe.
        foreach (var type in new[] { typeof(CliAgentArgumentTests), typeof(CliAgentOutputRedactionTests) })
        {
            var membership = CustomAttributeData
                .GetCustomAttributes(type)
                .SingleOrDefault(data => data.AttributeType == typeof(CollectionAttribute));

            Assert.NotNull(membership);
            Assert.Equal(FakeCliCollection.Name, membership!.ConstructorArguments[0].Value);
        }
    }
}
