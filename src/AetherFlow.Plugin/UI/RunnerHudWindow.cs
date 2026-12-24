using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Thin, low-maintenance in-game ImGui Runner HUD + Variable Tweaker + Settings window.
/// Lets players start, pause, step, emergency-stop, tweak exposed workflow variables,
/// and launch the embedded localhost visual editor in one click.
/// </summary>
public sealed class RunnerHudWindow : Window
{
    private readonly Configuration _config;
    private readonly WorkflowRepository _repository;
    private readonly WorkflowRunner _runner;
    private readonly LocalWebBridge _webBridge;

    private IReadOnlyList<WorkflowGraph> _cachedWorkflows = [];
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;
    private readonly Dictionary<string, string> _variableInputs = new(StringComparer.Ordinal);
    private string? _loadedWorkflowId;
    private string? _lastUiNotice;

    public RunnerHudWindow(
        Configuration config,
        WorkflowRepository repository,
        WorkflowRunner runner,
        LocalWebBridge webBridge)
        : base("AetherFlow##RunnerHud", ImGuiWindowFlags.None)
    {
        _config = config;
        _repository = repository;
        _runner = runner;
        _webBridge = webBridge;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 340),
            MaximumSize = new Vector2(720, 900)
        };
    }

    public override void Draw()
    {
        RefreshWorkflowListIfStale();

        if (ImGui.BeginTabBar("##AetherFlowTabs"))
        {
            if (ImGui.BeginTabItem("Runner HUD"))
            {
                DrawRunnerTab();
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

        // Workflow selector
        var selected = _cachedWorkflows.FirstOrDefault(w => w.Id == _config.SelectedWorkflowId)
                       ?? _cachedWorkflows.FirstOrDefault();

        var preview = selected?.Name ?? "(No workflows found)";
        if (ImGui.BeginCombo("Workflow", preview))
        {
            foreach (var wf in _cachedWorkflows)
            {
                var isSelected = selected?.Id == wf.Id;
                if (ImGui.Selectable($"{wf.Name}##{wf.Id}", isSelected))
                {
                    _config.SelectedWorkflowId = wf.Id;
                    _config.Save();
                    selected = wf;
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
            _lastRefreshUtc = DateTimeOffset.MinValue;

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
            {
                try
                {
                    var overrides = BuildVariableOverrides(selected);
                    _ = _runner.StartAsync(selected, overrides);
                    _lastUiNotice = null;
                }
                catch (Exception ex)
                {
                    _lastUiNotice = ex.Message;
                }
            }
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
        if (!string.IsNullOrEmpty(snap.StatusReason))
            ImGui.TextWrapped($"Detail: {snap.StatusReason}");
        if (!string.IsNullOrEmpty(_lastUiNotice))
            ImGui.TextWrapped(_lastUiNotice);

        ImGui.Spacing();
        ImGui.TextDisabled("Global Emergency Stop: Ctrl + Shift + Backspace or /af stop");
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
            _config.WebServerPort = Math.Clamp(port, 1024, 65535);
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

    private void RefreshWorkflowListIfStale()
    {
        if ((DateTimeOffset.UtcNow - _lastRefreshUtc).TotalSeconds < 2.0) return;
        _lastRefreshUtc = DateTimeOffset.UtcNow;
        _cachedWorkflows = _repository.ListAll();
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
}
