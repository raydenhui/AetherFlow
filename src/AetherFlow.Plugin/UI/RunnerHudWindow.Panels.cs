using System.Globalization;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Diagnostics;
using AetherFlow.Core.Localization;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Web;

namespace AetherFlow.Plugin.UI;

public sealed partial class RunnerHudWindow
{
    private static readonly string[] LogLevelFilterOptions = ["ALL", "DEBUG", "INFO", "WARN", "ERROR"];
    private static readonly string[] LogLevelSettingOptions = ["DEBUG", "INFO", "WARN"];
    private static readonly string[] HistoryStatusFilterOptions = ["ALL", "Completed", "Faulted", "Aborted"];
    private static readonly string[] ThemeOptions = ["dark", "light"];
    private static readonly string[] EdgeStyleSettingOptions = ["bezier", "step", "straight"];
    private static readonly string[] WheelModeOptions = ["zoom", "auto", "pan"];
    private static readonly int[] WatchdogThresholdPresets = [50, 100, 250, 500, 1000];
    private static readonly TimeSpan LanStatusRefreshInterval = TimeSpan.FromSeconds(3);

    private int? _selectedTelemetryFrameDepth;
    private IReadOnlyList<PrivateNetworkInterface> _cachedLanInterfaces = [];
    private RemoteStatusSnapshot? _cachedLanStatus;
    private (RemotePairingCodeResponse Info, QrMatrix Matrix)? _activePairingQr;
    private readonly Dictionary<string, string> _deviceRenameInputs = new(StringComparer.Ordinal);
    private string? _editingDeviceId;
    private int? _lanPortDraft;
    private int _lanRefreshInFlight;
    private long _lastLanStatusPollTimestamp;

    private static string FormatLogLevelOption(string level) => level.ToUpperInvariant() switch
    {
        "DEBUG" => "DEBUG — Verbose transitions",
        "WARN" => "WARN — Warnings & errors only",
        _ => "INFO — Default"
    };

    private void DrawRunnerSection()
    {
        var snap = _runner.LatestSnapshot;
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var loadErrors = Volatile.Read(ref _loadErrors);

        var selected = workflows.FirstOrDefault(w => w.Id == _settingsBridge.SelectedWorkflowId)
                       ?? (workflows.Count > 0 ? workflows[0] : null);

        if (loadErrors.Count > 0)
        {
            UiTheme.DrawAlertBanner(
                IconFont,
                UiTheme.WarningColor,
                FontAwesomeIcon.ExclamationTriangle,
                $"{loadErrors.Count} workflow file(s) failed to load due to invalid JSON.",
                "runnerLoadWarn");
            ImGui.Spacing();
        }

        UiTheme.DrawCard(IconFont, "runnerWorkflowCard", T("hud.activeWorkflowControls"), () =>
        {
            var preview = selected?.Name ?? T("hud.noWorkflowsFound");
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(T("hud.workflow"));
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(220f), ImGui.GetContentRegionAvail().X - UiTheme.Scale(188f)));
            if (ImGui.BeginCombo("##runnerWfCombo", preview))
            {
                foreach (var wf in workflows)
                {
                    var isSel = selected?.Id == wf.Id;
                    if (ImGui.Selectable($"{wf.Name}##{wf.Id}", isSel))
                    {
                        _settingsBridge.SetSelectedWorkflowId(wf.Id);
                        selected = wf;
                        _lastValidationErrors.Clear();
                    }
                }
                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (ImGui.Button($"{T("hud.edit")}###runnerEdit") && selected is not null)
                RequestOpenWorkflowInEditor(selected, switchToWorkflowsSection: true);

            ImGui.SameLine();
            if (ImGui.Button($"{T("common.refresh")}###runnerRefresh"))
                RequestWorkflowRefresh();

            if (selected is not null && _loadedWorkflowId != selected.Id)
                SyncVariableInputs(selected);

            if (selected is not null && !string.IsNullOrWhiteSpace(selected.Description))
            {
                ImGui.Spacing();
                ImGui.TextDisabled(selected.Description);
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var isRunning = snap.Status is RunStatus.Running or RunStatus.Paused;
            if (!isRunning)
            {
                ImGui.BeginDisabled(selected is null);
                if (UiTheme.DrawSuccessButton($"{T("run.workflow")}###runnerRun") && selected is not null)
                    TryStartSelectedWorkflow(selected, workflows);
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton($"{T("run.dryRun")}###runnerDryRun") && selected is not null)
                    TryStartSelectedWorkflow(selected, workflows, dryRun: true);
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip("Simulate workflow logic without clicking live FFXIV UI (read-only game state still evaluates).");
                ImGui.EndDisabled();
            }
            else
            {
                if (snap.Status == RunStatus.Running)
                {
                    if (ImGui.Button($"{T("run.pause")}###runnerPause")) _runner.Pause();
                }
                else
                {
                    if (UiTheme.DrawSuccessButton($"{T("run.resume")}###runnerResume")) _runner.Resume();
                    ImGui.SameLine();
                    if (UiTheme.DrawAccentButton($"{T("run.stepOver")}###runnerStep")) _runner.StepOver();
                    ImGui.SameLine();
                    if (UiTheme.DrawAccentButton($"{T("run.stepInto")}###runnerStepInto")) _runner.StepInto();
                    ImGui.SameLine();
                    var canStepOut = (snap.CallStack?.Count ?? 0) > 1;
                    ImGui.BeginDisabled(!canStepOut);
                    if (ImGui.Button($"{T("run.stepOut")}###runnerStepOut")) _runner.StepOut();
                    ImGui.EndDisabled();
                }

                ImGui.SameLine();
                if (UiTheme.DrawDangerButton($"{T("hud.emergencyStop")}###runnerStop"))
                    _emergencyStop.Trigger("Stopped from Runner HUD");
            }

            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled($"{T("hud.emergencyStop")}: Ctrl + Shift + Backspace / /af stop");
        }, FontAwesomeIcon.Play);

