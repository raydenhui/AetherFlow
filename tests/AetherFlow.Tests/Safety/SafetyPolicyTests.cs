using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class SafetyPolicyTests
{
    private static GameStateSnapshot OnlineSnapshot(
        uint territory = 962,
        bool isLoggedIn = true,
        bool isDead = false,
        bool isBetweenAreas = false) => new()
    {
        IsLoggedIn = isLoggedIn,
        IsDead = isDead,
        IsBetweenAreas = isBetweenAreas,
        TerritoryType = territory
    };

    [Theory]
    [InlineData(RunStatus.Idle)]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Faulted)]
    [InlineData(RunStatus.Aborted)]
    public void InactiveRunStatusesReturnNoneAndResetState(RunStatus inactive)
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        // Prime baseline territory during an active run
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(962), false, opts, "r1").Kind);
        Assert.Equal(962u, policy.RunStartTerritory);

        // Transition to inactive must return None (even if hotkey is pressed) and clear baseline
        var action = policy.Evaluate(inactive, OnlineSnapshot(962, isLoggedIn: false, isDead: true), emergencyStopHotkeyPressed: true, opts);
        Assert.Equal(SafetyActionKind.None, action.Kind);
        Assert.Null(policy.RunStartTerritory);
    }

    [Fact]
    public void EmergencyStopHotkeyEdgeLatchesAndRearmsOnRelease()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();
        var snap = OnlineSnapshot();

        // First press triggers Stop
        var a1 = policy.Evaluate(RunStatus.Running, snap, emergencyStopHotkeyPressed: true, opts, "r1");
        Assert.Equal(SafetyActionKind.Stop, a1.Kind);
        Assert.Contains("Emergency Stop", a1.Reason);

        // Held down on subsequent frames returns None (latched)
        var a2 = policy.Evaluate(RunStatus.Running, snap, emergencyStopHotkeyPressed: true, opts, "r1");
        Assert.Equal(SafetyActionKind.None, a2.Kind);

        // Release re-arms latch
        var a3 = policy.Evaluate(RunStatus.Paused, snap, emergencyStopHotkeyPressed: false, opts, "r1");
        Assert.Equal(SafetyActionKind.None, a3.Kind);

        // Pressing again triggers Stop again (even when Paused)
        var a4 = policy.Evaluate(RunStatus.Paused, snap, emergencyStopHotkeyPressed: true, opts, "r1");
        Assert.Equal(SafetyActionKind.Stop, a4.Kind);
    }

    [Fact]
    public void LogoutAbortsOnlyWhenAbortOnLogoutEnabled()
    {
        var policy = new SafetyPolicy();
        var loggedOut = OnlineSnapshot(isLoggedIn: false);

        var disabled = policy.Evaluate(RunStatus.Running, loggedOut, false, new SafetyPolicyOptions(AbortOnLogout: false));
        Assert.Equal(SafetyActionKind.None, disabled.Kind);

        var enabled = policy.Evaluate(RunStatus.Running, loggedOut, false, new SafetyPolicyOptions(AbortOnLogout: true));
        Assert.Equal(SafetyActionKind.Stop, enabled.Kind);
        Assert.Contains("logged out", enabled.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeathPausesOnceWhenRunningAndRespectsOption()
    {
        var policy = new SafetyPolicy();
        var dead = OnlineSnapshot(isDead: true);

        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, dead, false, new SafetyPolicyOptions(PauseOnDeath: false)).Kind);

        var runningAction = policy.Evaluate(RunStatus.Running, dead, false, new SafetyPolicyOptions(PauseOnDeath: true));
        Assert.Equal(SafetyActionKind.Pause, runningAction.Kind);
        Assert.Contains("unconscious", runningAction.Reason, StringComparison.OrdinalIgnoreCase);

        // Already paused should not re-emit Pause every frame
        var pausedAction = policy.Evaluate(RunStatus.Paused, dead, false, new SafetyPolicyOptions(PauseOnDeath: true));
        Assert.Equal(SafetyActionKind.None, pausedAction.Kind);
    }

    [Fact]
    public void ZoneChangeIgnoresLoadingScreensCapturesBaselineAndResetsOnNewRunId()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        // Loading screen at start does NOT lock baseline territory
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 0, isBetweenAreas: true), false, opts, "run-1").Kind);
        Assert.Null(policy.RunStartTerritory);

        // First stable frame captures baseline territory 962
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 962), false, opts, "run-1").Kind);
        Assert.Equal(962u, policy.RunStartTerritory);

        // Loading screen during zone transition is ignored
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129, isBetweenAreas: true), false, opts, "run-1").Kind);

        // Arrived in new territory 129 -> Pause
        var zonePause = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129, isBetweenAreas: false), false, opts, "run-1");
        Assert.Equal(SafetyActionKind.Pause, zonePause.Kind);
        Assert.Contains("962 -> 129", zonePause.Reason);

        // Already paused in 129 -> None
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Paused, OnlineSnapshot(territory: 129), false, opts, "run-1").Kind);

        // New runId resets baseline to 129 so no false-positive pause occurs
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129), false, opts, "run-2").Kind);
        Assert.Equal(129u, policy.RunStartTerritory);

        // Explicit Reset clears state
        policy.Reset();
        Assert.Null(policy.RunStartTerritory);
    }

    [Fact]
    public void PriorityOrderPrefersHotkeyOverLogoutOverDeathOverZoneChange()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();
        policy.Evaluate(RunStatus.Running, OnlineSnapshot(962), false, opts, "r1");

        var worstSnap = OnlineSnapshot(territory: 129, isLoggedIn: false, isDead: true);

        // Hotkey wins over logout & death
        var hotkey = policy.Evaluate(RunStatus.Running, worstSnap, emergencyStopHotkeyPressed: true, opts, "r1");
        Assert.Equal(SafetyActionKind.Stop, hotkey.Kind);
        Assert.Contains("Emergency Stop", hotkey.Reason);

        // Release hotkey -> logout wins over death
        var logout = policy.Evaluate(RunStatus.Running, worstSnap, emergencyStopHotkeyPressed: false, opts, "r1");
        Assert.Equal(SafetyActionKind.Stop, logout.Kind);
        Assert.Contains("logged out", logout.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ZoneChangeIgnoresTerritoryZeroAndReanchorsAfterPauseSoResumeDoesNotLoop()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        // Transient TerritoryType == 0 before baseline must be ignored
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 0), false, opts, "r1").Kind);
        Assert.Null(policy.RunStartTerritory);

        // First non-zero territory anchors baseline cleanly without false pause
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 962), false, opts, "r1").Kind);
        Assert.Equal(962u, policy.RunStartTerritory);

        // Transient TerritoryType == 0 mid-run does not trigger false zone-change pause
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 0), false, opts, "r1").Kind);
        Assert.Equal(962u, policy.RunStartTerritory);

        // Real zone change 962 -> 129 pauses and re-anchors baseline to 129
        var pause1 = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129), false, opts, "r1");
        Assert.Equal(SafetyActionKind.Pause, pause1.Kind);
        Assert.Contains("962 -> 129", pause1.Reason);
        Assert.Equal(129u, policy.RunStartTerritory);

        // Resuming in zone 129 (same runId) must NOT infinitely re-pause
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129), false, opts, "r1").Kind);

        // Subsequent zone change 129 -> 130 pauses again and re-anchors to 130
        var pause2 = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 130), false, opts, "r1");
        Assert.Equal(SafetyActionKind.Pause, pause2.Kind);
        Assert.Contains("129 -> 130", pause2.Reason);
        Assert.Equal(130u, policy.RunStartTerritory);
    }

    [Fact]
    public void LogoutAndDeathEdgeLatchUntilRecoveredOrNewRun()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();
        var loggedOut = OnlineSnapshot(isLoggedIn: false);
        var dead = OnlineSnapshot(isDead: true);
        var healthy = OnlineSnapshot();

        // Logout fires Stop once, then latches None while still logged out
        Assert.Equal(SafetyActionKind.Stop, policy.Evaluate(RunStatus.Running, loggedOut, false, opts, "r1").Kind);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, loggedOut, false, opts, "r1").Kind);

        // Re-arms on IsLoggedIn == true
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, healthy, false, opts, "r1").Kind);
        Assert.Equal(SafetyActionKind.Stop, policy.Evaluate(RunStatus.Running, loggedOut, false, opts, "r1").Kind);

        // Re-arms on new runId even if still logged out
        Assert.Equal(SafetyActionKind.Stop, policy.Evaluate(RunStatus.Running, loggedOut, false, opts, "r2").Kind);

        // Death fires Pause once while Running, then latches None even if resumed while dead
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, dead, false, opts, "r3").Kind);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, dead, false, opts, "r3").Kind);

        // Re-arms on revive (!IsDead)
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, healthy, false, opts, "r3").Kind);
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, dead, false, opts, "r3").Kind);

        // Re-arms on Reset()
        policy.Reset();
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, dead, false, opts, "r3").Kind);
    }
}
