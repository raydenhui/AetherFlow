using System.Globalization;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Localization;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;
using AetherFlow.Plugin.Game;
using Action = System.Action;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Sinophone-aligned in-game ImGui interface for AetherFlow (/af).
/// Provides both the quick Runner HUD and a full standalone list-structured workflow editor
/// (create, edit nodes/connections/variables, test nodes, import/export JSON) without needing a browser.
/// Performs zero synchronous disk I/O in Draw(): all repository and file operations run off-thread
/// and swap snapshots via Volatile.Write / ConcurrentQueue.
/// </summary>
public sealed partial class RunnerHudWindow : Window, IDisposable
{
    private enum NavSection
    {
        Runner,
        Workflows,
        GameState,
        History,
        Logs,
        Settings
    }

    private enum EditorSubTab
    {
        Nodes,
        Connections,
        Variables,
        Overview
    }

    private readonly WorkflowRepository _repository;
    private readonly INodeRegistry _registry;
    private readonly IGameGateway _gateway;
    private readonly WorkflowRunner _runner;
    private readonly LocalWebBridge _webBridge;
    private readonly PluginSettingsBridge _settingsBridge;
    private readonly ItemMetadataCache _itemMetadataCache;
    private readonly IExecutionHistoryStore _historyStore;
    private readonly ITriggerEngine _triggerEngine;
    private readonly EmergencyStopCoordinator _emergencyStop;
    private readonly IUiBuilder _uiBuilder;
    private readonly Action _toggleMiniHud;
    private readonly Func<bool> _isMiniHudOpen;
    private readonly AetherFlow.Core.Extensions.IExtensionHost? _extensionHost;
    private readonly IFontHandle? _cjkFont;
    private readonly FileDialogManager _fileDialog = new();

    private readonly ConcurrentQueue<Action> _uiThreadCallbacks = new();
    private readonly ConcurrentQueue<WorkflowRepositoryChangedEventArgs> _pendingRepoEvents = new();
    private readonly Dictionary<string, string> _variableInputs = new(StringComparer.Ordinal);
    private readonly List<string> _lastValidationErrors = [];

    private IReadOnlyList<WorkflowGraph> _cachedWorkflows = [];
    private IReadOnlyList<WorkflowLoadError> _loadErrors = [];
    private string? _loadedWorkflowId;
    private static readonly TimeSpan FeedbackAutoClearDelay = TimeSpan.FromSeconds(6);
    private string? _uiFeedbackMessage;
    private bool _uiFeedbackIsError;
    private long _uiFeedbackSetTimestamp;

    private NavSection _selectedSection = NavSection.Runner;
    private string _logLevelFilter = "ALL";
    private string _logSearchFilter = string.Empty;
    private readonly List<RunLogEntry> _filteredLogEntries = [];
    private readonly List<RunSummary> _filteredHistoryRuns = [];
    private string _gameStateFilter = string.Empty;
    private string _inventoryPinQuery = string.Empty;
    private string _lastInventorySearchQuery = string.Empty;
    private bool _lastInventorySearchCatalogReady;
    private IReadOnlyList<ItemSearchEntry> _cachedInventorySearchMatches = [];
    private string _historySearchFilter = string.Empty;
    private string _historyStatusFilter = "ALL";
    private string? _selectedHistoryRunId;
    private RunHistoryDetail? _loadedHistoryDetail;
    private bool _loadingHistoryDetail;
    private string? _historyDetailError;

    private int _refreshRunning;
    private int _refreshPending;
    private int _startInFlight;
    private int _disposed;
    private long _registryVersion;
    private string _cachedLanguageSetting;
    private string _frameResolvedLanguage = LocalizationCatalog.DefaultLanguage;

    private static readonly string[] NavIds = Enum.GetNames<NavSection>()
        .Select(static name => "af_nav_" + name)
        .ToArray();

    private IFontHandle IconFont => _uiBuilder.IconFontFixedWidthHandle;

    private string ResolvedLanguage => _frameResolvedLanguage;

    private string T(string key, params object?[] args)
        => LocalizationCatalog.Default.T(_frameResolvedLanguage, key, args);

