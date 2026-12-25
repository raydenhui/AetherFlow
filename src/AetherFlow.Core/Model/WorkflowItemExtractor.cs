using System.Globalization;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Model;

public readonly record struct WatchedItemSpecEntry(
    uint ItemId,
    bool IsPinned,
    bool IsAutoDiscovered);

/// <summary>
/// Pure, offline-testable extractor that discovers FFXIV item IDs referenced by a workflow graph
/// (ItemPicker parameters, expression AST inventory calls, and template interpolations), normalizes
/// HQ offsets, and merges pinned + auto-discovered lists under the 64-item watch cap.
/// </summary>
public static class WorkflowItemExtractor
{
    public const int MaxWatchedItems = 64;
    public const uint HqItemIdOffset = 1_000_000;

    /// <summary>
    /// Normalizes FFXIV HQ item ID offsets (>= 1,000,000) down to the base Lumina Item row ID.
    /// Returns 0 when the ID is invalid and should be ignored.
    /// </summary>
    public static uint NormalizeItemId(uint itemId)
    {
        if (itemId == 0)
            return 0;

        return itemId >= HqItemIdOffset ? itemId % HqItemIdOffset : itemId;
    }

    public static uint NormalizeItemId(long rawItemId)
    {
        if (rawItemId <= 0 || rawItemId > uint.MaxValue)
            return 0;

        return NormalizeItemId((uint)rawItemId);
    }

    /// <summary>
    /// Normalizes, deduplicates (preserving first-seen order), drops zeros, and caps an item ID sequence.
    /// </summary>
    public static IReadOnlyList<uint> NormalizeItemIds(IEnumerable<uint>? itemIds, int maxCount = MaxWatchedItems)
    {
        if (itemIds is null || maxCount <= 0)
            return [];

        var seen = new HashSet<uint>();
        var result = new List<uint>();

        foreach (var raw in itemIds)
        {
            var id = NormalizeItemId(raw);
            if (id == 0 || !seen.Add(id))
                continue;

            result.Add(id);
            if (result.Count >= maxCount)
                break;
        }

        return result;
    }

    /// <summary>
    /// Combines pinned and auto-discovered item IDs into a deduplicated, normalized watch list
    /// capped at <paramref name="maxItems"/>, giving strict priority to pinned items.
    /// </summary>
    public static IReadOnlyList<WatchedItemSpecEntry> BuildWatchList(
        IReadOnlyCollection<uint>? pinnedIds,
        IReadOnlyCollection<uint>? autoDiscoveredIds,
        int maxItems = MaxWatchedItems)
    {
        if (maxItems <= 0)
            return [];

        var autoNormalized = NormalizeItemIds(autoDiscoveredIds, int.MaxValue);
        var autoSet = new HashSet<uint>(autoNormalized);
        var seen = new HashSet<uint>();
        var result = new List<WatchedItemSpecEntry>(Math.Min(maxItems, (pinnedIds?.Count ?? 0) + autoNormalized.Count));

        if (pinnedIds is not null)
        {
            foreach (var raw in pinnedIds)
            {
                var id = NormalizeItemId(raw);
                if (id == 0 || !seen.Add(id))
                    continue;

                result.Add(new WatchedItemSpecEntry(id, IsPinned: true, IsAutoDiscovered: autoSet.Contains(id)));
                if (result.Count >= maxItems)
                    return result;
            }
        }

        foreach (var id in autoNormalized)
        {
            if (!seen.Add(id))
                continue;

            result.Add(new WatchedItemSpecEntry(id, IsPinned: false, IsAutoDiscovered: true));
            if (result.Count >= maxItems)
                return result;
        }

        return result;
    }

