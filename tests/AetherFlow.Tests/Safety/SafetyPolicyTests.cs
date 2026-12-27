using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class SafetyPolicyTests
{
    private static GameStateSnapshot OnlineSnapshot(
        uint territory = 962,
        bool isLoggedIn = true,
        bool isDead = false,
        bool isBetweenAreas = false,
        bool isInCutscene = false,
        bool isBoundByDuty = false,
        bool isDutyPopped = false) => new()
    {
        IsLoggedIn = isLoggedIn,
        IsDead = isDead,
        IsBetweenAreas = isBetweenAreas,
        IsInCutscene = isInCutscene,
        IsBoundByDuty = isBoundByDuty,
        IsDutyPopped = isDutyPopped,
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

    [Fact]
    public void CutscenePausesOnceStaysLatchedOnResumeAndRearmsWhenCutsceneEnds()
    {
        var policy = new SafetyPolicy();
        var enabled = new SafetyPolicyOptions(PauseOnCutscene: true);
        var disabled = new SafetyPolicyOptions(PauseOnCutscene: false);
        var normal = OnlineSnapshot(isInCutscene: false);
        var cutscene = OnlineSnapshot(isInCutscene: true);

        // Disabled option ignores cutscenes
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, cutscene, false, disabled, "r1").Kind);

        // Entering cutscene while Running triggers Pause once
        var pause = policy.Evaluate(RunStatus.Running, cutscene, false, enabled, "r1");
        Assert.Equal(SafetyActionKind.Pause, pause.Kind);
        Assert.Contains("cutscene", pause.Reason, StringComparison.OrdinalIgnoreCase);

        // While Paused -> None
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Paused, cutscene, false, enabled, "r1").Kind);

        // Resuming while STILL in cutscene does not immediately re-pause (edge-latched)
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, cutscene, false, enabled, "r1").Kind);

        // Cutscene ends -> latch re-arms
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, normal, false, enabled, "r1").Kind);

        // Next cutscene pauses again
        var pause2 = policy.Evaluate(RunStatus.Running, cutscene, false, enabled, "r1");
        Assert.Equal(SafetyActionKind.Pause, pause2.Kind);

        // New runId also re-arms latch cleanly
        var pauseNewRun = policy.Evaluate(RunStatus.Running, cutscene, false, enabled, "r2");
        Assert.Equal(SafetyActionKind.Pause, pauseNewRun.Kind);
    }

    [Fact]
    public void DutyPopPausesOnceStaysLatchedOnResumeAndRearmsWhenClosed()
    {
        var policy = new SafetyPolicy();
        var enabled = new SafetyPolicyOptions(PauseOnDutyPop: true);
        var disabled = new SafetyPolicyOptions(PauseOnDutyPop: false);
        var normal = OnlineSnapshot(isDutyPopped: false);
        var popped = OnlineSnapshot(isDutyPopped: true);

        // Disabled option ignores duty pop
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, popped, false, disabled, "r1").Kind);

        // Duty pop while Running triggers Pause once
        var pause = policy.Evaluate(RunStatus.Running, popped, false, enabled, "r1");
        Assert.Equal(SafetyActionKind.Pause, pause.Kind);
        Assert.Contains("Duty Finder", pause.Reason, StringComparison.OrdinalIgnoreCase);

        // Paused or resumed while still open stays latched
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Paused, popped, false, enabled, "r1").Kind);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, popped, false, enabled, "r1").Kind);

        // Popup closes -> latch re-arms
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, normal, false, enabled, "r1").Kind);

        // Subsequent Duty pop triggers Pause again
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, popped, false, enabled, "r1").Kind);
    }

    [Fact]
    public void IncomingTellSeedsAtRunStartPausesOnlyWhenEnabledAndReanchorsAcrossPauseResume()
    {
        var policy = new SafetyPolicy();
        var defaultOpts = new SafetyPolicyOptions(); // PauseOnTell defaults to false
        var tellOpts = new SafetyPolicyOptions(PauseOnTell: true);
        var snap = OnlineSnapshot();

        // Default is opt-in (false): tells do not pause
        Assert.False(defaultOpts.PauseOnTell);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r0", new SafetySignals(TellSeq: 5)).Kind);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r0", new SafetySignals(TellSeq: 6)).Kind);

        // New run seeds baseline to TellSeq=10 so pre-existing tells NEVER pause on first tick
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r1", new SafetySignals(TellSeq: 10)).Kind);

        // New tell arrives (11 > 10) -> Pause
        var pause = policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r1", new SafetySignals(TellSeq: 11));
        Assert.Equal(SafetyActionKind.Pause, pause.Kind);
        Assert.Contains("Tell", pause.Reason, StringComparison.OrdinalIgnoreCase);

        // Another tell arrives while Paused (12) -> re-anchors while Paused
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Paused, snap, false, tellOpts, "r1", new SafetySignals(TellSeq: 12)).Kind);

        // Resuming does NOT immediately re-pause on tell 11 or 12
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r1", new SafetySignals(TellSeq: 12)).Kind);

        // Subsequent tell (13 > 12) pauses again
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r1", new SafetySignals(TellSeq: 13)).Kind);

        // Starting a fresh runId with TellSeq=50 seeds baseline cleanly to 50
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r2", new SafetySignals(TellSeq: 50)).Kind);
        Assert.Equal(SafetyActionKind.Pause, policy.Evaluate(RunStatus.Running, snap, false, tellOpts, "r2", new SafetySignals(TellSeq: 51)).Kind);
    }

    [Fact]
    public void GmChatAbortsImmediatelyWhenRunningOrPausedAndSeedsBaselineAtRunStart()
    {
        var policy = new SafetyPolicy();
        var defaultOpts = new SafetyPolicyOptions(); // PauseOnGmChat defaults to true
        var disabledOpts = new SafetyPolicyOptions(PauseOnGmChat: false);
        var snap = OnlineSnapshot();

        Assert.True(defaultOpts.PauseOnGmChat);

        // Pre-existing GM counter (GmChatSeq=3) seeded at run start does not fire on tick 1
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r1", new SafetySignals(GmChatSeq: 3)).Kind);

        // New GM message while Running -> immediate Stop
        var stop1 = policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r1", new SafetySignals(GmChatSeq: 4));
        Assert.Equal(SafetyActionKind.Stop, stop1.Kind);
        Assert.Contains("GM chat", stop1.Reason, StringComparison.OrdinalIgnoreCase);

        // Same counter does not re-emit Stop
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r1", new SafetySignals(GmChatSeq: 4)).Kind);

        // New GM message while Paused ALSO triggers immediate Stop
        var stopWhilePaused = policy.Evaluate(RunStatus.Paused, snap, false, defaultOpts, "r1", new SafetySignals(GmChatSeq: 5));
        Assert.Equal(SafetyActionKind.Stop, stopWhilePaused.Kind);

        // Disabled option ignores GM messages and advances baseline
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, disabledOpts, "r1", new SafetySignals(GmChatSeq: 6)).Kind);
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, snap, false, defaultOpts, "r1", new SafetySignals(GmChatSeq: 6)).Kind);
    }

    [Fact]
    public void GmChatStopTakesPriorityOverPauseSignals()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions(PauseOnTell: true);

        // Seed run baseline
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, OnlineSnapshot(962), false, opts, "r1", new SafetySignals(1, 1)).Kind);

        // Simultaneous GM chat + death + cutscene + duty pop + tell + zone change -> GM chat Stop wins
        var worstPauseSnap = OnlineSnapshot(territory: 129, isDead: true, isInCutscene: true, isDutyPopped: true);
        var action = policy.Evaluate(RunStatus.Running, worstPauseSnap, false, opts, "r1", new SafetySignals(TellSeq: 2, GmChatSeq: 2));
        Assert.Equal(SafetyActionKind.Stop, action.Kind);
        Assert.Contains("GM chat", action.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("cutscene", "cutscene")]
    [InlineData("dutyPop", "Duty Finder")]
    [InlineData("tell", "Tell")]
    [InlineData("zoneChange", "962 -> 129")]
    public void LatchedDeath_StillEvaluatesSecondaryPauseGuardsWhenResumedWhileDead(string scenario, string expectedReasonFragment)
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions(PauseOnTell: true);
        var baselineSignals = new SafetySignals(TellSeq: 10);

        // Seed run baseline in territory 962
        Assert.Equal(
            SafetyActionKind.None,
            policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 962), false, opts, "r1", baselineSignals).Kind);

        // Initial death triggers Pause once and latches _deathLatch
        var deadSnap = OnlineSnapshot(territory: 962, isDead: true);
        var deathPause = policy.Evaluate(RunStatus.Running, deadSnap, false, opts, "r1", baselineSignals);
        Assert.Equal(SafetyActionKind.Pause, deathPause.Kind);
        Assert.Contains("unconscious", deathPause.Reason, StringComparison.OrdinalIgnoreCase);

        // Resuming while still dead with no new trigger stays latched (None)
        Assert.Equal(
            SafetyActionKind.None,
            policy.Evaluate(RunStatus.Running, deadSnap, false, opts, "r1", baselineSignals).Kind);

        // Secondary pause condition arriving while still dead MUST still trigger Pause
        var nextSnap = scenario switch
        {
            "cutscene" => OnlineSnapshot(territory: 962, isDead: true, isInCutscene: true),
            "dutyPop" => OnlineSnapshot(territory: 962, isDead: true, isDutyPopped: true),
            "zoneChange" => OnlineSnapshot(territory: 129, isDead: true),
            _ => deadSnap
        };
        var nextSignals = scenario == "tell"
            ? new SafetySignals(TellSeq: 11)
            : baselineSignals;

        var secondaryPause = policy.Evaluate(RunStatus.Running, nextSnap, false, opts, "r1", nextSignals);
        Assert.Equal(SafetyActionKind.Pause, secondaryPause.Kind);
        Assert.Contains(expectedReasonFragment, secondaryPause.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartingRunAlreadyDead_AnchorsTerritoryOnTickOneAndDetectsZoneChange(bool transitionWhilePaused)
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions(PauseOnDeath: true, PauseOnZoneChange: true);

        // Tick 1: start already dead in territory 962 -> pauses for death AND anchors 962
        var tick1 = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 962, isDead: true), false, opts, "r-dead");
        Assert.Equal(SafetyActionKind.Pause, tick1.Kind);
        Assert.Contains("unconscious", tick1.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(962u, policy.RunStartTerritory);

        if (transitionWhilePaused)
        {
            // Player Returns to Home Point while Paused (962 -> 129)
            Assert.Equal(
                SafetyActionKind.None,
                policy.Evaluate(RunStatus.Paused, OnlineSnapshot(territory: 129, isDead: false), false, opts, "r-dead").Kind);
            Assert.Equal(962u, policy.RunStartTerritory);

            // Resuming in 129 must detect the 962 -> 129 zone change
            var zonePause = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129, isDead: false), false, opts, "r-dead");
            Assert.Equal(SafetyActionKind.Pause, zonePause.Kind);
            Assert.Contains("962 -> 129", zonePause.Reason);
            Assert.Equal(129u, policy.RunStartTerritory);
        }
        else
        {
            // Next Running tick arrives in 129 while death is still latched -> must detect 962 -> 129
            var zonePause = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129, isDead: true), false, opts, "r-dead");
            Assert.Equal(SafetyActionKind.Pause, zonePause.Kind);
            Assert.Contains("962 -> 129", zonePause.Reason);
            Assert.Equal(129u, policy.RunStartTerritory);
        }
    }

    [Theory]
    [InlineData("cutscene", "cutscene")]
    [InlineData("dutyPop", "Duty Finder")]
    public void StartingRunAlreadyInCutsceneOrDutyPop_AnchorsTerritoryOnTickOneAndDetectsZoneChange(
        string initialTrigger,
        string expectedInitialReason)
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        var initialSnap = initialTrigger == "cutscene"
            ? OnlineSnapshot(territory: 962, isInCutscene: true)
            : OnlineSnapshot(territory: 962, isDutyPopped: true);

        var tick1 = policy.Evaluate(RunStatus.Running, initialSnap, false, opts, "r-start-pause");
        Assert.Equal(SafetyActionKind.Pause, tick1.Kind);
        Assert.Contains(expectedInitialReason, tick1.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(962u, policy.RunStartTerritory);

        // Cutscene / duty ends in territory 129 while Paused, then user resumes
        Assert.Equal(
            SafetyActionKind.None,
            policy.Evaluate(RunStatus.Paused, OnlineSnapshot(territory: 129), false, opts, "r-start-pause").Kind);

        var zonePause = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 129), false, opts, "r-start-pause");
        Assert.Equal(SafetyActionKind.Pause, zonePause.Kind);
        Assert.Contains("962 -> 129", zonePause.Reason);
        Assert.Equal(129u, policy.RunStartTerritory);
    }

    [Theory]
    [InlineData("cutscene", "cutscene")]
    [InlineData("dutyPop", "Duty Finder")]
    public void ClearingLowerPriorityConditionOnDeathPauseTick_RearmsLatchForSubsequentReentry(
        string lowerCondition,
        string expectedReasonFragment)
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        var activeLower = lowerCondition == "cutscene"
            ? OnlineSnapshot(territory: 962, isDead: false, isInCutscene: true)
            : OnlineSnapshot(territory: 962, isDead: false, isDutyPopped: true);

        // Tick 0: lower-priority condition fires Pause and latches
        var firstPause = policy.Evaluate(RunStatus.Running, activeLower, false, opts, "r-latch");
        Assert.Equal(SafetyActionKind.Pause, firstPause.Kind);
        Assert.Contains(expectedReasonFragment, firstPause.Reason, StringComparison.OrdinalIgnoreCase);

        // Tick 1: lower-priority condition clears on the exact tick Death fires Pause
        var deathTick = policy.Evaluate(RunStatus.Running, OnlineSnapshot(territory: 962, isDead: true), false, opts, "r-latch");
        Assert.Equal(SafetyActionKind.Pause, deathTick.Kind);
        Assert.Contains("unconscious", deathTick.Reason, StringComparison.OrdinalIgnoreCase);

        // Tick 2: user resumes while still dead and lower-priority condition re-enters -> MUST pause again
        var reentrySnap = lowerCondition == "cutscene"
            ? OnlineSnapshot(territory: 962, isDead: true, isInCutscene: true)
            : OnlineSnapshot(territory: 962, isDead: true, isDutyPopped: true);

        var reentryPause = policy.Evaluate(RunStatus.Running, reentrySnap, false, opts, "r-latch");
        Assert.Equal(SafetyActionKind.Pause, reentryPause.Kind);
        Assert.Contains(expectedReasonFragment, reentryPause.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClearingDeathOnHigherPriorityStopTick_RearmsDeathLatch()
    {
        var policy = new SafetyPolicy();
        var opts = new SafetyPolicyOptions();

        // Tick 0: death fires Pause and latches _deathLatch
        var death1 = policy.Evaluate(RunStatus.Running, OnlineSnapshot(962, isDead: true), false, opts, "r-gm", new SafetySignals(GmChatSeq: 1));
        Assert.Equal(SafetyActionKind.Pause, death1.Kind);

        // Tick 1: player revives (isDead=false) on the exact tick GM chat returns Stop early
        var gmStop = policy.Evaluate(RunStatus.Running, OnlineSnapshot(962, isDead: false), false, opts, "r-gm", new SafetySignals(GmChatSeq: 2));
        Assert.Equal(SafetyActionKind.Stop, gmStop.Kind);

        // Tick 2: if evaluation continues in the same run and player dies again, _deathLatch was cleared so Death pauses
        var death2 = policy.Evaluate(RunStatus.Running, OnlineSnapshot(962, isDead: true), false, opts, "r-gm", new SafetySignals(GmChatSeq: 2));
        Assert.Equal(SafetyActionKind.Pause, death2.Kind);
        Assert.Contains("unconscious", death2.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
