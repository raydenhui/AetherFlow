using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Plugin.UI;

public sealed partial class RunnerHudWindow
{
    private const string NewWorkflowPopupId = "###afNewWorkflowPopup";
    private const string ImportClipboardPopupId = "###afImportClipboardPopup";
    private const string DeleteWorkflowPopupId = "###afDeleteWorkflowPopup";
    private const string AddNodePopupId = "###afAddNodePopup";
    private const string RenameVarPopupId = "###afRenameVarPopup";

    // Workflows List View state
    private string _wfSearchQuery = string.Empty;
    private WorkflowHealthStatus? _wfHealthFilter;
    private string _newWfName = "My Automation Loop";
    private string _newWfId = "my-automation-loop";
    private string _newWfDesc = string.Empty;
    private bool _newWfIdTouched;
    private string _importJsonBuffer = string.Empty;
    private bool _importOverwrite;
    private WorkflowGraph? _pendingDeleteWorkflow;

    // Deferred popup triggers so ImGui.OpenPopup always runs in the exact same ID scope as BeginPopup
    private bool _openNewWorkflowPopup;
    private bool _openImportClipboardPopup;
    private bool _openDeleteWorkflowPopup;
    private bool _openAddNodePopup;
    private bool _openRenameVarPopup;

    // Structured Workflow Editor state
    private WorkflowGraph? _editingWorkflow;
    private string? _editingOriginalId;
    private string _editingOriginalJson = string.Empty;
    private long _editingVersion;
    private long _editingSavedVersion;
    private string? _editingSelectedNodeId;
    private EditorSubTab _editorSubTab = EditorSubTab.Nodes;
    private string _nodeSearchFilter = string.Empty;
    private string _ghostConfigJsonBuffer = string.Empty;
    private string? _ghostConfigLoadedNodeId;
    private string? _ghostConfigError;
    private readonly Dictionary<string, NodePinSnapshot> _editorTestPins = new(StringComparer.Ordinal);

    // Add Variable & Rename Variable buffers
    private string _newVarName = string.Empty;
    private string _newVarType = "int";
    private string _newVarDefault = "0";
    private string _newVarLabel = string.Empty;
    private bool _newVarExposed = true;
    private string? _renamingVarKey;
    private string _renameVarBuffer = string.Empty;

    // Add Connection buffers
    private int _newEdgeFromIdx;
    private int _newEdgeFromPortIdx;
    private int _newEdgeToIdx;

    // Overview JSON buffer
    private string _overviewJsonBuffer = string.Empty;
    private bool _overviewJsonDirty;

    private bool IsEditorDirty
        => _editingWorkflow is not null && _editingVersion != _editingSavedVersion;

    private void SetEditingWorkflow(WorkflowGraph next)
    {
        if (!ReferenceEquals(next, _editingWorkflow))
        {
            _editingWorkflow = next;
            _editingVersion++;
            WatchWorkflowAsync(next);
        }
    }

    private void OpenWorkflowInEditor(WorkflowGraph wf)
    {
        var cloned = WorkflowGraphEditor.Clone(wf);
        _editingWorkflow = cloned;
        _editingOriginalId = cloned.Id;
        _editingOriginalJson = WorkflowJson.Serialize(cloned);
        _editingVersion = 0;
        _editingSavedVersion = 0;
        _editingSelectedNodeId = cloned.Nodes.FirstOrDefault()?.Id;
        _editorSubTab = EditorSubTab.Nodes;
        _ghostConfigLoadedNodeId = null;
        _ghostConfigError = null;
        _editorTestPins.Clear();
        _overviewJsonBuffer = _editingOriginalJson;
        _overviewJsonDirty = false;
        WatchWorkflowAsync(cloned);
    }

    private void OnEditorObservedRepositoryChange(WorkflowRepositoryChangedEventArgs args)
    {
        if (_editingWorkflow is null || _editingOriginalId is null)
            return;

        if (args.Kind == WorkflowRepositoryChangeKind.Deleted &&
            string.Equals(args.WorkflowId, _editingOriginalId, StringComparison.Ordinal))
        {
            _editingWorkflow = null;
            _editingOriginalId = null;
            _editingVersion = 0;
            _editingSavedVersion = 0;
            SetFeedback("The open workflow was deleted externally.", isError: false);
            return;
        }

        if (args.Kind == WorkflowRepositoryChangeKind.Renamed &&
            string.Equals(args.PreviousWorkflowId, _editingOriginalId, StringComparison.Ordinal))
        {
            var latestRenamed = Volatile.Read(ref _cachedWorkflows)
                .FirstOrDefault(w => string.Equals(w.Id, args.WorkflowId, StringComparison.Ordinal));
            if (!IsEditorDirty && latestRenamed is not null)
            {
                OpenWorkflowInEditor(latestRenamed);
                SetFeedback($"Workflow renamed externally to '{latestRenamed.Name}' ({latestRenamed.Id}).", isError: false);
            }
            else
            {
                _editingOriginalId = args.WorkflowId;
                SetFeedback($"This workflow was renamed externally to '{args.WorkflowId}'.", isError: false);
            }
            return;
        }

        if (args.Kind == WorkflowRepositoryChangeKind.Saved &&
            !IsEditorDirty &&
            string.Equals(args.WorkflowId, _editingOriginalId, StringComparison.Ordinal))
        {
            var latest = Volatile.Read(ref _cachedWorkflows)
                .FirstOrDefault(w => string.Equals(w.Id, _editingOriginalId, StringComparison.Ordinal));
            if (latest is not null)
            {
                var latestJson = WorkflowJson.Serialize(latest);
                if (!string.Equals(latestJson, _editingOriginalJson, StringComparison.Ordinal))
                    OpenWorkflowInEditor(latest);
            }
        }
    }

    private void DrawWorkflowsSection()
    {
        DrawNewWorkflowPopup();
        DrawImportClipboardPopup();
        DrawDeleteWorkflowPopup();

        if (_editingWorkflow is not null)
        {
            DrawStructuredWorkflowEditor();
            return;
        }

        DrawWorkflowsListView();
    }

