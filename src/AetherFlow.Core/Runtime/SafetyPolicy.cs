using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Runtime;

public enum SafetyActionKind
{
    None,
    Pause,
    Stop
}

public readonly record struct SafetyAction(SafetyActionKind Kind, string? Reason = null)
{
    public static readonly SafetyAction None = new(SafetyActionKind.None);

    public static SafetyAction Pause(string reason) => new(SafetyActionKind.Pause, reason);

    public static SafetyAction Stop(string reason) => new(SafetyActionKind.Stop, reason);
}

public sealed record SafetyPolicyOptions(
    bool AbortOnLogout = true,
    bool PauseOnDeath = true,
    bool PauseOnZoneChange = true);

/// <summary>
/// Pure, deterministic safety state-machine evaluated on each game tick.
/// Tracks initial territory per run (re-anchoring after zone-change pause and ignoring territory 0
/// and loading screens), edge-latches emergency stop hotkey, logout, and death, and returns a
/// SafetyAction without side effects.
/// </summary>
public sealed class SafetyPolicy
{
    private uint? _runStartTerritory;
    private bool _hotkeyLatch;
    private bool _logoutLatch;
    private bool _deathLatch;
    private string? _lastRunId;

    public uint? RunStartTerritory => _runStartTerritory;

    public SafetyAction Evaluate(
        RunStatus runStatus,
        GameStateSnapshot snapshot,
        bool emergencyStopHotkeyPressed,
        SafetyPolicyOptions options,
        string? runId = null)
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
        }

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
        _hotkeyLatch = false;

        // Logout edge-latch: fires Stop once until player logs back in, a new run starts, or Reset() is called.
        if (snapshot.IsLoggedIn)
        {
            _logoutLatch = false;
        }
        else if (options.AbortOnLogout)
        {
            if (!_logoutLatch)
            {
                _logoutLatch = true;
                return SafetyAction.Stop("Safety Supervisor: player logged out");
            }
            return SafetyAction.None;
        }

        // Death edge-latch: fires Pause once while Running until player revives, a new run starts, or Reset() is called.
        if (!snapshot.IsDead)
        {
            _deathLatch = false;
        }
        else if (options.PauseOnDeath && runStatus == RunStatus.Running)
        {
            if (!_deathLatch)
            {
                _deathLatch = true;
                return SafetyAction.Pause("Safety Supervisor: player unconscious");
            }
            return SafetyAction.None;
        }

        // Zone change: ignore loading screens and transient TerritoryType == 0; re-anchor after firing Pause
        // so resuming in the new zone does not infinitely re-pause.
        if (options.PauseOnZoneChange &&
            snapshot.IsLoggedIn &&
            !snapshot.IsBetweenAreas &&
            snapshot.TerritoryType != 0)
        {
            _runStartTerritory ??= snapshot.TerritoryType;
            if (snapshot.TerritoryType != _runStartTerritory.Value && runStatus == RunStatus.Running)
            {
                var previousTerritory = _runStartTerritory.Value;
                _runStartTerritory = snapshot.TerritoryType;
                return SafetyAction.Pause(
                    $"Safety Supervisor: zone changed ({previousTerritory} -> {snapshot.TerritoryType})");
            }
        }

        return SafetyAction.None;
    }

    public void Reset()
    {
        _runStartTerritory = null;
        _hotkeyLatch = false;
        _logoutLatch = false;
        _deathLatch = false;
        _lastRunId = null;
    }
}
