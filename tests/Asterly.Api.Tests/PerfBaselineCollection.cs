namespace Asterly.Api.Tests;

/// <summary>
/// Issue 911: the wall-clock bounds in <see cref="LongChatPerformanceBaselineTests"/> are asserted against a
/// 2-logical-CPU CI runner. xUnit runs collections in parallel by default, so an unrelated database-heavy fixture
/// can keep the machine busy while the baseline measures a GET, and the test fails for scheduling reasons rather
/// than a product regression. Disabling parallelization for this collection makes it the only work running while
/// the baseline is timed, which is the property the bounds assume.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PerfBaselineCollection
{
    public const string Name = "Performance baseline (serialized)";
}
