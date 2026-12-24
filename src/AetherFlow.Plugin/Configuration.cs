namespace AetherFlow.Plugin;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 1;
    public const int DefaultWebServerPort = 38412;
    public const int MinWebServerPort = 1024;
    public const int MaxWebServerPort = 65535;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>Preferred localhost TCP port for the embedded workflow editor.</summary>
    public int WebServerPort { get; set; } = DefaultWebServerPort;

    /// <summary>Automatically start the loopback web editor server when the plugin loads.</summary>
    public bool AutoStartWebServer { get; set; } = true;

    /// <summary>Abort active workflow immediately if the player logs out.</summary>
    public bool AbortOnLogout { get; set; } = true;

    /// <summary>Pause active workflow if the player dies / becomes unconscious.</summary>
    public bool PauseOnDeath { get; set; } = true;

    /// <summary>Pause active workflow if TerritoryType changes unexpectedly.</summary>
    public bool PauseOnZoneChange { get; set; } = true;

    /// <summary>Last selected workflow Id in the Runner HUD.</summary>
    public string? SelectedWorkflowId { get; set; }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
