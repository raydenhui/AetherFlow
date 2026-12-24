using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Runs in microseconds on IFramework.Update before anything else.
/// Cancels or pauses the off-thread WorkflowRunner immediately on logout, death,
/// unexpected zone transition, or global emergency-stop hotkey (Ctrl+Shift+Backspace).
/// </summary>
public sealed class GlobalSafetySupervisor
{
    private readonly Configuration _config;
    private readonly IKeyState _keyState;
    private readonly WorkflowRunner _runner;
    private uint? _runStartTerritory;
    private bool _hotkeyLatch;

    public GlobalSafetySupervisor(Configuration config, IKeyState keyState, WorkflowRunner runner)
    {
        _config = config;
        _keyState = keyState;
        _runner = runner;
    }

    public void Check(GameStateSnapshot snapshot)
    {
        var run = _runner.LatestSnapshot;
        var isActive = run.Status is RunStatus.Running or RunStatus.Paused;

        if (!isActive)
        {
            _runStartTerritory = null;
            _hotkeyLatch = false;
            return;
        }

        // Emergency stop hotkey: Ctrl + Shift + Backspace
        var ctrl = _keyState[VirtualKey.CONTROL];
        var shift = _keyState[VirtualKey.SHIFT];
        var back = _keyState[VirtualKey.BACK];
        if (ctrl && shift && back)
        {
            if (!_hotkeyLatch)
            {
                _hotkeyLatch = true;
                _runner.Stop("Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)");
            }
            return;
        }
        _hotkeyLatch = false;

        if (_config.AbortOnLogout && !snapshot.IsLoggedIn)
        {
            _runner.Stop("Safety Supervisor: player logged out");
            return;
        }

        if (_config.PauseOnDeath && snapshot.IsDead && run.Status == RunStatus.Running)
        {
            _runner.Pause("Safety Supervisor: player unconscious");
            return;
        }

        if (_config.PauseOnZoneChange && snapshot.IsLoggedIn && !snapshot.IsBetweenAreas)
        {
            _runStartTerritory ??= snapshot.TerritoryType;
            if (snapshot.TerritoryType != _runStartTerritory.Value && run.Status == RunStatus.Running)
            {
                _runner.Pause($"Safety Supervisor: zone changed ({_runStartTerritory.Value} -> {snapshot.TerritoryType})");
            }
        }
    }
}
