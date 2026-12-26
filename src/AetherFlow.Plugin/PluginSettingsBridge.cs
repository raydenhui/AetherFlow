using AetherFlow.Core.Abstractions;

namespace AetherFlow.Plugin;

/// <summary>
/// Thread-safe bridge between Dalamud's <see cref="Configuration"/> and <see cref="IPluginSettingsStore"/>
/// so changes made in the in-game ImGui UI or the Web Studio apply immediately in memory,
/// persist asynchronously off the game thread, and broadcast live.
/// </summary>
public sealed class PluginSettingsBridge : IPluginSettingsStore, IDisposable
{
    private readonly Configuration _config;
    private readonly string _sessionLogPath;
    private readonly Action _saveAction;
    private readonly object _gate = new();
    private int _savePending;
    private int _saveRunning;
    private int _disposed;

    public PluginSettingsBridge(Configuration config, string? sessionLogPath, Action? saveAction = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _sessionLogPath = sessionLogPath ?? string.Empty;
        _saveAction = saveAction ?? config.Save;
    }

    public event Action<PluginSettingsSnapshot>? SettingsChanged;

    public PluginSettingsSnapshot GetSettings()
    {
        lock (_gate)
            return CaptureLocked();
    }

    public PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        PluginSettingsSnapshot next;
        lock (_gate)
        {
            next = update.ApplyTo(CaptureLocked());
            ApplyLocked(next);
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
        }

        SaveConfigAsync();
        RaiseChanged(next);
        return next;
    }

    /// <summary>
    /// Queues a coalesced asynchronous persistence of <see cref="Configuration"/> off the game thread
    /// so UI Draw loops never perform synchronous disk I/O.
    /// </summary>
    public void SaveConfigAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Interlocked.Exchange(ref _savePending, 1);
        if (Interlocked.CompareExchange(ref _saveRunning, 1, 0) != 0)
            return;

        _ = Task.Run(DrainConfigSavesLoop);
    }

    private void DrainConfigSavesLoop()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _savePending, 0) != 0)
            {
                lock (_gate)
                    _saveAction();
            }
        }
        catch
        {
            // Never crash the background save pump on transient filesystem errors.
        }
        finally
        {
            Interlocked.Exchange(ref _saveRunning, 0);
            if (Volatile.Read(ref _disposed) == 0 &&
                Volatile.Read(ref _savePending) != 0 &&
                Interlocked.CompareExchange(ref _saveRunning, 1, 0) == 0)
            {
                _ = Task.Run(DrainConfigSavesLoop);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (Interlocked.Exchange(ref _savePending, 0) != 0)
        {
            try
            {
                lock (_gate)
                    _saveAction();
            }
            catch
            {
                // Best-effort final flush on plugin unload.
            }
        }
    }

    /// <summary>
    /// Broadcasts the current Configuration state after an in-game ImGui edit.
    /// </summary>
    public void NotifyExternalConfigChanged()
    {
        PluginSettingsSnapshot snap;
        lock (_gate)
            snap = CaptureLocked();

        RaiseChanged(snap);
    }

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
        DisarmTriggersOnEmergencyStop = _config.DisarmTriggersOnEmergencyStop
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
