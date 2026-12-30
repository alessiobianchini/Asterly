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
    private readonly FakeCliLedger _ledger;

    public FakeCliTeardownTests(FakeCliLedger ledger) => _ledger = ledger;

    [Fact]
    public void Dispose_RemovesTheScriptDirectoryItCreated()
    {
        var cli = FakeCli.Create(_ledger);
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
        var probe = FakeCli.Create(_ledger);
        Assert.Contains(probe.WorkingDirectory, FakeCli.Leftovers());

        var before = FakeCli.Leftovers().Length;

        for (var run = 0; run < 3; run++)
        {
            var cli = FakeCli.Create(_ledger);
            cli.Command(["echo loop"], ["echo loop"]);
            cli.Dispose();
        }

        Assert.Equal(before, FakeCli.Leftovers().Length);

        probe.Dispose();
    }

    // Issue 915: the detection itself must be proven to fire, otherwise the guard asserts 0 == 0 and a silent
    // delete failure (FakeCli.Delete returning after its retries) leaks the directory with nothing reporting it.
    [Fact]
    public void TrackedDelete_RecordsAPathItCouldNotRemove()
    {
        var ledger = new FakeCliLedger();
        // A path under the fixture prefix that does not exist hits the same give-up branch as a directory held
        // open by an unreaped process: Directory.Delete throws IOException every attempt.
        var missing = Path.Combine(Path.GetTempPath(), $"{FakeCli.DirectoryPrefix}{Guid.NewGuid():N}");

        FakeCli.Delete(missing, ledger);

        Assert.Equal(new[] { missing }, ledger.FailedDeletes);
    }

    [Fact]
    public void TrackedDelete_RecordsNothingWhenTheDeleteSucceeds()
    {
        var ledger = new FakeCliLedger();
        var cli = FakeCli.Create(ledger);

        FakeCli.Delete(cli.WorkingDirectory, ledger);

        Assert.Empty(ledger.FailedDeletes);
        Assert.False(Directory.Exists(cli.WorkingDirectory));
    }

    // Closes QA finding F2 (#919): the consumers own their fixture, so the link that matters is
    // FakeCli.Dispose -> the ledger it was built from. Without this test a leak could still be recorded only
    // by hand and never by a real consumer teardown.
    [Fact]
    public void FixtureDispose_ReportsToTheLedgerItWasBuiltFrom()
    {
        var ledger = new FakeCliLedger();
        var cli = FakeCli.Create(ledger);
        cli.Command(["echo leak"], ["echo leak"]);

        // Force the give-up branch deterministically: an already-removed directory raises IOException on every
        // attempt, exactly like a handle an unreaped process still holds (the #910 constraint that forbids
        // throwing from teardown).
        Directory.Delete(cli.WorkingDirectory, recursive: true);

        cli.Dispose();

        Assert.Equal(new[] { cli.WorkingDirectory }, ledger.FailedDeletes);
    }

    // Closes QA finding F3 (#919): pins the shape that makes a silent path impossible rather than unused.
    [Fact]
    public void FakeCli_CannotBeBuiltOrTornDownWithoutALedger()
    {
        var type = typeof(FakeCli);

        // The only constructor takes the ledger, so there is no FakeCli whose Dispose has nowhere to report.
        Assert.All(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            ctor => Assert.Contains(ctor.GetParameters(), p => p.ParameterType == typeof(FakeCliLedger)));

        // The silent overload is private: callers outside this file can only reach the tracked one.
        var silent = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "Delete" && m.ReturnType == typeof(bool));
        Assert.True(silent.IsPrivate);
    }

    [Fact]
    public void Nothing_LeakedIntoTheCollectionLedgerDuringThisRun()
    {
        // The consumers dispose through the tracked overload, so anything still open at their teardown lands
        // here. Asserting against the live fixture catches a consumer that stopped reporting. A directory that was
        // only released late is removed here and is not a leak.
        Assert.Empty(_ledger.RemoveSurvivors());
    }

    [Fact]
    public void Ledger_Disposal_ReportsADirectoryThatSurvivedTeardown()
    {
        // The loud half of #915: a counted leak has to end the run, otherwise detection exists but nobody sees it.
        var ledger = new FakeCliLedger();
        var leaked = Directory.CreateTempSubdirectory($"{FakeCli.DirectoryPrefix}leaked-").FullName;
        try
        {
            // An open handle keeps the directory in place for the whole grace period, like a process nobody reaped.
            using var held = new FileStream(Path.Combine(leaked, "held.bat"), FileMode.Create, FileAccess.Write, FileShare.None);
            ledger.RecordFailedDelete(leaked);

            var error = Assert.Throws<InvalidOperationException>(ledger.Dispose);

            Assert.Contains(leaked, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(leaked, recursive: true);
        }
    }

    [Fact]
    public void Ledger_Disposal_RemovesADirectoryThatWasOnlyReleasedLate()
    {
        // The process that held the script directory was reaped after the test's own retries gave up: not a leak.
        var ledger = new FakeCliLedger();
        var late = Directory.CreateTempSubdirectory($"{FakeCli.DirectoryPrefix}late-").FullName;
        File.WriteAllText(Path.Combine(late, "fake.bat"), "@echo off");
        ledger.RecordFailedDelete(late);

        ledger.Dispose();

        Assert.False(Directory.Exists(late));
    }

    [Fact]
    public void FakeCliCollection_CarriesTheLedgerAsACollectionFixture()
    {
        // Without a fixture instance there is no object that lives across the collection to accumulate leaks
        // in, and a static field would reintroduce the shared mutable state #910 removed.
        Assert.Contains(typeof(ICollectionFixture<FakeCliLedger>), typeof(FakeCliCollection).GetInterfaces());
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
