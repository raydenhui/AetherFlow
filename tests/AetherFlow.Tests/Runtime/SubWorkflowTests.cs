using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class SubWorkflowTests
{
    [Fact]
    public async Task IsolatesChildVariablesAndCopiesOutputBindingsBackToParent()
    {
        var child = new WorkflowGraph
        {
            Id = "child-math",
            Name = "Child Math",
            Variables = new()
            {
                ["input"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["shared"] = new() { Type = "string", Default = WorkflowValue.FromString("child-default") },
                ["result"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "cs", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c_mutate_shared",
                    Type = "core.setVariable",
                    Config = new() { ["name"] = WorkflowValue.FromString("shared"), ["expression"] = WorkflowValue.FromString("\"child-mutated\"") }
                },
                new WorkflowNode
                {
                    Id = "c_compute",
                    Type = "core.setVariable",
                    Config = new() { ["name"] = WorkflowValue.FromString("result"), ["expression"] = WorkflowValue.FromString("vars.input * 3 + 1") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "ce1", FromNode = "cs", FromPort = "exec.out", ToNode = "c_mutate_shared", ToPort = "exec.in" },
                new WorkflowEdge { Id = "ce2", FromNode = "c_mutate_shared", FromPort = "exec.out", ToNode = "c_compute", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "parent-wf",
            Name = "Parent",
            Variables = new()
            {
                ["x"] = new() { Type = "int", Default = WorkflowValue.FromInt(10) },
                ["shared"] = new() { Type = "string", Default = WorkflowValue.FromString("parent-original") },
                ["answer"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ps", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "p_call",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-math"),
                        ["inputBindings"] = WorkflowValue.FromString("input=vars.x + 2"),
                        ["outputBindings"] = WorkflowValue.FromString("answer=result")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "pe1", FromNode = "ps", FromPort = "exec.out", ToNode = "p_call", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway(), workflowResolver: resolver);

        await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));
        var snap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, snap.Status);
        // (10 + 2) * 3 + 1 = 37
        Assert.Equal(37, snap.Variables["answer"].AsInt());
        // Unbound child variable mutation must NOT leak into parent
        Assert.Equal("parent-original", snap.Variables["shared"].AsString());
        Assert.Equal("child-math", snap.NodePins["p_call"].Outputs["workflowId"].AsString());
        Assert.Equal(37, snap.NodePins["p_call"].Outputs["answer"].AsInt());
    }

    [Fact]
    public async Task SupportsJsonBindingsAndPopulatesNestedCallStackSnapshot()
    {
        var leaf = new WorkflowGraph
        {
            Id = "wf-leaf",
            Name = "Leaf",
            Variables = new()
            {
                ["n"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["outVal"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ls", Type = "core.start" },
                new WorkflowNode { Id = "l_work", Type = "core.setVariable", Config = new() { ["name"] = WorkflowValue.FromString("outVal"), ["expression"] = WorkflowValue.FromString("vars.n + 100") } }
            ],
            Edges = [new WorkflowEdge { Id = "le1", FromNode = "ls", FromPort = "exec.out", ToNode = "l_work", ToPort = "exec.in" }]
        };

        var mid = new WorkflowGraph
        {
            Id = "wf-mid",
            Name = "Mid",
            Variables = new()
            {
                ["seed"] = new() { Type = "int", Default = WorkflowValue.FromInt(5) },
                ["outVal"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ms", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m_call",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-leaf"),
                        ["inputBindings"] = WorkflowValue.FromString("""{"n":"{{ vars.seed * 2 }}"}"""),
                        ["outputBindings"] = WorkflowValue.FromString("""{"outVal":"outVal"}""")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "me1", FromNode = "ms", FromPort = "exec.out", ToNode = "m_call", ToPort = "exec.in" }]
        };

        var root = new WorkflowGraph
        {
            Id = "wf-root",
            Name = "Root",
            Variables = new() { ["final"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) } },
            Nodes =
            [
                new WorkflowNode { Id = "rs", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "r_call",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-mid"),
                        ["inputBindings"] = WorkflowValue.FromString("""{"seed":7}"""),
                        ["outputBindings"] = WorkflowValue.FromString("final=outVal")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "re1", FromNode = "rs", FromPort = "exec.out", ToNode = "r_call", ToPort = "exec.in" }]
        };

        var resolver = new InMemoryWorkflowResolver(root, mid, leaf);
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway(), workflowResolver: resolver);
        runner.SetBreakpoints(["wf-leaf:l_work"]);

        IReadOnlyList<ExecutionFrameSnapshot>? observedStack = null;
        var pausedAtLeaf = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "l_work")
            {
                observedStack = s.CallStack;
                pausedAtLeaf.TrySetResult(true);
            }
        };

        var runTask = runner.StartAsync(root);
        await pausedAtLeaf.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(observedStack);
        Assert.Equal(3, observedStack!.Count);
        Assert.Equal(("wf-root", 0), (observedStack[0].WorkflowId, observedStack[0].Depth));
        Assert.Equal(("wf-mid", 1), (observedStack[1].WorkflowId, observedStack[1].Depth));
        Assert.Equal(("wf-leaf", 2), (observedStack[2].WorkflowId, observedStack[2].Depth));

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(114, runner.LatestSnapshot.Variables["final"].AsInt()); // (7 * 2) + 100
    }

    [Fact]
    public async Task ExceedingMaxCallDepthRoutesCallDepthExceededToExecError()
    {
        // Use a dynamic template workflowId so static cycle validation permits running,
        // exercising the runtime MaxCallDepth (16) guard cleanly.
        var recursive = new WorkflowGraph
        {
            Id = "wf-recurse",
            Name = "Dynamic Recursion",
            Variables = new()
            {
                ["selfId"] = new() { Type = "string", Default = WorkflowValue.FromString("wf-recurse") },
                ["caughtCode"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call_self",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("{{ vars.selfId }}")
                    }
                },
                new WorkflowNode
                {
                    Id = "on_err",
                    Type = "core.setVariable",
                    Config = new()
                    {
                        ["name"] = WorkflowValue.FromString("caughtCode"),
                        ["expression"] = WorkflowValue.FromString("vars.lastErrorCode")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call_self", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call_self", FromPort = "exec.error", ToNode = "on_err", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(recursive);
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway(), workflowResolver: resolver);

        await runner.StartAsync(recursive).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        // The deepest frame routed CALL_DEPTH_EXCEEDED to on_err and unwound cleanly back to root.
        Assert.Equal("CALL_DEPTH_EXCEEDED",
            runner.RecentLogs.FirstOrDefault(l => l.Message.Contains("CALL_DEPTH_EXCEEDED", StringComparison.Ordinal))?.Message is not null
                ? "CALL_DEPTH_EXCEEDED"
                : string.Empty);
    }

    [Fact]
    public async Task UnhandledChildFaultUnwindsCallStackToParentOnErrorPort()
    {
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.childBoom", (_, _) =>
            Task.FromResult(NodeResult.Fault("CHILD_ERR", "child exploded"))));

        var child = new WorkflowGraph
        {
            Id = "wf-boom",
            Name = "Boom Child",
            Nodes =
            [
                new WorkflowNode { Id = "cs", Type = "core.start" },
                new WorkflowNode { Id = "cb", Type = "test.childBoom" }
            ],
            Edges = [new WorkflowEdge { Id = "ce1", FromNode = "cs", FromPort = "exec.out", ToNode = "cb", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "wf-parent-catch",
            Name = "Parent Catch",
            Nodes =
            [
                new WorkflowNode { Id = "ps", Type = "core.start" },
                new WorkflowNode { Id = "pcall", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("wf-boom") } },
                new WorkflowNode { Id = "prec", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("caught {{ vars.lastErrorCode }}") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "pe1", FromNode = "ps", FromPort = "exec.out", ToNode = "pcall", ToPort = "exec.in" },
                new WorkflowEdge { Id = "pe2", FromNode = "pcall", FromPort = "exec.error", ToNode = "prec", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        using var runner = new WorkflowRunner(registry, new FakeGameGateway(), workflowResolver: resolver);

        await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("CHILD_ERR", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
        Assert.Equal("faulted", runner.LatestSnapshot.NodePins["pcall"].Status);
        Assert.Equal("CHILD_ERR", runner.LatestSnapshot.NodePins["pcall"].ErrorCode);
    }

    [Fact]
    public async Task MissingResolverAndMissingDynamicTargetFaultWithExpectedErrorCodes()
    {
        var dynamicCaller = new WorkflowGraph
        {
            Id = "wf-dyn",
            Name = "Dynamic Caller",
            Variables = new() { ["target"] = new() { Type = "string", Default = WorkflowValue.FromString("no-such-wf") } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("{{ vars.target }}") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };

        // Without resolver -> SUBWORKFLOW_RESOLVER_MISSING
        using (var runnerNoResolver = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway()))
        {
            await runnerNoResolver.StartAsync(dynamicCaller).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Faulted, runnerNoResolver.LatestSnapshot.Status);
            Assert.Equal("SUBWORKFLOW_RESOLVER_MISSING", runnerNoResolver.LatestSnapshot.NodePins["c"].ErrorCode);
        }

        // With empty resolver -> SUBWORKFLOW_NOT_FOUND
        using (var runnerEmptyResolver = new WorkflowRunner(new BuiltInNodeRegistry(), new FakeGameGateway(), workflowResolver: new InMemoryWorkflowResolver()))
        {
            await runnerEmptyResolver.StartAsync(dynamicCaller).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Faulted, runnerEmptyResolver.LatestSnapshot.Status);
            Assert.Equal("SUBWORKFLOW_NOT_FOUND", runnerEmptyResolver.LatestSnapshot.NodePins["c"].ErrorCode);
        }
    }
}
