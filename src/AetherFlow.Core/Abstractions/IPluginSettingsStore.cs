using System.Net;
using AetherFlow.Core.Diagnostics;
using AetherFlow.Core.Localization;
using AetherFlow.Core.Model;
using AetherFlow.Core.Web;

namespace AetherFlow.Core.Abstractions;

/// <summary>
/// Unified snapshot of plugin host and studio settings synchronized across
/// the in-game ImGui UI and the embedded Web Studio over JSON-RPC.
/// </summary>
public sealed record PluginSettingsSnapshot
{
    public const int DefaultWebServerPort = 38412;
    public const int DefaultLanRemotePort = 38413;
    public const int MinWebServerPort = 1024;
    public const int MaxWebServerPort = 65535;
    public const int MinDefaultTimeoutMs = 0;
    public const int MaxDefaultTimeoutMs = 300_000;
    public const int MaxDefaultRetries = 20;
    public const int MinStuckWatchdogThreshold = 5;
    public const int MaxStuckWatchdogThreshold = 100;
    public const int MaxWatchedItems = WorkflowItemExtractor.MaxWatchedItems;
    public const int DefaultMaxExecutionHistoryRecords = 200;
    public const int MinExecutionHistoryRecords = 10;
    public const int MaxExecutionHistoryRecordsLimit = 1000;
    public const int DefaultMaxLogsPerRunRecord = 500;
    public const int MinLogsPerRunRecord = 50;
    public const int MaxLogsPerRunRecordLimit = 2000;

    public int WebServerPort { get; init; } = DefaultWebServerPort;
    public bool AutoStartWebServer { get; init; } = true;
    public bool AbortOnLogout { get; init; } = true;
    public bool PauseOnDeath { get; init; } = true;
    public bool PauseOnZoneChange { get; init; } = true;
    public bool PauseOnCutscene { get; init; } = true;
    public bool PauseOnDutyPop { get; init; } = true;
    public bool PauseOnTell { get; init; } = false;
    public bool PauseOnGmChat { get; init; } = true;
    public int StuckWatchdogThreshold { get; init; } = 0;
    public bool ShowMiniHudWhenRunning { get; init; } = false;
    public string EmergencyStopHotkey { get; init; } = "Ctrl+Shift+Backspace";
    public int DefaultNodeTimeoutMs { get; init; } = 10_000;
    public int DefaultMaxRetries { get; init; } = 0;
    public string Theme { get; init; } = "dark";
    public string Language { get; init; } = LocalizationCatalog.AutoLanguage;
    public string DefaultEdgeStyle { get; init; } = "bezier";
    public bool FloatLoopEdgesAboveNodes { get; init; } = true;
    public bool ShowEdgeArrows { get; init; } = true;
    public bool SnapToGrid { get; init; } = false;
    public bool AutoFitOnOpen { get; init; } = true;
    public bool ShowMinimap { get; init; } = true;
    public string CanvasWheelMode { get; init; } = "zoom";
    public string LogLevel { get; init; } = "INFO";
    public string SessionLogPath { get; init; } = string.Empty;
    public IReadOnlyList<uint> WatchedItemIds { get; init; } = [];
    public bool PersistExecutionHistory { get; init; } = true;
    public int MaxExecutionHistoryRecords { get; init; } = DefaultMaxExecutionHistoryRecords;
    public int MaxLogsPerRunRecord { get; init; } = DefaultMaxLogsPerRunRecord;
    public bool TriggersArmed { get; init; } = false;
    public bool DisarmTriggersOnEmergencyStop { get; init; } = true;
    public bool LanRemoteEnabled { get; init; } = false;
    public string LanRemoteBindAddress { get; init; } = string.Empty;
    public int LanRemotePort { get; init; } = DefaultLanRemotePort;
    public bool LanRemoteAllowTriggerArming { get; init; } = true;
    public bool LanRemoteAllowDebugStep { get; init; } = true;
    public bool LanRemotePersistPairedDevices { get; init; } = true;

