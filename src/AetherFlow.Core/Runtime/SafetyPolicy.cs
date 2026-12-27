using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Runtime;

public enum SafetyActionKind
{
    None,
    Pause,
    Stop
}

public readonly record struct SafetyAction(SafetyActionKind Kind, string? Reason = null, bool ForceDisarmTriggers = false)
{
    public static readonly SafetyAction None = new(SafetyActionKind.None);

    public static SafetyAction Pause(string reason) => new(SafetyActionKind.Pause, reason);

    public static SafetyAction Stop(string reason, bool forceDisarmTriggers = false)
        => new(SafetyActionKind.Stop, reason, forceDisarmTriggers);
}

public sealed record SafetyPolicyOptions(
    bool AbortOnLogout = true,
    bool PauseOnDeath = true,
    bool PauseOnZoneChange = true,
    bool PauseOnCutscene = true,
    bool PauseOnDutyPop = true,
    bool PauseOnTell = false,
    bool PauseOnGmChat = true);

public readonly record struct SafetySignals(long TellSeq = 0, long GmChatSeq = 0)
{
    public static readonly SafetySignals None = default;
}

/// <summary>
/// Pure, deterministic safety state-machine evaluated on each game tick.
/// Tracks initial territory per run (re-anchoring after zone-change pause and ignoring territory 0
/// and loading screens), edge-latches emergency stop hotkey, logout, death, cutscene, duty pop,
/// incoming Tell, and GM chat signals, and returns a SafetyAction without side effects.
/// </summary>
public sealed class SafetyPolicy
{
    private uint? _runStartTerritory;
    private bool _hotkeyLatch;
    private bool _logoutLatch;
    private bool _deathLatch;
    private bool _cutsceneLatch;
    private bool _dutyPopLatch;
    private long? _baselineTellSeq;
    private long? _baselineGmChatSeq;
    private string? _lastRunId;

    public uint? RunStartTerritory => _runStartTerritory;

    public SafetyAction Evaluate(
        RunStatus runStatus,
        GameStateSnapshot snapshot,
        bool emergencyStopHotkeyPressed,
        SafetyPolicyOptions options,
        string? runId = null,
        SafetySignals signals = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);

        var isActive = runStatus is RunStatus.Running or RunStatus.Paused;
        if (!isActive)
        {
            Reset();
            return SafetyAction.None;
        }

        if (runId is not null && !string.Equals(runId, _lastRunId, StringComparison.Ordinal))
        {
            _lastRunId = runId;
            _runStartTerritory = null;
            _logoutLatch = false;
            _deathLatch = false;
            _cutsceneLatch = false;
            _dutyPopLatch = false;
            _baselineTellSeq = signals.TellSeq;
            _baselineGmChatSeq = signals.GmChatSeq;
        }

        // Seed chat sequence baselines at run start so messages received before starting
        // a workflow never trigger a false pause or stop on the first tick.
        _baselineTellSeq ??= signals.TellSeq;
        _baselineGmChatSeq ??= signals.GmChatSeq;

        // Anchor initial territory before any early return so a Tick-1 pause (for example
        // starting already dead, in a cutscene, or with Duty Finder popped) still detects
        // a subsequent zone change.
        if (options.PauseOnZoneChange &&
            snapshot.IsLoggedIn &&
            !snapshot.IsBetweenAreas &&
            snapshot.TerritoryType != 0)
        {
            _runStartTerritory ??= snapshot.TerritoryType;
        }

        // Clear false-condition edge latches unconditionally before the priority chain
        // can return early, so lower-priority guards always re-arm when their condition clears.
        if (!emergencyStopHotkeyPressed) _hotkeyLatch = false;
        if (snapshot.IsLoggedIn) _logoutLatch = false;
        if (!snapshot.IsDead) _deathLatch = false;
        if (!snapshot.IsInCutscene) _cutsceneLatch = false;
        if (!snapshot.IsDutyPopped) _dutyPopLatch = false;

        // Emergency stop hotkey edge-latch: triggers once per press and re-arms on release.
        if (emergencyStopHotkeyPressed)
        {
            if (!_hotkeyLatch)
            {
                _hotkeyLatch = true;
                return SafetyAction.Stop("Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)");
            }
            return SafetyAction.None;
        }

