using AetherFlow.Core.Abstractions;

namespace AetherFlow.Plugin;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 1;
    public const int DefaultWebServerPort = PluginSettingsSnapshot.DefaultWebServerPort;
    public const int DefaultLanRemotePort = PluginSettingsSnapshot.DefaultLanRemotePort;
    public const int MinWebServerPort = PluginSettingsSnapshot.MinWebServerPort;
    public const int MaxWebServerPort = PluginSettingsSnapshot.MaxWebServerPort;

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

    /// <summary>Pause active workflow when entering a cutscene.</summary>
    public bool PauseOnCutscene { get; set; } = true;

    /// <summary>Pause active workflow when Duty Finder confirmation (ContentsFinderConfirm) pops.</summary>
    public bool PauseOnDutyPop { get; set; } = true;

    /// <summary>Pause active workflow when an incoming Tell is received (opt-in).</summary>
    public bool PauseOnTell { get; set; } = false;

    /// <summary>Abort active workflow immediately if a GM chat message is received.</summary>
    public bool PauseOnGmChat { get; set; } = true;

    /// <summary>Opt-in stuck/no-progress watchdog threshold (0 = off, or 5..100 consecutive stagnant game.* node runs).</summary>
    public int StuckWatchdogThreshold { get; set; } = 0;

    /// <summary>Automatically show the compact pinned Mini-HUD overlay while a workflow is running or paused.</summary>
    public bool ShowMiniHudWhenRunning { get; set; } = false;

    /// <summary>Default timeout in milliseconds applied to newly created nodes.</summary>
    public int DefaultNodeTimeoutMs { get; set; } = 10_000;

    /// <summary>Default retry count applied to newly created nodes.</summary>
    public int DefaultMaxRetries { get; set; } = 0;

    /// <summary>Web Studio color theme ("dark" or "light").</summary>
    public string StudioTheme { get; set; } = "dark";

    /// <summary>UI display language ("auto", "en", "zh-TW", "zh-CN", or "ja").</summary>
    public string Language { get; set; } = "auto";

    /// <summary>Default wire routing style ("bezier", "step", or "straight").</summary>
    public string DefaultEdgeStyle { get; set; } = "bezier";

    /// <summary>Always float backward loop wires above node cards in the Web Studio.</summary>
    public bool FloatLoopEdgesAboveNodes { get; set; } = true;

    /// <summary>Show directional arrows on wires in the Web Studio.</summary>
    public bool ShowEdgeArrows { get; set; } = true;

    /// <summary>Snap moved or added nodes to a 24px grid in the Web Studio.</summary>
    public bool SnapToGrid { get; set; } = false;

    /// <summary>Automatically fit the workflow graph to view when opening a workflow.</summary>
    public bool AutoFitOnOpen { get; set; } = true;

    /// <summary>Display the SVG minimap overlay in the Web Studio canvas.</summary>
    public bool ShowMinimap { get; set; } = true;

    /// <summary>Canvas mouse-wheel / trackpad gesture mode ("zoom", "auto", or "pan").</summary>
    public string CanvasWheelMode { get; set; } = "zoom";

    /// <summary>Preferred engine log verbosity ("DEBUG", "INFO", or "WARN").</summary>
    public string LogLevel { get; set; } = "INFO";

    /// <summary>Persist structured workflow execution history to disk across restarts.</summary>
    public bool PersistExecutionHistory { get; set; } = true;

    /// <summary>Maximum persisted execution history records retained on disk (10-1000).</summary>
    public int MaxExecutionHistoryRecords { get; set; } = 200;

    /// <summary>Maximum scoped log lines persisted per execution record (50-2000).</summary>
    public int MaxLogsPerRunRecord { get; set; } = 500;

    /// <summary>Global master arming switch for automatic workflow triggers (default false).</summary>
    public bool TriggersArmed { get; set; } = false;

    /// <summary>Automatically disarm all workflow triggers when Emergency Stop or /af stop fires.</summary>
    public bool DisarmTriggersOnEmergencyStop { get; set; } = true;

    /// <summary>Enable the opt-in LAN Phone Remote companion listener (trusted home Wi-Fi only).</summary>
    public bool LanRemoteEnabled { get; set; } = false;

    /// <summary>Explicit private IPv4 address for LAN Phone Remote (empty string means auto-select preferred LAN adapter).</summary>
    public string LanRemoteBindAddress { get; set; } = "";

    /// <summary>Preferred TCP port for the LAN Phone Remote listener.</summary>
    public int LanRemotePort { get; set; } = DefaultLanRemotePort;

    /// <summary>Allow paired Phone Remote devices to arm and disarm automatic workflow triggers.</summary>
    public bool LanRemoteAllowTriggerArming { get; set; } = true;

    /// <summary>Allow paired Phone Remote devices to step, pause-start, and toggle breakpoints.</summary>
    public bool LanRemoteAllowDebugStep { get; set; } = true;

    /// <summary>Persist paired Phone Remote device hashes across plugin restarts.</summary>
    public bool LanRemotePersistPairedDevices { get; set; } = true;

    /// <summary>Last selected workflow Id in the Runner HUD.</summary>
    public string? SelectedWorkflowId { get; set; }

    /// <summary>Pinned FFXIV item IDs tracked live in the Game State Inventory section (capped at 64).</summary>
    public List<uint> WatchedItemIds { get; set; } = [];

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
