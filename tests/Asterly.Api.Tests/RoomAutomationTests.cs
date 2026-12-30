using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

public class RoomAutomationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static RoomAutomationRoom Room(int heartbeat = 0, int stall = 10, int max = 3, int window = 6) =>
        new("MAFBot", heartbeat, "check the repo", stall, max, window);

    private static AutomationMessage Msg(string role, string content, int minutesAgo) =>
        new(role, content, Now.AddMinutes(-minutesAgo));

    [Fact]
    public void BusyRoomIsLeftAlone() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(), Now, runActive: true, [Msg("assistant", "x", 60)]));

    [Fact]
    public void RecentActivityIsNotAStall() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(), Now, false, [Msg("assistant", "working", 3)]));

    [Fact]
    public void IdleRoomWithUnfinishedWorkIsNudged() =>
        Assert.Equal(AutomationAction.Nudge, RoomAutomation.Decide(Room(), Now, false, [Msg("assistant", "NEXT: @Developer implement", 30)]));

    [Fact]
    public void IdleMarkerStopsNudging() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(), Now, false, [Msg("assistant", "IDLE: backlog empty", 120)]));

    [Fact]
    public void NeedsUserIsReportedNotNudged() =>
        Assert.Equal(AutomationAction.Blocked, RoomAutomation.Decide(Room(heartbeat: 5), Now, false, [Msg("assistant", "NEEDS-USER: paste the token", 120)]));

    [Fact]
    public void NudgeBudgetEscalatesToTheHuman()
    {
        var messages = new[]
        {
            Msg("user", "[watchdog] a", 15), Msg("assistant", "ok", 20), Msg("user", "[watchdog] b", 40),
            Msg("user", "[watchdog] c", 70), Msg("assistant", "step", 80)
        };
        // newest first: the last message is 15 minutes old and unanswered; three nudges already sit in the window.
        Assert.Equal(AutomationAction.NeedsAttention, RoomAutomation.Decide(Room(max: 3), Now, false, messages));
    }

    [Fact]
    public void OldNudgesOutsideTheWindowDoNotCount()
    {
        var messages = new[] { Msg("assistant", "step", 30), Msg("user", "[watchdog] old", 60 * 8) };
        Assert.Equal(AutomationAction.Nudge, RoomAutomation.Decide(Room(max: 1, window: 6), Now, false, messages));
    }

    [Fact]
    public void HeartbeatIsDueWhenNeverSentOrOldEnough()
    {
        Assert.Equal(AutomationAction.Heartbeat, RoomAutomation.Decide(Room(heartbeat: 30), Now, false, [Msg("assistant", "IDLE: nothing", 5)]));
        Assert.Equal(AutomationAction.Heartbeat, RoomAutomation.Decide(
            Room(heartbeat: 30), Now, false, [Msg("assistant", "IDLE: nothing", 5), Msg("user", "[heartbeat] check", 45)]));
    }

    [Fact]
    public void HeartbeatWaitsForItsInterval() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(
            Room(heartbeat: 30), Now, false, [Msg("assistant", "IDLE: nothing", 5), Msg("user", "[heartbeat] check", 10)]));

    // Issue #1061: a room created with the heartbeat on has no history to wait for, and the settings page promises it
    // "runs without waiting for a message". An empty transcript must not be read as "nothing to do".
    [Fact]
    public void AnEmptyRoomWithTheHeartbeatOnHeartbeats() =>
        Assert.Equal(AutomationAction.Heartbeat, RoomAutomation.Decide(Room(heartbeat: 30), Now, runActive: false, []));

    // The watchdog nags about unfinished work; with no messages there is none, so an empty room is left alone.
    [Fact]
    public void AnEmptyRoomWithOnlyTheWatchdogOnIsLeftAlone() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(heartbeat: 0, stall: 10), Now, runActive: false, []));

    // Unconfigured rooms (the override base is 0/0) reach this branch every tick; the heartbeat must stay the only
    // trigger, so a room with both jobs off is never given an LLM run just because it has no history.
    [Fact]
    public void AnEmptyRoomWithBothJobsOffIsLeftAlone() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(heartbeat: 0, stall: 0), Now, runActive: false, []));

    [Fact]
    public void AnEmptyRoomWithARunningRunIsLeftAlone() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(Room(heartbeat: 30), Now, runActive: true, []));

    [Fact]
    public void AnEmptyRoomDuringAnOutageIsLeftAlone() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(
            Room(heartbeat: 30), Now, runActive: false, [], endpointUnavailable: true));

    [Fact]
    public void OptionsReadRoomsAndDefaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Automation:Rooms:0:Name"] = "MAFBot",
            ["Automation:Rooms:0:HeartbeatMinutes"] = "30",
            ["Automation:Rooms:1:Name"] = " ",
        }).Build();

        var options = RoomAutomationOptions.Read(config);

        Assert.True(options.Enabled);
        var room = Assert.Single(options.Rooms);
        Assert.Equal(30, room.HeartbeatMinutes);
        Assert.Equal(10, room.StallMinutes);
        Assert.Equal(6, room.MaxNudgesPerWindow);
        Assert.Equal(RoomAutomationOptions.DefaultHeartbeatPrompt, room.HeartbeatPrompt);
    }

    // Issue 559: the master switch is independent of the room list. A default install lists no room, and a loop
    // that never started could never see the per-room switches the UI writes, so an empty list must still run.
    [Fact]
    public void NoRoomsStillRunTheLoopSoOverridesAreSeen() =>
        Assert.True(RoomAutomationOptions.Read(new ConfigurationBuilder().Build()).Enabled);

    [Fact]
    public void AnExplicitFalseSwitchDisablesTheLoopEvenWithRooms()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Automation:Enabled"] = "false",
            ["Automation:Rooms:0:Name"] = "MAFBot",
        }).Build();

        Assert.False(RoomAutomationOptions.Read(config).Enabled);
    }

    // Issue #205: an unreachable LLM endpoint is an outage, not a stall. While the room's endpoint is down the
    // automation must not post heartbeats or nudges and must not spend the nudge budget; it resumes by itself
    // once the endpoint answers again (state reused from LlmOutageRegistry).
    [Fact]
    public void OutageDoesNotNudge() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(
            Room(), Now, runActive: false, [Msg("assistant", "NEXT: @Developer implement", 30)], endpointUnavailable: true));

    [Fact]
    public void OutageDoesNotHeartbeat() =>
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(
            Room(heartbeat: 30), Now, runActive: false, [Msg("assistant", "IDLE: nothing", 5)], endpointUnavailable: true));

    [Fact]
    public void OutageKeepsTheNudgeBudgetIntact()
    {
        var messages = new[]
        {
            Msg("user", "[watchdog] a", 15), Msg("assistant", "ok", 20), Msg("user", "[watchdog] b", 40),
            Msg("user", "[watchdog] c", 70), Msg("assistant", "step", 80)
        };
        // Budget already spent but the endpoint is down: the room is not "stalling", so the human is not paged.
        Assert.Equal(AutomationAction.None, RoomAutomation.Decide(
            Room(max: 3), Now, runActive: false, messages, endpointUnavailable: true));
    }

    [Fact]
    public void NudgeResumesAfterTheOutage()
    {
        var messages = new[]
        {
            Msg("user", "[watchdog] a", 15), Msg("assistant", "ok", 20), Msg("user", "[watchdog] b", 40),
            Msg("user", "[watchdog] c", 70), Msg("assistant", "step", 80)
        };
        // Same state, healthy endpoint: exhaustion is still reported to the human.
        Assert.Equal(AutomationAction.NeedsAttention, RoomAutomation.Decide(
            Room(max: 3), Now, runActive: false, messages, endpointUnavailable: false));
    }

    [Fact]
    public void HeartbeatResumesAfterTheOutage() =>
        Assert.Equal(AutomationAction.Heartbeat, RoomAutomation.Decide(
            Room(heartbeat: 30), Now, runActive: false, [Msg("assistant", "IDLE: nothing", 5)], endpointUnavailable: false));

    [Fact]
    public void OutageStillReportsAUserBlockedRoom() =>
        Assert.Equal(AutomationAction.Blocked, RoomAutomation.Decide(
            Room(heartbeat: 5), Now, runActive: false, [Msg("assistant", "NEEDS-USER: paste the token", 120)], endpointUnavailable: true));

    // Issue 559: a per-room override sits on top of appsettings instead of replacing it, so a field nobody touched
    // keeps following the file and the room keeps picking up future edits there.
    [Fact]
    public void NoOverrideKeepsTheConfiguredRoomExactly() =>
        Assert.Equal(Room(), RoomAutomationOverride.Resolve(Room(), null));

    [Fact]
    public void ATurnedOffHeartbeatLeavesTheWatchdogAlone()
    {
        var resolved = RoomAutomationOverride.Resolve(Room(heartbeat: 30, stall: 10), new RoomAutomationOverride(false, null, null, null));

        Assert.Equal(0, resolved!.HeartbeatMinutes);
        Assert.Equal(10, resolved.StallMinutes);
    }

    [Fact]
    public void AChangedIntervalWinsOverTheConfiguredOne()
    {
        var resolved = RoomAutomationOverride.Resolve(Room(heartbeat: 30), new RoomAutomationOverride(null, 45, null, null));

        Assert.Equal(45, resolved!.HeartbeatMinutes);
        Assert.Equal(10, resolved.StallMinutes);
    }

    [Fact]
    public void AnIntervalIsIgnoredWhileItsSwitchIsOff()
    {
        var resolved = RoomAutomationOverride.Resolve(Room(heartbeat: 30), new RoomAutomationOverride(false, 90, false, 5));

        Assert.Equal(0, resolved!.HeartbeatMinutes);
        Assert.Equal(0, resolved.StallMinutes);
    }

    [Fact]
    public void TurningAJobOnInAnUnconfiguredRoomUsesTheDefaultInterval()
    {
        var resolved = RoomAutomationOverride.Resolve(configured: null, new RoomAutomationOverride(true, null, true, null));

        Assert.Equal(RoomAutomationOverride.DefaultHeartbeatMinutes, resolved!.HeartbeatMinutes);
        Assert.Equal(RoomAutomationOverride.DefaultStallMinutes, resolved.StallMinutes);
        Assert.Equal(RoomAutomationOptions.DefaultHeartbeatPrompt, resolved.HeartbeatPrompt);
    }

    [Fact]
    public void ARoomNeverConfiguredStaysOffUntilASwitchIsTurnedOn()
    {
        // Only the stall threshold was changed, so the heartbeat must not start by itself.
        var resolved = RoomAutomationOverride.Resolve(configured: null, new RoomAutomationOverride(null, null, null, 20));

        Assert.Equal(0, resolved!.HeartbeatMinutes);
        Assert.Equal(20, resolved.StallMinutes);
    }

    [Fact]
    public void ADamagedOrEmptyOverrideRowChangesNothing()
    {
        Assert.Null(RoomAutomationOverride.FromJson("{ not json"));
        Assert.Null(RoomAutomationOverride.FromJson("""{"heartbeatEnabled":null,"heartbeatMinutes":null,"watchdogEnabled":null,"stallMinutes":null}"""));
        Assert.Null(RoomAutomationOverride.FromJson(null));
        // An override that changes nothing serialises to nothing, so the room keeps following appsettings.
        Assert.Null(RoomAutomationOverride.FromJson(new RoomAutomationOverride(null, null, null, null).ToJson()));
    }

    [Fact]
    public void TheOverrideRoundTripsThroughItsJson()
    {
        var stored = new RoomAutomationOverride(true, 15, false, null);

        Assert.Equal(stored, RoomAutomationOverride.FromJson(stored.ToJson()));
    }

    [Fact]
    public void TheViewReportsEachJobByItsInterval()
    {
        Assert.Equal(new RoomAutomationView(true, 30, false, 0), RoomAutomationOverride.View(Room(heartbeat: 30, stall: 0)));
        Assert.Equal(new RoomAutomationView(false, 0, false, 0), RoomAutomationOverride.View(null));
    }

    [Fact]
    public void OverrideKeysCarryTheRoomIdAndNothingElse()
    {
        var roomId = Guid.NewGuid();

        Assert.Equal(roomId, RoomAutomationOverride.RoomIdFor(RoomAutomationOverride.KeyFor(roomId)));
        Assert.Null(RoomAutomationOverride.RoomIdFor("automation_override:not-a-guid"));
        Assert.Null(RoomAutomationOverride.RoomIdFor("turbo_mode"));
    }
}