    private string TNode(string typeId, string fallbackDisplayName)
        => LocalizationCatalog.Default.TranslateNodeLabel(_frameResolvedLanguage, typeId, fallbackDisplayName);

    private string ExtensionStatusLabel(string? status) => status switch
    {
        "Active" => T("ext.active"),
        "PluginMissing" => T("ext.pluginMissing"),
        "Faulted" => T("ext.faulted"),
        _ => status ?? string.Empty
    };

    private void OnSettingsChangedForLocale(PluginSettingsSnapshot snap)
        => Volatile.Write(ref _cachedLanguageSetting, snap.Language);

    private void OnRegistryCatalogChanged()
        => Interlocked.Increment(ref _registryVersion);

    private string StatusLabel(RunStatus status) => status switch
    {
        RunStatus.Idle => T("run.idle"),
        RunStatus.Running => T("run.running"),
        RunStatus.Paused => T("run.paused"),
        RunStatus.Completed => T("run.completed"),
        RunStatus.Faulted => T("run.faulted"),
        RunStatus.Aborted => T("run.aborted"),
        _ => status.ToString()
    };

    private string LanguageOptionLabel(string langSetting) => langSetting switch
    {
        "auto" => T("settings.languageAuto"),
        "en" => T("settings.languageEn"),
        "zh-TW" => T("settings.languageZhTw"),
        "zh-CN" => T("settings.languageZhCn"),
        "ja" => T("settings.languageJa"),
        _ => langSetting
    };

