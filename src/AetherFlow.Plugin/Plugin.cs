using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;
using AetherFlow.Plugin.Diagnostics;
using AetherFlow.Plugin.Extensions;
using AetherFlow.Plugin.Game;
using AetherFlow.Plugin.UI;

namespace AetherFlow.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/af";
    private const string AliasCommand = "/aetherflow";

    [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] public static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] public static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] public static IKeyState KeyState { get; private set; } = null!;
    [PluginService] public static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] public static IDataManager DataManager { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;

    private readonly AetherFlowLog _log;
    private readonly FrameGuard _frameGuard;
    private readonly Configuration _config;
    private readonly WindowSystem _windowSystem = new("AetherFlow");
    private readonly BuiltInNodeRegistry _registry;
    private readonly WorkflowRepository _repository;
    private readonly ItemMetadataCache _itemMetadataCache;
    private readonly ExecutionHistoryStore _historyStore;
    private readonly ExternalStateStore _externalStateStore;
    private readonly ECommonsGameGateway _gateway;
    private readonly DalamudDynamicIpcInvoker _ipcInvoker;
    private readonly DeclarativePackManager _packManager;
    private readonly AddonIpcHost _addonIpcHost;
    private readonly CompositeExtensionHost _extensionHost;
    private readonly ExtensionStatePoller _statePoller;
    private readonly WorkflowRunner _runner;
    private readonly WorkflowTriggerEngine _triggerEngine;
    private readonly TriggerEventPump _triggerPump;
    private readonly EmergencyStopCoordinator _emergencyStop;
    private readonly GlobalSafetySupervisor _supervisor;
    private readonly PluginSettingsBridge _settingsBridge;
    private readonly LocalWebBridge _webBridge;
    private readonly IFontHandle? _cjkFont;
    private readonly MiniHudWindow _miniHudWindow;
    private readonly RunnerHudWindow _hudWindow;
    private readonly Dictionary<string, (byte[] Bytes, string ContentType)> _embeddedWebAssets;
    private readonly ConcurrentQueue<SlashCommandFeedback> _pendingChatFeedback = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SemaphoreSlim _lanRemoteGate = new(1, 1);
    private readonly object _lanRemoteConfigLock = new();
    private (bool Enabled, string BindAddress, int Port) _lastObservedLanConfig;
    private (bool Enabled, string BindAddress, int Port) _lastLanRemoteConfig;
    private int _disposed;

    public Plugin()
    {
        var configDir = PluginInterface.GetPluginConfigDirectory();
        _log = new AetherFlowLog(Log, configDir, PluginInterface.IsDev);
        _frameGuard = new FrameGuard(_log);

        ECommonsMain.Init(PluginInterface, this);

        _config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (ConfigurationMigration.Migrate(_config))
            _config.Save();
        _log.SetLogLevel(_config.LogLevel);

        _embeddedWebAssets = LoadEmbeddedWebAssets();

        var workflowsDir = Path.Combine(configDir, "workflows");
        _repository = new WorkflowRepository(workflowsDir);
        _repository.EnsureStarterWorkflow();

        var historyDir = Path.Combine(configDir, "history");
        _historyStore = new ExecutionHistoryStore(
            historyDir,
            persistEnabled: _config.PersistExecutionHistory,
            maxRecords: _config.MaxExecutionHistoryRecords,
            onWarning: msg => _log.Warning(msg, "History"));

        _registry = new BuiltInNodeRegistry();
        _itemMetadataCache = new ItemMetadataCache(DataManager);
        _externalStateStore = new ExternalStateStore(ExpressionCatalog.Default);
        _gateway = new ECommonsGameGateway(ClientState, ObjectTable, TargetManager, Condition, GameGui, AddonLifecycle, _itemMetadataCache, _externalStateStore);
        var pluginCache = new LoadedPluginCache(PluginInterface);
        _ipcInvoker = new DalamudDynamicIpcInvoker(PluginInterface, _gateway.Dispatcher, pluginCache);

        var packsDir = Path.Combine(configDir, "packs");
        _packManager = new DeclarativePackManager(
            packsDir,
            _registry,
            _externalStateStore,
            _ipcInvoker,
            onWarning: msg => _log.Warning(msg, "Extensions"));
        _addonIpcHost = new AddonIpcHost(PluginInterface, _registry, _externalStateStore, _gateway.Dispatcher, _log, pluginCache);
        _extensionHost = new CompositeExtensionHost(_packManager, _addonIpcHost.Manager);
        _statePoller = new ExtensionStatePoller(_packManager, _externalStateStore, _ipcInvoker, _log);

        _runner = new WorkflowRunner(
            _registry,
            _gateway,
            workflowResolver: _repository,
            historyStore: _historyStore,
            maxLogsPerRun: _config.MaxLogsPerRunRecord,
            stuckWatchdogThreshold: _config.StuckWatchdogThreshold,
            logLevel: _config.LogLevel);
        _settingsBridge = new PluginSettingsBridge(_config, _log.SessionLogPath ?? Path.Combine(configDir, "logs"));
        _settingsBridge.SettingsChanged += OnSettingsChanged;
        ApplyRuntimeSettings(_settingsBridge.GetSettings());
        _triggerEngine = new WorkflowTriggerEngine(
            _runner,
            _repository,
            _registry,
            _gateway,
            settings: _settingsBridge,
            onLog: (lvl, msg) =>
            {
                if (string.Equals(lvl, "ERROR", StringComparison.OrdinalIgnoreCase))
                    _log.Error(msg, "Triggers");
                else if (string.Equals(lvl, "WARN", StringComparison.OrdinalIgnoreCase))
                    _log.Warning(msg, "Triggers");
                else if (string.Equals(lvl, "DEBUG", StringComparison.OrdinalIgnoreCase))
                    _log.Debug(msg, "Triggers");
                else
                    _log.Information(msg, "Triggers");
            });
        _triggerPump = new TriggerEventPump(ChatGui, KeyState, _triggerEngine);
        _emergencyStop = new EmergencyStopCoordinator(_runner, _settingsBridge, _triggerEngine);
        _supervisor = new GlobalSafetySupervisor(
            _settingsBridge,
            KeyState,
            ChatGui,
            _runner,
            _emergencyStop);
        _webBridge = new LocalWebBridge(
            _runner,
            _repository,
            _registry,
            _gateway,
            ResolveWebAsset,
            _settingsBridge,
            historyStore: _historyStore,
            triggerEngine: _triggerEngine,
            extensionHost: _extensionHost,
            emergencyStop: _emergencyStop,
            remoteDevicesPath: Path.Combine(configDir, "remote-devices.json"));

        // Register Tier 3 AetherFlow.* IPC CallGates first; broadcast OnHostReady only after initial Tier 1 packs load.
        _addonIpcHost.Start(broadcastOnHostReady: false);

        // Load declarative Tier 1 packs off-thread before announcing OnHostReady so namespace ownership is deterministic.
        var startupCt = _shutdownCts.Token;
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || startupCt.IsCancellationRequested)
                return;

            try { _packManager.ReloadPacks(); }
            catch (Exception ex) { _log.Warning(ex, "Initial extension pack scan failed.", "Extensions"); }

            if (Volatile.Read(ref _disposed) != 0 || startupCt.IsCancellationRequested)
                return;

            _addonIpcHost.BroadcastHostReady();
        });

        if (_config.AutoStartWebServer)
        {
            try
            {
                _webBridge.Start(_config.WebServerPort);
                _log.Information($"Local web editor listening at http://127.0.0.1:{_webBridge.BoundPort}", "WebBridge");
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to start local web bridge.", "WebBridge");
            }

            if (_config.LanRemoteEnabled)
            {
                var initialSnap = _settingsBridge.GetSettings();
                lock (_lanRemoteConfigLock)
                    _lastObservedLanConfig = (initialSnap.LanRemoteEnabled, initialSnap.LanRemoteBindAddress, initialSnap.LanRemotePort);
                _ = ReconcileLanRemoteAsync(initialSnap);
            }
        }

        // Reuse FFXIV's native Axis game font once on startup for CJK rendering (zero bundled .ttf files, fail-open).
        try
        {
            _cjkFont = PluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(
                new GameFontStyle(GameFontFamilyAndSize.Axis14));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not create native Axis CJK font handle; falling back to default Dalamud font.", "Localization");
        }

        _miniHudWindow = new MiniHudWindow(_runner, _settingsBridge, _gateway, _emergencyStop, OpenFullHud, _cjkFont);
        _hudWindow = new RunnerHudWindow(
            _repository,
            _registry,
            _gateway,
            _runner,
            _webBridge,
            _settingsBridge,
            _itemMetadataCache,
            _historyStore,
            _triggerEngine,
            _emergencyStop,
            PluginInterface.UiBuilder,
            _miniHudWindow.ToggleManual,
            () => _miniHudWindow.IsOpen,
            _extensionHost,
            _cjkFont);
        _windowSystem.AddWindow(_hudWindow);
        _windowSystem.AddWindow(_miniHudWindow);

        PluginInterface.UiBuilder.Draw += DrawUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleHud;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleHud;
        Framework.Update += OnFrameworkUpdate;

        var cmdInfo = new CommandInfo(OnCommand)
        {
            HelpMessage = SlashCommandParser.CommandHelpSummary
        };
        CommandManager.AddHandler(PrimaryCommand, cmdInfo);
        CommandManager.AddHandler(AliasCommand, cmdInfo);
    }

    private void OnSettingsChanged(AetherFlow.Core.Abstractions.PluginSettingsSnapshot snapshot)
        => ApplyRuntimeSettings(snapshot);

    private void ApplyRuntimeSettings(AetherFlow.Core.Abstractions.PluginSettingsSnapshot snapshot)
    {
        _log.SetLogLevel(snapshot.LogLevel);
        _runner.SetLogLevel(snapshot.LogLevel);
        _runner.StuckWatchdogThreshold = snapshot.StuckWatchdogThreshold;
        _runner.SetMaxLogsPerRunRecord(snapshot.MaxLogsPerRunRecord);
        _historyStore.ApplySettings(snapshot.PersistExecutionHistory, snapshot.MaxExecutionHistoryRecords);

        if (_webBridge is null)
            return;

        var lanConfig = (snapshot.LanRemoteEnabled, snapshot.LanRemoteBindAddress, snapshot.LanRemotePort);
        bool shouldReconcile;
        lock (_lanRemoteConfigLock)
        {
            shouldReconcile = lanConfig != _lastObservedLanConfig;
            if (shouldReconcile)
                _lastObservedLanConfig = lanConfig;
        }

        if (shouldReconcile)
            _ = ReconcileLanRemoteAsync(snapshot);
    }

    private Task ReconcileLanRemoteAsync(AetherFlow.Core.Abstractions.PluginSettingsSnapshot snapshot)
    {
        var ct = _shutdownCts.Token;
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _lanRemoteGate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                    return;

                // Read the latest snapshot inside the gate so rapid toggles settle cleanly.
                var effective = _settingsBridge.GetSettings();
                var targetConfig = (effective.LanRemoteEnabled, effective.LanRemoteBindAddress, effective.LanRemotePort);

                if (!effective.LanRemoteEnabled)
                {
                    if (_webBridge.IsLanRemoteRunning)
                    {
                        _webBridge.StopLanRemote();
                        _log.Information("Stopped LAN Phone Remote listener.", "LanRemote");
                    }

                    _lastLanRemoteConfig = targetConfig;
                    return;
                }

                if (_webBridge.IsLanRemoteRunning && targetConfig == _lastLanRemoteConfig)
                    return;

                var interfaces = LanNetworkDiscovery.DiscoverPrivateInterfaces();
                if (!LanNetworkDiscovery.TryResolveBindAddress(effective.LanRemoteBindAddress, interfaces, out var bindIp, out var error) || bindIp is null)
                {
                    if (_webBridge.IsLanRemoteRunning)
                        _webBridge.StopLanRemote();

                    _log.Warning(error ?? "Could not resolve a private IPv4 address for LAN Phone Remote.", "LanRemote");
                    _lastLanRemoteConfig = targetConfig;
                    return;
                }

                var boundChanged = _webBridge.IsLanRemoteRunning &&
                                   (!string.Equals(_webBridge.LanBoundAddress, bindIp.ToString(), StringComparison.OrdinalIgnoreCase) ||
                                    _lastLanRemoteConfig.Port != effective.LanRemotePort);
                if (boundChanged)
                    _webBridge.StopLanRemote();

                if (!_webBridge.IsLanRemoteRunning)
                {
                    if (_webBridge.StartLanRemote(bindIp, effective.LanRemotePort))
                        _log.Information($"LAN Phone Remote listening at {_webBridge.LanRemoteUrl}", "LanRemote");
                    else
                        _log.Warning($"Failed to start LAN Phone Remote on {bindIp}:{effective.LanRemotePort}: {_webBridge.LanLastError ?? "unknown error"}", "LanRemote");
                }

                _lastLanRemoteConfig = targetConfig;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "LAN Phone Remote reconciliation failed.", "LanRemote");
            }
            finally
            {
                if (acquired)
                    _lanRemoteGate.Release();
            }
        });
    }

    private void OnFrameworkUpdate(IFramework framework)
        => _frameGuard.Run("Framework.Update", this, static self => self.OnFrameworkUpdateCore());

    private void OnFrameworkUpdateCore()
    {
        // Strictly bounded (< 0.5ms): publishes lock-free GameStateSnapshot and drains <= 2 micro-ops.
        var snapshot = _gateway.TickMainThread();
        _supervisor.Check(snapshot);
        _triggerPump.TickHotkeys();

        // Drain local-only chat feedback queued by off-thread slash command handlers.
        for (var i = 0; i < 8 && _pendingChatFeedback.TryDequeue(out var msg); i++)
            PrintLocalChat(msg.IsError, msg.Message);
    }

    private void DrawUi()
        => _frameGuard.Run("UiBuilder.Draw", this, static self =>
        {
            self._miniHudWindow.SyncAutoVisibility();
            self._windowSystem.Draw();
        });

    private void ToggleHud() => _hudWindow.Toggle();

    private void OpenFullHud() => _hudWindow.IsOpen = true;

    private void OnCommand(string command, string args)
    {
        var parsed = SlashCommandParser.Parse(args);
        switch (parsed.Kind)
        {
            case SlashCommandKind.ToggleHud:
                ToggleHud();
                return;

            case SlashCommandKind.OpenHud:
                OpenFullHud();
                return;

            case SlashCommandKind.ToggleMiniHud:
                _miniHudWindow.ToggleManual();
                return;

            case SlashCommandKind.Pause:
                if (_runner.LatestSnapshot.Status == RunStatus.Running)
                {
                    _runner.Pause("Paused via /af pause");
                    PrintLocalChat(isError: false, "Paused active workflow.");
                }
                else
                {
                    PrintLocalChat(isError: false, "No running workflow to pause.");
                }
                return;

            case SlashCommandKind.Resume:
                if (_runner.LatestSnapshot.Status == RunStatus.Paused)
                {
                    _runner.Resume();
                    PrintLocalChat(isError: false, "Resumed paused workflow.");
                }
                else
                {
                    PrintLocalChat(isError: false, "No paused workflow to resume.");
                }
                return;

            case SlashCommandKind.Step:
                if (_runner.LatestSnapshot.Status is RunStatus.Running or RunStatus.Paused)
                {
                    _runner.StepOver();
                    PrintLocalChat(isError: false, "Stepping active workflow by one node.");
                }
                else
                {
                    PrintLocalChat(isError: false, "No active workflow to step.");
                }
                return;

            case SlashCommandKind.Stop:
                var stopResult = _emergencyStop.Trigger("Stopped via /af stop");
                if (stopResult.WasRunning)
                {
                    PrintLocalChat(isError: false, stopResult.DisarmedTriggers ? "Stopping active workflow and disarmed triggers." : "Stopping active workflow.");
                }
                else
                {
                    PrintLocalChat(isError: false, stopResult.DisarmedTriggers ? "Disarmed triggers (no active workflow running)." : "No active workflow running.");
                }
                return;

            case SlashCommandKind.Help:
                foreach (var line in SlashCommandParser.HelpLines)
                    PrintLocalChat(isError: false, line);
                return;

            case SlashCommandKind.Invalid:
                PrintLocalChat(isError: true, parsed.ErrorMessage ?? "Invalid /af command. Use /af help.");
                return;

            case SlashCommandKind.OpenWebStudio:
                var configuredPort = _settingsBridge.GetSettings().WebServerPort;
                var webCt = _shutdownCts.Token;
                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0 || webCt.IsCancellationRequested)
                        return;

                    try
                    {
                        if (!_webBridge.IsRunning)
                            _webBridge.Start(configuredPort);

                        var url = _webBridge.EditorUrl;
                        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                        _pendingChatFeedback.Enqueue(new SlashCommandFeedback(false, $"Opened Web Studio at http://127.0.0.1:{_webBridge.BoundPort}."));
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "Could not launch Web Studio via /af web.", "Command");
                        _pendingChatFeedback.Enqueue(new SlashCommandFeedback(true, $"Failed to open Web Studio: {ex.Message}"));
                    }
                });
                return;

            case SlashCommandKind.ListWorkflows:
            case SlashCommandKind.Run:
            case SlashCommandKind.Toggle:
            case SlashCommandKind.DryRun:
                var cmdCt = _shutdownCts.Token;
                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0 || cmdCt.IsCancellationRequested)
                        return;

                    try
                    {
                        var result = SlashCommandExecutor.ExecuteBackgroundCommand(
                            parsed,
                            _runner,
                            _repository,
                            _registry,
                            onWorkflowWatched: wf => _ = _webBridge.WatchWorkflow(wf));

                        foreach (var msg in result.Messages)
                            _pendingChatFeedback.Enqueue(msg);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, $"Command '{parsed.Kind}' failed.", "Command");
                        _pendingChatFeedback.Enqueue(new SlashCommandFeedback(true, $"Command failed: {ex.Message}"));
                    }
                });
                return;
        }
    }

    private static void PrintLocalChat(bool isError, string message)
    {
        if (isError)
            ChatGui.PrintError(message, "AetherFlow");
        else
            ChatGui.Print(message, "AetherFlow");
    }

    private (byte[] Bytes, string ContentType)? ResolveWebAsset(string path)
        => _embeddedWebAssets.TryGetValue(path, out var asset) ? asset : null;

    private static Dictionary<string, (byte[] Bytes, string ContentType)> LoadEmbeddedWebAssets()
    {
        var map = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.OrdinalIgnoreCase);
        var asm = typeof(Plugin).Assembly;
        const string prefix = "AetherFlow.Plugin.Resources.Web.";

        foreach (var resName in asm.GetManifestResourceNames())
        {
            if (!resName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var fileName = resName[prefix.Length..];
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) continue;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            map[fileName] = (ms.ToArray(), GuessContentType(fileName));
        }

        return map;
    }

    private static string GuessContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".json" => "application/json; charset=utf-8",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. Unhook entry points and signal shutdown so no new work starts.
        SafeDispose(() => CommandManager.RemoveHandler(PrimaryCommand));
        SafeDispose(() => CommandManager.RemoveHandler(AliasCommand));
        SafeDispose(() => Framework.Update -= OnFrameworkUpdate);
        SafeDispose(() => PluginInterface.UiBuilder.Draw -= DrawUi);
        SafeDispose(() => PluginInterface.UiBuilder.OpenMainUi -= ToggleHud);
        SafeDispose(() => PluginInterface.UiBuilder.OpenConfigUi -= ToggleHud);
        SafeDispose(() => _settingsBridge.SettingsChanged -= OnSettingsChanged);
        SafeDispose(_shutdownCts.Cancel);

        // 2. Dispose gateway early so pending MainThreadMicroDispatcher calls cancel immediately.
        SafeDispose(_gateway.Dispose);

        // 3. Stop active producers.
        SafeDispose(_triggerPump.Dispose);
        SafeDispose(_supervisor.Dispose);
        SafeDispose(_emergencyStop.Dispose);
        SafeDispose(_runner.Dispose);
        SafeDispose(_triggerEngine.Dispose);
        SafeDispose(_statePoller.Dispose);
        SafeDispose(_addonIpcHost.Dispose);
        SafeDispose(_webBridge.Dispose);

        // 4. Dispose backing stores and managers.
        SafeDispose(_extensionHost.Dispose);
        SafeDispose(_packManager.Dispose);
        SafeDispose(_settingsBridge.Dispose);
        SafeDispose(_historyStore.Dispose);

        // 5. Dispose UI windows, Dalamud handles, ECommons, and log sink last.
        SafeDispose(_windowSystem.RemoveAllWindows);
        SafeDispose(_hudWindow.Dispose);
        SafeDispose(_miniHudWindow.Dispose);
        SafeDispose(() => _cjkFont?.Dispose());
        SafeDispose(ECommonsMain.Dispose);
        SafeDispose(_log.Dispose);
    }

    private static void SafeDispose(Action action)
    {
        try { action(); }
        catch { /* Never throw out of plugin unload. */ }
    }
}
