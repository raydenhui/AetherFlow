using AetherFlow.Core.Model;

namespace AetherFlow.Core.Nodes;

/// <summary>
/// Candidate inventory stack offered by FFXIV's AgentNpcTrade for a Request turn-in slot.
/// </summary>
public readonly record struct TurnInOptionCandidate(uint BaseItemId, bool IsHighQuality, int Quantity);

/// <summary>
/// Summary of a planned single- or multi-stack selection for one Request turn-in slot.
/// </summary>
public readonly record struct TurnInSlotPlan(bool CanSatisfy, int TotalQuantity, int PickCount);

/// <summary>
/// Pure selection logic for picking the best inventory stack option(s) when filling a Request turn-in slot.
/// </summary>
public static class TurnInSlotSelector
{
    public const int DefaultMaxPicksPerSlot = 8;

    /// <summary>
    /// Selects the best 0-based option index matching <paramref name="targetItemId"/> and <paramref name="hqOnly"/>,
    /// or returns -1 if no candidate satisfies the criteria.
    /// </summary>
    public static int SelectBestOptionIndex(
        ReadOnlySpan<TurnInOptionCandidate> options,
        uint targetItemId,
        bool hqOnly,
        int requiredQuantity)
    {
        var normalizedTarget = WorkflowItemExtractor.NormalizeItemId(targetItemId);
        var reqQty = Math.Max(1, requiredQuantity);
        return SelectBestUnusedIndex(options, [], normalizedTarget, hqOnly, reqQty);
    }

    /// <summary>
    /// Plans up to <paramref name="maxPicks"/> distinct inventory stacks to satisfy <paramref name="requiredQuantity"/>
    /// across partial stacks without modifying game state.
    /// </summary>
    public static TurnInSlotPlan PlanSlotSelections(
        ReadOnlySpan<TurnInOptionCandidate> options,
        uint targetItemId,
        bool hqOnly,
        int requiredQuantity,
        Span<int> selectedIndices,
        int maxPicks = DefaultMaxPicksPerSlot)
    {
        var normalizedTarget = WorkflowItemExtractor.NormalizeItemId(targetItemId);
        var remaining = Math.Max(1, requiredQuantity);
        var pickLimit = Math.Min(Math.Max(0, maxPicks), selectedIndices.Length);
        if (options.Length == 0 || pickLimit == 0)
            return new TurnInSlotPlan(CanSatisfy: false, TotalQuantity: 0, PickCount: 0);

        Span<bool> used = options.Length <= 256
            ? stackalloc bool[options.Length]
            : new bool[options.Length];
        used.Clear();

        var pickCount = 0;
        var totalQty = 0;
        while (remaining > 0 && pickCount < pickLimit)
        {
            var chosen = SelectBestUnusedIndex(options, used, normalizedTarget, hqOnly, remaining);
            if (chosen < 0)
                break;

            used[chosen] = true;
            selectedIndices[pickCount++] = chosen;
            var qty = options[chosen].Quantity;
            totalQty += qty;
            remaining -= qty;
        }

        return new TurnInSlotPlan(CanSatisfy: remaining <= 0, TotalQuantity: totalQty, PickCount: pickCount);
    }

    private static int SelectBestUnusedIndex(
        ReadOnlySpan<TurnInOptionCandidate> options,
        ReadOnlySpan<bool> used,
        uint normalizedTargetItemId,
        bool hqOnly,
        int requiredQuantity)
    {
        var bestIdx = -1;
        TurnInOptionCandidate best = default;

        for (var i = 0; i < options.Length; i++)
        {
            if (i < used.Length && used[i])
                continue;

            var cand = options[i];
            if (cand.BaseItemId == 0 || cand.Quantity <= 0)
                continue;

            var candBaseId = WorkflowItemExtractor.NormalizeItemId(cand.BaseItemId);
            if (normalizedTargetItemId > 0 && candBaseId != normalizedTargetItemId)
                continue;

            if (hqOnly && !cand.IsHighQuality)
                continue;

            if (bestIdx < 0 || IsBetterCandidate(cand, best, hqOnly, requiredQuantity))
            {
                bestIdx = i;
                best = cand;
            }
        }

        return bestIdx;
    }

    private static bool IsBetterCandidate(
        TurnInOptionCandidate candidate,
        TurnInOptionCandidate currentBest,
        bool hqOnly,
        int requiredQuantity)
    {
        // Prefer stacks that can satisfy the full remaining quantity on their own.
        var candMeetsQty = candidate.Quantity >= requiredQuantity;
        var bestMeetsQty = currentBest.Quantity >= requiredQuantity;
        if (candMeetsQty != bestMeetsQty)
            return candMeetsQty;

        // When NQ is allowed, prefer NQ over HQ so workflows do not burn HQ items unnecessarily.
        if (!hqOnly && candidate.IsHighQuality != currentBest.IsHighQuality)
            return !candidate.IsHighQuality;

        // Otherwise prefer larger stacks for stability across repeated turn-ins.
        return candidate.Quantity > currentBest.Quantity;
    }
}
