namespace Asterly.Desktop.Tests;

/// <summary>Issue 433: ASTERLY_* variables win over the MAFBOT_* ones, which keep working with one deprecation line.</summary>
[Collection("EnvironmentVariables")]
public sealed class EnvironmentNamesTests : IDisposable
{
    private const string New = "ASTERLY_TEST_VALUE";
    private const string Old = "MAFBOT_TEST_VALUE";

    public EnvironmentNamesTests()
    {
        Environment.SetEnvironmentVariable(New, null);
        Environment.SetEnvironmentVariable(Old, null);
        EnvironmentNames.ResetDeprecationNotices();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(New, null);
        Environment.SetEnvironmentVariable(Old, null);
    }

    [Fact]
    public void TheNewNameWinsAndNothingIsLogged()
    {
        Environment.SetEnvironmentVariable(New, "new");
        Environment.SetEnvironmentVariable(Old, "old");
        var log = new List<string>();

        Assert.Equal("new", EnvironmentNames.Read(New, Old, log.Add));
        Assert.Empty(log);
    }

    [Fact]
    public void TheOldNameStillWorksAndIsReportedOnlyOnce()
    {
        Environment.SetEnvironmentVariable(Old, "s3cr3t-value");
        var log = new List<string>();

        Assert.Equal("s3cr3t-value", EnvironmentNames.Read(New, Old, log.Add));
        Assert.Equal("s3cr3t-value", EnvironmentNames.Read(New, Old, log.Add));

        var line = Assert.Single(log);
        Assert.Contains(Old, line);
        Assert.Contains(New, line);
        Assert.DoesNotContain("s3cr3t-value", line, StringComparison.Ordinal);
    }

    [Fact]
    public void NeitherSetGivesNull()
    {
        Assert.Null(EnvironmentNames.Read(New, Old, _ => Assert.Fail("nothing to report")));
    }
}
