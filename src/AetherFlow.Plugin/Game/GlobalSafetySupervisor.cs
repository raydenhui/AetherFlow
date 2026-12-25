using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Thin IFramework.Update adapter over <see cref="SafetyPolicy"/>.
/// Reads live hotkey state, lock-free chat safety counters (fed from <see cref="IChatGui.ChatMessage"/>),
/// and config flags, delegates state evaluation to SafetyPolicy, and applies Stop or Pause to the
/// off-thread WorkflowRunner.
/// </summary>
public sealed class GlobalSafetySupervisor : IDisposable
{
    private readonly Configuration _config;
    private readonly IKeyState _keyState;
    private readonly IChatGui _chatGui;
    private readonly WorkflowRunner _runner;
    private readonly Action<string>? _onEmergencyStop;
    private readonly SafetyPolicy _policy = new();

    private SafetyPolicyOptions _cachedOptions;
    private long _incomingTellSeq;
    private long _gmChatSeq;
    private bool _emergencyHotkeyLatch;
    private int _disposed;

    public GlobalSafetySupervisor(
        Configuration config,
        IKeyState keyState,
        IChatGui chatGui,
        WorkflowRunner runner,
        Action<string>? onEmergencyStop = null)
    {
        _config = config;
        _keyState = keyState;
        _chatGui = chatGui;
        _runner = runner;
        _onEmergencyStop = onEmergencyStop;
        _cachedOptions = BuildOptions();

        _chatGui.ChatMessage += OnChatMessage;
    }

    public void Check(GameStateSnapshot snapshot)
    {
        var run = _runner.LatestSnapshot;
        var hotkeyPressed = _keyState[VirtualKey.CONTROL] &&
                            _keyState[VirtualKey.SHIFT] &&
                            _keyState[VirtualKey.BACK];

        if (hotkeyPressed)
        {
            if (!_emergencyHotkeyLatch)
            {
                _emergencyHotkeyLatch = true;
                if (_config.DisarmTriggersOnEmergencyStop)
                    _onEmergencyStop?.Invoke("Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)");
            }
        }
        else
        {
            _emergencyHotkeyLatch = false;
        }

        var signals = new SafetySignals(
            TellSeq: Volatile.Read(ref _incomingTellSeq),
            GmChatSeq: Volatile.Read(ref _gmChatSeq));

        var options = GetOptions();
        var action = _policy.Evaluate(run.Status, snapshot, hotkeyPressed, options, run.RunId, signals);

        switch (action.Kind)
        {
            case SafetyActionKind.Stop:
                _runner.Stop(action.Reason ?? "Safety Supervisor: stopped");
                break;

            case SafetyActionKind.Pause:
                _runner.Pause(action.Reason ?? "Safety Supervisor: paused", logLevel: "WARN");
                break;
        }
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        // Strictly O(1) enum switch on the game thread with zero string parsing or allocations.
        switch (message.LogKind)
        {
            case XivChatType.TellIncoming:
                Interlocked.Increment(ref _incomingTellSeq);
                break;

            case XivChatType.GmTell:
            case XivChatType.GmSay:
            case XivChatType.GmShout:
            case XivChatType.GmYell:
                Interlocked.Increment(ref _gmChatSeq);
                break;
        }
    }

    private SafetyPolicyOptions GetOptions()
    {
        if (_cachedOptions.AbortOnLogout != _config.AbortOnLogout ||
            _cachedOptions.PauseOnDeath != _config.PauseOnDeath ||
            _cachedOptions.PauseOnZoneChange != _config.PauseOnZoneChange ||
            _cachedOptions.PauseOnCutscene != _config.PauseOnCutscene ||
            _cachedOptions.PauseOnDutyPop != _config.PauseOnDutyPop ||
            _cachedOptions.PauseOnTell != _config.PauseOnTell ||
            _cachedOptions.PauseOnGmChat != _config.PauseOnGmChat)
        {
            _cachedOptions = BuildOptions();
        }

        return _cachedOptions;
    }

    private SafetyPolicyOptions BuildOptions() => new(
        AbortOnLogout: _config.AbortOnLogout,
        PauseOnDeath: _config.PauseOnDeath,
        PauseOnZoneChange: _config.PauseOnZoneChange,
        PauseOnCutscene: _config.PauseOnCutscene,
        PauseOnDutyPop: _config.PauseOnDutyPop,
        PauseOnTell: _config.PauseOnTell,
        PauseOnGmChat: _config.PauseOnGmChat);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _chatGui.ChatMessage -= OnChatMessage;
    }
}
