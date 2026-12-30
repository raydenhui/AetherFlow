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
    private readonly IPluginSettingsStore _settings;
    private readonly IKeyState _keyState;
    private readonly IChatGui _chatGui;
    private readonly WorkflowRunner _runner;
    private readonly EmergencyStopCoordinator _emergencyStop;
    private readonly SafetyPolicy _policy = new();

    private SafetyPolicyOptions _cachedOptions;
    private long _incomingTellSeq;
    private long _gmChatSeq;
    private bool _emergencyHotkeyLatch;
    private int _disposed;

    public GlobalSafetySupervisor(
        IPluginSettingsStore settings,
        IKeyState keyState,
        IChatGui chatGui,
        WorkflowRunner runner,
        EmergencyStopCoordinator emergencyStop)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _keyState = keyState;
        _chatGui = chatGui;
        _runner = runner;
        _emergencyStop = emergencyStop ?? throw new ArgumentNullException(nameof(emergencyStop));
        _cachedOptions = BuildOptions(_settings.GetSettings());

        _chatGui.ChatMessage += OnChatMessage;
    }

    public void Check(GameStateSnapshot snapshot)
    {
        var run = _runner.LatestSnapshot;
        var hotkeyPressed = _keyState[VirtualKey.CONTROL] &&
                            _keyState[VirtualKey.SHIFT] &&
                            _keyState[VirtualKey.BACK];

        var signals = new SafetySignals(
            TellSeq: Volatile.Read(ref _incomingTellSeq),
            GmChatSeq: Volatile.Read(ref _gmChatSeq));

        var options = GetOptions();
        var action = _policy.Evaluate(run.Status, snapshot, hotkeyPressed, options, run.RunId, signals);

        switch (action.Kind)
        {
            case SafetyActionKind.Stop:
                if (hotkeyPressed)
                    _emergencyHotkeyLatch = true;
                _emergencyStop.Trigger(
                    action.Reason ?? "Safety Supervisor: stopped",
                    forceDisarmTriggers: action.ForceDisarmTriggers);
                break;

            case SafetyActionKind.Pause:
                _runner.Pause(action.Reason ?? "Safety Supervisor: paused", logLevel: "WARN", forceLog: true);
                break;
        }

        if (hotkeyPressed)
        {
            if (!_emergencyHotkeyLatch)
            {
                _emergencyHotkeyLatch = true;
                _emergencyStop.Trigger("Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)");
            }
        }
        else
        {
            _emergencyHotkeyLatch = false;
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
        var snap = _settings.GetSettings();
        if (_cachedOptions.AbortOnLogout != snap.AbortOnLogout ||
            _cachedOptions.PauseOnDeath != snap.PauseOnDeath ||
            _cachedOptions.PauseOnZoneChange != snap.PauseOnZoneChange ||
            _cachedOptions.PauseOnCutscene != snap.PauseOnCutscene ||
            _cachedOptions.PauseOnDutyPop != snap.PauseOnDutyPop ||
            _cachedOptions.PauseOnTell != snap.PauseOnTell ||
            _cachedOptions.PauseOnGmChat != snap.PauseOnGmChat)
        {
            _cachedOptions = BuildOptions(snap);
        }

        return _cachedOptions;
    }

    private static SafetyPolicyOptions BuildOptions(PluginSettingsSnapshot snap) => new(
        AbortOnLogout: snap.AbortOnLogout,
        PauseOnDeath: snap.PauseOnDeath,
        PauseOnZoneChange: snap.PauseOnZoneChange,
        PauseOnCutscene: snap.PauseOnCutscene,
        PauseOnDutyPop: snap.PauseOnDutyPop,
        PauseOnTell: snap.PauseOnTell,
        PauseOnGmChat: snap.PauseOnGmChat);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _chatGui.ChatMessage -= OnChatMessage;
    }
}
