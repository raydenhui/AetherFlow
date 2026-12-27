using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherFlow.Core.Model;

public enum WorkflowTriggerKind
{
    GameState,
    Interval,
    Chat,
    Hotkey
}

public enum TriggerConflictPolicy
{
    Skip,
    QueueOne,
    Preempt
}

/// <summary>
/// Declarative workflow-level automatic execution trigger persisted optionally on <see cref="WorkflowGraph"/>.
/// Keeps schemaVersion: 1 100% backwards compatible and preserves the single core.start invariant.
/// </summary>
public sealed record WorkflowTrigger
{
    public const int MinPollIntervalMs = 50;
    public const int MinGatewayDispatchPollIntervalMs = 1_000;
    public const int MinIntervalMs = 1_000;
    public const int MinCooldownMs = 500;

    public required string Id { get; init; }
    public WorkflowTriggerKind Kind { get; init; } = WorkflowTriggerKind.GameState;
    public bool Enabled { get; init; } = true;
    public string? Label { get; init; }

    // GameState / Interval guard
    public string? Condition { get; init; }
    public int PollIntervalMs { get; init; } = 250;
    public int HoldMs { get; init; } = 250;

    // Interval
    public int IntervalMs { get; init; } = 60_000;
    public bool OnlyWhenIdle { get; init; } = true;

    // Chat
    public List<string>? ChatTypes { get; init; }
    public string? ChatPattern { get; init; }
    public string? SenderFilter { get; init; }

    // Hotkey
    public string? Hotkey { get; init; }

    // Shared safety / execution policy
    public int CooldownMs { get; init; } = 5_000;
    public TriggerConflictPolicy ConflictPolicy { get; init; } = TriggerConflictPolicy.Skip;
    public Dictionary<string, WorkflowValue>? VariableOverrides { get; init; }

    public string ToTriggerSource() => Kind switch
    {
        WorkflowTriggerKind.GameState => "trigger:gamestate",
        WorkflowTriggerKind.Interval => "trigger:interval",
        WorkflowTriggerKind.Chat => "trigger:chat",
        WorkflowTriggerKind.Hotkey => "trigger:hotkey",
        _ => "trigger:gamestate"
    };
}

/// <summary>
/// Runtime context passed into <c>WorkflowRunner.StartAsync</c> when a trigger launches a workflow.
/// Populates <c>core.start</c>'s <c>trigger</c> output (<c>$trigger.*</c>) and <c>RunSummary</c>.
/// </summary>
public sealed record TriggerFireContext(
    string Source,
    string? TriggerId,
    WorkflowTriggerKind? Kind,
    DateTimeOffset FiredAtUtc,
    IReadOnlyDictionary<string, WorkflowValue> Payload)
{
    public WorkflowValue ToWorkflowValue()
    {
        var map = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["source"] = WorkflowValue.FromString(Source),
            ["triggerId"] = TriggerId is null ? WorkflowValue.Null : WorkflowValue.FromString(TriggerId),
            ["kind"] = Kind is null ? WorkflowValue.Null : WorkflowValue.FromString(Kind.Value.ToString().ToLowerInvariant()),
            ["firedAtUtc"] = WorkflowValue.FromString(FiredAtUtc.ToString("O"))
        };

        if (Payload is not null)
        {
            foreach (var (k, v) in Payload)
                map[k] = v;
        }

        return WorkflowValue.FromJson(WorkflowJson.Serialize(map));
    }
}

/// <summary>
/// Value-type compiled hotkey chord used in zero-allocation game-thread polling.
/// </summary>
public readonly record struct TriggerChord(
    bool Ctrl,
    bool Alt,
    bool Shift,
    int VirtualKey,
    string Normalized,
    bool IsFunctionKey)
{
    public bool IsReservedEmergencyStop => Ctrl && Shift && !Alt && VirtualKey == TriggerHotkeyParser.VkBack;
}

/// <summary>
/// Pre-compiled binding exposed via <see cref="Volatile.Read"/> for zero-allocation hotkey scanning
/// inside <c>IFramework.Update</c>.
/// </summary>
public readonly record struct ActiveHotkeyBinding(
    TriggerChord Chord,
    string WorkflowId,
    string TriggerId);

public readonly record struct ChatTriggerEvent(
    DateTimeOffset TimestampUtc,
    string ChatType,
    string Sender,
    string Message);

public readonly record struct HotkeyTriggerEvent(
    DateTimeOffset TimestampUtc,
    string WorkflowId,
    string TriggerId,
    string NormalizedChord);

public sealed record TriggerWorkflowStatus(
    string WorkflowId,
    string WorkflowName,
    bool TriggersEnabled,
    int TotalTriggers,
    int EnabledTriggers,
    DateTimeOffset? LastFiredAtUtc = null);

public sealed record TriggerStatusSnapshot(
    bool Armed,
    string? DisarmReason,
    int ArmedWorkflowCount,
    int ActiveTriggerCount,
    int QueuedCount,
    IReadOnlyList<TriggerWorkflowStatus> Workflows);

public sealed record TriggerFiredEvent(
    string WorkflowId,
    string WorkflowName,
    string TriggerId,
    string TriggerSource,
    WorkflowTriggerKind Kind,
    DateTimeOffset FiredAtUtc,
    string Outcome,
    string? Detail = null);

public interface ITriggerEngine
{
    event Action<TriggerStatusSnapshot>? StateChanged;
    event Action<TriggerFiredEvent>? TriggerFired;

    bool IsArmed { get; }
    bool HasActiveChatTriggers { get; }

    TriggerStatusSnapshot GetStatusSnapshot();
    ActiveHotkeyBinding[] GetActiveHotkeys();

