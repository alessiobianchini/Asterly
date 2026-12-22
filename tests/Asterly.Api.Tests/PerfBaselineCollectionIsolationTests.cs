using System.Reflection;
using Xunit;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 911: the wall-clock bounds in <see cref="LongChatPerformanceBaselineTests"/> only hold while nothing else
/// competes for the runner's 2 logical CPUs, so the isolation is a contract, not an implementation detail. This
/// guard fails if the collection link or its non-parallel flag is dropped, which would otherwise show up as an
/// intermittent CI failure on an unrelated pull request.
/// </summary>
public sealed class PerfBaselineCollectionIsolationTests
{
    [Fact]
    public void PerfBaselineTests_AreMembersOfASerializedCollection()
    {
        var membership = CustomAttributeData
            .GetCustomAttributes(typeof(LongChatPerformanceBaselineTests))
            .SingleOrDefault(data => data.AttributeType == typeof(CollectionAttribute));

        Assert.NotNull(membership);
        Assert.Equal(PerfBaselineCollection.Name, membership!.ConstructorArguments[0].Value);

        var definition = CustomAttributeData
            .GetCustomAttributes(typeof(PerfBaselineCollection))
            .Single(data => data.AttributeType == typeof(CollectionDefinitionAttribute));

        var disableParallelization = definition.NamedArguments
            .SingleOrDefault(argument => argument.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization));

        Assert.True(disableParallelization.TypedValue.Value is true,
            $"Collection '{PerfBaselineCollection.Name}' must set {nameof(CollectionDefinitionAttribute.DisableParallelization)}"
            + " = true, otherwise the performance baseline shares the runner with other tests and its timing bounds"
            + " are meaningless.");
    }
}
