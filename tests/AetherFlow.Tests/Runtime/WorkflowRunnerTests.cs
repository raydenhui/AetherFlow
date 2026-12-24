using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class WorkflowRunnerTests
{
    [Fact]
    public async Task RunsForLoopAndAccumulatesVariableWithDeterministicElapsedMs()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.tick", (_, _) =>
        {
            clock.AdvanceMilliseconds(25);
            return Task.FromResult(NodeResult.Next());
        }));

        using var runner = new WorkflowRunner(registry, gw, time: clock);

        var wf = new WorkflowGraph
        {
            Id = "for-sum",
            Name = "For Loop Sum",
            Variables = new()
            {
                ["sum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "loop",
                    Type = "core.for",
                    Config = new()
                    {
                        ["from"] = WorkflowValue.FromInt(1),
                        ["to"] = WorkflowValue.FromInt(6),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "add",
                    Type = "core.setVariable",
                    Config = new()
                    {
                        ["name"] = WorkflowValue.FromString("sum"),
                        ["expression"] = WorkflowValue.FromString("vars.sum + vars.i")
                    }
                },
                new WorkflowNode { Id = "tick", Type = "test.tick" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "loop", FromPort = "exec.body", ToNode = "add", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "add", FromPort = "exec.out", ToNode = "tick", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "tick", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        var snap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(15, snap.Variables["sum"].AsInt()); // 1+2+3+4+5
        Assert.Equal(125.0, snap.ElapsedMs, 1); // 5 iterations * 25ms
        Assert.NotNull(snap.StartedAtUtc);
        Assert.NotNull(snap.FinishedAtUtc);
        Assert.Single(runner.RecentRuns);
        Assert.Equal(125.0, runner.RecentRuns[0].DurationMs, 1);
    }

    [Fact]
    public async Task RespectsWhileMaxIterationsGuardrail()
    {
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());

        var wf = new WorkflowGraph
        {
            Id = "while-cap",
            Name = "While Cap Test",
            Variables = new() { ["ticks"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "w",
                    Type = "core.while",
                    Config = new()
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromInt(4)
                    }
                },
                new WorkflowNode
                {
                    Id = "inc",
                    Type = "core.setVariable",
                    Config = new()
                    {
                        ["name"] = WorkflowValue.FromString("ticks"),
                        ["expression"] = WorkflowValue.FromString("vars.ticks + 1")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "w", FromPort = "exec.body", ToNode = "inc", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "inc", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(4, runner.LatestSnapshot.Variables["ticks"].AsInt());
        Assert.True(runner.LatestSnapshot.NodePins["w"].Outputs["stoppedByCap"].AsBool());
    }

    [Fact]
    public async Task BreakpointAndStepOverAdvancesSingleNodeAtATimeThroughCompletion()
    {
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());
        runner.SetBreakpoints(["n2"]);

        var wf = GraphBuilders.LinearLogs("step-linear", "n2", "n3", "n4");

        var pausedAtN2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAtN3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAtN4 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        runner.SnapshotChanged += s =>
        {
            if (s.Status != RunStatus.Paused) return;
            if (s.ActiveNodeId == "n2") pausedAtN2.TrySetResult(true);
            if (s.ActiveNodeId == "n3") pausedAtN3.TrySetResult(true);
            if (s.ActiveNodeId == "n4") pausedAtN4.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);

        await pausedAtN2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Equal("n2", runner.LatestSnapshot.ActiveNodeId);

        runner.StepOver();
        await pausedAtN3.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("n3", runner.LatestSnapshot.ActiveNodeId);
        Assert.Equal("Stepped", runner.LatestSnapshot.StatusReason);

        runner.StepOver();
        await pausedAtN4.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("n4", runner.LatestSnapshot.ActiveNodeId);

        runner.StepOver();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task StepOverPausesOnOnErrorRecoveryNodeWhenSteppedNodeFaults()
    {
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.fail", (_, _) =>
            Task.FromResult(NodeResult.Fault("SIMULATED_FAULT", "boom"))));

        using var runner = new WorkflowRunner(registry, new FakeGameGateway());
        runner.SetBreakpoints(["n_fail"]);

        var wf = new WorkflowGraph
        {
            Id = "step-error",
            Name = "Step Over Error",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "n_fail", Type = "test.fail" },
                new WorkflowNode { Id = "n_recover", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("recovered") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_fail", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_fail", FromPort = "exec.error", ToNode = "n_recover", ToPort = "exec.in" }
            ]
        };

        var pausedAtFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAtRecover = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n_fail") pausedAtFail.TrySetResult(true);
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n_recover") pausedAtRecover.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);
        await pausedAtFail.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.StepOver();
        await pausedAtRecover.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("n_recover", runner.LatestSnapshot.ActiveNodeId);
        Assert.Equal("SIMULATED_FAULT", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task DeterministicTimeoutViaManualTimeProviderRoutesToOnError()
    {
        var clock = new ManualTimeProvider();
        var registry = new BuiltInNodeRegistry();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        registry.Register(new DelegateNodeHandler("test.hang", async (_, ct) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return NodeResult.Next();
        }));

        using var runner = new WorkflowRunner(registry, new FakeGameGateway(), time: clock);

        var wf = new WorkflowGraph
        {
            Id = "timeout-test",
            Name = "Timeout Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "hang",
                    Type = "test.hang",
                    Resilience = new() { TimeoutMs = 1500, MaxRetries = 0, RetryDelayMs = 50 }
                },
                new WorkflowNode { Id = "rec", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("timed out") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "hang", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "hang", FromPort = "exec.error", ToNode = "rec", ToPort = "exec.in" }
            ]
        };

        var runTask = runner.StartAsync(wf);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForActiveTimersAsync(1);

        clock.AdvanceMilliseconds(1500);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("TIMEOUT", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
        Assert.Equal("faulted", runner.LatestSnapshot.NodePins["hang"].Status);
        Assert.Equal("TIMEOUT", runner.LatestSnapshot.NodePins["hang"].ErrorCode);
    }

    [Fact]
    public async Task RetriesNodeWithManualTimeProviderAndSucceedsOnSecondAttempt()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { FailNextInteract = true };
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw, time: clock);

        var wf = new WorkflowGraph
        {
            Id = "retry-test",
            Name = "Retry Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "npc",
                    Type = "game.interactNpc",
                    Config = new() { ["dataId"] = WorkflowValue.FromInt(1037282), ["settleMs"] = WorkflowValue.FromInt(0) },
                    Resilience = new() { TimeoutMs = 3000, MaxRetries = 1, RetryDelayMs = 200 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" }
            ]
        };

        var retryingLogged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.LogAdded += entry =>
        {
            if (entry.Message.Contains("retrying in", StringComparison.OrdinalIgnoreCase))
                retryingLogged.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);
        // Wait until attempt 1 has failed, logged retry, and armed Task.Delay(200) alongside timeoutCts (2 timers)
        await retryingLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForActiveTimersAsync(2);
        clock.AdvanceMilliseconds(200);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(2, gw.InteractCalls);
    }

    [Fact]
    public async Task ExpressionErrorFailsFastWithoutConsumingRetries()
    {
        var attempts = 0;
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.badExpr", async (ctx, ct) =>
        {
            attempts++;
            await ctx.Expressions.EvaluateAsync("10 / 0", ctx.CreateExpressionContext(), ct);
            return NodeResult.Next();
        }));

        using var runner = new WorkflowRunner(registry, new FakeGameGateway());
        var wf = new WorkflowGraph
        {
            Id = "expr-fast-fail",
            Name = "Expr Fast Fail",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "bad",
                    Type = "test.badExpr",
                    Resilience = new() { TimeoutMs = 5000, MaxRetries = 5, RetryDelayMs = 500 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "bad", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Faulted, runner.LatestSnapshot.Status);
        Assert.Equal(1, attempts);
        Assert.Equal("EXPRESSION_ERROR", runner.LatestSnapshot.NodePins["bad"].ErrorCode);
    }

    [Fact]
    public async Task StopPreservesCustomReasonAndTerminalStateCannotBeClobbered()
    {
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());
        runner.SetBreakpoints(["n2"]);

        var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n2")
                paused.TrySetResult(true);
        };

        var wf = GraphBuilders.LinearLogs("stop-reason", "n2", "n3");
        var runTask = runner.StartAsync(wf);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const string customReason = "Emergency Stop: zone hazard";
        runner.Stop(customReason);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.Equal(customReason, runner.LatestSnapshot.StatusReason);
        Assert.Equal(customReason, runner.RecentRuns[^1].StatusReason);

        // Late Pause/Resume/StepOver calls must NOT clobber terminal Aborted status
        runner.Pause("late pause");
        runner.Resume();
        runner.StepOver();
        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.Equal(customReason, runner.LatestSnapshot.StatusReason);
    }

    [Fact]
    public async Task DisposeDuringActiveRunCancelsCleanlyWithoutObjectDisposedException()
    {
        var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());
        runner.SetBreakpoints(["n2"]);

        var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused) paused.TrySetResult(true);
        };

        var wf = GraphBuilders.LinearLogs("dispose-active", "n2");
        var runTask = runner.StartAsync(wf);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.Dispose();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.Equal("Runner disposed", runner.LatestSnapshot.StatusReason);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.StartAsync(wf));
    }

    [Fact]
    public async Task RecentRunsCapsAtMaxRunHistoryAndRecentLogsCapsAtMaxLogEntriesWithRunId()
    {
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());
        var wf = GraphBuilders.MinimalWorkflow("hist-wf");

        for (var i = 0; i < WorkflowRunner.MaxRunHistory + 5; i++)
            await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunner.MaxRunHistory, runner.RecentRuns.Count);
        Assert.All(runner.RecentRuns, r => Assert.Equal(RunStatus.Completed, r.Status));

        // Verify log cap (250) and RunId stamping using a loop logging 280 times
        var logWf = new WorkflowGraph
        {
            Id = "log-cap",
            Name = "Log Cap",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "f", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(280), ["step"] = WorkflowValue.FromInt(1) } },
                new WorkflowNode { Id = "l", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("m {{ vars.i }}") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "l", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "l", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(logWf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkflowRunner.MaxLogEntries, runner.RecentLogs.Count);
        Assert.All(runner.RecentLogs, entry => Assert.False(string.IsNullOrWhiteSpace(entry.RunId)));
    }

    [Fact]
    public async Task IsolatesSubscriberExceptionsAndRejectsConcurrentOrInvalidStart()
    {
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway());
        runner.SnapshotChanged += _ => throw new InvalidOperationException("ui crash");
        runner.LogAdded += _ => throw new InvalidOperationException("log ui crash");

        // Invalid workflow rejected
        var invalid = new WorkflowGraph { Id = "bad", Name = "Bad", Nodes = [] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(invalid));

        // Subscriber crash does not stop valid execution
        var wf = GraphBuilders.LinearLogs("safe-sub", "n2");
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);

        // Concurrent StartAsync rejected while running
        runner.SetBreakpoints(["n2"]);
        var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s => { if (s.Status == RunStatus.Paused) paused.TrySetResult(true); };

        var active = runner.StartAsync(wf);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(wf));

        runner.Stop("done");
        await active.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
