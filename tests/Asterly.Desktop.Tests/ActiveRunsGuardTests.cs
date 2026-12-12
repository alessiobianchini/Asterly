namespace Asterly.Desktop.Tests;

/// <summary>Issue 303: Exit and Update must name the active runs they are about to cancel, and stay silent when there are none.</summary>
public sealed class ActiveRunsGuardTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void WithoutActiveRunsThereIsNothingToConfirm(int runs)
    {
        Assert.Null(ActiveRunsGuard.ConfirmationMessage(runs, "Exit"));
    }

    [Fact]
    public void OneRunIsNamedInTheSingular()
    {
        Assert.Equal("1 bot run is still active. Exit and cancel it?", ActiveRunsGuard.ConfirmationMessage(1, "Exit"));
    }

    [Fact]
    public void SeveralRunsAreCountedAndTheActionIsNamed()
    {
        Assert.Equal("3 bot runs are still active. Install the update and cancel them?", ActiveRunsGuard.ConfirmationMessage(3, "Install the update"));
    }
}