        ImGui.Spacing();
        var trigStatus = _triggerEngine.GetStatusSnapshot();
        UiTheme.DrawCard(IconFont, "runnerTriggersCard", $"{T("triggers.title")} ({trigStatus.ArmedWorkflowCount} armed · {trigStatus.ActiveTriggerCount} active)", () =>
        {
            if (trigStatus.Armed)
            {
                if (UiTheme.DrawDangerButton($"{T("triggers.disarmAll")}###hudDisarmTriggers"))
                {
                    var disarmToken = _triggerEngine.RequestDisarmImmediate();
                    RunBackgroundIo(() =>
                    {
                        _triggerEngine.CompleteDisarm("Disarmed from Runner HUD", disarmToken);
                        return "Disarmed automatic workflow triggers.";
                    });
                }
            }
            else
            {
                if (UiTheme.DrawSuccessButton($"{T("triggers.arm")}###hudArmTriggers"))
                {
                    RunBackgroundIo(() =>
                    {
                        _triggerEngine.SetArmed(true);
                        return "Armed automatic workflow triggers.";
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(trigStatus.DisarmReason))
            {
                ImGui.SameLine();
                ImGui.TextColored(UiTheme.WarningColor, $"({trigStatus.DisarmReason})");
            }

            if (selected is not null)
            {
                ImGui.SameLine();
                var wfEnabled = selected.TriggersEnabled;
                var trigCount = selected.Triggers?.Count ?? 0;
                if (ImGui.Checkbox($"Enable triggers for '{selected.Name}' ({trigCount})###hudWfTrig", ref wfEnabled))
                {
                    var targetId = selected.Id;
                    var nextEnabled = wfEnabled;
                    RunBackgroundIo(() =>
                    {
                        _triggerEngine.SetWorkflowEnabled(targetId, nextEnabled);
                        return nextEnabled
                            ? $"Enabled automatic triggers for '{targetId}'."
                            : $"Disabled automatic triggers for '{targetId}'.";
                    });
                }
            }
        }, FontAwesomeIcon.Bolt);

        if (selected is not null)
        {
            var exposed = selected.Variables.Where(static kv => kv.Value.Exposed).ToList();
            if (exposed.Count > 0)
            {
                ImGui.Spacing();
                UiTheme.DrawCard(IconFont, "runnerVarsCard", T("hud.quickTweak"), () =>
                {
                    if (ImGui.BeginTable("###runnerVarsTable", 3,
                            ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
                    {
                        ImGui.TableSetupColumn("Parameter", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(190f));
                        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(64f));

                        foreach (var (key, def) in exposed)
                        {
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            ImGui.AlignTextToFramePadding();
                            var label = string.IsNullOrWhiteSpace(def.Label) ? key : def.Label;
                            ImGui.TextUnformatted(label);

                            ImGui.TableNextColumn();
                            ImGui.SetNextItemWidth(-1f);
                            var val = _variableInputs.TryGetValue(key, out var existing) ? existing : def.Default.AsString();
                            if (string.Equals(def.Type, "bool", StringComparison.OrdinalIgnoreCase))
                            {
                                var b = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                                if (ImGui.Checkbox($"##var_bool_{key}", ref b))
                                    _variableInputs[key] = b ? "true" : "false";
                            }
                            else if (ImGui.InputText($"##var_{key}", ref val, 128))
                            {
                                _variableInputs[key] = val;
                            }

                            ImGui.TableNextColumn();
                            ImGui.AlignTextToFramePadding();
                            ImGui.TextDisabled(def.Type);
                        }

                        ImGui.EndTable();
                    }
                }, FontAwesomeIcon.SlidersH);
            }
        }

        ImGui.Spacing();
        UiTheme.DrawCard(IconFont, "runnerStatusCard", "Execution Telemetry", () =>
        {
            UiTheme.DrawStatusPill(StatusColor(snap.Status), $"Status: {snap.Status}");
            if (snap.IsDryRun)
            {
                ImGui.SameLine(0f, UiTheme.Scale(14f));
                UiTheme.DrawStatusPill(UiTheme.WarningColor, "DRY RUN");
            }
            ImGui.SameLine(0f, UiTheme.Scale(18f));
            ImGui.TextUnformatted($"Steps: {snap.StepsExecuted}");
            if (!string.IsNullOrEmpty(snap.ActiveNodeId))
            {
                ImGui.SameLine(0f, UiTheme.Scale(18f));
                ImGui.TextColored(UiTheme.InfoAccentColor, $"Active Node: {snap.ActiveNodeId}");
            }

            ExecutionFrameSnapshot? inspectedFrame = snap.ActiveFrame;
            if (snap.CallStack is { Count: > 1 } callStack)
            {
                if (_selectedTelemetryFrameDepth is int selDepth && selDepth >= 0 && selDepth < callStack.Count)
                    inspectedFrame = callStack[selDepth];
                else
                    _selectedTelemetryFrameDepth = null;

                ImGui.Spacing();
                ImGui.TextDisabled($"{T("subwf.callStack")} ({callStack.Count}):");
                for (var i = 0; i < callStack.Count; i++)
                {
                    var frame = callStack[i];
                    if (i > 0)
                    {
                        ImGui.SameLine(0f, UiTheme.Scale(4f));
                        ImGui.TextDisabled("›");
                    }
                    ImGui.SameLine(0f, UiTheme.Scale(4f));
                    var frameLabel = string.IsNullOrWhiteSpace(frame.WorkflowName) ? frame.WorkflowId : frame.WorkflowName;
                    var isInspected = inspectedFrame is not null && frame.Depth == inspectedFrame.Depth;
                    var isTop = i == callStack.Count - 1;
                    var btnLabel = $"[{frame.Depth}] {frameLabel}{(isTop ? " *" : string.Empty)}###csFrame_{frame.Depth}";
                    if (isInspected)
                    {
                        if (UiTheme.DrawAccentButton(btnLabel))
                            _selectedTelemetryFrameDepth = isTop ? null : frame.Depth;
                    }
                    else
                    {
                        if (ImGui.SmallButton(btnLabel))
                            _selectedTelemetryFrameDepth = isTop ? null : frame.Depth;
                    }
                }
            }
            else
            {
                _selectedTelemetryFrameDepth = null;
            }

            var frameWorkflow = inspectedFrame is not null
                ? workflows.FirstOrDefault(w => string.Equals(w.Id, inspectedFrame.WorkflowId, StringComparison.Ordinal)) ?? selected
                : selected;

            if (TryFindActiveLoopProgress(snap, inspectedFrame, frameWorkflow, out var loopLabel, out var loopCurrent, out var loopTotal))
            {
                ImGui.Spacing();
                if (loopTotal > 0)
                {
                    var pct = Math.Clamp((float)loopCurrent / loopTotal, 0f, 1f);
                    ImGui.TextColored(UiTheme.BranchPurpleColor, $"Loop: {loopLabel} — Iter {loopCurrent} / {loopTotal}");
                    ImGui.ProgressBar(pct, new Vector2(-1f, UiTheme.Scale(6f)), string.Empty);
                }
                else
                {
                    ImGui.TextColored(UiTheme.BranchPurpleColor, $"Loop: {loopLabel} — Iter {loopCurrent}");
                }
            }

            if (!string.IsNullOrEmpty(snap.StatusReason))
                ImGui.TextWrapped($"Detail: {snap.StatusReason}");

            if (snap.Status is RunStatus.Running or RunStatus.Paused)
            {
                DrawLiveVariablesTelemetryTable(snap, inspectedFrame, frameWorkflow);
            }

            if (_lastValidationErrors.Count > 0)
            {
                ImGui.Spacing();
                foreach (var err in _lastValidationErrors)
                    ImGui.TextColored(UiTheme.ErrorColor, $"• {err}");
            }
        }, FontAwesomeIcon.InfoCircle);
    }

    private static bool TryFindActiveLoopProgress(
        RunSnapshot snap,
        ExecutionFrameSnapshot? frame,
        WorkflowGraph? workflow,
        out string label,
        out int current,
        out int total)
    {
        label = string.Empty;
        current = 0;
        total = 0;

        var pins = frame?.NodePins ?? snap.NodePins;
        if (pins.Count == 0)
            return false;

        var activeNodeId = frame?.ActiveNodeId ?? snap.ActiveNodeId;
        string? bestNodeId = null;
        int bestCurrent = 0;
        int bestTotal = 0;
        var bestScore = -1;

        foreach (var (nodeId, pin) in pins)
        {
            if (pin.Outputs is null || pin.Outputs.Count == 0)
                continue;

            var hasIter = TryReadPinInt(pin.Outputs, "iteration", out var cur) && cur >= 0;
            if (!hasIter)
                hasIter = TryReadPinInt(pin.Outputs, "iterations", out cur) && cur >= 0;
            if (!hasIter)
                continue;

            var hasTotal = TryReadPinInt(pin.Outputs, "totalIterations", out var tot);
            if (!hasTotal)
                hasTotal = TryReadPinInt(pin.Outputs, "maxIterations", out tot);
            if (!hasTotal)
                continue;

            var score = 0;
            if (string.Equals(nodeId, activeNodeId, StringComparison.Ordinal))
                score += 100;
            if (string.Equals(pin.Status, "running", StringComparison.OrdinalIgnoreCase))
                score += 50;
            else if (pin.Outputs.ContainsKey("iteration"))
                score += 20;

            if (score > bestScore)
            {
                bestScore = score;
                bestNodeId = nodeId;
                bestCurrent = cur;
                bestTotal = tot > 0 ? tot : 0;
            }
        }

        if (bestNodeId is null)
            return false;

        var node = workflow?.Nodes.FirstOrDefault(n => string.Equals(n.Id, bestNodeId, StringComparison.Ordinal));
        label = !string.IsNullOrWhiteSpace(node?.Label) ? node.Label : bestNodeId;
        current = bestCurrent;
        total = bestTotal;
        return true;
    }

    private static bool TryReadPinInt(IReadOnlyDictionary<string, WorkflowValue> outputs, string key, out int value)
    {
        value = 0;
        if (!outputs.TryGetValue(key, out var raw))
            return false;

        if (raw.Kind == WorkflowValueKind.Int)
        {
            value = (int)Math.Clamp(raw.IntValue, int.MinValue, int.MaxValue);
            return true;
        }
        if (raw.Kind == WorkflowValueKind.Double && !double.IsNaN(raw.DoubleValue) && !double.IsInfinity(raw.DoubleValue))
        {
            value = (int)Math.Clamp(raw.DoubleValue, int.MinValue, int.MaxValue);
            return true;
        }
        return false;
    }

    private static void DrawLiveVariablesTelemetryTable(RunSnapshot snap, ExecutionFrameSnapshot? frame, WorkflowGraph? workflow)
    {
        var liveVars = frame?.Variables ?? snap.ActiveVariables;
        var frameSuffix = frame is not null && frame.Depth > 0
            ? $" — {(string.IsNullOrWhiteSpace(frame.WorkflowName) ? frame.WorkflowId : frame.WorkflowName)}"
            : string.Empty;
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.CategoryHeaderBg);
        var open = ImGui.CollapsingHeader($"Live Variables{frameSuffix} ({liveVars.Count})###liveVarsHeader", ImGuiTreeNodeFlags.DefaultOpen);
        ImGui.PopStyleColor();
        if (!open)
            return;

        if (liveVars.Count == 0)
        {
            ImGui.TextDisabled("No active runtime variables.");
            return;
        }

        var declared = workflow?.Variables;
        if (!ImGui.BeginTable("###liveVarsTable", 3,
                ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            return;
        }

        ImGui.TableSetupColumn("Variable", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(170f));
        ImGui.TableSetupColumn("Live Value", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(76f));
        ImGui.TableHeadersRow();

        foreach (var (key, val) in liveVars)
        {
            ImGui.TableNextRow();
            WorkflowVariable? def = null;
            var isDeclared = declared is not null && declared.TryGetValue(key, out def);
            var liveStr = val.AsString();
            var changed = isDeclared && def is not null && !string.Equals(liveStr, def.Default.AsString(), StringComparison.Ordinal);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(key);

            ImGui.TableNextColumn();
            if (changed)
                ImGui.TextColored(UiTheme.WarningColor, liveStr);
            else
                ImGui.TextUnformatted(liveStr);

            ImGui.TableNextColumn();
            ImGui.TextColored(isDeclared ? UiTheme.InfoAccentColor : UiTheme.MutedTextColor, isDeclared ? "Declared" : "Runtime");
        }

        ImGui.EndTable();
    }

    private void DrawGameStateSection()
    {
        var gs = _gateway.LatestSnapshot;

        UiTheme.DrawCard(IconFont, "gsOverviewCard", "Live FFXIV Snapshot (Lock-Free 20 Hz)", () =>
        {
            UiTheme.DrawStatusPill(
                gs.IsLoggedIn ? UiTheme.ActiveGreenColor : UiTheme.MutedTextColor,
                gs.IsLoggedIn ? "Character Logged In" : "Offline / Title Screen");
            ImGui.SameLine(0f, UiTheme.Scale(16f));
            ImGui.TextDisabled("Click any expression chip to copy canonical syntax (legacy aliases in tooltips).");
            ImGui.Spacing();

            var clearBtnWidth = string.IsNullOrEmpty(_gameStateFilter) ? 0f : UiTheme.Scale(64f);
            ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(180f), ImGui.GetContentRegionAvail().X - clearBtnWidth - (clearBtnWidth > 0f ? UiTheme.Scale(8f) : 0f)));
            ImGui.InputTextWithHint("##gsFilter", "Filter metrics, namespaces, or legacy aliases...", ref _gameStateFilter, 128);
            if (!string.IsNullOrEmpty(_gameStateFilter))
            {
                ImGui.SameLine();
                if (ImGui.Button("Clear###gsFilterClear", new Vector2(UiTheme.Scale(58f), 0f)))
                    _gameStateFilter = string.Empty;
            }

            var filter = _gameStateFilter.Trim();
            var hasFilter = filter.Length > 0;
            var anyGroupVisible = false;

            ImGui.Spacing();

            // 1. Character
            var charTitleMatch = MatchesGameStateFilter(filter, "Character", "character");
            var showGil = charTitleMatch || MatchesGameStateFilter(filter, "Gil", "character.gil", "gil()");
            var showPosX = charTitleMatch || MatchesGameStateFilter(filter, "Position X", "character.pos.x");
            var showPosY = charTitleMatch || MatchesGameStateFilter(filter, "Position Y", "character.pos.y");
            var showPosZ = charTitleMatch || MatchesGameStateFilter(filter, "Position Z", "character.pos.z");
            var showLoggedIn = charTitleMatch || MatchesGameStateFilter(filter, "Logged In", "character.isLoggedIn", "isLoggedIn()");
            var showOccupied = charTitleMatch || MatchesGameStateFilter(filter, "Occupied", "character.isOccupied", "isOccupied()");
            var showCutscene = charTitleMatch || MatchesGameStateFilter(filter, "In Cutscene", "Cutscene", "character.isInCutscene");
            var showCombat = charTitleMatch || MatchesGameStateFilter(filter, "Combat", "character.isInCombat", "isInCombat()");
            var showMounted = charTitleMatch || MatchesGameStateFilter(filter, "Mounted", "character.isMounted", "isMounted()");
            var showDead = charTitleMatch || MatchesGameStateFilter(filter, "Dead", "character.isDead", "isDead()");
            var matchedConds = gs.ActiveConditions
                .Where(c => !hasFilter || charTitleMatch || MatchesGameStateFilter(filter, "Conditions", "character.hasCondition", "hasCondition", c))
                .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var showConds = !hasFilter || charTitleMatch || matchedConds.Count > 0 || MatchesGameStateFilter(filter, "Conditions", "character.hasCondition", "hasCondition");

            if (!hasFilter || showGil || showPosX || showPosY || showPosZ || showLoggedIn || showOccupied || showCutscene || showCombat || showMounted || showDead || showConds)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader($"Character ({gs.ActiveConditions.Count} conditions)###gsGrpChar", defaultOpen: true, forceOpen: hasFilter))
                {
                    if (showGil || showPosX || showPosY || showPosZ)
                    {
                        if (BeginGameStateTable("###gsCharTable"))
                        {
                            if (showGil) DrawGameStateRow("Gil", gs.Gil.ToString("N0", CultureInfo.InvariantCulture), "character.gil", "gil()");
                            if (showPosX) DrawGameStateRow("Position X", gs.PlayerPosition.X.ToString("0.00", CultureInfo.InvariantCulture), "character.pos.x");
                            if (showPosY) DrawGameStateRow("Position Y", gs.PlayerPosition.Y.ToString("0.00", CultureInfo.InvariantCulture), "character.pos.y");
                            if (showPosZ) DrawGameStateRow("Position Z", gs.PlayerPosition.Z.ToString("0.00", CultureInfo.InvariantCulture), "character.pos.z");
                            ImGui.EndTable();
                        }
                    }

                    if (showLoggedIn || showOccupied || showCutscene || showCombat || showMounted || showDead)
                    {
                        ImGui.Spacing();
                        var placed = false;
                        if (showLoggedIn) { DrawFlagBadge("Logged In", gs.IsLoggedIn, UiTheme.ActiveGreenColor, "character.isLoggedIn", "isLoggedIn()"); placed = true; }
                        if (showOccupied) { if (placed) ImGui.SameLine(); DrawFlagBadge("Occupied", gs.IsOccupied, UiTheme.WarningColor, "character.isOccupied", "isOccupied()"); placed = true; }
                        if (showCutscene) { if (placed) ImGui.SameLine(); DrawFlagBadge("Cutscene", gs.IsInCutscene, UiTheme.WarningColor, "character.isInCutscene"); placed = true; }
                        if (showCombat) { if (placed) ImGui.SameLine(); DrawFlagBadge("Combat", gs.IsInCombat, UiTheme.ErrorColor, "character.isInCombat", "isInCombat()"); placed = true; }
                        if (showMounted) { if (placed) ImGui.SameLine(); DrawFlagBadge("Mounted", gs.IsMounted, UiTheme.WarningColor, "character.isMounted", "isMounted()"); placed = true; }
                        if (showDead) { if (placed) ImGui.SameLine(); DrawFlagBadge("Dead", gs.IsDead, UiTheme.ErrorColor, "character.isDead", "isDead()"); }
                    }

                    if (showConds)
                    {
                        ImGui.Spacing();
                        ImGui.TextColored(UiTheme.SectionColor, $"Active Conditions ({gs.ActiveConditions.Count})");
                        if (matchedConds.Count == 0)
                        {
                            ImGui.TextDisabled("None");
                        }
                        else
                        {
                            var first = true;
                            foreach (var cond in matchedConds)
                            {
                                if (!first) ImGui.SameLine();
                                first = false;
                                if (ImGui.SmallButton($"{cond}##condChip_{cond}"))
                                {
                                    var expr = $"character.hasCondition(\"{cond}\")";
                                    ImGui.SetClipboardText(expr);
                                    SetFeedback($"Copied {expr} to clipboard.", isError: false);
                                }
                                if (ImGui.IsItemHovered())
                                    UiTheme.DrawWrappedTooltip($"Click to copy character.hasCondition(\"{cond}\")\nLegacy alias: hasCondition(\"{cond}\")");
                            }
                        }
                    }
                    ImGui.Spacing();
                }
            }

            // 2. World
            var worldTitleMatch = MatchesGameStateFilter(filter, "World", "world");
            var showTerritory = worldTitleMatch || MatchesGameStateFilter(filter, "Territory ID", "world.territoryId", "territoryId()");
            var showPosDist = worldTitleMatch || MatchesGameStateFilter(filter, "Player Position", "world.distanceTo", "distanceTo(x, y, z)");
            var showZoning = worldTitleMatch || MatchesGameStateFilter(filter, "Zoning", "world.isBetweenAreas", "isBetweenAreas()");
            var showBoundByDuty = worldTitleMatch || MatchesGameStateFilter(filter, "Bound by Duty", "Duty", "world.isBoundByDuty");
            if (!hasFilter || showTerritory || showPosDist || showZoning || showBoundByDuty)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader("World###gsGrpWorld", defaultOpen: true, forceOpen: hasFilter))
                {
                    if (showTerritory || showPosDist)
                    {
                        if (BeginGameStateTable("###gsWorldTable"))
                        {
                            if (showTerritory) DrawGameStateRow("Territory ID", gs.TerritoryType.ToString(CultureInfo.InvariantCulture), "world.territoryId", "territoryId()");
                            if (showPosDist) DrawGameStateRow("Player Position", $"{gs.PlayerPosition.X:0.0}, {gs.PlayerPosition.Y:0.0}, {gs.PlayerPosition.Z:0.0}", "world.distanceTo(x, y, z)", "distanceTo(x, y, z)", wrapTemplate: false);
                            ImGui.EndTable();
                        }
                    }
                    if (showZoning || showBoundByDuty)
                    {
                        ImGui.Spacing();
                        var placed = false;
                        if (showZoning) { DrawFlagBadge("Zoning", gs.IsBetweenAreas, UiTheme.WarningColor, "world.isBetweenAreas", "isBetweenAreas()"); placed = true; }
                        if (showBoundByDuty) { if (placed) ImGui.SameLine(); DrawFlagBadge("Bound by Duty", gs.IsBoundByDuty, UiTheme.WarningColor, "world.isBoundByDuty"); }
                    }
                    ImGui.Spacing();
                }
            }

