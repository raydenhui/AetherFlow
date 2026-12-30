using AetherFlow.Core.Model;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Minimal game-thread bridge feeding chat and hotkey events into the off-thread
/// <see cref="ITriggerEngine"/>. Performs zero expression evaluation, regex matching,
/// or per-frame heap allocations inside <c>IFramework.Update</c>.
/// </summary>
public sealed class TriggerEventPump : IDisposable
{
    private readonly IChatGui _chatGui;
    private readonly IKeyState _keyState;
    private readonly ITriggerEngine _engine;

    private ActiveHotkeyBinding[]? _lastBindings;
    private bool[] _latches = new bool[32];
    private int _disposed;

    public TriggerEventPump(IChatGui chatGui, IKeyState keyState, ITriggerEngine engine)
    {
        _chatGui = chatGui;
        _keyState = keyState;
        _engine = engine;

        _chatGui.ChatMessage += OnChatMessage;
    }

    public void TickHotkeys()
    {
        var bindings = _engine.GetActiveHotkeys();
        var count = bindings.Length;
        if (!ReferenceEquals(bindings, _lastBindings))
        {
            ClearLatches();
            _lastBindings = bindings;
        }

        if (count == 0)
        {
            ClearLatches();
            return;
        }

        if (_latches.Length < count)
            _latches = new bool[count];

        if (ImGui.GetIO().WantTextInput || IsGameTextInputActive())
        {
            Array.Clear(_latches, 0, count);
            return;
        }

        var ctrl = _keyState[VirtualKey.CONTROL];
        var alt = _keyState[VirtualKey.MENU];
        var shift = _keyState[VirtualKey.SHIFT];

        for (var i = 0; i < count; i++)
        {
            var binding = bindings[i];
            var chord = binding.Chord;
            var pressed = chord.Ctrl == ctrl &&
                          chord.Alt == alt &&
                          chord.Shift == shift &&
                          _keyState[(VirtualKey)chord.VirtualKey];

            if (pressed)
            {
                if (!_latches[i])
                {
                    _latches[i] = true;
                    _engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(
                        DateTimeOffset.UtcNow,
                        binding.WorkflowId,
                        binding.TriggerId,
                        chord.Normalized));
                }
            }
            else
            {
                _latches[i] = false;
            }
        }
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        // Fast path: single Volatile.Read check; zero work or allocations when disarmed or unused.
        if (!_engine.HasActiveChatTriggers)
            return;

        _engine.EnqueueChatEvent(new ChatTriggerEvent(
            DateTimeOffset.UtcNow,
            message.LogKind.ToString(),
            message.Sender.TextValue,
            message.Message.TextValue));
    }

    private void ClearLatches()
    {
        for (var i = 0; i < _latches.Length; i++)
            _latches[i] = false;
    }

    private static unsafe bool IsGameTextInputActive()
    {
        try
        {
            var atkModule = RaptureAtkModule.Instance();
            return atkModule != null && atkModule->AtkModule.IsTextInputActive();
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _chatGui.ChatMessage -= OnChatMessage;
    }
}
