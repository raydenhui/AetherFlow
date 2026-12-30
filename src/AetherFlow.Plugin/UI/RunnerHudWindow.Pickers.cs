using System.Globalization;
using System.Text;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Plugin.UI;

public sealed partial class RunnerHudWindow
{
    private const string ItemPickerPopupId = "###afItemPickerPopup";
    private const string MenuPickerPopupId = "###afMenuPickerPopup";
    private const string LevePickerPopupId = "###afLevePickerPopup";

    // Deferred popup triggers paired with BeginPopup in Draw*Popup()
    private bool _openItemPickerPopup;
    private bool _openMenuPickerPopup;
    private bool _openLevePickerPopup;

    // Shared picker target state
    private string? _pickerNodeId;
    private string? _pickerParamKey;
    private string _pickerSearchQuery = string.Empty;

    // ItemPicker state (cached catalog query avoids per-frame 40k scans in Draw)
    private int _itemPickerTab; // 0 = In Inventory, 1 = All Items
    private bool _itemPickerLoading;
    private string? _itemPickerError;
    private IReadOnlyList<CapturedInventoryItem> _capturedInventoryItems = [];
    private string _lastItemPickerCatalogQuery = string.Empty;
    private bool _lastItemPickerCatalogReady;
    private IReadOnlyList<ItemSearchEntry> _cachedItemPickerMatches = [];

    // MenuPicker state
    private bool _menuPickerLoading;
    private string? _menuPickerError;
    private CapturedMenuInfo? _capturedMenuInfo;
    private bool _menuPickerAlsoSetFallback = true;

    // LevePicker state
    private bool _levePickerLoading;
    private string? _levePickerError;
    private IReadOnlyList<CapturedLeveEntry> _capturedLeves = [];
    private bool _levePickerAlsoSetTitle;

    private void DrawLivePickerPopups()
    {
        DrawItemPickerPopup();
        DrawMenuPickerPopup();
        DrawLevePickerPopup();
    }

    private void DrawLivePickerButtons(WorkflowNode node, ParameterDefinition p)
    {
        if (p.FieldType == ParameterFieldType.ItemPicker)
        {
            ImGui.SameLine();
            if (UiTheme.DrawAccentButton("Pick Item###pickItem"))
            {
                _pickerNodeId = node.Id;
                _pickerParamKey = p.Key;
                _pickerSearchQuery = string.Empty;
                _itemPickerTab = 0;
                _lastItemPickerCatalogQuery = string.Empty;
                _cachedItemPickerMatches = [];
                _openItemPickerPopup = true;
                RefreshCapturedInventoryAsync();
            }
        }
        else if (p.FieldType == ParameterFieldType.MenuPicker)
        {
            ImGui.SameLine();
            if (UiTheme.DrawAccentButton("Capture Menu###pickMenu"))
            {
                _pickerNodeId = node.Id;
                _pickerParamKey = p.Key;
                _pickerSearchQuery = string.Empty;
                _openMenuPickerPopup = true;
                RefreshCapturedMenuAsync();
            }
        }
        else if (p.FieldType == ParameterFieldType.LevePicker)
        {
            ImGui.SameLine();
            if (UiTheme.DrawAccentButton("Pick Leve###pickLeve"))
            {
                _pickerNodeId = node.Id;
                _pickerParamKey = p.Key;
                _pickerSearchQuery = string.Empty;
                _openLevePickerPopup = true;
                RefreshCapturedLevesAsync();
            }
        }
    }

    private void DrawLivePickerValueHint(ParameterDefinition p, string currentValue)
    {
        if (p.FieldType != ParameterFieldType.ItemPicker || string.IsNullOrWhiteSpace(currentValue))
            return;

        if (uint.TryParse(currentValue.Trim(), out var rawId) &&
            _itemMetadataCache.TryGetCachedItemName(rawId, out var name))
        {
            var baseId = WorkflowItemExtractor.NormalizeItemId(rawId);
            ImGui.TextDisabled($"Item: {name} (#{baseId})");
        }
    }