    public static PluginSettingsSnapshot Default { get; } = new();

    public static int NormalizeStuckWatchdogThreshold(int value)
        => value <= 0 ? 0 : Math.Clamp(value, MinStuckWatchdogThreshold, MaxStuckWatchdogThreshold);

    public static PluginSettingsSnapshot Normalize(PluginSettingsSnapshot raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        var port = raw.WebServerPort == 0
            ? DefaultWebServerPort
            : Math.Clamp(raw.WebServerPort, MinWebServerPort, MaxWebServerPort);

        var lanPort = raw.LanRemotePort == 0
            ? DefaultLanRemotePort
            : Math.Clamp(raw.LanRemotePort, MinWebServerPort, MaxWebServerPort);
        if (lanPort == port)
            lanPort = lanPort < MaxWebServerPort ? lanPort + 1 : lanPort - 1;

        var lanBindAddress = string.Empty;
        var rawLanBind = raw.LanRemoteBindAddress?.Trim();
        if (!string.IsNullOrEmpty(rawLanBind) &&
            IPAddress.TryParse(rawLanBind, out var parsedLanIp) &&
            LanNetworkDiscovery.IsAllowedPrivateIpv4(parsedLanIp))
        {
            lanBindAddress = parsedLanIp.ToString();
        }

        var timeout = Math.Clamp(raw.DefaultNodeTimeoutMs, MinDefaultTimeoutMs, MaxDefaultTimeoutMs);
        var retries = Math.Clamp(raw.DefaultMaxRetries, 0, MaxDefaultRetries);
        var maxHistory = raw.MaxExecutionHistoryRecords <= 0
            ? DefaultMaxExecutionHistoryRecords
            : Math.Clamp(raw.MaxExecutionHistoryRecords, MinExecutionHistoryRecords, MaxExecutionHistoryRecordsLimit);
        var maxLogsPerRun = raw.MaxLogsPerRunRecord <= 0
            ? DefaultMaxLogsPerRunRecord
            : Math.Clamp(raw.MaxLogsPerRunRecord, MinLogsPerRunRecord, MaxLogsPerRunRecordLimit);
        var watchdogThreshold = NormalizeStuckWatchdogThreshold(raw.StuckWatchdogThreshold);

        var theme = string.Equals(raw.Theme, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";
        var language = LocalizationCatalog.NormalizeSetting(raw.Language);

        var edgeStyle = raw.DefaultEdgeStyle?.Trim().ToLowerInvariant() switch
        {
            "step" => "step",
            "straight" => "straight",
            _ => "bezier"
        };

        var wheelMode = raw.CanvasWheelMode?.Trim().ToLowerInvariant() switch
        {
            "auto" => "auto",
            "pan" => "pan",
            _ => "zoom"
        };

        var logLevel = LogLevelFilter.NormalizeMinimumLevel(raw.LogLevel);

        var hotkey = string.IsNullOrWhiteSpace(raw.EmergencyStopHotkey)
            ? "Ctrl+Shift+Backspace"
            : raw.EmergencyStopHotkey.Trim();

        var watchedItemIds = WorkflowItemExtractor.NormalizeItemIds(raw.WatchedItemIds, MaxWatchedItems);

        return raw with
        {
            WebServerPort = port,
            StuckWatchdogThreshold = watchdogThreshold,
            DefaultNodeTimeoutMs = timeout,
            DefaultMaxRetries = retries,
            Theme = theme,
            Language = language,
            DefaultEdgeStyle = edgeStyle,
            CanvasWheelMode = wheelMode,
            LogLevel = logLevel,
            EmergencyStopHotkey = hotkey,
            SessionLogPath = raw.SessionLogPath ?? string.Empty,
            WatchedItemIds = watchedItemIds,
            MaxExecutionHistoryRecords = maxHistory,
            MaxLogsPerRunRecord = maxLogsPerRun,
            LanRemoteBindAddress = lanBindAddress,
            LanRemotePort = lanPort
        };
    }
}

/// <summary>
/// Partial settings patch accepted over WebSocket JSON-RPC (`settings.update`).
/// Null properties keep their current values.
/// </summary>
public sealed record PluginSettingsUpdate
{
    public int? WebServerPort { get; init; }
    public bool? AutoStartWebServer { get; init; }
    public bool? AbortOnLogout { get; init; }
    public bool? PauseOnDeath { get; init; }
    public bool? PauseOnZoneChange { get; init; }
    public bool? PauseOnCutscene { get; init; }
    public bool? PauseOnDutyPop { get; init; }
    public bool? PauseOnTell { get; init; }
    public bool? PauseOnGmChat { get; init; }
    public int? StuckWatchdogThreshold { get; init; }
    public bool? ShowMiniHudWhenRunning { get; init; }
    public int? DefaultNodeTimeoutMs { get; init; }
    public int? DefaultMaxRetries { get; init; }
    public string? Theme { get; init; }
    public string? Language { get; init; }
    public string? DefaultEdgeStyle { get; init; }
    public bool? FloatLoopEdgesAboveNodes { get; init; }
    public bool? ShowEdgeArrows { get; init; }
    public bool? SnapToGrid { get; init; }
    public bool? AutoFitOnOpen { get; init; }
    public bool? ShowMinimap { get; init; }
    public string? CanvasWheelMode { get; init; }
    public string? LogLevel { get; init; }
    public IReadOnlyList<uint>? WatchedItemIds { get; init; }
    public bool? PersistExecutionHistory { get; init; }
    public int? MaxExecutionHistoryRecords { get; init; }
    public int? MaxLogsPerRunRecord { get; init; }
    public bool? TriggersArmed { get; init; }
    public bool? DisarmTriggersOnEmergencyStop { get; init; }
    public bool? LanRemoteEnabled { get; init; }
    public string? LanRemoteBindAddress { get; init; }
    public int? LanRemotePort { get; init; }
    public bool? LanRemoteAllowTriggerArming { get; init; }
    public bool? LanRemoteAllowDebugStep { get; init; }
    public bool? LanRemotePersistPairedDevices { get; init; }

