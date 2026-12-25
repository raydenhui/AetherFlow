using AetherFlow.Core.Runtime;
using Action = System.Action;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Compact, pinnable in-game Mini-HUD overlay (~320x68 px) showing glanceable workflow status
/// and quick Pause/Resume, Step, Emergency Stop, and Full HUD controls.
/// Runs inside FrameGuard, reads only lock-free <see cref="WorkflowRunner.LatestSnapshot"/>,
/// and performs zero synchronous disk I/O in <see cref="Draw"/>.
/// </summary>
public sealed class MiniHudWindow : Window
{
    private readonly Configuration _config;
    private readonly WorkflowRunner _runner;
    private readonly Action _openFullHud;

    private bool _openedByAutoShow;
    private string? _lastAutoShownRunId;

    public MiniHudWindow(Configuration config, WorkflowRunner runner, Action openFullHud)
        : base("AetherFlow Mini###AetherFlowMiniHud",
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar)
    {
        _config = config;
        _runner = runner;
        _openFullHud = openFullHud;

        AllowPinning = true;
        AllowClickthrough = false;
        ShowCloseButton = true;
        RespectCloseHotkey = false;
    }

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

        if (!_config.ShowMiniHudWhenRunning)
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
        var snap = _runner.LatestSnapshot;
        var statusColor = StatusColor(snap.Status);
        var isActive = snap.Status is RunStatus.Running or RunStatus.Paused;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f, 4f));
        try
        {
            // Row 1: status dot, workflow name, active node label, and step counter
            UiTheme.DrawStatusDot(statusColor, radius: 4.5f);
            ImGui.SameLine(0f, 4f);

            var wfLabel = string.IsNullOrWhiteSpace(snap.WorkflowName)
                ? "Idle"
                : TruncateLabel(snap.WorkflowName, 22);
            ImGui.TextColored(UiTheme.SectionColor, wfLabel);

            var nodeLabel = !string.IsNullOrWhiteSpace(snap.ActiveNodeLabel)
                ? TruncateLabel(snap.ActiveNodeLabel, 20)
                : (!string.IsNullOrWhiteSpace(snap.ActiveNodeId)
                    ? TruncateLabel(snap.ActiveNodeId, 20)
                    : snap.Status.ToString());
            ImGui.SameLine(0f, 8f);
            ImGui.TextColored(UiTheme.InfoAccentColor, nodeLabel);

            ImGui.SameLine(0f, 8f);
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
                if (ImGui.Button("Pause###miniPause"))
                    _runner.Pause("Paused from Mini-HUD");
            }
            else if (snap.Status == RunStatus.Paused)
            {
                if (UiTheme.DrawSuccessButton("Resume###miniResume"))
                    _runner.Resume();
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton("Step###miniStep"))
                    _runner.StepOver();
            }
            else
            {
                UiTheme.DrawStatusPill(statusColor, snap.Status.ToString());
            }

            if (isActive)
            {
                ImGui.SameLine();
                if (UiTheme.DrawDangerButton("STOP###miniStop"))
                    _runner.Stop("Stopped from Mini-HUD");
            }

            ImGui.SameLine();
            if (ImGui.Button("Full HUD###miniFullHud"))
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