    public RunnerHudWindow(
        WorkflowRepository repository,
        INodeRegistry registry,
        IGameGateway gateway,
        WorkflowRunner runner,
        LocalWebBridge webBridge,
        PluginSettingsBridge settingsBridge,
        ItemMetadataCache itemMetadataCache,
        IExecutionHistoryStore historyStore,
        ITriggerEngine triggerEngine,
        EmergencyStopCoordinator emergencyStop,
        IUiBuilder uiBuilder,
        Action toggleMiniHud,
        Func<bool> isMiniHudOpen,
        AetherFlow.Core.Extensions.IExtensionHost? extensionHost = null,
        IFontHandle? cjkFont = null)
        : base("AetherFlow###AetherFlowMain", ImGuiWindowFlags.NoCollapse)
    {
        _repository = repository;
        _registry = registry;
        _gateway = gateway;
        _runner = runner;
        _webBridge = webBridge;
        _settingsBridge = settingsBridge;
        _itemMetadataCache = itemMetadataCache;
        _historyStore = historyStore;
        _triggerEngine = triggerEngine;
        _emergencyStop = emergencyStop;
        _uiBuilder = uiBuilder;
        _toggleMiniHud = toggleMiniHud;
        _isMiniHudOpen = isMiniHudOpen;
        _extensionHost = extensionHost;
        _cjkFont = cjkFont;
        _cachedLanguageSetting = LocalizationCatalog.NormalizeSetting(_settingsBridge.GetSettings().Language);
        _settingsBridge.SettingsChanged += OnSettingsChangedForLocale;

        // Dalamud WindowSystem automatically multiplies Size and SizeConstraints by ImGuiHelpers.GlobalScale; keep logical px here.
        Size = new Vector2(960f, 680f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(720f, 500f),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        AllowPinning = false;
        ShowCloseButton = true;
        RespectCloseHotkey = true;

        _repository.Changed += OnRepositoryChanged;
        _registry.CatalogChanged += OnRegistryCatalogChanged;
        RequestWorkflowRefresh();
    }

    public override void Draw()
    {
        DrainUiCallbacks();
        _fileDialog.Draw();

        _frameResolvedLanguage = LocalizationCatalog.ResolveLanguage(
            Volatile.Read(ref _cachedLanguageSetting),
            _gateway.LatestSnapshot.ClientLanguage);

        if (LocalizationCatalog.IsCjk(_frameResolvedLanguage) && _cjkFont is { Available: true })
        {
            using (_cjkFont.Push())
                DrawBody();
        }
        else
        {
            DrawBody();
        }
    }

    private void DrawBody()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, UiTheme.Scale(4f));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, UiTheme.Scale(5f));
        try
        {
            DrawSidebar();
            ImGui.SameLine();
            DrawContentArea();
            DrawUnsavedChangesPopup();
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private void DrawSidebar()
    {
        if (!ImGui.BeginChild("###afSidebar", new Vector2(UiTheme.SidebarWidth, 0f), true))
        {
            ImGui.EndChild();
            return;
        }

        var snap = _runner.LatestSnapshot;
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var historyCount = _historyStore.GetSummaries().Count;
        var trigSnap = _triggerEngine.GetStatusSnapshot();

        ImGui.TextColored(UiTheme.SectionColor, "AetherFlow");
        UiTheme.DrawStatusPill(StatusColor(snap.Status), StatusLabel(snap.Status));
        if (snap.IsDryRun)
            UiTheme.DrawStatusPill(UiTheme.WarningColor, T("run.dryRunBadge"));
        UiTheme.DrawStatusPill(
            _webBridge.IsRunning ? UiTheme.ActiveGreenColor : UiTheme.MutedTextColor,
            _webBridge.IsRunning ? $"Bridge :{_webBridge.BoundPort}" : T("bridge.stopped"));
        UiTheme.DrawStatusPill(
            trigSnap.Armed ? UiTheme.ActiveGreenColor : UiTheme.MutedTextColor,
            trigSnap.Armed ? $"{T("triggers.armed")} ({trigSnap.ArmedWorkflowCount})" : T("triggers.disarmed"));

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawSidebarItem(NavSection.Runner, FontAwesomeIcon.Play, T("hud.runner"));
        DrawSidebarItem(NavSection.Workflows, FontAwesomeIcon.List, T("hud.workflows"), badge: workflows.Count.ToString(CultureInfo.InvariantCulture));
        DrawSidebarItem(NavSection.GameState, FontAwesomeIcon.Gamepad, T("hud.gameState"));
        DrawSidebarItem(NavSection.History, FontAwesomeIcon.History, T("hud.history"), badge: historyCount > 0 ? historyCount.ToString(CultureInfo.InvariantCulture) : null);
        DrawSidebarItem(NavSection.Logs, FontAwesomeIcon.FileAlt, T("hud.logs"));
        DrawSidebarItem(NavSection.Settings, FontAwesomeIcon.SlidersH, T("hud.settings"));

        // Anchor quick controls to bottom of sidebar (matching Sinophone's sidebar layout)
        var isRunning = snap.Status is RunStatus.Running or RunStatus.Paused;
        var footerLines = isRunning ? 4f : 3f;
        var footerHeight = ImGui.GetFrameHeightWithSpacing() * footerLines + UiTheme.Scale(14f);
        var remaining = ImGui.GetContentRegionAvail().Y - footerHeight;
        if (remaining > 0f)
            ImGui.Dummy(new Vector2(0f, remaining));

        ImGui.Separator();
        ImGui.Spacing();

        if (isRunning)
        {
            if (UiTheme.DrawDangerButton($"{T("hud.emergencyStop")}###sideStop", new Vector2(-1f, 0f)))
                _emergencyStop.Trigger("Stopped from sidebar Emergency Stop");
            ImGui.Spacing();
        }

        var miniLabel = _isMiniHudOpen()
            ? $"{T("hud.hideMiniHud")}###sideMini"
            : $"{T("hud.showMiniHud")}###sideMini";
        if (ImGui.Button(miniLabel, new Vector2(-1f, 0f)))
            _toggleMiniHud();

        if (UiTheme.DrawAccentButton($"{T("hud.openWebStudio")}###sideWeb", new Vector2(-1f, 0f)))
        {
            if (_webBridge.IsRunning)
            {
                OpenBrowser(_webBridge.EditorUrl);
            }
            else
            {
                RunBackgroundIo(() =>
                {
                    _webBridge.Start(_settingsBridge.GetSettings().WebServerPort);
                    return $"Started Web Bridge on 127.0.0.1:{_webBridge.BoundPort}.";
                }, onSuccessUi: () => OpenBrowser(_webBridge.EditorUrl));
            }
        }

        if (ImGui.Button($"{T("hud.copyStudioUrl")}###sideCopy", new Vector2(-1f, 0f)))
        {
            if (_webBridge.IsRunning)
            {
                ImGui.SetClipboardText(_webBridge.EditorUrl);
                SetFeedback("Copied authenticated Web Studio URL to clipboard.", isError: false);
            }
            else
            {
                RunBackgroundIo(() =>
                {
                    _webBridge.Start(_settingsBridge.GetSettings().WebServerPort);
                    return $"Started Web Bridge on 127.0.0.1:{_webBridge.BoundPort} and copied URL.";
                }, onSuccessUi: () => ImGui.SetClipboardText(_webBridge.EditorUrl));
            }
        }

        ImGui.EndChild();
    }

    private void DrawSidebarItem(NavSection section, FontAwesomeIcon icon, string label, string? badge = null)
    {
        if (UiTheme.DrawSidebarNavItem(IconFont, NavIds[(int)section], icon, label, _selectedSection == section, badge: badge))
        {
            _selectedSection = section;
            if (section == NavSection.Settings)
                RequestLanRemoteRefresh(includeInterfaces: true);
        }
    }

    private void DrawContentArea()
    {
        if (!ImGui.BeginChild("###afContent", Vector2.Zero, false))
        {
            ImGui.EndChild();
            return;
        }

        if (!string.IsNullOrEmpty(_uiFeedbackMessage) &&
            !_uiFeedbackIsError &&
            _uiFeedbackSetTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_uiFeedbackSetTimestamp) >= FeedbackAutoClearDelay)
        {
            ClearFeedback();
        }

        if (!string.IsNullOrEmpty(_uiFeedbackMessage))
        {
            if (UiTheme.DrawAlertBanner(
                    IconFont,
                    _uiFeedbackIsError ? UiTheme.ErrorColor : UiTheme.ActiveGreenColor,
                    _uiFeedbackIsError ? FontAwesomeIcon.ExclamationCircle : FontAwesomeIcon.CheckCircle,
                    _uiFeedbackMessage,
                    "afFeedbackBanner",
                    dismissible: true,
                    dismissTooltip: T("hud.dismiss")))
            {
                ClearFeedback();
            }
            ImGui.Spacing();
        }

        switch (_selectedSection)
        {
            case NavSection.Runner:
                DrawRunnerSection();
                break;
            case NavSection.Workflows:
                DrawWorkflowsSection();
                break;
            case NavSection.GameState:
                DrawGameStateSection();
                break;
            case NavSection.History:
                DrawHistorySection();
                break;
            case NavSection.Logs:
                DrawLogsSection();
                break;
            case NavSection.Settings:
                DrawSettingsSection();
                break;
        }

        ImGui.EndChild();
    }

    private void SetFeedback(string message, bool isError)
    {
        _uiFeedbackMessage = message;
        _uiFeedbackIsError = isError;
        _uiFeedbackSetTimestamp = Stopwatch.GetTimestamp();
    }

    private void ClearFeedback()
    {
        _uiFeedbackMessage = null;
        _uiFeedbackIsError = false;
        _uiFeedbackSetTimestamp = 0;
    }

    private void PostUi(Action callback)
    {
        if (Volatile.Read(ref _disposed) == 0)
            _uiThreadCallbacks.Enqueue(callback);
    }

    private void DrainUiCallbacks()
    {
        var count = 0;
        while (count++ < 32 && _uiThreadCallbacks.TryDequeue(out var cb))
        {
            try { cb(); }
            catch (Exception ex) { SetFeedback(ex.Message, isError: true); }
        }
    }

    private void RunBackgroundIo(Func<string> work, Action? onSuccessUi = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                var msg = work();
                PostUi(() =>
                {
                    SetFeedback(msg, isError: false);
                    onSuccessUi?.Invoke();
                });
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback(ex.Message, isError: true));
            }
        });
    }

    private void RunBackgroundIoAsync(Func<Task<string>> work, Action? onSuccessUi = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var msg = await work().ConfigureAwait(false);
                PostUi(() =>
                {
                    SetFeedback(msg, isError: false);
                    onSuccessUi?.Invoke();
                });
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback(ex.Message, isError: true));
            }
        });
    }

    private void OnRepositoryChanged(WorkflowRepositoryChangedEventArgs args)
    {
        _pendingRepoEvents.Enqueue(args);
        RequestWorkflowRefresh();
    }

    private void RequestWorkflowRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Interlocked.Exchange(ref _refreshPending, 1);
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
            return;

        _ = Task.Run(RefreshWorkflowsLoop);
    }

    private void RefreshWorkflowsLoop()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _refreshPending, 0) != 0)
            {
                var result = _repository.ListWithDiagnostics();
                Volatile.Write(ref _cachedWorkflows, result.Workflows);
                Volatile.Write(ref _loadErrors, result.Errors);

                // Seed auto-discovered watched inventory items from the selected workflow on initial load.
                if (_loadedWorkflowId is null && result.Workflows.Count > 0)
                {
                    var selectedId = _settingsBridge.SelectedWorkflowId;
                    var initial = result.Workflows.FirstOrDefault(w => string.Equals(w.Id, selectedId, StringComparison.Ordinal))
                                  ?? result.Workflows[0];
                    _webBridge.WatchWorkflow(initial);
                }

                // Drain repo change events only after _cachedWorkflows is updated so the editor sees fresh state.
                while (_pendingRepoEvents.TryDequeue(out var args))
                {
                    var captured = args;
                    PostUi(() => OnEditorObservedRepositoryChange(captured));
                }
            }
        }
        catch
        {
            // Keep last known immutable snapshot if a background refresh hits a transient I/O error.
        }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
            if (Volatile.Read(ref _disposed) == 0 &&
                Volatile.Read(ref _refreshPending) != 0 &&
                Interlocked.CompareExchange(ref _refreshRunning, 1, 0) == 0)
            {
                _ = Task.Run(RefreshWorkflowsLoop);
            }
        }
    }

    private void WatchWorkflowAsync(WorkflowGraph? wf)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(() =>
        {
            try { _webBridge.WatchWorkflow(wf); }
            catch { /* Isolate background Lumina name resolution faults from UI. */ }
        });
    }

    private void SyncVariableInputs(WorkflowGraph wf)
    {
        _loadedWorkflowId = wf.Id;
        _variableInputs.Clear();
        foreach (var (k, v) in wf.Variables)
            _variableInputs[k] = v.Default.AsString();
        WatchWorkflowAsync(wf);
    }

    private Dictionary<string, WorkflowValue> BuildVariableOverrides(WorkflowGraph wf)
    {
        var dict = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, def) in wf.Variables)
        {
            if (!_variableInputs.TryGetValue(k, out var text)) continue;
            dict[k] = WorkflowGraphEditor.CoerceVariableDefault(text, def.Type);
        }
        return dict;
    }

    private void OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ImGui.SetClipboardText(url);
            SetFeedback($"Could not launch browser ({ex.Message}); URL copied to clipboard.", isError: false);
        }
    }

    private static Vector4 StatusColor(RunStatus status) => status switch
    {
        RunStatus.Running => UiTheme.ActiveGreenColor,
        RunStatus.Completed => UiTheme.ActiveGreenColor,
        RunStatus.Paused => UiTheme.WarningColor,
        RunStatus.Faulted or RunStatus.Aborted => UiTheme.ErrorColor,
        _ => UiTheme.MutedTextColor
    };

    private static Vector4 HealthColor(WorkflowHealthStatus status) => status switch
    {
        WorkflowHealthStatus.Valid => UiTheme.ActiveGreenColor,
        WorkflowHealthStatus.Warnings => UiTheme.WarningColor,
        _ => UiTheme.ErrorColor
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _repository.Changed -= OnRepositoryChanged;
        _registry.CatalogChanged -= OnRegistryCatalogChanged;
        _settingsBridge.SettingsChanged -= OnSettingsChangedForLocale;
    }

    private sealed class SnapshotWorkflowResolver(IReadOnlyList<WorkflowGraph> workflows) : IWorkflowResolver
    {
        public WorkflowGraph? Get(string id)
        {
            foreach (var wf in workflows)
            {
                if (string.Equals(wf.Id, id, StringComparison.Ordinal))
                    return wf;
            }
            return null;
        }
    }
}
