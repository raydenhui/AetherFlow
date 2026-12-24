using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Thin, low-maintenance in-game ImGui Runner HUD + Variable Tweaker + History + Settings window.
/// Performs zero synchronous disk I/O in Draw(): workflow snapshots are loaded asynchronously
/// on startup, on WorkflowRepository.Changed, or on explicit Refresh and swapped via Volatile.Write.
/// </summary>
public sealed class RunnerHudWindow : Window, IDisposable
{
    private readonly Configuration _config;
    private readonly WorkflowRepository _repository;
    private readonly INodeRegistry _registry;
    private readonly WorkflowRunner _runner;
    private readonly LocalWebBridge _webBridge;

    private IReadOnlyList<WorkflowGraph> _cachedWorkflows = [];
    private IReadOnlyList<WorkflowLoadError> _loadErrors = [];
    private readonly Dictionary<string, string> _variableInputs = new(StringComparer.Ordinal);
    private readonly List<string> _lastValidationErrors = [];
    private string? _loadedWorkflowId;
    private string? _lastUiNotice;

    private int _refreshRunning;
    private int _refreshPending;
    private int _disposed;

    public RunnerHudWindow(
        Configuration config,
        WorkflowRepository repository,
        INodeRegistry registry,
        WorkflowRunner runner,
        LocalWebBridge webBridge)
        : base("AetherFlow##RunnerHud", ImGuiWindowFlags.None)
    {
        _config = config;
        _repository = repository;
        _registry = registry;
        _runner = runner;
        _webBridge = webBridge;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(380, 360),
            MaximumSize = new Vector2(760, 920)
        };

