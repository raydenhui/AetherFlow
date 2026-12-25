using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowItemExtractorTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(2u, 2u)]
    [InlineData(36116u, 36116u)]
    [InlineData(1_000_000u, 0u)]
    [InlineData(1_036_116u, 36116u)]
    [InlineData(1_000_002u, 2u)]
    [InlineData(2_036_116u, 36116u)]
    public void NormalizeItemId_StripsHqOffsetAndDropsZero(uint raw, uint expected)
    {
        Assert.Equal(expected, WorkflowItemExtractor.NormalizeItemId(raw));
    }

    [Theory]
    [InlineData(-5L, 0u)]
    [InlineData(0L, 0u)]
    [InlineData(36116L, 36116u)]
    [InlineData(1_036_116L, 36116u)]
    [InlineData(5_000_000_000L, 0u)]
    public void NormalizeItemIdLong_RejectsNegativeAndOverflow(long raw, uint expected)
    {
        Assert.Equal(expected, WorkflowItemExtractor.NormalizeItemId(raw));
    }

    [Fact]
    public void ExtractItemIds_ReadsItemPickerLiteralsAndVariableTemplates()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-picker",
            Name = "Picker Test",
            Variables =
            {
                ["turnInItemId"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(36116) },
                ["hqOffsetVar"] = new WorkflowVariable { Type = "string", Default = WorkflowValue.FromString("1036117") },
                ["bareVar"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(19904) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n0", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n1",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromInt(2) }
                },
                new WorkflowNode
                {
                    Id = "n2",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromString("{{ vars.turnInItemId }}") }
                },
                new WorkflowNode
                {
                    Id = "n3",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromString("{{ $vars.hqOffsetVar }}") }
                },
                new WorkflowNode
                {
                    Id = "n4",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromString("{{ bareVar }}") }
                },
                new WorkflowNode
                {
                    Id = "n5",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromInt(0) }
                }
            ]
        };

        var ids = WorkflowItemExtractor.ExtractItemIds(wf, _registry);
        Assert.Equal([2u, 36116u, 36117u, 19904u], ids);
    }

    [Fact]
    public void ExtractItemIds_WalksExpressionAstForAllInventoryFunctionsAndTemplates()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-expr",
            Name = "Expr Test",
            Variables =
            {
                ["crystalId"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(10) },
                ["matId"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(1_000_020) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n0", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString(
                            "itemCount(36116, true) >= 3 && inventory.count(1036117) > 0 && inventory.nq(vars.crystalId) >= 1")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_while",
                    Type = "core.while",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString(
                            "min(inventory.hq(vars[\"matId\"]), inventory.has(19904, 1, false) ? 1 : 0) > 0 || inventory.has(19904, 2)")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_wait",
                    Type = "core.waitUntil",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString("inventory.hq(555) >= 1 && inventory.has(666, 2, true)")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config =
                    {
                        // Real interpolation extracts 777, while string literal and escaped \{{ must be ignored.
                        ["message"] = WorkflowValue.FromString(
                            "Holding {{ inventory.count(777, true) }} and literal \"itemCount(888)\" and \\{{ itemCount(999) }}")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Config =
                    {
                        ["expression"] = WorkflowValue.FromString("len(\"itemCount(12345)\") + itemCount(36116)")
                    }
                }
            ]
        };

        var ids = WorkflowItemExtractor.ExtractItemIds(wf, _registry);

        Assert.Equal([36116u, 36117u, 10u, 555u, 666u, 777u], ids);
        Assert.DoesNotContain(888u, ids);
        Assert.DoesNotContain(999u, ids);
        Assert.DoesNotContain(12345u, ids);
    }

    [Fact]
    public void ExtractItemIds_ResolvesBracketIndexAndValidNestedExpressions()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-nested",
            Name = "Nested Expr",
            Variables =
            {
                ["matId"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(1_000_020) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n0", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n1",
                    Type = "core.while",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString("min(inventory.hq(vars[\"matId\"]), itemCount(+42)) > 0 && inventory.has(19904, 2, true)")
                    }
                }
            ]
        };

        var ids = WorkflowItemExtractor.ExtractItemIds(wf, _registry);
        Assert.Equal([20u, 42u, 19904u], ids);
    }

    [Fact]
    public void ExtractItemIds_ToleratesMalformedDraftExpressionsWithoutThrowing()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-draft",
            Name = "Draft",
            Nodes =
            [
                new WorkflowNode { Id = "n0", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_bad",
                    Type = "core.if",
                    Config = { ["condition"] = WorkflowValue.FromString("inventory.count(36116, &&&&") }
                },
                new WorkflowNode
                {
                    Id = "n_good",
                    Type = "core.if",
                    Config = { ["condition"] = WorkflowValue.FromString("inventory.count(36116, true) >= 1") }
                }
            ]
        };

        var ids = WorkflowItemExtractor.ExtractItemIds(wf, _registry);
        Assert.Equal([36116u], ids);
    }

    [Fact]
    public void ExtractItemIds_DiscoversStarterWorkflowTurnInItem()
    {
        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var ids = WorkflowItemExtractor.ExtractItemIds(starter, _registry);

        Assert.Contains(36116u, ids);
    }

    [Fact]
    public void BuildWatchList_PrioritizesPinnedItemsUnder64ItemCapAndMergesOverlap()
    {
        var pinned = Enumerable.Range(1, 50).Select(i => (uint)i).ToList();
        // Include HQ offset duplicate of item 5 and 30 auto items (50 + 30 > 64)
        var auto = new List<uint> { 1_000_005u };
        auto.AddRange(Enumerable.Range(100, 30).Select(i => (uint)i));

        var list = WorkflowItemExtractor.BuildWatchList(pinned, auto);

        Assert.Equal(WorkflowItemExtractor.MaxWatchedItems, list.Count);

        // First 50 must all be pinned
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal((uint)(i + 1), list[i].ItemId);
            Assert.True(list[i].IsPinned);
            Assert.Equal(i == 4, list[i].IsAutoDiscovered); // item 5 is both pinned and auto
        }

        // Remaining 14 slots go to first 14 non-pinned auto items (100..113)
        for (var i = 50; i < 64; i++)
        {
            Assert.Equal((uint)(100 + (i - 50)), list[i].ItemId);
            Assert.False(list[i].IsPinned);
            Assert.True(list[i].IsAutoDiscovered);
        }
    }

    [Fact]
    public void BuildWatchList_WhenPinnedExceeds64_CapsAt64PinnedOnly()
    {
        var pinned = Enumerable.Range(1, 80).Select(i => (uint)i).ToList();
        var auto = new uint[] { 999, 1000 };

        var list = WorkflowItemExtractor.BuildWatchList(pinned, auto);

        Assert.Equal(64, list.Count);
        Assert.All(list, item => Assert.True(item.IsPinned));
        Assert.DoesNotContain(list, item => item.ItemId == 999u);
    }

    [Fact]
    public void BuildWatchList_SeededProperty_AlwaysNormalizedUniqueCappedAndPinnedFirst()
    {
        var rng = new Random(20260420);

        for (var trial = 0; trial < 100; trial++)
        {
            var pinnedCount = rng.Next(0, 90);
            var autoCount = rng.Next(0, 90);
            var pinned = new uint[pinnedCount];
            var auto = new uint[autoCount];

            for (var i = 0; i < pinnedCount; i++)
            {
                var baseId = (uint)rng.Next(0, 120);
                pinned[i] = rng.Next(3) == 0 ? baseId + WorkflowItemExtractor.HqItemIdOffset : baseId;
            }

            for (var i = 0; i < autoCount; i++)
            {
                var baseId = (uint)rng.Next(0, 120);
                auto[i] = rng.Next(3) == 0 ? baseId + WorkflowItemExtractor.HqItemIdOffset : baseId;
            }

            var result = WorkflowItemExtractor.BuildWatchList(pinned, auto);

            Assert.InRange(result.Count, 0, WorkflowItemExtractor.MaxWatchedItems);
            var seen = new HashSet<uint>();
            var sawNonPinned = false;
            foreach (var entry in result)
            {
                Assert.True(entry.ItemId > 0 && entry.ItemId < WorkflowItemExtractor.HqItemIdOffset);
                Assert.True(seen.Add(entry.ItemId), $"Duplicate item ID {entry.ItemId} in trial {trial}");
                if (!entry.IsPinned)
                {
                    sawNonPinned = true;
                    Assert.True(entry.IsAutoDiscovered);
                }
                else
                {
                    Assert.False(sawNonPinned, "Pinned item appeared after non-pinned auto item.");
                }
            }
        }
    }
}
