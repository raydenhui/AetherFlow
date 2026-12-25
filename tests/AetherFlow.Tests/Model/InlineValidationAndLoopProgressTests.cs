using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class InlineValidationAndLoopProgressTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Fact]
    public void ValidationIssue_ParamKey_OmittedWhenNullAndSerializedWhenPresent()
    {
        var withoutKey = new ValidationIssue(ValidationSeverity.Warning, "UNREACHABLE_NODE", "Unreachable", NodeId: "n1");
        var jsonWithout = WorkflowJson.Serialize(withoutKey);
        using (var doc = JsonDocument.Parse(jsonWithout))
        {
            Assert.False(doc.RootElement.TryGetProperty("paramKey", out _));
        }

        var withKey = new ValidationIssue(ValidationSeverity.Error, "INVALID_EXPRESSION", "Bad expr", NodeId: "n1", ParamKey: "condition");
        var jsonWith = WorkflowJson.Serialize(withKey);
        using (var doc = JsonDocument.Parse(jsonWith))
        {
            Assert.Equal("condition", doc.RootElement.GetProperty("paramKey").GetString());
        }
    }

    [Fact]
    public void WorkflowValidator_PopulatesParamKeyAcrossParameterIssues()
    {
        var wf = new WorkflowGraph
        {
            Id = "param-key-test",
            Name = "Param Key Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config = { ["condition"] = WorkflowValue.FromString("1 + * 2") }
                },
                new WorkflowNode
                {
                    Id = "n_npc",
                    Type = "game.interactNpc",
                    Config = { ["dataId"] = WorkflowValue.FromString("{{ vars.npc") }
                },
                new WorkflowNode
                {
                    Id = "n_item",
                    Type = "game.handOverItem",
                    Config = { ["itemId"] = WorkflowValue.FromString("{{ bad + }}") }
                },
                new WorkflowNode
                {
                    Id = "n_sub",
                    Type = "core.subWorkflow",
                    Config = { ["workflowId"] = WorkflowValue.FromString("") }
                },
                new WorkflowNode
                {
                    Id = "n_for",
                    Type = "core.for",
                    Config = { ["step"] = WorkflowValue.FromInt(0) }
                },
                new WorkflowNode
                {
                    Id = "n_while",
                    Type = "core.while",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromInt(0)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_menu",
                    Type = "game.selectMenu",
                    Config = { ["textPattern"] = WorkflowValue.FromString("[unclosed") }
                }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(wf, _registry);

        Assert.Equal("condition", issues.First(i => i.NodeId == "n_if" && i.Code == "INVALID_EXPRESSION").ParamKey);
        Assert.Equal("dataId", issues.First(i => i.NodeId == "n_npc" && i.Code == "INVALID_TEMPLATE").ParamKey);
        Assert.Equal("itemId", issues.First(i => i.NodeId == "n_item" && i.Code == "INVALID_TEMPLATE").ParamKey);
        Assert.Equal("workflowId", issues.First(i => i.NodeId == "n_sub" && i.Code == "MISSING_SUBWORKFLOW_ID").ParamKey);
        Assert.Equal("step", issues.First(i => i.NodeId == "n_for" && i.Code == "INVALID_FOR_STEP").ParamKey);
        Assert.Equal("maxIterations", issues.First(i => i.NodeId == "n_while" && i.Code == "INVALID_MAX_ITERATIONS").ParamKey);
        Assert.Equal("textPattern", issues.First(i => i.NodeId == "n_menu" && i.Code == "INVALID_REGEX").ParamKey);
    }

    [Fact]
    public async Task WhileNodeHandler_EmitsLiveIterationAndDynamicMaxIterations()
    {
        var gw = new FakeGameGateway();
        var time = new ManualTimeProvider();
        using var runner = new WorkflowRunner(_registry, gw, time: time);

        var wf = new WorkflowGraph
        {
            Id = "while-progress",
            Name = "While Progress",
            Variables =
            {
                ["maxLoops"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(3) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "w",
                    Type = "core.while",
                    Config =
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromString("{{ vars.maxLoops }}")
                    }
                },
                new WorkflowNode
                {
                    Id = "body",
                    Type = "core.log",
                    Config = { ["message"] = WorkflowValue.FromString("tick") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "w", FromPort = "exec.body", ToNode = "body", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "body", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" }
            ]
        };

        var seenBodyIterations = new List<(long Iter, long Max)>();
        runner.SnapshotChanged += snap =>
        {
            if (snap.NodePins.TryGetValue("w", out var pin) &&
                pin.Outputs.TryGetValue("iteration", out var iterVal) &&
                pin.Outputs.TryGetValue("maxIterations", out var maxVal))
            {
                var pair = (iterVal.IntValue, maxVal.IntValue);
                if (seenBodyIterations.Count == 0 || seenBodyIterations[^1] != pair)
                    seenBodyIterations.Add(pair);
            }
        };

        await runner.StartAsync(wf);
        var finalSnap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, finalSnap.Status);
        Assert.Equal([(1L, 3L), (2L, 3L), (3L, 3L)], seenBodyIterations);
        Assert.Equal(3L, finalSnap.NodePins["w"].Outputs["iterations"].IntValue);
        Assert.Equal(3L, finalSnap.NodePins["w"].Outputs["maxIterations"].IntValue);
    }

    [Fact]
    public async Task ForNodeHandler_EmitsTotalIterationsAcrossStepsAndZeroForEmptyRange()
    {
        var gw = new FakeGameGateway();
        var time = new ManualTimeProvider();
        using var runner = new WorkflowRunner(_registry, gw, time: time);

        // from=0, to=10, step=3 -> indices 0, 3, 6, 9 => totalIterations = 4
        var wf = new WorkflowGraph
        {
            Id = "for-progress",
            Name = "For Progress",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "f",
                    Type = "core.for",
                    Config =
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(10),
                        ["step"] = WorkflowValue.FromInt(3),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "body",
                    Type = "core.log",
                    Config = { ["message"] = WorkflowValue.FromString("{{ vars.i }}") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "body", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "body", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        var seenBodyIterations = new List<(long Iter, long Total)>();
        runner.SnapshotChanged += snap =>
        {
            if (snap.NodePins.TryGetValue("f", out var pin) &&
                pin.Outputs.TryGetValue("iteration", out var iterVal) &&
                pin.Outputs.TryGetValue("totalIterations", out var totalVal))
            {
                var pair = (iterVal.IntValue, totalVal.IntValue);
                if (seenBodyIterations.Count == 0 || seenBodyIterations[^1] != pair)
                    seenBodyIterations.Add(pair);
            }
        };

        await runner.StartAsync(wf);
        var finalSnap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, finalSnap.Status);
        Assert.Equal([(1L, 4L), (2L, 4L), (3L, 4L), (4L, 4L)], seenBodyIterations);
        Assert.Equal(4L, finalSnap.NodePins["f"].Outputs["iterations"].IntValue);
        Assert.Equal(4L, finalSnap.NodePins["f"].Outputs["totalIterations"].IntValue);

        // Empty range (from=5, to=5, step=1) -> totalIterations = 0
        var emptyWf = new WorkflowGraph
        {
            Id = "for-empty",
            Name = "For Empty",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "f",
                    Type = "core.for",
                    Config =
                    {
                        ["from"] = WorkflowValue.FromInt(5),
                        ["to"] = WorkflowValue.FromInt(5),
                        ["step"] = WorkflowValue.FromInt(1)
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }]
        };

        await runner.StartAsync(emptyWf);
        Assert.Equal(0L, runner.LatestSnapshot.NodePins["f"].Outputs["iterations"].IntValue);
        Assert.Equal(0L, runner.LatestSnapshot.NodePins["f"].Outputs["totalIterations"].IntValue);
    }
}