    private void DrawWorkflowsListView()
    {
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var resolver = new SnapshotWorkflowResolver(workflows);

        UiTheme.DrawCard(IconFont, "wfListToolbarCard", "Workflows Workspace", () =>
        {
            if (UiTheme.DrawAccentButton("+ New Workflow###wfBtnNew"))
            {
                _newWfName = "My Automation Loop";
                _newWfId = WorkflowGraphEditor.SlugifyId(_newWfName, workflows.Select(static w => w.Id));
                _newWfDesc = string.Empty;
                _newWfIdTouched = false;
                _openNewWorkflowPopup = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Import .json File###wfBtnImpFile"))
                OpenImportJsonFileDialog();

            ImGui.SameLine();
            if (ImGui.Button("Import JSON Text###wfBtnImpClip"))
            {
                _importJsonBuffer = ImGui.GetClipboardText() ?? string.Empty;
                _importOverwrite = false;
                _openImportClipboardPopup = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Refresh###wfBtnRef"))
                RequestWorkflowRefresh();

            ImGui.Spacing();
            ImGui.SetNextItemWidth(260f);
            ImGui.InputTextWithHint("###wfSearch", "Filter by name, ID, or node...", ref _wfSearchQuery, 128);
            ImGui.SameLine();

            DrawHealthFilterButton("All", null);
            ImGui.SameLine();
            DrawHealthFilterButton("Valid", WorkflowHealthStatus.Valid);
            ImGui.SameLine();
            DrawHealthFilterButton("Warnings", WorkflowHealthStatus.Warnings);
            ImGui.SameLine();
            DrawHealthFilterButton("Invalid", WorkflowHealthStatus.Invalid);
        }, FontAwesomeIcon.List);

        ImGui.Spacing();

        var filtered = WorkflowGraphEditor.FilterWorkflows(workflows, _registry, resolver, _wfSearchQuery, _wfHealthFilter);

        UiTheme.DrawCard(IconFont, "wfListTableCard", $"Saved Workflows ({filtered.Count} / {workflows.Count})", () =>
        {
            if (filtered.Count == 0)
            {
                ImGui.TextDisabled("No workflows match the current filter. Create or import a workflow above.");
                return;
            }

            if (!ImGui.BeginTable("###wfTable", 4,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, Math.Max(260f, ImGui.GetContentRegionAvail().Y - 6f))))
            {
                return;
            }

            ImGui.TableSetupColumn("Workflow", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Health", ImGuiTableColumnFlags.WidthFixed, 108f);
            ImGui.TableSetupColumn("Structure", ImGuiTableColumnFlags.WidthFixed, 132f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 232f);
            ImGui.TableHeadersRow();

            foreach (var wf in filtered)
            {
                var health = WorkflowGraphEditor.EvaluateHealth(wf, _registry, resolver);
                ImGui.TableNextRow();
                ImGui.PushID(wf.Id);

                ImGui.TableNextColumn();
                UiTheme.DrawStatusDot(HealthColor(health.Status));
                ImGui.SameLine(0f, 4f);
                if (ImGui.Selectable($"{wf.Name}###openRow", false, ImGuiSelectableFlags.None))
                    OpenWorkflowInEditor(wf);
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip($"{wf.Id}\n{(string.IsNullOrWhiteSpace(wf.Description) ? "Click to edit nodes, variables, and wires." : wf.Description)}");
                ImGui.TextDisabled($"  {wf.Id}");

                ImGui.TableNextColumn();
                var healthText = health.Status switch
                {
                    WorkflowHealthStatus.Valid => "Valid",
                    WorkflowHealthStatus.Warnings => $"{health.WarningCount} Warn",
                    _ => $"{health.ErrorCount} Err"
                };
                ImGui.TextColored(HealthColor(health.Status), healthText);
                if (!string.IsNullOrEmpty(health.FirstIssueMessage) && ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip(health.FirstIssueMessage);

                ImGui.TableNextColumn();
                var exposedCount = wf.Variables.Values.Count(static v => v.Exposed);
                ImGui.TextUnformatted($"{wf.Nodes.Count} nodes, {wf.Edges.Count} wires");
                ImGui.TextDisabled($"{exposedCount} HUD vars");

                ImGui.TableNextColumn();
                if (UiTheme.DrawAccentButton("Edit###rowEdit"))
                    OpenWorkflowInEditor(wf);

                ImGui.SameLine();
                ImGui.BeginDisabled(!health.CanRun);
                if (UiTheme.DrawSuccessButton("Run###rowRun"))
                {
                    _config.SelectedWorkflowId = wf.Id;
                    SaveConfigAsync();
                    TryStartSelectedWorkflow(wf, workflows);
                    _selectedSection = NavSection.Runner;
                }
                ImGui.EndDisabled();

                ImGui.SameLine();
                if (ImGui.Button("Dup###rowDup"))
                {
                    var sourceId = wf.Id;
                    RunBackgroundIo(() =>
                    {
                        var copy = _repository.Duplicate(sourceId);
                        return $"Duplicated workflow as '{copy.Name}' ({copy.Id}).";
                    });
                }

                ImGui.SameLine();
                if (ImGui.Button("Export###rowExp"))
                    OpenExportJsonFileDialog(wf);

                ImGui.SameLine();
                var ctrlHeld = ImGui.GetIO().KeyCtrl;
                ImGui.BeginDisabled(!ctrlHeld);
                if (UiTheme.DrawDangerButton("Del###rowDel"))
                {
                    _pendingDeleteWorkflow = wf;
                    _openDeleteWorkflowPopup = true;
                }
                ImGui.EndDisabled();
                if (!ctrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    UiTheme.DrawWrappedTooltip("Hold Ctrl to enable Delete.");

                ImGui.PopID();
            }

            ImGui.EndTable();
        }, FontAwesomeIcon.FolderOpen);
    }

    private void DrawHealthFilterButton(string label, WorkflowHealthStatus? filter)
    {
        var active = _wfHealthFilter == filter;
        if (active ? UiTheme.DrawAccentButton($"{label}###hf_{label}") : ImGui.Button($"{label}###hf_{label}"))
            _wfHealthFilter = filter;
    }

    private void DrawStructuredWorkflowEditor()
    {
        var wf = _editingWorkflow!;
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var resolver = new SnapshotWorkflowResolver(workflows);
        var health = WorkflowGraphEditor.EvaluateHealth(wf, _registry, resolver);
        var dirty = IsEditorDirty;

        // Top action bar
        if (ImGui.Button("← Back to Workflows###edBack"))
        {
            _editingWorkflow = null;
            _editingOriginalId = null;
            return;
        }

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(UiTheme.SectionColor, wf.Name);
        ImGui.SameLine();
        ImGui.TextDisabled($"({wf.Id})");

        if (dirty)
        {
            ImGui.SameLine();
            UiTheme.DrawStatusPill(UiTheme.WarningColor, "Unsaved");
        }

        ImGui.Spacing();

        ImGui.BeginDisabled(!health.CanSave);
        if (UiTheme.DrawAccentButton("Save Workflow###edSave"))
            SaveEditingWorkflowAsync();
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(!dirty);
        if (ImGui.Button("Revert###edRevert"))
        {
            var reverted = WorkflowJson.Deserialize<WorkflowGraph>(_editingOriginalJson);
            if (reverted is not null)
                OpenWorkflowInEditor(reverted);
            SetFeedback("Reverted unsaved changes.", isError: false);
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(!health.CanRun);
        if (UiTheme.DrawSuccessButton("Run###edRun"))
        {
            TryStartSelectedWorkflow(wf, workflows);
            _selectedSection = NavSection.Runner;
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("Export .json###edExpFile"))
            OpenExportJsonFileDialog(wf);

        ImGui.SameLine();
        if (ImGui.Button("Copy JSON###edCopyJson"))
        {
            ImGui.SetClipboardText(WorkflowJson.Serialize(wf));
            SetFeedback($"Copied JSON for '{wf.Name}' to clipboard.", isError: false);
        }

        ImGui.SameLine();
        var editorCtrlHeld = ImGui.GetIO().KeyCtrl;
        ImGui.BeginDisabled(!editorCtrlHeld);
        if (UiTheme.DrawDangerButton("Delete###edDel"))
        {
            _pendingDeleteWorkflow = wf;
            _openDeleteWorkflowPopup = true;
        }
        ImGui.EndDisabled();
        if (!editorCtrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            UiTheme.DrawWrappedTooltip("Hold Ctrl to enable Delete.");

        if (health.Status != WorkflowHealthStatus.Valid && !string.IsNullOrEmpty(health.FirstIssueMessage))
        {
            ImGui.Spacing();
            UiTheme.DrawAlertBanner(
                IconFont,
                HealthColor(health.Status),
                health.Status == WorkflowHealthStatus.Invalid ? FontAwesomeIcon.ExclamationCircle : FontAwesomeIcon.ExclamationTriangle,
                $"{health.ErrorCount} error(s), {health.WarningCount} warning(s) — {health.FirstIssueMessage}",
                "edValidationBanner");
        }

        ImGui.Spacing();

        DrawEditorSubTabButton("Nodes & Inspector", EditorSubTab.Nodes, wf.Nodes.Count);
        ImGui.SameLine();
        DrawEditorSubTabButton("Connections", EditorSubTab.Connections, wf.Edges.Count);
        ImGui.SameLine();
        DrawEditorSubTabButton("Variables", EditorSubTab.Variables, wf.Variables.Count);
        ImGui.SameLine();
        DrawEditorSubTabButton("Overview & JSON", EditorSubTab.Overview, null);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        switch (_editorSubTab)
        {
            case EditorSubTab.Nodes:
                DrawEditorNodesSplit(wf);
                break;
            case EditorSubTab.Connections:
                DrawEditorConnectionsTab(wf);
                break;
            case EditorSubTab.Variables:
                DrawEditorVariablesTab(wf);
                break;
            case EditorSubTab.Overview:
                DrawEditorOverviewTab(wf, health);
                break;
        }
    }

    private void DrawEditorSubTabButton(string label, EditorSubTab tab, int? count)
    {
        var text = count is { } c ? $"{label} ({c})###sub_{tab}" : $"{label}###sub_{tab}";
        if (_editorSubTab == tab ? UiTheme.DrawAccentButton(text) : ImGui.Button(text))
        {
            _editorSubTab = tab;
            if (tab == EditorSubTab.Overview && _editingWorkflow is not null && !_overviewJsonDirty)
                _overviewJsonBuffer = WorkflowJson.Serialize(_editingWorkflow);
        }
    }

    // -------------------------------------------------------------------------
    // Editor Sub-Tab 1: Nodes List + Click-to-Modify Node Inspector
    // -------------------------------------------------------------------------

    private void DrawEditorNodesSplit(WorkflowGraph wf)
    {
        DrawAddNodePopup();

        var avail = ImGui.GetContentRegionAvail();
        var listWidth = Math.Clamp(avail.X * 0.36f, 230f, 340f);

        // Left Pane: Ordered Node List
        if (ImGui.BeginChild("###edNodeListPane", new Vector2(listWidth, 0f), true))
        {
            if (UiTheme.DrawAccentButton("+ Add Node###edAddNodeBtn", new Vector2(-1f, 0f)))
                _openAddNodePopup = true;

            ImGui.Spacing();
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("###nodeSearch", "Filter nodes...", ref _nodeSearchFilter, 64);
            ImGui.Spacing();

            var activeRunSnap = _runner.LatestSnapshot;
            var bps = activeRunSnap.Breakpoints;

            if (ImGui.BeginChild("###nodeListScroll", new Vector2(0f, Math.Max(140f, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - 8f)), false))
            {
                for (var i = 0; i < wf.Nodes.Count; i++)
                {
                    var node = wf.Nodes[i];
                    var hasSchema = _registry.TryGet(node.Type, out var handler);
                    var def = hasSchema ? handler!.Definition : null;

                    if (!string.IsNullOrWhiteSpace(_nodeSearchFilter))
                    {
                        var q = _nodeSearchFilter.Trim();
                        if (!(node.Label ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !node.Type.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !node.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    var isSelected = string.Equals(_editingSelectedNodeId, node.Id, StringComparison.Ordinal);
                    var accent = UiTheme.ParseHexColor(def?.AccentColor, UiTheme.WarningColor);
                    var outCount = wf.Edges.Count(e => string.Equals(e.FromNode, node.Id, StringComparison.Ordinal));
                    var hasBp = bps.Contains(node.Id);
                    var isActiveNode = string.Equals(activeRunSnap.ActiveNodeId, node.Id, StringComparison.Ordinal) &&
                                       activeRunSnap.Status is RunStatus.Running or RunStatus.Paused;

                    ImGui.PushID(node.Id);
                    if (isSelected)
                        ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.SidebarNavActiveBg);

                    UiTheme.DrawStatusDot(isActiveNode ? UiTheme.ActiveGreenColor : accent, 4f);
                    ImGui.SameLine(0f, 4f);

                    var displayTitle = string.IsNullOrWhiteSpace(node.Label) ? (def?.DisplayName ?? node.Type) : node.Label;
                    var bpTag = hasBp ? " [BP]" : string.Empty;
                    if (ImGui.Selectable($"{i + 1}. {displayTitle}{bpTag}###nodeRow", isSelected))
                    {
                        _editingSelectedNodeId = node.Id;
                        _ghostConfigLoadedNodeId = null;
                        _ghostConfigError = null;
                    }

                    if (isSelected)
                        ImGui.PopStyleColor();

                    ImGui.Indent(16f);
                    ImGui.TextDisabled($"{node.Type}  •  {outCount} out");
                    ImGui.Unindent(16f);

                    ImGui.PopID();
                }
            }
            ImGui.EndChild();

            // Node list footer controls (Up / Down / Duplicate / Delete)
            var selNode = wf.Nodes.FirstOrDefault(n => string.Equals(n.Id, _editingSelectedNodeId, StringComparison.Ordinal));
            var isStart = selNode is not null && string.Equals(selNode.Type, "core.start", StringComparison.Ordinal);

            ImGui.Separator();
            ImGui.BeginDisabled(selNode is null);
            if (ImGui.Button("Up###nUp") && selNode is not null)
                SetEditingWorkflow(WorkflowGraphEditor.MoveNodeOrder(_editingWorkflow!, selNode.Id, -1));
            ImGui.SameLine();
            if (ImGui.Button("Down###nDown") && selNode is not null)
                SetEditingWorkflow(WorkflowGraphEditor.MoveNodeOrder(_editingWorkflow!, selNode.Id, +1));
            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(selNode is null || isStart);
            if (ImGui.Button("Dup###nDup") && selNode is not null)
            {
                var (next, copy) = WorkflowGraphEditor.DuplicateNode(_editingWorkflow!, selNode.Id);
                SetEditingWorkflow(next);
                if (copy is not null) _editingSelectedNodeId = copy.Id;
            }
            ImGui.SameLine();
            if (UiTheme.DrawDangerButton("Del###nDel") && selNode is not null)
            {
                var (next, deleted) = WorkflowGraphEditor.DeleteNode(_editingWorkflow!, selNode.Id);
                if (deleted)
                {
                    SetEditingWorkflow(next);
                    _editingSelectedNodeId = next.Nodes.FirstOrDefault()?.Id;
                }
            }
            ImGui.EndDisabled();
        }
        ImGui.EndChild();

        ImGui.SameLine();

        // Right Pane: Detailed Node Inspector
        if (ImGui.BeginChild("###edNodeInspectorPane", Vector2.Zero, false))
        {
            var node = _editingWorkflow!.Nodes.FirstOrDefault(n => string.Equals(n.Id, _editingSelectedNodeId, StringComparison.Ordinal));
            if (node is null)
            {
                ImGui.TextDisabled("Select a node from the list on the left to inspect and edit its settings.");
            }
            else
            {
                DrawSelectedNodeInspector(_editingWorkflow!, node);
            }
        }
        ImGui.EndChild();
    }

    private void DrawSelectedNodeInspector(WorkflowGraph wf, WorkflowNode node)
    {
        var hasSchema = _registry.TryGet(node.Type, out var handler);
        var def = hasSchema ? handler!.Definition : null;

        // Card 1: Node Identity & Debug
        UiTheme.DrawCard(IconFont, "nodeIdentityCard", $"Node: {node.Label ?? def?.DisplayName ?? node.Type} ({node.Id})", () =>
        {
            var label = node.Label ?? string.Empty;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Title");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(180f, ImGui.GetContentRegionAvail().X - 140f));
            if (ImGui.InputText("###inspNodeLabel", ref label, 128))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeLabel(_editingWorkflow!, node.Id, label));

            ImGui.SameLine();
            if (UiTheme.DrawSuccessButton("Test Node###inspTestNode"))
                TestSelectedNodeAsync(_editingWorkflow!, node.Id);

            ImGui.TextDisabled($"Type: {node.Type}  |  Category: {def?.Category ?? "Ghost Node"}");
            if (!string.IsNullOrWhiteSpace(def?.Description))
                ImGui.TextWrapped(def.Description);

            var bps = _runner.LatestSnapshot.Breakpoints;
            var hasBp = bps.Contains(node.Id);
            if (ImGui.Checkbox("Pause on Breakpoint before executing this node###inspBp", ref hasBp))
            {
                var nextBps = new HashSet<string>(bps, StringComparer.Ordinal);
                if (hasBp) nextBps.Add(node.Id);
                else nextBps.Remove(node.Id);
                _runner.SetBreakpoints(nextBps);
            }
        }, FontAwesomeIcon.Cube);

        ImGui.Spacing();

        // Card 2: Parameters (Schema-Driven or Ghost Raw JSON)
        UiTheme.DrawCard(IconFont, "nodeParamsCard", def is null ? "Ghost Node Raw JSON Config" : "Parameters", () =>
        {
            if (def is null)
            {
                UiTheme.DrawAlertBanner(
                    IconFont,
                    UiTheme.WarningColor,
                    FontAwesomeIcon.ExclamationTriangle,
                    $"Unloaded node type '{node.Type}'. Edit raw JSON config below; all data is preserved on save.",
                    "ghostWarn");
                ImGui.Spacing();

                if (!string.Equals(_ghostConfigLoadedNodeId, node.Id, StringComparison.Ordinal))
                {
                    _ghostConfigLoadedNodeId = node.Id;
                    _ghostConfigJsonBuffer = WorkflowJson.Serialize(node.Config);
                    _ghostConfigError = null;
                }

                ImGui.InputTextMultiline("###ghostJson", ref _ghostConfigJsonBuffer, 16384, new Vector2(-1f, 140f));
                if (UiTheme.DrawAccentButton("Apply Raw JSON Config###applyGhostJson"))
                {
                    var (nextWf, err) = WorkflowGraphEditor.ReplaceNodeConfigFromJson(_editingWorkflow!, node.Id, _ghostConfigJsonBuffer);
                    _ghostConfigError = err;
                    if (err is null)
                    {
                        SetEditingWorkflow(nextWf);
                        SetFeedback($"Updated raw JSON config for '{node.Id}'.", isError: false);
                    }
                }
                if (!string.IsNullOrEmpty(_ghostConfigError))
                    ImGui.TextColored(UiTheme.ErrorColor, _ghostConfigError);
                return;
            }

            if (def.Parameters.Count == 0)
            {
                ImGui.TextDisabled("This node has no configurable parameters.");
                return;
            }

            if (WorkflowGraphEditor.ShouldShowLowSettleHint(node, def, out var curSettle, out var recSettle))
            {
                UiTheme.DrawAlertBanner(
                    IconFont,
                    UiTheme.WarningColor,
                    FontAwesomeIcon.ExclamationTriangle,
                    $"Low settle delay ({curSettle} ms) without Wait for Completion may finish before FFXIV UI/server state updates.",
                    "lowSettleHint");
                if (ImGui.SmallButton($"Apply Recommended ({recSettle} ms)###applyRecSettle"))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(_editingWorkflow!, node.Id, "settleMs", WorkflowValue.FromInt(recSettle)));
                ImGui.SameLine();
                if (ImGui.SmallButton("Add Completion Condition###addRecComp"))
                {
                    var recComp = NodeCompletionPresets.GetRecommendedConfig(node.Type);
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(
                        _editingWorkflow!,
                        node.Id,
                        enabled: recComp.Enabled,
                        preset: recComp.Preset,
                        presetTarget: recComp.PresetTarget,
                        stableForMs: recComp.StableForMs));
                }
                ImGui.Spacing();
            }

            foreach (var p in def.Parameters)
            {
                if (!WorkflowGraphEditor.IsParameterVisible(p, node, def))
                    continue;
                DrawSchemaParameterControl(_editingWorkflow!, node, p);
                ImGui.Spacing();
            }
        }, FontAwesomeIcon.SlidersH);

        ImGui.Spacing();

        // Card 3: Node Connections & Wire Styling
        UiTheme.DrawCard(IconFont, "nodeConnsCard", "Connections & Wire Routing", () =>
        {
            var curWf = _editingWorkflow!;
            var outputs = def?.ExecOutputs ?? [new PortDefinition("exec.out", "Out")];
            var otherNodes = curWf.Nodes.Where(n => !string.Equals(n.Id, node.Id, StringComparison.Ordinal) &&
                                                    !string.Equals(n.Type, "core.start", StringComparison.Ordinal)).ToList();

            foreach (var port in outputs)
            {
                ImGui.PushID(port.Id);
                var edge = curWf.Edges.FirstOrDefault(e =>
                    string.Equals(e.FromNode, node.Id, StringComparison.Ordinal) &&
                    string.Equals(e.FromPort, port.Id, StringComparison.Ordinal));

                var targetNode = edge is not null
                    ? curWf.Nodes.FirstOrDefault(n => string.Equals(n.Id, edge.ToNode, StringComparison.Ordinal))
                    : null;

                var targetPreview = targetNode is not null
                    ? $"{targetNode.Label ?? targetNode.Type} ({targetNode.Id})"
                    : "(Disconnected)";

                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(UiTheme.SectionColor, $"{port.Label} ({port.Id})");
                ImGui.SameLine(145f);
                ImGui.SetNextItemWidth(Math.Max(160f, ImGui.GetContentRegionAvail().X - 90f));
                if (ImGui.BeginCombo("###portTarget", targetPreview))
                {
                    if (ImGui.Selectable("(Disconnected)", edge is null))
                        SetEditingWorkflow(WorkflowGraphEditor.DisconnectPort(_editingWorkflow!, node.Id, port.Id));

                    foreach (var cand in otherNodes)
                    {
                        var isSel = edge is not null && string.Equals(edge.ToNode, cand.Id, StringComparison.Ordinal);
                        if (ImGui.Selectable($"{cand.Label ?? cand.Type} ({cand.Id})###cand_{cand.Id}", isSel))
                        {
                            var (next, _) = WorkflowGraphEditor.Connect(_editingWorkflow!, node.Id, port.Id, cand.Id, "exec.in");
                            SetEditingWorkflow(next);
                        }
                    }
                    ImGui.EndCombo();
                }

                if (edge is not null)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Jump###jmp"))
                        _editingSelectedNodeId = edge.ToNode;

                    ImGui.Indent(16f);
                    var routing = edge.Routing ?? "auto";
                    ImGui.SetNextItemWidth(95f);
                    if (ImGui.BeginCombo("Style###wireStyle", routing))
                    {
                        foreach (var opt in new[] { "auto", "bezier", "step", "straight" })
                        {
                            if (ImGui.Selectable(opt, routing == opt))
                            {
                                SetEditingWorkflow(opt == "auto"
                                    ? WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, clearRouting: true)
                                    : WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, routing: opt));
                            }
                        }
                        ImGui.EndCombo();
                    }

                    ImGui.SameLine();
                    var above = edge.AboveNodes ?? false;
                    if (ImGui.Checkbox("Above Nodes###wireAbove", ref above))
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, aboveNodes: above));

                    ImGui.SameLine();
                    var edgeLabel = edge.Label ?? string.Empty;
                    ImGui.SetNextItemWidth(130f);
                    if (ImGui.InputTextWithHint("###wireLabel", "Wire label...", ref edgeLabel, 64))
                    {
                        SetEditingWorkflow(string.IsNullOrWhiteSpace(edgeLabel)
                            ? WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, clearLabel: true)
                            : WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, label: edgeLabel));
                    }

                    ImGui.Unindent(16f);
                }

                ImGui.PopID();
            }

            var incoming = curWf.Edges.Where(e => string.Equals(e.ToNode, node.Id, StringComparison.Ordinal)).ToList();
            if (incoming.Count > 0)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextDisabled($"Incoming Wires ({incoming.Count}):");
                foreach (var inc in incoming)
                {
                    var src = curWf.Nodes.FirstOrDefault(n => string.Equals(n.Id, inc.FromNode, StringComparison.Ordinal));
                    if (ImGui.SmallButton($"← {src?.Label ?? inc.FromNode} ({inc.FromPort})##inc_{inc.Id}"))
                        _editingSelectedNodeId = inc.FromNode;
                }
            }
        }, FontAwesomeIcon.ShareAlt);

        ImGui.Spacing();

        // Card 4: Resilience
        UiTheme.DrawCard(IconFont, "nodeResilienceCard", "Resilience & Retry Policy", () =>
        {
            var timeout = node.Resilience.TimeoutMs;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Timeout (ms)###resTo", ref timeout, 500, 2000))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeResilience(_editingWorkflow!, node.Id, timeoutMs: timeout));

            var retries = node.Resilience.MaxRetries;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Max Retries###resRe", ref retries, 1, 2))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeResilience(_editingWorkflow!, node.Id, maxRetries: retries));

            var delay = node.Resilience.RetryDelayMs;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Retry Delay (ms)###resDl", ref delay, 100, 500))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeResilience(_editingWorkflow!, node.Id, retryDelayMs: delay));
        }, FontAwesomeIcon.ShieldAlt);

        // Card 4b: Wait for Completion (for game.* and extension nodes)
        if (def?.SupportsCompletionCondition == true || node.Completion is not null)
        {
            ImGui.Spacing();
            DrawNodeCompletionCard(node);
        }

        // Card 5: Pin Output (from Test Node or last run)
        var pin = _editorTestPins.TryGetValue(node.Id, out var tp)
            ? tp
            : (_runner.LatestSnapshot.NodePins.TryGetValue(node.Id, out var rp) ? rp : null);
        if (pin is not null)
        {
            ImGui.Spacing();
            UiTheme.DrawCard(IconFont, "nodePinCard", $"Last Pin Output ({pin.Status.ToUpperInvariant()} · {pin.ElapsedMs:0.#}ms)", () =>
            {
                if (!string.IsNullOrEmpty(pin.ErrorMessage))
                    ImGui.TextColored(UiTheme.ErrorColor, $"[{pin.ErrorCode}] {pin.ErrorMessage}");
                ImGui.TextWrapped(WorkflowJson.Serialize(pin.Outputs));
            }, FontAwesomeIcon.Terminal);
        }
    }

    private void DrawNodeCompletionCard(WorkflowNode node)
    {
        var comp = node.Completion ?? new NodeCompletionConfig();
        var headerFlags = comp.Enabled ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        var headerTitle = comp.Enabled
            ? "Wait for Completion (ON)###nodeCompHeader"
            : "Wait for Completion (OFF)###nodeCompHeader";

        UiTheme.DrawCard(IconFont, "nodeCompletionCard", "Post-Action Verification", () =>
        {
            ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.CategoryHeaderBg);
            var open = ImGui.CollapsingHeader(headerTitle, headerFlags);
            ImGui.PopStyleColor();
            if (!open)
                return;

            ImGui.Spacing();

            var enabled = comp.Enabled;
            if (ImGui.Checkbox("Enable Wait for Completion###compEn", ref enabled))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, enabled: enabled));

            var normalizedPreset = NodeCompletionPresets.NormalizePreset(comp.Preset);
            ImGui.SetNextItemWidth(220f);
            if (ImGui.BeginCombo("Preset###compPreset", FormatCompletionPresetLabel(normalizedPreset)))
            {
                foreach (var p in NodeCompletionPresets.AllPresets)
                {
                    var isSelected = string.Equals(p, normalizedPreset, StringComparison.Ordinal);
                    if (ImGui.Selectable(FormatCompletionPresetLabel(p), isSelected))
                    {
                        var suggestedStable = string.Equals(p, "notOccupied", StringComparison.Ordinal) && comp.StableForMs == 0
                            ? 200
                            : comp.StableForMs;
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(
                            _editingWorkflow!,
                            node.Id,
                            preset: p,
                            stableForMs: suggestedStable));
                    }
                }
                ImGui.EndCombo();
            }

            if (NodeCompletionPresets.RequiresPresetTarget(normalizedPreset))
            {
                var target = comp.PresetTarget ?? string.Empty;
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputTextWithHint("Addon Target###compTarget", "e.g. Request, SelectString, JournalResult", ref target, 128))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, presetTarget: target));
            }
            else if (string.Equals(normalizedPreset, "custom", StringComparison.Ordinal))
            {
                var cond = comp.Condition ?? string.Empty;
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputTextWithHint("Condition###compCond", "e.g. leves.allowances < $before.leveAllowances", ref cond, 512))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, condition: cond));
            }

            if (!string.Equals(normalizedPreset, "custom", StringComparison.Ordinal))
            {
                var preview = NodeCompletionPresets.TryResolveExpression(normalizedPreset, comp.PresetTarget, comp.Condition, out var expr, out _)
                    ? expr
                    : "(set addon target)";
                ImGui.TextDisabled($"Expression: {preview}");
            }

            var pollMs = comp.PollIntervalMs;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Poll Interval (ms)###compPoll", ref pollMs, 20, 100))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, pollIntervalMs: pollMs));

            var timeoutMs = comp.TimeoutMs;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Timeout (ms)###compTo", ref timeoutMs, 500, 2000))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, timeoutMs: timeoutMs));
            UiTheme.DrawHelpMarker("0 shares the remaining outer Resilience TimeoutMs.");

            var stableMs = comp.StableForMs;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputInt("Stable For (ms)###compSt", ref stableMs, 50, 200))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, stableForMs: stableMs));
            UiTheme.DrawHelpMarker("Condition must remain continuously true for this many ms (anti-flicker).");

            var onTimeout = NodeCompletionPresets.NormalizeOnTimeout(comp.OnTimeout);
            ImGui.SetNextItemWidth(220f);
            if (ImGui.BeginCombo("On Timeout###compOnTo", onTimeout == "continue" ? "Continue with Warning" : "Fault (Retry / OnError)"))
            {
                if (ImGui.Selectable("Fault (Retry / OnError)", onTimeout == "fault"))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, onTimeout: "fault"));
                if (ImGui.Selectable("Continue with Warning", onTimeout == "continue"))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, onTimeout: "continue"));
                ImGui.EndCombo();
            }

            if (node.Completion is not null && !comp.Enabled)
            {
                ImGui.Spacing();
                if (ImGui.SmallButton("Reset & Omit From JSON###compClear"))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, clear: true));
            }
        }, FontAwesomeIcon.CheckCircle);
    }

    private static string FormatCompletionPresetLabel(string preset) => preset switch
    {
        "custom" => "Custom Expression",
        "addonClosed" => "Addon Closed",
        "addonOpened" => "Addon Opened",
        "notOccupied" => "Not Occupied",
        "levesDecreased" => "Leve Allowances Decreased",
        "acceptedLevesChanged" => "Accepted Leves Changed",
        "gilChanged" => "Gil Changed",
        _ => preset
    };

    private void DrawSchemaParameterControl(WorkflowGraph wf, WorkflowNode node, ParameterDefinition p)
    {
        ImGui.PushID(p.Key);
        var val = WorkflowGraphEditor.GetEffectiveParameterValue(node, p);

        if (p.FieldType == ParameterFieldType.Bool)
        {
            var b = val.AsBool();
            if (ImGui.Checkbox(p.Label, ref b))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(_editingWorkflow!, node.Id, p.Key, WorkflowValue.FromBool(b)));
            if (!string.IsNullOrWhiteSpace(p.Description))
                UiTheme.DrawHelpMarker(p.Description);
        }
        else if (p.FieldType == ParameterFieldType.Select && p.Options is { Count: > 0 })
        {
            var cur = val.AsString();
            var curOpt = p.Options.FirstOrDefault(o => string.Equals(o.Value, cur, StringComparison.Ordinal));
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(p.Label);
            if (!string.IsNullOrWhiteSpace(p.Description))
                UiTheme.DrawHelpMarker(p.Description);
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.BeginCombo("###sel", curOpt?.Label ?? cur))
            {
                foreach (var opt in p.Options)
                {
                    if (ImGui.Selectable(opt.Label, string.Equals(opt.Value, cur, StringComparison.Ordinal)))
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(_editingWorkflow!, node.Id, p.Key, WorkflowValue.FromString(opt.Value)));
                }
                ImGui.EndCombo();
            }
        }
        else
        {
            var str = val.AsString();
            var isExpr = p.FieldType == ParameterFieldType.Expression || str.Contains("{{", StringComparison.Ordinal);

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(p.Label);
            if (!string.IsNullOrWhiteSpace(p.Description))
                UiTheme.DrawHelpMarker(p.Description);

            if (p.AllowExpression && p.FieldType != ParameterFieldType.Expression)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(isExpr ? "Expr → Fixed###mode" : "Fixed → Expr###mode"))
                {
                    var trimmed = str.Trim();
                    var toggled = isExpr
                        ? (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal)
                            ? trimmed[2..^2].Trim()
                            : trimmed)
                        : (trimmed.Length > 0 ? $"{{{{ {trimmed} }}}}" : "{{ vars. }}");
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                        _editingWorkflow!, node.Id, p.Key, WorkflowGraphEditor.ParseParameterInput(toggled, p.FieldType)));
                    str = toggled;
                }
            }

            if (p.FieldType == ParameterFieldType.NpcPicker)
            {
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton("Pick Target NPC###pickNpc"))
                    CaptureTargetNpcIntoNodeAsync(node.Id, p.Key);
            }
            else if (p.FieldType == ParameterFieldType.AddonPicker)
            {
                ImGui.SameLine();
                if (UiTheme.DrawAccentButton("Capture Open Addons###pickAddons"))
                    CaptureOpenAddonsIntoNodeAsync(node.Id, p.Key);
            }

            ImGui.SetNextItemWidth(-1f);
            if (ImGui.InputText("###paramVal", ref str, 512))
            {
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                    _editingWorkflow!, node.Id, p.Key, WorkflowGraphEditor.ParseParameterInput(str, p.FieldType)));
            }

            if (p.AllowExpression && wf.Variables.Count > 0)
            {
                var firstChip = true;
                foreach (var varKey in wf.Variables.Keys)
                {
                    if (!firstChip) ImGui.SameLine();
                    firstChip = false;
                    if (ImGui.SmallButton($"+ vars.{varKey}##vc_{varKey}"))
                    {
                        var token = p.FieldType == ParameterFieldType.Expression ? $"vars.{varKey}" : $"{{{{ vars.{varKey} }}}}";
                        var nextVal = string.IsNullOrEmpty(str) ? token : $"{str} {token}";
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                            _editingWorkflow!, node.Id, p.Key, WorkflowGraphEditor.ParseParameterInput(nextVal, p.FieldType)));
                    }
                }
            }
        }

        ImGui.PopID();
    }

    // -------------------------------------------------------------------------
    // Editor Sub-Tab 2: Connections List & Wire Editor
    // -------------------------------------------------------------------------

    private void DrawEditorConnectionsTab(WorkflowGraph wf)
    {
        UiTheme.DrawCard(IconFont, "edAddEdgeCard", "Add Connection (Wire)", () =>
        {
            if (wf.Nodes.Count < 2)
            {
                ImGui.TextDisabled("Add at least one more node before creating connections.");
                return;
            }

            _newEdgeFromIdx = Math.Clamp(_newEdgeFromIdx, 0, wf.Nodes.Count - 1);
            var fromNode = wf.Nodes[_newEdgeFromIdx];
            var fromPorts = _registry.TryGet(fromNode.Type, out var fh) && fh!.Definition.ExecOutputs.Count > 0
                ? fh.Definition.ExecOutputs
                : [new PortDefinition("exec.out", "Out")];
            _newEdgeFromPortIdx = Math.Clamp(_newEdgeFromPortIdx, 0, fromPorts.Count - 1);

            var targetCandidates = wf.Nodes.Where(n => !string.Equals(n.Id, fromNode.Id, StringComparison.Ordinal) &&
                                                       !string.Equals(n.Type, "core.start", StringComparison.Ordinal)).ToList();
            if (targetCandidates.Count == 0)
            {
                ImGui.TextDisabled("No valid target nodes available.");
                return;
            }
            _newEdgeToIdx = Math.Clamp(_newEdgeToIdx, 0, targetCandidates.Count - 1);

            ImGui.SetNextItemWidth(170f);
            if (ImGui.BeginCombo("From###edgeFrom", $"{fromNode.Label ?? fromNode.Type} ({fromNode.Id})"))
            {
                for (var i = 0; i < wf.Nodes.Count; i++)
                {
                    if (ImGui.Selectable($"{wf.Nodes[i].Label ?? wf.Nodes[i].Type} ({wf.Nodes[i].Id})##ef_{i}", i == _newEdgeFromIdx))
                    {
                        _newEdgeFromIdx = i;
                        _newEdgeFromPortIdx = 0;
                    }
                }
                ImGui.EndCombo();
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(110f);
            if (ImGui.BeginCombo("Port###edgePort", fromPorts[_newEdgeFromPortIdx].Label))
            {
                for (var i = 0; i < fromPorts.Count; i++)
                {
                    if (ImGui.Selectable($"{fromPorts[i].Label} ({fromPorts[i].Id})##ep_{i}", i == _newEdgeFromPortIdx))
                        _newEdgeFromPortIdx = i;
                }
                ImGui.EndCombo();
            }

            ImGui.SameLine();
            var toNode = targetCandidates[_newEdgeToIdx];
            ImGui.SetNextItemWidth(170f);
            if (ImGui.BeginCombo("To###edgeTo", $"{toNode.Label ?? toNode.Type} ({toNode.Id})"))
            {
                for (var i = 0; i < targetCandidates.Count; i++)
                {
                    if (ImGui.Selectable($"{targetCandidates[i].Label ?? targetCandidates[i].Type} ({targetCandidates[i].Id})##et_{i}", i == _newEdgeToIdx))
                        _newEdgeToIdx = i;
                }
                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (UiTheme.DrawAccentButton("+ Connect###addEdgeBtn"))
            {
                var (next, added) = WorkflowGraphEditor.Connect(_editingWorkflow!, fromNode.Id, fromPorts[_newEdgeFromPortIdx].Id, toNode.Id, "exec.in");
                SetEditingWorkflow(next);
                if (added is not null)
                    SetFeedback($"Connected {fromNode.Id}:{fromPorts[_newEdgeFromPortIdx].Id} → {toNode.Id}.", isError: false);
            }
        }, FontAwesomeIcon.Plus);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "edEdgesTableCard", $"All Wires ({wf.Edges.Count})", () =>
        {
            if (wf.Edges.Count == 0)
            {
                ImGui.TextDisabled("No connections defined yet.");
                return;
            }

            if (!ImGui.BeginTable("###edgesTable", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                return;

            ImGui.TableSetupColumn("From", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("To", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Style", ImGuiTableColumnFlags.WidthFixed, 92f);
            ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, 130f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 118f);
            ImGui.TableHeadersRow();

            foreach (var edge in wf.Edges.ToList())
            {
                ImGui.TableNextRow();
                ImGui.PushID(edge.Id);

                var src = wf.Nodes.FirstOrDefault(n => string.Equals(n.Id, edge.FromNode, StringComparison.Ordinal));
                var dst = wf.Nodes.FirstOrDefault(n => string.Equals(n.Id, edge.ToNode, StringComparison.Ordinal));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{src?.Label ?? edge.FromNode}");
                ImGui.TextDisabled(edge.FromPort);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{dst?.Label ?? edge.ToNode}");
                ImGui.TextDisabled(edge.ToPort);

                ImGui.TableNextColumn();
                var routing = edge.Routing ?? "auto";
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.BeginCombo("###eroute", routing))
                {
                    foreach (var opt in new[] { "auto", "bezier", "step", "straight" })
                    {
                        if (ImGui.Selectable(opt, routing == opt))
                        {
                            SetEditingWorkflow(opt == "auto"
                                ? WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, clearRouting: true)
                                : WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, routing: opt));
                        }
                    }
                    ImGui.EndCombo();
                }

                ImGui.TableNextColumn();
                var lbl = edge.Label ?? string.Empty;
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputTextWithHint("###elbl", "(none)", ref lbl, 64))
                {
                    SetEditingWorkflow(string.IsNullOrWhiteSpace(lbl)
                        ? WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, clearLabel: true)
                        : WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, label: lbl));
                }

                ImGui.TableNextColumn();
                var above = edge.AboveNodes ?? false;
                if (ImGui.Checkbox("Top###etop", ref above))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, aboveNodes: above));
                ImGui.SameLine();
                if (UiTheme.DrawDangerButton("Del###edel"))
                {
                    var (next, _) = WorkflowGraphEditor.DeleteEdge(_editingWorkflow!, edge.Id);
                    SetEditingWorkflow(next);
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }, FontAwesomeIcon.ShareAlt);
    }

    // -------------------------------------------------------------------------
    // Editor Sub-Tab 3: Variables List & CRUD
    // -------------------------------------------------------------------------

    private void DrawEditorVariablesTab(WorkflowGraph wf)
    {
        DrawRenameVariablePopup();

        UiTheme.DrawCard(IconFont, "edAddVarCard", "Add Workflow Variable", () =>
        {
            ImGui.SetNextItemWidth(140f);
            ImGui.InputTextWithHint("###nvName", "Name (e.g. loops)", ref _newVarName, 64);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(84f);
            if (ImGui.BeginCombo("###nvType", _newVarType))
            {
                foreach (var t in new[] { "string", "int", "float", "bool" })
                {
                    if (ImGui.Selectable(t, _newVarType == t)) _newVarType = t;
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120f);
            ImGui.InputTextWithHint("###nvDef", "Default", ref _newVarDefault, 128);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(130f);
            ImGui.InputTextWithHint("###nvLbl", "HUD Label", ref _newVarLabel, 64);
            ImGui.SameLine();
            ImGui.Checkbox("HUD###nvExp", ref _newVarExposed);
            ImGui.SameLine();
            if (UiTheme.DrawAccentButton("+ Add###nvAdd"))
            {
                var (next, added) = WorkflowGraphEditor.AddVariable(_editingWorkflow!, _newVarName, _newVarType, _newVarDefault, _newVarExposed, _newVarLabel);
                if (added)
                {
                    SetEditingWorkflow(next);
                    SetFeedback($"Added variable '{_newVarName.Trim()}'.", isError: false);
                    _newVarName = string.Empty;
                    _newVarDefault = string.Empty;
                    _newVarLabel = string.Empty;
                }
                else
                {
                    SetFeedback("Variable name is empty or already exists.", isError: true);
                }
            }
        }, FontAwesomeIcon.Plus);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "edVarsTableCard", $"Workflow Variables ({wf.Variables.Count})", () =>
        {
            if (wf.Variables.Count == 0)
            {
                ImGui.TextDisabled("No workflow variables yet.");
                return;
            }

            if (!ImGui.BeginTable("###varsTable", 6, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                return;

            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 120f);
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 82f);
            ImGui.TableSetupColumn("Default", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("HUD Label", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("HUD", ImGuiTableColumnFlags.WidthFixed, 44f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 108f);
            ImGui.TableHeadersRow();

            foreach (var (key, def) in wf.Variables.ToList())
            {
                ImGui.TableNextRow();
                ImGui.PushID(key);

                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"{key}###vcopy"))
                {
                    ImGui.SetClipboardText($"{{{{ vars.{key} }}}}");
                    SetFeedback($"Copied {{{{ vars.{key} }}}} to clipboard.", isError: false);
                }

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.BeginCombo("###vtype", def.Type))
                {
                    foreach (var t in new[] { "string", "int", "float", "bool" })
                    {
                        if (ImGui.Selectable(t, def.Type == t))
                        {
                            var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, type: t);
                            SetEditingWorkflow(next);
                        }
                    }
                    ImGui.EndCombo();
                }

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1f);
                if (string.Equals(def.Type, "bool", StringComparison.OrdinalIgnoreCase))
                {
                    var b = def.Default.AsBool();
                    if (ImGui.Checkbox(b ? "true###vb" : "false###vb", ref b))
                    {
                        var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, rawDefault: b ? "true" : "false");
                        SetEditingWorkflow(next);
                    }
                }
                else
                {
                    var dv = def.Default.AsString();
                    if (ImGui.InputText("###vdv", ref dv, 128))
                    {
                        var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, rawDefault: dv);
                        SetEditingWorkflow(next);
                    }
                }

                ImGui.TableNextColumn();
                var lbl = def.Label ?? string.Empty;
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.InputText("###vlbl", ref lbl, 64))
                {
                    var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, label: lbl);
                    SetEditingWorkflow(next);
                }

                ImGui.TableNextColumn();
                var exp = def.Exposed;
                if (ImGui.Checkbox("###vexp", ref exp))
                {
                    var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, exposed: exp);
                    SetEditingWorkflow(next);
                }

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("Ren###vren"))
                {
                    _renamingVarKey = key;
                    _renameVarBuffer = key;
                    _openRenameVarPopup = true;
                }
                ImGui.SameLine();
                if (UiTheme.DrawDangerButton("Del###vdel"))
                {
                    var (next, _) = WorkflowGraphEditor.DeleteVariable(_editingWorkflow!, key);
                    SetEditingWorkflow(next);
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }, FontAwesomeIcon.List);
    }

    // -------------------------------------------------------------------------
    // Editor Sub-Tab 4: Overview, Metadata, Validation & Raw JSON Transfer
    // -------------------------------------------------------------------------

    private void DrawEditorOverviewTab(WorkflowGraph wf, WorkflowHealthSummary health)
    {
        UiTheme.DrawCard(IconFont, "edMetaCard", "Workflow Metadata", () =>
        {
            var name = wf.Name;
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.InputText("Display Name###metaName", ref name, 128))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateMetadata(_editingWorkflow!, newName: name));

            var id = wf.Id;
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.InputText("Workflow ID (a-z, 0-9, -, _)###metaId", ref id, 64))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateMetadata(_editingWorkflow!, newId: id));

            var desc = wf.Description;
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.InputTextMultiline("Description###metaDesc", ref desc, 512, new Vector2(-1f, 64f)))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateMetadata(_editingWorkflow!, newDescription: desc));
        }, FontAwesomeIcon.InfoCircle);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "edValListCard", $"Validation Report ({health.ErrorCount} Errors, {health.WarningCount} Warnings)", () =>
        {
            if (health.RunIssues.Count == 0)
            {
                ImGui.TextColored(UiTheme.ActiveGreenColor, "All validation checks passed. This workflow is ready to run.");
                return;
            }

            foreach (var issue in health.RunIssues)
            {
                var color = issue.Severity == ValidationSeverity.Error ? UiTheme.ErrorColor : UiTheme.WarningColor;
                ImGui.TextColored(color, $"[{issue.Severity}] {issue.Code}: {issue.Message}");
                if (!string.IsNullOrEmpty(issue.NodeId))
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"Focus {issue.NodeId}##valFoc_{issue.Code}_{issue.NodeId}"))
                    {
                        _editingSelectedNodeId = issue.NodeId;
                        _editorSubTab = EditorSubTab.Nodes;
                    }
                }
            }
        }, FontAwesomeIcon.CheckCircle);

        ImGui.Spacing();

        UiTheme.DrawCard(IconFont, "edJsonTransferCard", "JSON Import / Export", () =>
        {
            if (UiTheme.DrawAccentButton("Export to .json File###ovExpFile"))
                OpenExportJsonFileDialog(wf);
            ImGui.SameLine();
            if (ImGui.Button("Copy JSON###ovCopy"))
            {
                ImGui.SetClipboardText(WorkflowJson.Serialize(wf));
                SetFeedback("Copied workflow JSON to clipboard.", isError: false);
            }
            ImGui.SameLine();
            if (ImGui.Button("Import .json File###ovImpFile"))
                OpenImportJsonFileDialog();
            ImGui.SameLine();
            if (ImGui.Button("Refresh JSON View###ovRefJson"))
            {
                _overviewJsonBuffer = WorkflowJson.Serialize(wf);
                _overviewJsonDirty = false;
            }

            ImGui.Spacing();
            if (ImGui.InputTextMultiline("###ovJsonText", ref _overviewJsonBuffer, 131072, new Vector2(-1f, 180f)))
                _overviewJsonDirty = true;

            ImGui.BeginDisabled(!_overviewJsonDirty);
            if (UiTheme.DrawAccentButton("Apply Edited JSON to Draft###ovApplyJson"))
            {
                var res = WorkflowGraphEditor.ImportFromJson(_overviewJsonBuffer, _registry, overwrite: true);
                if (res.Success && res.Workflow is not null)
                {
                    SetEditingWorkflow(res.Workflow);
                    _editingSelectedNodeId = res.Workflow.Nodes.FirstOrDefault()?.Id;
                    _overviewJsonDirty = false;
                    SetFeedback("Applied JSON edits to draft. Click Save Workflow to persist.", isError: false);
                }
                else
                {
                    SetFeedback(res.Error ?? "Invalid workflow JSON.", isError: true);
                }
            }
            ImGui.EndDisabled();
        }, FontAwesomeIcon.FileImport);
    }

    // -------------------------------------------------------------------------
    // Popups & Async Actions (Zero Synchronous Disk I/O in Draw!)
    // -------------------------------------------------------------------------

    private void DrawAddNodePopup()
    {
        if (_openAddNodePopup)
        {
            _openAddNodePopup = false;
            ImGui.OpenPopup(AddNodePopupId);
        }

        if (!ImGui.BeginPopup(AddNodePopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, "Add Built-In Node");
        ImGui.Separator();

        var groups = _registry.GetDefinitions()
            .Where(static d => !string.Equals(d.TypeId, "core.start", StringComparison.Ordinal))
            .GroupBy(static d => d.Category);

        foreach (var group in groups)
        {
            ImGui.TextColored(UiTheme.SectionColor, group.Key);
            foreach (var def in group)
            {
                if (ImGui.Selectable($"  {def.DisplayName}  ({def.TypeId})###add_{def.TypeId}"))
                {
                    var settings = _settingsBridge.GetSettings();
                    var (next, added) = WorkflowGraphEditor.AddNode(
                        _editingWorkflow!,
                        def,
                        defaultTimeoutMs: settings.DefaultNodeTimeoutMs,
                        defaultMaxRetries: settings.DefaultMaxRetries);
                    SetEditingWorkflow(next);
                    if (added is not null)
                    {
                        _editingSelectedNodeId = added.Id;
                        SetFeedback($"Added node '{def.DisplayName}'.", isError: false);
                    }
                    ImGui.CloseCurrentPopup();
                }
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip(def.Description, 320f);
            }
            ImGui.Spacing();
        }

        ImGui.EndPopup();
    }

    private void DrawNewWorkflowPopup()
    {
        if (_openNewWorkflowPopup)
        {
            _openNewWorkflowPopup = false;
            ImGui.OpenPopup(NewWorkflowPopupId);
        }

        if (!ImGui.BeginPopup(NewWorkflowPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, "Create New Workflow");
        ImGui.Separator();

        ImGui.SetNextItemWidth(280f);
        if (ImGui.InputText("Name###nwName", ref _newWfName, 128) && !_newWfIdTouched)
        {
            var ids = Volatile.Read(ref _cachedWorkflows).Select(static w => w.Id);
            _newWfId = WorkflowGraphEditor.SlugifyId(_newWfName, ids);
        }

        ImGui.SetNextItemWidth(280f);
        if (ImGui.InputText("ID###nwId", ref _newWfId, 64))
            _newWfIdTouched = true;

        ImGui.SetNextItemWidth(280f);
        ImGui.InputText("Description###nwDesc", ref _newWfDesc, 256);

        ImGui.Spacing();
        if (UiTheme.DrawAccentButton("Create###nwCreate"))
        {
            var requestedId = _newWfId.Trim();
            if (!WorkflowGraph.IsValidId(requestedId))
            {
                SetFeedback("Workflow ID must be 1-64 characters: letters, digits, '-' or '_'.", isError: true);
            }
            else
            {
                var settings = _settingsBridge.GetSettings();
                var created = WorkflowGraphEditor.CreateBlank(requestedId, _newWfName, _newWfDesc, settings.DefaultNodeTimeoutMs, settings.DefaultMaxRetries);
                WorkflowGraph? persisted = null;
                RunBackgroundIo(() =>
                {
                    persisted = _repository.CreateNew(created);
                    return $"Created workflow '{persisted.Name}'.";
                }, onSuccessUi: () =>
                {
                    if (persisted is not null)
                        OpenWorkflowInEditor(persisted);
                });
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel###nwCancel"))
            ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }

    private void DrawImportClipboardPopup()
    {
        if (_openImportClipboardPopup)
        {
            _openImportClipboardPopup = false;
            ImGui.OpenPopup(ImportClipboardPopupId);
        }

        if (!ImGui.BeginPopup(ImportClipboardPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, "Import Workflow JSON");
        ImGui.Separator();

        ImGui.InputTextMultiline("###impJsonBuf", ref _importJsonBuffer, 131072, new Vector2(440f, 220f));
        ImGui.Checkbox("Overwrite if Workflow ID already exists###impOver", ref _importOverwrite);

        ImGui.Spacing();
        if (UiTheme.DrawAccentButton("Import###impDo"))
        {
            var raw = _importJsonBuffer;
            var overwrite = _importOverwrite;
            WorkflowGraph? imported = null;
            RunBackgroundIo(() =>
            {
                imported = _repository.ImportJson(raw, overwrite);
                return $"Imported workflow '{imported.Name}' ({imported.Id}).";
            }, onSuccessUi: () =>
            {
                if (imported is not null)
                    OpenWorkflowInEditor(imported);
            });
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel###impCancel"))
            ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }

    private void DrawDeleteWorkflowPopup()
    {
        if (_openDeleteWorkflowPopup)
        {
            _openDeleteWorkflowPopup = false;
            ImGui.OpenPopup(DeleteWorkflowPopupId);
        }

        if (!ImGui.BeginPopup(DeleteWorkflowPopupId))
            return;

        var target = _pendingDeleteWorkflow;
        if (target is null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextColored(UiTheme.ErrorColor, $"Delete '{target.Name}' ({target.Id})?");
        ImGui.TextDisabled("This permanently removes the workflow JSON file.");
        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        if (!ctrlHeld)
            ImGui.TextColored(UiTheme.WarningColor, "Hold Ctrl to unlock the Delete button.");
        ImGui.Spacing();

        ImGui.BeginDisabled(!ctrlHeld);
        if (UiTheme.DrawDangerButton(ctrlHeld ? "Delete Permanently###delConfirm" : "Hold Ctrl to Delete###delConfirm"))
        {
            var id = target.Id;
            var name = target.Name;
            RunBackgroundIo(() =>
            {
                _repository.Delete(id);
                return $"Deleted workflow '{name}'.";
            }, onSuccessUi: () =>
            {
                if (_editingOriginalId == id)
                {
                    _editingWorkflow = null;
                    _editingOriginalId = null;
                    _editingVersion = 0;
                    _editingSavedVersion = 0;
                }
            });
            _pendingDeleteWorkflow = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel###delCancel"))
        {
            _pendingDeleteWorkflow = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void DrawRenameVariablePopup()
    {
        if (_openRenameVarPopup)
        {
            _openRenameVarPopup = false;
            ImGui.OpenPopup(RenameVarPopupId);
        }

        if (!ImGui.BeginPopup(RenameVarPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, $"Rename Variable '{_renamingVarKey}'");
        ImGui.SetNextItemWidth(220f);
        var enter = ImGui.InputText("###renVarInput", ref _renameVarBuffer, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        if (enter || UiTheme.DrawAccentButton("Rename###renVarApply"))
        {
            if (_renamingVarKey is not null && _editingWorkflow is not null)
            {
                var (next, renamed) = WorkflowGraphEditor.RenameVariable(_editingWorkflow, _renamingVarKey, _renameVarBuffer);
                if (renamed)
                {
                    SetEditingWorkflow(next);
                    SetFeedback($"Renamed variable to '{_renameVarBuffer.Trim()}'.", isError: false);
                }
                else
                {
                    SetFeedback("Invalid or duplicate variable name.", isError: true);
                }
            }
            _renamingVarKey = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel###renVarCancel"))
        {
            _renamingVarKey = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void SaveEditingWorkflowAsync()
    {
        if (_editingWorkflow is null) return;
        var draft = WorkflowGraphEditor.Clone(_editingWorkflow);
        var origId = _editingOriginalId;
        var savingVersion = _editingVersion;

        RunBackgroundIo(() =>
        {
            if (!string.IsNullOrEmpty(origId) && !string.Equals(origId, draft.Id, StringComparison.Ordinal))
                _repository.SaveAndRename(origId, draft);
            else
                _repository.Save(draft);

            return $"Saved workflow '{draft.Name}' ({draft.Id}).";
        }, onSuccessUi: () =>
        {
            if (_editingWorkflow is not null && string.Equals(_editingWorkflow.Id, draft.Id, StringComparison.Ordinal))
            {
                _editingOriginalId = draft.Id;
                _editingSavedVersion = savingVersion;
                if (_editingVersion == savingVersion)
                {
                    _editingOriginalJson = WorkflowJson.Serialize(_editingWorkflow);
                    _overviewJsonBuffer = _editingOriginalJson;
                    _overviewJsonDirty = false;
                }
            }
        });
    }

    private void OpenExportJsonFileDialog(WorkflowGraph wf)
    {
        var snapshot = WorkflowGraphEditor.Clone(wf);
        _fileDialog.SaveFileDialog(
            "Export AetherFlow Workflow",
            ".json",
            snapshot.Id,
            ".json",
            (ok, path) =>
            {
                if (Volatile.Read(ref _disposed) != 0 || !ok || string.IsNullOrWhiteSpace(path))
                    return;

                RunBackgroundIo(() =>
                {
                    var res = WorkflowGraphEditor.ExportToJson(snapshot);
                    if (!res.Success || res.Json is null)
                        throw new InvalidOperationException(res.Error ?? "Export failed.");
                    File.WriteAllText(path, res.Json);
                    return $"Exported '{snapshot.Name}' to {path}.";
                });
            });
    }

    private void OpenImportJsonFileDialog()
    {
        _fileDialog.OpenFileDialog(
            "Import AetherFlow Workflow",
            ".json",
            (ok, path) =>
            {
                if (Volatile.Read(ref _disposed) != 0 || !ok || string.IsNullOrWhiteSpace(path))
                    return;

                WorkflowGraph? imported = null;
                RunBackgroundIo(() =>
                {
                    var raw = File.ReadAllText(path);
                    imported = _repository.ImportJson(raw, overwrite: false);
                    return $"Imported workflow '{imported.Name}' ({imported.Id}) from file.";
                }, onSuccessUi: () =>
                {
                    if (imported is not null)
                        OpenWorkflowInEditor(imported);
                });
            });
    }

    private void CaptureTargetNpcIntoNodeAsync(string nodeId, string paramKey)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var info = await _gateway.CaptureTargetNpcAsync(CancellationToken.None).ConfigureAwait(false);
                PostUi(() =>
                {
                    if (info is null || info.DataId == 0)
                    {
                        SetFeedback("No target NPC selected in FFXIV.", isError: true);
                        return;
                    }
                    if (_editingWorkflow is not null)
                    {
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                            _editingWorkflow, nodeId, paramKey, WorkflowValue.FromInt(info.DataId)));
                        SetFeedback($"Captured target NPC: {info.Name} (DataId={info.DataId}).", isError: false);
                    }
                });
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback($"NPC capture failed: {ex.Message}", isError: true));
            }
        });
    }

    private void CaptureOpenAddonsIntoNodeAsync(string nodeId, string paramKey)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var addons = await _gateway.CaptureOpenAddonsAsync(CancellationToken.None).ConfigureAwait(false);
                PostUi(() =>
                {
                    if (addons.Count == 0)
                    {
                        SetFeedback("No tracked UI addons open in FFXIV.", isError: true);
                        return;
                    }
                    if (_editingWorkflow is not null)
                    {
                        var joined = string.Join(",", addons);
                        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                            _editingWorkflow, nodeId, paramKey, WorkflowValue.FromString(joined)));
                        SetFeedback($"Captured open addons: {joined}.", isError: false);
                    }
                });
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback($"Addon capture failed: {ex.Message}", isError: true));
            }
        });
    }

    private void TestSelectedNodeAsync(WorkflowGraph draft, string nodeId)
    {
        var snapshot = WorkflowGraphEditor.Clone(draft);
        _ = Task.Run(async () =>
        {
            try
            {
                var pin = await _runner.TestSingleNodeAsync(snapshot, nodeId).ConfigureAwait(false);
                PostUi(() =>
                {
                    _editorTestPins[nodeId] = pin;
                    var msg = pin.Status == "faulted"
                        ? $"Test Node faulted ({pin.ErrorCode}): {pin.ErrorMessage}"
                        : $"Test Node completed in {pin.ElapsedMs:0.#}ms.";
                    SetFeedback(msg, isError: pin.Status == "faulted");
                });
            }
            catch (Exception ex)
            {
                PostUi(() => SetFeedback($"Test Node failed: {ex.Message}", isError: true));
            }
        });
    }
}
