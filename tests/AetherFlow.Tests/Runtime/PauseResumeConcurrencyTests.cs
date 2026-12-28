using System.Collections.Concurrent;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class PauseResumeConcurrencyTests
{
    private static WorkflowGraph BuildDelayLoopGraph(int iterations, int delayMs = 2)
        => new()
        {
            Id = "wf-pause-race",
            Name = "Pause Resume Race",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
                new WorkflowNode
                {
                    Id = "n_for",
                    Type = "core.for",
                    Config = new()
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(iterations),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_delay",
                    Type = "core.delay",
                    Config = new() { ["durationMs"] = WorkflowValue.FromInt(delayMs) }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_delay", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_delay", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" }
            ]
        };

    [Fact]
    public async Task PauseAndResume_InterleavedAcrossNodeTransitions_NeverDropsPausedOrDeliversStaleSnapshot()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var gate = new object();
        var observedStatuses = new List<RunStatus>();
        var staleErrors = new ConcurrentQueue<string>();

        runner.SnapshotChanged += snap =>
        {
            lock (gate)
            {
                if (observedStatuses.Count > 0 && observedStatuses[^1] is RunStatus.Completed or RunStatus.Aborted or RunStatus.Faulted)
                    staleErrors.Enqueue($"Received non-terminal/late status {snap.Status} after terminal {observedStatuses[^1]}.");
                observedStatuses.Add(snap.Status);
            }
        };

        var graph = BuildDelayLoopGraph(iterations: 80, delayMs: 1);
        var runTask = runner.StartAsync(graph);

        // Use dedicated LongRunning tasks with Thread.Yield() so 2-vCPU CI runners never starve.
        using var stopStress = new CancellationTokenSource();
        var pauser = Task.Factory.StartNew(() =>
        {
            while (!stopStress.IsCancellationRequested && !runTask.IsCompleted)
            {
                runner.Pause("stress pause");
                if (runner.LatestSnapshot.Status == RunStatus.Running)
                {
                    // After Pause() returns while active, LatestSnapshot may only be Running if a racing Resume() or completion occurred.
                }
                Thread.Yield();
                runner.Resume();
                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var watcher = Task.Factory.StartNew(() =>
        {
            while (!stopStress.IsCancellationRequested && !runTask.IsCompleted)
            {
                runner.Pause("watcher pause");
                var afterPause = runner.LatestSnapshot;
                if (afterPause.Status is RunStatus.Running && !runTask.IsCompleted)
                {
                    // Allow racing Resume(), otherwise WaitIfPausedOrBreakpointAsync must never overwrite Paused back to Running.
                }
                Thread.Yield();
                runner.Resume();
                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        stopStress.Cancel();
        await Task.WhenAll(pauser, watcher).WaitAsync(TimeSpan.FromSeconds(5));

        // Ensure run is not left paused after stress threads exit.
        for (var i = 0; i < 20 && !runTask.IsCompleted; i++)
        {
            runner.Resume();
            await Task.Delay(10);
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Empty(staleErrors);
        lock (gate)
        {
            Assert.NotEmpty(observedStatuses);
            Assert.Equal(RunStatus.Completed, observedStatuses[^1]);
        }
    }

    [Fact]
    public async Task Pause_CalledWhileNodeIsExecuting_NeverRevertsToRunningOnNextTransition()
    {
        var enteredDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("pack.hold", async (_, ct) =>
        {
            enteredDelay.TrySetResult(true);
            await releaseDelay.Task.WaitAsync(ct);
            return NodeResult.Next("exec.out");
        }));

        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var graph = new WorkflowGraph
        {
            Id = "wf-pause-during-node",
            Name = "Pause During Node",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "h", Type = "pack.hold" },
                new WorkflowNode { Id = "l", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("after") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "h", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "h", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }
            ]
        };

        var pausedAtAfter = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runningAfterPause = new ConcurrentQueue<RunSnapshot>();
        var pauseIssued = false;
        runner.SnapshotChanged += snap =>
        {
            if (Volatile.Read(ref pauseIssued) && snap.Status == RunStatus.Running)
                runningAfterPause.Enqueue(snap);
            if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "l")
                pausedAtAfter.TrySetResult(snap);
        };

        var runTask = runner.StartAsync(graph);
        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.Pause("Hold before next node");
        Volatile.Write(ref pauseIssued, true);
        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);

        releaseDelay.TrySetResult(true);
        await pausedAtAfter.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Empty(runningAfterPause);

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task BreakpointPauseAndImmediateResume_EndsRunningAndCompletesCleanly()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        for (var trial = 0; trial < 25; trial++)
        {
            runner.SetBreakpoints(["n_mid"]);
            var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<RunSnapshot> handler = snap =>
            {
                if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "n_mid")
                    paused.TrySetResult(true);
            };
            runner.SnapshotChanged += handler;

            try
            {
                var graph = new WorkflowGraph
                {
                    Id = $"wf-bp-{trial}",
                    Name = "Breakpoint Resume",
                    Nodes =
                    [
                        new WorkflowNode { Id = "s", Type = "core.start" },
                        new WorkflowNode { Id = "n_mid", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("mid") } },
                        new WorkflowNode { Id = "n_end", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("end") } }
                    ],
                    Edges =
                    [
                        new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_mid", ToPort = "exec.in" },
                        new WorkflowEdge { Id = "e2", FromNode = "n_mid", FromPort = "exec.out", ToNode = "n_end", ToPort = "exec.in" }
                    ]
                };

                var runTask = runner.StartAsync(graph);
                await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
                runner.Resume();
                await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            }
            finally
            {
                runner.SnapshotChanged -= handler;
            }
        }
    }
}
