using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Plugin.UI;

public sealed partial class RunnerHudWindow
{
    private void DrawRunnerSection()
    {
        var snap = _runner.LatestSnapshot;
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var loadErrors = Volatile.Read(ref _loadErrors);

        var selected = workflows.FirstOrDefault(w => w.Id == _config.SelectedWorkflowId)
                       ?? workflows.FirstOrDefault();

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

        UiTheme.DrawCard(IconFont, "runnerWorkflowCard", "Active Workflow & Controls", () =>
        {
            var preview = selected?.Name ?? "(No workflows found)";
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Workflow");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(220f, ImGui.GetContentRegionAvail().X - 188f));
            if (ImGui.BeginCombo("##runnerWfCombo", preview))
            {
                foreach (var wf in workflows)
                {
                    var isSel = selected?.Id == wf.Id;
                    if (ImGui.Selectable($"{wf.Name}##{wf.Id}", isSel))
                    {
                        _config.SelectedWorkflowId = wf.Id;
                        SaveConfigAsync();
                        selected = wf;
                        _lastValidationErrors.Clear();
                    }
                }
                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (ImGui.Button("Edit###runnerEdit") && selected is not null)
            {
                OpenWorkflowInEditor(selected);
                _selectedSection = NavSection.Workflows;
            }

            ImGui.SameLine();
            if (ImGui.Button("Refresh###runnerRefresh"))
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
                if (UiTheme.DrawSuccessButton("Run Workflow###runnerRun") && selected is not null)
                    TryStartSelectedWorkflow(selected, workflows);
                ImGui.EndDisabled();
            }
            else
            {
                if (snap.Status == RunStatus.Running)
                {
                    if (ImGui.Button("Pause###runnerPause")) _runner.Pause();
                }
                else
                {
                    if (UiTheme.DrawSuccessButton("Resume###runnerResume")) _runner.Resume();
                    ImGui.SameLine();
                    if (UiTheme.DrawAccentButton("Step Over###runnerStep")) _runner.StepOver();
                }

                ImGui.SameLine();
                if (UiTheme.DrawDangerButton("Emergency Stop###runnerStop"))
                    _runner.Stop("Stopped from Runner HUD");
            }

            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Emergency Stop: Ctrl + Shift + Backspace or /af stop");
        }, FontAwesomeIcon.Play);

        if (selected is not null)
        {
            var exposed = selected.Variables.Where(static kv => kv.Value.Exposed).ToList();
            if (exposed.Count > 0)
            {
                ImGui.Spacing();
                UiTheme.DrawCard(IconFont, "runnerVarsCard", "Quick-Tweak Parameters", () =>
                {
                    if (ImGui.BeginTable("###runnerVarsTable", 3,
                            ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
                    {
                        ImGui.TableSetupColumn("Parameter", ImGuiTableColumnFlags.WidthFixed, 190f);
                        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 64f);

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
            ImGui.SameLine(0f, 18f);
            ImGui.TextUnformatted($"Steps: {snap.StepsExecuted}");
            if (!string.IsNullOrEmpty(snap.ActiveNodeId))
            {
                ImGui.SameLine(0f, 18f);
                ImGui.TextColored(UiTheme.InfoAccentColor, $"Active Node: {snap.ActiveNodeId}");
            }

            if (snap.CallStack is { Count: > 1 } callStack)
            {
                var chain = string.Join(" -> ", callStack.Select(static f => string.IsNullOrWhiteSpace(f.WorkflowName) ? f.WorkflowId : f.WorkflowName));
                ImGui.TextWrapped($"Call Stack ({callStack.Count}): {chain}");
            }

            if (!string.IsNullOrEmpty(snap.StatusReason))
                ImGui.TextWrapped($"Detail: {snap.StatusReason}");

            if (_lastValidationErrors.Count > 0)
            {
                ImGui.Spacing();
                foreach (var err in _lastValidationErrors)
                    ImGui.TextColored(UiTheme.ErrorColor, $"• {err}");
            }
        }, FontAwesomeIcon.InfoCircle);
    }

    private void DrawGameStateSection()
    {
        var gs = _gateway.LatestSnapshot;

        UiTheme.DrawCard(IconFont, "gsOverviewCard", "Live FFXIV Snapshot (Lock-Free 20 Hz)", () =>
        {
            UiTheme.DrawStatusPill(
                gs.IsLoggedIn ? UiTheme.ActiveGreenColor : UiTheme.MutedTextColor,
                gs.IsLoggedIn ? "Character Logged In" : "Offline / Title Screen");
            ImGui.SameLine(0f, 16f);
            ImGui.TextDisabled("Click any expression chip to copy it for node conditions.");
            ImGui.Spacing();

            if (ImGui.BeginTable("###gsMetrics", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthFixed, 170f);
                ImGui.TableSetupColumn("Live Value", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Expression", ImGuiTableColumnFlags.WidthFixed, 190f);
                ImGui.TableHeadersRow();

                DrawGameStateRow("Territory ID", gs.TerritoryType.ToString(), "territoryId()");
                DrawGameStateRow("Player Position", $"{gs.PlayerPosition.X:0.0}, {gs.PlayerPosition.Y:0.0}, {gs.PlayerPosition.Z:0.0}", "distanceTo(x, y, z)");
                DrawGameStateRow("Target Name", string.IsNullOrEmpty(gs.TargetName) ? "(None)" : $"{gs.TargetName} ({gs.TargetDistance:0.1}y)", "targetName()");
                DrawGameStateRow("Target DataId", gs.TargetDataId.ToString(), "targetDataId()");
                DrawGameStateRow("Leve Allowances", gs.LeveAllowances.ToString(), "leveAllowances()");
                DrawGameStateRow("Accepted Leves", gs.AcceptedLeveQuests.ToString(), "acceptedLeves()");
                DrawGameStateRow("Gil", gs.Gil.ToString("N0"), "gil()");

                ImGui.EndTable();
            }
        }, FontAwesomeIcon.Gamepad);

        ImGui.Spacing();
        UiTheme.DrawCard(IconFont, "gsFlagsCard", "Character Flags & Tracked UI", () =>
        {
            DrawFlagBadge("Logged In", gs.IsLoggedIn, UiTheme.ActiveGreenColor, "isLoggedIn()");
            ImGui.SameLine();
            DrawFlagBadge("Occupied", gs.IsOccupied, UiTheme.WarningColor, "isOccupied()");
            ImGui.SameLine();
            DrawFlagBadge("Combat", gs.IsInCombat, UiTheme.ErrorColor, "isInCombat()");
            ImGui.SameLine();
            DrawFlagBadge("Mounted", gs.IsMounted, UiTheme.WarningColor, "isMounted()");
            ImGui.SameLine();
            DrawFlagBadge("Dead", gs.IsDead, UiTheme.ErrorColor, "isDead()");
            ImGui.SameLine();
            DrawFlagBadge("Zoning", gs.IsBetweenAreas, UiTheme.WarningColor, "isBetweenAreas()");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.TextColored(UiTheme.SectionColor, $"Visible Addons ({gs.VisibleAddons.Count})");
            if (gs.VisibleAddons.Count == 0)
            {
                ImGui.TextDisabled("No tracked UI addons open.");
            }
            else
            {
                var first = true;
                foreach (var addon in gs.VisibleAddons.OrderBy(static a => a, StringComparer.OrdinalIgnoreCase))
                {
                    if (!first) ImGui.SameLine();
                    first = false;
                    if (ImGui.SmallButton($"{addon}##addonChip_{addon}"))
                    {
                        ImGui.SetClipboardText($"addonVisible(\"{addon}\")");
                        SetFeedback($"Copied addonVisible(\"{addon}\") to clipboard.", isError: false);
                    }
                }
            }

            ImGui.Spacing();
            ImGui.TextColored(UiTheme.SectionColor, $"Active Conditions ({gs.ActiveConditions.Count})");
            if (gs.ActiveConditions.Count == 0)
            {
                ImGui.TextDisabled("None");
            }
            else
            {
                ImGui.TextWrapped(string.Join(", ", gs.ActiveConditions.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)));
            }
        }, FontAwesomeIcon.Eye);
    }

    private void DrawGameStateRow(string label, string value, string expr)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(UiTheme.InfoAccentColor, value);

        ImGui.TableNextColumn();
        if (ImGui.SmallButton($"{{{{ {expr} }}}}##gs_{expr}"))
        {
            ImGui.SetClipboardText($"{{{{ {expr} }}}}");
            SetFeedback($"Copied {{{{ {expr} }}}} to clipboard.", isError: false);
        }
    }

    private void DrawFlagBadge(string label, bool active, Vector4 activeColor, string expr)
    {
        var color = active ? activeColor : UiTheme.MutedTextColor;
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        if (ImGui.SmallButton($"{(active ? "●" : "○")} {label}##flag_{expr}"))
        {
            ImGui.SetClipboardText(expr);
            SetFeedback($"Copied {expr} to clipboard.", isError: false);
        }
        ImGui.PopStyleColor();
    }

    private void DrawHistorySection()
    {
        var runs = _runner.RecentRuns;
        UiTheme.DrawCard(IconFont, "historyCard", $"Recent Workflow Runs ({runs.Count})", () =>
        {
            if (runs.Count == 0)
            {
                ImGui.TextDisabled("No completed runs recorded in this session yet.");
                return;
            }

            if (ImGui.BeginTable("###historyTable", 5,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, Math.Max(220f, ImGui.GetContentRegionAvail().Y - 8f))))
            {
                ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 76f);
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 92f);
                ImGui.TableSetupColumn("Workflow", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Steps / Time", ImGuiTableColumnFlags.WidthFixed, 115f);
                ImGui.TableSetupColumn("Detail", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();

                for (var i = runs.Count - 1; i >= 0; i--)
                {
                    var run = runs[i];
                    var title = string.IsNullOrWhiteSpace(run.WorkflowName) ? run.WorkflowId : run.WorkflowName;
                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(run.StartedAtUtc.ToLocalTime().ToString("HH:mm:ss"));

                    ImGui.TableNextColumn();
                    UiTheme.DrawStatusPill(StatusColor(run.Status), run.Status.ToString());

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(title);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{run.StepsExecuted} / {run.DurationMs:0}ms");

                    ImGui.TableNextColumn();
                    ImGui.TextWrapped(string.IsNullOrWhiteSpace(run.StatusReason) ? "—" : run.StatusReason);
                }

                ImGui.EndTable();
            }
        }, FontAwesomeIcon.History);
    }

    private void DrawLogsSection()
    {
        var logs = _runner.RecentLogs;
        UiTheme.DrawCard(IconFont, "logsCard", $"Engine Console Logs ({logs.Count})", () =>
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Filter:");
            ImGui.SameLine();
            foreach (var lvl in new[] { "ALL", "INFO", "WARN", "ERROR" })
            {
                var active = _logLevelFilter == lvl;
                if (active ? UiTheme.DrawAccentButton($"{lvl}##logf_{lvl}") : ImGui.Button($"{lvl}##logf_{lvl}"))
                    _logLevelFilter = lvl;
                ImGui.SameLine();
            }

            if (ImGui.Button("Clear Logs###clearLogsBtn"))
            {
                _runner.ClearLogs();
                SetFeedback("Cleared engine console logs.", isError: false);
            }

            ImGui.Spacing();
            if (ImGui.BeginChild("###logScroll", new Vector2(0f, Math.Max(260f, ImGui.GetContentRegionAvail().Y - 6f)), true))
            {
                if (logs.Count == 0)
                {
                    ImGui.TextDisabled("No log entries yet.");
                }
                else
                {
                    for (var i = logs.Count - 1; i >= 0; i--)
                    {
                        var l = logs[i];
                        if (_logLevelFilter != "ALL" && !string.Equals(l.Level, _logLevelFilter, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var color = l.Level.ToUpperInvariant() switch
                        {
                            "ERROR" => UiTheme.ErrorColor,
                            "WARN" => UiTheme.WarningColor,
                            _ => UiTheme.InfoAccentColor
                        };

                        var nodeTag = string.IsNullOrEmpty(l.NodeId) ? string.Empty : $"[{l.NodeId}] ";
                        ImGui.TextDisabled(l.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));
                        ImGui.SameLine();
                        ImGui.TextColored(color, $"[{l.Level}]");
                        ImGui.SameLine();
                        ImGui.TextWrapped($"{nodeTag}{l.Message}");
                    }
                }
            }
            ImGui.EndChild();
        }, FontAwesomeIcon.FileAlt);
    }

    private void DrawSettingsSection()
    {
        var snap = _settingsBridge.GetSettings();

        UiTheme.DrawCard(IconFont, "settingsSafetyCard", "Global Safety Supervisors", () =>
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

            ImGui.Spacing();
            ImGui.TextDisabled($"Global Emergency Stop Hotkey: {snap.EmergencyStopHotkey} (or /af stop)");
        }, FontAwesomeIcon.ShieldAlt);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "settingsBridgeCard", "Embedded Loopback Web Bridge", () =>
        {
            var port = snap.WebServerPort;
            ImGui.SetNextItemWidth(160f);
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

        UiTheme.DrawCard(IconFont, "settingsStudioCard", "Execution & Web Studio Preferences (Live-Synced)", () =>
        {
            var timeout = snap.DefaultNodeTimeoutMs;
            ImGui.SetNextItemWidth(160f);
            if (ImGui.InputInt("Default Node Timeout (ms)", ref timeout, 500, 2000))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DefaultNodeTimeoutMs = timeout });

            var retries = snap.DefaultMaxRetries;
            ImGui.SetNextItemWidth(160f);
            if (ImGui.InputInt("Default Max Retries", ref retries, 1, 2))
                _settingsBridge.UpdateSettings(new PluginSettingsUpdate { DefaultMaxRetries = retries });

            ImGui.Spacing();
            ImGui.SetNextItemWidth(180f);
            if (ImGui.BeginCombo("Studio Color Theme", snap.Theme))
            {
                foreach (var t in new[] { "dark", "light" })
                {
                    if (ImGui.Selectable(t, snap.Theme == t))
                        _settingsBridge.UpdateSettings(new PluginSettingsUpdate { Theme = t });
                }
                ImGui.EndCombo();
            }

            ImGui.SetNextItemWidth(180f);
            if (ImGui.BeginCombo("Default Wire Style", snap.DefaultEdgeStyle))
            {
                foreach (var st in new[] { "bezier", "step", "straight" })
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

            ImGui.Spacing();
            if (ImGui.Button("Reset All Settings to Defaults"))
            {
                _settingsBridge.ResetSettings();
                SetFeedback("Reset plugin and studio settings to defaults.", isError: false);
            }
        }, FontAwesomeIcon.SlidersH);
    }

    private void TryStartSelectedWorkflow(WorkflowGraph selected, IReadOnlyList<WorkflowGraph> cachedWorkflows)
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

        try
        {
            if (!string.Equals(_loadedWorkflowId, selected.Id, StringComparison.Ordinal))
                SyncVariableInputs(selected);

            var overrides = BuildVariableOverrides(selected);
            _ = _runner.StartAsync(selected, overrides);
        }
        catch (Exception ex)
        {
            SetFeedback(ex.Message, isError: true);
        }
    }
}
