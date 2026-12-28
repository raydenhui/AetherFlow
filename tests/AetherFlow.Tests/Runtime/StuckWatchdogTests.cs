using System.Collections.Concurrent;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class StuckWatchdogTests
{
    private static WorkflowGraph BuildWhileGameLoopGraph(int maxIterations = 25, string nodeLabel = "Interact Levemete") => new()
    {
        Id = "wf-watchdog-loop",
        Name = "Watchdog Loop Test",
        Nodes =
        [
            new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
            new WorkflowNode
            {
                Id = "n_while",
                Type = "core.while",
                Label = "Loop",
                Config = new Dictionary<string, WorkflowValue>
                {
                    ["condition"] = WorkflowValue.FromString("true"),
                    ["maxIterations"] = WorkflowValue.FromInt(maxIterations)
                }
            },
            new WorkflowNode
            {
                Id = "n_interact",
                Type = "game.interactNpc",
                Label = nodeLabel,
                Config = new Dictionary<string, WorkflowValue>
                {
                    ["dataId"] = WorkflowValue.FromInt(1037282),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["expectedAddon"] = WorkflowValue.FromString(""),
                    ["settleMs"] = WorkflowValue.FromInt(0)
                }
            }
        ],
        Edges =
        [
            new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_interact", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e3", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" }
        ]
    };

    [Fact]
    public async Task Watchdog_PausesAndLogsWarn_AfterNStagnantGameNodeRepetitions()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                TerritoryType = 962,
                Gil = 50_000,
                LeveAllowances = 10,
                AcceptedLeveQuests = 1
            }
        };

        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5);

        var firstPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdogWarnCount = 0;
        runner.LogAdded += entry =>
        {
            if (entry.Level == "WARN" && entry.Message.Contains("Safety Watchdog", StringComparison.Ordinal))
                Interlocked.Increment(ref watchdogWarnCount);
        };
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status != RunStatus.Paused)
                return;

            var count = Volatile.Read(ref watchdogWarnCount);
            if (count >= 1)
                firstPause.TrySetResult(true);
            if (count >= 2)
                secondPause.TrySetResult(true);
        };

        var graph = BuildWhileGameLoopGraph(maxIterations: 20, nodeLabel: "Interact Levemete");
        var runTask = runner.StartAsync(graph);

        try
        {
            await firstPause.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Assert.Fail("Expected watchdog to pause stagnant game.* loop.");
        }

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Paused, snap.Status);
        Assert.Contains("Safety Watchdog: possible stuck loop on 'Interact Levemete'", snap.StatusReason);
        Assert.Equal(5, gw.InteractCalls);

        var warnLogs = runner.RecentLogs.Where(static l => l.Level == "WARN" && l.Message.Contains("Safety Watchdog")).ToList();
        Assert.Single(warnLogs);

        // Resuming resets the stagnation counter and allows another 5 stagnant repetitions before pausing again
        runner.Resume();

        try
        {
            await secondPause.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Assert.Fail("Expected watchdog to pause again after next 5 stagnant repetitions.");
        }

        Assert.Equal(10, gw.InteractCalls);

        runner.Stop("Test cleanup");
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Watchdog_DisabledWhenThresholdIsZero_CompletesLoopWithoutPausing()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 0);

        Assert.Equal(0, runner.StuckWatchdogThreshold);

        var graph = BuildWhileGameLoopGraph(maxIterations: 12);
        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(12, gw.InteractCalls);
        Assert.DoesNotContain(runner.RecentLogs, static l => l.Message.Contains("Safety Watchdog"));
    }

    [Theory]
    [InlineData("gil")]
    [InlineData("leves")]
    [InlineData("accepted")]
    [InlineData("territory")]
    [InlineData("addons")]
    public async Task Watchdog_HasZeroFalsePositives_WhenObservableGameStateChanges(string changeKind)
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                TerritoryType = 962,
                Gil = 1000,
                LeveAllowances = 100,
                AcceptedLeveQuests = 0,
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            }
        };

        var tick = 0;
        gw.InteractOverrideAsync = (_, _) =>
        {
            tick++;
            gw.LatestSnapshot = changeKind switch
            {
                "gil" => gw.LatestSnapshot with { Gil = gw.LatestSnapshot.Gil + 500 },
                "leves" => gw.LatestSnapshot with { LeveAllowances = gw.LatestSnapshot.LeveAllowances - 1 },
                "accepted" => gw.LatestSnapshot with { AcceptedLeveQuests = tick % 2 },
                "territory" => gw.LatestSnapshot with { TerritoryType = (uint)(960 + (tick % 3)) },
                "addons" => gw.LatestSnapshot with
                {
                    VisibleAddons = (tick % 2 == 1)
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SelectString" }
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                },
                _ => gw.LatestSnapshot
            };
            return Task.FromResult(true);
        };

        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5);

        var graph = BuildWhileGameLoopGraph(maxIterations: 12);
        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(12, gw.InteractCalls);
        Assert.DoesNotContain(runner.RecentLogs, static l => l.Message.Contains("Safety Watchdog"));
    }

    [Fact]
    public async Task Watchdog_HasZeroFalsePositives_WhenDifferentGameNodesAlternate()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5);

        var graph = new WorkflowGraph
        {
            Id = "wf-alt-game",
            Name = "Alternating Game Nodes",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
                new WorkflowNode
                {
                    Id = "n_while",
                    Type = "core.while",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromInt(10)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Label = "Interact NPC",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_talk",
                    Type = "game.talkAdvance",
                    Label = "Advance Talk",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["skipIfClosed"] = WorkflowValue.FromBool(true),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "n_talk", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(10, gw.InteractCalls);
    }

    [Fact]
    public async Task Watchdog_PausesOnStagnantErrorRecoveryLoop()
    {
        var gw = new FakeGameGateway { InteractOverrideAsync = (_, _) => Task.FromResult(false) };
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5);

        var pausedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused)
                pausedSignal.TrySetResult(true);
        };

        var graph = new WorkflowGraph
        {
            Id = "wf-err-loop",
            Name = "Stuck Error Loop",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Label = "Retry NPC",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_interact", FromPort = "exec.error", ToNode = "n_interact", ToPort = "exec.in" }
            ]
        };

        var runTask = runner.StartAsync(graph);

        try
        {
            await pausedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Assert.Fail("Expected watchdog to pause stagnant error-recovery loop.");
        }

        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Contains("Retry NPC", runner.LatestSnapshot.StatusReason);
        Assert.Equal(5, gw.InteractCalls);

        runner.Stop("Test cleanup");
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(4, 5)]
    [InlineData(5, 5)]
    [InlineData(25, 25)]
    [InlineData(100, 100)]
    [InlineData(500, 100)]
    public void StuckWatchdogThreshold_NormalizesToZeroOrRange5To100(int raw, int expected)
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        runner.StuckWatchdogThreshold = raw;
        Assert.Equal(expected, runner.StuckWatchdogThreshold);
    }

    [Fact]
    public async Task RunSnapshot_PopulatesActiveNodeLabelForMiniHud()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        var observedLabels = new ConcurrentQueue<string?>();
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Running)
                observedLabels.Enqueue(snap.ActiveNodeLabel);
        };

        var graph = BuildWhileGameLoopGraph(maxIterations: 1, nodeLabel: "Talk to Grigge");
        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("Start", observedLabels);
        Assert.Contains("Talk to Grigge", observedLabels);
    }

    [Fact]
    public async Task Watchdog_DoesNotTriggerDuringDryRunLoop()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5);

        var graph = BuildWhileGameLoopGraph(maxIterations: 10);
        await runner.StartAsync(graph, new RunStartOptions(DryRun: true)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(0, gw.InteractCalls);
        Assert.DoesNotContain(runner.RecentLogs, static l => l.Message.Contains("Safety Watchdog", StringComparison.Ordinal));
    }
}
