using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class RuntimeLoopsAndDebuggerE2ETests
{
    private sealed class CountingWorkflowResolver(IWorkflowResolver inner) : IWorkflowResolver
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public WorkflowGraph? Get(string id)
        {
            lock (_gate)
                _counts[id] = _counts.TryGetValue(id, out var c) ? c + 1 : 1;
            return inner.Get(id);
        }

        public int GetCount(string id)
        {
            lock (_gate)
                return _counts.TryGetValue(id, out var c) ? c : 0;
        }
    }

    private sealed class ThrowOnCloseAddonsGateway(FakeGameGateway inner) : IGameGateway
    {
        public GameStateSnapshot LatestSnapshot => inner.LatestSnapshot;
        public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct) => inner.GetItemCountAsync(itemId, hqOnly, ct);
        public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct) => inner.TryInteractNpcAsync(dataId, maxDistance, ct);
        public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct) => inner.IsAddonReadyAsync(addonName, ct);
        public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct) => inner.AdvanceTalkAsync(skipIfAlreadyClosed, ct);
        public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct) => inner.SelectMenuAsync(addonName, textPattern, fallbackIndex, ct);
        public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct) => inner.SelectYesNoAsync(accept, promptContains, skipIfAlreadyClosed, ct);
        public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct) => inner.LeveActionAsync(mode, leveId, titleContains, ct);
        public Task<bool> JournalActionAsync(string action, CancellationToken ct) => inner.JournalActionAsync(action, ct);
        public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct) => inner.HandOverItemAsync(itemId, hqOnly, quantity, ct);
        public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct) => throw new InvalidOperationException("Simulated addon close fault");
        public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct) => inner.CaptureTargetNpcAsync(ct);
        public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct) => inner.CaptureOpenAddonsAsync(ct);
        public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct) => inner.CaptureOpenMenuAsync(ct);
        public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct) => inner.CaptureOpenLevesAsync(ct);
        public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct) => inner.CaptureInventoryItemsAsync(ct);
        public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds) => inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);
        public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct) => inner.SearchItemsAsync(query, limit, ct);
    }

    // E2E-D1-T1-01 (#71, #97)
    [Fact]
    public async Task E2E_D1_T1_01_MultiIterationDryRunLoopAndSubWorkflow_CompletesWithoutWatchdogOrLiveWrites()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: false,
            InitialStuckWatchdogThreshold: 5));

        var child = new WorkflowGraph
        {
            Id = "d1-dry-child",
            Name = "Dry Child",
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_npc",
                    Type = "game.interactNpc",
                    Label = "Interact",
                    Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282), ["settleMs"] = WorkflowValue.FromInt(50) }
                },
                new()
                {
                    Id = "c_talk",
                    Type = "game.talkAdvance",
                    Label = "Talk",
                    Config = new(StringComparer.Ordinal) { ["settleMs"] = WorkflowValue.FromInt(50) }
                },
                new()
                {
                    Id = "c_close",
                    Type = "game.closeAddons",
                    Label = "Close",
                    Config = new(StringComparer.Ordinal) { ["addons"] = WorkflowValue.FromString("Talk,SelectString") }
                },
                new() { Id = "c_ret", Type = "core.return", Label = "Return" }
            ],
            Edges =
            [
                new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_npc", ToPort = "exec.in" },
                new() { Id = "ce2", FromNode = "c_npc", FromPort = "exec.out", ToNode = "c_talk", ToPort = "exec.in" },
                new() { Id = "ce3", FromNode = "c_talk", FromPort = "exec.out", ToNode = "c_close", ToPort = "exec.in" },
                new() { Id = "ce4", FromNode = "c_close", FromPort = "exec.out", ToNode = "c_ret", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "d1-dry-parent",
            Name = "Dry Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["iters"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "p_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "p_for",
                    Type = "core.for",
                    Label = "For 0..8",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(8),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("idx")
                    }
                },
                new()
                {
                    Id = "p_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Child",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d1-dry-child") }
                },
                new()
                {
                    Id = "p_inc",
                    Type = "core.setVariable",
                    Label = "Inc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("iters"),
                        ["expression"] = WorkflowValue.FromString("vars.iters + 1")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "pe1", FromNode = "p_start", FromPort = "exec.out", ToNode = "p_for", ToPort = "exec.in" },
                new() { Id = "pe2", FromNode = "p_for", FromPort = "exec.body", ToNode = "p_sub", ToPort = "exec.in" },
                new() { Id = "pe3", FromNode = "p_sub", FromPort = "exec.out", ToNode = "p_inc", ToPort = "exec.in" },
                new() { Id = "pe4", FromNode = "p_inc", FromPort = "exec.out", ToNode = "p_for", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        harness.Repository.Save(parent);
        Assert.Equal(5, harness.Runner.StuckWatchdogThreshold);

        var runTask = harness.Runner.StartAsync(parent, new RunStartOptions(DryRun: true));
        await harness.DriveClockUntilCompleteAsync(runTask);

        var snap = harness.Runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.True(snap.IsDryRun);
        Assert.Equal(8L, snap.Variables["iters"].AsInt());
        Assert.Equal(0, harness.Gateway.InteractCalls);
        Assert.Equal(0, harness.Gateway.TalkAdvanceCalls);
        Assert.Equal(0, harness.Gateway.CloseAddonsCalls);
    }

    // E2E-D1-T1-02 (#78)
    [Fact]
    public async Task E2E_D1_T1_02_CoreReturnShortCircuit_WithMaxRetriesOnBothChildAndCaller_ZeroRetryWarnings()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var child = new WorkflowGraph
        {
            Id = "d1-ret-child",
            Name = "Return Child",
            Variables = new(StringComparer.Ordinal)
            {
                ["count"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "input", Required = true },
                ["total"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "output" },
                ["shared"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "inout" }
            },
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_bump",
                    Type = "core.setVariable",
                    Label = "Bump Shared",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("shared"),
                        ["expression"] = WorkflowValue.FromString("vars.shared + 5")
                    }
                },
                new()
                {
                    Id = "c_ret",
                    Type = "core.return",
                    Label = "Early Return",
                    Resilience = new() { MaxRetries = 3, RetryDelayMs = 50 },
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("{\"total\":\"vars.count * 2\"}")
                    }
                },
                new()
                {
                    Id = "c_never",
                    Type = "core.setVariable",
                    Label = "Should Not Run",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("total"),
                        ["expression"] = WorkflowValue.FromString("999")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_bump", ToPort = "exec.in" },
                new() { Id = "ce2", FromNode = "c_bump", FromPort = "exec.out", ToNode = "c_ret", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "d1-ret-parent",
            Name = "Return Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["count"] = new() { Type = "int", Default = WorkflowValue.FromInt(10) },
                ["shared"] = new() { Type = "int", Default = WorkflowValue.FromInt(2) },
                ["resultTotal"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "p_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "p_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Child",
                    Resilience = new() { MaxRetries = 3, RetryDelayMs = 50 },
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("d1-ret-child"),
                        ["inputBindings"] = WorkflowValue.FromString("{\"count\":\"{{ vars.count }}\",\"shared\":\"{{ vars.shared }}\"}"),
                        ["outputBindings"] = WorkflowValue.FromString("{\"resultTotal\":\"total\",\"shared\":\"shared\"}")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "pe1", FromNode = "p_start", FromPort = "exec.out", ToNode = "p_sub", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        harness.Repository.Save(parent);

        await harness.Runner.StartAsync(parent, new RunStartOptions());

        var snap = harness.Runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(20L, snap.Variables["resultTotal"].AsInt());
        Assert.Equal(7L, snap.Variables["shared"].AsInt());
        Assert.Equal(20L, snap.NodePins["p_sub"].Outputs["total"].AsInt());
        Assert.DoesNotContain(
            harness.Runner.RecentLogs,
            static l => string.Equals(l.Level, "WARN", StringComparison.OrdinalIgnoreCase) &&
                        l.Message.Contains("retry", StringComparison.OrdinalIgnoreCase));
    }

    // E2E-D1-T1-03 (#80, B1)
    [Fact]
    public async Task E2E_D1_T1_03_NestedForEachPreservesOuterScope_AndRunFromHereInsideLoopTerminates()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var child = new WorkflowGraph
        {
            Id = "d1-nested-child",
            Name = "Nested Child",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[1, 2, 3]") },
                ["innerVisited"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "output" }
            },
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_foreach",
                    Type = "core.forEach",
                    Label = "Inner ForEach",
                    Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("vars.items") }
                },
                new()
                {
                    Id = "c_inc",
                    Type = "core.setVariable",
                    Label = "Count",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("innerVisited"),
                        ["expression"] = WorkflowValue.FromString("vars.innerVisited + 1")
                    }
                },
                new()
                {
                    Id = "c_cond",
                    Type = "core.if",
                    Label = "Exit on 2",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("$item == 2") }
                },
                new() { Id = "c_ret", Type = "core.return", Label = "Early Return" }
            ],
            Edges =
            [
                new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_foreach", ToPort = "exec.in" },
                new() { Id = "ce2", FromNode = "c_foreach", FromPort = "exec.body", ToNode = "c_inc", ToPort = "exec.in" },
                new() { Id = "ce3", FromNode = "c_inc", FromPort = "exec.out", ToNode = "c_cond", ToPort = "exec.in" },
                new() { Id = "ce4", FromNode = "c_cond", FromPort = "exec.true", ToNode = "c_ret", ToPort = "exec.in" },
                new() { Id = "ce5", FromNode = "c_cond", FromPort = "exec.false", ToNode = "c_foreach", ToPort = "exec.in" }
            ]
        };

        var outer = new WorkflowGraph
        {
            Id = "d1-nested-outer",
            Name = "Nested Outer",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[\"A\", \"B\"]") },
                ["trace"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new() { Id = "o_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "o_foreach",
                    Type = "core.forEach",
                    Label = "Outer ForEach",
                    Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("vars.items") }
                },
                new()
                {
                    Id = "o_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Inner",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d1-nested-child") }
                },
                new()
                {
                    Id = "o_rec",
                    Type = "core.setVariable",
                    Label = "Record Outer",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("trace"),
                        ["expression"] = WorkflowValue.FromString("vars.trace + $item + ':' + $index + ';'")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "oe1", FromNode = "o_start", FromPort = "exec.out", ToNode = "o_foreach", ToPort = "exec.in" },
                new() { Id = "oe2", FromNode = "o_foreach", FromPort = "exec.body", ToNode = "o_sub", ToPort = "exec.in" },
                new() { Id = "oe3", FromNode = "o_sub", FromPort = "exec.out", ToNode = "o_rec", ToPort = "exec.in" },
                new() { Id = "oe4", FromNode = "o_rec", FromPort = "exec.out", ToNode = "o_foreach", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        harness.Repository.Save(outer);
        await harness.Runner.StartAsync(outer, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("A:0;B:1;", harness.Runner.LatestSnapshot.Variables["trace"].AsString());

        // B1: StartFromNodeId inside bounded loop body terminates cleanly with muted node skipped.
        var loopGraph = new WorkflowGraph
        {
            Id = "d1-b1-loop",
            Name = "B1 Loop",
            Variables = new(StringComparer.Ordinal)
            {
                ["hits"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_for",
                    Type = "core.for",
                    Label = "For 0..4",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(4),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new() { Id = "n_muted", Type = "core.log", Label = "Muted", Disabled = true, Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("skip me") } },
                new()
                {
                    Id = "n_body",
                    Type = "core.setVariable",
                    Label = "Body",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("hits"),
                        ["expression"] = WorkflowValue.FromString("vars.hits + 1")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_muted", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_muted", FromPort = "exec.out", ToNode = "n_body", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "n_body", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" }
            ]
        };

        await harness.Runner.StartAsync(loopGraph, new RunStartOptions(StartFromNodeId: "n_body"));
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.True(harness.Runner.LatestSnapshot.StepsExecuted < 30);
        Assert.Equal("skipped", harness.Runner.LatestSnapshot.NodePins["n_muted"].Status);
    }

    // E2E-D1-T1-04 (#98)
    [Fact]
    public async Task E2E_D1_T1_04_SubWorkflowLoop100Iterations_ResolvesChildGraphAtMostOnce()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var child = new WorkflowGraph
        {
            Id = "worker-a",
            Name = "Worker A",
            Variables = new(StringComparer.Ordinal)
            {
                ["ticks"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "inout" }
            },
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_inc",
                    Type = "core.setVariable",
                    Label = "Inc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("ticks"),
                        ["expression"] = WorkflowValue.FromString("vars.ticks + 1")
                    }
                }
            ],
            Edges = [new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_inc", ToPort = "exec.in" }]
        };
        var parent = new WorkflowGraph
        {
            Id = "loop-100",
            Name = "Loop 100",
            Variables = new(StringComparer.Ordinal)
            {
                ["ticks"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "p_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "p_for",
                    Type = "core.for",
                    Label = "For 0..100",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(100),
                        ["step"] = WorkflowValue.FromInt(1)
                    }
                },
                new()
                {
                    Id = "p_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Worker",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("worker-a"),
                        ["inputBindings"] = WorkflowValue.FromString("{\"ticks\":\"{{ vars.ticks }}\"}"),
                        ["outputBindings"] = WorkflowValue.FromString("{\"ticks\":\"ticks\"}")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "pe1", FromNode = "p_start", FromPort = "exec.out", ToNode = "p_for", ToPort = "exec.in" },
                new() { Id = "pe2", FromNode = "p_for", FromPort = "exec.body", ToNode = "p_sub", ToPort = "exec.in" },
                new() { Id = "pe3", FromNode = "p_sub", FromPort = "exec.out", ToNode = "p_for", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        var counting = new CountingWorkflowResolver(harness.Repository);
        using var runner = new WorkflowRunner(harness.Registry, harness.Gateway, time: harness.Time, workflowResolver: counting);
        await runner.StartAsync(parent, new RunStartOptions());

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(100L, runner.LatestSnapshot.Variables["ticks"].AsInt());
        Assert.True(counting.GetCount("worker-a") <= 1, $"Expected <= 1 lookup, got {counting.GetCount("worker-a")}");
    }

    // E2E-D1-T1-05 (#99)
    [Fact]
    public async Task E2E_D1_T1_05_DebuggerLiveLoopAndTriggerScope_AndTestSingleNodeSkipsSubWorkflow()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var wf = new WorkflowGraph
        {
            Id = "d1-dbg-scope",
            Name = "Debug Scope",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[\"alpha\", \"beta\"]") }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_each",
                    Type = "core.forEach",
                    Label = "Each",
                    Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("vars.items") }
                },
                new()
                {
                    Id = "n_log",
                    Type = "core.log",
                    Label = "Log Item",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("{{ $item }}") }
                },
                new()
                {
                    Id = "n_sub",
                    Type = "core.subWorkflow",
                    Label = "Sub",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("child-1") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_each", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_each", FromPort = "exec.body", ToNode = "n_log", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_log", FromPort = "exec.out", ToNode = "n_each", ToPort = "exec.in" }
            ]
        };
        harness.Repository.Save(new WorkflowGraph { Id = "child-1", Name = "Child 1", Nodes = [new() { Id = "cs", Type = "core.start", Label = "Start" }] });

        var testPin = await harness.Runner.TestSingleNodeAsync(wf, "n_sub");
        Assert.Equal("completed", testPin.Status);
        Assert.True(testPin.Outputs["subWorkflowSkipped"].AsBool());
        Assert.Equal("child-1", testPin.Outputs["targetWorkflowId"].AsString());

        harness.Runner.SetBreakpoints(["n_log"]);
        var triggerCtx = new TriggerFireContext(
            "trigger:chat",
            "tr_chat_1",
            WorkflowTriggerKind.Chat,
            harness.Time.GetUtcNow(),
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("go") });

        var runTask = harness.Runner.StartAsync(
            wf,
            new RunStartOptions(TriggerSource: "trigger:chat", TriggerId: "tr_chat_1", TriggerContext: triggerCtx));

        // First pause: alpha (index 0)
        var p1 = await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Paused && s.ActiveNodeId == "n_log");
        Assert.NotNull(p1.CallStack);
        Assert.Equal("alpha", p1.CallStack![0].CurrentItem?.AsString());
        Assert.Equal(0L, p1.CallStack[0].CurrentIndex);
        Assert.NotNull(p1.CallStack[0].Trigger);

        // Resume to second pause: beta (index 1)
        var p2Task = harness.WaitForRunStatusAsync(static s =>
            s.Status == RunStatus.Paused &&
            s.ActiveNodeId == "n_log" &&
            s.CallStack is { Count: > 0 } &&
            s.CallStack[0].CurrentIndex == 1);
        harness.Runner.Resume();
        var p2 = await p2Task;

        Assert.NotNull(p2.CallStack);
        Assert.Equal("beta", p2.CallStack![0].CurrentItem?.AsString());
        Assert.Equal(1L, p2.CallStack[0].CurrentIndex);
        Assert.NotNull(p2.CallStack[0].Trigger);

        var itemEval = await harness.Runner.EvaluateExpressionAsync("$item", workflow: wf);
        var idxEval = await harness.Runner.EvaluateExpressionAsync("$index", workflow: wf);
        var trigEval = await harness.Runner.EvaluateExpressionAsync("$trigger.source", workflow: wf);
        Assert.True(itemEval.Ok);
        Assert.Equal("beta", itemEval.Value?.AsString());
        Assert.Equal(1L, idxEval.Value?.AsInt());
        Assert.Equal("trigger:chat", trigEval.Value?.AsString());

        harness.Runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
    }

    // E2E-D1-T1-06 (#103)
    [Fact]
    public async Task E2E_D1_T1_06_LiveLogLevelFiltering_ViaSettingsUpdate_NeverSuppressesWarnOrError()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        var wf = new WorkflowGraph
        {
            Id = "d1-loglevel",
            Name = "Log Levels",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new() { Id = "l_dbg", Type = "core.log", Label = "Dbg", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("DEBUG"), ["message"] = WorkflowValue.FromString("msg-debug") } },
                new() { Id = "l_info", Type = "core.log", Label = "Info", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("INFO"), ["message"] = WorkflowValue.FromString("msg-info") } },
                new() { Id = "l_warn", Type = "core.log", Label = "Warn", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("WARN"), ["message"] = WorkflowValue.FromString("msg-warn") } },
                new() { Id = "l_err", Type = "core.log", Label = "Err", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("ERROR"), ["message"] = WorkflowValue.FromString("msg-error") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "l_dbg", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "l_dbg", FromPort = "exec.out", ToNode = "l_info", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "l_info", FromPort = "exec.out", ToNode = "l_warn", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "l_warn", FromPort = "exec.out", ToNode = "l_err", ToPort = "exec.in" }
            ]
        };

        var dbgRes = await client.RpcAsync("settings.update", new { logLevel = "DEBUG" });
        Assert.True(dbgRes.GetProperty("ok").GetBoolean());
        Assert.Equal("DEBUG", harness.Runner.LogLevel);
        var beforeDbg = harness.Runner.RecentLogs.Count;
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        var dbgLogs = harness.Runner.RecentLogs.Skip(beforeDbg).ToArray();
        Assert.Contains(dbgLogs, static l => l.Message == "msg-debug");
        Assert.Contains(dbgLogs, static l => l.Message == "msg-info");
        Assert.Contains(dbgLogs, static l => l.Message == "msg-warn");
        Assert.Contains(dbgLogs, static l => l.Message == "msg-error");

        await client.RpcAsync("settings.update", new { logLevel = "INFO" });
        Assert.Equal("INFO", harness.Runner.LogLevel);
        var beforeInfo = harness.Runner.RecentLogs.Count;
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        var infoLogs = harness.Runner.RecentLogs.Skip(beforeInfo).ToArray();
        Assert.DoesNotContain(infoLogs, static l => l.Message == "msg-debug");
        Assert.Contains(infoLogs, static l => l.Message == "msg-info");
        Assert.Contains(infoLogs, static l => l.Message == "msg-warn");
        Assert.Contains(infoLogs, static l => l.Message == "msg-error");

        await client.RpcAsync("settings.update", new { logLevel = "WARN" });
        Assert.Equal("WARN", harness.Runner.LogLevel);
        var beforeWarn = harness.Runner.RecentLogs.Count;
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        var warnLogs = harness.Runner.RecentLogs.Skip(beforeWarn).ToArray();
        Assert.DoesNotContain(warnLogs, static l => l.Message == "msg-debug");
        Assert.DoesNotContain(warnLogs, static l => l.Message == "msg-info");
        Assert.Contains(warnLogs, static l => l.Message == "msg-warn");
        Assert.Contains(warnLogs, static l => l.Message == "msg-error");
    }

    // E2E-D1-T2-01 (#79)
    [Fact]
    public async Task E2E_D1_T2_01_NestedThreeLevelDebugging_ScopedBreakpointsAndStepOut_Monotonic()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var leaf = new WorkflowGraph
        {
            Id = "leaf",
            Name = "Leaf",
            Nodes =
            [
                new() { Id = "l_start", Type = "core.start", Label = "Start" },
                new() { Id = "n_work", Type = "core.log", Label = "Leaf Work", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("leaf-work") } }
            ],
            Edges = [new() { Id = "le1", FromNode = "l_start", FromPort = "exec.out", ToNode = "n_work", ToPort = "exec.in" }]
        };
        var mid = new WorkflowGraph
        {
            Id = "mid",
            Name = "Mid",
            Nodes =
            [
                new() { Id = "m_start", Type = "core.start", Label = "Start" },
                new() { Id = "m_call", Type = "core.subWorkflow", Label = "Call Leaf", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("leaf") } },
                new() { Id = "m_after", Type = "core.log", Label = "Mid After", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("mid-after") } }
            ],
            Edges =
            [
                new() { Id = "me1", FromNode = "m_start", FromPort = "exec.out", ToNode = "m_call", ToPort = "exec.in" },
                new() { Id = "me2", FromNode = "m_call", FromPort = "exec.out", ToNode = "m_after", ToPort = "exec.in" }
            ]
        };
        var root = new WorkflowGraph
        {
            Id = "root",
            Name = "Root",
            Nodes =
            [
                new() { Id = "r_start", Type = "core.start", Label = "Start" },
                new() { Id = "n_root", Type = "core.log", Label = "Root Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("root") } },
                new() { Id = "r_call", Type = "core.subWorkflow", Label = "Call Mid", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("mid") } }
            ],
            Edges =
            [
                new() { Id = "re1", FromNode = "r_start", FromPort = "exec.out", ToNode = "n_root", ToPort = "exec.in" },
                new() { Id = "re2", FromNode = "n_root", FromPort = "exec.out", ToNode = "r_call", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(leaf);
        harness.Repository.Save(mid);
        harness.Repository.Save(root);
        harness.Runner.SetBreakpoints(["n_root", "leaf:n_work"]);

        var runTask = harness.Runner.StartAsync(root, new RunStartOptions());
        var atRoot = await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Paused && s.ActiveNodeId == "n_root");
        Assert.NotNull(atRoot.CallStack);
        Assert.Single(atRoot.CallStack!);

        var atLeafTask = harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Paused && s.ActiveFrame?.WorkflowId == "leaf" && s.ActiveNodeId == "n_work");
        harness.Runner.Resume();
        var atLeaf = await atLeafTask;
        Assert.NotNull(atLeaf.CallStack);
        Assert.Equal(3, atLeaf.CallStack!.Count);

        var atMidTask = harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Paused && s.ActiveFrame?.WorkflowId == "mid" && s.ActiveNodeId == "m_after");
        harness.Runner.StepOut();
        var atMid = await atMidTask;
        Assert.NotNull(atMid.CallStack);
        Assert.Equal(2, atMid.CallStack!.Count);

        harness.Runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
    }

    // E2E-D1-T2-02 (#80)
    [Fact]
    public async Task E2E_D1_T2_02_InnerLoopEarlyExitAndReEntry_ResetsIndexToZeroAndSkipsMutedNode()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var inner = new WorkflowGraph
        {
            Id = "d1-reentry-inner",
            Name = "Inner",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[10, 20, 30]") },
                ["seq"] = new() { Type = "string", Default = WorkflowValue.FromString(""), Direction = "inout" }
            },
            Nodes =
            [
                new() { Id = "i_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "i_each",
                    Type = "core.forEach",
                    Label = "Each",
                    Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("vars.items") }
                },
                new() { Id = "i_muted", Type = "core.log", Label = "Muted", Disabled = true, Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("muted") } },
                new()
                {
                    Id = "i_rec",
                    Type = "core.setVariable",
                    Label = "Record",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("seq"),
                        ["expression"] = WorkflowValue.FromString("vars.seq + $item + '@' + $index + ','")
                    }
                },
                new()
                {
                    Id = "i_cond",
                    Type = "core.if",
                    Label = "Break 20",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("$item == 20") }
                },
                new() { Id = "i_ret", Type = "core.return", Label = "Return" }
            ],
            Edges =
            [
                new() { Id = "ie1", FromNode = "i_start", FromPort = "exec.out", ToNode = "i_each", ToPort = "exec.in" },
                new() { Id = "ie2", FromNode = "i_each", FromPort = "exec.body", ToNode = "i_muted", ToPort = "exec.in" },
                new() { Id = "ie3", FromNode = "i_muted", FromPort = "exec.out", ToNode = "i_rec", ToPort = "exec.in" },
                new() { Id = "ie4", FromNode = "i_rec", FromPort = "exec.out", ToNode = "i_cond", ToPort = "exec.in" },
                new() { Id = "ie5", FromNode = "i_cond", FromPort = "exec.true", ToNode = "i_ret", ToPort = "exec.in" },
                new() { Id = "ie6", FromNode = "i_cond", FromPort = "exec.false", ToNode = "i_each", ToPort = "exec.in" }
            ]
        };

        var outer = new WorkflowGraph
        {
            Id = "d1-reentry-outer",
            Name = "Outer",
            Variables = new(StringComparer.Ordinal)
            {
                ["seq"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new() { Id = "o_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "o_for",
                    Type = "core.for",
                    Label = "For 0..2",
                    Config = new(StringComparer.Ordinal) { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(2), ["step"] = WorkflowValue.FromInt(1) }
                },
                new()
                {
                    Id = "o_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Inner",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("d1-reentry-inner"),
                        ["inputBindings"] = WorkflowValue.FromString("{\"seq\":\"{{ vars.seq }}\"}"),
                        ["outputBindings"] = WorkflowValue.FromString("{\"seq\":\"seq\"}")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "oe1", FromNode = "o_start", FromPort = "exec.out", ToNode = "o_for", ToPort = "exec.in" },
                new() { Id = "oe2", FromNode = "o_for", FromPort = "exec.body", ToNode = "o_sub", ToPort = "exec.in" },
                new() { Id = "oe3", FromNode = "o_sub", FromPort = "exec.out", ToNode = "o_for", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(inner);
        await harness.Runner.StartAsync(outer, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("10@0,20@1,10@0,20@1,", harness.Runner.LatestSnapshot.Variables["seq"].AsString());
    }

    // E2E-D1-T2-03 (#98)
    [Fact]
    public async Task E2E_D1_T2_03_PreActionBaseline_MatchesAllSevenPropertiesAndRefreshesOnRetry()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with
        {
            LeveAllowances = 10,
            AcceptedLeveQuests = 2,
            Gil = 12345,
            TerritoryType = 962,
            IsOccupied = false,
            TargetDataId = 1037282,
            VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SelectString" }
        };

        var attempt = 0;
        harness.Gateway.InteractOverrideAsync = (_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                // Mutate snapshot before retry so retry sees a fresh $before baseline.
                harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { Gil = 99999 };
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        };

        var wf = new WorkflowGraph
        {
            Id = "d1-before-baseline",
            Name = "Before Baseline",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_npc",
                    Type = "game.interactNpc",
                    Label = "Interact",
                    Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282), ["settleMs"] = WorkflowValue.FromInt(50) },
                    Resilience = new() { MaxRetries = 1, RetryDelayMs = 50, TimeoutMs = 0 },
                    Completion = new()
                    {
                        Enabled = true,
                        Condition = "$before.leveAllowances == 10 && $before.acceptedLeves == 2 && $before.gil == 99999 && $before.territoryId == 962 && $before.isOccupied == false && $before.targetDataId == 1037282 && len($before.visibleAddons) == 1",
                        PollIntervalMs = 50,
                        TimeoutMs = 500,
                        StableForMs = 0
                    }
                }
            ],
            Edges = [new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_npc", ToPort = "exec.in" }]
        };

        var runTask = harness.Runner.StartAsync(wf, new RunStartOptions());
        await harness.DriveClockUntilCompleteAsync(runTask);

        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(2, attempt);
    }

    // E2E-D1-T2-04 (#99)
    [Fact]
    public async Task E2E_D1_T2_04_ExecutionFrameSnapshot_OmitsLoopAndTriggerFieldsWhenUnused()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var wf = new WorkflowGraph
        {
            Id = "d1-omit-fields",
            Name = "Omit Fields",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new() { Id = "n_log", Type = "core.log", Label = "Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("plain") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }]
        };

        harness.Runner.SetBreakpoints(["n_log"]);
        var runTask = harness.Runner.StartAsync(wf, new RunStartOptions());
        var paused = await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Paused && s.ActiveNodeId == "n_log");

        var json = WorkflowJson.Serialize(paused);
        using var doc = JsonDocument.Parse(json);
        var frame0 = doc.RootElement.GetProperty("callStack")[0];
        Assert.False(frame0.TryGetProperty("currentItem", out _));
        Assert.False(frame0.TryGetProperty("currentIndex", out _));
        Assert.Equal("manual", frame0.GetProperty("trigger").GetProperty("source").GetString());

        harness.Runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // E2E-D1-T2-05 (#103)
    [Fact]
    public async Task E2E_D1_T2_05_InvalidAndWhitespaceLogLevel_NormalizesToInfo()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        harness.Runner.SetLogLevel(null);
        Assert.Equal("INFO", harness.Runner.LogLevel);
        harness.Runner.SetLogLevel("   ");
        Assert.Equal("INFO", harness.Runner.LogLevel);
        harness.Runner.SetLogLevel("VERBOSE");
        Assert.Equal("INFO", harness.Runner.LogLevel);
        harness.Runner.SetLogLevel("warn");
        Assert.Equal("WARN", harness.Runner.LogLevel);
    }

    // E2E-D1-T3-01 (#71, #97)
    [Fact]
    public async Task E2E_D1_T3_01_TalkAdvance200CapFaults_AndCloseAddonsFaultRoutesToExecError()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.Gateway.OpenAddon("Talk");
        harness.Gateway.TalkAdvancesBeforeClose = 999;

        var talkWf = new WorkflowGraph
        {
            Id = "d1-talk-cap",
            Name = "Talk Cap",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_talk",
                    Type = "game.talkAdvance",
                    Label = "Talk Forever",
                    Resilience = new() { TimeoutMs = 0 },
                    Config = new(StringComparer.Ordinal) { ["settleMs"] = WorkflowValue.FromInt(50) }
                }
            ],
            Edges = [new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" }]
        };

        var talkTask = harness.Runner.StartAsync(talkWf, new RunStartOptions());
        await harness.DriveClockUntilCompleteAsync(talkTask);

        Assert.Equal(RunStatus.Faulted, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("TALK_LIMIT_EXCEEDED", harness.Runner.LatestSnapshot.NodePins["n_talk"].ErrorCode);
        Assert.Equal(200, harness.Gateway.TalkAdvanceCalls);

        // CloseAddons fault routes to exec.error and populates lastErrorCode / lastErrorMessage.
        var throwingGw = new ThrowOnCloseAddonsGateway(harness.Gateway);
        using var errRunner = new WorkflowRunner(harness.Registry, throwingGw, time: harness.Time);
        var closeWf = new WorkflowGraph
        {
            Id = "d1-close-err",
            Name = "Close Err",
            Variables = new(StringComparer.Ordinal)
            {
                ["lastErrorCode"] = new() { Type = "string", Default = WorkflowValue.FromString("") },
                ["lastErrorMessage"] = new() { Type = "string", Default = WorkflowValue.FromString("") },
                ["caught"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_close",
                    Type = "game.closeAddons",
                    Label = "Close",
                    Config = new(StringComparer.Ordinal) { ["addons"] = WorkflowValue.FromString("Talk") }
                },
                new()
                {
                    Id = "n_err",
                    Type = "core.setVariable",
                    Label = "Caught",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("caught"), ["expression"] = WorkflowValue.FromString("true") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_close", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_close", FromPort = "exec.error", ToNode = "n_err", ToPort = "exec.in" }
            ]
        };

        await errRunner.StartAsync(closeWf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, errRunner.LatestSnapshot.Status);
        Assert.True(errRunner.LatestSnapshot.Variables["caught"].AsBool());
        Assert.False(string.IsNullOrWhiteSpace(errRunner.LatestSnapshot.Variables["lastErrorCode"].AsString()));
        Assert.Contains("Simulated addon close fault", errRunner.LatestSnapshot.Variables["lastErrorMessage"].AsString(), StringComparison.Ordinal);
    }

    // E2E-D1-T3-02 (#78)
    [Fact]
    public async Task E2E_D1_T3_02_GenuineChildFault_StillRetriesBeforeSucceeding()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.Gateway.RemainingInteractFailures = 2;

        var child = new WorkflowGraph
        {
            Id = "d1-fault-child",
            Name = "Fault Child",
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_npc",
                    Type = "game.interactNpc",
                    Label = "Interact",
                    Resilience = new() { MaxRetries = 2, RetryDelayMs = 50, TimeoutMs = 0 },
                    Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282), ["settleMs"] = WorkflowValue.FromInt(50) }
                },
                new()
                {
                    Id = "c_ret",
                    Type = "core.return",
                    Label = "Return",
                    Resilience = new() { MaxRetries = 2, RetryDelayMs = 50 }
                }
            ],
            Edges =
            [
                new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_npc", ToPort = "exec.in" },
                new() { Id = "ce2", FromNode = "c_npc", FromPort = "exec.out", ToNode = "c_ret", ToPort = "exec.in" }
            ]
        };

        var runTask = harness.Runner.StartAsync(child, new RunStartOptions());
        await harness.DriveClockUntilCompleteAsync(runTask);

        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(3, harness.Gateway.InteractCalls);
    }

    // E2E-D1-T3-03 (#98)
    [Fact]
    public async Task E2E_D1_T3_03_SelfRecursiveSubWorkflow_HitsMaxCallDepthCleanly()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var recursive = new WorkflowGraph
        {
            Id = "d1-self-rec",
            Name = "Self Recursive",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_sub",
                    Type = "core.subWorkflow",
                    Label = "Recurse",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("{{ 'd1-self-rec' }}") }
                }
            ],
            Edges = [new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_sub", ToPort = "exec.in" }]
        };
        harness.Repository.Save(recursive);

        await harness.Runner.StartAsync(recursive, new RunStartOptions());
        Assert.Equal(RunStatus.Faulted, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("CALL_DEPTH_EXCEEDED", harness.Runner.LatestSnapshot.NodePins["n_sub"].ErrorCode);
    }

    // E2E-T4-02 (#78, #79, #80, #99)
    [Fact]
    public async Task E2E_T4_02_NestedSubWorkflowLiveDebugging_OverLoopbackWebSocket()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        var child = new WorkflowGraph
        {
            Id = "t4-02-child",
            Name = "T4-02 Child",
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_return",
                    Type = "core.return",
                    Label = "Return",
                    Resilience = new() { MaxRetries = 2, RetryDelayMs = 50 },
                    Config = new(StringComparer.Ordinal) { ["returnFields"] = WorkflowValue.FromString("{\"val\":\"$item\"}") }
                }
            ],
            Edges = [new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "n_return", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "t4-02-parent",
            Name = "T4-02 Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[\"first\", \"second\"]") },
                ["seen"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new() { Id = "p_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "p_each",
                    Type = "core.forEach",
                    Label = "ForEach",
                    Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("vars.items") }
                },
                new()
                {
                    Id = "p_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Child",
                    Resilience = new() { MaxRetries = 2, RetryDelayMs = 50 },
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("t4-02-child") }
                },
                new()
                {
                    Id = "p_rec",
                    Type = "core.setVariable",
                    Label = "Rec",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("seen"),
                        ["expression"] = WorkflowValue.FromString("vars.seen + $item + ','")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "pe1", FromNode = "p_start", FromPort = "exec.out", ToNode = "p_each", ToPort = "exec.in" },
                new() { Id = "pe2", FromNode = "p_each", FromPort = "exec.body", ToNode = "p_sub", ToPort = "exec.in" },
                new() { Id = "pe3", FromNode = "p_sub", FromPort = "exec.out", ToNode = "p_rec", ToPort = "exec.in" },
                new() { Id = "pe4", FromNode = "p_rec", FromPort = "exec.out", ToNode = "p_each", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        harness.Repository.Save(parent);

        var testRes = await client.RpcAsync("run.testNode", new { workflow = parent, nodeId = "p_sub" });
        Assert.True(testRes.GetProperty("ok").GetBoolean());
        var outputs = testRes.GetProperty("result").GetProperty("outputs");
        Assert.True(outputs.GetProperty("subWorkflowSkipped").GetBoolean());
        Assert.Equal("t4-02-child", outputs.GetProperty("targetWorkflowId").GetString());

        var bpRes = await client.RpcAsync("debug.setBreakpoints", new { nodeIds = new[] { "t4-02-child:n_return" } });
        Assert.True(bpRes.GetProperty("ok").GetBoolean());

        var cursor = client.MarkEventCursor();
        var trigCtx = new TriggerFireContext(
            "trigger:chat",
            "tr_t4_02",
            WorkflowTriggerKind.Chat,
            harness.Time.GetUtcNow(),
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["sender"] = WorkflowValue.FromString("Alice") });

        var runTask = harness.Runner.StartAsync(
            parent,
            new RunStartOptions(TriggerSource: "trigger:chat", TriggerId: "tr_t4_02", TriggerContext: trigCtx));

        var pausedEvt = await client.WaitForEventAsync(
            "run.state",
            static p => p.GetProperty("status").GetString() == "paused" && p.GetProperty("activeNodeId").GetString() == "n_return",
            cursor);
        var pausedStack = pausedEvt.GetProperty("callStack");
        Assert.Equal("t4-02-child", pausedStack[pausedStack.GetArrayLength() - 1].GetProperty("workflowId").GetString());

        var evalTrig = await client.RpcAsync("expression.eval", new { expression = "$trigger.source", workflowId = "t4-02-parent" });
        Assert.True(evalTrig.GetProperty("ok").GetBoolean());
        Assert.Equal("trigger:chat", evalTrig.GetProperty("result").GetProperty("value").GetString());

        // Step out lands back in parent p_rec.
        cursor = client.MarkEventCursor();
        var stepOutRes = await client.RpcAsync("run.stepOut");
        Assert.True(stepOutRes.GetProperty("ok").GetBoolean());
        await client.WaitForEventAsync(
            "run.state",
            static p => p.GetProperty("status").GetString() == "paused" &&
                        p.GetProperty("activeNodeId").GetString() == "p_rec" &&
                        p.GetProperty("callStack")[p.GetProperty("callStack").GetArrayLength() - 1].GetProperty("workflowId").GetString() == "t4-02-parent",
            cursor);

        // Clear breakpoint and resume to completion.
        await client.RpcAsync("debug.setBreakpoints", new { nodeIds = Array.Empty<string>() });
        await client.RpcAsync("run.resume");
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("first,second,", harness.Runner.LatestSnapshot.Variables["seen"].AsString());
        Assert.DoesNotContain(
            harness.Runner.RecentLogs,
            static l => string.Equals(l.Level, "WARN", StringComparison.OrdinalIgnoreCase) &&
                        l.Message.Contains("retry", StringComparison.OrdinalIgnoreCase));
    }

    // E2E-T4-09 (#71, #80, B1, #97)
    [Fact]
    public async Task E2E_T4_09_RunFromHereInsideLoop_MutedNodes_AndDryRunLiveFaultMatrix()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: false,
            InitialStuckWatchdogThreshold: 5));

        var loopWf = new WorkflowGraph
        {
            Id = "t4-09-matrix",
            Name = "T4-09 Matrix",
            Variables = new(StringComparer.Ordinal)
            {
                ["count"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n_for",
                    Type = "core.for",
                    Label = "For 0..8",
                    Config = new(StringComparer.Ordinal) { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(8), ["step"] = WorkflowValue.FromInt(1) }
                },
                new() { Id = "n_muted", Type = "core.log", Label = "Muted", Disabled = true, Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("skip") } },
                new()
                {
                    Id = "n_talk",
                    Type = "game.talkAdvance",
                    Label = "Talk",
                    Config = new(StringComparer.Ordinal) { ["settleMs"] = WorkflowValue.FromInt(50) }
                },
                new()
                {
                    Id = "n_inc",
                    Type = "core.setVariable",
                    Label = "Inc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("count"),
                        ["expression"] = WorkflowValue.FromString("vars.count + 1")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_muted", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_muted", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "n_talk", FromPort = "exec.out", ToNode = "n_inc", ToPort = "exec.in" },
                new() { Id = "e5", FromNode = "n_inc", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" }
            ]
        };

        // 1. Dry-run with watchdog threshold 5 over 8 iterations.
        var dryTask = harness.Runner.StartAsync(loopWf, new RunStartOptions(DryRun: true));
        await harness.DriveClockUntilCompleteAsync(dryTask);
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(8L, harness.Runner.LatestSnapshot.Variables["count"].AsInt());
        Assert.Equal("skipped", harness.Runner.LatestSnapshot.NodePins["n_muted"].Status);

        // 2. B1: Run From Here inside loop body terminates cleanly.
        var rfhTask = harness.Runner.StartAsync(loopWf, new RunStartOptions(DryRun: true, StartFromNodeId: "n_inc"));
        await harness.DriveClockUntilCompleteAsync(rfhTask);
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.True(harness.Runner.LatestSnapshot.StepsExecuted < 50);

        // 3. Live closeAddons fault routes to exec.error recovery.
        var throwingGw = new ThrowOnCloseAddonsGateway(harness.Gateway);
        using var errRunner = new WorkflowRunner(harness.Registry, throwingGw, time: harness.Time);
        var recoverWf = new WorkflowGraph
        {
            Id = "t4-09-recover",
            Name = "Recover",
            Variables = new(StringComparer.Ordinal)
            {
                ["recovered"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "c", Type = "game.closeAddons", Label = "Close", Config = new(StringComparer.Ordinal) { ["addons"] = WorkflowValue.FromString("Talk") } },
                new() { Id = "r", Type = "core.setVariable", Label = "Recover", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("recovered"), ["expression"] = WorkflowValue.FromString("true") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "c", FromPort = "exec.error", ToNode = "r", ToPort = "exec.in" }
            ]
        };
        await errRunner.StartAsync(recoverWf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, errRunner.LatestSnapshot.Status);
        Assert.True(errRunner.LatestSnapshot.Variables["recovered"].AsBool());
    }
}
