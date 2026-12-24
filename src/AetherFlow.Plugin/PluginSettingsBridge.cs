using AetherFlow.Core.Abstractions;

namespace AetherFlow.Plugin;

/// <summary>
/// Thread-safe bridge between Dalamud's <see cref="Configuration"/> and <see cref="IPluginSettingsStore"/>
/// so changes made in the in-game ImGui UI or the Web Studio persist immediately and broadcast live.
/// </summary>
public sealed class PluginSettingsBridge : IPluginSettingsStore
{
    private readonly Configuration _config;
    private readonly string _sessionLogPath;
    private readonly Action _saveAction;
    private readonly object _gate = new();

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

        _saveAction();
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

        _saveAction();
        RaiseChanged(next);
        return next;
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
        EmergencyStopHotkey = "Ctrl+Shift+Backspace",
        DefaultNodeTimeoutMs = _config.DefaultNodeTimeoutMs,
        DefaultMaxRetries = _config.DefaultMaxRetries,
        Theme = _config.StudioTheme,
        DefaultEdgeStyle = _config.DefaultEdgeStyle,
        FloatLoopEdgesAboveNodes = _config.FloatLoopEdgesAboveNodes,
        ShowEdgeArrows = _config.ShowEdgeArrows,
        SnapToGrid = _config.SnapToGrid,
        AutoFitOnOpen = _config.AutoFitOnOpen,
        LogLevel = _config.LogLevel,
        SessionLogPath = _sessionLogPath
    });

    private void ApplyLocked(PluginSettingsSnapshot snap)
    {
        _config.WebServerPort = snap.WebServerPort;
        _config.AutoStartWebServer = snap.AutoStartWebServer;
        _config.AbortOnLogout = snap.AbortOnLogout;
        _config.PauseOnDeath = snap.PauseOnDeath;
        _config.PauseOnZoneChange = snap.PauseOnZoneChange;
        _config.DefaultNodeTimeoutMs = snap.DefaultNodeTimeoutMs;
        _config.DefaultMaxRetries = snap.DefaultMaxRetries;
        _config.StudioTheme = snap.Theme;
        _config.DefaultEdgeStyle = snap.DefaultEdgeStyle;
        _config.FloatLoopEdgesAboveNodes = snap.FloatLoopEdgesAboveNodes;
        _config.ShowEdgeArrows = snap.ShowEdgeArrows;
        _config.SnapToGrid = snap.SnapToGrid;
        _config.AutoFitOnOpen = snap.AutoFitOnOpen;
        _config.LogLevel = snap.LogLevel;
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