    private void DrawItemPickerPopup()
    {
        if (_openItemPickerPopup)
        {
            _openItemPickerPopup = false;
            ImGui.OpenPopup(ItemPickerPopupId);
        }

        if (!ImGui.BeginPopup(ItemPickerPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, "Pick Item");
        ImGui.SameLine();
        if (_itemPickerTab == 0
                ? UiTheme.DrawAccentButton("In Inventory###ipTabInv")
                : ImGui.SmallButton("In Inventory###ipTabInv"))
        {
            _itemPickerTab = 0;
            RefreshCapturedInventoryAsync();
        }
        ImGui.SameLine();
        if (_itemPickerTab == 1
                ? UiTheme.DrawAccentButton("All Items###ipTabAll")
                : ImGui.SmallButton("All Items###ipTabAll"))
        {
            _itemPickerTab = 1;
            _itemMetadataCache.WarmCatalogAsync();
        }
        if (_itemPickerTab == 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Refresh###ipRef"))
                RefreshCapturedInventoryAsync();
        }

        ImGui.SetNextItemWidth(UiTheme.Scale(340f));
        ImGui.InputTextWithHint("###ipSearch", "Filter by item name or ID...", ref _pickerSearchQuery, 96);
        ImGui.Separator();

        var q = _pickerSearchQuery.Trim();
        if (ImGui.BeginChild("###ipList", UiTheme.Scale(400f, 280f), false))
        {
            if (_itemPickerTab == 0)
            {
                if (_itemPickerLoading)
                {
                    ImGui.TextDisabled("Scanning player bags...");
                }
                else if (!string.IsNullOrEmpty(_itemPickerError))
                {
                    ImGui.TextColored(UiTheme.ErrorColor, _itemPickerError);
                }
                else if (_capturedInventoryItems.Count == 0)
                {
                    ImGui.TextDisabled("No items found in player inventory (or not logged in). Try the 'All Items' tab.");
                }
                else
                {
                    var shown = 0;
                    for (var i = 0; i < _capturedInventoryItems.Count; i++)
                    {
                        var item = _capturedInventoryItems[i];
                        if (q.Length > 0 &&
                            !item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !item.ItemId.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        shown++;
                        var label = $"{item.Name} (#{item.ItemId}) — HQ {item.HqCount} / NQ {item.NqCount}###ipInv_{item.ItemId}";
                        if (ImGui.Selectable(label))
                        {
                            ApplyPickedItem(item.ItemId, item.Name);
                            ImGui.CloseCurrentPopup();
                        }
                    }

                    if (shown == 0)
                        ImGui.TextDisabled($"No inventory items match \"{q}\".");
                }
            }
            else
            {
                if (q.Length == 0)
                {
                    ImGui.TextDisabled("Type an item name or ID to search the Lumina item catalog.");
                }
                else
                {
                    var catalogReady = _itemMetadataCache.IsCatalogReady;
                    if (!string.Equals(q, _lastItemPickerCatalogQuery, StringComparison.Ordinal) ||
                        catalogReady != _lastItemPickerCatalogReady)
                    {
                        _lastItemPickerCatalogQuery = q;
                        _lastItemPickerCatalogReady = catalogReady;
                        _cachedItemPickerMatches = _itemMetadataCache.SearchCached(q, 25);
                    }

                    if (_cachedItemPickerMatches.Count == 0)
                    {
                        ImGui.TextDisabled(!catalogReady
                            ? "Indexing Lumina item catalog in background..."
                            : $"No catalog items match \"{q}\".");
                    }
                    else
                    {
                        for (var i = 0; i < _cachedItemPickerMatches.Count; i++)
                        {
                            var entry = _cachedItemPickerMatches[i];
                            var hqSuffix = entry.CanBeHq ? " [HQ]" : string.Empty;
                            if (ImGui.Selectable($"{entry.Name} (#{entry.ItemId}){hqSuffix}###ipAll_{entry.ItemId}"))
                            {
                                ApplyPickedItem(entry.ItemId, entry.Name);
                                ImGui.CloseCurrentPopup();
                            }
                        }
                    }
                }
            }
        }
        ImGui.EndChild();

        ImGui.EndPopup();
    }

    private void DrawMenuPickerPopup()
    {
        if (_openMenuPickerPopup)
        {
            _openMenuPickerPopup = false;
            ImGui.OpenPopup(MenuPickerPopupId);
        }

        if (!ImGui.BeginPopup(MenuPickerPopupId))
            return;

        var title = _capturedMenuInfo is not null
            ? $"{T("picker.captureMenu")} ({_capturedMenuInfo.AddonName})"
            : T("picker.captureMenu");
        ImGui.TextColored(UiTheme.SectionColor, title);
        ImGui.SameLine();
        if (ImGui.SmallButton($"{T("common.refresh")}###mpRef"))
            RefreshCapturedMenuAsync();

        ImGui.Checkbox($"{T("picker.alsoSetFallback")}###mpSetIdx", ref _menuPickerAlsoSetFallback);
        ImGui.SetNextItemWidth(UiTheme.Scale(340f));
        ImGui.InputTextWithHint("###mpSearch", T("picker.searchPlaceholder"), ref _pickerSearchQuery, 96);
        ImGui.Separator();

        var q = _pickerSearchQuery.Trim();
        if (ImGui.BeginChild("###mpList", UiTheme.Scale(400f, 240f), false))
        {
            if (_menuPickerLoading)
            {
                ImGui.TextDisabled("Reading open SelectString / SelectIconString menu...");
            }
            else if (!string.IsNullOrEmpty(_menuPickerError))
            {
                ImGui.TextColored(UiTheme.ErrorColor, _menuPickerError);
            }
            else if (_capturedMenuInfo is null || _capturedMenuInfo.Entries.Count == 0)
            {
                ImGui.TextDisabled("No SelectString or SelectIconString window is currently open in FFXIV.");
            }
            else
            {
                var shown = 0;
                for (var i = 0; i < _capturedMenuInfo.Entries.Count; i++)
                {
                    var entry = _capturedMenuInfo.Entries[i];
                    if (q.Length > 0 && !entry.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;

                    shown++;
                    if (ImGui.Selectable($"[{entry.Index}] {entry.Text}###mpOpt_{entry.Index}"))
                    {
                        ApplyPickedMenuEntry(entry);
                        ImGui.CloseCurrentPopup();
                    }
                }

                if (shown == 0)
                    ImGui.TextDisabled($"No menu entries match \"{q}\".");
            }
        }
        ImGui.EndChild();

        ImGui.EndPopup();
    }

    private void DrawLevePickerPopup()
    {
        if (_openLevePickerPopup)
        {
            _openLevePickerPopup = false;
            ImGui.OpenPopup(LevePickerPopupId);
        }

        if (!ImGui.BeginPopup(LevePickerPopupId))
            return;

        ImGui.TextColored(UiTheme.SectionColor, T("picker.pickLeve"));
        ImGui.SameLine();
        if (ImGui.SmallButton($"{T("common.refresh")}###lpRef"))
            RefreshCapturedLevesAsync();

        ImGui.Checkbox($"{T("picker.alsoSetTitle")}###lpSetTitle", ref _levePickerAlsoSetTitle);
        ImGui.SetNextItemWidth(UiTheme.Scale(340f));
        ImGui.InputTextWithHint("###lpSearch", T("picker.searchPlaceholder"), ref _pickerSearchQuery, 96);
        ImGui.Separator();

        var q = _pickerSearchQuery.Trim();
        if (ImGui.BeginChild("###lpList", UiTheme.Scale(420f, 260f), false))
        {
            if (_levePickerLoading)
            {
                ImGui.TextDisabled("Capturing open GuildLeve & accepted leves...");
            }
            else if (!string.IsNullOrEmpty(_levePickerError))
            {
                ImGui.TextColored(UiTheme.ErrorColor, _levePickerError);
            }
            else if (_capturedLeves.Count == 0)
            {
                ImGui.TextDisabled("No open GuildLeve entries or accepted leves found. Open a Levemete window and click Refresh.");
            }
            else
            {
                var shown = 0;
                for (var i = 0; i < _capturedLeves.Count; i++)
                {
                    var leve = _capturedLeves[i];
                    if (q.Length > 0 &&
                        !leve.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !leve.LeveId.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    shown++;
                    var lvTag = leve.ClassJobLevel > 0 ? $"Lv.{leve.ClassJobLevel} " : string.Empty;
                    var accTag = leve.IsAccepted ? " [Accepted]" : string.Empty;
                    if (ImGui.Selectable($"{lvTag}{leve.Title} (#{leve.LeveId}){accTag}###lpOpt_{i}_{leve.LeveId}"))
                    {
                        ApplyPickedLeve(leve);
                        ImGui.CloseCurrentPopup();
                    }
                }

                if (shown == 0)
                    ImGui.TextDisabled($"No leves match \"{q}\".");
            }
        }
        ImGui.EndChild();

        ImGui.EndPopup();
    }

    private void ApplyPickedItem(uint rawItemId, string name)
    {
        if (_editingWorkflow is null || _pickerNodeId is null || _pickerParamKey is null)
            return;

        var baseId = WorkflowItemExtractor.NormalizeItemId(rawItemId);
        if (baseId == 0)
            return;

        SetEditingWorkflow(WorkflowGraphEditor.UpdateNodeParameter(
            _editingWorkflow,
            _pickerNodeId,
            _pickerParamKey,
            WorkflowValue.FromInt(baseId)));
        SetFeedback($"Selected item '{name}' (#{baseId}).", isError: false);
    }

    private void ApplyPickedMenuEntry(CapturedMenuEntry entry)
    {
        if (_editingWorkflow is null || _pickerNodeId is null || _pickerParamKey is null)
            return;

        var escaped = EscapeRegexLiteral(entry.Text);
        var next = WorkflowGraphEditor.UpdateNodeParameter(
            _editingWorkflow,
            _pickerNodeId,
            _pickerParamKey,
            WorkflowValue.FromString(escaped));

        // Auto-fill localePatterns[currentLang] so shared workflows remain locale-safe across client languages.
        var targetNode = next.Nodes.FirstOrDefault(n => string.Equals(n.Id, _pickerNodeId, StringComparison.Ordinal));
        var existingLocalePatterns = targetNode is not null &&
            targetNode.Config.TryGetValue("localePatterns", out var existingVal)
            ? existingVal.AsString()
            : string.Empty;
        var activeLang = !string.IsNullOrWhiteSpace(_gateway.LatestSnapshot.ClientLanguage)
            ? _gateway.LatestSnapshot.ClientLanguage
            : ResolvedLanguage;
        var updatedLocalePatterns = AetherFlow.Core.Nodes.SelectMenuNodeHandler.UpsertLocalePattern(
            existingLocalePatterns,
            activeLang,
            escaped);
        next = WorkflowGraphEditor.UpdateNodeParameter(
            next,
            _pickerNodeId,
            "localePatterns",
            WorkflowValue.FromString(updatedLocalePatterns));

        if (_menuPickerAlsoSetFallback)
        {
            next = WorkflowGraphEditor.UpdateNodeParameter(
                next,
                _pickerNodeId,
                "fallbackIndex",
                WorkflowValue.FromInt(entry.Index));
        }

        SetEditingWorkflow(next);
        SetFeedback($"Captured menu option [{entry.Index}] '{entry.Text}' ({activeLang}).", isError: false);
    }

    private void ApplyPickedLeve(CapturedLeveEntry leve)
    {
        if (_editingWorkflow is null || _pickerNodeId is null || _pickerParamKey is null)
            return;

        var next = WorkflowGraphEditor.UpdateNodeParameter(
            _editingWorkflow,
            _pickerNodeId,
            _pickerParamKey,
            WorkflowValue.FromInt(leve.LeveId));

        if (_levePickerAlsoSetTitle && !string.IsNullOrWhiteSpace(leve.Title))
        {
            next = WorkflowGraphEditor.UpdateNodeParameter(
                next,
                _pickerNodeId,
                "titleContains",
                WorkflowValue.FromString(leve.Title));
        }

        SetEditingWorkflow(next);
        SetFeedback($"Selected leve '{leve.Title}' (#{leve.LeveId}).", isError: false);
    }

    private void RefreshCapturedInventoryAsync()
    {
        _itemPickerLoading = true;
        _itemPickerError = null;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var items = await _gateway.CaptureInventoryItemsAsync(cts.Token).ConfigureAwait(false);
                PostUi(() =>
                {
                    _capturedInventoryItems = items;
                    _itemPickerLoading = false;
                });
            }
            catch (Exception ex)
            {
                PostUi(() =>
                {
                    _itemPickerError = ex.Message;
                    _itemPickerLoading = false;
                });
            }
        });
    }

    private void RefreshCapturedMenuAsync()
    {
        _menuPickerLoading = true;
        _menuPickerError = null;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var menu = await _gateway.CaptureOpenMenuAsync(cts.Token).ConfigureAwait(false);
                PostUi(() =>
                {
                    _capturedMenuInfo = menu;
                    _menuPickerLoading = false;
                });
            }
            catch (Exception ex)
            {
                PostUi(() =>
                {
                    _menuPickerError = ex.Message;
                    _menuPickerLoading = false;
                });
            }
        });
    }

    private void RefreshCapturedLevesAsync()
    {
        _levePickerLoading = true;
        _levePickerError = null;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var leves = await _gateway.CaptureOpenLevesAsync(cts.Token).ConfigureAwait(false);
                PostUi(() =>
                {
                    _capturedLeves = leves;
                    _levePickerLoading = false;
                });
            }
            catch (Exception ex)
            {
                PostUi(() =>
                {
                    _levePickerError = ex.Message;
                    _levePickerLoading = false;
                });
            }
        });
    }

    /// <summary>
    /// Escapes regex metacharacters while preserving Unicode / CJK characters untouched.
    /// </summary>
    internal static string EscapeRegexLiteral(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '.' or '*' or '+' or '?' or '^' or '$' or '{' or '}' or '(' or ')' or '|' or '[' or ']' or '\\')
                sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
