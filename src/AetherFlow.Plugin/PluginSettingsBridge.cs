using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Storage;

namespace AetherFlow.Plugin;

/// <summary>
/// Thread-safe bridge between Dalamud's <see cref="Configuration"/> and <see cref="IPluginSettingsStore"/>
/// so changes made in the in-game ImGui UI or the Web Studio apply immediately in memory,
/// persist asynchronously off the game thread without blocking readers, and broadcast live.
/// </summary>
public sealed class PluginSettingsBridge : IPluginSettingsStore, IDisposable
{
    private readonly Configuration _config;
    private readonly string _sessionLogPath;
    private readonly object _gate = new();
    private readonly CoalescedAsyncSaver _saver;
    private PluginSettingsSnapshot _latestSnapshot;
    private string? _selectedWorkflowId;

    public PluginSettingsBridge(Configuration config, string? sessionLogPath, Action? saveAction = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _sessionLogPath = sessionLogPath ?? string.Empty;
        _latestSnapshot = CaptureLocked();
        _selectedWorkflowId = NormalizeSelectedWorkflowId(_config.SelectedWorkflowId);
        _saver = new CoalescedAsyncSaver(saveAction ?? SaveClonedConfig);
    }

    public event Action<PluginSettingsSnapshot>? SettingsChanged;

    public PluginSettingsSnapshot GetSettings() => Volatile.Read(ref _latestSnapshot);

    public string? SelectedWorkflowId => Volatile.Read(ref _selectedWorkflowId);

    public void SetSelectedWorkflowId(string? workflowId)
    {
        var normalized = NormalizeSelectedWorkflowId(workflowId);
        lock (_gate)
        {
            if (string.Equals(_config.SelectedWorkflowId, normalized, StringComparison.Ordinal))
                return;

            _config.SelectedWorkflowId = normalized;
            Volatile.Write(ref _selectedWorkflowId, normalized);
        }

        _saver.RequestSave();
    }

    public PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        PluginSettingsSnapshot next;
        lock (_gate)
        {
            next = update.ApplyTo(_latestSnapshot);
            ApplyLocked(next);
            Volatile.Write(ref _latestSnapshot, next);
        }