    TriggerStatusSnapshot SetArmed(bool armed, string? reason = null);
    void Disarm(string reason);
    long RequestDisarmImmediate();
    void CompleteDisarm(string reason, long disarmToken);
    TriggerStatusSnapshot SetWorkflowEnabled(string workflowId, bool enabled);

    void EnqueueChatEvent(ChatTriggerEvent evt);
    void EnqueueHotkeyEvent(HotkeyTriggerEvent evt);
}

/// <summary>
/// Pure .NET hotkey chord parser (zero Windows/Dalamud dependencies) enforcing modifier rules
/// for non-function keys and rejecting the reserved Emergency Stop chord (<c>Ctrl+Shift+Backspace</c>).
/// </summary>
public static class TriggerHotkeyParser
{
    public const int VkBack = 0x08;
    public const int VkTab = 0x09;
    public const int VkReturn = 0x0D;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkPrior = 0x21;
    public const int VkNext = 0x22;
    public const int VkEnd = 0x23;
    public const int VkHome = 0x24;
    public const int VkLeft = 0x25;
    public const int VkUp = 0x26;
    public const int VkRight = 0x27;
    public const int VkDown = 0x28;
    public const int VkInsert = 0x2D;
    public const int VkDelete = 0x2E;

    public static bool TryParse(string? raw, out TriggerChord chord, out string? error, out bool isReservedEmergencyStop)
    {
        chord = default;
        error = null;
        isReservedEmergencyStop = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Hotkey cannot be empty.";
            return false;
        }

        var parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = "Hotkey cannot be empty.";
            return false;
        }

        bool ctrl = false, alt = false, shift = false;
        string? keyToken = null;

        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    ctrl = true;
                    break;
                case "ALT":
                    alt = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
                default:
                    if (keyToken is not null)
                    {
                        error = $"Hotkey '{raw}' specifies multiple non-modifier keys ('{keyToken}' and '{part}').";
                        return false;
                    }
                    keyToken = part;
                    break;
            }
        }

        if (keyToken is null)
        {
            error = $"Hotkey '{raw}' must include a non-modifier key.";
            return false;
        }

        if (!TryMapKeyToken(keyToken, out var vk, out var canonicalKey, out var isFunctionKey))
        {
            error = $"Unsupported hotkey key '{keyToken}'. Use A-Z, 0-9, F1-F12, or navigation keys.";
            return false;
        }

        var normalizedParts = new List<string>(4);
        if (ctrl) normalizedParts.Add("Ctrl");
        if (alt) normalizedParts.Add("Alt");
        if (shift) normalizedParts.Add("Shift");
        normalizedParts.Add(canonicalKey);
        var normalized = string.Join('+', normalizedParts);

        chord = new TriggerChord(ctrl, alt, shift, vk, normalized, isFunctionKey);

        if (chord.IsReservedEmergencyStop)
        {
            isReservedEmergencyStop = true;
            error = "Hotkey 'Ctrl+Shift+Backspace' is reserved for Emergency Stop.";
            return false;
        }

        if (!isFunctionKey && !ctrl && !alt && !shift)
        {
            error = $"Hotkey '{canonicalKey}' requires at least one modifier (Ctrl, Alt, or Shift). Only F1-F12 may be unbound.";
            return false;
        }

        return true;
    }

    private static bool TryMapKeyToken(string token, out int vk, out string canonical, out bool isFunctionKey)
    {
        vk = 0;
        canonical = string.Empty;
        isFunctionKey = false;

        var upper = token.Trim().ToUpperInvariant();
        if (upper.Length == 1)
        {
            var ch = upper[0];
            if (ch is >= 'A' and <= 'Z')
            {
                vk = ch;
                canonical = upper;
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                vk = ch;
                canonical = upper;
                return true;
            }
        }

        if (upper.StartsWith('F') && upper.Length is 2 or 3 &&
            int.TryParse(upper.AsSpan(1), out var fNum) && fNum is >= 1 and <= 12)
        {
            vk = 0x70 + (fNum - 1);
            canonical = $"F{fNum}";
            isFunctionKey = true;
            return true;
        }

        switch (upper)
        {
            case "BACK":
            case "BACKSPACE":
                vk = VkBack;
                canonical = "Backspace";
                return true;
            case "TAB":
                vk = VkTab;
                canonical = "Tab";
                return true;
            case "ENTER":
            case "RETURN":
                vk = VkReturn;
                canonical = "Enter";
                return true;
            case "ESC":
            case "ESCAPE":
                vk = VkEscape;
                canonical = "Escape";
                return true;
            case "SPACE":
                vk = VkSpace;
                canonical = "Space";
                return true;
            case "PAGEUP":
            case "PGUP":
                vk = VkPrior;
                canonical = "PageUp";
                return true;
            case "PAGEDOWN":
            case "PGDN":
                vk = VkNext;
                canonical = "PageDown";
                return true;
            case "END":
                vk = VkEnd;
                canonical = "End";
                return true;
            case "HOME":
                vk = VkHome;
                canonical = "Home";
                return true;
            case "LEFT":
                vk = VkLeft;
                canonical = "Left";
                return true;
            case "UP":
                vk = VkUp;
                canonical = "Up";
                return true;
            case "RIGHT":
                vk = VkRight;
                canonical = "Right";
                return true;
            case "DOWN":
                vk = VkDown;
                canonical = "Down";
                return true;
            case "INS":
            case "INSERT":
                vk = VkInsert;
                canonical = "Insert";
                return true;
            case "DEL":
            case "DELETE":
                vk = VkDelete;
                canonical = "Delete";
                return true;
            default:
                return false;
        }
    }
}
