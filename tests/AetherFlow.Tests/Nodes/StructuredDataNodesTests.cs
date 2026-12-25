using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class StructuredDataNodesTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Fact]
    public async Task CoreTransform_SupportsSetFieldsParseJsonFilterArrayAndMapArray()
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "wf-transform",
            Name = "Transform Pipeline",
            Variables = new(StringComparer.Ordinal)
            {
                ["rawItems"] = new() { Type = "string", Default = WorkflowValue.FromString("""[{"id":1,"qty":1},{"id":2,"qty":5},{"id":3,"qty":4}]""") },
                ["mapped"] = new() { Type = "json", Default = WorkflowValue.FromJson("[]") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "t_parse",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("parseJson"),
                        ["sourceExpression"] = WorkflowValue.FromString("vars.rawItems")
                    }
                },
                new WorkflowNode
                {
                    Id = "t_filter",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("filterArray"),
                        ["sourceExpression"] = WorkflowValue.FromString("$json.json"),
                        ["filterField"] = WorkflowValue.FromString("qty"),
                        ["filterOp"] = WorkflowValue.FromString(">="),
                        ["filterValue"] = WorkflowValue.FromInt(4)
                    }
                },
                new WorkflowNode
                {
                    Id = "t_map",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("mapArray"),
                        ["sourceExpression"] = WorkflowValue.FromString("$prev.json"),
                        ["fields"] = WorkflowValue.FromString("""{"itemId":"$item.id","doubleQty":"$item.qty * 2","pos":"$index"}"""),
                        ["targetVar"] = WorkflowValue.FromString("mapped")
                    }
                },
                new WorkflowNode
                {
                    Id = "t_set",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("setFields"),
                        ["sourceExpression"] = WorkflowValue.FromString("""jsonParse("{\"existing\":true}")"""),
                        ["fields"] = WorkflowValue.FromString("""{"total":"sum(vars.mapped, \"doubleQty\")","tag":"{{ 'ok-' + len(vars.mapped) }}"}"""),
                        ["keepOnlySet"] = WorkflowValue.FromBool(false)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "t_parse", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "t_parse", FromPort = "exec.out", ToNode = "t_filter", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "t_filter", FromPort = "exec.out", ToNode = "t_map", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "t_map", FromPort = "exec.out", ToNode = "t_set", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw);
        await runner.StartAsync(wf);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var setPin = runner.LatestSnapshot.NodePins["t_set"];
        Assert.Equal(18L, setPin.Outputs["total"].AsInt()); // (5*2) + (4*2) = 18
        Assert.Equal("ok-2", setPin.Outputs["tag"].AsString());
        Assert.True(setPin.Outputs["existing"].AsBool());
        Assert.True(setPin.Outputs["json"].TryGetJsonRoot(out var jsonRoot));
        Assert.Equal(18, jsonRoot.GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("value", "962", "exec.case1", 1)]
    [InlineData("value", "129", "exec.case2", 2)]
    [InlineData("value", "130", "exec.case3", 3)]
    [InlineData("value", "999", "exec.default", 0)]
    public async Task CoreSwitch_ValueMode_RoutesToMatchingCaseOrDefault(string mode, string zoneVal, string expectedBranch, long expectedCase)
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "wf-switch-val",
            Name = "Switch Value Mode",
            Variables = new(StringComparer.Ordinal)
            {
                ["zone"] = new() { Type = "int", Default = WorkflowValue.FromInt(long.Parse(zoneVal)) },
                ["branch"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "sw",
                    Type = "core.switch",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString(mode),
                        ["valueExpression"] = WorkflowValue.FromString("vars.zone"),
                        ["caseCount"] = WorkflowValue.FromString("3"),
                        ["case1"] = WorkflowValue.FromString("962"),
                        ["case2"] = WorkflowValue.FromString("129"),
                        ["case3"] = WorkflowValue.FromString("130"),
                        ["case4"] = WorkflowValue.FromString("999") // hidden by caseCount=3 -> must NOT match!
                    }
                },
                new WorkflowNode { Id = "b1", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("branch"), ["expression"] = WorkflowValue.FromString("\"exec.case1\"") } },
                new WorkflowNode { Id = "b2", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("branch"), ["expression"] = WorkflowValue.FromString("\"exec.case2\"") } },
                new WorkflowNode { Id = "b3", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("branch"), ["expression"] = WorkflowValue.FromString("\"exec.case3\"") } },
                new WorkflowNode { Id = "bd", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("branch"), ["expression"] = WorkflowValue.FromString("\"exec.default\"") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e0", FromNode = "s", FromPort = "exec.out", ToNode = "sw", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e1", FromNode = "sw", FromPort = "exec.case1", ToNode = "b1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "sw", FromPort = "exec.case2", ToNode = "b2", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "sw", FromPort = "exec.case3", ToNode = "b3", ToPort = "exec.in" },
                new WorkflowEdge { Id = "ed", FromNode = "sw", FromPort = "exec.default", ToNode = "bd", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw);
        await runner.StartAsync(wf);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(expectedBranch, runner.LatestSnapshot.Variables["branch"].AsString());
        Assert.Equal(expectedCase, runner.LatestSnapshot.NodePins["sw"].Outputs["matchedCase"].AsInt());
    }

    [Fact]
    public async Task CoreSwitch_RulesMode_TakesFirstTruthyRuleOrDefault()
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "wf-switch-rules",
            Name = "Switch Rules Mode",
            Variables = new(StringComparer.Ordinal)
            {
                ["score"] = new() { Type = "int", Default = WorkflowValue.FromInt(75) },
                ["tier"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "sw",
                    Type = "core.switch",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("rules"),
                        ["caseCount"] = WorkflowValue.FromString("2"),
                        ["case1"] = WorkflowValue.FromString("vars.score >= 90"),
                        ["case2"] = WorkflowValue.FromString("vars.score >= 50")
                    }
                },
                new WorkflowNode { Id = "b1", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("tier"), ["expression"] = WorkflowValue.FromString("\"gold\"") } },
                new WorkflowNode { Id = "b2", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("tier"), ["expression"] = WorkflowValue.FromString("\"silver\"") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e0", FromNode = "s", FromPort = "exec.out", ToNode = "sw", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e1", FromNode = "sw", FromPort = "exec.case1", ToNode = "b1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "sw", FromPort = "exec.case2", ToNode = "b2", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw);
        await runner.StartAsync(wf);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("silver", runner.LatestSnapshot.Variables["tier"].AsString());
        Assert.Equal(2L, runner.LatestSnapshot.NodePins["sw"].Outputs["matchedCase"].AsInt());
    }

    [Fact]
    public async Task CoreForEach_SnapshotsArrayOnIteration0_AndSupportsSingleAndBatchedModes()
    {
        var gw = new FakeGameGateway();

        // Single-item mode: mutate vars.items inside the loop body to prove snapshot stability!
        var singleWf = new WorkflowGraph
        {
            Id = "wf-foreach-single",
            Name = "ForEach Single",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJson("""[{"v":10},{"v":20},{"v":30}]""") },
                ["sum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "fe",
                    Type = "core.forEach",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.items"),
                        ["batchSize"] = WorkflowValue.FromInt(1),
                        ["itemVar"] = WorkflowValue.FromString("cur"),
                        ["indexVar"] = WorkflowValue.FromString("idx")
                    }
                },
                new WorkflowNode
                {
                    Id = "acc",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("sum"),
                        ["expression"] = WorkflowValue.FromString("vars.sum + $item.v + $index")
                    }
                },
                new WorkflowNode
                {
                    Id = "clobber",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("items"),
                        ["expression"] = WorkflowValue.FromString("jsonParse(\"[]\")")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "acc", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "acc", FromPort = "exec.out", ToNode = "clobber", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "clobber", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }
            ]
        };

        using (var runner = new WorkflowRunner(_registry, gw))
        {
            await runner.StartAsync(singleWf);
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            // (10+0) + (20+1) + (30+2) = 63 despite clobbering vars.items on iteration 0!
            Assert.Equal(63L, runner.LatestSnapshot.Variables["sum"].AsInt());
            Assert.Equal(3L, runner.LatestSnapshot.NodePins["fe"].Outputs["iterations"].AsInt());
        }

        // Batched mode: 5 items with batchSize=2 -> 3 iterations ([1,2], [3,4], [5])
        var batchWf = new WorkflowGraph
        {
            Id = "wf-foreach-batch",
            Name = "ForEach Batch",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJson("[1, 2, 3, 4, 5]") },
                ["batches"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["total"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "fe",
                    Type = "core.forEach",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.items"),
                        ["batchSize"] = WorkflowValue.FromInt(2)
                    }
                },
                new WorkflowNode
                {
                    Id = "b_sum",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("total"),
                        ["expression"] = WorkflowValue.FromString("vars.total + sum($item)")
                    }
                },
                new WorkflowNode
                {
                    Id = "b_cnt",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("batches"),
                        ["expression"] = WorkflowValue.FromString("vars.batches + 1")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "b_sum", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "b_sum", FromPort = "exec.out", ToNode = "b_cnt", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "b_cnt", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }
            ]
        };

        using (var runner = new WorkflowRunner(_registry, gw))
        {
            await runner.StartAsync(batchWf);
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.Equal(3L, runner.LatestSnapshot.Variables["batches"].AsInt());
            Assert.Equal(15L, runner.LatestSnapshot.Variables["total"].AsInt());
        }
    }

    [Fact]
    public async Task CoreForEach_EdgeCases_NullEmptyNonArrayAndMaxIterations()
    {
        var gw = new FakeGameGateway();

        // Null and empty arrays route straight to exec.done with iterations=0
        foreach (var expr in new[] { "null", "jsonParse(\"[]\")" })
        {
            var wf = new WorkflowGraph
            {
                Id = "wf-fe-empty",
                Name = "ForEach Empty",
                Nodes =
                [
                    new WorkflowNode { Id = "s", Type = "core.start" },
                    new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString(expr) } }
                ],
                Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }]
            };
            using var runner = new WorkflowRunner(_registry, gw);
            await runner.StartAsync(wf);
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.Equal(0L, runner.LatestSnapshot.NodePins["fe"].Outputs["iterations"].AsInt());
        }

        // Non-array faults with INVALID_ARRAY
        var badArrWf = new WorkflowGraph
        {
            Id = "wf-fe-bad",
            Name = "ForEach NonArray",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("42") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }]
        };
        using (var runner = new WorkflowRunner(_registry, gw))
        {
            await runner.StartAsync(badArrWf);
            Assert.Equal(RunStatus.Faulted, runner.LatestSnapshot.Status);
            Assert.Equal("INVALID_ARRAY", runner.LatestSnapshot.NodePins["fe"].ErrorCode);
        }

        // Exceeding maxIterations faults with MAX_ITERATIONS_EXCEEDED
        var capWf = new WorkflowGraph
        {
            Id = "wf-fe-cap",
            Name = "ForEach Cap",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "fe",
                    Type = "core.forEach",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("jsonParse(\"[1,2,3,4,5]\")"),
                        ["maxIterations"] = WorkflowValue.FromInt(2)
                    }
                },
                new WorkflowNode { Id = "noop", Type = "core.log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("tick") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "noop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "noop", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }
            ]
        };
        using (var runner = new WorkflowRunner(_registry, gw))
        {
            await runner.StartAsync(capWf);
            Assert.Equal(RunStatus.Faulted, runner.LatestSnapshot.Status);
            Assert.Equal("MAX_ITERATIONS_EXCEEDED", runner.LatestSnapshot.NodePins["fe"].ErrorCode);
        }
    }

    [Fact]
    public void Validator_ValidatesJsonVariablesAndNewDataControlNodes()
    {
        var graph = new WorkflowGraph
        {
            Id = "wf-val-23",
            Name = "Validate #23",
            Variables = new(StringComparer.Ordinal)
            {
                ["badJson"] = new() { Type = "json", Default = WorkflowValue.FromJson("{invalid") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "t1",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("setFields"),
                        ["fields"] = WorkflowValue.FromString("[1, 2, 3]") // must be JSON object
                    }
                },
                new WorkflowNode
                {
                    Id = "sw1",
                    Type = "core.switch",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString("rules"),
                        ["valueExpression"] = WorkflowValue.FromString("((hidden invalid"), // hidden in rules mode!
                        ["caseCount"] = WorkflowValue.FromString("2"),
                        ["case1"] = WorkflowValue.FromString("true"),
                        ["case3"] = WorkflowValue.FromString("((also hidden") // hidden when caseCount=2!
                    }
                },
                new WorkflowNode
                {
                    Id = "fe1",
                    Type = "core.forEach",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.items"),
                        ["batchSize"] = WorkflowValue.FromInt(0),
                        ["maxIterations"] = WorkflowValue.FromInt(50000)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "t1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "t1", FromPort = "exec.out", ToNode = "sw1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "sw1", FromPort = "exec.default", ToNode = "fe1", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);
        Assert.Contains(issues, i => i.Code == "INVALID_JSON_VARIABLE");
        Assert.Contains(issues, i => i.NodeId == "t1" && i.Code == "INVALID_TRANSFORM_CONFIG");
        Assert.DoesNotContain(issues, i => i.NodeId == "sw1" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "fe1" && i.Code == "INVALID_BATCH_SIZE");
        Assert.Contains(issues, i => i.NodeId == "fe1" && i.Code == "INVALID_MAX_ITERATIONS");
    }
}
