using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue #209: Asterly stopped on its own and nobody noticed (the team lost 70+ minutes). The restart decision must
/// be a pure function so it can be tested without a process, and it must never fight a deliberate Exit.
/// </summary>
public class RestartPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int minutesAgo) => Now.AddMinutes(-minutesAgo);

    private static DateTimeOffset At(int minutesAgo, int secondsAgo) =>
        Now.AddMinutes(-minutesAgo).AddSeconds(-secondsAgo);

    [Fact]
    public void UnexpectedExitRestartsWhenNothingWasTriedYet() =>
        Assert.True(RestartPolicy.ShouldRestart(Now, [], deliberateExit: false));

    [Fact]
    public void DeliberateExitNeverRestarts() =>
        Assert.False(RestartPolicy.ShouldRestart(Now, [], deliberateExit: true));

    [Fact]
    public void DeliberateExitWinsOverRecentCrashes() =>
        Assert.False(RestartPolicy.ShouldRestart(Now, [At(1), At(2)], deliberateExit: true));

    [Fact]
    public void CrashLoopIsCappedInsideTheWindow() =>
        Assert.False(RestartPolicy.ShouldRestart(Now, [At(1), At(3), At(5)], deliberateExit: false));

    [Fact]
    public void AttemptsOutsideTheWindowAreForgotten() =>
        Assert.True(RestartPolicy.ShouldRestart(Now, [At(11), At(20), At(30)], deliberateExit: false));

    [Fact]
    public void ExactlyTheCapEndsTheWindowSliding() =>
        // Two of the three attempts are older than the window: the third restart is allowed again.
        Assert.True(RestartPolicy.ShouldRestart(Now, [At(2), At(9), At(40)], deliberateExit: false));

    [Fact]
    public void FutureTimestampsAreNotCountedAsAttempts() =>
        Assert.True(RestartPolicy.ShouldRestart(Now, [At(-60)], deliberateExit: false));

    [Fact]
    public void AttemptExactlyAtTheWindowEdgeHasExpired() =>
        // The window is half-open: an attempt 10 minutes old is outside a 10-minute window, so the cap resets.
        Assert.True(RestartPolicy.ShouldRestart(Now, [At(10)], deliberateExit: false));

    [Fact]
    public void CountAttemptsInWindowEdgesAreHalfOpen()
    {
        Assert.Equal(0, RestartPolicy.CountAttemptsInWindow(Now, [At(10)], TimeSpan.FromMinutes(10)));
        Assert.Equal(1, RestartPolicy.CountAttemptsInWindow(Now, [At(9, 59)], TimeSpan.FromMinutes(10)));
        // An attempt stamped at exactly "now" is counted: it is the restart that just happened.
        Assert.Equal(1, RestartPolicy.CountAttemptsInWindow(Now, [Now], TimeSpan.FromMinutes(10)));
        Assert.Equal(0, RestartPolicy.CountAttemptsInWindow(Now, [Now.AddSeconds(1)], TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void ZeroCapDisablesAutomaticRestarts() =>
        Assert.False(RestartPolicy.ShouldRestart(Now, [], deliberateExit: false, maxRestarts: 0));

    [Fact]
    public void CustomWindowIsHonoured() =>
        Assert.False(RestartPolicy.ShouldRestart(
            Now, [At(1), At(3), At(5)], deliberateExit: false, maxRestarts: 3, window: TimeSpan.FromMinutes(30)));

    [Fact]
    public void DefaultsAreEnabledThreeAttemptsInTenMinutes()
    {
        var options = RestartPolicyOptions.Read(null);

        Assert.True(options.Enabled);
        Assert.Equal(3, options.MaxRestarts);
        Assert.Equal(TimeSpan.FromMinutes(10), options.Window);
    }

    [Fact]
    public void ConfiguredValuesAreReadAndNonPositiveValuesIgnored()
    {
        var options = RestartPolicyOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Resilience:AutoRestart:Enabled"] = "false",
                ["Resilience:AutoRestart:MaxRestarts"] = "7",
                ["Resilience:AutoRestart:WindowMinutes"] = "0",
            }).Build());

        Assert.False(options.Enabled);
        Assert.Equal(7, options.MaxRestarts);
        Assert.Equal(TimeSpan.FromMinutes(10), options.Window);
    }

    [Fact]
    public void DisabledOptionsSuppressTheRestartEvenOnACleanCrash()
    {
        var options = new RestartPolicyOptions(false, 3, TimeSpan.FromMinutes(10));

        Assert.False(options.ShouldRestart(Now, [], deliberateExit: false));
    }
}