    /// <summary>
    /// Scans a workflow graph for referenced item IDs in ItemPicker parameters, Expression parameters,
    /// and '{{ ... }}' templates, resolving static literals and 'vars.&lt;name&gt;' defaults.
    /// </summary>
    public static IReadOnlyList<uint> ExtractItemIds(
        WorkflowGraph? graph,
        INodeRegistry? registry,
        int maxCount = MaxWatchedItems)
    {
        if (graph is null || maxCount <= 0)
            return [];

        var seen = new HashSet<uint>();
        var ordered = new List<uint>();

        void AddRaw(long raw)
        {
            if (ordered.Count >= maxCount)
                return;

            var normalized = NormalizeItemId(raw);
            if (normalized != 0 && seen.Add(normalized))
                ordered.Add(normalized);
        }

        foreach (var node in graph.Nodes)
        {
            if (ordered.Count >= maxCount)
                break;

            NodeDefinition? def = null;
            if (registry is not null && registry.TryGet(node.Type, out var handler))
                def = handler.Definition;

            HashSet<string>? handledKeys = null;
            if (def is not null)
            {
                handledKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var param in def.Parameters)
                {
                    handledKeys.Add(param.Key);
                    var val = node.Config.TryGetValue(param.Key, out var configured)
                        ? configured
                        : param.DefaultValue;

                    if (param.FieldType == ParameterFieldType.ItemPicker)
                    {
                        ExtractFromItemPickerValue(val, graph.Variables, AddRaw);
                    }
                    else if (param.FieldType == ParameterFieldType.Expression)
                    {
                        if (val.Kind == WorkflowValueKind.String && !string.IsNullOrWhiteSpace(val.StringValue))
                        {
                            if (val.StringValue.Contains("{{", StringComparison.Ordinal))
                                ExpressionEvaluator.ExtractInventoryItemIdsFromTemplate(val.StringValue, graph.Variables, AddRaw);
                            else
                                ExpressionEvaluator.ExtractInventoryItemIds(val.StringValue, graph.Variables, AddRaw);
                        }
                    }
                    else if (val.Kind == WorkflowValueKind.String &&
                             val.StringValue is not null &&
                             val.StringValue.Contains("{{", StringComparison.Ordinal))
                    {
                        ExpressionEvaluator.ExtractInventoryItemIdsFromTemplate(val.StringValue, graph.Variables, AddRaw);
                    }
                }
            }

            foreach (var (key, val) in node.Config)
            {
                if (ordered.Count >= maxCount)
                    break;

                if (handledKeys is not null && handledKeys.Contains(key))
                    continue;

                if (val.Kind == WorkflowValueKind.String &&
                    val.StringValue is not null &&
                    val.StringValue.Contains("{{", StringComparison.Ordinal))
                {
                    ExpressionEvaluator.ExtractInventoryItemIdsFromTemplate(val.StringValue, graph.Variables, AddRaw);
                }
            }
        }

        return ordered;
    }

    private static void ExtractFromItemPickerValue(
        WorkflowValue value,
        IReadOnlyDictionary<string, WorkflowVariable> variables,
        Action<long> addRaw)
    {
        switch (value.Kind)
        {
            case WorkflowValueKind.Int:
                addRaw(value.IntValue);
                return;

            case WorkflowValueKind.Double:
                if (double.IsFinite(value.DoubleValue) &&
                    Math.Abs(value.DoubleValue - Math.Truncate(value.DoubleValue)) < 1e-9)
                {
                    addRaw((long)value.DoubleValue);
                }
                return;

            case WorkflowValueKind.String:
                var raw = value.StringValue;
                if (string.IsNullOrWhiteSpace(raw))
                    return;

                var trimmed = raw.Trim();
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    addRaw(parsed);
                    return;
                }

                if (trimmed.Contains("{{", StringComparison.Ordinal))
                {
                    if (ExpressionEvaluator.TryExtractSingleTemplateExpression(trimmed, out var singleExpr) &&
                        ExpressionEvaluator.TryResolveStaticItemId(singleExpr, variables, out var resolved))
                    {
                        addRaw(resolved);
                    }

                    ExpressionEvaluator.ExtractInventoryItemIdsFromTemplate(trimmed, variables, addRaw);
                }
                return;
        }
    }
}