    public PluginSettingsSnapshot ApplyTo(PluginSettingsSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);

        return PluginSettingsSnapshot.Normalize(current with
        {
            WebServerPort = WebServerPort ?? current.WebServerPort,
            AutoStartWebServer = AutoStartWebServer ?? current.AutoStartWebServer,
            AbortOnLogout = AbortOnLogout ?? current.AbortOnLogout,
            PauseOnDeath = PauseOnDeath ?? current.PauseOnDeath,
            PauseOnZoneChange = PauseOnZoneChange ?? current.PauseOnZoneChange,
            PauseOnCutscene = PauseOnCutscene ?? current.PauseOnCutscene,
            PauseOnDutyPop = PauseOnDutyPop ?? current.PauseOnDutyPop,
            PauseOnTell = PauseOnTell ?? current.PauseOnTell,
            PauseOnGmChat = PauseOnGmChat ?? current.PauseOnGmChat,
            StuckWatchdogThreshold = StuckWatchdogThreshold ?? current.StuckWatchdogThreshold,
            ShowMiniHudWhenRunning = ShowMiniHudWhenRunning ?? current.ShowMiniHudWhenRunning,
            DefaultNodeTimeoutMs = DefaultNodeTimeoutMs ?? current.DefaultNodeTimeoutMs,
            DefaultMaxRetries = DefaultMaxRetries ?? current.DefaultMaxRetries,
            Theme = Theme ?? current.Theme,
            Language = Language ?? current.Language,
            DefaultEdgeStyle = DefaultEdgeStyle ?? current.DefaultEdgeStyle,
            FloatLoopEdgesAboveNodes = FloatLoopEdgesAboveNodes ?? current.FloatLoopEdgesAboveNodes,
            ShowEdgeArrows = ShowEdgeArrows ?? current.ShowEdgeArrows,
            SnapToGrid = SnapToGrid ?? current.SnapToGrid,
            AutoFitOnOpen = AutoFitOnOpen ?? current.AutoFitOnOpen,
            ShowMinimap = ShowMinimap ?? current.ShowMinimap,
            CanvasWheelMode = CanvasWheelMode ?? current.CanvasWheelMode,
            LogLevel = LogLevel ?? current.LogLevel,
            WatchedItemIds = WatchedItemIds ?? current.WatchedItemIds,
            PersistExecutionHistory = PersistExecutionHistory ?? current.PersistExecutionHistory,
            MaxExecutionHistoryRecords = MaxExecutionHistoryRecords ?? current.MaxExecutionHistoryRecords,
            MaxLogsPerRunRecord = MaxLogsPerRunRecord ?? current.MaxLogsPerRunRecord,
            TriggersArmed = TriggersArmed ?? current.TriggersArmed,
            DisarmTriggersOnEmergencyStop = DisarmTriggersOnEmergencyStop ?? current.DisarmTriggersOnEmergencyStop,
            LanRemoteEnabled = LanRemoteEnabled ?? current.LanRemoteEnabled,
            LanRemoteBindAddress = LanRemoteBindAddress ?? current.LanRemoteBindAddress,
            LanRemotePort = LanRemotePort ?? current.LanRemotePort,
            LanRemoteAllowTriggerArming = LanRemoteAllowTriggerArming ?? current.LanRemoteAllowTriggerArming,
            LanRemoteAllowDebugStep = LanRemoteAllowDebugStep ?? current.LanRemoteAllowDebugStep,
            LanRemotePersistPairedDevices = LanRemotePersistPairedDevices ?? current.LanRemotePersistPairedDevices
        });
    }
}