        // Logout edge-latch: fires Stop once until player logs back in, a new run starts, or Reset() is called.
        if (!snapshot.IsLoggedIn && options.AbortOnLogout)
        {
            if (!_logoutLatch)
            {
                _logoutLatch = true;
                return SafetyAction.Stop("Safety Supervisor: player logged out");
            }
            return SafetyAction.None;
        }

        // GM chat: immediate Stop (even while paused) and force-disarm triggers for maximum safety.
        if (options.PauseOnGmChat)
        {
            if (signals.GmChatSeq > _baselineGmChatSeq.Value)
            {
                _baselineGmChatSeq = signals.GmChatSeq;
                return SafetyAction.Stop("Safety Supervisor: GM chat message detected", forceDisarmTriggers: true);
            }
            if (signals.GmChatSeq < _baselineGmChatSeq.Value)
                _baselineGmChatSeq = signals.GmChatSeq;
        }
        else
        {
            _baselineGmChatSeq = signals.GmChatSeq;
        }

        // Death edge-latch: fires Pause once while Running until player revives, a new run starts, or Reset() is called.
        if (snapshot.IsDead && options.PauseOnDeath && runStatus == RunStatus.Running)
        {
            if (!_deathLatch)
            {
                _deathLatch = true;
                return SafetyAction.Pause("Safety Supervisor: player unconscious");
            }
        }

        // Cutscene edge-latch: pauses once when entering a cutscene; stays latched on resume until cutscene ends.
        if (snapshot.IsInCutscene && options.PauseOnCutscene && runStatus == RunStatus.Running)
        {
            if (!_cutsceneLatch)
            {
                _cutsceneLatch = true;
                return SafetyAction.Pause("Safety Supervisor: cutscene started");
            }
        }

        // Duty Finder pop edge-latch: pauses once when ContentsFinderConfirm opens; re-arms when it closes.
        if (snapshot.IsDutyPopped && options.PauseOnDutyPop && runStatus == RunStatus.Running)
        {
            if (!_dutyPopLatch)
            {
                _dutyPopLatch = true;
                return SafetyAction.Pause("Safety Supervisor: Duty Finder ready (ContentsFinderConfirm)");
            }
        }

        // Incoming Tell (opt-in): pauses on new incoming Tell while Running, and re-anchors while Paused
        // or disabled so resuming does not immediately re-pause on already-seen messages.
        if (!options.PauseOnTell || runStatus == RunStatus.Paused)
        {
            _baselineTellSeq = signals.TellSeq;
        }
        else if (signals.TellSeq > _baselineTellSeq.Value)
        {
            _baselineTellSeq = signals.TellSeq;
            return SafetyAction.Pause("Safety Supervisor: incoming Tell received");
        }
        else if (signals.TellSeq < _baselineTellSeq.Value)
        {
            _baselineTellSeq = signals.TellSeq;
        }

        // Zone change: ignore loading screens and transient TerritoryType == 0; re-anchor after firing Pause
        // so resuming in the new zone does not infinitely re-pause.
        if (options.PauseOnZoneChange &&
            snapshot.IsLoggedIn &&
            !snapshot.IsBetweenAreas &&
            snapshot.TerritoryType != 0 &&
            _runStartTerritory.HasValue &&
            snapshot.TerritoryType != _runStartTerritory.Value &&
            runStatus == RunStatus.Running)
        {
            var previousTerritory = _runStartTerritory.Value;
            _runStartTerritory = snapshot.TerritoryType;
            return SafetyAction.Pause(
                $"Safety Supervisor: zone changed ({previousTerritory} -> {snapshot.TerritoryType})");
        }

        return SafetyAction.None;
    }

    public void Reset()
    {
        _runStartTerritory = null;
        _hotkeyLatch = false;
        _logoutLatch = false;
        _deathLatch = false;
        _cutsceneLatch = false;
        _dutyPopLatch = false;
        _baselineTellSeq = null;
        _baselineGmChatSeq = null;
        _lastRunId = null;
    }
}
