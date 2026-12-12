using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

public class ProviderErrorDetailTests
{
    [Fact]
    public void NoBody_AddsNothing() => Assert.Equal(string.Empty, LlmResilience.FormatProviderDetail("  "));

    [Fact]
    public void Body_IsCollapsedToOneLine()
    {
        var detail = LlmResilience.FormatProviderDetail("{\n  \"error\": \"unknown model\"\n}");

        Assert.Equal(": { \"error\": \"unknown model\" }", detail);
    }

    [Fact]
    public void LongBody_IsTruncated()
    {
        var detail = LlmResilience.FormatProviderDetail(new string('x', 1000));

        Assert.Equal(2 + LlmResilience.MaxProviderDetailChars + 1, detail.Length);
        Assert.EndsWith("…", detail);
    }

    [Fact]
    public void Secrets_AreRedacted()
    {
        var detail = LlmResilience.FormatProviderDetail("bad key Bearer sk-abcdef1234567890abcdef1234567890");

        Assert.DoesNotContain("abcdef1234567890", detail);
    }
}