        _repository.Changed += OnRepositoryChanged;
        RequestWorkflowRefresh();
    }

    public override void Draw()
    {
        if (ImGui.BeginTabBar("##AetherFlowTabs"))
        {
            if (ImGui.BeginTabItem("Runner HUD"))
            {
                DrawRunnerTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("History"))
            {
                DrawHistoryTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Logs"))
            {
                DrawLogsTab();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Settings"))
            {
                DrawSettingsTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawRunnerTab()
    {
        var snap = _runner.LatestSnapshot;
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var loadErrors = Volatile.Read(ref _loadErrors);

        // Top bar: Web Editor status & Launch button
        if (_webBridge.IsRunning)
        {
            if (ImGui.Button("Open Visual Editor (Browser)"))
                OpenBrowser(_webBridge.EditorUrl);
            ImGui.SameLine();
            if (ImGui.Button("Copy URL"))
            {
                ImGui.SetClipboardText(_webBridge.EditorUrl);
                _lastUiNotice = "Copied authenticated editor URL to clipboard.";
            }
            ImGui.TextDisabled($"Loopback bridge: 127.0.0.1:{_webBridge.BoundPort}");
        }
        else
        {
            if (ImGui.Button("Start Local Web Editor Server"))
            {
                _webBridge.Start(_config.WebServerPort);
                OpenBrowser(_webBridge.EditorUrl);
            }
            ImGui.TextDisabled("Local web editor server is stopped.");
        }

        ImGui.Separator();

        // Workflow selector (reads immutable in-memory snapshot only)
        var selected = workflows.FirstOrDefault(w => w.Id == _config.SelectedWorkflowId)
                       ?? workflows.FirstOrDefault();

        var preview = selected?.Name ?? "(No workflows found)";
        if (ImGui.BeginCombo("Workflow", preview))
        {
            foreach (var wf in workflows)
            {
                var isSelected = selected?.Id == wf.Id;
                if (ImGui.Selectable($"{wf.Name}##{wf.Id}", isSelected))
                {
                    _config.SelectedWorkflowId = wf.Id;
                    _config.Save();
                    selected = wf;
                    _lastValidationErrors.Clear();
                    _lastUiNotice = null;
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
            RequestWorkflowRefresh();

        if (loadErrors.Count > 0)
        {
            ImGui.TextColored(
                new Vector4(1.0f, 0.72f, 0.25f, 1.0f),
                $"Warning: {loadErrors.Count} workflow file(s) failed to load.");
        }

        if (selected is not null && _loadedWorkflowId != selected.Id)
            SyncVariableInputs(selected);

        // Exposed variables (editable in-game without opening browser)
        if (selected is not null)
        {
            var exposed = selected.Variables.Where(kv => kv.Value.Exposed).ToList();
            if (exposed.Count > 0)
            {
                ImGui.Spacing();
                ImGui.TextUnformatted("Quick-Tweak Parameters:");
                foreach (var (key, def) in exposed)
                {
                    var label = string.IsNullOrWhiteSpace(def.Label) ? key : def.Label;
                    var val = _variableInputs.TryGetValue(key, out var existing) ? existing : def.Default.AsString();
                    if (ImGui.InputText($"{label}##var_{key}", ref val, 128))
                        _variableInputs[key] = val;
                }
            }
        }

        ImGui.Spacing();
        ImGui.Separator();

        // Controls
        var isRunning = snap.Status is RunStatus.Running or RunStatus.Paused;
        if (!isRunning)
        {
            if (ImGui.Button("Run") && selected is not null)
                TryStartSelectedWorkflow(selected, workflows);
        }
        else
        {
            if (snap.Status == RunStatus.Running)
            {
                if (ImGui.Button("Pause")) _runner.Pause();
            }
            else
            {
                if (ImGui.Button("Resume")) _runner.Resume();
                ImGui.SameLine();
                if (ImGui.Button("Step")) _runner.StepOver();
            }

            ImGui.SameLine();
            if (ImGui.Button("Emergency Stop"))
                _runner.Stop("Stopped from Runner HUD");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted($"Status: {snap.Status}  |  Steps: {snap.StepsExecuted}");
        if (!string.IsNullOrEmpty(snap.ActiveNodeId))
            ImGui.TextUnformatted($"Active Node: {snap.ActiveNodeId}");

        if (snap.CallStack is { Count: > 1 } callStack)
        {
            var chain = string.Join(" -> ", callStack.Select(static f => string.IsNullOrWhiteSpace(f.WorkflowName) ? f.WorkflowId : f.WorkflowName));
            ImGui.TextWrapped($"Call Depth: {callStack.Count} ({chain})");
        }

        if (!string.IsNullOrEmpty(snap.StatusReason))
            ImGui.TextWrapped($"Detail: {snap.StatusReason}");

        if (_lastValidationErrors.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(1.0f, 0.38f, 0.38f, 1.0f), "Validation Errors:");
            foreach (var err in _lastValidationErrors)
                ImGui.TextWrapped($"- {err}");
        }

        if (!string.IsNullOrEmpty(_lastUiNotice))
            ImGui.TextWrapped(_lastUiNotice);

        ImGui.Spacing();
        ImGui.TextDisabled("Global Emergency Stop: Ctrl + Shift + Backspace or /af stop");
    }

    private void DrawHistoryTab()
    {
        var runs = _runner.RecentRuns;
        if (runs.Count == 0)
        {
            ImGui.TextDisabled("No completed runs yet.");
            return;
        }

        if (ImGui.BeginChild("##HistoryScroll", new Vector2(0, 0), true))
        {
            for (var i = runs.Count - 1; i >= 0; i--)
            {
                var run = runs[i];
                var title = string.IsNullOrWhiteSpace(run.WorkflowName) ? run.WorkflowId : run.WorkflowName;
                ImGui.TextUnformatted($"{run.StartedAtUtc:HH:mm:ss}  [{run.Status}]  {title}");
                ImGui.TextDisabled($"Run {run.RunId}  |  Steps: {run.StepsExecuted}  |  Duration: {run.DurationMs:0} ms");
                if (!string.IsNullOrWhiteSpace(run.StatusReason))
                    ImGui.TextWrapped($"Reason: {run.StatusReason}");

                if (i > 0)
                    ImGui.Separator();
            }
        }
        ImGui.EndChild();
    }

    private void DrawLogsTab()
    {
        var logs = _runner.RecentLogs;
        if (ImGui.BeginChild("##LogScroll", new Vector2(0, 0), true))
        {
            for (var i = logs.Count - 1; i >= 0; i--)
            {
                var l = logs[i];
                var nodeTag = string.IsNullOrEmpty(l.NodeId) ? string.Empty : $"[{l.NodeId}] ";
                ImGui.TextWrapped($"{l.TimestampUtc:HH:mm:ss} [{l.Level}] {nodeTag}{l.Message}");
            }
        }
        ImGui.EndChild();
    }

    private void DrawSettingsTab()
    {
        var port = _config.WebServerPort;
        if (ImGui.InputInt("Loopback Port (1024-65535)", ref port))
        {
            _config.WebServerPort = Math.Clamp(port, Configuration.MinWebServerPort, Configuration.MaxWebServerPort);
            _config.Save();
        }

        var autoStart = _config.AutoStartWebServer;
        if (ImGui.Checkbox("Auto-start local web editor on plugin load", ref autoStart))
        {
            _config.AutoStartWebServer = autoStart;
            _config.Save();
        }

        if (_webBridge.IsRunning)
        {
            if (ImGui.Button("Stop Local Web Server"))
                _webBridge.Stop();
        }
        else
        {
            if (ImGui.Button("Start Local Web Server"))
                _webBridge.Start(_config.WebServerPort);
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Global Safety Supervisors");

        var abortLogout = _config.AbortOnLogout;
        if (ImGui.Checkbox("Abort on logout", ref abortLogout))
        {
            _config.AbortOnLogout = abortLogout;
            _config.Save();
        }

        var pauseDeath = _config.PauseOnDeath;
        if (ImGui.Checkbox("Pause on death / unconscious", ref pauseDeath))
        {
            _config.PauseOnDeath = pauseDeath;
            _config.Save();
        }

        var pauseZone = _config.PauseOnZoneChange;
        if (ImGui.Checkbox("Pause on unexpected zone change", ref pauseZone))
        {
            _config.PauseOnZoneChange = pauseZone;
            _config.Save();
        }
    }

    private void TryStartSelectedWorkflow(WorkflowGraph selected, IReadOnlyList<WorkflowGraph> cachedWorkflows)
    {
        _lastValidationErrors.Clear();
        _lastUiNotice = null;

        var resolver = new SnapshotWorkflowResolver(cachedWorkflows);
        var issues = WorkflowValidator.ValidateForRun(selected, _registry, resolver);
        foreach (var issue in issues)
        {
            if (issue.Severity == ValidationSeverity.Error)
                _lastValidationErrors.Add(issue.Message);
        }

        if (_lastValidationErrors.Count > 0)
            return;

        try
        {
            var overrides = BuildVariableOverrides(selected);
            _ = _runner.StartAsync(selected, overrides);
        }
        catch (Exception ex)
        {
            _lastUiNotice = ex.Message;
        }
    }

    private void OnRepositoryChanged(WorkflowRepositoryChangedEventArgs _) => RequestWorkflowRefresh();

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

    private void SyncVariableInputs(WorkflowGraph wf)
    {
        _loadedWorkflowId = wf.Id;
        _variableInputs.Clear();
        foreach (var (k, v) in wf.Variables)
            _variableInputs[k] = v.Default.AsString();
    }

    private Dictionary<string, WorkflowValue> BuildVariableOverrides(WorkflowGraph wf)
    {
        var dict = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, def) in wf.Variables)
        {
            if (!_variableInputs.TryGetValue(k, out var text)) continue;
            dict[k] = def.Type.ToLowerInvariant() switch
            {
                "int" when long.TryParse(text, out var l) => WorkflowValue.FromInt(l),
                "float" or "double" when double.TryParse(text, out var d) => WorkflowValue.FromDouble(d),
                "bool" when bool.TryParse(text, out var b) => WorkflowValue.FromBool(b),
                _ => WorkflowValue.FromString(text)
            };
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
            _lastUiNotice = $"Could not launch browser automatically ({ex.Message}); URL copied to clipboard.";
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _repository.Changed -= OnRepositoryChanged;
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
