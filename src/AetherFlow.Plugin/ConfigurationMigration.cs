using AetherFlow.Core.Abstractions;

namespace AetherFlow.Plugin;

/// <summary>
/// Migrates saved plugin configurations forward to <see cref="Configuration.CurrentVersion"/>
/// and delegates persisted value normalization to <see cref="PluginSettingsSnapshot.Normalize"/>.
/// </summary>
public static class ConfigurationMigration
{
    /// <summary>
    /// Runs any pending schema migrations and value normalization in place.
    /// Returns true when the configuration was modified and should be saved.
    /// </summary>
    public static bool Migrate(Configuration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var changed = false;

        if (config.Version < 1)
        {
            // Legacy/unversioned config: restore default port if unset before stamping v1.
            if (config.WebServerPort <= 0)
                config.WebServerPort = Configuration.DefaultWebServerPort;

            config.Version = 1;
            changed = true;
        }

        var normalizedSelected = string.IsNullOrWhiteSpace(config.SelectedWorkflowId)
            ? null
            : config.SelectedWorkflowId.Trim();
        if (!string.Equals(config.SelectedWorkflowId, normalizedSelected, StringComparison.Ordinal))
        {
            config.SelectedWorkflowId = normalizedSelected;
            changed = true;
        }

        var normalized = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot
        {
            WebServerPort = config.WebServerPort,
            AutoStartWebServer = config.AutoStartWebServer,
            AbortOnLogout = config.AbortOnLogout,
            PauseOnDeath = config.PauseOnDeath,
            PauseOnZoneChange = config.PauseOnZoneChange,
            PauseOnCutscene = config.PauseOnCutscene,
            PauseOnDutyPop = config.PauseOnDutyPop,
            PauseOnTell = config.PauseOnTell,
            PauseOnGmChat = config.PauseOnGmChat,
            StuckWatchdogThreshold = config.StuckWatchdogThreshold,
            ShowMiniHudWhenRunning = config.ShowMiniHudWhenRunning,
            DefaultNodeTimeoutMs = config.DefaultNodeTimeoutMs,
            DefaultMaxRetries = config.DefaultMaxRetries,
            Theme = config.StudioTheme,
            Language = config.Language,
            DefaultEdgeStyle = config.DefaultEdgeStyle,
            FloatLoopEdgesAboveNodes = config.FloatLoopEdgesAboveNodes,
            ShowEdgeArrows = config.ShowEdgeArrows,
            SnapToGrid = config.SnapToGrid,
            AutoFitOnOpen = config.AutoFitOnOpen,
            ShowMinimap = config.ShowMinimap,
            CanvasWheelMode = config.CanvasWheelMode,
            LogLevel = config.LogLevel,
            WatchedItemIds = config.WatchedItemIds ?? [],
            PersistExecutionHistory = config.PersistExecutionHistory,
            MaxExecutionHistoryRecords = config.MaxExecutionHistoryRecords,
            MaxLogsPerRunRecord = config.MaxLogsPerRunRecord,
            TriggersArmed = config.TriggersArmed,
            DisarmTriggersOnEmergencyStop = config.DisarmTriggersOnEmergencyStop,
            LanRemoteEnabled = config.LanRemoteEnabled,
            LanRemoteBindAddress = config.LanRemoteBindAddress,
            LanRemotePort = config.LanRemotePort,
            LanRemoteAllowTriggerArming = config.LanRemoteAllowTriggerArming,
            LanRemoteAllowDebugStep = config.LanRemoteAllowDebugStep,
            LanRemotePersistPairedDevices = config.LanRemotePersistPairedDevices
        });

