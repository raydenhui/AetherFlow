using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Thin IFramework.Update adapter over <see cref="SafetyPolicy"/>.
/// Reads live hotkey state and config flags, delegates state evaluation to SafetyPolicy,
/// and applies Stop or Pause to the off-thread WorkflowRunner.
/// </summary>
public sealed class GlobalSafetySupervisor
{
    private readonly Configuration _config;
    private readonly IKeyState _keyState;
    private readonly WorkflowRunner _runner;
    private readonly SafetyPolicy _policy = new();

    private SafetyPolicyOptions _cachedOptions;

    public GlobalSafetySupervisor(Configuration config, IKeyState keyState, WorkflowRunner runner)
    {
        _config = config;
        _keyState = keyState;
        _runner = runner;
        _cachedOptions = BuildOptions();
    }

    public void Check(GameStateSnapshot snapshot)
    {
        var run = _runner.LatestSnapshot;
        var hotkeyPressed = _keyState[VirtualKey.CONTROL] &&
                            _keyState[VirtualKey.SHIFT] &&
                            _keyState[VirtualKey.BACK];

        var options = GetOptions();
        var action = _policy.Evaluate(run.Status, snapshot, hotkeyPressed, options, run.RunId);

        switch (action.Kind)
        {
            case SafetyActionKind.Stop:
                _runner.Stop(action.Reason ?? "Safety Supervisor: stopped");
                break;

            case SafetyActionKind.Pause:
                _runner.Pause(action.Reason ?? "Safety Supervisor: paused");
                break;
        }
    }

    private SafetyPolicyOptions GetOptions()
    {
        if (_cachedOptions.AbortOnLogout != _config.AbortOnLogout ||
            _cachedOptions.PauseOnDeath != _config.PauseOnDeath ||
            _cachedOptions.PauseOnZoneChange != _config.PauseOnZoneChange)
        {
            _cachedOptions = BuildOptions();
        }

        return _cachedOptions;
    }

    private SafetyPolicyOptions BuildOptions() => new(
        AbortOnLogout: _config.AbortOnLogout,
        PauseOnDeath: _config.PauseOnDeath,
        PauseOnZoneChange: _config.PauseOnZoneChange);
}
