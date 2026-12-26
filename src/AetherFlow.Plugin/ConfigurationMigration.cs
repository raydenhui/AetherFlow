using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Plugin;

/// <summary>
/// Migrates saved plugin configurations forward to <see cref="Configuration.CurrentVersion"/>
/// and clamps persisted values into safe runtime bounds.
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

        var normalizedPort = config.WebServerPort == 0
            ? Configuration.DefaultWebServerPort
            : Math.Clamp(config.WebServerPort, Configuration.MinWebServerPort, Configuration.MaxWebServerPort);

        if (config.WebServerPort != normalizedPort)
        {
            config.WebServerPort = normalizedPort;
            changed = true;
        }

        if (config.SelectedWorkflowId is not null && string.IsNullOrWhiteSpace(config.SelectedWorkflowId))
        {
            config.SelectedWorkflowId = null;
            changed = true;
        }

        var normalizedTimeout = Math.Clamp(config.DefaultNodeTimeoutMs, 0, 300_000);
        if (config.DefaultNodeTimeoutMs != normalizedTimeout)
        {
            config.DefaultNodeTimeoutMs = normalizedTimeout;
            changed = true;
        }

        var normalizedRetries = Math.Clamp(config.DefaultMaxRetries, 0, 20);
        if (config.DefaultMaxRetries != normalizedRetries)
        {
            config.DefaultMaxRetries = normalizedRetries;
            changed = true;
        }

        var normalizedWatchdog = PluginSettingsSnapshot.NormalizeStuckWatchdogThreshold(config.StuckWatchdogThreshold);
        if (config.StuckWatchdogThreshold != normalizedWatchdog)
        {
            config.StuckWatchdogThreshold = normalizedWatchdog;
            changed = true;
        }

        var normalizedTheme = string.Equals(config.StudioTheme, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";
        if (!string.Equals(config.StudioTheme, normalizedTheme, StringComparison.Ordinal))
        {
            config.StudioTheme = normalizedTheme;
            changed = true;
        }

        var normalizedLanguage = AetherFlow.Core.Localization.LocalizationCatalog.NormalizeSetting(config.Language);
        if (!string.Equals(config.Language, normalizedLanguage, StringComparison.Ordinal))
        {
            config.Language = normalizedLanguage;
            changed = true;
        }

        var normalizedEdge = config.DefaultEdgeStyle?.Trim().ToLowerInvariant() switch
        {
            "step" => "step",
            "straight" => "straight",
            _ => "bezier"
        };
        if (!string.Equals(config.DefaultEdgeStyle, normalizedEdge, StringComparison.Ordinal))
        {
            config.DefaultEdgeStyle = normalizedEdge;
            changed = true;
        }

        var normalizedWheelMode = config.CanvasWheelMode?.Trim().ToLowerInvariant() switch
        {
            "auto" => "auto",
            "pan" => "pan",
            _ => "zoom"
        };
        if (!string.Equals(config.CanvasWheelMode, normalizedWheelMode, StringComparison.Ordinal))
        {
            config.CanvasWheelMode = normalizedWheelMode;
            changed = true;
        }

        var normalizedLogLevel = config.LogLevel?.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => "DEBUG",
            "WARN" => "WARN",
            _ => "INFO"
        };
        if (!string.Equals(config.LogLevel, normalizedLogLevel, StringComparison.Ordinal))
        {
            config.LogLevel = normalizedLogLevel;
            changed = true;
        }

        var normalizedWatched = WorkflowItemExtractor.NormalizeItemIds(config.WatchedItemIds);
        if (config.WatchedItemIds is null || !config.WatchedItemIds.SequenceEqual(normalizedWatched))
        {
            config.WatchedItemIds = [.. normalizedWatched];
            changed = true;
        }

        var normalizedMaxHistory = config.MaxExecutionHistoryRecords <= 0
            ? 200
            : Math.Clamp(config.MaxExecutionHistoryRecords, 10, 1000);
        if (config.MaxExecutionHistoryRecords != normalizedMaxHistory)
        {
            config.MaxExecutionHistoryRecords = normalizedMaxHistory;
            changed = true;
        }

        var normalizedMaxLogs = config.MaxLogsPerRunRecord <= 0
            ? 500
            : Math.Clamp(config.MaxLogsPerRunRecord, 50, 2000);
        if (config.MaxLogsPerRunRecord != normalizedMaxLogs)
        {
            config.MaxLogsPerRunRecord = normalizedMaxLogs;
            changed = true;
        }

        return changed;
    }
}
