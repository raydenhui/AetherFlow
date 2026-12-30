using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace AetherFlow.Plugin.Game;

internal enum HandOverAttempt
{
    Failed,
    Submitted,
    NeedsNextFrameCheck
}

/// <summary>
/// Isolated unsafe FFXIVClientStructs adapter for filling and submitting Request / AgentNpcTrade turn-in slots.
/// Main-thread only; invoked strictly through ECommonsGameGateway's MainThreadMicroDispatcher.
/// </summary>
internal static unsafe class NpcTradeHandover
{
    public static bool TrySubmitReady(AtkUnitBase* requestAddon)
    {
        if (requestAddon == null)
            return false;

        var master = new AddonMaster.Request(requestAddon);
        if (!master.IsHandOverEnabled)
            return false;

        master.HandOver();
        return true;
    }

    public static HandOverAttempt FillAndTryHandOver(AtkUnitBase* requestAddon, uint normalizedItemId, bool hqOnly, int quantity)
    {
        if (requestAddon == null)
            return HandOverAttempt.Failed;

        var master = new AddonMaster.Request(requestAddon);
        // Only fast-path a pre-enabled Hand Over button when the caller did not constrain itemId or HQ.
        if (master.IsHandOverEnabled && normalizedItemId == 0 && !hqOnly)
        {
            master.HandOver();
            return HandOverAttempt.Submitted;
        }

        var uiState = UIState.Instance();
        var agent = AgentNpcTrade.Instance();
        if (uiState == null || agent == null || !agent->IsAgentActive())
            return HandOverAttempt.Failed;

        var npcTrade = &uiState->NpcTrade;
        if (npcTrade->Requests.Count == 0 || !npcTrade->CanSatisfyRequests())
            return HandOverAttempt.Failed;

        var res = new AtkValue();
        Span<AtkValue> param = stackalloc AtkValue[4];
        Span<TurnInOptionCandidate> candidateBuffer = stackalloc TurnInOptionCandidate[140];
        Span<int> plannedIndices = stackalloc int[TurnInSlotSelector.DefaultMaxPicksPerSlot];
        fixed (AtkValue* paramPtr = param)
        {
            // Clear any stale open slot popup before filling slots from scratch.
            if (agent->SelectedTurnInSlot >= 0)
            {
                param[0].SetInt(-1);
                agent->ReceiveEvent(&res, paramPtr, 4, 1);
            }

            var slotCount = npcTrade->Requests.Count;
            for (ushort slot = 0; slot < slotCount; slot++)
            {
                var req = npcTrade->Requests.Items[slot];
                var reqBaseItemId = WorkflowItemExtractor.NormalizeItemId(req.ItemId);
                var effectiveItemId = normalizedItemId > 0 && (slotCount == 1 || reqBaseItemId == normalizedItemId)
                    ? normalizedItemId
                    : reqBaseItemId;
                var effectiveHqOnly = hqOnly || req.WantHQ;
                var effectiveQty = normalizedItemId > 0 && reqBaseItemId == normalizedItemId
                    ? Math.Max(req.RequiredQuantity, quantity)
                    : Math.Max(1, req.RequiredQuantity);

                agent->SelectTurnInSlot(slot);
                if (agent->SelectedTurnInSlot != slot || agent->SelectedTurnInSlotItemOptions <= 0)
                    return HandOverAttempt.Failed;

                var candidates = ReadTurnInCandidates(agent, candidateBuffer);
                var plan = TurnInSlotSelector.PlanSlotSelections(
                    candidates,
                    effectiveItemId,
                    effectiveHqOnly,
                    effectiveQty,
                    plannedIndices);
                if (!plan.CanSatisfy)
                {
                    param[0].SetInt(-1);
                    agent->ReceiveEvent(&res, paramPtr, 4, 1);
                    return HandOverAttempt.Failed;
                }

                var remaining = Math.Max(1, effectiveQty);
                var picks = 0;
                while (remaining > 0 && picks < TurnInSlotSelector.DefaultMaxPicksPerSlot)
                {
                    if (picks > 0)
                    {
                        agent->SelectTurnInSlot(slot);
                        if (agent->SelectedTurnInSlot != slot || agent->SelectedTurnInSlotItemOptions <= 0)
                            return HandOverAttempt.Failed;
                        candidates = ReadTurnInCandidates(agent, candidateBuffer);
                    }

                    var chosenIndex = TurnInSlotSelector.SelectBestOptionIndex(
                        candidates,
                        effectiveItemId,
                        effectiveHqOnly,
                        remaining);
                    if (chosenIndex < 0)
                    {
                        param[0].SetInt(-1);
                        agent->ReceiveEvent(&res, paramPtr, 4, 1);
                        return HandOverAttempt.Failed;
                    }

                    var chosenQty = candidates[chosenIndex].Quantity;
                    param[0].SetInt(0);
                    param[1].SetInt(chosenIndex);
                    agent->ReceiveEvent(&res, paramPtr, 4, 1);
                    remaining -= chosenQty;
                    picks++;
                }

                if (remaining > 0)
                    return HandOverAttempt.Failed;
            }

            if (master.IsHandOverEnabled)
            {
                master.HandOver();
                return HandOverAttempt.Submitted;
            }

            // Do not blindly force-close Request; re-check IsHandOverEnabled on the next frame off-thread.
            return HandOverAttempt.NeedsNextFrameCheck;
        }
    }

    private static Span<TurnInOptionCandidate> ReadTurnInCandidates(
        AgentNpcTrade* agent,
        Span<TurnInOptionCandidate> candidateBuffer)
    {
        var optCount = Math.Min(
            Math.Min((int)agent->SelectedTurnInSlotItemOptions, agent->SelectedTurnInSlotItemOptionValues.Length),
            candidateBuffer.Length);

        var candidates = candidateBuffer[..optCount];
        candidates.Clear();
        for (var opt = 0; opt < optCount; opt++)
        {
            var invItem = agent->SelectedTurnInSlotItemOptionValues[opt].Value;
            if (invItem == null)
                continue;

            candidates[opt] = new TurnInOptionCandidate(
                BaseItemId: WorkflowItemExtractor.NormalizeItemId(invItem->GetBaseItemId()),
                IsHighQuality: invItem->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                Quantity: invItem->Quantity);
        }

        return candidates;
    }
}
