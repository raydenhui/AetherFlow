using AetherFlow.Core.Expressions;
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
    private const string AddNextNodePopupId = "###afAddNextNodePopup";
    private const string ExprHelperPopupId = "###afExprHelperPopup";
    private const string RenameVarPopupId = "###afRenameVarPopup";
    private const string UnsavedChangesPopupId = "###afUnsavedChangesPopup";
    private const int MaxUndoHistory = 50;
    private static readonly string[] ExprHelperGroupFilters =
        ["All", "Variables", "Character", "World", "Target", "Inventory", "Leves", "UI", "Crafting", "Utilities", "Extensions"];
    private static readonly string[] EdgeStyleOverrideOptions = ["auto", "bezier", "step", "straight"];
    private static readonly string[] VariableTypeOptions = ["string", "int", "float", "bool", "json"];
    private static readonly string[] VariableDirectionOptions = ["local", "input", "output", "inout"];

    private enum EditorNavKind
    {
        CloseEditor,
        OpenWorkflow
    }

    private sealed record PendingEditorNavigation(
        EditorNavKind Kind,
        WorkflowGraph? TargetWorkflow,
        bool SwitchToWorkflowsSection,
        bool PreferTargetSnapshot = false);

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
    private bool _openAddNextNodePopup;
    private bool _openExprHelperPopup;
    private bool _openRenameVarPopup;
    private bool _openUnsavedChangesPopup;
    private PendingEditorNavigation? _pendingEditorNav;

    // Structured Workflow Editor state
    private WorkflowGraph? _editingWorkflow;
    private string? _editingOriginalId;
    private string _editingOriginalJson = string.Empty;
    private long _editingVersion;
    private long _editingSavedVersion;
    private long _nextEditVersion = 1;
    private long _editorSessionId;
    private long _nextSaveSequence;
    private long _lastAppliedSaveSequence;
    private bool _editingOriginalReplacedOnDisk;
    private long _editingOriginalReplacedAfterSaveSeq;
    private long _flowCacheEpoch;
    private string? _editingSelectedNodeId;
    private EditorSubTab _editorSubTab = EditorSubTab.Nodes;
    private bool _nodeListFlowMode = true;
    private string _nodeSearchFilter = string.Empty;
    private string _ghostConfigJsonBuffer = string.Empty;
    private string? _ghostConfigLoadedNodeId;
    private string? _ghostConfigError;
    private readonly Dictionary<string, NodePinSnapshot> _editorTestPins = new(StringComparer.Ordinal);
    private NodePinSnapshot? _cachedPinRef;
    private IReadOnlyDictionary<string, WorkflowValue>? _cachedPinOutputsRef;
    private string _cachedPinOutputsJson = string.Empty;

    // Bounded 50-step Undo/Redo history for the structured editor
    private readonly List<(WorkflowGraph Graph, long Version)> _undoStack = [];
    private readonly List<(WorkflowGraph Graph, long Version)> _redoStack = [];

    // Version-keyed Flow sort, health & validation cache (zero per-frame allocations in Draw)
    private long _cachedFlowEpoch = -1;
    private long _cachedFlowRegistryVersion = -1;
    private IReadOnlyList<WorkflowGraph>? _cachedFlowWorkflowsRef;
    private WorkflowHealthSummary? _cachedEditorHealth;
    private IReadOnlyList<FlowOrderedNode> _cachedFlowOrder = [];
    private readonly Dictionary<string, string> _cachedNodeDisplayTitles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _cachedOutEdgeCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Errors, int Warnings, string Tooltip)> _cachedNodeValidation = new(StringComparer.Ordinal);
    private int _cachedUnreachableCount;

    // Reference + registry-version keyed workflow list health & filter caches (zero per-frame re-validation in Draw)
    private IReadOnlyList<WorkflowGraph>? _cachedWfHealthSource;
    private long _cachedWfHealthRegistryVersion = -1;
    private readonly Dictionary<string, WorkflowHealthSummary> _cachedWfHealthById = new(StringComparer.Ordinal);

    private IReadOnlyList<WorkflowGraph>? _cachedWfFilterSource;
    private long _cachedWfFilterRegistryVersion = -1;
    private string _cachedWfFilterQuery = string.Empty;
    private WorkflowHealthStatus? _cachedWfFilterStatus;
    private IReadOnlyList<WorkflowGraph> _cachedFilteredWorkflows = [];

    // Reference-keyed dependency index cache (zero per-frame allocations and zero disk I/O in Draw)
    private IReadOnlyList<WorkflowGraph>? _cachedDepIndexSource;
    private WorkflowDependencyIndex _cachedDepIndex = WorkflowDependencyIndex.Build([]);
    private string _wfPickerSearch = string.Empty;
    private bool _updateCallerRefsOnRename = true;

    // 1-click "+ Add Next / + Branch" popup state
    private string? _addNextSourceNodeId;
    private string? _addNextSourcePortId;
    private string _addNextSearchFilter = string.Empty;

    // Inline Expression Helper popup state (powered by ExpressionCatalog)
    private string? _exprHelperNodeId;
    private string? _exprHelperParamKey;
    private ParameterFieldType _exprHelperFieldType = ParameterFieldType.Expression;
    private bool _exprHelperTargetCompletion;
    private string _exprHelperSearch = string.Empty;
    private string _exprHelperGroup = "All";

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

    private bool CanUndoEditor => _undoStack.Count > 0;
    private bool CanRedoEditor => _redoStack.Count > 0;

    private void SetEditingWorkflow(WorkflowGraph next, bool recordUndo = true)
    {
        if (!ReferenceEquals(next, _editingWorkflow))
        {
            if (recordUndo && _editingWorkflow is not null)
            {
                if (_undoStack.Count >= MaxUndoHistory)
                    _undoStack.RemoveAt(0);
                _undoStack.Add((_editingWorkflow, _editingVersion));
                _redoStack.Clear();
            }

            _editingWorkflow = next;
            _editingVersion = _nextEditVersion++;
            _flowCacheEpoch++;
            WatchWorkflowAsync(next);
        }
    }

    private void UndoEditingWorkflow()
    {
        if (_editingWorkflow is null || _undoStack.Count == 0)
            return;

        if (_redoStack.Count >= MaxUndoHistory)
            _redoStack.RemoveAt(0);
        _redoStack.Add((_editingWorkflow, _editingVersion));

        var prev = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _editingWorkflow = prev.Graph;
        _editingVersion = prev.Version;
        _flowCacheEpoch++;
        _ghostConfigLoadedNodeId = null;
        _ghostConfigError = null;
        EnsureValidSelectedNode();
        WatchWorkflowAsync(_editingWorkflow);
        SetFeedback("Undid last workflow edit.", isError: false);
    }

    private void RedoEditingWorkflow()
    {
        if (_editingWorkflow is null || _redoStack.Count == 0)
            return;

        if (_undoStack.Count >= MaxUndoHistory)
            _undoStack.RemoveAt(0);
        _undoStack.Add((_editingWorkflow, _editingVersion));

        var next = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        _editingWorkflow = next.Graph;
        _editingVersion = next.Version;
        _flowCacheEpoch++;
        _ghostConfigLoadedNodeId = null;
        _ghostConfigError = null;
        EnsureValidSelectedNode();
        WatchWorkflowAsync(_editingWorkflow);
        SetFeedback("Redid workflow edit.", isError: false);
    }

    private void EnsureValidSelectedNode()
    {
        if (_editingWorkflow is null)
        {
            _editingSelectedNodeId = null;
            return;
        }

        if (_editingSelectedNodeId is not null &&
            _editingWorkflow.Nodes.Any(n => string.Equals(n.Id, _editingSelectedNodeId, StringComparison.Ordinal)))
        {
            return;
        }

        _editingSelectedNodeId = _editingWorkflow.Nodes.FirstOrDefault()?.Id;
    }

    private void ClearPinOutputCache()
    {
        _cachedPinRef = null;
        _cachedPinOutputsRef = null;
        _cachedPinOutputsJson = string.Empty;
    }

    private void ClearEditorDerivedCaches()
    {
        _cachedFlowEpoch = -1;
        _cachedFlowRegistryVersion = -1;
        _cachedFlowWorkflowsRef = null;
        _cachedEditorHealth = null;
        _cachedFlowOrder = [];
        _cachedNodeDisplayTitles.Clear();
        _cachedOutEdgeCounts.Clear();
        _cachedNodeValidation.Clear();
        _cachedUnreachableCount = 0;
        ClearPinOutputCache();
    }

    private Dictionary<string, WorkflowHealthSummary> GetCachedWorkflowHealthMap(
        IReadOnlyList<WorkflowGraph> workflows,
        long registryVersion)
    {
        if (ReferenceEquals(_cachedWfHealthSource, workflows) &&
            _cachedWfHealthRegistryVersion == registryVersion)
        {
            return _cachedWfHealthById;
        }

        _cachedWfHealthById.Clear();
        var resolver = new SnapshotWorkflowResolver(workflows);
        for (var i = 0; i < workflows.Count; i++)
        {
            var wf = workflows[i];
            _cachedWfHealthById[wf.Id] = WorkflowGraphEditor.EvaluateHealth(wf, _registry, resolver);
        }

        _cachedWfHealthSource = workflows;
        _cachedWfHealthRegistryVersion = registryVersion;
        return _cachedWfHealthById;
    }

    private IReadOnlyList<WorkflowGraph> GetCachedFilteredWorkflows(
        IReadOnlyList<WorkflowGraph> workflows,
        long registryVersion,
        Dictionary<string, WorkflowHealthSummary> healthById,
        string searchQuery,
        WorkflowHealthStatus? statusFilter)
    {
        var trimmedQuery = (searchQuery ?? string.Empty).Trim();
        if (ReferenceEquals(_cachedWfFilterSource, workflows) &&
            _cachedWfFilterRegistryVersion == registryVersion &&
            _cachedWfFilterStatus == statusFilter &&
            string.Equals(_cachedWfFilterQuery, trimmedQuery, StringComparison.Ordinal))
        {
            return _cachedFilteredWorkflows;
        }

        _cachedFilteredWorkflows = WorkflowGraphEditor.FilterWorkflows(workflows, healthById, trimmedQuery, statusFilter);
        _cachedWfFilterSource = workflows;
        _cachedWfFilterRegistryVersion = registryVersion;
        _cachedWfFilterQuery = trimmedQuery;
        _cachedWfFilterStatus = statusFilter;
        return _cachedFilteredWorkflows;
    }

    private WorkflowHealthSummary GetCachedEditorHealth(WorkflowGraph wf)
    {
        _ = GetCachedFlowOrder(wf);
        return _cachedEditorHealth!;
    }

    private IReadOnlyList<FlowOrderedNode> GetCachedFlowOrder(WorkflowGraph wf)
    {
        var workflows = Volatile.Read(ref _cachedWorkflows);
        var registryVersion = Interlocked.Read(ref _registryVersion);
        if (_cachedFlowEpoch == _flowCacheEpoch &&
            ReferenceEquals(_cachedFlowWorkflowsRef, workflows) &&
            _cachedFlowRegistryVersion == registryVersion &&
            _cachedEditorHealth is not null)
        {
            return _cachedFlowOrder;
        }

        var sorted = WorkflowFlowSorter.Sort(wf, _registry);
        _cachedFlowOrder = sorted;
        _cachedNodeDisplayTitles.Clear();
        _cachedOutEdgeCounts.Clear();
        _cachedUnreachableCount = 0;

        for (var i = 0; i < sorted.Count; i++)
        {
            var row = sorted[i];
            if (row.IsUnreachable)
                _cachedUnreachableCount++;

            var node = row.Node;
            var fallback = _registry.TryGet(node.Type, out var handler)
                ? handler.Definition.DisplayName
                : node.Type;
            _cachedNodeDisplayTitles[node.Id] = string.IsNullOrWhiteSpace(node.Label) ? fallback : node.Label;
        }

        for (var i = 0; i < wf.Edges.Count; i++)
        {
            var fromId = wf.Edges[i].FromNode;
            _cachedOutEdgeCounts[fromId] = _cachedOutEdgeCounts.TryGetValue(fromId, out var c) ? c + 1 : 1;
        }

        _cachedNodeValidation.Clear();
        var resolver = new SnapshotWorkflowResolver(workflows);
        var health = WorkflowGraphEditor.EvaluateHealth(wf, _registry, resolver);
        _cachedEditorHealth = health;
        var issues = health.RunIssues;
        if (issues.Count > 0)
        {
            var errorsByNode = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var warnsByNode = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var affectedIds = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < issues.Count; i++)
            {
                var iss = issues[i];
                if (string.IsNullOrWhiteSpace(iss.NodeId))
                    continue;

                affectedIds.Add(iss.NodeId);
                var map = iss.Severity == ValidationSeverity.Error ? errorsByNode : warnsByNode;
                if (!map.TryGetValue(iss.NodeId, out var list))
                {
                    list = [];
                    map[iss.NodeId] = list;
                }
                list.Add($"[{(iss.Severity == ValidationSeverity.Error ? "ERROR" : "WARN")}] {iss.Message}");
            }

            foreach (var nodeId in affectedIds)
            {
                errorsByNode.TryGetValue(nodeId, out var errs);
                warnsByNode.TryGetValue(nodeId, out var warns);
                var lines = new List<string>((errs?.Count ?? 0) + (warns?.Count ?? 0));
                if (errs is not null) lines.AddRange(errs);
                if (warns is not null) lines.AddRange(warns);
                _cachedNodeValidation[nodeId] = (errs?.Count ?? 0, warns?.Count ?? 0, string.Join('\n', lines));
            }
        }

        _cachedFlowWorkflowsRef = workflows;
        _cachedFlowRegistryVersion = registryVersion;
        _cachedFlowEpoch = _flowCacheEpoch;
        return sorted;
    }

    private void OpenWorkflowInEditor(WorkflowGraph wf)
    {
        var cloned = WorkflowGraphEditor.Clone(wf);
        _editorSessionId++;
        _editingOriginalReplacedOnDisk = false;
        _editingOriginalReplacedAfterSaveSeq = 0;
        _editingWorkflow = cloned;
        _editingOriginalId = cloned.Id;
        _editingOriginalJson = WorkflowJson.Serialize(cloned);
        _editingVersion = 0;
        _editingSavedVersion = 0;
        _flowCacheEpoch++;
        ClearEditorDerivedCaches();
        _undoStack.Clear();
        _redoStack.Clear();
        _editingSelectedNodeId = cloned.Nodes.FirstOrDefault()?.Id;
        _editorSubTab = EditorSubTab.Nodes;
        _ghostConfigLoadedNodeId = null;
        _ghostConfigError = null;
        _editorTestPins.Clear();
        _overviewJsonBuffer = _editingOriginalJson;
        _overviewJsonDirty = false;
        WatchWorkflowAsync(cloned);
    }

    private void CloseEditingWorkflow()
    {
        _editorSessionId++;
        _editingOriginalReplacedOnDisk = false;
        _editingOriginalReplacedAfterSaveSeq = 0;
        _editingWorkflow = null;
        _editingOriginalId = null;
        _editingOriginalJson = string.Empty;
        _editingVersion = 0;
        _editingSavedVersion = 0;
        _editingSelectedNodeId = null;
        _ghostConfigLoadedNodeId = null;
        _ghostConfigError = null;
        _editorTestPins.Clear();
        _overviewJsonBuffer = string.Empty;
        _overviewJsonDirty = false;
        _undoStack.Clear();
        _redoStack.Clear();
        ClearEditorDerivedCaches();
    }

    private bool RequestCloseEditor()
    {
        if (IsEditorDirty)
        {
            _pendingEditorNav = new PendingEditorNavigation(EditorNavKind.CloseEditor, null, SwitchToWorkflowsSection: false);
            _openUnsavedChangesPopup = true;
            return false;
        }

        CloseEditingWorkflow();
        return true;
    }

    private void RequestOpenWorkflowInEditor(
        WorkflowGraph target,
        bool switchToWorkflowsSection,
        bool allowSameWorkflowReplace = false)
    {
        // Same-workflow lossless guard: if the requested workflow is already open (by its saved ID), preserve live edits & undo stack
        // unless the caller explicitly requests replacing it (for example, overwrite import).
        if (!allowSameWorkflowReplace &&
            _editingWorkflow is not null &&
            string.Equals(_editingOriginalId, target.Id, StringComparison.Ordinal))
        {
            if (switchToWorkflowsSection)
                _selectedSection = NavSection.Workflows;
            return;
        }

        if (IsEditorDirty)
        {
            if (allowSameWorkflowReplace &&
                !string.IsNullOrEmpty(_editingOriginalId) &&
                string.Equals(target.Id, _editingOriginalId, StringComparison.OrdinalIgnoreCase))
            {
                _editingOriginalReplacedOnDisk = true;
                _editingOriginalReplacedAfterSaveSeq = _nextSaveSequence;
            }

            _pendingEditorNav = new PendingEditorNavigation(
                EditorNavKind.OpenWorkflow,
                target,
                switchToWorkflowsSection,
                PreferTargetSnapshot: allowSameWorkflowReplace);
            _openUnsavedChangesPopup = true;
            return;
        }

        OpenWorkflowInEditor(target);
        if (switchToWorkflowsSection)
            _selectedSection = NavSection.Workflows;
    }

    private void ExecuteEditorNavigation(PendingEditorNavigation nav)
    {
        if (nav.Kind == EditorNavKind.CloseEditor)
        {
            CloseEditingWorkflow();
            return;
        }

        if (nav.TargetWorkflow is null)
            return;

        var resolvedTarget = nav.PreferTargetSnapshot
            ? nav.TargetWorkflow
            : Volatile.Read(ref _cachedWorkflows)
                  .FirstOrDefault(w => string.Equals(w.Id, nav.TargetWorkflow.Id, StringComparison.Ordinal))
              ?? nav.TargetWorkflow;
        OpenWorkflowInEditor(resolvedTarget);
        if (nav.SwitchToWorkflowsSection)
            _selectedSection = NavSection.Workflows;
    }

    private void OnEditorObservedRepositoryChange(WorkflowRepositoryChangedEventArgs args)
    {
        if (_editingWorkflow is null || _editingOriginalId is null)
            return;

        if (args.Kind == WorkflowRepositoryChangeKind.Deleted &&
            string.Equals(args.WorkflowId, _editingOriginalId, StringComparison.Ordinal))
        {
            CloseEditingWorkflow();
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
        DrawTemplatesPopup();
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

        UiTheme.DrawCard(IconFont, "wfListToolbarCard", "Workflows Workspace", () =>
        {
            if (UiTheme.DrawAccentButton($"{T("wf.newPlus")}###wfBtnNew"))
            {
                _newWfName = "My Automation Loop";
                _newWfId = WorkflowGraphEditor.SlugifyId(_newWfName, workflows.Select(static w => w.Id));
                _newWfDesc = string.Empty;
                _newWfIdTouched = false;
                _openNewWorkflowPopup = true;
            }

            ImGui.SameLine();
            if (ImGui.Button($"{T("tpl.button")}###wfBtnTpl"))
                _openTemplatesPopup = true;

            ImGui.SameLine();
            if (ImGui.Button("Import .json File###wfBtnImpFile"))
                OpenImportJsonFileDialog();

            ImGui.SameLine();
            if (ImGui.Button("Import Share Code / JSON###wfBtnImpClip"))
            {
                _importJsonBuffer = ImGui.GetClipboardText() ?? string.Empty;
                _importOverwrite = false;
                _importPreflight = null;
                _importPreflightError = null;
                _importTargetId = string.Empty;
                _openImportClipboardPopup = true;
            }

            ImGui.SameLine();
            if (ImGui.Button("Refresh###wfBtnRef"))
                RequestWorkflowRefresh();

            ImGui.Spacing();
            ImGui.SetNextItemWidth(UiTheme.Scale(260f));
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

        var registryVersion = Interlocked.Read(ref _registryVersion);
        var healthById = GetCachedWorkflowHealthMap(workflows, registryVersion);
        var filtered = GetCachedFilteredWorkflows(workflows, registryVersion, healthById, _wfSearchQuery, _wfHealthFilter);

        UiTheme.DrawCard(IconFont, "wfListTableCard", $"Saved Workflows ({filtered.Count} / {workflows.Count})", () =>
        {
            if (filtered.Count == 0)
            {
                ImGui.TextDisabled("No workflows match the current filter. Create or import a workflow above.");
                return;
            }

            if (!ImGui.BeginTable("###wfTable", 4,
                    ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                    new Vector2(0f, Math.Max(UiTheme.Scale(260f), ImGui.GetContentRegionAvail().Y - UiTheme.Scale(6f)))))
            {
                return;
            }

            ImGui.TableSetupColumn("Workflow", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Health", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(108f));
            ImGui.TableSetupColumn("Structure", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(132f));
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(282f));
            ImGui.TableHeadersRow();

            foreach (var wf in filtered)
            {
                if (!healthById.TryGetValue(wf.Id, out var health))
                    continue;
                ImGui.TableNextRow();
                ImGui.PushID(wf.Id);

                ImGui.TableNextColumn();
                UiTheme.DrawStatusDot(HealthColor(health.Status));
                ImGui.SameLine(0f, UiTheme.Scale(4f));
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
                    _settingsBridge.SetSelectedWorkflowId(wf.Id);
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
                if (ImGui.Button($"{T("share.shareButton")}###rowShare"))
                    CopyWorkflowShareCodeAsync(wf.Id, _sanitizeForSharing);
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip(T("share.copyShareCode"));

                ImGui.SameLine();
                if (ImGui.Button("Export###rowExp"))
                    OpenExportJsonFileDialog(wf, _sanitizeForSharing);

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
        var health = GetCachedEditorHealth(wf);
        var dirty = IsEditorDirty;

        // Keyboard Undo/Redo shortcuts when not actively typing in a text input
        var io = ImGui.GetIO();
        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) &&
            !io.WantTextInput &&
            io.KeyCtrl &&
            !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId))
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Z, false))
            {
                if (io.KeyShift) RedoEditingWorkflow();
                else UndoEditingWorkflow();
                wf = _editingWorkflow!;
                dirty = IsEditorDirty;
                health = GetCachedEditorHealth(wf);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.Y, false))
            {
                RedoEditingWorkflow();
                wf = _editingWorkflow!;
                dirty = IsEditorDirty;
                health = GetCachedEditorHealth(wf);
            }
        }

        // Top action bar
        if (ImGui.Button("← Back to Workflows###edBack"))
        {
            if (RequestCloseEditor())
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
        ImGui.BeginDisabled(!CanUndoEditor);
        if (ImGui.Button("Undo###edUndo"))
            UndoEditingWorkflow();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            UiTheme.DrawWrappedTooltip($"Undo last edit (Ctrl+Z) — {_undoStack.Count}/{MaxUndoHistory} step(s)");

        ImGui.SameLine();
        ImGui.BeginDisabled(!CanRedoEditor);
        if (ImGui.Button("Redo###edRedo"))
            RedoEditingWorkflow();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            UiTheme.DrawWrappedTooltip($"Redo edit (Ctrl+Y / Ctrl+Shift+Z) — {_redoStack.Count} step(s)");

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
            OpenExportJsonFileDialog(wf, _sanitizeForSharing);

        ImGui.SameLine();
        if (ImGui.Button("Copy JSON###edCopyJson"))
        {
            var exportWf = _sanitizeForSharing ? WorkflowShareCodec.SanitizeForSharing(wf, true) : wf;
            ImGui.SetClipboardText(WorkflowJson.Serialize(exportWf));
            SetFeedback($"Copied JSON for '{wf.Name}' to clipboard.", isError: false);
        }

        ImGui.SameLine();
        if (ImGui.Button($"{T("share.copyShareCode")}###edCopyShare"))
        {
            try
            {
                var code = WorkflowShareCodec.Encode(wf, _sanitizeForSharing);
                ImGui.SetClipboardText(code);
                SetFeedback($"Copied AF1 Share Code for '{wf.Name}' ({code.Length} chars).", isError: false);
            }
            catch (Exception ex)
            {
                SetFeedback($"Share code export failed: {ex.Message}", isError: true);
            }
        }

        ImGui.SameLine();
        if (ImGui.Button($"{T("share.copyBundleCode")}###edCopyBundle"))
        {
            try
            {
                var resolver = new SnapshotWorkflowResolver(Volatile.Read(ref _cachedWorkflows));
                var code = WorkflowShareCodec.EncodeBundle(wf, resolver, _sanitizeForSharing);
                ImGui.SetClipboardText(code);
                SetFeedback($"Copied AF1B Bundle for '{wf.Name}' ({code.Length} chars).", isError: false);
            }
            catch (Exception ex)
            {
                SetFeedback($"Bundle export failed: {ex.Message}", isError: true);
            }
        }

        ImGui.SameLine();
        var editorCtrlHeld = io.KeyCtrl;
        ImGui.BeginDisabled(!editorCtrlHeld);
        if (UiTheme.DrawDangerButton("Delete###edDel"))
        {
            _pendingDeleteWorkflow = wf;
            _openDeleteWorkflowPopup = true;
        }
        ImGui.EndDisabled();
        if (!editorCtrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            UiTheme.DrawWrappedTooltip("Hold Ctrl to enable Delete.");

        wf = _editingWorkflow!;
        health = GetCachedEditorHealth(wf);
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

        wf = _editingWorkflow!;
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
                DrawEditorOverviewTab(wf, GetCachedEditorHealth(wf));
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
    // Editor Sub-Tab 1: Nodes List (Flow / List) + Click-to-Modify Node Inspector
    // -------------------------------------------------------------------------

    private void DrawEditorNodesSplit(WorkflowGraph wf)
    {
        DrawAddNodePopup();
        DrawAddNextNodePopup();
        DrawExprHelperPopup();
        DrawLivePickerPopups();

        var flowOrder = GetCachedFlowOrder(wf);
        var avail = ImGui.GetContentRegionAvail();
        var listWidth = Math.Clamp(avail.X * 0.38f, UiTheme.Scale(250f), UiTheme.Scale(370f));

        // Left Pane: Execution-Flow or Raw-Array Node List
        if (ImGui.BeginChild("###edNodeListPane", new Vector2(listWidth, 0f), true))
        {
            var toggleWidth = UiTheme.Scale(104f);
            var addWidth = Math.Max(UiTheme.Scale(90f), ImGui.GetContentRegionAvail().X - toggleWidth - UiTheme.Scale(8f));
            var modeBtnSize = new Vector2(UiTheme.Scale(50f), 0f);
            if (UiTheme.DrawAccentButton("+ Add Node###edAddNodeBtn", new Vector2(addWidth, 0f)))
                _openAddNodePopup = true;

            ImGui.SameLine();
            if (_nodeListFlowMode
                    ? UiTheme.DrawAccentButton("Flow###modeFlow", modeBtnSize)
                    : ImGui.Button("Flow###modeFlow", modeBtnSize))
            {
                _nodeListFlowMode = true;
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip("Order nodes by branch-aware execution flow starting from core.start.");

            ImGui.SameLine(0f, UiTheme.Scale(4f));
            if (!_nodeListFlowMode
                    ? UiTheme.DrawAccentButton("List###modeList", modeBtnSize)
                    : ImGui.Button("List###modeList", modeBtnSize))
            {
                _nodeListFlowMode = false;
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip("Show raw workflow JSON array order (enables Up/Down reordering).");

            ImGui.Spacing();
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("###nodeSearch", "Filter nodes...", ref _nodeSearchFilter, 64);
            ImGui.Spacing();

            var activeRunSnap = _runner.LatestSnapshot;
            var bps = activeRunSnap.Breakpoints;
            var searchTrimmed = _nodeSearchFilter.Trim();

            if (ImGui.BeginChild("###nodeListScroll", new Vector2(0f, Math.Max(UiTheme.Scale(140f), ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - UiTheme.Scale(8f))), false))
            {
                if (_nodeListFlowMode)
                {
                    DrawFlowOrderedNodeList(wf.Id, flowOrder, searchTrimmed, activeRunSnap, bps);
                }
                else
                {
                    DrawRawArrayNodeList(wf, searchTrimmed, activeRunSnap, bps);
                }
            }
            ImGui.EndChild();

            // Node list footer controls (Up / Down / Duplicate / Delete)
            var selNode = wf.Nodes.FirstOrDefault(n => string.Equals(n.Id, _editingSelectedNodeId, StringComparison.Ordinal));
            var isStart = selNode is not null && string.Equals(selNode.Type, "core.start", StringComparison.Ordinal);

            ImGui.Separator();
            var disableReorder = selNode is null || _nodeListFlowMode;
            ImGui.BeginDisabled(disableReorder);
            if (ImGui.Button("Up###nUp") && selNode is not null)
                SetEditingWorkflow(WorkflowGraphEditor.MoveNodeOrder(_editingWorkflow!, selNode.Id, -1));
            if (_nodeListFlowMode && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                UiTheme.DrawWrappedTooltip("Switch to List order to reorder JSON array");

            ImGui.SameLine();
            if (ImGui.Button("Down###nDown") && selNode is not null)
                SetEditingWorkflow(WorkflowGraphEditor.MoveNodeOrder(_editingWorkflow!, selNode.Id, +1));
            if (_nodeListFlowMode && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                UiTheme.DrawWrappedTooltip("Switch to List order to reorder JSON array");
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

    private static bool HasScopedBreakpoint(IReadOnlyList<string> bps, string workflowId, string nodeId, bool isRootWorkflow)
    {
        var scoped = $"{workflowId}:{nodeId}";
        for (var i = 0; i < bps.Count; i++)
        {
            if (string.Equals(bps[i], scoped, StringComparison.Ordinal))
                return true;
            if (isRootWorkflow && string.Equals(bps[i], nodeId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void DrawFlowOrderedNodeList(
        string workflowId,
        IReadOnlyList<FlowOrderedNode> flowOrder,
        string searchQuery,
        RunSnapshot activeRunSnap,
        IReadOnlyList<string> bps)
    {
        var indentStep = UiTheme.Scale(12f);
        var drawList = ImGui.GetWindowDrawList();
        var guideColor = ImGui.GetColorU32(UiTheme.TreeGuideLineColor);
        var drewUnreachableDivider = false;
        var activeWfId = activeRunSnap.ActiveFrame?.WorkflowId ?? activeRunSnap.WorkflowId;
        var isRootWf = string.Equals(activeRunSnap.WorkflowId, workflowId, StringComparison.Ordinal);

        for (var i = 0; i < flowOrder.Count; i++)
        {
            var row = flowOrder[i];
            var node = row.Node;
            if (!MatchesNodeFilter(node, searchQuery))
                continue;

            if (row.IsUnreachable && !drewUnreachableDivider)
            {
                drewUnreachableDivider = true;
                ImGui.Spacing();
                ImGui.TextColored(UiTheme.UnreachableMutedColor, $"── Unreachable ({_cachedUnreachableCount}) ──");
                ImGui.Spacing();
            }

            var hasSchema = _registry.TryGet(node.Type, out var handler);
            var def = hasSchema ? handler!.Definition : null;
            var isSelected = string.Equals(_editingSelectedNodeId, node.Id, StringComparison.Ordinal);
            var accent = row.IsUnreachable
                ? UiTheme.UnreachableMutedColor
                : UiTheme.ParseHexColor(def?.AccentColor, UiTheme.WarningColor);
            var outCount = _cachedOutEdgeCounts.TryGetValue(node.Id, out var c) ? c : 0;
            var hasBp = HasScopedBreakpoint(bps, workflowId, node.Id, isRootWf);
            var isActiveNode = string.Equals(activeWfId, workflowId, StringComparison.Ordinal) &&
                               string.Equals(activeRunSnap.ActiveNodeId, node.Id, StringComparison.Ordinal) &&
                               activeRunSnap.Status is RunStatus.Running or RunStatus.Paused;

            var visualDepth = Math.Min(row.IndentDepth, WorkflowFlowSorter.MaxVisualIndent);
            var rowStart = ImGui.GetCursorScreenPos();

            ImGui.PushID(node.Id);
            if (visualDepth > 0)
                ImGui.Indent(visualDepth * indentStep);

            if (isSelected)
                ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.SidebarNavActiveBg);

            UiTheme.DrawStatusDot(isActiveNode ? UiTheme.ActiveGreenColor : accent, 4f);
            ImGui.SameLine(0f, UiTheme.Scale(4f));

            if (TryGetBranchBadge(row.IncomingPort, out var badgeText, out var badgeColor))
            {
                ImGui.TextColored(badgeColor, badgeText);
                ImGui.SameLine(0f, UiTheme.Scale(4f));
            }

            if (row.IsUnreachable)
            {
                ImGui.TextColored(UiTheme.WarningColor, "[UNREACHABLE]");
                ImGui.SameLine(0f, UiTheme.Scale(4f));
            }

            if (node.Disabled)
            {
                ImGui.TextColored(UiTheme.MutedTextColor, "[MUTED]");
                ImGui.SameLine(0f, UiTheme.Scale(4f));
            }

            DrawInlineNodeValidationPill(node.Id);

            var displayTitle = _cachedNodeDisplayTitles.TryGetValue(node.Id, out var cachedTitle)
                ? cachedTitle
                : (string.IsNullOrWhiteSpace(node.Label) ? (def?.DisplayName ?? node.Type) : node.Label);
            var bpTag = hasBp ? " [BP]" : string.Empty;
            var dimRow = row.IsUnreachable || node.Disabled;

            if (dimRow)
                ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.UnreachableMutedColor);

            if (ImGui.Selectable($"{row.FlowIndex}. {displayTitle}{bpTag}###nodeRow", isSelected))
            {
                _editingSelectedNodeId = node.Id;
                _ghostConfigLoadedNodeId = null;
                _ghostConfigError = null;
            }

            if (dimRow)
                ImGui.PopStyleColor();
            if (isSelected)
                ImGui.PopStyleColor();

            ImGui.Indent(UiTheme.Scale(14f));
            ImGui.TextDisabled($"{node.Type}  •  {outCount} out");

            if (row.NonTreeRefs.Count > 0)
            {
                for (var r = 0; r < row.NonTreeRefs.Count; r++)
                {
                    if (r > 0) ImGui.SameLine(0f, UiTheme.Scale(4f));
                    var edgeRef = row.NonTreeRefs[r];
                    var targetTitle = _cachedNodeDisplayTitles.TryGetValue(edgeRef.TargetNodeId, out var tTitle)
                        ? tTitle
                        : edgeRef.TargetNodeId;
                    var isLoop = edgeRef.Kind == FlowEdgeRefKind.LoopBack;
                    var chipColor = isLoop ? UiTheme.BranchPurpleColor : UiTheme.BranchCyanColor;
                    var symbol = isLoop ? "↺" : "↳";

                    ImGui.PushStyleColor(ImGuiCol.Text, chipColor);
                    if (ImGui.SmallButton($"{symbol} #{edgeRef.TargetFlowIndex} {targetTitle}##jmp_{r}_{edgeRef.TargetNodeId}"))
                    {
                        _editingSelectedNodeId = edgeRef.TargetNodeId;
                        _ghostConfigLoadedNodeId = null;
                        _ghostConfigError = null;
                    }
                    ImGui.PopStyleColor();
                    if (ImGui.IsItemHovered())
                    {
                        var kindText = isLoop ? "Loop back-edge" : "Merge jump";
                        UiTheme.DrawWrappedTooltip($"{kindText} via {edgeRef.FromPort} -> #{edgeRef.TargetFlowIndex} {targetTitle}\nClick to select target node.");
                    }
                }
            }

            ImGui.Unindent(UiTheme.Scale(14f));

            if (visualDepth > 0)
                ImGui.Unindent(visualDepth * indentStep);

            var rowEndY = ImGui.GetCursorScreenPos().Y - UiTheme.Scale(2f);
            for (var d = 0; d < visualDepth; d++)
            {
                var lineX = rowStart.X + d * indentStep + UiTheme.Scale(5f);
                drawList.AddLine(new Vector2(lineX, rowStart.Y), new Vector2(lineX, rowEndY), guideColor, 1f);
            }

            ImGui.PopID();
        }
    }

    private void DrawRawArrayNodeList(
        WorkflowGraph wf,
        string searchQuery,
        RunSnapshot activeRunSnap,
        IReadOnlyList<string> bps)
    {
        var activeWfId = activeRunSnap.ActiveFrame?.WorkflowId ?? activeRunSnap.WorkflowId;
        var isRootWf = string.Equals(activeRunSnap.WorkflowId, wf.Id, StringComparison.Ordinal);

        for (var i = 0; i < wf.Nodes.Count; i++)
        {
            var node = wf.Nodes[i];
            if (!MatchesNodeFilter(node, searchQuery))
                continue;

            var hasSchema = _registry.TryGet(node.Type, out var handler);
            var def = hasSchema ? handler!.Definition : null;
            var isSelected = string.Equals(_editingSelectedNodeId, node.Id, StringComparison.Ordinal);
            var accent = node.Disabled
                ? UiTheme.UnreachableMutedColor
                : UiTheme.ParseHexColor(def?.AccentColor, UiTheme.WarningColor);
            var outCount = _cachedOutEdgeCounts.TryGetValue(node.Id, out var c) ? c : 0;
            var hasBp = HasScopedBreakpoint(bps, wf.Id, node.Id, isRootWf);
            var isActiveNode = string.Equals(activeWfId, wf.Id, StringComparison.Ordinal) &&
                               string.Equals(activeRunSnap.ActiveNodeId, node.Id, StringComparison.Ordinal) &&
                               activeRunSnap.Status is RunStatus.Running or RunStatus.Paused;

            ImGui.PushID(node.Id);
            if (isSelected)
                ImGui.PushStyleColor(ImGuiCol.Header, UiTheme.SidebarNavActiveBg);

            UiTheme.DrawStatusDot(isActiveNode ? UiTheme.ActiveGreenColor : accent, 4f);
            ImGui.SameLine(0f, UiTheme.Scale(4f));

            if (node.Disabled)
            {
                ImGui.TextColored(UiTheme.MutedTextColor, "[MUTED]");
                ImGui.SameLine(0f, UiTheme.Scale(4f));
            }

            DrawInlineNodeValidationPill(node.Id);

            var displayTitle = _cachedNodeDisplayTitles.TryGetValue(node.Id, out var cachedTitle)
                ? cachedTitle
                : (string.IsNullOrWhiteSpace(node.Label) ? (def?.DisplayName ?? node.Type) : node.Label);
            var bpTag = hasBp ? " [BP]" : string.Empty;
            if (node.Disabled)
                ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.UnreachableMutedColor);
            if (ImGui.Selectable($"{i + 1}. {displayTitle}{bpTag}###nodeRow", isSelected))
            {
                _editingSelectedNodeId = node.Id;
                _ghostConfigLoadedNodeId = null;
                _ghostConfigError = null;
            }
            if (node.Disabled)
                ImGui.PopStyleColor();

            if (isSelected)
                ImGui.PopStyleColor();

            ImGui.Indent(UiTheme.Scale(16f));
            ImGui.TextDisabled($"{node.Type}  •  {outCount} out");
            ImGui.Unindent(UiTheme.Scale(16f));

            ImGui.PopID();
        }
    }

    private void DrawInlineNodeValidationPill(string nodeId)
    {
        if (!_cachedNodeValidation.TryGetValue(nodeId, out var valInfo))
            return;

        if (valInfo.Errors > 0)
        {
            ImGui.TextColored(UiTheme.ErrorColor, $"[! {valInfo.Errors}]");
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip(valInfo.Tooltip, 380f);
            ImGui.SameLine(0f, UiTheme.Scale(4f));
        }
        else if (valInfo.Warnings > 0)
        {
            ImGui.TextColored(UiTheme.WarningColor, $"[⚠ {valInfo.Warnings}]");
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip(valInfo.Tooltip, 380f);
            ImGui.SameLine(0f, UiTheme.Scale(4f));
        }
    }

    private static bool MatchesNodeFilter(WorkflowNode node, string query)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        return (node.Label ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               node.Type.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               node.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetBranchBadge(string? incomingPort, out string badge, out Vector4 color)
    {
        badge = string.Empty;
        color = UiTheme.MutedTextColor;
        if (string.IsNullOrWhiteSpace(incomingPort) ||
            string.Equals(incomingPort, "exec.out", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        switch (incomingPort.Trim().ToLowerInvariant())
        {
            case "exec.true":
                badge = "[TRUE]";
                color = UiTheme.ActiveGreenColor;
                return true;
            case "exec.false":
                badge = "[FALSE]";
                color = UiTheme.WarningColor;
                return true;
            case "exec.body":
                badge = "[BODY]";
                color = UiTheme.BranchPurpleColor;
                return true;
            case "exec.done":
                badge = "[DONE]";
                color = UiTheme.InfoAccentColor;
                return true;
            case "exec.error":
                badge = "[ERR]";
                color = UiTheme.ErrorColor;
                return true;
            default:
                badge = $"[{incomingPort}]";
                color = UiTheme.MutedTextColor;
                return true;
        }
    }

    private void DrawSelectedNodeInspector(WorkflowGraph wf, WorkflowNode node)
    {
        var hasSchema = _registry.TryGet(node.Type, out var handler);
        var def = hasSchema ? handler!.Definition : null;

        // Card 1: Node Identity & Debug
        UiTheme.DrawCard(IconFont, "nodeIdentityCard", $"Node: {node.Label ?? def?.DisplayName ?? node.Type} ({node.Id})", () =>
        {
            var isStart = string.Equals(node.Type, "core.start", StringComparison.Ordinal);
            var label = node.Label ?? string.Empty;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Title");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(180f), ImGui.GetContentRegionAvail().X - UiTheme.Scale(140f)));
            if (ImGui.InputText("###inspNodeLabel", ref label, 128))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeLabel(_editingWorkflow!, node.Id, label));

            ImGui.SameLine();
            if (UiTheme.DrawSuccessButton("Test Node###inspTestNode"))
                TestSelectedNodeAsync(_editingWorkflow!, node.Id);

            ImGui.TextDisabled($"Type: {node.Type}  |  Category: {def?.Category ?? "Ghost Node"}");
            if (!string.IsNullOrWhiteSpace(def?.Description))
                ImGui.TextWrapped(def.Description);

            var activeRun = _runner.LatestSnapshot;
            var isRunning = activeRun.Status is RunStatus.Running or RunStatus.Paused;
            ImGui.BeginDisabled(isRunning);
            if (UiTheme.DrawAccentButton("Run From Here###inspRunFromHere"))
            {
                var cached = Volatile.Read(ref _cachedWorkflows);
                var seeded = BuildSeededNodeOutputs(wf, activeRun);
                TryStartSelectedWorkflow(wf, cached, dryRun: false, startFromNodeId: node.Id, seededNodeOutputs: seeded);
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip("Start live execution directly from this node, seeding outputs from previous pins.");

            ImGui.SameLine();
            if (ImGui.Button("Dry Run From Here###inspDryRunFromHere"))
            {
                var cached = Volatile.Read(ref _cachedWorkflows);
                var seeded = BuildSeededNodeOutputs(wf, activeRun);
                TryStartSelectedWorkflow(wf, cached, dryRun: true, startFromNodeId: node.Id, seededNodeOutputs: seeded);
            }
            if (ImGui.IsItemHovered())
                UiTheme.DrawWrappedTooltip("Simulate execution starting from this node without clicking live FFXIV UI.");
            ImGui.EndDisabled();

            ImGui.Spacing();

            if (!isStart)
            {
                var disabled = node.Disabled;
                if (ImGui.Checkbox("Disable (Bypass) — skip this node during execution###inspDisabled", ref disabled))
                    SetEditingWorkflow(WorkflowGraphEditor.SetNodeDisabled(_editingWorkflow!, node.Id, disabled));
            }

            var bps = activeRun.Breakpoints;
            var scopedBp = $"{wf.Id}:{node.Id}";
            var isRootWf = string.Equals(activeRun.WorkflowId, wf.Id, StringComparison.Ordinal);
            var hasBp = HasScopedBreakpoint(bps, wf.Id, node.Id, isRootWf);
            if (ImGui.Checkbox("Pause on Breakpoint before executing this node###inspBp", ref hasBp))
            {
                var nextBps = new HashSet<string>(bps, StringComparer.Ordinal);
                if (hasBp)
                {
                    nextBps.Add(scopedBp);
                    nextBps.Remove(node.Id);
                }
                else
                {
                    nextBps.Remove(scopedBp);
                    nextBps.Remove(node.Id);
                }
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

                ImGui.InputTextMultiline("###ghostJson", ref _ghostConfigJsonBuffer, 16384, new Vector2(-1f, UiTheme.Scale(140f)));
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

                var portCaption = $"{port.Label} ({port.Id})";
                var portLabelStartX = ImGui.GetCursorPosX();
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(UiTheme.SectionColor, portCaption);
                var comboStartX = MathF.Max(
                    UiTheme.Scale(145f),
                    portLabelStartX + ImGui.CalcTextSize(portCaption).X + UiTheme.Scale(12f));
                ImGui.SameLine(comboStartX);
                ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(150f), ImGui.GetContentRegionAvail().X - UiTheme.Scale(108f)));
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

                if (edge is null)
                {
                    ImGui.SameLine();
                    var addBtnLabel = string.Equals(port.Id, "exec.out", StringComparison.OrdinalIgnoreCase)
                        ? "+ Add Next###addNext"
                        : "+ Branch###addNext";
                    if (UiTheme.DrawAccentButton(addBtnLabel))
                    {
                        _addNextSourceNodeId = node.Id;
                        _addNextSourcePortId = port.Id;
                        _addNextSearchFilter = string.Empty;
                        _openAddNextNodePopup = true;
                    }
                    if (ImGui.IsItemHovered())
                        UiTheme.DrawWrappedTooltip($"Create a new node and connect it from {port.Id} in one undoable step.");
                }
                else
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Jump###jmp"))
                        _editingSelectedNodeId = edge.ToNode;

                    ImGui.Indent(UiTheme.Scale(16f));
                    var routing = edge.Routing ?? "auto";
                    ImGui.SetNextItemWidth(UiTheme.Scale(95f));
                    if (ImGui.BeginCombo("Style###wireStyle", routing))
                    {
                        foreach (var opt in EdgeStyleOverrideOptions)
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
                    ImGui.SetNextItemWidth(UiTheme.Scale(130f));
                    if (ImGui.InputTextWithHint("###wireLabel", "Wire label...", ref edgeLabel, 64))
                    {
                        SetEditingWorkflow(string.IsNullOrWhiteSpace(edgeLabel)
                            ? WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, clearLabel: true)
                            : WorkflowGraphEditor.UpdateEdgeStyle(_editingWorkflow!, edge.Id, label: edgeLabel));
                    }

                    ImGui.Unindent(UiTheme.Scale(16f));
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
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
            if (ImGui.InputInt("Timeout (ms)###resTo", ref timeout, 500, 2000))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeResilience(_editingWorkflow!, node.Id, timeoutMs: timeout));

            var retries = node.Resilience.MaxRetries;
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
            if (ImGui.InputInt("Max Retries###resRe", ref retries, 1, 2))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeResilience(_editingWorkflow!, node.Id, maxRetries: retries));

            var delay = node.Resilience.RetryDelayMs;
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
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
        if (pin is null)
        {
            if (_cachedPinRef is not null)
                ClearPinOutputCache();
        }
        else
        {
            if (!ReferenceEquals(pin, _cachedPinRef) || !ReferenceEquals(pin.Outputs, _cachedPinOutputsRef))
            {
                _cachedPinRef = pin;
                _cachedPinOutputsRef = pin.Outputs;
                _cachedPinOutputsJson = WorkflowJson.Serialize(pin.Outputs);
            }

            var pinJson = _cachedPinOutputsJson;
            ImGui.Spacing();
            UiTheme.DrawCard(IconFont, "nodePinCard", $"Last Pin Output ({pin.Status.ToUpperInvariant()} · {pin.ElapsedMs:0.#}ms)", () =>
            {
                if (!string.IsNullOrEmpty(pin.ErrorMessage))
                    ImGui.TextColored(UiTheme.ErrorColor, $"[{pin.ErrorCode}] {pin.ErrorMessage}");
                ImGui.TextWrapped(pinJson);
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
            ImGui.SetNextItemWidth(UiTheme.Scale(220f));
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
                ImGui.SetNextItemWidth(Math.Max(UiTheme.Scale(160f), ImGui.GetContentRegionAvail().X - UiTheme.Scale(52f)));
                if (ImGui.InputTextWithHint("Condition###compCond", "e.g. leves.allowances < $before.leveAllowances", ref cond, 512))
                    SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, condition: cond));
                ImGui.SameLine();
                if (ImGui.SmallButton("fx###compExprHelp"))
                {
                    _exprHelperNodeId = node.Id;
                    _exprHelperParamKey = null;
                    _exprHelperFieldType = ParameterFieldType.Expression;
                    _exprHelperTargetCompletion = true;
                    _exprHelperSearch = string.Empty;
                    _exprHelperGroup = "All";
                    _openExprHelperPopup = true;
                }
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip("Insert canonical expression symbol or variable from ExpressionCatalog.");
            }

            if (!string.Equals(normalizedPreset, "custom", StringComparison.Ordinal))
            {
                var preview = NodeCompletionPresets.TryResolveExpression(normalizedPreset, comp.PresetTarget, comp.Condition, out var expr, out _)
                    ? expr
                    : "(set addon target)";
                ImGui.TextDisabled($"Expression: {preview}");
            }

            var pollMs = comp.PollIntervalMs;
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
            if (ImGui.InputInt("Poll Interval (ms)###compPoll", ref pollMs, 20, 100))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, pollIntervalMs: pollMs));

            var timeoutMs = comp.TimeoutMs;
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
            if (ImGui.InputInt("Timeout (ms)###compTo", ref timeoutMs, 500, 2000))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, timeoutMs: timeoutMs));
            UiTheme.DrawHelpMarker("0 shares the remaining outer Resilience TimeoutMs.");

            var stableMs = comp.StableForMs;
            ImGui.SetNextItemWidth(UiTheme.Scale(150f));
            if (ImGui.InputInt("Stable For (ms)###compSt", ref stableMs, 50, 200))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow!, node.Id, stableForMs: stableMs));
            UiTheme.DrawHelpMarker("Condition must remain continuously true for this many ms (anti-flicker).");

            var onTimeout = NodeCompletionPresets.NormalizeOnTimeout(comp.OnTimeout);
            ImGui.SetNextItemWidth(UiTheme.Scale(220f));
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
            else if (p.FieldType == ParameterFieldType.WorkflowPicker)
            {
                var depIndex = GetCachedDependencyIndex(out var cachedList);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(UiTheme.Scale(180f));
                var preview = string.IsNullOrWhiteSpace(str) ? "(Pick workflow...)" : str;
                if (ImGui.BeginCombo("###pickWf", preview))
                {
                    ImGui.SetNextItemWidth(-1f);
                    ImGui.InputTextWithHint("##wfPickSearch", "Filter workflows...", ref _wfPickerSearch, 64);
                    ImGui.Separator();

                    var filter = _wfPickerSearch.Trim();
                    var anyMatch = false;
                    foreach (var cand in cachedList)
                    {
                        if (string.Equals(cand.Id, wf.Id, StringComparison.Ordinal))
                            continue;
                        if (depIndex.WouldCreateCycle(wf.Id, cand.Id))
                            continue;
                        if (filter.Length > 0 &&
                            !cand.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                            !cand.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        anyMatch = true;
                        var isSel = string.Equals(cand.Id, str, StringComparison.Ordinal);
                        if (ImGui.Selectable($"{cand.Name} ({cand.Id})###wfOpt_{cand.Id}", isSel))
                        {
                            SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                                _editingWorkflow!, node.Id, p.Key, WorkflowValue.FromString(cand.Id)));
                        }
                    }

                    if (!anyMatch)
                        ImGui.TextDisabled("No eligible sub-workflows.");

                    ImGui.EndCombo();
                }

                var targetWf = cachedList.FirstOrDefault(w => string.Equals(w.Id, str.Trim(), StringComparison.Ordinal));
                if (targetWf is not null)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Open###openSubWf"))
                        RequestOpenWorkflowInEditor(targetWf, switchToWorkflowsSection: false);

                    var targetContract = WorkflowContractInfo.FromGraph(targetWf);
                    if (targetContract.Inputs.Count > 0 || targetContract.Outputs.Count > 0 || targetContract.HasReturnNode)
                    {
                        var inDesc = targetContract.Inputs.Count > 0
                            ? string.Join(", ", targetContract.Inputs.Select(static v => v.Required ? $"{v.Name}*" : v.Name))
                            : "none";
                        var outDesc = targetContract.Outputs.Count > 0
                            ? string.Join(", ", targetContract.Outputs.Select(static v => v.Name))
                            : (targetContract.HasReturnNode ? "core.return" : "none");
                        ImGui.TextDisabled($"Contract — In: {inDesc} | Out: {outDesc}");
                    }
                }
            }
            else
            {
                DrawLivePickerButtons(node, p);
            }

            if (p.AllowExpression || p.FieldType == ParameterFieldType.Expression)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("fx###exprHelp"))
                {
                    _exprHelperNodeId = node.Id;
                    _exprHelperParamKey = p.Key;
                    _exprHelperFieldType = p.FieldType;
                    _exprHelperTargetCompletion = false;
                    _exprHelperSearch = string.Empty;
                    _exprHelperGroup = "All";
                    _openExprHelperPopup = true;
                }
                if (ImGui.IsItemHovered())
                    UiTheme.DrawWrappedTooltip("Insert canonical expression symbol or variable from ExpressionCatalog.");
            }

            ImGui.SetNextItemWidth(-1f);
            var changed = p.FieldType == ParameterFieldType.Code
                ? ImGui.InputTextMultiline("###paramVal", ref str, 16_384, new Vector2(-1f, UiTheme.Scale(140f)))
                : (string.Equals(p.Key, "localePatterns", StringComparison.Ordinal)
                    ? ImGui.InputTextMultiline("###paramVal", ref str, 1024, new Vector2(-1f, UiTheme.Scale(64f)))
                    : ImGui.InputText("###paramVal", ref str, 512));
            if (changed)
            {
                SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
                    _editingWorkflow!, node.Id, p.Key, WorkflowGraphEditor.ParseParameterInput(str, p.FieldType)));
            }

            DrawLivePickerValueHint(p, str);

            if (p.AllowExpression && wf.Variables.Count > 0)
            {
                var firstChip = true;
                foreach (var varKey in wf.Variables.Keys)
                {
                    if (!firstChip) ImGui.SameLine();
                    firstChip = false;
                    if (ImGui.SmallButton($"+ vars.{varKey}##vc_{varKey}"))
                    {
                        var token = p.FieldType is ParameterFieldType.Expression or ParameterFieldType.Code ? $"vars.{varKey}" : $"{{{{ vars.{varKey} }}}}";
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

            ImGui.SetNextItemWidth(UiTheme.Scale(170f));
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
            ImGui.SetNextItemWidth(UiTheme.Scale(110f));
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
            ImGui.SetNextItemWidth(UiTheme.Scale(170f));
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
            ImGui.TableSetupColumn("Style", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(92f));
            ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(130f));
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, UiTheme.Scale(118f));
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
                    foreach (var opt in EdgeStyleOverrideOptions)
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
            ImGui.SetNextItemWidth(UiTheme.Scale(140f));
            ImGui.InputTextWithHint("###nvName", "Name (e.g. loops)", ref _newVarName, 64);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(UiTheme.Scale(84f));
            if (ImGui.BeginCombo("###nvType", _newVarType))
            {
                foreach (var t in VariableTypeOptions)
                {
                    if (ImGui.Selectable(t, _newVarType == t)) _newVarType = t;
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(UiTheme.Scale(120f));
            ImGui.InputTextWithHint("###nvDef", "Default", ref _newVarDefault, 128);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(UiTheme.Scale(130f));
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

            var scale = MathF.Max(0.75f, ImGuiHelpers.GlobalScale);
            if (!ImGui.BeginTable("###varsTable", 7, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                return;

            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 112f * scale);
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 78f * scale);
            ImGui.TableSetupColumn("Default", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("HUD Label", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("HUD", ImGuiTableColumnFlags.WidthFixed, 56f * scale);
            ImGui.TableSetupColumn("Contract", ImGuiTableColumnFlags.WidthFixed, 138f * scale);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 108f * scale);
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
                    foreach (var t in VariableTypeOptions)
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
                if (ImGui.Checkbox("HUD###vexp", ref exp))
                {
                    var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, exposed: exp);
                    SetEditingWorkflow(next);
                }

                ImGui.TableNextColumn();
                var dir = WorkflowContractInfo.NormalizeDirection(def.Direction);
                ImGui.SetNextItemWidth(76f * scale);
                if (ImGui.BeginCombo("###vdir", dir))
                {
                    foreach (var d in VariableDirectionOptions)
                    {
                        if (ImGui.Selectable(d, dir == d))
                        {
                            var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, direction: d);
                            SetEditingWorkflow(next);
                        }
                    }
                    ImGui.EndCombo();
                }
                if (dir is "input" or "inout")
                {
                    ImGui.SameLine();
                    var req = def.Required;
                    if (ImGui.Checkbox("Req###vreq", ref req))
                    {
                        var (next, _) = WorkflowGraphEditor.UpdateVariable(_editingWorkflow!, key, required: req);
                        SetEditingWorkflow(next);
                    }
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
            if (ImGui.InputTextMultiline("Description###metaDesc", ref desc, 512, new Vector2(-1f, UiTheme.Scale(64f))))
                SetEditingWorkflow(WorkflowGraphEditor.UpdateMetadata(_editingWorkflow!, newDescription: desc));

            var depIdx = GetCachedDependencyIndex(out _);
            var lookupId = !string.IsNullOrEmpty(_editingOriginalId) ? _editingOriginalId : wf.Id;
            var report = depIdx.GetReport(lookupId);
            var contract = WorkflowContractInfo.FromGraph(wf);

            if (!_editingOriginalReplacedOnDisk &&
                !string.IsNullOrEmpty(_editingOriginalId) &&
                !string.Equals(_editingOriginalId, wf.Id, StringComparison.Ordinal))
            {
                ImGui.Checkbox(
                    $"{T("subwf.updateReferences")} ({report.UsedBy.Count})###metaUpdRefs",
                    ref _updateCallerRefsOnRename);
            }

            ImGui.Spacing();
            UiTheme.DrawStatusPill(
                report.UsedBy.Count > 0 ? UiTheme.InfoAccentColor : UiTheme.MutedTextColor,
                $"{T("subwf.usedBy")} ({report.UsedBy.Count})");
            ImGui.SameLine();
            UiTheme.DrawStatusPill(
                UiTheme.InfoAccentColor,
                $"Contract: {contract.Inputs.Count} in · {contract.Outputs.Count} out{(contract.HasReturnNode ? " · Return" : "")}");
            if (report.UsedBy.Count > 0)
            {
                ImGui.TextDisabled("Callers: " + string.Join(", ", report.UsedBy.Select(static r => $"{r.WorkflowName} ({r.WorkflowId})").Distinct()));
            }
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
            ImGui.Checkbox($"{T("share.sanitizeForSharing")}###ovSanitizeShare", ref _sanitizeForSharing);
            ImGui.Spacing();
            if (UiTheme.DrawAccentButton("Export to .json File###ovExpFile"))
                OpenExportJsonFileDialog(wf, _sanitizeForSharing);
            ImGui.SameLine();
            if (ImGui.Button("Copy JSON###ovCopy"))
            {
                var exportWf = _sanitizeForSharing ? WorkflowShareCodec.SanitizeForSharing(wf, true) : wf;
                ImGui.SetClipboardText(WorkflowJson.Serialize(exportWf));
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
            if (ImGui.InputTextMultiline("###ovJsonText", ref _overviewJsonBuffer, 131072, new Vector2(-1f, UiTheme.Scale(180f))))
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

        ImGui.TextColored(UiTheme.SectionColor, T("dock.addNode"));
        ImGui.Separator();

        var groups = _registry.GetDefinitions()
            .Where(static d => !string.Equals(d.TypeId, "core.start", StringComparison.Ordinal))
            .GroupBy(static d => d.Category);

        foreach (var group in groups)
        {
            ImGui.TextColored(UiTheme.SectionColor, group.Key);
            foreach (var def in group)
            {
                var localizedName = TNode(def.TypeId, def.DisplayName);
                if (ImGui.Selectable($"  {localizedName}  ({def.TypeId})###add_{def.TypeId}"))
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
                        SetFeedback($"Added node '{localizedName}'.", isError: false);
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

    private void DrawAddNextNodePopup()
    {
        if (_openAddNextNodePopup)
        {
            _openAddNextNodePopup = false;
            ImGui.OpenPopup(AddNextNodePopupId);
        }

        if (!ImGui.BeginPopup(AddNextNodePopupId))
            return;

        var srcTitle = _addNextSourceNodeId is not null && _cachedNodeDisplayTitles.TryGetValue(_addNextSourceNodeId, out var title)
            ? title
            : (_addNextSourceNodeId ?? "Node");
        ImGui.TextColored(UiTheme.SectionColor, $"Add & Connect from {srcTitle} ({_addNextSourcePortId ?? "exec.out"})");
        ImGui.SetNextItemWidth(UiTheme.Scale(280f));
        ImGui.InputTextWithHint("###addNextSearch", T("nodes.searchPlaceholder"), ref _addNextSearchFilter, 64);
        ImGui.Separator();

        var q = _addNextSearchFilter.Trim();
        if (ImGui.BeginChild("###addNextList", UiTheme.Scale(310f, 300f), false))
        {
            var groups = _registry.GetDefinitions()
                .Where(static d => !string.Equals(d.TypeId, "core.start", StringComparison.Ordinal))
                .Where(d => q.Length == 0 ||
                            d.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            TNode(d.TypeId, d.DisplayName).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            d.TypeId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            d.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
                .GroupBy(static d => d.Category);

            var anyMatch = false;
            foreach (var group in groups)
            {
                anyMatch = true;
                ImGui.TextColored(UiTheme.SectionColor, group.Key);
                foreach (var def in group)
                {
                    var localizedName = TNode(def.TypeId, def.DisplayName);
                    if (ImGui.Selectable($"  {localizedName}  ({def.TypeId})###addNext_{def.TypeId}"))
                    {
                        if (_editingWorkflow is not null && _addNextSourceNodeId is not null && _addNextSourcePortId is not null)
                        {
                            var settings = _settingsBridge.GetSettings();
                            var (withNode, added) = WorkflowGraphEditor.AddNode(
                                _editingWorkflow,
                                def,
                                defaultTimeoutMs: settings.DefaultNodeTimeoutMs,
                                defaultMaxRetries: settings.DefaultMaxRetries);

                            if (added is not null)
                            {
                                var (connected, _) = WorkflowGraphEditor.Connect(
                                    withNode,
                                    _addNextSourceNodeId,
                                    _addNextSourcePortId,
                                    added.Id,
                                    "exec.in");
                                SetEditingWorkflow(connected);
                                _editingSelectedNodeId = added.Id;
                                _ghostConfigLoadedNodeId = null;
                                _ghostConfigError = null;
                                SetFeedback($"Added and wired '{localizedName}' from {_addNextSourcePortId}.", isError: false);
                            }
                        }
                        ImGui.CloseCurrentPopup();
                    }
                    if (ImGui.IsItemHovered())
                        UiTheme.DrawWrappedTooltip(def.Description, 320f);
                }
                ImGui.Spacing();
            }

            if (!anyMatch)
                ImGui.TextDisabled($"No nodes match \"{q}\".");
        }
        ImGui.EndChild();

        ImGui.EndPopup();
    }

    private void DrawExprHelperPopup()
    {
        if (_openExprHelperPopup)
        {
            _openExprHelperPopup = false;
            ImGui.OpenPopup(ExprHelperPopupId);
        }

        if (!ImGui.BeginPopup(ExprHelperPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, "Expression Helper (ExpressionCatalog)");
        ImGui.SetNextItemWidth(UiTheme.Scale(340f));
        ImGui.InputTextWithHint("###exprHelpSearch", "Filter symbols, variables, or legacy aliases...", ref _exprHelperSearch, 64);

        var wf = _editingWorkflow;
        var symbols = ExpressionCatalog.Default.GetSymbols();
        var q = _exprHelperSearch.Trim();

        // Compact group filter pills
        for (var i = 0; i < ExprHelperGroupFilters.Length; i++)
        {
            if (i > 0 && i != 6) ImGui.SameLine(0f, UiTheme.Scale(4f));
            var g = ExprHelperGroupFilters[i];
            var active = string.Equals(_exprHelperGroup, g, StringComparison.Ordinal);
            if (active ? UiTheme.DrawAccentButton($"{g}##eg_{g}") : ImGui.SmallButton($"{g}##eg_{g}"))
                _exprHelperGroup = g;
        }

        ImGui.Separator();

        if (ImGui.BeginChild("###exprHelpList", UiTheme.Scale(420f, 280f), false))
        {
            var anyShown = false;

            if (wf is not null && wf.Variables.Count > 0 &&
                (string.Equals(_exprHelperGroup, "All", StringComparison.Ordinal) ||
                 string.Equals(_exprHelperGroup, "Variables", StringComparison.Ordinal)))
            {
                var matchingVars = wf.Variables
                    .Where(kv => q.Length == 0 ||
                                 kv.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 (kv.Value.Label ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matchingVars.Count > 0)
                {
                    anyShown = true;
                    ImGui.TextColored(UiTheme.SectionColor, "Workflow Variables");
                    foreach (var (key, vDef) in matchingVars)
                    {
                        var exprToken = $"vars.{key}";
                        if (ImGui.Selectable($"  {exprToken}  ({vDef.Type})###ehVar_{key}"))
                        {
                            InsertExpressionHelperToken(exprToken);
                            ImGui.CloseCurrentPopup();
                        }
                        if (ImGui.IsItemHovered())
                            UiTheme.DrawWrappedTooltip($"{vDef.Label ?? key} — Default: {vDef.Default.AsString()}");
                    }
                    ImGui.Spacing();
                }
            }

            if (!string.Equals(_exprHelperGroup, "Variables", StringComparison.Ordinal))
            {
                var grouped = symbols
                    .Where(s => string.Equals(_exprHelperGroup, "All", StringComparison.Ordinal) ||
                                string.Equals(s.Group, _exprHelperGroup, StringComparison.OrdinalIgnoreCase))
                    .Where(s => q.Length == 0 ||
                                s.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                s.Signature.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                s.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                (s.LegacyAlias is not null && s.LegacyAlias.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(static s => s.Group);

                foreach (var group in grouped)
                {
                    anyShown = true;
                    ImGui.TextColored(UiTheme.SectionColor, group.Key);
                    foreach (var sym in group)
                    {
                        var insertText = string.Equals(sym.Kind, "function", StringComparison.OrdinalIgnoreCase)
                            ? sym.Signature
                            : sym.Id;
                        if (ImGui.Selectable($"  {sym.Signature}  -> {sym.ReturnType}###ehSym_{sym.Id}"))
                        {
                            InsertExpressionHelperToken(insertText);
                            ImGui.CloseCurrentPopup();
                        }
                        if (ImGui.IsItemHovered())
                        {
                            var tip = sym.LegacyAlias is not null
                                ? $"{sym.Description}\nExample: {sym.Example}\nLegacy alias: {sym.LegacyAlias}"
                                : $"{sym.Description}\nExample: {sym.Example}";
                            UiTheme.DrawWrappedTooltip(tip, 360f);
                        }
                    }
                    ImGui.Spacing();
                }
            }

            if (!anyShown)
                ImGui.TextDisabled($"No expression symbols match \"{q}\".");
        }
        ImGui.EndChild();

        ImGui.EndPopup();
    }

    private void InsertExpressionHelperToken(string rawExprToken)
    {
        if (_editingWorkflow is null || _exprHelperNodeId is null)
            return;

        var node = _editingWorkflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, _exprHelperNodeId, StringComparison.Ordinal));
        if (node is null)
            return;

        if (_exprHelperTargetCompletion)
        {
            var existing = node.Completion?.Condition ?? string.Empty;
            var nextCond = string.IsNullOrWhiteSpace(existing) ? rawExprToken : $"{existing} {rawExprToken}";
            SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeCompletion(_editingWorkflow, node.Id, condition: nextCond));
            return;
        }

        if (_exprHelperParamKey is null)
            return;

        var current = node.Config.TryGetValue(_exprHelperParamKey, out var curVal)
            ? curVal.AsString()
            : string.Empty;
        var token = _exprHelperFieldType is ParameterFieldType.Expression or ParameterFieldType.Code
            ? rawExprToken
            : $"{{{{ {rawExprToken} }}}}";
        var nextText = string.IsNullOrWhiteSpace(current) ? token : $"{current} {token}";
        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
            _editingWorkflow,
            node.Id,
            _exprHelperParamKey,
            WorkflowGraphEditor.ParseParameterInput(nextText, _exprHelperFieldType)));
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

        ImGui.SetNextItemWidth(UiTheme.Scale(280f));
        if (ImGui.InputText("Name###nwName", ref _newWfName, 128) && !_newWfIdTouched)
        {
            var ids = Volatile.Read(ref _cachedWorkflows).Select(static w => w.Id);
            _newWfId = WorkflowGraphEditor.SlugifyId(_newWfName, ids);
        }

        ImGui.SetNextItemWidth(UiTheme.Scale(280f));
        if (ImGui.InputText("ID###nwId", ref _newWfId, 64))
            _newWfIdTouched = true;

        ImGui.SetNextItemWidth(UiTheme.Scale(280f));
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
                        RequestOpenWorkflowInEditor(persisted, switchToWorkflowsSection: true);
                });
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Browse Templates...###nwTemplates"))
        {
            ImGui.CloseCurrentPopup();
            _openTemplatesPopup = true;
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

        ImGui.TextColored(UiTheme.SectionColor, "Import Workflow (AF1 / AF1B / JSON)");
        var trimmedBuf = _importJsonBuffer.Trim();
        if (trimmedBuf.Length > 0)
        {
            ImGui.SameLine();
            if (WorkflowShareCodec.IsBundleShareCode(trimmedBuf))
                UiTheme.DrawStatusPill(UiTheme.ActiveGreenColor, T("preflight.formatBundleCode"));
            else if (WorkflowShareCodec.IsShareCode(trimmedBuf))
                UiTheme.DrawStatusPill(UiTheme.ActiveGreenColor, "AF1 Share Code");
            else if (trimmedBuf.StartsWith('{'))
                UiTheme.DrawStatusPill(UiTheme.InfoAccentColor, "Raw JSON");
            else
                UiTheme.DrawStatusPill(UiTheme.WarningColor, "Unrecognized");
        }
        ImGui.Separator();

        if (ImGui.Button("Paste Clipboard###impPaste"))
        {
            _importJsonBuffer = ImGui.GetClipboardText() ?? string.Empty;
            _importPreflight = null;
            _importPreflightError = null;
            _importTargetId = string.Empty;
            _importOverwrite = false;
            _bundleResolutions.Clear();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("Paste an AF1:/AF1B: share code or workflow JSON, then inspect before saving.");

        if (ImGui.InputTextMultiline("###impJsonBuf", ref _importJsonBuffer, 400_000, UiTheme.Scale(500f, 145f)))
        {
            _importPreflight = null;
            _importPreflightError = null;
            _bundleResolutions.Clear();
        }

        ImGui.Spacing();
        if (UiTheme.DrawAccentButton($"{T("preflight.inspectShort")}###impPreflight"))
            RunImGuiImportPreflight();

        if (!string.IsNullOrEmpty(_importPreflightError))
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.ErrorColor);
            ImGui.TextWrapped(_importPreflightError);
            ImGui.PopStyleColor();
        }

        if (_importPreflight is { } pf)
        {
            var hasConflict = DrawImportPreflightSummaryInImGui(pf);
            bool canConfirm;
            var targetId = _importTargetId.Trim();
            if (pf.IsBundle)
            {
                canConfirm = !hasConflict && _bundleResolutions.Count > 0;
            }
            else
            {
                var validTarget = WorkflowGraph.IsValidId(targetId);
                if (!validTarget)
                    ImGui.TextColored(UiTheme.ErrorColor, "Target Workflow ID must be 1-64 characters: letters, digits, '-' or '_'.");
                canConfirm = validTarget && (!hasConflict || _importOverwrite);
            }

            ImGui.Spacing();
            ImGui.BeginDisabled(!canConfirm);
            if (UiTheme.DrawAccentButton($"{T("preflight.confirmImport")}###impDo"))
            {
                var raw = _importJsonBuffer;
                if (pf.IsBundle)
                {
                    var resList = _bundleResolutions
                        .Select(static r => new WorkflowRepository.BundleWorkflowResolution(r.OriginalId, r.TargetId.Trim(), r.Overwrite, r.Skip))
                        .ToArray();
                    WorkflowRepository.WorkflowBundleImportResult? bundleRes = null;
                    RunBackgroundIo(() =>
                    {
                        bundleRes = _repository.ImportBundle(raw, resList);
                        return $"Imported bundle '{bundleRes.RootWorkflow.Name}' ({bundleRes.ImportedWorkflows.Count} workflow(s)).";
                    }, onSuccessUi: () =>
                    {
                        if (bundleRes is not null)
                            RequestOpenWorkflowInEditor(bundleRes.RootWorkflow, switchToWorkflowsSection: true, allowSameWorkflowReplace: true);
                    });
                }
                else
                {
                    var finalId = targetId;
                    var overwrite = _importOverwrite;
                    WorkflowGraph? imported = null;
                    RunBackgroundIo(() =>
                    {
                        imported = _repository.ImportInput(raw, finalId, overwrite);
                        return $"Imported workflow '{imported.Name}' ({imported.Id}).";
                    }, onSuccessUi: () =>
                    {
                        if (imported is not null)
                            RequestOpenWorkflowInEditor(imported, switchToWorkflowsSection: true, allowSameWorkflowReplace: true);
                    });
                }

                _importPreflight = null;
                _importPreflightError = null;
                _bundleResolutions.Clear();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
        }
        else
        {
            ImGui.SameLine();
        }

        if (ImGui.Button($"{T("common.cancel")}###impCancel"))
        {
            _importPreflight = null;
            _importPreflightError = null;
            _bundleResolutions.Clear();
            ImGui.CloseCurrentPopup();
        }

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

        var usedBy = GetCachedDependencyIndex(out _)
            .GetUsedBy(target.Id)
            .Where(r => !string.Equals(r.WorkflowId, target.Id, StringComparison.Ordinal))
            .ToList();
        if (usedBy.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(UiTheme.WarningColor, $"{T("subwf.referencedBy")} ({usedBy.Count}):");
            foreach (var caller in usedBy)
                ImGui.BulletText($"{caller.WorkflowName} ({caller.WorkflowId}) · node {caller.NodeId}");
            ImGui.TextDisabled("Deleting this workflow will leave those callers broken.");
        }

        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        if (!ctrlHeld)
            ImGui.TextColored(UiTheme.WarningColor, "Hold Ctrl to unlock the Delete button.");
        ImGui.Spacing();

        ImGui.BeginDisabled(!ctrlHeld);
        var confirmBtnLabel = ctrlHeld
            ? (usedBy.Count > 0 ? "Delete Anyway###delConfirm" : "Delete Permanently###delConfirm")
            : "Hold Ctrl to Delete###delConfirm";
        if (UiTheme.DrawDangerButton(confirmBtnLabel))
        {
            var id = target.Id;
            var name = target.Name;
            RunBackgroundIo(() =>
            {
                _repository.DeleteGuarded(id, force: true);
                return $"Deleted workflow '{name}'.";
            }, onSuccessUi: () =>
            {
                if (_editingOriginalId == id)
                    CloseEditingWorkflow();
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

    private void DrawUnsavedChangesPopup()
    {
        if (_openUnsavedChangesPopup)
        {
            _openUnsavedChangesPopup = false;
            ImGui.OpenPopup(UnsavedChangesPopupId);
        }

        if (!ImGui.BeginPopup(UnsavedChangesPopupId))
        {
            if (_pendingEditorNav is not null && !ImGui.IsPopupOpen(UnsavedChangesPopupId))
                _pendingEditorNav = null;
            return;
        }

        var wf = _editingWorkflow;
        var nav = _pendingEditorNav;
        if (wf is null || nav is null)
        {
            _pendingEditorNav = null;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var health = GetCachedEditorHealth(wf);

        ImGui.TextColored(UiTheme.WarningColor, T("hud.unsavedTitle"));
        ImGui.Separator();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + UiTheme.Scale(360f));
        ImGui.TextUnformatted(T("hud.unsavedBody", wf.Name));
        if (!health.CanSave)
        {
            ImGui.Spacing();
            ImGui.TextColored(UiTheme.ErrorColor, T("hud.unsavedCannotSave"));
            var saveBlocker = health.SaveIssues.FirstOrDefault(static i => i.Severity == ValidationSeverity.Error)?.Message
                              ?? health.FirstIssueMessage;
            if (!string.IsNullOrEmpty(saveBlocker))
                ImGui.TextColored(UiTheme.ErrorColor, saveBlocker);
        }
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        ImGui.BeginDisabled(!health.CanSave);
        if (UiTheme.DrawAccentButton($"{T("nav.save")}###unsavedSave"))
        {
            var capturedNav = nav;
            var isSameIdReplace = capturedNav.PreferTargetSnapshot &&
                capturedNav.Kind == EditorNavKind.OpenWorkflow &&
                capturedNav.TargetWorkflow is not null &&
                string.Equals(capturedNav.TargetWorkflow.Id, wf.Id, StringComparison.OrdinalIgnoreCase);
            var isReplacingOriginalId = !isSameIdReplace &&
                capturedNav.PreferTargetSnapshot &&
                capturedNav.Kind == EditorNavKind.OpenWorkflow &&
                capturedNav.TargetWorkflow is not null &&
                !string.IsNullOrEmpty(_editingOriginalId) &&
                string.Equals(capturedNav.TargetWorkflow.Id, _editingOriginalId, StringComparison.OrdinalIgnoreCase);
            _pendingEditorNav = null;
            SaveEditingWorkflowAsync(
                onSavedUi: isSameIdReplace
                    ? (capturedNav.SwitchToWorkflowsSection ? () => _selectedSection = NavSection.Workflows : null)
                    : () => ExecuteEditorNavigation(capturedNav),
                preserveOriginalFile: isReplacingOriginalId);
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        if (UiTheme.DrawDangerButton($"{T("common.discard")}###unsavedDiscard"))
        {
            var capturedNav = nav;
            _pendingEditorNav = null;
            ExecuteEditorNavigation(capturedNav);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button($"{T("common.cancel")}###unsavedCancel"))
        {
            _pendingEditorNav = null;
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
        ImGui.SetNextItemWidth(UiTheme.Scale(220f));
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

    private WorkflowDependencyIndex GetCachedDependencyIndex(out IReadOnlyList<WorkflowGraph> cachedList)
    {
        cachedList = Volatile.Read(ref _cachedWorkflows);
        if (!ReferenceEquals(cachedList, _cachedDepIndexSource))
        {
            _cachedDepIndex = WorkflowDependencyIndex.Build(cachedList);
            _cachedDepIndexSource = cachedList;
        }

        return _cachedDepIndex;
    }

    private void SaveEditingWorkflowAsync(Action? onSavedUi = null, bool preserveOriginalFile = false)
    {
        if (_editingWorkflow is null) return;
        var draft = WorkflowGraphEditor.Clone(_editingWorkflow);
        var origId = _editingOriginalId;
        var saveSessionId = _editorSessionId;
        var saveSeq = ++_nextSaveSequence;
        var savingVersion = _editingVersion;
        var updateCallerRefs = _updateCallerRefsOnRename;
        var effectivePreserveOriginal = preserveOriginalFile || _editingOriginalReplacedOnDisk;
        var savedJson = string.Empty;

        RunBackgroundIo(() =>
        {
            WorkflowGraph persisted;
            string message;
            if (!string.IsNullOrEmpty(origId) && !string.Equals(origId, draft.Id, StringComparison.Ordinal))
            {
                if (effectivePreserveOriginal)
                {
                    persisted = _repository.CreateNew(draft);
                    message = $"Saved '{draft.Name}' as new workflow ({draft.Id}).";
                }
                else
                {
                    var res = _repository.SaveAndRenameWithReferences(origId, draft, updateCallerRefs);
                    persisted = res.Workflow;
                    message = res.UpdatedCallerIds.Count > 0
                        ? $"Saved workflow '{draft.Name}' ({draft.Id}) and updated {res.UpdatedCallerIds.Count} caller(s)."
                        : $"Saved workflow '{draft.Name}' ({draft.Id}).";
                }
            }
            else
            {
                persisted = _repository.Save(draft);
                message = $"Saved workflow '{draft.Name}' ({draft.Id}).";
            }

            savedJson = WorkflowJson.Serialize(persisted);
            return message;
        }, onSuccessUi: () =>
        {
            if (saveSessionId == _editorSessionId &&
                saveSeq > _lastAppliedSaveSequence &&
                _editingWorkflow is not null)
            {
                _lastAppliedSaveSequence = saveSeq;
                _editingOriginalId = draft.Id;
                if (saveSeq > _editingOriginalReplacedAfterSaveSeq)
                    _editingOriginalReplacedOnDisk = false;
                _editingSavedVersion = savingVersion;
                _editingOriginalJson = savedJson;
                if (_editingVersion == savingVersion)
                {
                    _overviewJsonBuffer = savedJson;
                    _overviewJsonDirty = false;
                    onSavedUi?.Invoke();
                }
            }
        });
    }

    private void OpenExportJsonFileDialog(WorkflowGraph wf, bool sanitize = false)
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
                    var res = WorkflowGraphEditor.ExportToJson(snapshot, sanitize);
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

                string? rawContent = null;
                RunBackgroundIo(() =>
                {
                    var info = new FileInfo(path);
                    if (info.Length > WorkflowShareCodec.MaxDecompressedBytes)
                        throw new InvalidOperationException($"Selected file exceeds the {WorkflowShareCodec.MaxDecompressedBytes / 1024} KiB import safety limit.");

                    rawContent = File.ReadAllText(path);
                    return $"Loaded '{info.Name}' for import preflight review.";
                }, onSuccessUi: () =>
                {
                    if (rawContent is null)
                        return;

                    _importJsonBuffer = rawContent;
                    _importOverwrite = false;
                    RunImGuiImportPreflight();
                    _openImportClipboardPopup = true;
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

    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? BuildSeededNodeOutputs(
        WorkflowGraph wf,
        RunSnapshot latestRun)
    {
        var seeded = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
        if (string.Equals(latestRun.WorkflowId, wf.Id, StringComparison.Ordinal))
        {
            foreach (var (nid, pin) in latestRun.NodePins)
            {
                if (pin.Outputs is { Count: > 0 })
                    seeded[nid] = pin.Outputs;
            }
        }

        foreach (var (nid, pin) in _editorTestPins)
        {
            if (pin.Outputs is { Count: > 0 })
                seeded[nid] = pin.Outputs;
        }

        return seeded.Count > 0 ? seeded : null;
    }
}
