using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class SubWorkflowExtractionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-extract-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ExpressionEvaluator_ExtractReferencedVariables_HandlesVarsBareIndexAndTemplates()
    {
        var refs = ExpressionEvaluator.ExtractReferencedVariables(
            "vars.itemId + $vars.qty + vars[\"bonus\"] + bareCount + vars.arr[vars.idx] + len(character.gil) + inventory.count(vars.targetItem, true) + nodes.n1.val");

        Assert.Contains("itemId", refs);
        Assert.Contains("qty", refs);
        Assert.Contains("bonus", refs);
        Assert.Contains("bareCount", refs);
        Assert.Contains("arr", refs);
        Assert.Contains("idx", refs);
        Assert.Contains("targetItem", refs);

        Assert.DoesNotContain("len", refs);
        Assert.DoesNotContain("character", refs);
        Assert.DoesNotContain("gil", refs);
        Assert.DoesNotContain("inventory", refs);
        Assert.DoesNotContain("count", refs);
        Assert.DoesNotContain("nodes", refs);
        Assert.DoesNotContain("n1", refs);

        var tmplRefs = ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(
            "Handing over {{ vars.qty }} of {{ itemName }} (allowances: {{ leves.allowances }})");
        Assert.Equal(["itemName", "qty"], tmplRefs.OrderBy(static x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ExtractToSubWorkflow_RejectsInvalidSelectionsAndAmbiguousTopologies()
    {
        var registry = new BuiltInNodeRegistry();
        var wf = new WorkflowGraph
        {
            Id = "parent-wf",
            Name = "Parent",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Position = new(40, 120) },
                new() { Id = "n_if", Type = "core.if", Position = new(240, 120), Config = new() { ["condition"] = WorkflowValue.FromString("true") } },
                new() { Id = "n_a", Type = "core.log", Position = new(480, 40), Config = new() { ["message"] = WorkflowValue.FromString("A") } },
                new() { Id = "n_b", Type = "core.log", Position = new(480, 200), Config = new() { ["message"] = WorkflowValue.FromString("B") } },
                new() { Id = "n_out1", Type = "core.log", Position = new(720, 40), Config = new() { ["message"] = WorkflowValue.FromString("O1") } },
                new() { Id = "n_out2", Type = "core.log", Position = new(720, 200), Config = new() { ["message"] = WorkflowValue.FromString("O2") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_if", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_if", FromPort = "exec.true", ToNode = "n_a", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_if", FromPort = "exec.false", ToNode = "n_b", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "n_a", FromPort = "exec.out", ToNode = "n_out1", ToPort = "exec.in" },
                new() { Id = "e5", FromNode = "n_b", FromPort = "exec.out", ToNode = "n_out2", ToPort = "exec.in" }
            ]
        };

        // Empty selection
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, [], "sub-1", "Sub 1", registry).Success);

        // Includes core.start
        var startRes = WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_start", "n_if"], "sub-1", "Sub 1", registry);
        Assert.False(startRes.Success);
        Assert.Contains("core.start", startRes.Error!, StringComparison.OrdinalIgnoreCase);

        // Unknown node ID
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_missing"], "sub-1", "Sub 1", registry).Success);

        // Invalid ID / self ID / existing ID / empty name
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_a"], "../bad", "Sub", registry).Success);
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_a"], "parent-wf", "Sub", registry).Success);
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_a"], "taken-id", "Sub", registry, ["taken-id"]).Success);
        Assert.False(WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_a"], "sub-1", "   ", registry).Success);

        // Multi-entry boundary: selecting n_a and n_b has 2 distinct entry targets from n_if
        var multiEntry = WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_a", "n_b"], "sub-entry", "Sub Entry", registry);
        Assert.False(multiEntry.Success);
        Assert.Contains("entry", multiEntry.Error!, StringComparison.OrdinalIgnoreCase);

        // Multi-normal-exit boundary: selecting n_if, n_a, n_b exits to BOTH n_out1 and n_out2
        var multiExit = WorkflowGraphEditor.ExtractToSubWorkflow(wf, ["n_if", "n_a", "n_b"], "sub-exit", "Sub Exit", registry);
        Assert.False(multiExit.Success);
        Assert.Contains("exit", multiExit.Error!, StringComparison.OrdinalIgnoreCase);

        // Multi-error-exit boundary: two selected nodes routing exec.error to two different recovery nodes
        var errWf = new WorkflowGraph
        {
            Id = "err-parent",
            Name = "Err Parent",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start" },
                new() { Id = "n_s1", Type = "core.setVariable", Config = new() { ["name"] = WorkflowValue.FromString("x"), ["expression"] = WorkflowValue.FromString("1") } },
                new() { Id = "n_s2", Type = "core.setVariable", Config = new() { ["name"] = WorkflowValue.FromString("y"), ["expression"] = WorkflowValue.FromString("2") } },
                new() { Id = "n_err1", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("e1") } },
                new() { Id = "n_err2", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("e2") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_s1", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_s1", FromPort = "exec.out", ToNode = "n_s2", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_s1", FromPort = "exec.error", ToNode = "n_err1", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "n_s2", FromPort = "exec.error", ToNode = "n_err2", ToPort = "exec.in" }
            ]
        };
        var multiErr = WorkflowGraphEditor.ExtractToSubWorkflow(errWf, ["n_s1", "n_s2"], "sub-err", "Sub Err", registry);
        Assert.False(multiErr.Success);
        Assert.Contains("error", multiErr.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExtractToSubWorkflow_InfersInputOutputInOutContractsAndMatchesOriginalExecution()
    {
        var registry = new BuiltInNodeRegistry();
        var original = new WorkflowGraph
        {
            Id = "calc-parent",
            Name = "Calculator Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["baseVal"] = new() { Type = "int", Default = WorkflowValue.FromInt(10), Exposed = true, Label = "Base Value" },
                ["running"] = new() { Type = "int", Default = WorkflowValue.FromInt(5), Exposed = false, Label = "Running Total" },
                ["finalText"] = new() { Type = "string", Default = WorkflowValue.FromString(string.Empty), Exposed = false }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Position = new(40, 140) },
                new()
                {
                    Id = "n_prep",
                    Type = "core.setVariable",
                    Label = "Prep Running",
                    Position = new(240, 140),
                    Config = new() { ["name"] = WorkflowValue.FromString("running"), ["expression"] = WorkflowValue.FromString("vars.running + 2") }
                },
                new()
                {
                    Id = "n_step1",
                    Type = "core.setVariable",
                    Label = "Update Running",
                    Position = new(480, 140),
                    Config = new() { ["name"] = WorkflowValue.FromString("running"), ["expression"] = WorkflowValue.FromString("vars.running + vars.baseVal") }
                },
                new()
                {
                    Id = "n_step2",
                    Type = "core.setVariable",
                    Label = "Temp Local",
                    Position = new(720, 140),
                    Config = new() { ["name"] = WorkflowValue.FromString("tempLocal"), ["expression"] = WorkflowValue.FromString("vars.running * 3") }
                },
                new()
                {
                    Id = "n_step3",
                    Type = "core.setVariable",
                    Label = "Produce Output",
                    Position = new(960, 140),
                    Config = new() { ["name"] = WorkflowValue.FromString("computed"), ["expression"] = WorkflowValue.FromString("vars.tempLocal + 1") }
                },
                new()
                {
                    Id = "n_finish",
                    Type = "core.setVariable",
                    Label = "Format Final",
                    Position = new(1200, 140),
                    Config = new() { ["name"] = WorkflowValue.FromString("finalText"), ["expression"] = WorkflowValue.FromString("\"r=\" + vars.running + \",c=\" + vars.computed") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_prep", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_prep", FromPort = "exec.out", ToNode = "n_step1", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_step1", FromPort = "exec.out", ToNode = "n_step2", ToPort = "exec.in", Bend = new(600, 90) },
                new() { Id = "e4", FromNode = "n_step2", FromPort = "exec.out", ToNode = "n_step3", ToPort = "exec.in" },
                new() { Id = "e5", FromNode = "n_step3", FromPort = "exec.out", ToNode = "n_finish", ToPort = "exec.in" }
            ]
        };

        var extracted = WorkflowGraphEditor.ExtractToSubWorkflow(
            original,
            ["n_step1", "n_step2", "n_step3"],
            "calc-sub",
            "Compute Step",
            registry);

        Assert.True(extracted.Success, extracted.Error);
        Assert.NotNull(extracted.ChildWorkflow);
        Assert.NotNull(extracted.ParentWorkflow);
        Assert.NotNull(extracted.CreatedCallNodeId);

        // Verify inferred directions:
        // - baseVal: read inside, defined outside -> input
        // - running: written outside, read & written inside, read outside -> inout
        // - computed: written inside, read outside -> output
        // - tempLocal: written & read only inside -> not exported as input/output/inout
        Assert.Equal(["baseVal"], extracted.InferredInputs);
        Assert.Equal(["computed"], extracted.InferredOutputs);
        Assert.Equal(["running"], extracted.InferredInOuts);

        Assert.Equal("input", extracted.ChildWorkflow!.Variables["baseVal"].Direction);
        Assert.Equal("inout", extracted.ChildWorkflow.Variables["running"].Direction);
        Assert.Equal("output", extracted.ChildWorkflow.Variables["computed"].Direction);
        Assert.DoesNotContain("tempLocal", extracted.ChildWorkflow.Variables.Keys);

        // Verify child positions shifted cleanly near (60, 160) -> (300, 160) and internal bend translated
        var childStart = extracted.ChildWorkflow.Nodes.Single(n => n.Type == "core.start");
        Assert.Equal(60, childStart.Position.X);
        Assert.Equal(160, childStart.Position.Y);
        var childStep1 = extracted.ChildWorkflow.Nodes.Single(n => n.Id == "n_step1");
        Assert.Equal(300, childStep1.Position.X);
        Assert.Equal(160, childStep1.Position.Y);
        var translatedEdge = extracted.ChildWorkflow.Edges.Single(e => e.Id == "e3");
        Assert.NotNull(translatedEdge.Bend);
        Assert.Equal(600 + (300 - 480), translatedEdge.Bend!.X);
        Assert.Equal(90 + (160 - 140), translatedEdge.Bend.Y);

        // Verify call node placed at selection centroid ((480+720+960)/3 = 720, 140)
        var callNode = extracted.ParentWorkflow!.Nodes.Single(n => n.Id == extracted.CreatedCallNodeId);
        Assert.Equal("core.subWorkflow", callNode.Type);
        Assert.Equal(720, callNode.Position.X);
        Assert.Equal(140, callNode.Position.Y);
        Assert.Equal("calc-sub", callNode.Config["workflowId"].AsString());

        // Validate both graphs for run with zero errors or warnings
        var resolver = new InMemoryResolver(extracted.ChildWorkflow, extracted.ParentWorkflow);
        Assert.Empty(WorkflowValidator.ValidateForRun(extracted.ChildWorkflow, registry, resolver));
        Assert.Empty(WorkflowValidator.ValidateForRun(extracted.ParentWorkflow, registry, resolver));

        // Round-trip execution equivalence: original vs extracted parent + child
        var origRun = await RunToCompletionAsync(original, registry, null);
        var extRun = await RunToCompletionAsync(extracted.ParentWorkflow, registry, resolver);

        Assert.Equal(RunStatus.Completed, origRun.Status);
        Assert.Equal(RunStatus.Completed, extRun.Status);
        Assert.Equal("r=17,c=52", origRun.Variables["finalText"].AsString());
        Assert.Equal(origRun.Variables["finalText"].AsString(), extRun.Variables["finalText"].AsString());
        Assert.Equal(origRun.Variables["running"].IntValue, extRun.Variables["running"].IntValue);
        Assert.Equal(origRun.Variables["computed"].IntValue, extRun.Variables["computed"].IntValue);
    }

    [Fact]
    public async Task ExtractToSubWorkflow_PreservesLoopBodyAndExternalErrorRecoveryAtRuntime()
    {
        var registry = new BuiltInNodeRegistry();

        // 1. Extract the body of a core.for loop (loop stays in parent, body moves to child)
        var loopWf = new WorkflowGraph
        {
            Id = "loop-parent",
            Name = "Loop Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["sum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Position = new(40, 100) },
                new() { Id = "n_for", Type = "core.for", Position = new(240, 100), Config = new() { ["from"] = WorkflowValue.FromInt(1), ["to"] = WorkflowValue.FromInt(5), ["step"] = WorkflowValue.FromInt(1), ["indexVar"] = WorkflowValue.FromString("idx") } },
                new() { Id = "n_add", Type = "core.setVariable", Position = new(480, 40), Config = new() { ["name"] = WorkflowValue.FromString("sum"), ["expression"] = WorkflowValue.FromString("vars.sum + vars.idx") } },
                new() { Id = "n_done", Type = "core.log", Position = new(480, 220), Config = new() { ["message"] = WorkflowValue.FromString("sum={{ vars.sum }}") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_add", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_add", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "n_for", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
            ]
        };

        var loopExt = WorkflowGraphEditor.ExtractToSubWorkflow(loopWf, ["n_add"], "loop-body", "Add Index", registry);
        Assert.True(loopExt.Success, loopExt.Error);
        Assert.Contains("idx", loopExt.InferredInputs!);
        Assert.Contains("sum", loopExt.InferredInOuts!);

        var loopResolver = new InMemoryResolver(loopExt.ChildWorkflow!, loopExt.ParentWorkflow!);
        var origLoopRun = await RunToCompletionAsync(loopWf, registry, null);
        var extLoopRun = await RunToCompletionAsync(loopExt.ParentWorkflow!, registry, loopResolver);
        Assert.Equal(RunStatus.Completed, origLoopRun.Status);
        Assert.Equal(RunStatus.Completed, extLoopRun.Status);
        Assert.Equal(10L, origLoopRun.Variables["sum"].IntValue); // 1+2+3+4
        Assert.Equal(origLoopRun.Variables["sum"].IntValue, extLoopRun.Variables["sum"].IntValue);

        // 2. External exec.error recovery edge rewires cleanly to callNode.exec.error and catches child faults
        var errWf = new WorkflowGraph
        {
            Id = "err-recover-parent",
            Name = "Error Recover Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["recovered"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Position = new(40, 100) },
                new() { Id = "n_fail", Type = "game.interactNpc", Position = new(260, 100), Config = new() { ["dataId"] = WorkflowValue.FromInt(0) } },
                new() { Id = "n_after", Type = "core.log", Position = new(500, 40), Config = new() { ["message"] = WorkflowValue.FromString("ok") } },
                new() { Id = "n_recover", Type = "core.setVariable", Position = new(500, 200), Config = new() { ["name"] = WorkflowValue.FromString("recovered"), ["expression"] = WorkflowValue.FromString("true") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_fail", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_fail", FromPort = "exec.out", ToNode = "n_after", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_fail", FromPort = "exec.error", ToNode = "n_recover", ToPort = "exec.in" }
            ]
        };

        var errExt = WorkflowGraphEditor.ExtractToSubWorkflow(errWf, ["n_fail"], "err-child", "Faulty Step", registry);
        Assert.True(errExt.Success, errExt.Error);

        var errResolver = new InMemoryResolver(errExt.ChildWorkflow!, errExt.ParentWorkflow!);
        var origErrRun = await RunToCompletionAsync(errWf, registry, null);
        var extErrRun = await RunToCompletionAsync(errExt.ParentWorkflow!, registry, errResolver);
        Assert.Equal(RunStatus.Completed, origErrRun.Status);
        Assert.Equal(RunStatus.Completed, extErrRun.Status);
        Assert.True(origErrRun.Variables["recovered"].BoolValue);
        Assert.True(extErrRun.Variables["recovered"].BoolValue);
    }

    [Fact]
    public async Task ExtractToSubWorkflow_SeededProperty_PreservesValidationAndExecutionAcross40RandomChains()
    {
        var registry = new BuiltInNodeRegistry();
        var rng = new Random(30032026);

        for (var trial = 0; trial < 40; trial++)
        {
            var chainLen = rng.Next(3, 8);
            var nodes = new List<WorkflowNode>
            {
                new() { Id = "n_start", Type = "core.start", Position = new(40, 120) }
            };
            var edges = new List<WorkflowEdge>();
            var prev = "n_start";

            for (var i = 0; i < chainLen; i++)
            {
                var nid = $"n_{i}";
                var delta = rng.Next(1, 10);
                var writeAcc = (i == chainLen - 1) || rng.Next(0, 2) == 0;
                var expr = i % 3 == 0
                    ? $"vars.acc + vars.seedVal + {delta}"
                    : $"vars.acc + {delta}";

                nodes.Add(new WorkflowNode
                {
                    Id = nid,
                    Type = "core.setVariable",
                    Label = $"Step {i}",
                    Position = new(240 + i * 200, 120),
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString(writeAcc ? "acc" : $"tmp_{i}"),
                        ["expression"] = WorkflowValue.FromString(expr)
                    }
                });

                edges.Add(new WorkflowEdge
                {
                    Id = $"e_{i}",
                    FromNode = prev,
                    FromPort = "exec.out",
                    ToNode = nid,
                    ToPort = "exec.in"
                });
                prev = nid;
            }

            // Final consumer node reads vars.acc so output flow is always exercised
            nodes.Add(new WorkflowNode
            {
                Id = "n_end",
                Type = "core.setVariable",
                Label = "Finalize",
                Position = new(240 + chainLen * 200, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("finalOut"),
                    ["expression"] = WorkflowValue.FromString("vars.acc * 2")
                }
            });
            edges.Add(new WorkflowEdge
            {
                Id = "e_end",
                FromNode = prev,
                FromPort = "exec.out",
                ToNode = "n_end",
                ToPort = "exec.in"
            });

            var wf = new WorkflowGraph
            {
                Id = $"prop-parent-{trial}",
                Name = $"Property Parent {trial}",
                Variables = new(StringComparer.Ordinal)
                {
                    ["seedVal"] = new() { Type = "int", Default = WorkflowValue.FromInt(rng.Next(1, 50)) },
                    ["acc"] = new() { Type = "int", Default = WorkflowValue.FromInt(rng.Next(0, 20)) },
                    ["finalOut"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
                },
                Nodes = nodes,
                Edges = edges
            };

            var startIdx = rng.Next(0, chainLen);
            var endIdx = rng.Next(startIdx, chainLen);
            var slice = Enumerable.Range(startIdx, endIdx - startIdx + 1).Select(k => $"n_{k}").ToList();

            var ext = WorkflowGraphEditor.ExtractToSubWorkflow(wf, slice, $"prop-child-{trial}", $"Child {trial}", registry);
            Assert.True(ext.Success, $"Trial {trial} failed extraction: {ext.Error}");

            var resolver = new InMemoryResolver(ext.ChildWorkflow!, ext.ParentWorkflow!);
            Assert.DoesNotContain(
                WorkflowValidator.ValidateForRun(ext.ChildWorkflow!, registry, resolver),
                static i => i.Severity == ValidationSeverity.Error);
            Assert.DoesNotContain(
                WorkflowValidator.ValidateForRun(ext.ParentWorkflow!, registry, resolver),
                static i => i.Severity == ValidationSeverity.Error);

            var origSnap = await RunToCompletionAsync(wf, registry, null);
            var extSnap = await RunToCompletionAsync(ext.ParentWorkflow!, registry, resolver);

            Assert.Equal(RunStatus.Completed, origSnap.Status);
            Assert.Equal(RunStatus.Completed, extSnap.Status);
            Assert.Equal(origSnap.Variables["finalOut"].IntValue, extSnap.Variables["finalOut"].IntValue);
            Assert.Equal(origSnap.Variables["acc"].IntValue, extSnap.Variables["acc"].IntValue);
        }
    }

    [Fact]
    public async Task ExtractSubWorkflowRpc_SupportsReadOnlyPreviewAndSavesOnlyChildWorkflowToDisk()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();

        var parent = new WorkflowGraph
        {
            Id = "rpc-parent",
            Name = "RPC Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["x"] = new() { Type = "int", Default = WorkflowValue.FromInt(3) },
                ["y"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Position = new(40, 120) },
                new() { Id = "n_mid", Type = "core.setVariable", Position = new(280, 120), Config = new() { ["name"] = WorkflowValue.FromString("y"), ["expression"] = WorkflowValue.FromString("vars.x * 10") } },
                new() { Id = "n_log", Type = "core.log", Position = new(520, 120), Config = new() { ["message"] = WorkflowValue.FromString("y={{ vars.y }}") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_mid", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_mid", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };
        repo.Save(parent);
        var originalParentDiskJson = repo.ExportJson("rpc-parent");

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        // 1. Preview mode is strictly read-only and writes nothing to disk
        using (var prevDoc = await RpcAsync(ws, "ex1", "workflow.extractSubWorkflow", new
        {
            workflow = parent,
            nodeIds = new[] { "n_mid" },
            newName = "Multiply Ten",
            preview = true
        }))
        {
            Assert.True(prevDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = prevDoc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("ok").GetBoolean());
            Assert.Equal(["x"], res.GetProperty("inferredInputs").EnumerateArray().Select(static e => e.GetString()!).ToArray());
            Assert.Equal(["y"], res.GetProperty("inferredOutputs").EnumerateArray().Select(static e => e.GetString()!).ToArray());
            Assert.Null(repo.Get("rpc-parent-sub"));
        }

        // 2. Apply mode saves ONLY the new child workflow via CreateNew and does NOT overwrite parent on disk
        using (var applyDoc = await RpcAsync(ws, "ex2", "workflow.extractSubWorkflow", new
        {
            workflow = parent,
            nodeIds = new[] { "n_mid" },
            newId = "multiply-ten",
            newName = "Multiply Ten",
            preview = false
        }))
        {
            Assert.True(applyDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = applyDoc.RootElement.GetProperty("result");
            Assert.Equal("multiply-ten", res.GetProperty("childWorkflow").GetProperty("id").GetString());
            Assert.False(string.IsNullOrWhiteSpace(res.GetProperty("createdCallNodeId").GetString()));

            var returnedParent = res.GetProperty("parentWorkflow").Deserialize<WorkflowGraph>(WorkflowJson.Options)!;
            Assert.Contains(returnedParent.Nodes, n => n.Type == "core.subWorkflow" && n.Config["workflowId"].AsString() == "multiply-ten");
            Assert.DoesNotContain(returnedParent.Nodes, n => n.Id == "n_mid");
        }

        // Child exists on disk; parent on disk is UNCHANGED (honoring Undo & Save Contract!)
        Assert.NotNull(repo.Get("multiply-ten"));
        Assert.Equal(originalParentDiskJson, repo.ExportJson("rpc-parent"));

        // 3. Duplicate ID rejected cleanly
        using (var dupDoc = await RpcAsync(ws, "ex3", "workflow.extractSubWorkflow", new
        {
            workflow = parent,
            nodeIds = new[] { "n_mid" },
            newId = "multiply-ten",
            newName = "Duplicate Child",
            preview = false
        }))
        {
            Assert.False(dupDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("already exists", dupDoc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }

    private static async Task<RunSnapshot> RunToCompletionAsync(
        WorkflowGraph workflow,
        INodeRegistry registry,
        IWorkflowResolver? resolver)
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: resolver);
        await runner.StartAsync(workflow).WaitAsync(TimeSpan.FromSeconds(5));
        return runner.LatestSnapshot;
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        return ws;
    }

    private static async Task<JsonDocument> RpcAsync(ClientWebSocket ws, string id, string method, object? @params = null)
    {
        var payload = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, cts.Token);
                ms.Write(buffer, 0, res.Count);
            }
            while (!res.EndOfMessage);

            var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetString() == id)
                return doc;

            doc.Dispose();
        }
    }

    private sealed class InMemoryResolver(params WorkflowGraph[] graphs) : IWorkflowResolver
    {
        private readonly Dictionary<string, WorkflowGraph> _map = graphs.ToDictionary(static g => g.Id, StringComparer.Ordinal);
        public WorkflowGraph? Get(string id) => _map.TryGetValue(id, out var g) ? g : null;
    }
}
