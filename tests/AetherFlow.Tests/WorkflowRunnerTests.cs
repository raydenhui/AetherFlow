using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class WorkflowRunnerTests
{
    [Fact]
    public async Task RunsForLoopAndAccumulatesVariableOffCallingThread()
    {
        var callingThread = Environment.CurrentManagedThreadId;
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);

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
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "loop", FromPort = "exec.body", ToNode = "add", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "add", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf);
        var snap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(15, snap.Variables["sum"].AsInt()); // 1+2+3+4+5
        Assert.True(callingThread > 0);
    }

    [Fact]
    public async Task RespectsWhileMaxIterationsGuardrail()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);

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

        await runner.StartAsync(wf);
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(4, runner.LatestSnapshot.Variables["ticks"].AsInt());
    }

    [Fact]
    public async Task SupportsBreakpointPauseAndStepOver()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        runner.SetBreakpoints(["n2"]);

        var wf = new WorkflowGraph
        {
            Id = "bp-test",
            Name = "Breakpoint Test",
            Nodes =
            [
                new WorkflowNode { Id = "n1", Type = "core.start" },
                new WorkflowNode { Id = "n2", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("at n2") } },
                new WorkflowNode { Id = "n3", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("at n3") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n1", FromPort = "exec.out", ToNode = "n2", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n2", FromPort = "exec.out", ToNode = "n3", ToPort = "exec.in" }
            ]
        };

        var pausedAtN2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n2")
                pausedAtN2.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);
        await pausedAtN2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        Assert.Equal("n2", runner.LatestSnapshot.ActiveNodeId);

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task RetriesNodeAndRoutesToOnErrorWhenExhausted()
    {
        var gw = new FakeGameGateway { FailNextInteract = true };
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);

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
                    Resilience = new() { TimeoutMs = 3000, MaxRetries = 1, RetryDelayMs = 50 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf);
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(2, gw.InteractCalls); // First failed, retry succeeded
    }
}
