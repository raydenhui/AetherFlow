using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class CompletionConditionTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private static NodeExecutionContext CreateCtx(WorkflowNode node, FakeGameGateway gw, ManualTimeProvider clock)
        => new(
            node,
            gw,
            new ExpressionEvaluator(),
            clock,
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal),
            static (_, _, _) => { });

    [Fact]
    public void WorkflowNode_CompletionNull_OmittedFromJsonAndDeserializesCleanly()
    {
        var graph = WorkflowGraphEditor.CreateBlank("compat-v1", "Compat V1");
        var json = WorkflowJson.Serialize(graph);

        Assert.DoesNotContain("\"completion\"", json, StringComparison.OrdinalIgnoreCase);

        var roundTripped = WorkflowJson.Deserialize<WorkflowGraph>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(1, roundTripped!.SchemaVersion);
        Assert.Null(roundTripped.Nodes[0].Completion);
    }

    [Fact]
    public void WorkflowNode_CompletionPopulated_RoundTripsAllFieldsCleanly()
    {
        var graph = new WorkflowGraph
        {
            Id = "comp-rt",
            Name = "Completion RoundTrip",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n1",
                    Type = "game.handOverItem",
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "addonClosed",
                        PresetTarget = "Request",
                        Condition = "",
                        PollIntervalMs = 80,
                        TimeoutMs = 3500,
                        StableForMs = 150,
                        OnTimeout = "continue"
                    }
                }
            ]
        };

        var json = WorkflowJson.Serialize(graph);
        Assert.Contains("\"completion\"", json, StringComparison.Ordinal);

        var parsed = WorkflowJson.Deserialize<WorkflowGraph>(json);
        Assert.NotNull(parsed);
        var comp = parsed!.Nodes[1].Completion;
        Assert.NotNull(comp);
        Assert.True(comp!.Enabled);
        Assert.Equal("addonClosed", comp.Preset);
        Assert.Equal("Request", comp.PresetTarget);
        Assert.Equal(80, comp.PollIntervalMs);
        Assert.Equal(3500, comp.TimeoutMs);
        Assert.Equal(150, comp.StableForMs);
        Assert.Equal("continue", comp.OnTimeout);
    }

    [Fact]
    public void AllGameActionNodes_SupportCompletionConditionAndExposeSaferSettleDefaults()
    {
        var expectedSettles = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["game.interactNpc"] = 450,
            ["game.talkAdvance"] = 400,
            ["game.selectMenu"] = 450,
            ["game.selectYesNo"] = 450,
            ["game.leveAction"] = 550,
            ["game.handOverItem"] = 600,
            ["game.completeTurnIn"] = 600,
            ["game.closeAddons"] = 550
        };

        foreach (var def in _registry.GetDefinitions())
        {
            if (expectedSettles.TryGetValue(def.TypeId, out var expectedSettle))
            {
                Assert.True(def.SupportsCompletionCondition, $"{def.TypeId} should support completion conditions");
                var settleParam = def.Parameters.First(p => p.Key == "settleMs");
                Assert.Equal(expectedSettle, settleParam.DefaultValue.AsInt());
            }
            else
            {
                Assert.False(def.SupportsCompletionCondition, $"{def.TypeId} should not enable completion by default");
            }
        }

        // Verify game.selectYesNo exposes waitForOpenMs with default 0
        Assert.True(_registry.TryGet("game.selectYesNo", out var ynHandler));
        var waitParam = ynHandler.Definition.Parameters.FirstOrDefault(p => p.Key == "waitForOpenMs");
        Assert.NotNull(waitParam);
        Assert.Equal(0L, waitParam!.DefaultValue.AsInt());
    }

    [Fact]
    public async Task GameActionNodes_HonorSavedExplicitSettleMsAndClampAt10000Ms()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        gw.OpenAddon("JournalResult");

        var handler = new CompleteTurnInNodeHandler();

        // Explicit 120ms saved in an existing v1 workflow is honored without silently raising it to 600ms
        var explicitShortTask = handler.ExecuteAsync(
            CreateCtx(new WorkflowNode
            {
                Id = "ct_short",
                Type = "game.completeTurnIn",
                Config = new(StringComparer.Ordinal)
                {
                    ["action"] = WorkflowValue.FromString("complete"),
                    ["settleMs"] = WorkflowValue.FromInt(120)
                }
            }, gw, clock),
            CancellationToken.None);

        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(100);
        Assert.False(explicitShortTask.IsCompleted);
        clock.AdvanceMilliseconds(20);
        var shortResult = await explicitShortTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeOutcomeKind.Next, shortResult.Kind);

        // Explicit 15000ms clamps at 10000ms (higher than previous 3000ms cap)
        gw.OpenAddon("JournalResult");
        var clampTask = handler.ExecuteAsync(
            CreateCtx(new WorkflowNode
            {
                Id = "ct_long",
                Type = "game.completeTurnIn",
                Config = new(StringComparer.Ordinal)
                {
                    ["action"] = WorkflowValue.FromString("complete"),
                    ["settleMs"] = WorkflowValue.FromInt(15000)
                }
            }, gw, clock),
            CancellationToken.None);

        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(9999);
        Assert.False(clampTask.IsCompleted);
        clock.AdvanceMilliseconds(1);
        var clampResult = await clampTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeOutcomeKind.Next, clampResult.Kind);
    }

    [Fact]
    public async Task SelectYesNo_WaitForOpenMs_PollsUntilAddonOpensAndHandlesTimeout()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        var handler = new SelectYesNoNodeHandler();

        // Case 1: SelectYesno opens after 160ms while waitForOpenMs=500 -> clicks cleanly
        var pollCount = 0;
        gw.IsAddonReadyHandler = (name, _) =>
        {
            if (!string.Equals(name, "SelectYesno", StringComparison.OrdinalIgnoreCase))
                return false;
            pollCount++;
            return pollCount >= 3;
        };

        var waitTask = handler.ExecuteAsync(
            CreateCtx(new WorkflowNode
            {
                Id = "yn_wait",
                Type = "game.selectYesNo",
                Config = new(StringComparer.Ordinal)
                {
                    ["accept"] = WorkflowValue.FromBool(true),
                    ["skipIfClosed"] = WorkflowValue.FromBool(true),
                    ["waitForOpenMs"] = WorkflowValue.FromInt(500),
                    ["settleMs"] = WorkflowValue.FromInt(0)
                }
            }, gw, clock),
            CancellationToken.None);

        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(80);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(80);

        var openResult = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeOutcomeKind.Next, openResult.Kind);
        Assert.Equal(3, pollCount);
        Assert.Equal(1, gw.SelectYesNoCalls);

        // Case 2: Never opens within 160ms with skipIfClosed=false -> faults with YESNO_FAILED
        gw.IsAddonReadyHandler = (_, _) => false;
        gw.SelectYesNoResult = false;
        var faultTask = handler.ExecuteAsync(
            CreateCtx(new WorkflowNode
            {
                Id = "yn_fault",
                Type = "game.selectYesNo",
                Config = new(StringComparer.Ordinal)
                {
                    ["accept"] = WorkflowValue.FromBool(true),
                    ["skipIfClosed"] = WorkflowValue.FromBool(false),
                    ["waitForOpenMs"] = WorkflowValue.FromInt(160),
                    ["settleMs"] = WorkflowValue.FromInt(0)
                }
            }, gw, clock),
            CancellationToken.None);

        for (var i = 0; i < 4 && !faultTask.IsCompleted; i++)
        {
            var waitTimer = clock.WaitForActiveTimersAsync(1);
            if (ReferenceEquals(await Task.WhenAny(faultTask, waitTimer).WaitAsync(TimeSpan.FromSeconds(2)), faultTask))
                break;
            clock.AdvanceMilliseconds(80);
        }

        var faultResult = await faultTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeOutcomeKind.Fault, faultResult.Kind);
        Assert.Equal("YESNO_FAILED", faultResult.ErrorCode);
    }

    [Fact]
    public async Task ExpressionEvaluator_BeforeRoot_ExposesAllSevenBaselineFieldsAndNullFallback()
    {
        var eval = new ExpressionEvaluator();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                LeveAllowances = 42,
                AcceptedLeveQuests = 3,
                Gil = 1_234_567,
                TerritoryType = 962,
                IsOccupied = true,
                TargetDataId = 1037282,
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Request", "SelectString" }
            }
        };

        var baseline = PreActionBaseline.Capture(gw.LatestSnapshot).ToWorkflowValue();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw,
            Before: baseline);

        Assert.Equal(42L, (await eval.EvaluateAsync("$before.leveAllowances", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(3L, (await eval.EvaluateAsync("$before.acceptedLeves", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(1_234_567L, (await eval.EvaluateAsync("$before.gil", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(962L, (await eval.EvaluateAsync("$before.territoryId", ctx, CancellationToken.None)).AsInt());
        Assert.True((await eval.EvaluateAsync("$before.isOccupied", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(1037282L, (await eval.EvaluateAsync("$before.targetDataId", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2L, (await eval.EvaluateAsync("len($before.visibleAddons)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("Request", (await eval.EvaluateAsync("$before.visibleAddons[0]", ctx, CancellationToken.None)).AsString());
        Assert.True((await eval.EvaluateAsync("contains($before.visibleAddons, \"SelectString\")", ctx, CancellationToken.None)).AsBool());

        // Without Before in context, $before evaluates to null safely.
        var emptyCtx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw);
        Assert.Equal(WorkflowValueKind.Null, (await eval.EvaluateAsync("$before.gil", emptyCtx, CancellationToken.None)).Kind);
    }

    [Theory]
    [InlineData("addonClosed", "Request")]
    [InlineData("addonOpened", "JournalResult")]
    [InlineData("levesDecreased", null)]
    [InlineData("acceptedLevesChanged", null)]
    [InlineData("gilChanged", null)]
    public async Task Runner_CompletionPresets_PollUntilConditionSatisfiedAndRecordTelemetry(string preset, string? target)
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                LeveAllowances = 10,
                AcceptedLeveQuests = 2,
                Gil = 50_000,
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Request" }
            }
        };

        var wf = new WorkflowGraph
        {
            Id = $"preset-{preset}",
            Name = $"Preset {preset}",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = preset,
                        PresetTarget = target,
                        PollIntervalMs = 100,
                        TimeoutMs = 2000,
                        StableForMs = 0,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        // Wait until completion polling schedules timers (outer timeout + comp timeout + poll delay = 3)
        await clock.WaitForActiveTimersAsync(3);
        clock.AdvanceMilliseconds(100);
        await clock.WaitForActiveTimersAsync(3);

        // Mutate live snapshot to satisfy the preset on the next poll
        gw.LatestSnapshot = preset switch
        {
            "addonClosed" => gw.LatestSnapshot with { VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) },
            "addonOpened" => gw.LatestSnapshot with { VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Request", "JournalResult" } },
            "levesDecreased" => gw.LatestSnapshot with { LeveAllowances = 9 },
            "acceptedLevesChanged" => gw.LatestSnapshot with { AcceptedLeveQuests = 3 },
            "gilChanged" => gw.LatestSnapshot with { Gil = 55_000 },
            _ => gw.LatestSnapshot
        };

        clock.AdvanceMilliseconds(100);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var pin = runner.LatestSnapshot.NodePins["n_act"];
        Assert.Equal("completed", pin.Status);
        Assert.Equal(200.0, pin.Outputs["_completionWaitMs"].AsDouble());
        Assert.Equal(3L, pin.Outputs["_completionPolls"].AsInt());
        Assert.False(pin.Outputs.ContainsKey("_completionTimedOut"));
    }

    [Fact]
    public async Task Runner_CompletionStableForMs_ResetsOnFlickerAndRequiresContinuousTrue()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsOccupied = false }
        };

        var wf = new WorkflowGraph
        {
            Id = "stable-flicker",
            Name = "Stable Flicker",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        PollIntervalMs = 100,
                        TimeoutMs = 5000,
                        StableForMs = 200,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        // t=0: poll #1 sees !isOccupied == true (trueSince = 0)
        await clock.WaitForActiveTimersAsync(3);

        // Flicker occupied=true before t=100 -> poll #2 resets trueSince=null
        gw.LatestSnapshot = gw.LatestSnapshot with { IsOccupied = true };
        clock.AdvanceMilliseconds(100);
        await clock.WaitForActiveTimersAsync(3);
        Assert.False(runTask.IsCompleted);

        // Become free again before t=200 -> poll #3 sets trueSince = 200
        gw.LatestSnapshot = gw.LatestSnapshot with { IsOccupied = false };
        clock.AdvanceMilliseconds(100);
        await clock.WaitForActiveTimersAsync(3);
        Assert.False(runTask.IsCompleted);

        // t=300: poll #4 sees 100ms elapsed (< 200ms) -> still waiting
        clock.AdvanceMilliseconds(100);
        await clock.WaitForActiveTimersAsync(3);
        Assert.False(runTask.IsCompleted);

        // t=400: poll #5 sees 200ms continuous -> completes!
        clock.AdvanceMilliseconds(100);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var pin = runner.LatestSnapshot.NodePins["n_act"];
        Assert.Equal(400.0, pin.Outputs["_completionWaitMs"].AsDouble());
        Assert.Equal(5L, pin.Outputs["_completionPolls"].AsInt());
    }

    [Fact]
    public async Task Runner_CompletionTimeoutFault_RetriesWithFreshBeforeBaselineAndRoutesToOnError()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, Gil = 1000 }
        };

        var attempt = 0;
        var attempt2Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gw.InteractOverrideAsync = (_, _) =>
        {
            attempt++;
            if (attempt == 2)
                attempt2Started.TrySetResult(true);
            return Task.FromResult(true);
        };

        var wf = new WorkflowGraph
        {
            Id = "comp-retry-err",
            Name = "Completion Retry OnError",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Resilience = new NodeResilienceConfig { TimeoutMs = 5000, MaxRetries = 1, RetryDelayMs = 100 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "gilChanged",
                        PollIntervalMs = 100,
                        TimeoutMs = 250,
                        OnTimeout = "fault"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_err",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("WARN"),
                        ["message"] = WorkflowValue.FromString("Recovered {{ vars.lastErrorCode }}")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_act", FromPort = "exec.error", ToNode = "n_err", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var retryLogged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.LogAdded += entry =>
        {
            if (entry.Message.Contains("retrying in", StringComparison.Ordinal))
                retryLogged.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);

        // Attempt 1 times out at 250ms
        await clock.WaitForActiveTimersAsync(3);
        clock.AdvanceMilliseconds(250);

        // Wait until attempt 1 has logged retry and armed Task.Delay(100) alongside outer timeoutCts (2 timers)
        await retryLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForActiveTimersAsync(2);
        // Change gil BEFORE attempt 2 starts so attempt 2 captures fresh $before.gil == 2000
        // (and therefore gilChanged must STILL be false on attempt 2, proving fresh baseline!)
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 2000 };
        clock.AdvanceMilliseconds(100);

        // Attempt 2 starts with fresh $before.gil == 2000 and also times out after 250ms
        await attempt2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForActiveTimersAsync(3);
        clock.AdvanceMilliseconds(250);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, attempt);
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("COMPLETION_TIMEOUT", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
        Assert.Contains(runner.RecentLogs, l => l.Message.Contains("Recovered COMPLETION_TIMEOUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Runner_CompletionTimeoutContinue_LogsWarningAndProceedsWithTimedOutFlag()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsOccupied = true }
        };

        var wf = new WorkflowGraph
        {
            Id = "comp-continue",
            Name = "Completion Continue",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        PollIntervalMs = 100,
                        TimeoutMs = 200,
                        OnTimeout = "continue"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_after",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Continued!") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_act", FromPort = "exec.out", ToNode = "n_after", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        await clock.WaitForActiveTimersAsync(3);
        clock.AdvanceMilliseconds(200);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var pin = runner.LatestSnapshot.NodePins["n_act"];
        Assert.Equal("completed", pin.Status);
        Assert.True(pin.Outputs["_completionTimedOut"].AsBool());
        Assert.Contains(runner.RecentLogs, l => l.Level == "WARN" && l.Message.Contains("onTimeout=continue", StringComparison.Ordinal));
        Assert.Contains(runner.RecentLogs, l => l.Message.Contains("Continued!", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Runner_CompletionTimeoutZero_SharesRemainingOuterResilienceTimeout()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsOccupied = true }
        };

        var wf = new WorkflowGraph
        {
            Id = "comp-share-timeout",
            Name = "Completion Share Timeout",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(100)
                    },
                    Resilience = new NodeResilienceConfig { TimeoutMs = 400, MaxRetries = 0, RetryDelayMs = 50 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        PollIntervalMs = 100,
                        TimeoutMs = 0, // share remaining 300ms of outer 400ms timeout
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        // Settle timer (100ms) + outer timeout (400ms)
        await clock.WaitForActiveTimersAsync(2);
        clock.AdvanceMilliseconds(100);

        // Now completion polling shares outer timeout (2 timers: outer timeout + poll delay)
        await clock.WaitForActiveTimersAsync(2);
        clock.AdvanceMilliseconds(300);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Faulted, runner.LatestSnapshot.Status);
        Assert.Equal("COMPLETION_TIMEOUT", runner.LatestSnapshot.NodePins["n_act"].ErrorCode);
    }

    [Fact]
    public async Task Runner_CompletionInvalidExpression_FastFailsWithoutBurningRetries()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();

        var wf = new WorkflowGraph
        {
            Id = "comp-bad-expr",
            Name = "Completion Bad Expr",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Resilience = new NodeResilienceConfig { TimeoutMs = 5000, MaxRetries = 3, RetryDelayMs = 500 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "unknownFn(1)",
                        PollIntervalMs = 100,
                        TimeoutMs = 2000,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Faulted, runner.LatestSnapshot.Status);
        Assert.Equal(1, gw.InteractCalls); // fast-failed on attempt 1 without retrying
        Assert.Equal("EXPRESSION_ERROR", runner.LatestSnapshot.NodePins["n_act"].ErrorCode);
    }

    [Fact]
    public async Task Runner_CompletionPolling_RespondsImmediatelyToStop()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsOccupied = true }
        };

        var wf = new WorkflowGraph
        {
            Id = "comp-stop",
            Name = "Completion Stop",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        PollIntervalMs = 500,
                        TimeoutMs = 5000,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_act", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        await clock.WaitForActiveTimersAsync(3);
        runner.Stop("Emergency Stop");
        await runTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.Equal("Emergency Stop", runner.LatestSnapshot.StatusReason);
    }

    [Fact]
    public async Task TestSingleNodeAsync_ExecutesCompletionConditionWithBeforeAndLegacyAliases()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, LeveAllowances = 5 }
        };

        var wf = new WorkflowGraph
        {
            Id = "test-single-comp",
            Name = "Test Single Completion",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_act",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "leveAllowances() < $before.leveAllowances",
                        PollIntervalMs = 50,
                        TimeoutMs = 1000,
                        OnTimeout = "fault"
                    }
                }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var task = runner.TestSingleNodeAsync(wf, "n_act");

        await clock.WaitForActiveTimersAsync(3);
        gw.LatestSnapshot = gw.LatestSnapshot with { LeveAllowances = 4 };
        clock.AdvanceMilliseconds(50);

        var pin = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("completed", pin.Status);
        Assert.Equal(50.0, pin.Outputs["_completionWaitMs"].AsDouble());
        Assert.Equal(2L, pin.Outputs["_completionPolls"].AsInt());
        Assert.Equal(1037282L, pin.Outputs["dataId"].AsInt());
    }

    [Fact]
    public void Validator_CompletionConfig_ChecksSyntaxBoundsPresetOnTimeoutAndExceedsNodeTimeoutWarning()
    {
        var invalidGraph = new WorkflowGraph
        {
            Id = "val-comp",
            Name = "Validate Completion",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_bad",
                    Type = "game.interactNpc",
                    Resilience = new NodeResilienceConfig { TimeoutMs = 4000 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "((1 + )",
                        PollIntervalMs = 0,
                        TimeoutMs = -10,
                        StableForMs = -5,
                        OnTimeout = "bogus"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_missing_target",
                    Type = "game.handOverItem",
                    Resilience = new NodeResilienceConfig { TimeoutMs = 3000 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "addonClosed",
                        PresetTarget = "",
                        PollIntervalMs = 100,
                        TimeoutMs = 3000,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_bad", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_bad", FromPort = "exec.out", ToNode = "n_missing_target", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(invalidGraph, _registry);
        Assert.Contains(issues, i => i.NodeId == "n_bad" && i.Code == "INVALID_EXPRESSION" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "n_bad" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("pollIntervalMs", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "n_bad" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("timeoutMs", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "n_bad" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("stableForMs", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "n_bad" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("onTimeout", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "n_missing_target" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("addon target", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "n_missing_target" && i.Code == "COMPLETION_EXCEEDS_NODE_TIMEOUT" && i.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void GraphEditor_UpdateCompletion_DuplicatePreservesCompletion_AndLowSettleHintWorks()
    {
        Assert.True(_registry.TryGet("game.handOverItem", out var handOver));
        var graph = WorkflowGraphEditor.CreateBlank("ed-comp", "Editor Comp");
        var (withNode, added) = WorkflowGraphEditor.AddNode(graph, handOver.Definition);
        Assert.NotNull(added);

        // Newly added node has recommended settleMs=600 -> no low-settle hint
        Assert.False(WorkflowGraphEditor.ShouldShowLowSettleHint(added!, handOver.Definition, out _, out _));

        // Lowering settleMs to 250 without completion -> triggers low-settle hint
        var lowSettleGraph = WorkflowGraphEditor.UpdateNodeParameter(withNode, added!.Id, "settleMs", WorkflowValue.FromInt(250));
        var lowNode = lowSettleGraph.Nodes.First(n => n.Id == added.Id);
        Assert.True(WorkflowGraphEditor.ShouldShowLowSettleHint(lowNode, handOver.Definition, out var cur, out var rec));
        Assert.Equal(250, cur);
        Assert.Equal(600, rec);

        // Enabling completion clears low-settle hint
        var withComp = WorkflowGraphEditor.UpdateNodeCompletion(
            lowSettleGraph,
            added.Id,
            enabled: true,
            preset: "addonClosed",
            presetTarget: "Request",
            pollIntervalMs: 80,
            timeoutMs: 4000,
            stableForMs: 100,
            onTimeout: "continue");
        var compNode = withComp.Nodes.First(n => n.Id == added.Id);
        Assert.NotNull(compNode.Completion);
        Assert.True(compNode.Completion!.Enabled);
        Assert.False(WorkflowGraphEditor.ShouldShowLowSettleHint(compNode, handOver.Definition, out _, out _));

        // DuplicateNode clones Completion independently
        var (_, dup) = WorkflowGraphEditor.DuplicateNode(withComp, added.Id);
        Assert.NotNull(dup?.Completion);
        Assert.Equal("Request", dup!.Completion!.PresetTarget);
        Assert.False(ReferenceEquals(compNode.Completion, dup.Completion));

        // Clear removes Completion cleanly back to null
        var cleared = WorkflowGraphEditor.UpdateNodeCompletion(withComp, added.Id, clear: true);
        Assert.Null(cleared.Nodes.First(n => n.Id == added.Id).Completion);
    }

    [Fact]
    public async Task Runner_CompletionPresetTarget_ResolvesTemplateAndIgnoresStaleHiddenTarget()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                IsOccupied = false,
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Request" }
            }
        };

        var wf = new WorkflowGraph
        {
            Id = "comp-template-target",
            Name = "Completion Template Target",
            Variables = new(StringComparer.Ordinal)
            {
                ["targetAddon"] = new() { Type = "string", Default = WorkflowValue.FromString("Request") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_tmpl",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "addonClosed",
                        PresetTarget = "{{ vars.targetAddon }}",
                        PollIntervalMs = 50,
                        TimeoutMs = 1000,
                        OnTimeout = "fault"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_stale",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        // Stale malformed target left behind from an earlier preset selection must be ignored
                        PresetTarget = "{{ ((unclosed",
                        Condition = "((also ignored",
                        PollIntervalMs = 50,
                        TimeoutMs = 1000,
                        OnTimeout = "fault"
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_tmpl", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_tmpl", FromPort = "exec.out", ToNode = "n_stale", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var runTask = runner.StartAsync(wf);

        await clock.WaitForActiveTimersAsync(3);
        gw.LatestSnapshot = gw.LatestSnapshot with { VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) };
        clock.AdvanceMilliseconds(50);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("completed", runner.LatestSnapshot.NodePins["n_tmpl"].Status);
        Assert.Equal(2L, runner.LatestSnapshot.NodePins["n_tmpl"].Outputs["_completionPolls"].AsInt());
        Assert.Equal("completed", runner.LatestSnapshot.NodePins["n_stale"].Status);
        Assert.Equal(1L, runner.LatestSnapshot.NodePins["n_stale"].Outputs["_completionPolls"].AsInt());
    }

    [Fact]
    public void Validator_CompletionConfig_IgnoresHiddenFieldsWhenDisabledOrOtherPreset_AndRejectsUnknownPreset()
    {
        var graph = new WorkflowGraph
        {
            Id = "val-hidden",
            Name = "Validate Hidden Fields",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_disabled",
                    Type = "game.interactNpc",
                    Resilience = new NodeResilienceConfig { TimeoutMs = 1000 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = false,
                        Preset = "custom",
                        Condition = "((1 + ",
                        PresetTarget = "{{ ((unclosed",
                        TimeoutMs = 5000 // ignored while disabled
                    }
                },
                new WorkflowNode
                {
                    Id = "n_hidden_by_preset",
                    Type = "game.interactNpc",
                    Resilience = new NodeResilienceConfig { TimeoutMs = 10000 },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notOccupied",
                        Condition = "((1 + ",
                        PresetTarget = "{{ ((unclosed",
                        TimeoutMs = 3000
                    }
                },
                new WorkflowNode
                {
                    Id = "n_bad_tmpl",
                    Type = "game.handOverItem",
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "addonClosed",
                        PresetTarget = "{{ ((bad }}"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_bad_preset",
                    Type = "game.interactNpc",
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "notARealPreset"
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_disabled", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_disabled", FromPort = "exec.out", ToNode = "n_hidden_by_preset", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_hidden_by_preset", FromPort = "exec.out", ToNode = "n_bad_tmpl", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "n_bad_tmpl", FromPort = "exec.out", ToNode = "n_bad_preset", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);

        Assert.DoesNotContain(issues, i => i.NodeId == "n_disabled");
        Assert.DoesNotContain(issues, i => i.NodeId == "n_hidden_by_preset");
        Assert.Contains(issues, i => i.NodeId == "n_bad_tmpl" && i.Code == "INVALID_TEMPLATE" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "n_bad_preset" && i.Code == "INVALID_COMPLETION_CONFIG" && i.Message.Contains("notARealPreset", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectYesNo_WaitForOpenMs_WithSkipIfClosedTrue_SkipsCleanlyAfterTimeout()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { SelectYesNoResult = true };
        var polls = 0;
        gw.IsAddonReadyHandler = (_, _) =>
        {
            polls++;
            return false;
        };

        var handler = new SelectYesNoNodeHandler();
        var task = handler.ExecuteAsync(
            CreateCtx(new WorkflowNode
            {
                Id = "yn_skip",
                Type = "game.selectYesNo",
                Config = new(StringComparer.Ordinal)
                {
                    ["accept"] = WorkflowValue.FromBool(true),
                    ["skipIfClosed"] = WorkflowValue.FromBool(true),
                    ["waitForOpenMs"] = WorkflowValue.FromInt(160),
                    ["settleMs"] = WorkflowValue.FromInt(0)
                }
            }, gw, clock),
            CancellationToken.None);

        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(80);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(80);

        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NodeOutcomeKind.Next, result.Kind);
        Assert.Equal(3, polls);
        Assert.Equal(1, gw.SelectYesNoCalls);
        Assert.True(gw.LastYesNoArgs!.Value.SkipIfClosed);
    }
}
