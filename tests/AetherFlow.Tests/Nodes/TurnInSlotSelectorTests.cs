using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class TurnInSlotSelectorTests
{
    [Fact]
    public void SelectBestOptionIndex_ReturnsMinusOne_WhenOptionsEmpty()
    {
        Assert.Equal(-1, TurnInSlotSelector.SelectBestOptionIndex([], targetItemId: 36060, hqOnly: true, requiredQuantity: 3));
    }

    [Fact]
    public void SelectBestOptionIndex_PicksHqOption_WhenHqOnlyTrue()
    {
        TurnInOptionCandidate[] options =
        [
            new(36060, IsHighQuality: false, Quantity: 20),
            new(36060, IsHighQuality: true, Quantity: 6)
        ];

        var idx = TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: true, requiredQuantity: 3);
        Assert.Equal(1, idx);
    }

    [Fact]
    public void SelectBestOptionIndex_ReturnsMinusOne_WhenHqOnlyTrueAndOnlyNqAvailable()
    {
        TurnInOptionCandidate[] options =
        [
            new(36060, IsHighQuality: false, Quantity: 99)
        ];

        var idx = TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: true, requiredQuantity: 3);
        Assert.Equal(-1, idx);
    }

    [Fact]
    public void SelectBestOptionIndex_PrefersNqOverHq_WhenHqOnlyFalseAndBothMeetQuantity()
    {
        TurnInOptionCandidate[] options =
        [
            new(36060, IsHighQuality: true, Quantity: 50),
            new(36060, IsHighQuality: false, Quantity: 10)
        ];

        var idx = TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: false, requiredQuantity: 3);
        Assert.Equal(1, idx);
    }

    [Fact]
    public void SelectBestOptionIndex_FallsBackToHq_WhenHqOnlyFalseAndOnlyHqMeetsQuantity()
    {
        TurnInOptionCandidate[] options =
        [
            new(36060, IsHighQuality: false, Quantity: 1),
            new(36060, IsHighQuality: true, Quantity: 5)
        ];

        var idx = TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: false, requiredQuantity: 3);
        Assert.Equal(1, idx);
    }

    [Fact]
    public void SelectBestOptionIndex_FiltersByTargetItemId_WhenSpecified()
    {
        TurnInOptionCandidate[] options =
        [
            new(11111, IsHighQuality: true, Quantity: 99),
            new(36060, IsHighQuality: true, Quantity: 3)
        ];

        Assert.Equal(1, TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: true, requiredQuantity: 3));
        Assert.Equal(-1, TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 99999, hqOnly: false, requiredQuantity: 1));
    }

    [Fact]
    public void SelectBestOptionIndex_AcceptsAnyItem_WhenTargetItemIdIsZero()
    {
        TurnInOptionCandidate[] options =
        [
            new(0, IsHighQuality: true, Quantity: 10),
            new(36060, IsHighQuality: true, Quantity: 3)
        ];

        Assert.Equal(1, TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 0, hqOnly: true, requiredQuantity: 3));
    }

    [Fact]
    public void SelectBestOptionIndex_PrefersLargerStack_WhenQualityAndThresholdMatch()
    {
        TurnInOptionCandidate[] options =
        [
            new(36060, IsHighQuality: true, Quantity: 3),
            new(36060, IsHighQuality: true, Quantity: 42),
            new(36060, IsHighQuality: true, Quantity: 12)
        ];

        Assert.Equal(1, TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 36060, hqOnly: true, requiredQuantity: 3));
    }

    [Fact]
    public async Task HandOverItemNodeHandler_FaultsWithClearInventoryMessage_WhenInsufficientItems()
    {
        var gw = new FakeGameGateway();
        var clock = new ManualTimeProvider();
        gw.OpenAddon("Request");
        gw.SetItemCount(36060, hq: true, count: 2);

        var handler = new HandOverItemNodeHandler();
        var node = new WorkflowNode
        {
            Id = "ho_short",
            Type = "game.handOverItem",
            Config = new()
            {
                ["itemId"] = WorkflowValue.FromInt(36060),
                ["hqOnly"] = WorkflowValue.FromBool(true),
                ["quantity"] = WorkflowValue.FromInt(3),
                ["settleMs"] = WorkflowValue.FromInt(50)
            }
        };

        var ctx = new NodeExecutionContext(
            node,
            gw,
            new ExpressionEvaluator(),
            clock,
            new Dictionary<string, WorkflowValue>(),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(),
            new Dictionary<string, int>(),
            (_, _, _) => { });

        var res = await handler.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal("HANDOVER_FAILED", res.ErrorCode);
        Assert.Contains("36060", res.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("need 3", res.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("have 2", res.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, gw.HandOverCalls);
    }

    [Fact]
    public async Task HandOverItemNodeHandler_AllowsItemIdZero_ForGenericRequestHandover()
    {
        var gw = new FakeGameGateway();
        var clock = new ManualTimeProvider();
        gw.OpenAddon("Request");
        gw.SetItemCount(0, hq: true, count: 1);

        var handler = new HandOverItemNodeHandler();
        var node = new WorkflowNode
        {
            Id = "ho_any",
            Type = "game.handOverItem",
            Config = new()
            {
                ["itemId"] = WorkflowValue.FromInt(0),
                ["hqOnly"] = WorkflowValue.FromBool(true),
                ["quantity"] = WorkflowValue.FromInt(1),
                ["settleMs"] = WorkflowValue.FromInt(50)
            }
        };

        var ctx = new NodeExecutionContext(
            node,
            gw,
            new ExpressionEvaluator(),
            clock,
            new Dictionary<string, WorkflowValue>(),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(),
            new Dictionary<string, int>(),
            (_, _, _) => { });

        var task = handler.ExecuteAsync(ctx, CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        var res = await task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(res.ErrorCode);
        Assert.Equal("exec.out", res.ExecOutPort);
        Assert.Equal(1, gw.HandOverCalls);
    }

    [Fact]
    public void PlanSlotSelections_SplitsPartialStacks_ToSatisfyRequiredQuantity()
    {
        TurnInOptionCandidate[] options =
        [
            new(36116, IsHighQuality: true, Quantity: 2),
            new(36116, IsHighQuality: true, Quantity: 2)
        ];
        Span<int> indices = stackalloc int[8];

        var plan = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: true, requiredQuantity: 3, indices);
        Assert.True(plan.CanSatisfy);
        Assert.Equal(2, plan.PickCount);
        Assert.Equal(4, plan.TotalQuantity);
    }

    [Fact]
    public void PlanSlotSelections_PrefersNqBeforeHq_WhenHqOnlyFalse()
    {
        TurnInOptionCandidate[] options =
        [
            new(36116, IsHighQuality: true, Quantity: 2),
            new(36116, IsHighQuality: false, Quantity: 2),
            new(36116, IsHighQuality: false, Quantity: 1)
        ];
        Span<int> indices = stackalloc int[8];

        var plan = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: false, requiredQuantity: 3, indices);
        Assert.True(plan.CanSatisfy);
        Assert.Equal(2, plan.PickCount);
        Assert.Equal(1, indices[0]);
        Assert.Equal(2, indices[1]);
    }

    [Fact]
    public void PlanSlotSelections_RefusesHqOnly_WhenHqTotalInsufficient()
    {
        TurnInOptionCandidate[] options =
        [
            new(36116, IsHighQuality: true, Quantity: 2),
            new(36116, IsHighQuality: false, Quantity: 50)
        ];
        Span<int> indices = stackalloc int[8];

        var plan = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: true, requiredQuantity: 3, indices);
        Assert.False(plan.CanSatisfy);
        Assert.Equal(1, plan.PickCount);
        Assert.Equal(2, plan.TotalQuantity);
    }

    [Fact]
    public void SelectAndPlan_NormalizeHqOffsetItemIds()
    {
        TurnInOptionCandidate[] options =
        [
            new(36116, IsHighQuality: true, Quantity: 3)
        ];
        Span<int> indices = stackalloc int[4];

        Assert.Equal(0, TurnInSlotSelector.SelectBestOptionIndex(options, targetItemId: 1_036_116, hqOnly: true, requiredQuantity: 3));
        var plan = TurnInSlotSelector.PlanSlotSelections(options, targetItemId: 1_036_116, hqOnly: true, requiredQuantity: 3, indices);
        Assert.True(plan.CanSatisfy);
        Assert.Equal(1, plan.PickCount);
    }

    [Fact]
    public void PlanSlotSelections_EnforcesMaxPicksCap()
    {
        TurnInOptionCandidate[] options = Enumerable.Range(0, 10)
            .Select(_ => new TurnInOptionCandidate(36116, IsHighQuality: true, Quantity: 1))
            .ToArray();
        Span<int> indices = stackalloc int[10];

        var plan = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: true, requiredQuantity: 9, indices, maxPicks: TurnInSlotSelector.DefaultMaxPicksPerSlot);
        Assert.False(plan.CanSatisfy);
        Assert.Equal(TurnInSlotSelector.DefaultMaxPicksPerSlot, plan.PickCount);
        Assert.Equal(TurnInSlotSelector.DefaultMaxPicksPerSlot, plan.TotalQuantity);
    }
}
