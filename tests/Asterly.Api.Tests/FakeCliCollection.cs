namespace Asterly.Api.Tests;

/// <summary>
/// Issue 910: <see cref="FakeCli"/> creates a GUID-named directory under the system temp path and writes one
/// script per call, so each class that uses it owns the directory and disposes it. Grouping those classes in
/// this collection is what makes that safe: xUnit runs tests inside one collection sequentially, so a class
/// cannot be writing scripts while another one's teardown is counting what is left in TEMP. Without this
/// grouping, the same classes would parallelize against each other and <c>FakeCliTeardownTests</c> would be
/// racy. Membership is pinned by FakeCliTeardownTests, same contract-first style as PerfBaselineCollection (#911).
/// </summary>
[CollectionDefinition(Name)]
public sealed class FakeCliCollection
{
    public const string Name = "Fake CLI script directory";
}
