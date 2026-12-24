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

        return changed;
    }
}
