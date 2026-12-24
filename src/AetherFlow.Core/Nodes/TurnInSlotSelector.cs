namespace AetherFlow.Core.Nodes;

/// <summary>
/// Candidate inventory stack offered by FFXIV's AgentNpcTrade for a Request turn-in slot.
/// </summary>
public readonly record struct TurnInOptionCandidate(uint BaseItemId, bool IsHighQuality, int Quantity);

/// <summary>
/// Pure selection logic for picking the best inventory stack option when filling a Request turn-in slot.
/// </summary>
public static class TurnInSlotSelector
{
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
        var reqQty = Math.Max(1, requiredQuantity);
        var bestIdx = -1;
        TurnInOptionCandidate best = default;

        for (var i = 0; i < options.Length; i++)
        {
            var cand = options[i];
            if (cand.BaseItemId == 0 || cand.Quantity <= 0)
                continue;

            if (targetItemId > 0 && cand.BaseItemId != targetItemId)
                continue;

            if (hqOnly && !cand.IsHighQuality)
                continue;

            if (bestIdx < 0 || IsBetterCandidate(cand, best, hqOnly, reqQty))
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
        // Prefer stacks that can satisfy the full required quantity on their own.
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
