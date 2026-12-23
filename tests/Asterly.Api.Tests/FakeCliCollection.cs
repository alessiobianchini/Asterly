namespace Asterly.Api.Tests;

/// <summary>
/// Issue 910: <see cref="FakeCli"/> creates a GUID-named directory under the system temp path and writes one
/// script per call, so each test owns the directory it creates and disposes it. Grouping those classes in
/// this collection is what makes that safe: xUnit runs tests inside one collection sequentially, so one test
/// cannot be writing scripts while another one's teardown is counting what is left in TEMP. Without this
/// grouping, the same classes would parallelize against each other and <c>FakeCliTeardownTests</c> would be
/// racy. Membership is pinned by FakeCliTeardownTests, same contract-first style as PerfBaselineCollection (#911).
/// Issue 915: the collection also carries <see cref="FakeCliLedger"/> as a fixture, which is the object the
/// consumers report a gave-up deletion to. It is constructed once for the collection and disposed after the
/// last test in it, and it throws there if anything leaked - so a silent delete failure ends the run loudly
/// instead of leaving directories in TEMP.
/// </summary>
[CollectionDefinition(Name)]
public sealed class FakeCliCollection : ICollectionFixture<FakeCliLedger>
{
    public const string Name = "Fake CLI script directory";
}