        changed |= ApplyNormalized(config, normalized);
        return changed;
    }

    private static bool ApplyNormalized(Configuration config, PluginSettingsSnapshot normalized)
    {
        var changed = false;

        changed |= SetIfChanged(config.WebServerPort, normalized.WebServerPort, v => config.WebServerPort = v);
        changed |= SetIfChanged(config.AutoStartWebServer, normalized.AutoStartWebServer, v => config.AutoStartWebServer = v);
        changed |= SetIfChanged(config.AbortOnLogout, normalized.AbortOnLogout, v => config.AbortOnLogout = v);
        changed |= SetIfChanged(config.PauseOnDeath, normalized.PauseOnDeath, v => config.PauseOnDeath = v);
        changed |= SetIfChanged(config.PauseOnZoneChange, normalized.PauseOnZoneChange, v => config.PauseOnZoneChange = v);
        changed |= SetIfChanged(config.PauseOnCutscene, normalized.PauseOnCutscene, v => config.PauseOnCutscene = v);
        changed |= SetIfChanged(config.PauseOnDutyPop, normalized.PauseOnDutyPop, v => config.PauseOnDutyPop = v);
        changed |= SetIfChanged(config.PauseOnTell, normalized.PauseOnTell, v => config.PauseOnTell = v);
        changed |= SetIfChanged(config.PauseOnGmChat, normalized.PauseOnGmChat, v => config.PauseOnGmChat = v);
        changed |= SetIfChanged(config.StuckWatchdogThreshold, normalized.StuckWatchdogThreshold, v => config.StuckWatchdogThreshold = v);
        changed |= SetIfChanged(config.ShowMiniHudWhenRunning, normalized.ShowMiniHudWhenRunning, v => config.ShowMiniHudWhenRunning = v);
        changed |= SetIfChanged(config.DefaultNodeTimeoutMs, normalized.DefaultNodeTimeoutMs, v => config.DefaultNodeTimeoutMs = v);
        changed |= SetIfChanged(config.DefaultMaxRetries, normalized.DefaultMaxRetries, v => config.DefaultMaxRetries = v);
        changed |= SetIfChanged(config.StudioTheme, normalized.Theme, v => config.StudioTheme = v);
        changed |= SetIfChanged(config.Language, normalized.Language, v => config.Language = v);
        changed |= SetIfChanged(config.DefaultEdgeStyle, normalized.DefaultEdgeStyle, v => config.DefaultEdgeStyle = v);
        changed |= SetIfChanged(config.FloatLoopEdgesAboveNodes, normalized.FloatLoopEdgesAboveNodes, v => config.FloatLoopEdgesAboveNodes = v);
        changed |= SetIfChanged(config.ShowEdgeArrows, normalized.ShowEdgeArrows, v => config.ShowEdgeArrows = v);
        changed |= SetIfChanged(config.SnapToGrid, normalized.SnapToGrid, v => config.SnapToGrid = v);
        changed |= SetIfChanged(config.AutoFitOnOpen, normalized.AutoFitOnOpen, v => config.AutoFitOnOpen = v);
        changed |= SetIfChanged(config.ShowMinimap, normalized.ShowMinimap, v => config.ShowMinimap = v);
        changed |= SetIfChanged(config.CanvasWheelMode, normalized.CanvasWheelMode, v => config.CanvasWheelMode = v);
        changed |= SetIfChanged(config.LogLevel, normalized.LogLevel, v => config.LogLevel = v);
        changed |= SetIfChanged(config.PersistExecutionHistory, normalized.PersistExecutionHistory, v => config.PersistExecutionHistory = v);
        changed |= SetIfChanged(config.MaxExecutionHistoryRecords, normalized.MaxExecutionHistoryRecords, v => config.MaxExecutionHistoryRecords = v);
        changed |= SetIfChanged(config.MaxLogsPerRunRecord, normalized.MaxLogsPerRunRecord, v => config.MaxLogsPerRunRecord = v);
        changed |= SetIfChanged(config.TriggersArmed, normalized.TriggersArmed, v => config.TriggersArmed = v);
        changed |= SetIfChanged(config.DisarmTriggersOnEmergencyStop, normalized.DisarmTriggersOnEmergencyStop, v => config.DisarmTriggersOnEmergencyStop = v);
        changed |= SetIfChanged(config.LanRemoteEnabled, normalized.LanRemoteEnabled, v => config.LanRemoteEnabled = v);
        changed |= SetIfChanged(config.LanRemoteBindAddress, normalized.LanRemoteBindAddress, v => config.LanRemoteBindAddress = v);
        changed |= SetIfChanged(config.LanRemotePort, normalized.LanRemotePort, v => config.LanRemotePort = v);
        changed |= SetIfChanged(config.LanRemoteAllowTriggerArming, normalized.LanRemoteAllowTriggerArming, v => config.LanRemoteAllowTriggerArming = v);
        changed |= SetIfChanged(config.LanRemoteAllowDebugStep, normalized.LanRemoteAllowDebugStep, v => config.LanRemoteAllowDebugStep = v);
        changed |= SetIfChanged(config.LanRemotePersistPairedDevices, normalized.LanRemotePersistPairedDevices, v => config.LanRemotePersistPairedDevices = v);

        if (config.WatchedItemIds is null || !config.WatchedItemIds.SequenceEqual(normalized.WatchedItemIds))
        {
            config.WatchedItemIds = [.. normalized.WatchedItemIds];
            changed = true;
        }

        return changed;
    }

    private static bool SetIfChanged(int current, int next, Action<int> assign)
    {
        if (current == next)
            return false;

        assign(next);
        return true;
    }

    private static bool SetIfChanged(bool current, bool next, Action<bool> assign)
    {
        if (current == next)
            return false;

        assign(next);
        return true;
    }

    private static bool SetIfChanged(string? current, string next, Action<string> assign)
    {
        if (string.Equals(current, next, StringComparison.Ordinal))
            return false;

        assign(next);
        return true;
    }
}