            // 3. Target
            var targetTitleMatch = MatchesGameStateFilter(filter, "Target", "target");
            var showTargetName = targetTitleMatch || MatchesGameStateFilter(filter, "Target Name", "target.name", "targetName()");
            var showTargetId = targetTitleMatch || MatchesGameStateFilter(filter, "Target DataId", "target.dataId", "targetDataId()");
            var showTargetDist = targetTitleMatch || MatchesGameStateFilter(filter, "Target Distance", "target.distance");
            if (!hasFilter || showTargetName || showTargetId || showTargetDist)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader("Target###gsGrpTarget", defaultOpen: true, forceOpen: hasFilter))
                {
                    if (BeginGameStateTable("###gsTargetTable"))
                    {
                        if (showTargetName) DrawGameStateRow("Target Name", string.IsNullOrEmpty(gs.TargetName) ? "(None)" : gs.TargetName, "target.name", "targetName()");
                        if (showTargetId) DrawGameStateRow("Target DataId", gs.TargetDataId.ToString(CultureInfo.InvariantCulture), "target.dataId", "targetDataId()");
                        if (showTargetDist) DrawGameStateRow("Target Distance", $"{gs.TargetDistance:0.1}y", "target.distance");
                        ImGui.EndTable();
                    }
                    ImGui.Spacing();
                }
            }

            // 4. Inventory
            var invTitleMatch = MatchesGameStateFilter(filter, "Inventory", "inventory", "watched");
            var showInvCount = invTitleMatch || MatchesGameStateFilter(filter, "Total / HQ Count", "inventory.count", "itemCount");
            var showInvNq = invTitleMatch || MatchesGameStateFilter(filter, "NQ Count", "inventory.nq");
            var showInvHq = invTitleMatch || MatchesGameStateFilter(filter, "HQ Count", "inventory.hq");
            var showInvHas = invTitleMatch || MatchesGameStateFilter(filter, "Has Quantity", "inventory.has");
            var watchedItems = gs.WatchedItems;
            var matchedWatched = watchedItems
                .Where(item => !hasFilter || invTitleMatch || MatchesGameStateFilter(
                    filter,
                    item.Name,
                    item.ItemId.ToString(CultureInfo.InvariantCulture),
                    $"#{item.ItemId}",
                    item.IsPinned ? "Pinned" : null,
                    item.IsAutoDiscovered ? "Auto" : null))
                .ToList();

            if (!hasFilter || showInvCount || showInvNq || showInvHq || showInvHas || matchedWatched.Count > 0)
            {
                anyGroupVisible = true;
                var invHeader = watchedItems.Count > 0
                    ? $"Inventory ({watchedItems.Count} watched)###gsGrpInventory"
                    : "Inventory###gsGrpInventory";
                if (DrawGameStateGroupHeader(invHeader, defaultOpen: true, forceOpen: hasFilter))
                {
                    DrawWatchedInventoryPinBar(watchedItems);
                    ImGui.Spacing();

                    if (watchedItems.Count == 0)
                    {
                        ImGui.TextDisabled("No watched items yet. Open or run a workflow, or pin an item above.");
                    }
                    else if (matchedWatched.Count == 0)
                    {
                        ImGui.TextDisabled($"No watched items match \"{filter}\".");
                    }
                    else
                    {
                        DrawWatchedInventoryTable(matchedWatched);
                    }

                    if (showInvCount || showInvNq || showInvHq || showInvHas)
                    {
                        ImGui.Spacing();
                        ImGui.TextColored(UiTheme.SectionColor, "Inventory Expression Helpers");
                        if (BeginGameStateTable("###gsInvTable"))
                        {
                            if (showInvCount) DrawGameStateRow("Total / HQ Count", "Micro-Dispatched", "inventory.count(itemId, true)", "itemCount(itemId, true)", wrapTemplate: false);
                            if (showInvNq) DrawGameStateRow("NQ Count", "Micro-Dispatched", "inventory.nq(itemId)", wrapTemplate: false);
                            if (showInvHq) DrawGameStateRow("HQ Count", "Micro-Dispatched", "inventory.hq(itemId)", wrapTemplate: false);
                            if (showInvHas) DrawGameStateRow("Has Quantity", "Micro-Dispatched", "inventory.has(itemId, 1, false)", wrapTemplate: false);
                            ImGui.EndTable();
                        }
                    }

                    ImGui.Spacing();
                }
            }

            // 5. Leves
            var levesTitleMatch = MatchesGameStateFilter(filter, "Leves", "leves");
            var showLeveAllow = levesTitleMatch || MatchesGameStateFilter(filter, "Leve Allowances", "leves.allowances", "leveAllowances()");
            var showLeveAcc = levesTitleMatch || MatchesGameStateFilter(filter, "Accepted Leves", "leves.accepted", "acceptedLeves()");
            if (!hasFilter || showLeveAllow || showLeveAcc)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader("Leves###gsGrpLeves", defaultOpen: true, forceOpen: hasFilter))
                {
                    if (BeginGameStateTable("###gsLevesTable"))
                    {
                        if (showLeveAllow) DrawGameStateRow("Leve Allowances", gs.LeveAllowances.ToString(CultureInfo.InvariantCulture), "leves.allowances", "leveAllowances()");
                        if (showLeveAcc) DrawGameStateRow("Accepted Leves", gs.AcceptedLeveQuests.ToString(CultureInfo.InvariantCulture), "leves.accepted", "acceptedLeves()");
                        ImGui.EndTable();
                    }
                    ImGui.Spacing();
                }
            }

            // 6. UI & Addons
            var uiTitleMatch = MatchesGameStateFilter(filter, "UI & Addons", "ui.addonVisible", "addonVisible");
            var showDutyPopped = uiTitleMatch || MatchesGameStateFilter(filter, "Duty Popped", "ContentsFinderConfirm", "ui.isDutyPopped");
            var matchedAddons = gs.VisibleAddons
                .Where(a => !hasFilter || uiTitleMatch || MatchesGameStateFilter(filter, a))
                .OrderBy(static a => a, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!hasFilter || uiTitleMatch || showDutyPopped || matchedAddons.Count > 0)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader($"UI & Addons ({gs.VisibleAddons.Count})###gsGrpUi", defaultOpen: true, forceOpen: hasFilter))
                {
                    if (showDutyPopped)
                    {
                        DrawFlagBadge("Duty Popped", gs.IsDutyPopped, UiTheme.WarningColor, "ui.isDutyPopped");
                        ImGui.Spacing();
                    }
                    if (matchedAddons.Count == 0)
                    {
                        ImGui.TextDisabled("No tracked UI addons open.");
                    }
                    else
                    {
                        var first = true;
                        foreach (var addon in matchedAddons)
                        {
                            if (!first) ImGui.SameLine();
                            first = false;
                            if (ImGui.SmallButton($"{addon}##addonChip_{addon}"))
                            {
                                var expr = $"ui.addonVisible(\"{addon}\")";
                                ImGui.SetClipboardText(expr);
                                SetFeedback($"Copied {expr} to clipboard.", isError: false);
                            }
                            if (ImGui.IsItemHovered())
                                UiTheme.DrawWrappedTooltip($"Click to copy ui.addonVisible(\"{addon}\")\nLegacy alias: addonVisible(\"{addon}\")");
                        }
                    }
                    ImGui.Spacing();
                }
            }

            // 7. Crafting
            var craftTitleMatch = MatchesGameStateFilter(filter, "Crafting", "crafting.isCrafting");
            if (!hasFilter || craftTitleMatch)
            {
                anyGroupVisible = true;
                var isCrafting = gs.ActiveConditions.Contains("Crafting");
                if (DrawGameStateGroupHeader("Crafting###gsGrpCrafting", defaultOpen: true, forceOpen: hasFilter))
                {
                    DrawFlagBadge("Crafting", isCrafting, UiTheme.WarningColor, "crafting.isCrafting", "hasCondition(\"Crafting\")");
                    ImGui.Spacing();
                }
            }

            // 8. Extensions
            var extTitleMatch = MatchesGameStateFilter(filter, "Extensions", "ext.");
            var extCount = gs.ExtensionValues?.Sum(static kv => kv.Value.Count) ?? 0;
            if (!hasFilter || extTitleMatch || extCount > 0)
            {
                anyGroupVisible = true;
                if (DrawGameStateGroupHeader($"Extensions ({extCount})###gsGrpExtensions", defaultOpen: extCount > 0, forceOpen: hasFilter))
                {
                    if (gs.ExtensionValues is null || extCount == 0)
                    {
                        ImGui.TextDisabled("No extension state providers registered yet.");
                    }
                    else if (BeginGameStateTable("###gsExtTable"))
                    {
                        foreach (var (extNs, fields) in gs.ExtensionValues.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                        {
                            foreach (var (field, val) in fields.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                            {
                                var expr = $"ext.{extNs}.{field}";
                                if (!hasFilter || extTitleMatch || MatchesGameStateFilter(filter, expr, val.AsString()))
                                    DrawGameStateRow($"{extNs}.{field}", val.AsString(), expr);
                            }
                        }
                        ImGui.EndTable();
                    }
                    ImGui.Spacing();
                }
            }

            if (hasFilter && !anyGroupVisible)
                ImGui.TextDisabled($"No game state metrics match \"{filter}\".");
        }, FontAwesomeIcon.Gamepad);
    }

    private static bool MatchesGameStateFilter(string filter, params string?[] fields)
    {
        if (string.IsNullOrEmpty(filter))
            return true;

        foreach (var field in fields)
        {
            if (!string.IsNullOrEmpty(field) && field.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool DrawGameStateGroupHeader(string label, bool defaultOpen, bool forceOpen)
    {
        var flags = defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        if (forceOpen)
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);

        ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.CategoryHeaderBg);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, UiTheme.CardHeaderBg);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, UiTheme.SidebarNavActiveBg);
        try
        {
            return ImGui.CollapsingHeader(label, flags);
        }
        finally
        {
            ImGui.PopStyleColor(3);
        }
    }

    private static bool BeginGameStateTable(string id)
    {
        if (!ImGui.BeginTable(id, 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            return false;

        ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(170f));
        ImGui.TableSetupColumn("Live Value", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Expression", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(230f));
        return true;
    }

    private void DrawGameStateRow(string label, string value, string expr, string? legacyAlias = null, bool wrapTemplate = true)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(UiTheme.InfoAccentColor, value);

        ImGui.TableNextColumn();
        var copyText = wrapTemplate ? $"{{{{ {expr} }}}}" : expr;
        if (ImGui.SmallButton($"{expr}##gs_{expr}"))
        {
            ImGui.SetClipboardText(copyText);
            SetFeedback($"Copied {copyText} to clipboard.", isError: false);
        }
        if (ImGui.IsItemHovered())
        {
            var tip = legacyAlias is not null
                ? $"Click to copy {copyText}\nLegacy alias: {legacyAlias}"
                : $"Click to copy {copyText}";
            UiTheme.DrawWrappedTooltip(tip);
        }
    }

    private void DrawFlagBadge(string label, bool active, Vector4 activeColor, string expr, string? legacyAlias = null)
    {
        var color = active ? activeColor : UiTheme.MutedTextColor;
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        if (ImGui.SmallButton($"{(active ? "●" : "○")} {label}##flag_{expr}"))
        {
            ImGui.SetClipboardText(expr);
            SetFeedback($"Copied {expr} to clipboard.", isError: false);
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
        {
            var tip = legacyAlias is not null
                ? $"Click to copy {expr}\nLegacy alias: {legacyAlias}"
                : $"Click to copy {expr}";
            UiTheme.DrawWrappedTooltip(tip);
        }
    }

    private void DrawHistorySection()
    {
        var runs = _historyStore.GetSummaries();
        var maxRecords = _historyStore.MaxRecords;

        UiTheme.DrawCard(IconFont, "historyCard", $"Execution History ({runs.Count} / {maxRecords} stored)", () =>
        {
            ImGui.SetNextItemWidth(UiTheme.Scale(220f));
            ImGui.InputTextWithHint("###histSearch", "Filter by workflow, run ID, error...", ref _historySearchFilter, 128);
            ImGui.SameLine();

            foreach (var st in HistoryStatusFilterOptions)
            {
                var active = string.Equals(_historyStatusFilter, st, StringComparison.OrdinalIgnoreCase);
                if (active ? UiTheme.DrawAccentButton($"{st}###hf_{st}") : ImGui.Button($"{st}###hf_{st}"))
                    _historyStatusFilter = st;
                ImGui.SameLine();
            }

            var ctrlHeld = ImGui.GetIO().KeyCtrl;
            ImGui.BeginDisabled(!ctrlHeld || runs.Count == 0);
            if (UiTheme.DrawDangerButton($"{T("exec.clearAll")}###histClearAll"))
            {
                RunBackgroundIoAsync(async () =>
                {
                    var deleted = await _historyStore.ClearAsync().ConfigureAwait(false);
                    _uiThreadCallbacks.Enqueue(() =>
                    {
                        _selectedHistoryRunId = null;
                        _loadedHistoryDetail = null;
                        _historyDetailError = null;
                    });
                    return $"Cleared {deleted} execution history record(s).";
                });
            }
            ImGui.EndDisabled();
            if (!ctrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                UiTheme.DrawWrappedTooltip(T("hud.holdCtrlClearHistory"));

            ImGui.Spacing();

            if (runs.Count == 0)
            {
                ImGui.TextDisabled(T("hud.noRunsRecorded"));
                return;
            }

            var q = _historySearchFilter.Trim();
            _filteredHistoryRuns.Clear();
            foreach (var r in runs)
            {
                if (!string.Equals(_historyStatusFilter, "ALL", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(r.Status.ToString(), _historyStatusFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (q.Length > 0 &&
                    !r.RunId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !r.WorkflowId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !(r.WorkflowName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(r.ErrorCode?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(r.StatusReason?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                _filteredHistoryRuns.Add(r);
            }

            var availHeight = Math.Max(UiTheme.Scale(220f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(8f));
            var tableHeight = _selectedHistoryRunId is not null ? Math.Max(UiTheme.Scale(140f), availHeight * 0.45f) : availHeight;

            if (ImGui.BeginTable("###historyTable", 6,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, tableHeight)))
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(92f));
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(90f));
                ImGui.TableSetupColumn("Workflow", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Steps / Time", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(118f));
                ImGui.TableSetupColumn("Detail", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(95f));
                ImGui.TableHeadersRow();

                var runCount = _filteredHistoryRuns.Count;
                if (runCount > 0)
                {
                    var clipper = ImGui.ImGuiListClipper();
                    try
                    {
                        clipper.Begin(runCount);
                        while (clipper.Step())
                        {
                            var start = Math.Max(0, clipper.DisplayStart);
                            var end = Math.Min(runCount, clipper.DisplayEnd);
                            for (var i = start; i < end; i++)
                            {
                                var run = _filteredHistoryRuns[i];
                                var title = string.IsNullOrWhiteSpace(run.WorkflowName) ? run.WorkflowId : run.WorkflowName;
                                var isSel = string.Equals(_selectedHistoryRunId, run.RunId, StringComparison.Ordinal);

                                ImGui.TableNextRow();
                                ImGui.PushID(run.RunId);

                                ImGui.TableNextColumn();
                                ImGui.TextDisabled(run.StartedAtUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));

                                ImGui.TableNextColumn();
                                UiTheme.DrawStatusPill(StatusColor(run.Status), run.Status.ToString());

                                ImGui.TableNextColumn();
                                if (ImGui.Selectable($"{CollapseNewlines(title)}###hrow", isSel))
                                    RequestLoadHistoryDetail(run.RunId);

                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted($"{run.StepsExecuted} / {run.DurationMs:0}ms");

                                ImGui.TableNextColumn();
                                var detailText = !string.IsNullOrWhiteSpace(run.ErrorCode)
                                    ? $"[{run.ErrorCode}] {run.StatusReason}"
                                    : (string.IsNullOrWhiteSpace(run.StatusReason) ? "—" : run.StatusReason);
                                ImGui.TextUnformatted(CollapseNewlines(detailText));
                                if (!string.IsNullOrWhiteSpace(run.StatusReason) && ImGui.IsItemHovered())
                                    UiTheme.DrawWrappedTooltip(detailText, 480f);

                                ImGui.TableNextColumn();
                                if (ImGui.SmallButton("Del###hdel"))
                                {
                                    var targetRunId = run.RunId;
                                    RunBackgroundIoAsync(async () =>
                                    {
                                        await _historyStore.DeleteAsync(targetRunId).ConfigureAwait(false);
                                        _uiThreadCallbacks.Enqueue(() =>
                                        {
                                            if (string.Equals(_selectedHistoryRunId, targetRunId, StringComparison.Ordinal))
                                            {
                                                _selectedHistoryRunId = null;
                                                _loadedHistoryDetail = null;
                                            }
                                        });
                                        return $"Deleted execution record '{targetRunId}'.";
                                    });
                                }

                                ImGui.PopID();
                            }
                        }
                    }
                    finally
                    {
                        if (!clipper.IsNull)
                        {
                            clipper.End();
                            clipper.Destroy();
                        }
                    }
                }

                ImGui.EndTable();
            }

            if (_selectedHistoryRunId is not null)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                DrawLoadedHistoryDetailPane();
            }
        }, FontAwesomeIcon.History);
    }

    private void RequestLoadHistoryDetail(string runId)
    {
        _selectedHistoryRunId = runId;
        _loadedHistoryDetail = null;
        _historyDetailError = null;
        _loadingHistoryDetail = true;

        RunBackgroundIoAsync(async () =>
        {
            var detail = await _historyStore.GetDetailAsync(runId).ConfigureAwait(false);
            _uiThreadCallbacks.Enqueue(() =>
            {
                if (!string.Equals(_selectedHistoryRunId, runId, StringComparison.Ordinal))
                    return;

                _loadingHistoryDetail = false;
                if (detail is null)
                    _historyDetailError = $"Record '{runId}' has expired or was deleted.";
                else
                    _loadedHistoryDetail = detail;
            });
            return detail is null ? $"Execution record '{runId}' expired." : $"Loaded execution trace for '{runId}'.";
        });
    }

    private void DrawLoadedHistoryDetailPane()
    {
        if (_loadingHistoryDetail)
        {
            ImGui.TextDisabled($"Loading trace for run '{_selectedHistoryRunId}'...");
            return;
        }

        if (!string.IsNullOrEmpty(_historyDetailError))
        {
            ImGui.TextColored(UiTheme.WarningColor, _historyDetailError);
            return;
        }

        if (_loadedHistoryDetail is not { } detail)
            return;

        ImGui.TextColored(UiTheme.SectionColor, $"Run {detail.Summary.RunId} — {detail.Summary.WorkflowName} ({detail.Summary.TriggerSource})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy JSON###histCopyJson"))
        {
            ImGui.SetClipboardText(WorkflowJson.Serialize(detail));
            SetFeedback($"Copied execution detail JSON for '{detail.Summary.RunId}'.", isError: false);
        }

        if (ImGui.BeginTabBar("###histDetailTabs"))
        {
            if (ImGui.BeginTabItem($"Node Trace ({detail.Trace.Count})###htTrace"))
            {
                if (detail.TraceTruncated)
                    ImGui.TextColored(UiTheme.WarningColor, "Trace truncated (showing first 50 + latest 450 steps).");

                if (detail.Trace.Count == 0)
                {
                    ImGui.TextDisabled("No trace steps recorded.");
                }
                else if (ImGui.BeginTable("###htTraceTable", 4,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, Math.Max(UiTheme.Scale(140f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(4f)))))
                {
                    ImGui.TableSetupScrollFreeze(0, 1);
                    ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(44f));
                    ImGui.TableSetupColumn("Node", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Status / Time", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(130f));
                    ImGui.TableSetupColumn("Detail", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableHeadersRow();

                    var traceCount = detail.Trace.Count;
                    var clipper = ImGui.ImGuiListClipper();
                    try
                    {
                        clipper.Begin(traceCount);
                        while (clipper.Step())
                        {
                            var start = Math.Max(0, clipper.DisplayStart);
                            var end = Math.Min(traceCount, clipper.DisplayEnd);
                            for (var i = start; i < end; i++)
                            {
                                var step = detail.Trace[i];
                                var indent = step.Depth > 0 ? new string(' ', step.Depth * 2) : string.Empty;
                                var label = string.IsNullOrWhiteSpace(step.NodeLabel) ? step.NodeId : step.NodeLabel;
                                var statusText = CollapseNewlines(step.Status).ToUpperInvariant();
                                var color = string.Equals(step.Status, "faulted", StringComparison.OrdinalIgnoreCase)
                                    ? UiTheme.ErrorColor
                                    : UiTheme.ActiveGreenColor;
                                var hasError = !string.IsNullOrWhiteSpace(step.ErrorMessage);
                                var fullError = hasError ? $"[{step.ErrorCode}] {step.ErrorMessage}" : string.Empty;

                                ImGui.TableNextRow();

                                ImGui.TableNextColumn();
                                ImGui.TextDisabled($"#{step.Seq}");

                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted(CollapseNewlines($"{indent}{label} ({step.NodeId})"));
                                if (ImGui.IsItemHovered())
                                {
                                    var tip = hasError
                                        ? $"#{step.Seq} {label} ({step.NodeId}) · {statusText} · {step.ElapsedMs}ms\n{fullError}"
                                        : $"#{step.Seq} {label} ({step.NodeId}) · {statusText} · {step.ElapsedMs}ms";
                                    UiTheme.DrawWrappedTooltip(tip, 480f);
                                }

                                ImGui.TableNextColumn();
                                ImGui.TextColored(color, $"[{statusText}] {step.ElapsedMs}ms");

                                ImGui.TableNextColumn();
                                if (hasError)
                                {
                                    ImGui.TextColored(UiTheme.ErrorColor, CollapseNewlines(fullError));
                                    if (ImGui.IsItemHovered())
                                        UiTheme.DrawWrappedTooltip(fullError, 480f);
                                }
                                else
                                {
                                    ImGui.TextDisabled("—");
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (!clipper.IsNull)
                        {
                            clipper.End();
                            clipper.Destroy();
                        }
                    }

                    ImGui.EndTable();
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem($"Logs ({detail.Logs.Count})###htLogs"))
            {
                if (detail.LogsTruncated)
                    ImGui.TextColored(UiTheme.WarningColor, "Logs truncated to per-run cap.");

                if (detail.Logs.Count == 0)
                {
                    ImGui.TextDisabled("No logs recorded for this run.");
                }
                else if (ImGui.BeginTable("###htLogsTable", 4,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, Math.Max(UiTheme.Scale(140f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(4f)))))
                {
                    ImGui.TableSetupScrollFreeze(0, 1);
                    ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(66f));
                    ImGui.TableSetupColumn("Level", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(58f));
                    ImGui.TableSetupColumn("Node", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(110f));
                    ImGui.TableSetupColumn("Message", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableHeadersRow();

                    var logCount = detail.Logs.Count;
                    var clipper = ImGui.ImGuiListClipper();
                    try
                    {
                        clipper.Begin(logCount);
                        while (clipper.Step())
                        {
                            var start = Math.Max(0, clipper.DisplayStart);
                            var end = Math.Min(logCount, clipper.DisplayEnd);
                            for (var i = start; i < end; i++)
                                DrawSingleLineLogTableRow(detail.Logs[i]);
                        }
                    }
                    finally
                    {
                        if (!clipper.IsNull)
                        {
                            clipper.End();
                            clipper.Destroy();
                        }
                    }

                    ImGui.EndTable();
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem($"Variables ({detail.FinalVariables.Count})###htVars"))
            {
                if (ImGui.BeginChild("###htVarsScroll", new Vector2(0f, Math.Max(UiTheme.Scale(140f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(4f))), true))
                {
                    if (detail.FinalVariables.Count == 0)
                        ImGui.TextDisabled("No workflow variables recorded.");
                    else
                    {
                        foreach (var (k, v) in detail.FinalVariables)
                            ImGui.TextWrapped($"{k} = {v.AsString()}");
                    }
                }
                ImGui.EndChild();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawLogsSection()
    {
        var logs = _runner.RecentLogs;
        UiTheme.DrawCard(IconFont, "logsCard", $"Engine Console Logs ({logs.Count})", () =>
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Filter:");
            ImGui.SameLine();
            for (var i = 0; i < LogLevelFilterOptions.Length; i++)
            {
                var lvl = LogLevelFilterOptions[i];
                var active = string.Equals(_logLevelFilter, lvl, StringComparison.OrdinalIgnoreCase);
                if (active ? UiTheme.DrawAccentButton($"{lvl}##logf_{lvl}") : ImGui.Button($"{lvl}##logf_{lvl}"))
                    _logLevelFilter = lvl;
                ImGui.SameLine();
            }

            if (ImGui.Button("Clear Logs###clearLogsBtn"))
            {
                _runner.ClearLogs();
                logs = [];
                SetFeedback("Cleared engine console logs.", isError: false);
            }

            // Row 2: Case-insensitive log search + Clear search + Copy Logs
            var copyLabel = T("hud.copyLogs");
            var copyBtnWidth = MathF.Max(UiTheme.Scale(96f), ImGui.CalcTextSize(copyLabel).X + ImGui.GetStyle().FramePadding.X * 2f + UiTheme.Scale(8f));
            var clearSearchWidth = string.IsNullOrEmpty(_logSearchFilter) ? 0f : UiTheme.Scale(56f);
            var spacing = clearSearchWidth > 0f ? UiTheme.Scale(16f) : UiTheme.Scale(8f);
            ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(180f), ImGui.GetContentRegionAvail().X - copyBtnWidth - clearSearchWidth - spacing));
            ImGui.InputTextWithHint("###logSearch", T("console.filterPlaceholder"), ref _logSearchFilter, 128);
            if (!string.IsNullOrEmpty(_logSearchFilter))
            {
                ImGui.SameLine();
                if (ImGui.Button("Clear###logSearchClear", new Vector2(clearSearchWidth, 0f)))
                    _logSearchFilter = string.Empty;
            }

            _filteredLogEntries.Clear();
            var query = _logSearchFilter.Trim();
            for (var i = logs.Count - 1; i >= 0; i--)
            {
                var entry = logs[i];
                if (!MatchesLogFilter(entry, _logLevelFilter, query))
                    continue;
                _filteredLogEntries.Add(entry);
            }

            ImGui.SameLine();
            ImGui.BeginDisabled(_filteredLogEntries.Count == 0);
            if (ImGui.Button($"{copyLabel}###copyLogsBtn", new Vector2(copyBtnWidth, 0f)))
            {
                var text = FormatLogsForClipboard(_filteredLogEntries);
                ImGui.SetClipboardText(text);
                SetFeedback($"Copied {_filteredLogEntries.Count} log line(s) to clipboard.", isError: false);
            }
            ImGui.EndDisabled();

            ImGui.Spacing();
            if (logs.Count == 0)
            {
                ImGui.TextDisabled("No log entries yet.");
            }
            else if (_filteredLogEntries.Count == 0)
            {
                ImGui.TextDisabled("No log entries match the current filter.");
            }
            else if (ImGui.BeginTable("###logsTable", 4,
                ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(0f, Math.Max(UiTheme.Scale(260f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(6f)))))
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(66f));
                ImGui.TableSetupColumn("Level", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(58f));
                ImGui.TableSetupColumn("Node", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(110f));
                ImGui.TableSetupColumn("Message", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();

                var filteredCount = _filteredLogEntries.Count;
                var clipper = ImGui.ImGuiListClipper();
                try
                {
                    clipper.Begin(filteredCount);
                    while (clipper.Step())
                    {
                        var start = Math.Max(0, clipper.DisplayStart);
                        var end = Math.Min(filteredCount, clipper.DisplayEnd);
                        for (var i = start; i < end; i++)
                            DrawSingleLineLogTableRow(_filteredLogEntries[i]);
                    }
                }
                finally
                {
                    if (!clipper.IsNull)
                    {
                        clipper.End();
                        clipper.Destroy();
                    }
                }

                ImGui.EndTable();
            }
        }, FontAwesomeIcon.FileAlt);
    }

    private static bool MatchesLogFilter(RunLogEntry entry, string levelFilter, string trimmedQuery)
        => LogLevelFilter.MatchesFilter(entry.Level, entry.NodeId, entry.Message, levelFilter, trimmedQuery);

    private static string FormatLogsForClipboard(IReadOnlyList<RunLogEntry> entries)
    {
        if (entries.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(entries.Count * 64);
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0)
                sb.AppendLine();
            var e = entries[i];
            sb.Append(LogLevelFilter.FormatLineForClipboard(e.TimestampUtc.ToLocalTime(), e.Level, e.NodeId, e.Message));
        }

        return sb.ToString();
    }

    private static string CollapseNewlines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        if (text.IndexOfAny(['\r', '\n']) < 0)
            return text;
        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ');
    }

    private static Vector4 LogLevelColor(string? level) => LogLevelFilter.ParseEntrySeverity(level) switch
    {
        LogSeverity.Error => UiTheme.ErrorColor,
        LogSeverity.Warn => UiTheme.WarningColor,
        LogSeverity.Debug => UiTheme.MutedTextColor,
        _ => UiTheme.InfoAccentColor
    };

    private static void DrawSingleLineLogTableRow(RunLogEntry entry)
    {
        var upperLevel = LogLevelFilter.NormalizeEntryLevel(entry.Level);
        var timeText = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.TextDisabled(timeText);

        ImGui.TableNextColumn();
        ImGui.TextColored(LogLevelColor(upperLevel), $"[{upperLevel}]");

        ImGui.TableNextColumn();
        if (string.IsNullOrEmpty(entry.NodeId))
            ImGui.TextDisabled("—");
        else
            ImGui.TextDisabled(CollapseNewlines(entry.NodeId));

        ImGui.TableNextColumn();
        ImGui.TextUnformatted(CollapseNewlines(entry.Message));
        if (ImGui.IsItemHovered())
        {
            var nodePart = string.IsNullOrEmpty(entry.NodeId) ? string.Empty : $" [{entry.NodeId}]";
            UiTheme.DrawWrappedTooltip($"[{timeText}] [{upperLevel}]{nodePart}\n{entry.Message}", 480f);
        }
    }

    private void DrawSettingsSection()
    {
        var snap = _settingsBridge.GetSettings();

        UiTheme.DrawCard(IconFont, "settingsLangCard", T("hud.languageCard"), () =>
        {
            var currentLang = LocalizationCatalog.NormalizeSetting(snap.Language);
            ImGui.SetNextItemWidth(UiTheme.Scale(260f));
            if (ImGui.BeginCombo($"{T("hud.language")}###setLang", LanguageOptionLabel(currentLang)))
            {
                foreach (var langOpt in LocalizationCatalog.ValidLanguageSettings)
                {
                    var selected = string.Equals(currentLang, langOpt, StringComparison.Ordinal);
                    if (ImGui.Selectable($"{LanguageOptionLabel(langOpt)}###langOpt_{langOpt}", selected))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { Language = langOpt });
                }
                ImGui.EndCombo();
            }

            var resolved = ResolvedLanguage;
            var isCjk = LocalizationCatalog.IsCjk(resolved);
            var cjkAvailable = _cjkFont is { Available: true };
            if (isCjk && !cjkAvailable)
            {
                ImGui.TextColored(UiTheme.WarningColor, T("settings.cjkFontUnavailable"));
            }
            else
            {
                ImGui.TextDisabled(T("settings.cjkFontNote"));
            }
        }, FontAwesomeIcon.Language);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsSafetyCard", T("hud.safetyCard"), () =>
        {
            var abortLogout = snap.AbortOnLogout;
            if (ImGui.Checkbox("Abort active workflow on logout", ref abortLogout))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { AbortOnLogout = abortLogout });

            var pauseDeath = snap.PauseOnDeath;
            if (ImGui.Checkbox("Pause active workflow on death / unconscious", ref pauseDeath))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnDeath = pauseDeath });

            var pauseZone = snap.PauseOnZoneChange;
            if (ImGui.Checkbox("Pause active workflow on unexpected zone change", ref pauseZone))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnZoneChange = pauseZone });

            var pauseCutscene = snap.PauseOnCutscene;
            if (ImGui.Checkbox("Pause active workflow on cutscene", ref pauseCutscene))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnCutscene = pauseCutscene });

            var pauseDutyPop = snap.PauseOnDutyPop;
            if (ImGui.Checkbox("Pause active workflow on Duty Finder pop (ContentsFinderConfirm)", ref pauseDutyPop))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnDutyPop = pauseDutyPop });

            var pauseTell = snap.PauseOnTell;
            if (ImGui.Checkbox("Pause active workflow on incoming Tell (opt-in)", ref pauseTell))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnTell = pauseTell });

            var pauseGmChat = snap.PauseOnGmChat;
            if (ImGui.Checkbox("Abort active workflow immediately on GM chat", ref pauseGmChat))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PauseOnGmChat = pauseGmChat });

            var disarmTriggers = snap.DisarmTriggersOnEmergencyStop;
            if (ImGui.Checkbox("Auto-disarm workflow triggers on Emergency Stop / /af stop", ref disarmTriggers))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DisarmTriggersOnEmergencyStop = disarmTriggers });

            ImGui.Spacing();
            var watchdog = snap.StuckWatchdogThreshold;
            ImGui.SetNextItemWidth(UiTheme.Scale(140f));
            if (ImGui.InputInt("Stuck Loop Watchdog (0 = off, 5–100)", ref watchdog, 1, 5))
            {
                if (snap.StuckWatchdogThreshold >= PluginSettingsSnapshot.MinStuckWatchdogThreshold &&
                    watchdog is > 0 and < PluginSettingsSnapshot.MinStuckWatchdogThreshold)
                {
                    watchdog = 0;
                }
                else if (snap.StuckWatchdogThreshold == 0 &&
                         watchdog is > 0 and < PluginSettingsSnapshot.MinStuckWatchdogThreshold)
                {
                    watchdog = PluginSettingsSnapshot.MinStuckWatchdogThreshold;
                }
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { StuckWatchdogThreshold = watchdog });
            }
            UiTheme.DrawHelpMarker("Pauses if the same game.* action node repeats N consecutive times without changing Territory, Gil, Leves, or visible UI addons. Set to 0 to disable.");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var autoMiniHud = snap.ShowMiniHudWhenRunning;
            if (ImGui.Checkbox("Auto-show compact pinned Mini-HUD while running or paused", ref autoMiniHud))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { ShowMiniHudWhenRunning = autoMiniHud });

            ImGui.SameLine();
            if (ImGui.Button(_isMiniHudOpen() ? $"{T("hud.hideMiniHud")}###setMiniToggle" : $"{T("hud.showMiniHud")}###setMiniToggle"))
                _toggleMiniHud();

            ImGui.Spacing();
            ImGui.TextDisabled($"Global Emergency Stop Hotkey: {snap.EmergencyStopHotkey} (or /af stop)  |  Mini-HUD: /af mini");
        }, FontAwesomeIcon.ShieldAlt);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsBridgeCard", T("hud.bridgeCard"), () =>
        {
            var port = snap.WebServerPort;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt("Loopback Port (1024-65535)", ref port))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { WebServerPort = port });

            var autoStart = snap.AutoStartWebServer;
            if (ImGui.Checkbox("Auto-start local Web Studio server on plugin load", ref autoStart))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { AutoStartWebServer = autoStart });

            ImGui.Spacing();
            if (_webBridge.IsRunning)
            {
                if (UiTheme.DrawDangerButton("Stop Web Server"))
                {
                    RunBackgroundIo(() =>
                    {
                        _webBridge.Stop();
                        return "Stopped local Web Bridge.";
                    });
                }
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton("Restart on Configured Port"))
                {
                    var targetPort = snap.WebServerPort;
                    RunBackgroundIo(() =>
                    {
                        _webBridge.Stop();
                        _webBridge.Start(targetPort);
                        return $"Restarted Web Bridge on 127.0.0.1:{_webBridge.BoundPort}.";
                    });
                }
            }
            else
            {
                if (UiTheme.DrawSuccessButton("Start Web Server"))
                {
                    var targetPort = snap.WebServerPort;
                    RunBackgroundIo(() =>
                    {
                        _webBridge.Start(targetPort);
                        return $"Started Web Bridge on 127.0.0.1:{_webBridge.BoundPort}.";
                    });
                }
            }
        }, FontAwesomeIcon.Globe);

        ImGui.Spacing();

        DrawLanRemoteSettingsCard(snap);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsStudioCard", T("hud.studioCard"), () =>
        {
            var timeout = snap.DefaultNodeTimeoutMs;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt("Default Node Timeout (ms)", ref timeout, 500, 2000))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DefaultNodeTimeoutMs = timeout });

            var retries = snap.DefaultMaxRetries;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt("Default Max Retries", ref retries, 1, 2))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DefaultMaxRetries = retries });

            ImGui.Spacing();
            ImGui.SetNextItemWidth(UiTheme.Scale(180f));
            if (ImGui.BeginCombo($"{T("settings.studioTheme")}###setTheme", snap.Theme))
            {
                foreach (var t in ThemeOptions)
                {
                    if (ImGui.Selectable(t, snap.Theme == t))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { Theme = t });
                }
                ImGui.EndCombo();
            }

            ImGui.SetNextItemWidth(UiTheme.Scale(180f));
            if (ImGui.BeginCombo($"{T("settings.defaultWireStyle")}###setEdgeStyle", snap.DefaultEdgeStyle))
            {
                foreach (var st in EdgeStyleSettingOptions)
                {
                    if (ImGui.Selectable(st, snap.DefaultEdgeStyle == st))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DefaultEdgeStyle = st });
                }
                ImGui.EndCombo();
            }

            var floatLoops = snap.FloatLoopEdgesAboveNodes;
            if (ImGui.Checkbox("Float loop wires above node cards", ref floatLoops))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { FloatLoopEdgesAboveNodes = floatLoops });

            var arrows = snap.ShowEdgeArrows;
            if (ImGui.Checkbox("Show directional arrows on wires", ref arrows))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { ShowEdgeArrows = arrows });

            var snapGrid = snap.SnapToGrid;
            if (ImGui.Checkbox("Snap nodes to 24px grid", ref snapGrid))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { SnapToGrid = snapGrid });

            var autoFit = snap.AutoFitOnOpen;
            if (ImGui.Checkbox("Auto-fit view on workflow open", ref autoFit))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { AutoFitOnOpen = autoFit });

            var showMinimap = snap.ShowMinimap;
            if (ImGui.Checkbox("Show canvas minimap", ref showMinimap))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { ShowMinimap = showMinimap });

            ImGui.SetNextItemWidth(UiTheme.Scale(180f));
            if (ImGui.BeginCombo("Canvas Wheel Mode", snap.CanvasWheelMode))
            {
                foreach (var wm in WheelModeOptions)
                {
                    if (ImGui.Selectable(wm, snap.CanvasWheelMode == wm))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { CanvasWheelMode = wm });
                }
                ImGui.EndCombo();
            }

            ImGui.Spacing();
            if (ImGui.Button($"{T("hud.resetAllSettings")}###setResetAll"))
            {
                _settingsBridge.ResetSettings();
                SetFeedback("Reset plugin and studio settings to defaults.", isError: false);
            }
        }, FontAwesomeIcon.SlidersH);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsHistoryCard", T("hud.historyCard"), () =>
        {
            var persist = snap.PersistExecutionHistory;
            if (ImGui.Checkbox("Persist execution history across restarts###setPersistHist", ref persist))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { PersistExecutionHistory = persist });

            var maxHistory = snap.MaxExecutionHistoryRecords;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt("Max Stored Executions (10-1000)###setMaxHist", ref maxHistory, 10, 50))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { MaxExecutionHistoryRecords = maxHistory });

            ImGui.TextDisabled("Presets:");
            foreach (var preset in WatchdogThresholdPresets)
            {
                ImGui.SameLine();
                if (snap.MaxExecutionHistoryRecords == preset
                    ? UiTheme.DrawAccentButton($"{preset}###histPre_{preset}")
                    : ImGui.SmallButton($"{preset}###histPre_{preset}"))
                {
                    _settingsBridge.UpdateSettings(new PluginSettingsUpdate { MaxExecutionHistoryRecords = preset });
                }
            }

            var maxLogs = snap.MaxLogsPerRunRecord;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt("Max Logs Per Run (50-2000)###setMaxLogsRun", ref maxLogs, 50, 100))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { MaxLogsPerRunRecord = maxLogs });

            ImGui.Spacing();
            var ctrlHeld = ImGui.GetIO().KeyCtrl;
            ImGui.BeginDisabled(!ctrlHeld);
            if (UiTheme.DrawDangerButton($"{T("exec.clearAll")}###setClearHist"))
            {
                RunBackgroundIoAsync(async () =>
                {
                    var deleted = await _historyStore.ClearAsync().ConfigureAwait(false);
                    _uiThreadCallbacks.Enqueue(() =>
                    {
                        _selectedHistoryRunId = null;
                        _loadedHistoryDetail = null;
                    });
                    return $"Cleared {deleted} stored execution record(s).";
                });
            }
            ImGui.EndDisabled();
            if (!ctrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                UiTheme.DrawWrappedTooltip(T("hud.holdCtrlClearHistory"));
        }, FontAwesomeIcon.History);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsDiagnosticsCard", T("hud.diagnosticsCard"), () =>
        {
            var currentLevel = snap.LogLevel;
            ImGui.SetNextItemWidth(UiTheme.Scale(240f));
            if (ImGui.BeginCombo($"{T("hud.logLevel")}###setLogLevel", FormatLogLevelOption(currentLevel)))
            {
                for (var i = 0; i < LogLevelSettingOptions.Length; i++)
                {
                    var opt = LogLevelSettingOptions[i];
                    var isSelected = string.Equals(currentLevel, opt, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"{FormatLogLevelOption(opt)}###setLogLevel_{opt}", isSelected))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LogLevel = opt });
                }
                ImGui.EndCombo();
            }
            UiTheme.DrawHelpMarker("Controls minimum verbosity for Engine Console Logs and Dalamud/session logs. WARN and ERROR entries (including safety pauses/stops) are always recorded.");

            ImGui.Spacing();
            if (!string.IsNullOrWhiteSpace(snap.SessionLogPath))
            {
                ImGui.TextDisabled($"{T("hud.sessionLogPath")}: {snap.SessionLogPath}");
                if (ImGui.Button($"{T("hud.copySessionLogPath")}###setCopySessionLog"))
                {
                    ImGui.SetClipboardText(snap.SessionLogPath);
                    SetFeedback("Copied session log path to clipboard.", isError: false);
                }
            }
            else
            {
                ImGui.TextDisabled($"{T("hud.sessionLogPath")}: (Enabled in Dev Plugin builds)");
            }
        }, FontAwesomeIcon.FileAlt);

        if (_extensionHost is not null)
        {
            ImGui.Spacing();
            UiTheme.DrawCard(IconFont, "settingsExtensionsCard", T("ext.imguiCardTitle"), () =>
            {
                var extensions = _extensionHost.ListExtensions();
                ImGui.TextDisabled($"{T("ext.packsFolder")}: {_extensionHost.PacksDirectory}");

                if (UiTheme.DrawAccentButton($"{T("ext.reloadPacks")}###setReloadPacks"))
                {
                    var host = _extensionHost;
                    RunBackgroundIo(() =>
                    {
                        var reloaded = host.ReloadPacks();
                        return $"Reloaded {reloaded.Count} extension pack(s).";
                    });
                }
                ImGui.SameLine();
                if (ImGui.Button($"{T("ext.copyPacksFolder")}###setCopyPacksDir"))
                {
                    ImGui.SetClipboardText(_extensionHost.PacksDirectory);
                    SetFeedback("Copied packs directory path to clipboard.", isError: false);
                }
                ImGui.SameLine();
                if (ImGui.Button($"{T("ext.importPackButton")}###setImportPack"))
                {
                    _openImportPackPopup = true;
                }

                var samplePacks = _extensionHost.ListSamplePacks();
                if (samplePacks.Count > 0)
                {
                    ImGui.Spacing();
                    ImGui.Separator();
                    ImGui.TextColored(UiTheme.SectionColor, T("ext.samplePacksTitle"));
                    for (var i = 0; i < samplePacks.Count; i++)
                    {
                        var sample = samplePacks[i];
                        ImGui.PushID($"sample_{sample.PackId}");
                        ImGui.TextUnformatted($"{sample.Name} (v{sample.Version})");
                        ImGui.SameLine();
                        if (sample.Installed)
                        {
                            UiTheme.DrawStatusPill(UiTheme.ActiveGreenColor, T("ext.installedBadge"));
                            ImGui.SameLine();
                        }

                        var btnLabel = sample.Installed ? T("ext.reinstallSample") : T("ext.installSample");
                        if (ImGui.SmallButton($"{btnLabel}###instSample"))
                        {
                            var host = _extensionHost;
                            var packId = sample.PackId;
                            var overwrite = sample.Installed;
                            RunBackgroundIo(() =>
                            {
                                var res = host.InstallSamplePack(packId, overwrite);
                                return $"Installed sample pack '{res.Name}' ({res.FileName}).";
                            });
                        }

                        if (!string.IsNullOrWhiteSpace(sample.Description))
                            ImGui.TextDisabled(sample.Description);
                        ImGui.PopID();
                    }
                    ImGui.Separator();
                }

                ImGui.Spacing();
                if (extensions.Count == 0)
                {
                    ImGui.TextDisabled(T("ext.emptyHint"));
                }
                else if (ImGui.BeginTable("###extPacksTable", 4,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                {
                    ImGui.TableSetupColumn(T("ext.colExtension"), ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn(T("ext.colStatus"), ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(110f));
                    ImGui.TableSetupColumn(T("ext.colNodes"), ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(60f));
                    ImGui.TableSetupColumn(T("ext.colState"), ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(60f));
                    ImGui.TableHeadersRow();

                    foreach (var ext in extensions)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        var tierTag = string.Equals(ext.Tier, "tier3-addon", StringComparison.OrdinalIgnoreCase)
                            ? $"[{T("ext.tier3Addon")}]"
                            : $"[{T("ext.tier1Pack")}]";
                        ImGui.TextUnformatted($"{ext.Name} ({ext.Id} v{ext.Version}) {tierTag}");
                        if (!string.IsNullOrWhiteSpace(ext.Error))
                            ImGui.TextColored(UiTheme.ErrorColor, ext.Error);
                        else if (!string.IsNullOrWhiteSpace(ext.RequiredPlugin))
                            ImGui.TextDisabled($"Plugin: {ext.RequiredPlugin}");

                        ImGui.TableNextColumn();
                        var badgeCol = ext.Status switch
                        {
                            "Active" => UiTheme.ActiveGreenColor,
                            "PluginMissing" => UiTheme.WarningColor,
                            _ => UiTheme.ErrorColor
                        };
                        UiTheme.DrawStatusPill(badgeCol, ExtensionStatusLabel(ext.Status));

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(ext.NodeCount.ToString(CultureInfo.InvariantCulture));

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(ext.StateFieldCount.ToString(CultureInfo.InvariantCulture));
                    }

                    ImGui.EndTable();
                }
            }, FontAwesomeIcon.PuzzlePiece);

            DrawImportPackPopup();
        }
    }

    private void RequestLanRemoteRefresh(bool includeInterfaces)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _lanRefreshInFlight, 1, 0) != 0)
            return;

        Volatile.Write(ref _lastLanStatusPollTimestamp, Stopwatch.GetTimestamp());
        _ = Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                if (includeInterfaces)
                {
                    var interfaces = LanNetworkDiscovery.DiscoverPrivateInterfaces();
                    Volatile.Write(ref _cachedLanInterfaces, interfaces);
                }

                var status = _webBridge.GetLanRemoteStatus();
                Volatile.Write(ref _cachedLanStatus, status);
                if (!status.IsRunning || status.ActivePairing is null)
                    PostUi(() => _activePairingQr = null);
            }
            catch
            {
                // Keep last known cached LAN snapshot on transient discovery errors.
            }
            finally
            {
                Interlocked.Exchange(ref _lanRefreshInFlight, 0);
            }
        });
    }

    private void DrawLanRemoteSettingsCard(PluginSettingsSnapshot snap)
    {
        var lastPoll = Volatile.Read(ref _lastLanStatusPollTimestamp);
        if (lastPoll == 0 || Stopwatch.GetElapsedTime(lastPoll) >= LanStatusRefreshInterval)
            RequestLanRemoteRefresh(includeInterfaces: lastPoll == 0);

        UiTheme.DrawCard(IconFont, "settingsLanRemoteCard", T("hud.lanRemoteCard"), () =>
        {
            var lanEnabled = snap.LanRemoteEnabled;
            if (ImGui.Checkbox($"{T("remote.enableLan")}###setLanEnabled", ref lanEnabled))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemoteEnabled = lanEnabled });

            ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.WarningColor);
            ImGui.TextWrapped(T("remote.lanWarning"));
            ImGui.PopStyleColor();

            ImGui.Spacing();

            var interfaces = Volatile.Read(ref _cachedLanInterfaces);
            var selectedAddr = snap.LanRemoteBindAddress ?? string.Empty;
            var preview = T("remote.autoAddress");
            if (!string.IsNullOrEmpty(selectedAddr))
            {
                var match = interfaces.FirstOrDefault(i => string.Equals(i.Address, selectedAddr, StringComparison.OrdinalIgnoreCase));
                preview = match is not null
                    ? $"{match.Address} ({match.Name} · {match.Kind})"
                    : $"{selectedAddr} (Configured)";
            }

            var refreshWidth = UiTheme.Scale(82f);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(T("remote.bindAddress"));
            ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(200f), ImGui.GetContentRegionAvail().X - refreshWidth - UiTheme.Scale(8f)));
            if (ImGui.BeginCombo("###setLanBind", preview))
            {
                if (ImGui.Selectable($"{T("remote.autoAddress")}###lanBindAuto", string.IsNullOrEmpty(selectedAddr)))
                    _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemoteBindAddress = string.Empty });

                foreach (var iface in interfaces)
                {
                    var isSel = string.Equals(selectedAddr, iface.Address, StringComparison.OrdinalIgnoreCase);
                    var suffix = iface.IsPreferred ? " *" : string.Empty;
                    if (ImGui.Selectable($"{iface.Address} ({iface.Name} · {iface.Kind}){suffix}###lanBind_{iface.Address}", isSel))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemoteBindAddress = iface.Address });
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (ImGui.Button($"{T("common.refresh")}###lanRefreshIfaces", new Vector2(refreshWidth, 0f)))
                RequestLanRemoteRefresh(includeInterfaces: true);

            ImGui.Spacing();

            var lanPort = _lanPortDraft ?? snap.LanRemotePort;
            ImGui.SetNextItemWidth(UiTheme.Scale(160f));
            if (ImGui.InputInt($"{T("remote.port")} (1024-65535)###setLanPort", ref lanPort))
                _lanPortDraft = lanPort;
            if (ImGui.IsItemDeactivatedAfterEdit() && _lanPortDraft is int committedPort)
            {
                _lanPortDraft = null;
                var clamped = Math.Clamp(committedPort, PluginSettingsSnapshot.MinWebServerPort, PluginSettingsSnapshot.MaxWebServerPort);
                if (clamped != snap.LanRemotePort)
                    _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemotePort = clamped });
            }
            else if (!ImGui.IsItemActive() && _lanPortDraft is not null)
            {
                _lanPortDraft = null;
            }
            ImGui.TextDisabled(T("remote.firewallHint", snap.LanRemotePort));

            ImGui.Spacing();

            var allowTriggers = snap.LanRemoteAllowTriggerArming;
            if (ImGui.Checkbox($"{T("remote.allowTriggerArming")}###setLanTriggers", ref allowTriggers))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemoteAllowTriggerArming = allowTriggers });

            var allowStep = snap.LanRemoteAllowDebugStep;
            if (ImGui.Checkbox($"{T("remote.allowDebugStep")}###setLanStep", ref allowStep))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemoteAllowDebugStep = allowStep });

            var persistDevices = snap.LanRemotePersistPairedDevices;
            if (ImGui.Checkbox($"{T("remote.persistDevices")}###setLanPersist", ref persistDevices))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { LanRemotePersistPairedDevices = persistDevices });

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var status = Volatile.Read(ref _cachedLanStatus);
            var isRunning = _webBridge.IsLanRemoteRunning;
            var remoteUrl = _webBridge.LanRemoteUrl ?? status?.RemoteUrl;
            var lastError = _webBridge.LanLastError ?? status?.LastError;

            if (isRunning && !string.IsNullOrEmpty(remoteUrl))
                UiTheme.DrawStatusPill(UiTheme.ActiveGreenColor, T("remote.listeningOn", remoteUrl));
            else
                UiTheme.DrawStatusPill(UiTheme.MutedTextColor, T("remote.stopped"));

            if (!string.IsNullOrWhiteSpace(lastError))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.ErrorColor);
                ImGui.TextWrapped(lastError);
                ImGui.PopStyleColor();
            }

            ImGui.Spacing();

            ImGui.BeginDisabled(!isRunning);
            if (UiTheme.DrawAccentButton($"{T("remote.pairPhone")}###lanPairBtn"))
            {
                RunBackgroundIo(() =>
                {
                    var created = _webBridge.CreateLanPairingCode();
                    var nextStatus = _webBridge.GetLanRemoteStatus();
                    Volatile.Write(ref _cachedLanStatus, nextStatus);
                    PostUi(() => _activePairingQr = created);
                    return "Generated LAN Phone Remote pairing QR code.";
                });
            }
            ImGui.EndDisabled();

            ImGui.SameLine();
            var loopbackRemoteUrl = _webBridge.RemoteLoopbackUrl;
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(loopbackRemoteUrl));
            if (ImGui.Button("Copy Remote URL (Loopback)###lanCopyLoopback") && !string.IsNullOrWhiteSpace(loopbackRemoteUrl))
            {
                ImGui.SetClipboardText(loopbackRemoteUrl);
                SetFeedback("Copied loopback Phone Remote URL (for Tailscale/SSH) to clipboard.", isError: false);
            }
            ImGui.EndDisabled();

            if (!isRunning)
                _activePairingQr = null;

            if (_activePairingQr is { } qr)
                DrawPairingQrCode(qr);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            DrawPairedDevicesList(status?.Devices ?? []);
        }, FontAwesomeIcon.MobileAlt);
    }

    private void DrawPairingQrCode((RemotePairingCodeResponse Info, QrMatrix Matrix) qr)
    {
        var remainingSec = (int)Math.Ceiling((qr.Info.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds);
        if (remainingSec <= 0)
        {
            _activePairingQr = null;
            return;
        }

        const int quietZone = 4;
        var matrix = qr.Matrix;
        var totalModules = matrix.Size + (quietZone * 2);
        var modulePx = MathF.Max(3f, MathF.Floor(UiTheme.Scale(200f) / totalModules));
        var totalPx = totalModules * modulePx;

        ImGui.Spacing();
        var cursor = ImGui.GetCursorScreenPos();
        var originX = MathF.Floor(cursor.X);
        var originY = MathF.Floor(cursor.Y);
        var drawList = ImGui.GetWindowDrawList();
        var white = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f));
        var black = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 1f));

        drawList.AddRectFilled(
            new Vector2(originX, originY),
            new Vector2(originX + totalPx, originY + totalPx),
            white);

        for (var y = 0; y < matrix.Size; y++)
        {
            var x = 0;
            while (x < matrix.Size)
            {
                if (!matrix.Get(x, y))
                {
                    x++;
                    continue;
                }

                var runStart = x;
                while (x < matrix.Size && matrix.Get(x, y))
                    x++;

                var rx0 = originX + (runStart + quietZone) * modulePx;
                var ry0 = originY + (y + quietZone) * modulePx;
                var rx1 = originX + (x + quietZone) * modulePx;
                drawList.AddRectFilled(new Vector2(rx0, ry0), new Vector2(rx1, ry0 + modulePx), black);
            }
        }

        ImGui.Dummy(new Vector2(totalPx, totalPx));
        ImGui.TextColored(remainingSec <= 20 ? UiTheme.WarningColor : UiTheme.ActiveGreenColor, T("remote.qrExpiresIn", remainingSec));

        if (ImGui.Button($"{T("remote.copyPairUrl")}###lanCopyPairUrl"))
        {
            ImGui.SetClipboardText(qr.Info.Url);
            SetFeedback("Copied pairing URL to clipboard.", isError: false);
        }
        ImGui.SameLine();
        if (ImGui.Button($"{T("hud.dismiss")}###lanDismissQr"))
            _activePairingQr = null;
    }

    private void DrawPairedDevicesList(IReadOnlyList<RemoteDeviceSnapshot> devices)
    {
        ImGui.TextColored(UiTheme.SectionColor, $"{T("remote.pairedDevices")} ({devices.Count})");
        if (devices.Count > 0)
        {
            ImGui.SameLine();
            if (UiTheme.DrawDangerButton($"{T("remote.disconnectAll")}###lanDisconnectAll"))
            {
                RunBackgroundIo(() =>
                {
                    var count = _webBridge.RevokeAllLanDevices();
                    Volatile.Write(ref _cachedLanStatus, _webBridge.GetLanRemoteStatus());
                    PostUi(() =>
                    {
                        _activePairingQr = null;
                        _editingDeviceId = null;
                        _deviceRenameInputs.Clear();
                    });
                    return $"Disconnected and revoked {count} paired device(s).";
                });
            }
        }

        if (devices.Count == 0)
        {
            ImGui.TextDisabled(T("remote.noPairedDevices"));
            return;
        }

        if (!ImGui.BeginTable("###lanDevicesTable", 3,
                ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            return;
        }

        ImGui.TableSetupColumn("Device", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(112f));
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(176f));
        ImGui.TableHeadersRow();

        foreach (var dev in devices)
        {
            ImGui.TableNextRow();
            ImGui.PushID(dev.DeviceId);

            ImGui.TableNextColumn();
            if (string.Equals(_editingDeviceId, dev.DeviceId, StringComparison.Ordinal))
            {
                if (!_deviceRenameInputs.TryGetValue(dev.DeviceId, out var draft))
                    draft = dev.Label;
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputText("##devRename", ref draft, 48))
                    _deviceRenameInputs[dev.DeviceId] = draft;
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(dev.Label);
                ImGui.SameLine();
                ImGui.TextDisabled($"({dev.RemoteIp})");
            }

            ImGui.TableNextColumn();
            UiTheme.DrawStatusPill(
                dev.IsConnected ? UiTheme.ActiveGreenColor : UiTheme.MutedTextColor,
                dev.IsConnected ? T("remote.connected") : T("remote.offline"));

            ImGui.TableNextColumn();
            if (string.Equals(_editingDeviceId, dev.DeviceId, StringComparison.Ordinal))
            {
                if (UiTheme.DrawAccentButton($"{T("nav.save")}###devSave"))
                {
                    var targetId = dev.DeviceId;
                    var nextLabel = (_deviceRenameInputs.TryGetValue(targetId, out var d) ? d : dev.Label).Trim();
                    if (!string.IsNullOrEmpty(nextLabel))
                    {
                        RunBackgroundIo(() =>
                        {
                            var updated = _webBridge.RenameLanDevice(targetId, nextLabel);
                            Volatile.Write(ref _cachedLanStatus, _webBridge.GetLanRemoteStatus());
                            PostUi(() =>
                            {
                                _editingDeviceId = null;
                                _deviceRenameInputs.Remove(targetId);
                            });
                            return updated is not null
                                ? $"Renamed paired device to '{updated.Label}'."
                                : "Paired device no longer exists.";
                        });
                    }
                }
                ImGui.SameLine();
                if (ImGui.Button($"{T("common.cancel")}###devCancel"))
                {
                    _editingDeviceId = null;
                    _deviceRenameInputs.Remove(dev.DeviceId);
                }
            }
            else
            {
                if (ImGui.Button($"{T("remote.rename")}###devRenameBtn"))
                {
                    _editingDeviceId = dev.DeviceId;
                    _deviceRenameInputs[dev.DeviceId] = dev.Label;
                }
                ImGui.SameLine();
                if (UiTheme.DrawDangerButton($"{T("remote.revoke")}###devRevokeBtn"))
                {
                    var targetId = dev.DeviceId;
                    var devLabel = dev.Label;
                    RunBackgroundIo(() =>
                    {
                        var revoked = _webBridge.RevokeLanDevice(targetId);
                        Volatile.Write(ref _cachedLanStatus, _webBridge.GetLanRemoteStatus());
                        return revoked
                            ? $"Revoked paired device '{devLabel}'."
                            : $"Device '{devLabel}' was already revoked.";
                    });
                }
            }

            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void TryStartSelectedWorkflow(
        WorkflowGraph selected,
        IReadOnlyList<WorkflowGraph> cachedWorkflows,
        bool dryRun = false,
        string? startFromNodeId = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? seededNodeOutputs = null)
    {
        _lastValidationErrors.Clear();

        var resolver = new SnapshotWorkflowResolver(cachedWorkflows);
        var issues = WorkflowValidator.ValidateForRun(selected, _registry, resolver);
        foreach (var issue in issues)
        {
            if (issue.Severity == ValidationSeverity.Error)
                _lastValidationErrors.Add(issue.Message);
        }

        if (_lastValidationErrors.Count > 0)
        {
            SetFeedback($"Cannot run '{selected.Name}': {_lastValidationErrors[0]}", isError: true);
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _startInFlight, 1, 0) != 0)
            return;

        IReadOnlyDictionary<string, WorkflowValue> overrides;
        RunStartOptions options;
        try
        {
            if (!string.Equals(_loadedWorkflowId, selected.Id, StringComparison.Ordinal))
                SyncVariableInputs(selected);
            else
                WatchWorkflowAsync(selected);

            overrides = BuildVariableOverrides(selected);
            options = new RunStartOptions(
                StartPaused: false,
                StartFromNodeId: startFromNodeId,
                DryRun: dryRun,
                SeededNodeOutputs: seededNodeOutputs);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _startInFlight, 0);
            SetFeedback(ex.Message, isError: true);
            return;
        }

        // Offload WorkflowRunner.StartAsync so sub-workflow validation (WorkflowRepository.Get)
        // never performs synchronous disk I/O on the ImGui render thread.
        _ = Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                _ = _runner.StartAsync(selected, options, overrides);
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback(ex.Message, isError: true));
            }
            finally
            {
                Interlocked.Exchange(ref _startInFlight, 0);
            }
        });
    }

    private void DrawWatchedInventoryPinBar(IReadOnlyList<WatchedItemSnapshot> watchedItems)
    {
        var pinnedSet = new HashSet<uint>(_settingsBridge.GetSettings().WatchedItemIds);
        var clearWidth = string.IsNullOrEmpty(_inventoryPinQuery) ? 0f : UiTheme.Scale(52f);
        var pinBtnWidth = UiTheme.Scale(76f);
        var inputWidth = Math.Max(UiTheme.Scale(160f), ImGui.GetContentRegionAvail().X - pinBtnWidth - clearWidth - (clearWidth > 0f ? UiTheme.Scale(16f) : UiTheme.Scale(8f)));

        ImGui.SetNextItemWidth(inputWidth);
        var submitted = ImGui.InputTextWithHint(
            "##gsInvPinSearch",
            "Pin item by name or ID (e.g. 36116 or Tsai)...",
            ref _inventoryPinQuery,
            96,
            ImGuiInputTextFlags.EnterReturnsTrue);

        var trimmed = _inventoryPinQuery.Trim();
        var hasExactId = uint.TryParse(trimmed, out var rawInputId) &&
                         WorkflowItemExtractor.NormalizeItemId(rawInputId) != 0;

        IReadOnlyList<ItemSearchEntry> matches;
        if (trimmed.Length == 0)
        {
            if (_lastInventorySearchQuery.Length > 0 || _cachedInventorySearchMatches.Count > 0)
            {
                _lastInventorySearchQuery = string.Empty;
                _cachedInventorySearchMatches = [];
            }
            matches = _cachedInventorySearchMatches;
        }
        else
        {
            var catalogReady = _itemMetadataCache.IsCatalogReady;
            if (!string.Equals(trimmed, _lastInventorySearchQuery, StringComparison.Ordinal) ||
                catalogReady != _lastInventorySearchCatalogReady)
            {
                _lastInventorySearchQuery = trimmed;
                _lastInventorySearchCatalogReady = catalogReady;
                _cachedInventorySearchMatches = _itemMetadataCache.SearchCached(trimmed, 8);
            }
            matches = _cachedInventorySearchMatches;
        }

        ImGui.SameLine();
        var canPinDirect = hasExactId || matches.Count > 0;
        ImGui.BeginDisabled(!canPinDirect);
        if ((ImGui.Button("+ Pin###gsInvPinBtn", new Vector2(pinBtnWidth, 0f)) || (submitted && canPinDirect)))
        {
            var targetId = hasExactId ? rawInputId : matches[0].ItemId;
            PinWatchedItem(targetId);
            _inventoryPinQuery = string.Empty;
            _lastInventorySearchQuery = string.Empty;
            _cachedInventorySearchMatches = [];
        }
        ImGui.EndDisabled();

        if (!string.IsNullOrEmpty(_inventoryPinQuery))
        {
            ImGui.SameLine();
            if (ImGui.Button("Clear###gsInvPinClear", new Vector2(clearWidth, 0f)))
            {
                _inventoryPinQuery = string.Empty;
                _lastInventorySearchQuery = string.Empty;
                _cachedInventorySearchMatches = [];
            }
        }

        if (trimmed.Length == 0)
            return;

        if (matches.Count > 0)
        {
            var listHeight = Math.Min(UiTheme.Scale(156f), matches.Count * UiTheme.Scale(24f) + UiTheme.Scale(12f));
            if (ImGui.BeginChild("###gsInvSearchResults", new Vector2(0f, listHeight), true))
            {
                foreach (var entry in matches)
                {
                    var alreadyPinned = pinnedSet.Contains(entry.ItemId);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"{entry.Name} (#{entry.ItemId})");
                    if (entry.CanBeHq)
                    {
                        ImGui.SameLine();
                        ImGui.TextColored(UiTheme.WarningColor, "[HQ]");
                    }
                    ImGui.SameLine(Math.Max(UiTheme.Scale(220f), ImGui.GetContentRegionAvail().X - UiTheme.Scale(58f)));
                    if (alreadyPinned)
                    {
                        ImGui.BeginDisabled(true);
                        ImGui.SmallButton($"Pinned##gsPinDone_{entry.ItemId}");
                        ImGui.EndDisabled();
                    }
                    else if (ImGui.SmallButton($"+ Pin##gsPinAdd_{entry.ItemId}"))
                    {
                        PinWatchedItem(entry.ItemId);
                        _inventoryPinQuery = string.Empty;
                        _lastInventorySearchQuery = string.Empty;
                        _cachedInventorySearchMatches = [];
                    }
                }
            }
            ImGui.EndChild();
        }
        else if (!_itemMetadataCache.IsCatalogReady)
        {
            ImGui.TextDisabled("Indexing Lumina item catalog in background... You can still pin by numeric Item ID.");
        }
        else if (hasExactId)
        {
            ImGui.TextDisabled($"Press '+ Pin' to track Item #{WorkflowItemExtractor.NormalizeItemId(rawInputId)}.");
        }
        else
        {
            ImGui.TextDisabled($"No items matched \"{trimmed}\".");
        }
    }

    private void DrawWatchedInventoryTable(IReadOnlyList<WatchedItemSnapshot> items)
    {
        if (!ImGui.BeginTable("###gsWatchedInvTable", 5,
                ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(54f));
        ImGui.TableSetupColumn("HQ / NQ", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(102f));
        ImGui.TableSetupColumn("Copy Expr", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(110f));
        ImGui.TableSetupColumn("Pin", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(56f));
        ImGui.TableHeadersRow();

        foreach (var item in items)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(item.Name);
            ImGui.SameLine();
            ImGui.TextDisabled($"#{item.ItemId}");
            if (item.IsPinned)
            {
                ImGui.SameLine();
                ImGui.TextColored(UiTheme.InfoAccentColor, "[Pinned]");
            }
            if (item.IsAutoDiscovered)
            {
                ImGui.SameLine();
                ImGui.TextColored(UiTheme.ActiveGreenColor, "[Auto]");
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(item.TotalCount > 0 ? UiTheme.InfoAccentColor : UiTheme.MutedTextColor, item.TotalCount.ToString("N0", CultureInfo.InvariantCulture));

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"HQ {item.HqCount} / NQ {item.NqCount}");

            ImGui.TableNextColumn();
            if (ImGui.SmallButton($"All##invCopyAll_{item.ItemId}"))
            {
                var expr = $"inventory.count({item.ItemId})";
                ImGui.SetClipboardText(expr);
                SetFeedback($"Copied {expr} to clipboard.", isError: false);
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip($"Click to copy inventory.count({item.ItemId})\nLegacy alias: itemCount({item.ItemId})");

            ImGui.SameLine();
            if (ImGui.SmallButton($"HQ##invCopyHq_{item.ItemId}"))
            {
                var expr = $"inventory.count({item.ItemId}, true)";
                ImGui.SetClipboardText(expr);
                SetFeedback($"Copied {expr} to clipboard.", isError: false);
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip($"Click to copy inventory.count({item.ItemId}, true)\nLegacy alias: itemCount({item.ItemId}, true)");

            ImGui.TableNextColumn();
            if (item.IsPinned)
            {
                if (ImGui.SmallButton($"Unpin##invUnpin_{item.ItemId}"))
                    UnpinWatchedItem(item.ItemId);
            }
            else if (ImGui.SmallButton($"Pin##invPin_{item.ItemId}"))
            {
                PinWatchedItem(item.ItemId);
            }
        }

        ImGui.EndTable();
    }

    private void PinWatchedItem(uint rawItemId)
    {
        var itemId = WorkflowItemExtractor.NormalizeItemId(rawItemId);
        if (itemId == 0)
            return;

        var current = _settingsBridge.GetSettings().WatchedItemIds;
        if (current.Contains(itemId))
        {
            SetFeedback($"Item #{itemId} is already pinned.", isError: false);
            return;
        }

        if (current.Count >= PluginSettingsSnapshot.MaxWatchedItems)
        {
            SetFeedback($"Watch list cap ({PluginSettingsSnapshot.MaxWatchedItems}) reached. Unpin an item first.", isError: true);
            return;
        }

        var next = new List<uint>(current.Count + 1);
        next.AddRange(current);
        next.Add(itemId);

        // Run off-thread so Lumina item name resolution in SetWatchedItemIds never touches the main thread.
        RunBackgroundIo(() =>
        {
            _settingsBridge.UpdateSettings(new PluginSettingsUpdate { WatchedItemIds = next });
            return $"Pinned Item #{itemId} to Watched Inventory.";
        });
    }

    private void UnpinWatchedItem(uint rawItemId)
    {
        var itemId = WorkflowItemExtractor.NormalizeItemId(rawItemId);
        var current = _settingsBridge.GetSettings().WatchedItemIds;
        var next = current.Where(id => id != itemId).ToList();

        RunBackgroundIo(() =>
        {
            _settingsBridge.UpdateSettings(new PluginSettingsUpdate { WatchedItemIds = next });
            return $"Unpinned Item #{itemId}.";
        });
    }
}