/// <summary>
/// Abstracts reading and mutating persistent plugin settings so both LocalWebBridge
/// and the in-game ImGui UI stay synchronized without pulling Dalamud into Core.
/// </summary>
public interface IPluginSettingsStore
{
    event Action<PluginSettingsSnapshot>? SettingsChanged;

    PluginSettingsSnapshot GetSettings();

    PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update);

    PluginSettingsSnapshot ResetSettings();
}

/// <summary>
/// Thread-safe in-memory settings store used by offline tests and standalone Core hosts.
/// </summary>
public sealed class InMemoryPluginSettingsStore : IPluginSettingsStore
{
    private readonly object _gate = new();
    private PluginSettingsSnapshot _current;

    public InMemoryPluginSettingsStore(PluginSettingsSnapshot? initial = null)
    {
        _current = PluginSettingsSnapshot.Normalize(initial ?? PluginSettingsSnapshot.Default);
    }

    public event Action<PluginSettingsSnapshot>? SettingsChanged;

    public PluginSettingsSnapshot GetSettings() => Volatile.Read(ref _current);

    public PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        PluginSettingsSnapshot next;
        lock (_gate)
        {
            next = update.ApplyTo(_current);
            Volatile.Write(ref _current, next);
        }

        RaiseChanged(next);
        return next;
    }

    public PluginSettingsSnapshot ResetSettings()
    {
        PluginSettingsSnapshot next;
        lock (_gate)
        {
            next = PluginSettingsSnapshot.Default with { SessionLogPath = _current.SessionLogPath };
            Volatile.Write(ref _current, next);
        }

        RaiseChanged(next);
        return next;
    }

    private void RaiseChanged(PluginSettingsSnapshot snapshot)
    {
        var handlers = SettingsChanged;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<PluginSettingsSnapshot>)d)(snapshot); }
            catch { /* Isolate listener errors from settings updates. */ }
        }
    }
}