        SaveConfigAsync();
        RaiseChanged(next);
        return next;
    }

    public PluginSettingsSnapshot ResetSettings()
    {
        PluginSettingsSnapshot next;
        lock (_gate)
        {
            next = PluginSettingsSnapshot.Default with { SessionLogPath = _sessionLogPath };
            ApplyLocked(next);
            Volatile.Write(ref _latestSnapshot, next);
        }

        SaveConfigAsync();
        RaiseChanged(next);
        return next;
    }

    /// <summary>
    /// Queues a coalesced asynchronous persistence of <see cref="Configuration"/> off the game thread
    /// so UI Draw loops never perform synchronous disk I/O.
    /// </summary>
    public void SaveConfigAsync() => _saver.RequestSave();

    public void Dispose() => _saver.Dispose();

    /// <summary>
    /// Broadcasts the current Configuration state after an in-game ImGui edit.
    /// </summary>
    public void NotifyExternalConfigChanged()
    {
        PluginSettingsSnapshot snap;
        lock (_gate)
        {
            snap = CaptureLocked();
            Volatile.Write(ref _latestSnapshot, snap);
            Volatile.Write(ref _selectedWorkflowId, NormalizeSelectedWorkflowId(_config.SelectedWorkflowId));
        }

        RaiseChanged(snap);
    }

    private void SaveClonedConfig()
    {
        Configuration copy;
        lock (_gate)
            copy = CloneConfigLocked();

        // Disk I/O runs strictly outside _gate so UI/main-thread readers and writers never stall.
        copy.Save();
    }

    private Configuration CloneConfigLocked() => new()
    {
        Version = _config.Version,
        WebServerPort = _config.WebServerPort,
        AutoStartWebServer = _config.AutoStartWebServer,
        AbortOnLogout = _config.AbortOnLogout,
        PauseOnDeath = _config.PauseOnDeath,
        PauseOnZoneChange = _config.PauseOnZoneChange,
        PauseOnCutscene = _config.PauseOnCutscene,
        PauseOnDutyPop = _config.PauseOnDutyPop,
        PauseOnTell = _config.PauseOnTell,
        PauseOnGmChat = _config.PauseOnGmChat,
        StuckWatchdogThreshold = _config.StuckWatchdogThreshold,
        ShowMiniHudWhenRunning = _config.ShowMiniHudWhenRunning,
        DefaultNodeTimeoutMs = _config.DefaultNodeTimeoutMs,
        DefaultMaxRetries = _config.DefaultMaxRetries,
        StudioTheme = _config.StudioTheme,
        Language = _config.Language,
        DefaultEdgeStyle = _config.DefaultEdgeStyle,
        FloatLoopEdgesAboveNodes = _config.FloatLoopEdgesAboveNodes,
        ShowEdgeArrows = _config.ShowEdgeArrows,
        SnapToGrid = _config.SnapToGrid,
        AutoFitOnOpen = _config.AutoFitOnOpen,
        ShowMinimap = _config.ShowMinimap,
        CanvasWheelMode = _config.CanvasWheelMode,
        LogLevel = _config.LogLevel,
        PersistExecutionHistory = _config.PersistExecutionHistory,
        MaxExecutionHistoryRecords = _config.MaxExecutionHistoryRecords,
        MaxLogsPerRunRecord = _config.MaxLogsPerRunRecord,
        TriggersArmed = _config.TriggersArmed,
        DisarmTriggersOnEmergencyStop = _config.DisarmTriggersOnEmergencyStop,
        LanRemoteEnabled = _config.LanRemoteEnabled,
        LanRemoteBindAddress = _config.LanRemoteBindAddress,
        LanRemotePort = _config.LanRemotePort,
        LanRemoteAllowTriggerArming = _config.LanRemoteAllowTriggerArming,
        LanRemoteAllowDebugStep = _config.LanRemoteAllowDebugStep,
        LanRemotePersistPairedDevices = _config.LanRemotePersistPairedDevices,
        SelectedWorkflowId = _config.SelectedWorkflowId,
        WatchedItemIds = _config.WatchedItemIds is null ? [] : [.. _config.WatchedItemIds]
    };

    private static string? NormalizeSelectedWorkflowId(string? workflowId)
        => string.IsNullOrWhiteSpace(workflowId) ? null : workflowId.Trim();

    private PluginSettingsSnapshot CaptureLocked() => PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot
    {
        WebServerPort = _config.WebServerPort,
        AutoStartWebServer = _config.AutoStartWebServer,
        AbortOnLogout = _config.AbortOnLogout,
        PauseOnDeath = _config.PauseOnDeath,
        PauseOnZoneChange = _config.PauseOnZoneChange,
        PauseOnCutscene = _config.PauseOnCutscene,
        PauseOnDutyPop = _config.PauseOnDutyPop,
        PauseOnTell = _config.PauseOnTell,
        PauseOnGmChat = _config.PauseOnGmChat,
        StuckWatchdogThreshold = _config.StuckWatchdogThreshold,
        ShowMiniHudWhenRunning = _config.ShowMiniHudWhenRunning,
        EmergencyStopHotkey = "Ctrl+Shift+Backspace",
        DefaultNodeTimeoutMs = _config.DefaultNodeTimeoutMs,
        DefaultMaxRetries = _config.DefaultMaxRetries,
        Theme = _config.StudioTheme,
        Language = _config.Language,
        DefaultEdgeStyle = _config.DefaultEdgeStyle,
        FloatLoopEdgesAboveNodes = _config.FloatLoopEdgesAboveNodes,
        ShowEdgeArrows = _config.ShowEdgeArrows,
        SnapToGrid = _config.SnapToGrid,
        AutoFitOnOpen = _config.AutoFitOnOpen,
        ShowMinimap = _config.ShowMinimap,
        CanvasWheelMode = _config.CanvasWheelMode,
        LogLevel = _config.LogLevel,
        SessionLogPath = _sessionLogPath,
        WatchedItemIds = _config.WatchedItemIds ?? [],
        PersistExecutionHistory = _config.PersistExecutionHistory,
        MaxExecutionHistoryRecords = _config.MaxExecutionHistoryRecords,
        MaxLogsPerRunRecord = _config.MaxLogsPerRunRecord,
        TriggersArmed = _config.TriggersArmed,
        DisarmTriggersOnEmergencyStop = _config.DisarmTriggersOnEmergencyStop,
        LanRemoteEnabled = _config.LanRemoteEnabled,
        LanRemoteBindAddress = _config.LanRemoteBindAddress,
        LanRemotePort = _config.LanRemotePort,
        LanRemoteAllowTriggerArming = _config.LanRemoteAllowTriggerArming,
        LanRemoteAllowDebugStep = _config.LanRemoteAllowDebugStep,
        LanRemotePersistPairedDevices = _config.LanRemotePersistPairedDevices
    });

    private void ApplyLocked(PluginSettingsSnapshot snap)
    {
        _config.WebServerPort = snap.WebServerPort;
        _config.AutoStartWebServer = snap.AutoStartWebServer;
        _config.AbortOnLogout = snap.AbortOnLogout;
        _config.PauseOnDeath = snap.PauseOnDeath;
        _config.PauseOnZoneChange = snap.PauseOnZoneChange;
        _config.PauseOnCutscene = snap.PauseOnCutscene;
        _config.PauseOnDutyPop = snap.PauseOnDutyPop;
        _config.PauseOnTell = snap.PauseOnTell;
        _config.PauseOnGmChat = snap.PauseOnGmChat;
        _config.StuckWatchdogThreshold = snap.StuckWatchdogThreshold;
        _config.ShowMiniHudWhenRunning = snap.ShowMiniHudWhenRunning;
        _config.DefaultNodeTimeoutMs = snap.DefaultNodeTimeoutMs;
        _config.DefaultMaxRetries = snap.DefaultMaxRetries;
        _config.StudioTheme = snap.Theme;
        _config.Language = snap.Language;
        _config.DefaultEdgeStyle = snap.DefaultEdgeStyle;
        _config.FloatLoopEdgesAboveNodes = snap.FloatLoopEdgesAboveNodes;
        _config.ShowEdgeArrows = snap.ShowEdgeArrows;
        _config.SnapToGrid = snap.SnapToGrid;
        _config.AutoFitOnOpen = snap.AutoFitOnOpen;
        _config.ShowMinimap = snap.ShowMinimap;
        _config.CanvasWheelMode = snap.CanvasWheelMode;
        _config.LogLevel = snap.LogLevel;
        _config.WatchedItemIds = [.. snap.WatchedItemIds];
        _config.PersistExecutionHistory = snap.PersistExecutionHistory;
        _config.MaxExecutionHistoryRecords = snap.MaxExecutionHistoryRecords;
        _config.MaxLogsPerRunRecord = snap.MaxLogsPerRunRecord;
        _config.TriggersArmed = snap.TriggersArmed;
        _config.DisarmTriggersOnEmergencyStop = snap.DisarmTriggersOnEmergencyStop;
        _config.LanRemoteEnabled = snap.LanRemoteEnabled;
        _config.LanRemoteBindAddress = snap.LanRemoteBindAddress;
        _config.LanRemotePort = snap.LanRemotePort;
        _config.LanRemoteAllowTriggerArming = snap.LanRemoteAllowTriggerArming;
        _config.LanRemoteAllowDebugStep = snap.LanRemoteAllowDebugStep;
        _config.LanRemotePersistPairedDevices = snap.LanRemotePersistPairedDevices;
    }

    private void RaiseChanged(PluginSettingsSnapshot snapshot)
    {
        var handlers = SettingsChanged;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<PluginSettingsSnapshot>)d)(snapshot); }
            catch { /* Isolate listener faults from settings persistence. */ }
        }
    }
}
