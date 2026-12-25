using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowFlowSorterTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private static WorkflowEdge Edge(string id, string fromNode, string fromPort, string toNode) => new()
    {
        Id = id,
        FromNode = fromNode,
        FromPort = fromPort,
        ToNode = toNode,
        ToPort = "exec.in"
    };

    [Fact]
    public void Sort_NullOrEmptyGraph_ReturnsEmpty()
    {
        Assert.Empty(WorkflowFlowSorter.Sort(null, _registry));
        Assert.Empty(WorkflowFlowSorter.Sort(new WorkflowGraph { Id = "empty", Name = "Empty" }, _registry));
    }

    [Fact]
    public void Sort_LinearChain_OrdersByExecutionFlowWithZeroIndentDrift()
    {
        // Deliberately scrambled JSON node order: n3, n1, start, n2
        var wf = new WorkflowGraph
        {
            Id = "linear",
            Name = "Linear",
            Nodes =
            [
                new WorkflowNode { Id = "n3", Type = "core.log", Label = "Step 3" },
                new WorkflowNode { Id = "n1", Type = "core.log", Label = "Step 1" },
                new WorkflowNode { Id = "start", Type = "core.start", Label = "Start" },
                new WorkflowNode { Id = "n2", Type = "core.log", Label = "Step 2" }
            ],
            Edges =
            [
                Edge("e1", "start", "exec.out", "n1"),
                Edge("e2", "n1", "exec.out", "n2"),
                Edge("e3", "n2", "exec.out", "n3")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(["start", "n1", "n2", "n3"], ordered.Select(static r => r.Node.Id).ToArray());
        Assert.Equal([1, 2, 3, 4], ordered.Select(static r => r.FlowIndex).ToArray());
        Assert.All(ordered, row =>
        {
            Assert.Equal(0, row.IndentDepth);
            Assert.False(row.IsUnreachable);
            Assert.Empty(row.NonTreeRefs);
        });
        Assert.Null(ordered[0].IncomingPort);
        Assert.Equal("exec.out", ordered[1].IncomingPort);
        Assert.Equal("start", ordered[1].ParentNodeId);
    }

    [Fact]
    public void Sort_IfBranchAndErrorPort_FollowsCanonicalPortPriorityAndIndentsBranches()
    {
        var wf = new WorkflowGraph
        {
            Id = "if-branch",
            Name = "If Branch",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "cond", Type = "core.if" },
                new WorkflowNode { Id = "errNode", Type = "core.log", Label = "On Error" },
                new WorkflowNode { Id = "falseNode", Type = "core.log", Label = "False Branch" },
                new WorkflowNode { Id = "true1", Type = "core.log", Label = "True 1" },
                new WorkflowNode { Id = "true2", Type = "core.log", Label = "True 2" }
            ],
            Edges =
            [
                Edge("e0", "start", "exec.out", "cond"),
                // Deliberately insert error and false edges BEFORE true edge
                Edge("eErr", "cond", "exec.error", "errNode"),
                Edge("eFalse", "cond", "exec.false", "falseNode"),
                Edge("eTrue1", "cond", "exec.true", "true1"),
                Edge("eTrue2", "true1", "exec.out", "true2")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        // Branch-aware DFS keeps true1 -> true2 contiguous before falseNode, and error last
        Assert.Equal(["start", "cond", "true1", "true2", "falseNode", "errNode"], ordered.Select(static r => r.Node.Id).ToArray());
        Assert.Equal([0, 0, 1, 1, 1, 1], ordered.Select(static r => r.IndentDepth).ToArray());
        Assert.Equal("exec.true", ordered[2].IncomingPort);
        Assert.Equal("exec.out", ordered[3].IncomingPort);
        Assert.Equal("exec.false", ordered[4].IncomingPort);
        Assert.Equal("exec.error", ordered[5].IncomingPort);
    }

    [Fact]
    public void Sort_NestedWhileAndForLoops_EmitsLoopBackRefsWithoutDuplicatingNodes()
    {
        var wf = new WorkflowGraph
        {
            Id = "nested-loops",
            Name = "Nested Loops",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "outer", Type = "core.while" },
                new WorkflowNode { Id = "inner", Type = "core.for" },
                new WorkflowNode { Id = "bodyStep", Type = "core.log" },
                new WorkflowNode { Id = "afterInner", Type = "core.log" },
                new WorkflowNode { Id = "done", Type = "core.log" }
            ],
            Edges =
            [
                Edge("e1", "start", "exec.out", "outer"),
                Edge("e2", "outer", "exec.body", "inner"),
                Edge("e3", "inner", "exec.body", "bodyStep"),
                Edge("e4", "bodyStep", "exec.out", "inner"),
                Edge("e5", "inner", "exec.done", "afterInner"),
                Edge("e6", "afterInner", "exec.out", "outer"),
                Edge("e7", "outer", "exec.done", "done")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(["start", "outer", "inner", "bodyStep", "afterInner", "done"], ordered.Select(static r => r.Node.Id).ToArray());
        Assert.Equal([0, 0, 1, 2, 2, 1], ordered.Select(static r => r.IndentDepth).ToArray());

        var bodyRef = Assert.Single(ordered[3].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.LoopBack, bodyRef.Kind);
        Assert.Equal("inner", bodyRef.TargetNodeId);
        Assert.Equal(3, bodyRef.TargetFlowIndex);

        var outerBackRef = Assert.Single(ordered[4].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.LoopBack, outerBackRef.Kind);
        Assert.Equal("outer", outerBackRef.TargetNodeId);
        Assert.Equal(2, outerBackRef.TargetFlowIndex);
    }

    [Fact]
    public void Sort_DiamondMerge_RecordsMergeJumpWithoutDuplicatingMergedNode()
    {
        var wf = new WorkflowGraph
        {
            Id = "diamond",
            Name = "Diamond",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "branch", Type = "core.if" },
                new WorkflowNode { Id = "left", Type = "core.log" },
                new WorkflowNode { Id = "right", Type = "core.log" },
                new WorkflowNode { Id = "merge", Type = "core.log" }
            ],
            Edges =
            [
                Edge("e1", "start", "exec.out", "branch"),
                Edge("e2", "branch", "exec.true", "left"),
                Edge("e3", "branch", "exec.false", "right"),
                Edge("e4", "left", "exec.out", "merge"),
                Edge("e5", "right", "exec.out", "merge")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(["start", "branch", "left", "merge", "right"], ordered.Select(static r => r.Node.Id).ToArray());
        var mergeRef = Assert.Single(ordered[4].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.MergeJump, mergeRef.Kind);
        Assert.Equal("merge", mergeRef.TargetNodeId);
        Assert.Equal(4, mergeRef.TargetFlowIndex);
    }

    [Fact]
    public void Sort_ErrorLoopSelfLoopAndUnreachableClusters_TerminatesCleanlyWithoutDuplicates()
    {
        var wf = new WorkflowGraph
        {
            Id = "complex-unreachable",
            Name = "Complex Unreachable",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "work", Type = "game.interactNpc" },
                new WorkflowNode { Id = "orphanChild", Type = "core.log" },
                new WorkflowNode { Id = "orphanRoot", Type = "core.log" },
                new WorkflowNode { Id = "cycA", Type = "core.log" },
                new WorkflowNode { Id = "cycB", Type = "core.log" },
                new WorkflowNode { Id = "selfLoop", Type = "core.log" }
            ],
            Edges =
            [
                Edge("e1", "start", "exec.out", "work"),
                Edge("eErr", "work", "exec.error", "work"), // self-loop on error
                Edge("eO1", "orphanRoot", "exec.out", "orphanChild"),
                Edge("eC1", "cycA", "exec.out", "cycB"),
                Edge("eC2", "cycB", "exec.out", "cycA"),
                Edge("eS1", "selfLoop", "exec.out", "selfLoop")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(7, ordered.Count);
        Assert.Equal(["start", "work", "orphanRoot", "orphanChild", "selfLoop", "cycA", "cycB"], ordered.Select(static r => r.Node.Id).ToArray());

        // Reachable vs unreachable split
        Assert.False(ordered[0].IsUnreachable);
        Assert.False(ordered[1].IsUnreachable);
        for (var i = 2; i < ordered.Count; i++)
            Assert.True(ordered[i].IsUnreachable);

        // Self-loop on work.exec.error recorded as LoopBack to itself (#2)
        var workSelfRef = Assert.Single(ordered[1].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.LoopBack, workSelfRef.Kind);
        Assert.Equal("work", workSelfRef.TargetNodeId);
        Assert.Equal(2, workSelfRef.TargetFlowIndex);

        // Disconnected cycle back-edge cycB -> cycA recorded as LoopBack
        var cycBackRef = Assert.Single(ordered[6].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.LoopBack, cycBackRef.Kind);
        Assert.Equal("cycA", cycBackRef.TargetNodeId);
        Assert.Equal(6, cycBackRef.TargetFlowIndex);
    }

    [Fact]
    public void Sort_GraphWithoutCoreStart_MarksAllNodesUnreachableAndPreservesComponentFlow()
    {
        var wf = new WorkflowGraph
        {
            Id = "no-start",
            Name = "No Start",
            Nodes =
            [
                new WorkflowNode { Id = "b", Type = "core.log" },
                new WorkflowNode { Id = "a", Type = "core.log" }
            ],
            Edges =
            [
                Edge("e1", "a", "exec.out", "b")
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(["a", "b"], ordered.Select(static r => r.Node.Id).ToArray());
        Assert.All(ordered, row => Assert.True(row.IsUnreachable));
    }

    [Fact]
    public void Sort_StarterLeveWorkflow_OrdersStartToLoopCleanly()
    {
        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var ordered = WorkflowFlowSorter.Sort(starter, _registry);

        Assert.Equal(starter.Nodes.Count, ordered.Count);
        Assert.Equal("core.start", ordered[0].Node.Type);
        Assert.All(ordered, row => Assert.False(row.IsUnreachable));
        Assert.Contains(ordered, row => row.NonTreeRefs.Any(r => r.Kind == FlowEdgeRefKind.LoopBack));
    }

    [Fact]
    public void GetPortPriority_FollowsCanonicalOrderWithErrorLast()
    {
        var customDef = new NodeDefinition(
            TypeId: "ext.switch",
            DisplayName: "Switch",
            Category: "Control",
            Description: "Test custom ports",
            AccentColor: "#6366f1",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs:
            [
                new PortDefinition("exec.caseA", "Case A"),
                new PortDefinition("exec.caseB", "Case B"),
                new PortDefinition("exec.error", "Error")
            ],
            Parameters: []);

        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.out", customDef) < WorkflowFlowSorter.GetPortPriority("exec.true", customDef));
        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.true", customDef) < WorkflowFlowSorter.GetPortPriority("exec.false", customDef));
        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.body", customDef) < WorkflowFlowSorter.GetPortPriority("exec.done", customDef));
        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.done", customDef) < WorkflowFlowSorter.GetPortPriority("exec.caseA", customDef));
        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.caseA", customDef) < WorkflowFlowSorter.GetPortPriority("exec.caseB", customDef));
        Assert.True(WorkflowFlowSorter.GetPortPriority("exec.caseB", customDef) < WorkflowFlowSorter.GetPortPriority("exec.error", customDef));
    }

    [Fact]
    public void Sort_DeepLinearChain_DoesNotStackOverflow()
    {
        var wf = new WorkflowGraph { Id = "deep", Name = "Deep" };
        wf.Nodes.Add(new WorkflowNode { Id = "n0", Type = "core.start" });
        for (var i = 1; i < 1500; i++)
        {
            wf.Nodes.Add(new WorkflowNode { Id = $"n{i}", Type = "core.log" });
            wf.Edges.Add(Edge($"e{i}", $"n{i - 1}", "exec.out", $"n{i}"));
        }

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(1500, ordered.Count);
        Assert.Equal("n0", ordered[0].Node.Id);
        Assert.Equal("n1499", ordered[^1].Node.Id);
        Assert.All(ordered, r => Assert.Equal(0, r.IndentDepth));
    }

    [Fact]
    public void Sort_SeededProperty_AlwaysProducesExactPermutationValidFlowIndicesAndValidRefs()
    {
        var rng = new Random(20260425);
        string[] ports = ["exec.out", "exec.true", "exec.false", "exec.body", "exec.done", "exec.error"];

        for (var trial = 0; trial < 120; trial++)
        {
            var n = rng.Next(0, 45);
            var wf = new WorkflowGraph
            {
                Id = $"prop-{trial}",
                Name = $"Prop {trial}"
            };

            var includeStart = n > 0 && rng.Next(5) != 0;
            for (var i = 0; i < n; i++)
            {
                var type = i == 0 && includeStart ? "core.start" : (rng.Next(3) == 0 ? "core.if" : "core.log");
                wf.Nodes.Add(new WorkflowNode { Id = $"n{i}", Type = type, Label = $"Node {i}" });
            }

            var edgeCount = n == 0 ? 0 : rng.Next(0, n * 2);
            var usedFromPorts = new HashSet<(string, string)>();
            for (var e = 0; e < edgeCount; e++)
            {
                var fromIdx = rng.Next(n);
                var toIdx = rng.Next(n);
                var port = ports[rng.Next(ports.Length)];
                var fromId = $"n{fromIdx}";
                var toId = rng.Next(20) == 0 ? "dangling-missing" : $"n{toIdx}";
                if (!usedFromPorts.Add((fromId, port)))
                    continue;

                wf.Edges.Add(Edge($"e{e}", fromId, port, toId));
            }

            var ordered = WorkflowFlowSorter.Sort(wf, _registry);

            // Exact 1-to-1 permutation of unique nodes
            Assert.Equal(n, ordered.Count);
            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
            var sawUnreachable = false;
            for (var i = 0; i < ordered.Count; i++)
            {
                var row = ordered[i];
                Assert.Equal(i + 1, row.FlowIndex);
                Assert.True(row.IndentDepth >= 0);
                Assert.True(indexById.TryAdd(row.Node.Id, row.FlowIndex));
                if (row.IsUnreachable) sawUnreachable = true;
                else Assert.False(sawUnreachable, "Reachable node appeared after unreachable node.");
            }

            // Every non-tree reference points to an existing node with exact matching FlowIndex
            foreach (var row in ordered)
            {
                foreach (var edgeRef in row.NonTreeRefs)
                {
                    Assert.True(indexById.TryGetValue(edgeRef.TargetNodeId, out var expectedIdx));
                    Assert.Equal(expectedIdx, edgeRef.TargetFlowIndex);
                    if (edgeRef.Kind == FlowEdgeRefKind.LoopBack)
                        Assert.True(edgeRef.TargetFlowIndex <= row.FlowIndex);
                    else
                        Assert.NotEqual(row.FlowIndex, edgeRef.TargetFlowIndex);
                }
            }
        }
    }

    [Fact]
    public void Sort_ForwardEdgeToBlackDescendant_EmitsMergeJumpToLaterFlowIndex()
    {
        var wf = new WorkflowGraph
        {
            Id = "forward-merge",
            Name = "Forward Merge",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "branch", Type = "core.if" },
                new WorkflowNode { Id = "step", Type = "core.log" },
                new WorkflowNode { Id = "done", Type = "core.log" }
            ],
            Edges =
            [
                Edge("e1", "start", "exec.out", "branch"),
                Edge("e2", "branch", "exec.true", "step"),
                Edge("e3", "step", "exec.out", "done"),
                Edge("e4", "branch", "exec.false", "done") // forward edge to Black descendant #4
            ]
        };

        var ordered = WorkflowFlowSorter.Sort(wf, _registry);

        Assert.Equal(["start", "branch", "step", "done"], ordered.Select(static r => r.Node.Id).ToArray());
        var fwdRef = Assert.Single(ordered[1].NonTreeRefs);
        Assert.Equal(FlowEdgeRefKind.MergeJump, fwdRef.Kind);
        Assert.Equal("done", fwdRef.TargetNodeId);
        Assert.Equal(4, fwdRef.TargetFlowIndex);
    }
}
