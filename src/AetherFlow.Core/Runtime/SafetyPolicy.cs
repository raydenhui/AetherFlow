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
/// Tracks initial territory per run, ignores loading screens (IsBetweenAreas),
/// edge-latches the emergency stop hotkey, and returns a SafetyAction without side effects.
/// </summary>
public sealed class SafetyPolicy
{
    private uint? _runStartTerritory;
    private bool _hotkeyLatch;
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

        if (options.AbortOnLogout && !snapshot.IsLoggedIn)
            return SafetyAction.Stop("Safety Supervisor: player logged out");

        if (options.PauseOnDeath && snapshot.IsDead && runStatus == RunStatus.Running)
            return SafetyAction.Pause("Safety Supervisor: player unconscious");

        if (options.PauseOnZoneChange && snapshot.IsLoggedIn && !snapshot.IsBetweenAreas)
        {
            _runStartTerritory ??= snapshot.TerritoryType;
            if (snapshot.TerritoryType != _runStartTerritory.Value && runStatus == RunStatus.Running)
            {
                return SafetyAction.Pause(
                    $"Safety Supervisor: zone changed ({_runStartTerritory.Value} -> {snapshot.TerritoryType})");
            }
        }

        return SafetyAction.None;
    }

    public void Reset()
    {
        _runStartTerritory = null;
        _hotkeyLatch = false;
        _lastRunId = null;
    }
}
