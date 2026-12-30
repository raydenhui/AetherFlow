using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Localization;
using AetherFlow.Core.Runtime;
using Action = System.Action;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Compact, pinnable in-game Mini-HUD overlay (~320x68 px) showing glanceable workflow status
/// and quick Pause/Resume, Step, Emergency Stop, and Full HUD controls.
/// Runs inside FrameGuard, reads only lock-free <see cref="WorkflowRunner.LatestSnapshot"/>,
/// and performs zero synchronous disk I/O in <see cref="Draw"/>.
/// </summary>
public sealed class MiniHudWindow : Window, IDisposable
{
    private readonly WorkflowRunner _runner;
    private readonly IPluginSettingsStore _settings;
    private readonly IGameGateway _gateway;
    private readonly EmergencyStopCoordinator _emergencyStop;
    private readonly Action _openFullHud;
    private readonly IFontHandle? _cjkFont;

    private string _cachedLanguageSetting;
    private string _frameResolvedLanguage = LocalizationCatalog.DefaultLanguage;
    private bool _openedByAutoShow;
    private string? _lastAutoShownRunId;

    public MiniHudWindow(
        WorkflowRunner runner,
        IPluginSettingsStore settings,
        IGameGateway gateway,
        EmergencyStopCoordinator emergencyStop,
        Action openFullHud,
        IFontHandle? cjkFont = null)
        : base("AetherFlow Mini###AetherFlowMiniHud",
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar)
    {
        _runner = runner;
        _settings = settings;
        _gateway = gateway;
        _emergencyStop = emergencyStop;
        _openFullHud = openFullHud;
        _cjkFont = cjkFont;
        _cachedLanguageSetting = LocalizationCatalog.NormalizeSetting(_settings.GetSettings().Language);
        _settings.SettingsChanged += OnSettingsChanged;

        AllowPinning = true;
        AllowClickthrough = false;
        ShowCloseButton = true;
        RespectCloseHotkey = false;
    }

    private void OnSettingsChanged(PluginSettingsSnapshot snap)
        => Volatile.Write(ref _cachedLanguageSetting, snap.Language);

    private string T(string key) => LocalizationCatalog.Default.T(_frameResolvedLanguage, key);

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

    /// <summary>
    /// Manually toggles the Mini-HUD overlay (via Runner HUD sidebar button or /af mini).
    /// Clears the auto-show flag so a manually opened overlay stays open after a run finishes.
    /// </summary>
    public void ToggleManual()
    {
        IsOpen = !IsOpen;
        _openedByAutoShow = false;
        if (!IsOpen)
            _lastAutoShownRunId = _runner.LatestSnapshot.RunId;
    }

    /// <summary>
    /// Synchronizes optional auto-show/auto-hide visibility when <see cref="Configuration.ShowMiniHudWhenRunning"/>
    /// is enabled. Called inside <c>FrameGuard</c> before <c>WindowSystem.Draw()</c>.
    /// </summary>
    public void SyncAutoVisibility()
    {
        var snap = _runner.LatestSnapshot;
        var isActive = snap.Status is RunStatus.Running or RunStatus.Paused;

        if (!_settings.GetSettings().ShowMiniHudWhenRunning)
        {
            if (_openedByAutoShow && !isActive)
            {
                IsOpen = false;
                _openedByAutoShow = false;
            }
            return;
        }

        if (isActive)
        {
            var runId = snap.RunId;
            if (!IsOpen && !string.Equals(runId, _lastAutoShownRunId, StringComparison.Ordinal))
            {
                IsOpen = true;
                _openedByAutoShow = true;
                _lastAutoShownRunId = runId;
            }
        }
        else
        {
            _lastAutoShownRunId = null;
            if (_openedByAutoShow)
            {
                IsOpen = false;
                _openedByAutoShow = false;
            }
        }
    }

    public override void Draw()
    {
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

    public void Dispose()
    {
        _settings.SettingsChanged -= OnSettingsChanged;
    }

    private void DrawBody()
    {
        var snap = _runner.LatestSnapshot;
        var statusColor = StatusColor(snap.Status);
        var isActive = snap.Status is RunStatus.Running or RunStatus.Paused;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, UiTheme.Scale(4f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, UiTheme.Scale(6f, 4f));
        try
        {
            // Row 1: status dot, workflow name, active node label, and step counter
            UiTheme.DrawStatusDot(statusColor, radius: 4.5f);
            ImGui.SameLine(0f, UiTheme.Scale(4f));

            var wfLabel = string.IsNullOrWhiteSpace(snap.WorkflowName)
                ? T("run.idle")
                : TruncateLabel(snap.WorkflowName, 22);
            ImGui.TextColored(UiTheme.SectionColor, wfLabel);

            var nodeLabel = !string.IsNullOrWhiteSpace(snap.ActiveNodeLabel)
                ? TruncateLabel(snap.ActiveNodeLabel, 20)
                : (!string.IsNullOrWhiteSpace(snap.ActiveNodeId)
                    ? TruncateLabel(snap.ActiveNodeId, 20)
                    : StatusLabel(snap.Status));
            ImGui.SameLine(0f, UiTheme.Scale(8f));
            ImGui.TextColored(UiTheme.InfoAccentColor, nodeLabel);

            ImGui.SameLine(0f, UiTheme.Scale(8f));
            ImGui.TextDisabled($"#{snap.StepsExecuted}");

            if (snap.Status is RunStatus.Paused or RunStatus.Faulted or RunStatus.Aborted &&
                !string.IsNullOrWhiteSpace(snap.StatusReason))
            {
                var reasonColor = snap.Status == RunStatus.Paused ? UiTheme.WarningColor : UiTheme.ErrorColor;
                ImGui.TextColored(reasonColor, TruncateLabel(snap.StatusReason, 46));
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip(snap.StatusReason);
            }

            // Row 2: compact action controls
            if (snap.Status == RunStatus.Running)
            {
                if (ImGui.Button($"{T("run.pause")}###miniPause"))
                    _runner.Pause("Paused from Mini-HUD");
            }
            else if (snap.Status == RunStatus.Paused)
            {
                if (UiTheme.DrawSuccessButton($"{T("run.resume")}###miniResume"))
                    _runner.Resume();
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton($"{T("run.step")}###miniStep"))
                    _runner.StepOver();
            }
            else
            {
                UiTheme.DrawStatusPill(statusColor, StatusLabel(snap.Status));
            }

            if (isActive)
            {
                ImGui.SameLine();
                if (UiTheme.DrawDangerButton($"{T("run.stop")}###miniStop"))
                    _emergencyStop.Trigger("Stopped from Mini-HUD");
            }

            ImGui.SameLine();
            if (ImGui.Button($"{T("hud.fullHud")}###miniFullHud"))
                _openFullHud();
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private static string TruncateLabel(string text, int maxChars)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxChars ? trimmed : $"{trimmed[..(maxChars - 1)]}…";
    }

    private static Vector4 StatusColor(RunStatus status) => status switch
    {
        RunStatus.Running => UiTheme.ActiveGreenColor,
        RunStatus.Completed => UiTheme.ActiveGreenColor,
        RunStatus.Paused => UiTheme.WarningColor,
        RunStatus.Faulted or RunStatus.Aborted => UiTheme.ErrorColor,
        _ => UiTheme.MutedTextColor
    };
}
