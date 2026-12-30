using AetherFlow.Core.Model;
using AetherFlow.Core.Storage;

namespace AetherFlow.Plugin.UI;

public sealed partial class RunnerHudWindow
{
    private const string TemplatesPopupId = "###afTemplatesPopup";
    private const string ImportPackPopupId = "###afImportPackPopup";

    private sealed class BundleResolutionState
    {
        public required string OriginalId { get; init; }
        public required bool IsRoot { get; init; }
        public required string Name { get; init; }
        public string TargetId = string.Empty;
        public bool Overwrite;
        public bool Skip;
    }

    private bool _openTemplatesPopup;
    private bool _openImportPackPopup;
    private string _importPackJsonBuffer = string.Empty;
    private bool _importPackOverwrite;
    private string? _importPackError;
    private string _templateSearch = string.Empty;
    private string _templateCategoryFilter = "All";
    private IReadOnlyList<WorkflowTemplateSummary>? _cachedTemplateSummaries;

    private string _importTargetId = string.Empty;
    private WorkflowImportPreflight? _importPreflight;
    private string? _importPreflightError;
    private bool _sanitizeForSharing;
    private readonly List<BundleResolutionState> _bundleResolutions = [];

    private void DrawImportPackPopup()
    {
        if (_openImportPackPopup)
        {
            _openImportPackPopup = false;
            _importPackError = null;
            ImGui.OpenPopup(ImportPackPopupId);
        }

        if (!ImGui.BeginPopup(ImportPackPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, T("ext.importPackTitle"));
        ImGui.TextWrapped(T("ext.importPackHint"));
        ImGui.Spacing();

        if (ImGui.Button("Paste Clipboard###impPackPaste"))
        {
            _importPackJsonBuffer = ImGui.GetClipboardText() ?? string.Empty;
            _importPackError = null;
        }
        ImGui.InputTextMultiline("###impPackBuf", ref _importPackJsonBuffer, 400_000, UiTheme.Scale(500f, 180f));
        ImGui.Checkbox($"{T("ext.overwriteExistingPack")}###impPackOver", ref _importPackOverwrite);

        if (!string.IsNullOrEmpty(_importPackError))
            ImGui.TextColored(UiTheme.ErrorColor, _importPackError);

        ImGui.Spacing();
        if (UiTheme.DrawAccentButton($"{T("ext.importPackButton")}###impPackDo"))
        {
            if (_extensionHost is null)
            {
                _importPackError = "Extension host is not available.";
            }
            else if (string.IsNullOrWhiteSpace(_importPackJsonBuffer))
            {
                _importPackError = "Pack JSON cannot be empty.";
            }
            else
            {
                var host = _extensionHost;
                var raw = _importPackJsonBuffer;
                var overwrite = _importPackOverwrite;
                RunBackgroundIo(() =>
                {
                    var res = host.ImportPackJson(raw, overwrite);
                    return $"Imported pack '{res.Name}' ({res.FileName}).";
                });
                _importPackJsonBuffer = string.Empty;
                _importPackError = null;
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button($"{T("common.cancel")}###impPackCancel"))
        {
            _importPackError = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void DrawTemplatesPopup()
    {
        if (_openTemplatesPopup)
        {
            _openTemplatesPopup = false;
            _templateSearch = string.Empty;
            _templateCategoryFilter = "All";
            _cachedTemplateSummaries ??= WorkflowTemplates.GetSummaries();
            ImGui.OpenPopup(TemplatesPopupId);
        }

        if (!ImGui.BeginPopup(TemplatesPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, T("tpl.galleryTitle"));
        ImGui.TextDisabled(T("tpl.gallerySubtitle"));
        ImGui.Spacing();

        var summaries = _cachedTemplateSummaries ??= WorkflowTemplates.GetSummaries();

        // Category filter strip
        DrawTemplateCategoryButton("All");
        var seenCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < summaries.Count; i++)
        {
            var cat = summaries[i].Category;
            if (string.IsNullOrWhiteSpace(cat) || !seenCategories.Add(cat))
                continue;
            ImGui.SameLine();
            DrawTemplateCategoryButton(cat);
        }

        ImGui.SetNextItemWidth(UiTheme.Scale(440f));
        ImGui.InputTextWithHint("###tplSearch", T("tpl.searchPlaceholder"), ref _templateSearch, 96);
        ImGui.Separator();

        var q = _templateSearch.Trim();

        if (ImGui.BeginChild("###tplScroll", UiTheme.Scale(500f, 320f), false))
        {
            var shown = 0;
            for (var i = 0; i < summaries.Count; i++)
            {
                var tpl = summaries[i];
                if (!string.Equals(_templateCategoryFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tpl.Category, _templateCategoryFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (q.Length > 0 &&
                    !tpl.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !tpl.Id.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !tpl.Category.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !tpl.Description.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !tpl.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                shown++;
                ImGui.PushID(tpl.Id);
                ImGui.TextColored(UiTheme.InfoAccentColor, tpl.Name);
                ImGui.SameLine();
                ImGui.TextDisabled($"[{tpl.Category}] • {tpl.NodeCount} nodes, {tpl.EdgeCount} wires");
                ImGui.TextWrapped(tpl.Description);
                if (tpl.Tags.Count > 0)
                    ImGui.TextDisabled("Tags: " + string.Join(", ", tpl.Tags.Select(static t => "#" + t)));

                if (UiTheme.DrawAccentButton($"{T("tpl.useTemplate")}###tplUse"))
                {
                    var templateId = tpl.Id;
                    WorkflowGraph? created = null;
                    RunBackgroundIo(() =>
                    {
                        created = _repository.InstantiateTemplate(templateId);
                        return $"Created workflow '{created.Name}' ({created.Id}) from template.";
                    }, onSuccessUi: () =>
                    {
                        if (created is not null)
                            RequestOpenWorkflowInEditor(created, switchToWorkflowsSection: true);
                    });
                    ImGui.CloseCurrentPopup();
                }

                ImGui.Separator();
                ImGui.PopID();
            }

            if (shown == 0)
                ImGui.TextDisabled(T("tpl.empty"));
        }
        ImGui.EndChild();

        if (ImGui.Button($"{T("common.close")}###tplClose"))
            ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }

    private void DrawTemplateCategoryButton(string category)
    {
        var active = string.Equals(_templateCategoryFilter, category, StringComparison.OrdinalIgnoreCase);
        var label = string.Equals(category, "All", StringComparison.OrdinalIgnoreCase) ? T("wf.all") : category;
        if (active ? UiTheme.DrawAccentButton($"{label}###tplCat_{category}") : ImGui.Button($"{label}###tplCat_{category}"))
            _templateCategoryFilter = category;
    }

    private void CopyWorkflowShareCodeAsync(string workflowId, bool sanitize = false, bool includeSubWorkflows = false)
    {
        string? exportedCode = null;
        RunBackgroundIo(() =>
        {
            exportedCode = includeSubWorkflows
                ? _repository.ExportBundleShareCode(workflowId, sanitize)
                : _repository.ExportShareCode(workflowId, sanitize);
            var label = includeSubWorkflows ? "AF1B Bundle" : "AF1 Share Code";
            return $"Copied {label} for '{workflowId}' ({exportedCode.Length} chars).";
        }, onSuccessUi: () =>
        {
            if (!string.IsNullOrEmpty(exportedCode))
                ImGui.SetClipboardText(exportedCode);
        });
    }

    private void RunImGuiImportPreflight()
    {
        _importPreflight = null;
        _importPreflightError = null;
        _bundleResolutions.Clear();

        if (!WorkflowShareCodec.TryDecodeAnyInput(_importJsonBuffer, out var decoded, out var bundle, out var format, out var error) ||
            (decoded is null && bundle is null))
        {
            _importPreflightError = error ?? "Failed to decode AF1/AF1B share code or workflow JSON.";
            return;
        }

        var workflows = Volatile.Read(ref _cachedWorkflows);
        var existingIds = workflows.Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolver = new SnapshotWorkflowResolver(workflows);

        // Lock-free cache-only item name lookup (zero disk/Lumina I/O on UI thread).
        Dictionary<uint, string>? itemNames = null;
        var itemIdSet = new HashSet<uint>();
        if (bundle is not null)
        {
            foreach (var wf in bundle.Workflows)
            {
                foreach (var id in WorkflowItemExtractor.ExtractItemIds(wf, _registry))
                    itemIdSet.Add(id);
            }
        }
        else if (decoded is not null)
        {
            foreach (var id in WorkflowItemExtractor.ExtractItemIds(decoded, _registry))
                itemIdSet.Add(id);
        }

        if (itemIdSet.Count > 0)
        {
            itemNames = new Dictionary<uint, string>();
            foreach (var id in itemIdSet)
            {
                if (_itemMetadataCache.TryGetCachedItemName(id, out var cachedName) && !string.IsNullOrWhiteSpace(cachedName))
                    itemNames[id] = cachedName;
            }
        }

        var loadedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_extensionHost is not null)
        {
            foreach (var ext in _extensionHost.ListExtensions())
            {
                if (!string.Equals(ext.Status, "Active", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var ns in ext.StateNamespaces)
                {
                    if (!string.IsNullOrWhiteSpace(ns))
                        loadedNamespaces.Add(ns);
                }
            }
        }
        var snapshotExtValues = _gateway.LatestSnapshot.ExtensionValues;
        if (snapshotExtValues is not null)
        {
            foreach (var ns in snapshotExtValues.Keys)
            {
                if (!string.IsNullOrWhiteSpace(ns))
                    loadedNamespaces.Add(ns);
            }
        }

        var preflight = bundle is not null
            ? WorkflowShareCodec.AnalyzeBundlePreflight(
                bundle,
                _registry,
                resolver,
                existingIds,
                itemNames,
                loadedNamespaces)
            : WorkflowShareCodec.AnalyzePreflight(
                decoded!,
                format,
                _registry,
                resolver,
                existingIds,
                itemNames,
                loadedNamespaces);

        _importPreflight = preflight;
        _importTargetId = preflight.SuggestedId;
        _importOverwrite = false;

        if (preflight.IsBundle && preflight.BundleWorkflows is not null)
        {
            foreach (var entry in preflight.BundleWorkflows)
            {
                _bundleResolutions.Add(new BundleResolutionState
                {
                    OriginalId = entry.OriginalId,
                    IsRoot = entry.IsRoot,
                    Name = entry.Name,
                    TargetId = entry.SuggestedId,
                    Overwrite = false,
                    Skip = false
                });
            }
        }
    }

    private bool DrawImportPreflightSummaryInImGui(WorkflowImportPreflight pf)
    {
        ImGui.Separator();
        ImGui.TextColored(UiTheme.SectionColor, $"{T("preflight.importTitle")}: {pf.Name}");
        ImGui.SameLine();
        UiTheme.DrawStatusPill(pf.CanRun ? UiTheme.ActiveGreenColor : UiTheme.ErrorColor, pf.CanRun ? T("preflight.runReady") : T("preflight.hasErrors"));
        var formatLabel = pf.Format switch
        {
            "bundle" => T("preflight.formatBundleCode"),
            "shareCode" => T("preflight.formatShareCode"),
            _ => T("preflight.formatRawJson")
        };
        ImGui.TextDisabled($"{T("preflight.format")}: {formatLabel}  •  {pf.NodeCount} nodes, {pf.EdgeCount} wires");
        if (!string.IsNullOrWhiteSpace(pf.Description))
            ImGui.TextWrapped(pf.Description);

        if (pf.RequiredPacks.Count > 0)
            ImGui.TextDisabled($"{T("preflight.requiredPacks")}: {string.Join(", ", pf.RequiredPacks)}");

        if (pf.MissingPacks.Count > 0)
            ImGui.TextColored(UiTheme.ErrorColor, $"{T("preflight.missingPacks")}: {string.Join(", ", pf.MissingPacks)}");

        if (pf.GhostNodeTypes.Count > 0)
            ImGui.TextColored(UiTheme.WarningColor, $"{T("preflight.ghostNodes")}: {string.Join(", ", pf.GhostNodeTypes)}");

        if (pf.ReferencedNpcIds.Count > 0)
            ImGui.TextDisabled($"Referenced NPC IDs: {string.Join(", ", pf.ReferencedNpcIds.Select(static id => $"#{id}"))}");

        if (pf.ReferencedItems.Count > 0)
        {
            var labels = pf.ReferencedItems.Select(static it =>
                string.IsNullOrWhiteSpace(it.Name) ? $"Item #{it.ItemId}" : $"{it.Name} (#{it.ItemId})");
            ImGui.TextDisabled($"Referenced Items: {string.Join(", ", labels)}");
        }

        if (pf.ReferencedSubWorkflowIds.Count > 0)
        {
            ImGui.TextDisabled($"{T("preflight.subWorkflowDeps")}: {string.Join(", ", pf.ReferencedSubWorkflowIds)}");
            if (pf.MissingSubWorkflowIds.Count > 0)
                ImGui.TextColored(UiTheme.WarningColor, $"Missing Child Workflows: {string.Join(", ", pf.MissingSubWorkflowIds)}");
        }

        if (pf.ExposedVariables.Count > 0)
        {
            var varSummary = string.Join(", ", pf.ExposedVariables.Select(static v =>
                $"{(string.IsNullOrWhiteSpace(v.Label) ? v.Name : v.Label)}={v.Default.AsString()}"));
            ImGui.TextDisabled($"{T("preflight.exposedVars")} ({pf.ExposedVariables.Count}): {varSummary}");
        }

        if (pf.TriggerCount > 0 || pf.HadTriggersEnabled)
        {
            var kinds = pf.TriggerKinds is { Count: > 0 } ? string.Join(", ", pf.TriggerKinds) : "none";
            ImGui.TextColored(UiTheme.WarningColor, $"{T("preflight.triggers")} ({pf.TriggerCount}): {kinds}");
            if (pf.HotkeyChords is { Count: > 0 })
                ImGui.TextColored(UiTheme.WarningColor, $"  Hotkeys: {string.Join(", ", pf.HotkeyChords)}");
            if (pf.HadTriggersEnabled)
                ImGui.TextColored(UiTheme.WarningColor, $"  {T("preflight.hadTriggersEnabled")}");
            if (pf.HasChatSenderFilter)
                ImGui.TextColored(UiTheme.WarningColor, $"  {T("preflight.hasChatSenderFilter")}");
            ImGui.TextDisabled($"  {T("preflight.triggersDisarmedNote")}");
        }

        if (pf.CodeNodeCount > 0)
        {
            ImGui.TextColored(UiTheme.WarningColor, $"{T("preflight.codeNodes")} ({pf.CodeNodeCount})");
            ImGui.TextWrapped(T("preflight.codeAuditWarning"));
            if (pf.CodeNodes is { Count: > 0 })
            {
                var shownScripts = Math.Min(pf.CodeNodes.Count, 4);
                for (var i = 0; i < shownScripts; i++)
                {
                    var cn = pf.CodeNodes[i];
                    var wfPrefix = string.IsNullOrWhiteSpace(cn.WorkflowId) ? string.Empty : $"[{cn.WorkflowId}] ";
                    var title = $"{wfPrefix}{(string.IsNullOrWhiteSpace(cn.Label) ? cn.NodeId : cn.Label)} ({cn.NodeId}) • {cn.ScriptLength} chars";
                    ImGui.TextDisabled(title);
                    ImGui.PushTextWrapPos(0f);
                    ImGui.TextUnformatted(cn.ScriptPreview);
                    ImGui.PopTextWrapPos();
                }
            }
        }

        if (pf.ValidationIssues.Count > 0)
        {
            var errs = pf.ValidationIssues.Count(static i => i.Severity == ValidationSeverity.Error);
            var warns = pf.ValidationIssues.Count - errs;
            ImGui.TextColored(errs > 0 ? UiTheme.ErrorColor : UiTheme.WarningColor,
                $"{T("console.validation")}: {errs} error(s), {warns} warning(s)");

            var shownIssues = Math.Min(pf.ValidationIssues.Count, 3);
            for (var i = 0; i < shownIssues; i++)
            {
                var iss = pf.ValidationIssues[i];
                ImGui.TextColored(
                    iss.Severity == ValidationSeverity.Error ? UiTheme.ErrorColor : UiTheme.WarningColor,
                    $"  [{iss.Severity}] {iss.Message}");
            }
        }

        ImGui.Spacing();
        var workflows = Volatile.Read(ref _cachedWorkflows);

        if (pf.IsBundle)
        {
            ImGui.TextColored(UiTheme.SectionColor, $"{T("preflight.bundleWorkflows")} ({_bundleResolutions.Count})");
            var anyBlockingConflict = false;
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < _bundleResolutions.Count; i++)
            {
                var item = _bundleResolutions[i];
                ImGui.PushID($"bres_{item.OriginalId}");
                UiTheme.DrawStatusPill(
                    item.IsRoot ? UiTheme.InfoAccentColor : UiTheme.SectionColor,
                    item.IsRoot ? T("preflight.rootBadge") : T("preflight.childBadge"));
                ImGui.SameLine();
                ImGui.TextUnformatted($"{item.Name} ({item.OriginalId})");

                ImGui.BeginDisabled(item.Skip);
                ImGui.SetNextItemWidth(UiTheme.Scale(220f));
                ImGui.InputText($"{T("preflight.targetWorkflowId")}###btgt", ref item.TargetId, 64);
                ImGui.EndDisabled();

                var trimmed = item.TargetId.Trim();
                var exists = !item.Skip && trimmed.Length > 0 &&
                    workflows.Any(w => string.Equals(w.Id, trimmed, StringComparison.OrdinalIgnoreCase));
                if (!exists)
                    item.Overwrite = false;

                if (!item.Skip)
                {
                    if (!WorkflowGraph.IsValidId(trimmed) || !seenTargets.Add(trimmed))
                        anyBlockingConflict = true;
                    if (exists && !item.Overwrite)
                        anyBlockingConflict = true;
                }

                if (exists)
                {
                    ImGui.SameLine();
                    ImGui.Checkbox($"{T("preflight.overwriteExisting")}###bov", ref item.Overwrite);
                }

                if (!item.IsRoot)
                {
                    ImGui.SameLine();
                    ImGui.Checkbox($"{T("preflight.skipExisting")}###bskip", ref item.Skip);
                }

                ImGui.Separator();
                ImGui.PopID();
            }

            return anyBlockingConflict;
        }

        ImGui.SetNextItemWidth(UiTheme.Scale(280f));
        ImGui.InputText($"{T("preflight.targetWorkflowId")}###impTargetId", ref _importTargetId, 64);

        var trimmedTarget = _importTargetId.Trim();
        var hasConflict = trimmedTarget.Length > 0 &&
            workflows.Any(w => string.Equals(w.Id, trimmedTarget, StringComparison.OrdinalIgnoreCase));

        if (!hasConflict)
            _importOverwrite = false;

        if (hasConflict)
        {
            ImGui.TextColored(UiTheme.WarningColor, $"{T("preflight.idCollision")}: '{trimmedTarget}'");
            ImGui.Checkbox($"{T("preflight.overwriteExisting")}###impOver", ref _importOverwrite);
        }

        return hasConflict;
    }
}
