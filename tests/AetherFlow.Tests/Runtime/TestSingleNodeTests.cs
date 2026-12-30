using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class TestSingleNodeTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Fact]
    public async Task TestSingleNode_CoreStart_ReturnsCompletedPinWithStartedTimestamp()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = WorkflowGraphEditor.CreateBlank("test-start", "Test Start");

        var pin = await runner.TestSingleNodeAsync(wf, "n_start");

        Assert.Equal("n_start", pin.NodeId);
        Assert.Equal("completed", pin.Status);
        Assert.True(pin.Outputs.ContainsKey("startedAtUtc"));
    }

    [Fact]
    public async Task TestSingleNode_SetVariableWithOverrides_ComputesExpressionOutput()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = new WorkflowGraph
        {
            Id = "test-var",
            Name = "Test Var",
            Variables = new(StringComparer.Ordinal)
            {
                ["x"] = new() { Type = "int", Default = WorkflowValue.FromInt(5) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("result"),
                        ["expression"] = WorkflowValue.FromString("vars.x * 3 + 1")
                    }
                }
            ]
        };

        var pinDefault = await runner.TestSingleNodeAsync(wf, "n_set");
        Assert.Equal("completed", pinDefault.Status);
        Assert.Equal(16L, pinDefault.Outputs["result"].AsInt());

        var pinOverride = await runner.TestSingleNodeAsync(
            wf,
            "n_set",
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["x"] = WorkflowValue.FromInt(10) });
        Assert.Equal("completed", pinOverride.Status);
        Assert.Equal(31L, pinOverride.Outputs["result"].AsInt());
    }

    [Fact]
    public async Task TestSingleNode_IfNode_EvaluatesConditionAgainstLiveSnapshot()
    {
        var gw = new FakeGameGateway();
        gw.LatestSnapshot = gw.LatestSnapshot with { LeveAllowances = 12 };
        using var runner = new WorkflowRunner(_registry, gw);

        var wf = new WorkflowGraph
        {
            Id = "test-if",
            Name = "Test If",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("leveAllowances() >= 10")
                    }
                }
            ]
        };

        var pin = await runner.TestSingleNodeAsync(wf, "n_if");
        Assert.Equal("completed", pin.Status);
        Assert.True(pin.Outputs["result"].AsBool());
    }

    [Fact]
    public async Task TestSingleNode_LogNode_RecordsMessageInRunnerLogs()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = new WorkflowGraph
        {
            Id = "test-log",
            Name = "Test Log",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("WARN"),
                        ["message"] = WorkflowValue.FromString("Check {{ 2 + 2 }}")
                    }
                }
            ]
        };

        var pin = await runner.TestSingleNodeAsync(wf, "n_log");
        Assert.Equal("completed", pin.Status);
        Assert.Contains(runner.RecentLogs, l => l.Message.Contains("Check 4", StringComparison.Ordinal));

        runner.ClearLogs();
        Assert.Empty(runner.RecentLogs);
    }

    [Fact]
    public async Task TestSingleNode_GhostNode_ReturnsFaultedPinWithoutThrowing()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = new WorkflowGraph
        {
            Id = "test-ghost",
            Name = "Test Ghost",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "n_ghost", Type = "unloaded.packNode" }
            ]
        };

        var pin = await runner.TestSingleNodeAsync(wf, "n_ghost");
        Assert.Equal("faulted", pin.Status);
        Assert.Equal("UNKNOWN_NODE_TYPE", pin.ErrorCode);
    }

    [Fact]
    public async Task TestSingleNode_InvalidExpression_ReturnsFaultedPinWithExpressionError()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = new WorkflowGraph
        {
            Id = "test-expr-err",
            Name = "Test Expr Err",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("((1 + )") }
                }
            ]
        };

        var pin = await runner.TestSingleNodeAsync(wf, "n_if");
        Assert.Equal("faulted", pin.Status);
        Assert.Equal("EXPRESSION_ERROR", pin.ErrorCode);
    }

    [Fact]
    public async Task TestSingleNode_MissingNodeId_ThrowsInvalidOperationException()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = WorkflowGraphEditor.CreateBlank("test-missing", "Test Missing");

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.TestSingleNodeAsync(wf, "does_not_exist"));
    }

    [Fact]
    public async Task TestSingleNode_TimeoutHonorsNodeResilienceUsingManualTimeProvider()
    {
        var gw = new FakeGameGateway();
        var time = new ManualTimeProvider();
        using var runner = new WorkflowRunner(_registry, gw, time: time);

        var wf = new WorkflowGraph
        {
            Id = "test-timeout",
            Name = "Test Timeout",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_wait",
                    Type = "core.waitUntil",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("false"),
                        ["pollIntervalMs"] = WorkflowValue.FromInt(50)
                    },
                    Resilience = new() { TimeoutMs = 200, MaxRetries = 0, RetryDelayMs = 50 }
                }
            ]
        };

        var task = runner.TestSingleNodeAsync(wf, "n_wait");
        for (var i = 0; i < 4; i++)
        {
            await time.WaitForActiveTimersAsync(2);
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        var pin = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("faulted", pin.Status);
        Assert.Equal("TIMEOUT", pin.ErrorCode);
    }

    [Fact]
    public async Task TestSingleNode_DoesNotModifyIdleRunnerSnapshotStatus()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = WorkflowGraphEditor.CreateBlank("test-isolated", "Test Isolated");

        Assert.Equal(RunStatus.Idle, runner.LatestSnapshot.Status);
        _ = await runner.TestSingleNodeAsync(wf, "n_start");
        Assert.Equal(RunStatus.Idle, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task StartAsync_WithStartPaused_PausesAtStartWithoutMutatingBreakpoints()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw);
        var wf = new WorkflowGraph
        {
            Id = "step-paused-wf",
            Name = "Step Paused",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Hello step") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };

        var runTask = runner.StartAsync(wf, startPaused: true);

        await WaitForSnapshotAsync(
            runner,
            static s => s.Status == RunStatus.Paused && s.ActiveNodeId == "n_start");

        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Empty(runner.LatestSnapshot.Breakpoints);

        // Step once past core.start -> pauses before n_log
        await WaitForSnapshotAsync(
            runner,
            static s => s.Status == RunStatus.Paused && s.ActiveNodeId == "n_log",
            trigger: runner.StepOver);

        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Equal("n_log", runner.LatestSnapshot.ActiveNodeId);
        Assert.Empty(runner.LatestSnapshot.Breakpoints);

        // Resume to completion
        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Empty(runner.LatestSnapshot.Breakpoints);
    }

    private static async Task<RunSnapshot> WaitForSnapshotAsync(
        WorkflowRunner runner,
        Func<RunSnapshot, bool> predicate,
        Action? trigger = null,
        TimeSpan? timeout = null)
    {
        var tcs = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(RunSnapshot snap)
        {
            if (predicate(snap))
                tcs.TrySetResult(snap);
        }

        runner.SnapshotChanged += Handler;
        try
        {
            trigger?.Invoke();
            var current = runner.LatestSnapshot;
            if (predicate(current))
                return current;

            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
        }
        finally
        {
            runner.SnapshotChanged -= Handler;
        }
    }
}
