using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class SubWorkflowContractsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-subwf-m1-{Guid.NewGuid():N}");
    private readonly BuiltInNodeRegistry _registry = new();

    public SubWorkflowContractsTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task CoreReturn_EndsChildEarly_AndAutoWiresOutputInoutVarsAndReturnFieldsToCaller()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-ret"));
        var gw = new FakeGameGateway();

        var child = new WorkflowGraph
        {
            Id = "child-calc",
            Name = "Child Calc",
            Variables = new(StringComparer.Ordinal)
            {
                ["x"] = new() { Type = "int", Direction = "input", Required = true, Default = WorkflowValue.FromInt(0) },
                ["acc"] = new() { Type = "int", Direction = "inout", Default = WorkflowValue.FromInt(5) },
                ["computed"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) },
                ["secret"] = new() { Type = "string", Direction = "local", Default = WorkflowValue.FromString("internal-only") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c1",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("computed"),
                        ["expression"] = WorkflowValue.FromString("vars.x * 2")
                    }
                },
                new WorkflowNode
                {
                    Id = "ret",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("""{"status":"\"early\"","total":"vars.x + vars.acc"}""")
                    }
                },
                new WorkflowNode
                {
                    Id = "unreachable_after_ret",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("computed"),
                        ["expression"] = WorkflowValue.FromInt(9999)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "c1", FromPort = "exec.out", ToNode = "ret", ToPort = "exec.in" }
            ]
        };
        repo.Save(child);

        var parent = new WorkflowGraph
        {
            Id = "parent-caller",
            Name = "Parent Caller",
            Variables = new(StringComparer.Ordinal)
            {
                ["boundStatus"] = new() { Type = "string", Default = WorkflowValue.FromString("") },
                ["finalSum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call1",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-calc"),
                        ["inputBindings"] = WorkflowValue.FromString("x=7, acc=10"),
                        ["outputBindings"] = WorkflowValue.FromString("boundStatus=status")
                    }
                },
                new WorkflowNode
                {
                    Id = "sum",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("finalSum"),
                        ["expression"] = WorkflowValue.FromString("nodes.call1.total + nodes.call1.computed + nodes.call1.acc")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call1", FromPort = "exec.out", ToNode = "sum", ToPort = "exec.in" }
            ]
        };
        repo.Save(parent);

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo);
        await runner.StartAsync(parent);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        // total = 7+10 = 17, computed = 7*2 = 14, acc = 10 => 41
        Assert.Equal(41L, runner.LatestSnapshot.Variables["finalSum"].AsInt());
        Assert.Equal("early", runner.LatestSnapshot.Variables["boundStatus"].AsString());

        var callPin = runner.LatestSnapshot.NodePins["call1"];
        Assert.Equal("early", callPin.Outputs["status"].AsString());
        Assert.Equal(17L, callPin.Outputs["total"].AsInt());
        Assert.Equal(14L, callPin.Outputs["computed"].AsInt());
        Assert.Equal(10L, callPin.Outputs["acc"].AsInt());
        Assert.False(callPin.Outputs.ContainsKey("secret")); // local variable not leaked!
    }

    [Fact]
    public async Task CoreReturn_AtRootLevel_CompletesWorkflowEarly()
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "root-ret",
            Name = "Root Early Return",
            Variables = new(StringComparer.Ordinal)
            {
                ["flag"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "r",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal) { ["returnFields"] = WorkflowValue.FromString("""{"done":"true"}""") }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "r", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw);
        await runner.StartAsync(wf);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.True(runner.LatestSnapshot.NodePins["r"].Outputs["done"].AsBool());
    }

    [Fact]
    public void Validator_ValidatesInputBindingsSyntax_RequiredInputs_UndeclaredOutputs_AndReturnConfig()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-val"));
        var child = new WorkflowGraph
        {
            Id = "child-contract",
            Name = "Child Contract",
            Variables = new(StringComparer.Ordinal)
            {
                ["reqEmpty"] = new() { Type = "string", Direction = "input", Required = true, Default = WorkflowValue.FromString("") },
                ["reqWithDef"] = new() { Type = "int", Direction = "input", Required = true, Default = WorkflowValue.FromInt(3) },
                ["outVal"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = []
        };
        repo.Save(child);

        var caller = new WorkflowGraph
        {
            Id = "caller-bad",
            Name = "Caller Bad",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call_bad",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-contract"),
                        ["inputBindings"] = WorkflowValue.FromString("reqWithDef=((broken"),
                        ["outputBindings"] = WorkflowValue.FromString("localOut=nonExistentChildOut")
                    }
                },
                new WorkflowNode
                {
                    Id = "ret_bad",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("[1, 2, 3]")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call_bad", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call_bad", FromPort = "exec.out", ToNode = "ret_bad", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(caller, _registry, repo);
        Assert.Contains(issues, i => i.NodeId == "call_bad" && i.Code == "INVALID_EXPRESSION");
        Assert.Contains(issues, i => i.NodeId == "call_bad" && i.Code == "MISSING_REQUIRED_SUBWORKFLOW_INPUT" && i.Severity == ValidationSeverity.Warning);
        Assert.Contains(issues, i => i.NodeId == "call_bad" && i.Code == "UNDECLARED_SUBWORKFLOW_OUTPUT" && i.Severity == ValidationSeverity.Warning);
        Assert.Contains(issues, i => i.NodeId == "ret_bad" && i.Code == "INVALID_RETURN_CONFIG" && i.Severity == ValidationSeverity.Error);

        // Legacy schema v1 variable without direction/required/description deserializes as local/false/null!
        var legacy = WorkflowJson.Deserialize<WorkflowGraph>("""{"schemaVersion":1,"id":"leg","name":"Leg","variables":{"x":{"type":"int","default":5,"exposed":true,"label":"X"}},"nodes":[{"id":"s","type":"core.start"}],"edges":[]}""");
        Assert.NotNull(legacy);
        Assert.Equal("local", legacy!.Variables["x"].Direction);
        Assert.False(legacy.Variables["x"].Required);
        Assert.Null(legacy.Variables["x"].Description);
    }

    [Fact]
    public void DependencyIndex_AndRepository_SupportUsedByCycleCheckGuardedDeleteAndReferenceRename()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-deps"));
        var wfC = new WorkflowGraph
        {
            Id = "wf-c",
            Name = "Leaf C",
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = []
        };
        var wfB = new WorkflowGraph
        {
            Id = "wf-b",
            Name = "Mid B",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c1", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("wf-c") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c1", ToPort = "exec.in" }]
        };
        var wfA = new WorkflowGraph
        {
            Id = "wf-a",
            Name = "Root A",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "b1", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("wf-b") } },
                new WorkflowNode { Id = "dyn", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("{{ vars.dynId }}") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "b1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "b1", FromPort = "exec.out", ToNode = "dyn", ToPort = "exec.in" }
            ]
        };
        repo.Save(wfC);
        repo.Save(wfB);
        repo.Save(wfA);

        var idx = WorkflowDependencyIndex.Build(repo.ListAll());
        Assert.Single(idx.GetUsedBy("wf-c"));
        Assert.Equal("wf-b", idx.GetUsedBy("wf-c")[0].WorkflowId);
        Assert.Single(idx.GetDynamicCallSites("wf-a"));
        Assert.True(idx.WouldCreateCycle("wf-c", "wf-a"));
        Assert.True(idx.WouldCreateCycle("wf-a", "wf-a"));
        Assert.False(idx.WouldCreateCycle("wf-a", "wf-c"));

        // Guarded delete blocks while wf-b references wf-c
        var blocked = repo.DeleteGuarded("wf-c", force: false);
        Assert.False(blocked.Deleted);
        Assert.Single(blocked.BlockedBy);
        Assert.NotNull(repo.Get("wf-c"));

        // Rename with updateReferences rewrites wf-b -> wf-c-v2
        var renamed = repo.RenameWithReferences("wf-c", "wf-c-v2", "Leaf C v2", updateReferences: true);
        Assert.Equal("wf-c-v2", renamed.Workflow.Id);
        Assert.Contains("wf-b", renamed.UpdatedCallerIds);
        var updatedB = repo.Get("wf-b")!;
        Assert.Equal("wf-c-v2", updatedB.Nodes.Single(n => n.Id == "c1").Config["workflowId"].AsString());

        // Force delete removes wf-c-v2 even though wf-b calls it
        var forced = repo.DeleteGuarded("wf-c-v2", force: true);
        Assert.True(forced.Deleted);
        Assert.Null(repo.Get("wf-c-v2"));
    }

    [Fact]
    public async Task SubWorkflowRpcs_GetContractReferencesGuardedDeleteAndRename_WorkOverLoopbackWebSocket()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-rpc"));
        repo.Save(new WorkflowGraph
        {
            Id = "sub-helper",
            Name = "Sub Helper",
            Variables = new(StringComparer.Ordinal)
            {
                ["itemId"] = new() { Type = "int", Direction = "input", Required = true, Default = WorkflowValue.FromInt(0) },
                ["done"] = new() { Type = "bool", Direction = "output", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "r", Type = "core.return", Config = new(StringComparer.Ordinal) { ["returnFields"] = WorkflowValue.FromString("""{"extra":"1"}""") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "r", ToPort = "exec.in" }]
        });
        repo.Save(new WorkflowGraph
        {
            Id = "main-wf",
            Name = "Main WF",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("sub-helper") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        });

        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, _registry, gw, static _ => null);
        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        using (var contractDoc = await SendRpcAsync(ws, "r1", "workflow.getContract", new { id = "sub-helper" }))
        {
            Assert.True(contractDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = contractDoc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("hasReturnNode").GetBoolean());
            Assert.Single(res.GetProperty("inputs").EnumerateArray());
            Assert.Equal(2, res.GetProperty("outputs").GetArrayLength()); // done + extra
        }

        using (var refDoc = await SendRpcAsync(ws, "r2", "workflow.references", new { id = "sub-helper" }))
        {
            Assert.True(refDoc.RootElement.GetProperty("ok").GetBoolean());
            var refResult = refDoc.RootElement.GetProperty("result");
            Assert.Single(refResult.GetProperty("usedBy").EnumerateArray());
            var cycleIds = refResult.GetProperty("cycleCreatingIds").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("sub-helper", cycleIds);
            Assert.Contains("main-wf", cycleIds);
        }

        using (var badRefDoc = await SendRpcAsync(ws, "r2b", "workflow.references", new { id = "../escape" }))
        {
            Assert.False(badRefDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        using (var delBlocked = await SendRpcAsync(ws, "r3", "workflow.delete", new { id = "sub-helper" }))
        {
            Assert.True(delBlocked.RootElement.GetProperty("ok").GetBoolean());
            var res = delBlocked.RootElement.GetProperty("result");
            Assert.False(res.GetProperty("deleted").GetBoolean());
            Assert.Single(res.GetProperty("blockedBy").EnumerateArray());
        }

        using (var ren = await SendRpcAsync(ws, "r4", "workflow.rename", new { oldId = "sub-helper", newId = "sub-helper-2", updateReferences = true }))
        {
            Assert.True(ren.RootElement.GetProperty("ok").GetBoolean());
            Assert.Single(ren.RootElement.GetProperty("result").GetProperty("updatedCallers").EnumerateArray());
        }

        using (var delForced = await SendRpcAsync(ws, "r5", "workflow.delete", new { id = "sub-helper-2", force = true }))
        {
            Assert.True(delForced.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(delForced.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        }
    }

    [Fact]
    public async Task NaturalChildCompletion_AutoWiresOutputAndInoutVariablesWithoutOutputBindingsOrLeakingLocals()
    {
        var child = new WorkflowGraph
        {
            Id = "child-natural",
            Name = "Child Natural",
            Variables = new(StringComparer.Ordinal)
            {
                ["inOutVal"] = new() { Type = "int", Direction = "inout", Default = WorkflowValue.FromInt(1) },
                ["outText"] = new() { Type = "string", Direction = "output", Default = WorkflowValue.FromString("") },
                ["hiddenLocal"] = new() { Type = "string", Direction = "local", Default = WorkflowValue.FromString("secret") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "bump",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("inOutVal"),
                        ["expression"] = WorkflowValue.FromString("vars.inOutVal + 10")
                    }
                },
                new WorkflowNode
                {
                    Id = "fmt",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("outText"),
                        ["expression"] = WorkflowValue.FromString("\"ok:\" + vars.inOutVal")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "bump", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "bump", FromPort = "exec.out", ToNode = "fmt", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "parent-natural",
            Name = "Parent Natural",
            Variables = new(StringComparer.Ordinal)
            {
                ["summary"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call_nat",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-natural"),
                        ["inputBindings"] = WorkflowValue.FromString("inOutVal=5")
                    }
                },
                new WorkflowNode
                {
                    Id = "read",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("summary"),
                        ["expression"] = WorkflowValue.FromString("nodes.call_nat.outText + \"#\" + nodes.call_nat.inOutVal")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call_nat", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call_nat", FromPort = "exec.out", ToNode = "read", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);
        await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("ok:15#15", runner.LatestSnapshot.Variables["summary"].AsString());
        Assert.False(runner.LatestSnapshot.NodePins["call_nat"].Outputs.ContainsKey("hiddenLocal"));
    }

    [Fact]
    public async Task CoreReturn_InsideChildForLoop_ExitsImmediatelyAndExposesFields()
    {
        var child = new WorkflowGraph
        {
            Id = "child-loop-ret",
            Name = "Child Loop Return",
            Variables = new(StringComparer.Ordinal)
            {
                ["i"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "loop",
                    Type = "core.for",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["count"] = WorkflowValue.FromInt(10),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "check",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("vars.i == 3")
                    }
                },
                new WorkflowNode
                {
                    Id = "ret",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("""{"stoppedAt":"vars.i"}""")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "loop", FromPort = "exec.body", ToNode = "check", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "check", FromPort = "exec.true", ToNode = "ret", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "check", FromPort = "exec.false", ToNode = "loop", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "parent-loop-ret",
            Name = "Parent Loop Return",
            Variables = new(StringComparer.Ordinal)
            {
                ["hit"] = new() { Type = "int", Default = WorkflowValue.FromInt(-1) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("child-loop-ret") }
                },
                new WorkflowNode
                {
                    Id = "cap",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("hit"),
                        ["expression"] = WorkflowValue.FromString("nodes.call.stoppedAt")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call", FromPort = "exec.out", ToNode = "cap", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);
        await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(3L, runner.LatestSnapshot.Variables["hit"].AsInt());
        Assert.Equal(3L, runner.LatestSnapshot.NodePins["call"].Outputs["i"].AsInt());
    }

    [Fact]
    public void Validator_ChecksReturnFieldExpressions_AndAllowsDynamicWorkflowIdWithoutStaticContractWarnings()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-dyn-and-ret",
            Name = "Dynamic And Return",
            Variables = new(StringComparer.Ordinal)
            {
                ["subId"] = new() { Type = "string", Default = WorkflowValue.FromString("missing-at-design-time") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "dyn_call",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("{{ vars.subId }}"),
                        ["inputBindings"] = WorkflowValue.FromString("x=1 + 2")
                    }
                },
                new WorkflowNode
                {
                    Id = "ret_bad_expr",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("""{"badExpr":"((broken","badTmpl":"{{ vars.x + }}"}""")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "dyn_call", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "dyn_call", FromPort = "exec.out", ToNode = "ret_bad_expr", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(wf, _registry, new InMemoryWorkflowResolver());
        Assert.DoesNotContain(issues, i => i.NodeId == "dyn_call");
        Assert.Contains(issues, i => i.NodeId == "ret_bad_expr" && i.Code == "INVALID_EXPRESSION");
        Assert.Contains(issues, i => i.NodeId == "ret_bad_expr" && i.Code == "INVALID_TEMPLATE");
    }

    [Fact]
    public async Task ThreeLevelNestedFault_UnwindsToNearestAncestorExecError_OrPreservesFullCallStackWhenUncaught()
    {
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.deepBoom", (_, _) =>
            Task.FromResult(NodeResult.Fault("DEEP_BOOM", "level-3 exploded"))));

        var leaf = new WorkflowGraph
        {
            Id = "lvl3-leaf",
            Name = "Level 3 Leaf",
            Nodes =
            [
                new WorkflowNode { Id = "ls", Type = "core.start" },
                new WorkflowNode { Id = "boom", Type = "test.deepBoom" }
            ],
            Edges = [new WorkflowEdge { Id = "le1", FromNode = "ls", FromPort = "exec.out", ToNode = "boom", ToPort = "exec.in" }]
        };

        // Case 1: Uncaught across all 3 levels -> Faulted with full 3-frame CallStack preserved.
        var midUncaught = new WorkflowGraph
        {
            Id = "lvl2-mid",
            Name = "Level 2 Mid",
            Nodes =
            [
                new WorkflowNode { Id = "ms", Type = "core.start" },
                new WorkflowNode { Id = "mcall", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("lvl3-leaf") } }
            ],
            Edges = [new WorkflowEdge { Id = "me1", FromNode = "ms", FromPort = "exec.out", ToNode = "mcall", ToPort = "exec.in" }]
        };
        var root = new WorkflowGraph
        {
            Id = "lvl1-root",
            Name = "Level 1 Root",
            Nodes =
            [
                new WorkflowNode { Id = "rs", Type = "core.start" },
                new WorkflowNode { Id = "rcall", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("lvl2-mid") } }
            ],
            Edges = [new WorkflowEdge { Id = "re1", FromNode = "rs", FromPort = "exec.out", ToNode = "rcall", ToPort = "exec.in" }]
        };

        using (var runner = new WorkflowRunner(registry, new FakeGameGateway(), workflowResolver: new InMemoryWorkflowResolver(root, midUncaught, leaf)))
        {
            await runner.StartAsync(root).WaitAsync(TimeSpan.FromSeconds(5));
            var snap = runner.LatestSnapshot;
            Assert.Equal(RunStatus.Faulted, snap.Status);
            Assert.NotNull(snap.CallStack);
            Assert.Equal(3, snap.CallStack!.Count);
            Assert.Equal("lvl1-root", snap.CallStack[0].WorkflowId);
            Assert.Equal("lvl2-mid", snap.CallStack[1].WorkflowId);
            Assert.Equal("lvl3-leaf", snap.CallStack[2].WorkflowId);
            Assert.Equal("boom", snap.CallStack[2].ActiveNodeId);
            Assert.Equal("DEEP_BOOM", snap.NodePins["rcall"].ErrorCode);
        }

        // Case 2: Mid-level catches exec.error and returns cleanly to Root.
        var midCaught = new WorkflowGraph
        {
            Id = "lvl2-mid",
            Name = "Level 2 Mid Catch",
            Variables = new(StringComparer.Ordinal)
            {
                ["recovered"] = new() { Type = "string", Direction = "output", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ms", Type = "core.start" },
                new WorkflowNode { Id = "mcall", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("lvl3-leaf") } },
                new WorkflowNode
                {
                    Id = "mcatch",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("recovered"),
                        ["expression"] = WorkflowValue.FromString("vars.lastErrorCode")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "me1", FromNode = "ms", FromPort = "exec.out", ToNode = "mcall", ToPort = "exec.in" },
                new WorkflowEdge { Id = "me2", FromNode = "mcall", FromPort = "exec.error", ToNode = "mcatch", ToPort = "exec.in" }
            ]
        };

        using (var runner = new WorkflowRunner(registry, new FakeGameGateway(), workflowResolver: new InMemoryWorkflowResolver(root, midCaught, leaf)))
        {
            await runner.StartAsync(root).WaitAsync(TimeSpan.FromSeconds(5));
            var snap = runner.LatestSnapshot;
            Assert.Equal(RunStatus.Completed, snap.Status);
            Assert.Equal("DEEP_BOOM", snap.NodePins["rcall"].Outputs["recovered"].AsString());
        }
    }

    [Fact]
    public void DependencyIndexCycleTargets_AndSaveAndRenameWithReferences_AndDeleteGuardedPathCheck()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-save-rename"));
        var leaf = new WorkflowGraph { Id = "leaf", Name = "Leaf", Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }], Edges = [] };
        var mid = new WorkflowGraph
        {
            Id = "mid",
            Name = "Mid",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("leaf") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };
        var root = new WorkflowGraph
        {
            Id = "root",
            Name = "Root",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("mid") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };
        repo.Save(leaf);
        repo.Save(mid);
        repo.Save(root);

        var idx = WorkflowDependencyIndex.Build(repo.ListAll());
        var leafReport = idx.GetReport("leaf");
        Assert.Equal(["leaf", "mid", "root"], leafReport.CycleCreatingIds);
        Assert.Equal(["root"], idx.GetReport("root").CycleCreatingIds);

        // SaveAndRenameWithReferences rewrites mid -> leaf-v2 cleanly.
        var editedLeaf = leaf with { Id = "leaf-v2", Name = "Leaf V2" };
        var saveRes = repo.SaveAndRenameWithReferences("leaf", editedLeaf, updateReferences: true);
        Assert.Equal("leaf-v2", saveRes.Workflow.Id);
        Assert.Equal(["mid"], saveRes.UpdatedCallerIds);
        Assert.Equal("leaf-v2", repo.Get("mid")!.Nodes.Single(n => n.Id == "c").Config["workflowId"].AsString());

        // Path traversal rejected by DeleteGuarded.
        Assert.Throws<ArgumentException>(() => repo.DeleteGuarded("../evil", force: false));
    }

    [Fact]
    public async Task CsvFixedJsonInputBindings_PassValidationAndBindJsonIntoChild_AndRejectMalformedJson()
    {
        var child = new WorkflowGraph
        {
            Id = "child-json-in",
            Name = "Child JSON Input",
            Variables = new(StringComparer.Ordinal)
            {
                ["payload"] = new() { Type = "json", Direction = "input", Required = true, Default = WorkflowValue.FromJsonStrict("{}") },
                ["items"] = new() { Type = "json", Direction = "input", Required = true, Default = WorkflowValue.FromJsonStrict("[]") },
                ["summary"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "calc",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("summary"),
                        ["expression"] = WorkflowValue.FromString("vars.payload.a + len(vars.items)")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "calc", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "parent-json-in",
            Name = "Parent JSON Input",
            Variables = new(StringComparer.Ordinal)
            {
                ["result"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call_json",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-json-in"),
                        ["inputBindings"] = WorkflowValue.FromString("""payload={"a":10,"nested":{"ok":true}}, items=[1,2,3]""")
                    }
                },
                new WorkflowNode
                {
                    Id = "read",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("result"),
                        ["expression"] = WorkflowValue.FromString("nodes.call_json.summary")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call_json", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "call_json", FromPort = "exec.out", ToNode = "read", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        var issues = WorkflowValidator.ValidateForRun(parent, _registry, resolver);
        Assert.DoesNotContain(issues, i => i.Severity == ValidationSeverity.Error);

        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);
        await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(13L, runner.LatestSnapshot.Variables["result"].AsInt()); // 10 + 3

        // Malformed JSON literal in CSV inputBindings fails both validation and runtime cleanly.
        var badParent = parent with
        {
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call_bad_json",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-json-in"),
                        ["inputBindings"] = WorkflowValue.FromString("payload={not-json}")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call_bad_json", ToPort = "exec.in" }]
        };
        var badIssues = WorkflowValidator.ValidateForRun(badParent, _registry, resolver);
        Assert.Contains(badIssues, i => i.NodeId == "call_bad_json" && i.Code == "INVALID_INPUT_BINDINGS" && i.Severity == ValidationSeverity.Error);

        var handler = new SubWorkflowNodeHandler();
        var badRes = await handler.ExecuteAsync(
            new NodeExecutionContext(
                badParent.Nodes[1],
                new FakeGameGateway(),
                new Core.Expressions.ExpressionEvaluator(),
                TimeProvider.System,
                new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
                new Dictionary<string, int>(StringComparer.Ordinal),
                static (_, _, _) => { }),
            CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, badRes.Kind);
        Assert.Equal("INVALID_INPUT_BINDINGS", badRes.ErrorCode);
    }

    [Fact]
    public void DeleteGuarded_ExcludesSelfReferences_SoBrokenSelfCallingWorkflowCanBeDeleted()
    {
        var dir = Path.Combine(_tempDir, "wf-self-del");
        Directory.CreateDirectory(dir);
        var repo = new WorkflowRepository(dir);
        var selfRef = new WorkflowGraph
        {
            Id = "self-broken",
            Name = "Self Broken",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c_self",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("self-broken") }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c_self", ToPort = "exec.in" }]
        };
        // Simulate a hand-edited/corrupted workflow file on disk that calls itself.
        File.WriteAllText(Path.Combine(dir, "self-broken.json"), WorkflowJson.Serialize(selfRef));
        Assert.NotNull(repo.Get("self-broken"));

        var res = repo.DeleteGuarded("self-broken", force: false);
        Assert.True(res.Deleted);
        Assert.Empty(res.BlockedBy);
        Assert.Null(repo.Get("self-broken"));
    }

    [Fact]
    public async Task CoreReturn_WithMaxRetriesGreaterThanZero_DoesNotRetryOrEmitWarnLogs()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-ret-noretry"));
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, true, 7);

        var child = new WorkflowGraph
        {
            Id = "child-ret-retry",
            Name = "Child Return Retry",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "ret",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("""{"items":"inventory.hq(36116)","status":"\"ok\""}""")
                    },
                    Resilience = new() { TimeoutMs = 0, MaxRetries = 3, RetryDelayMs = 500 }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "ret", ToPort = "exec.in" }]
        };
        repo.Save(child);

        var parent = new WorkflowGraph
        {
            Id = "parent-ret-retry",
            Name = "Parent Return Retry",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call1",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("child-ret-retry") }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call1", ToPort = "exec.in" }]
        };
        repo.Save(parent);

        // 1. Root-level core.return with MaxRetries = 3 completes immediately with 0ms delay and 1 execution
        using (var rootRunner = new WorkflowRunner(_registry, gw, time: clock))
        {
            var startTs = clock.GetTimestamp();
            await rootRunner.StartAsync(child).WaitAsync(TimeSpan.FromSeconds(5));
            var elapsed = clock.GetElapsedTime(startTs);

            Assert.Equal(RunStatus.Completed, rootRunner.LatestSnapshot.Status);
            Assert.Equal(TimeSpan.Zero, elapsed);
            Assert.Equal(0, clock.ActiveTimerCount);
            Assert.Equal(1, gw.GetItemCountCalls);
            Assert.Equal(7L, rootRunner.LatestSnapshot.NodePins["ret"].Outputs["items"].AsInt());
            Assert.Equal("ok", rootRunner.LatestSnapshot.NodePins["ret"].Outputs["status"].AsString());
            Assert.DoesNotContain(rootRunner.RecentLogs, l => l.Level == "WARN");
        }

        // 2. Sub-workflow core.return with MaxRetries = 3 completes immediately with 0ms delay and 1 execution
        using (var parentRunner = new WorkflowRunner(_registry, gw, time: clock, workflowResolver: repo))
        {
            var startTs = clock.GetTimestamp();
            await parentRunner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));
            var elapsed = clock.GetElapsedTime(startTs);

            Assert.Equal(RunStatus.Completed, parentRunner.LatestSnapshot.Status);
            Assert.Equal(TimeSpan.Zero, elapsed);
            Assert.Equal(0, clock.ActiveTimerCount);
            Assert.Equal(2, gw.GetItemCountCalls); // +1 for sub-workflow run
            Assert.Equal(7L, parentRunner.LatestSnapshot.NodePins["call1"].Outputs["items"].AsInt());
            Assert.Equal("ok", parentRunner.LatestSnapshot.NodePins["call1"].Outputs["status"].AsString());
            Assert.DoesNotContain(parentRunner.RecentLogs, l => l.Level == "WARN");
        }
    }

    [Fact]
    public async Task TestSingleNodeAsync_CoreReturnWithMaxRetries_CompletesWithoutRetry()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, true, 12);

        var wf = new WorkflowGraph
        {
            Id = "single-ret-retry",
            Name = "Single Return Retry",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "ret",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("""{"qty":"inventory.hq(36116)"}""")
                    },
                    Resilience = new() { TimeoutMs = 0, MaxRetries = 3, RetryDelayMs = 500 }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "ret", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var startTs = clock.GetTimestamp();
        var pin = await runner.TestSingleNodeAsync(wf, "ret", ct: CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("completed", pin.Status);
        Assert.Equal(TimeSpan.Zero, clock.GetElapsedTime(startTs));
        Assert.Equal(1, gw.GetItemCountCalls);
        Assert.Equal(12L, pin.Outputs["qty"].AsInt());
        Assert.DoesNotContain(runner.RecentLogs, l => l.Level == "WARN");
    }

    [Fact]
    public async Task CoreReturn_WithInvalidConfigAndMaxRetries_StillFaultsAndRetriesNormally()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();

        var wf = new WorkflowGraph
        {
            Id = "bad-ret-retry",
            Name = "Bad Return Retry",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "ret_bad",
                    Type = "core.return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("not-json")
                    },
                    Resilience = new() { TimeoutMs = 0, MaxRetries = 2, RetryDelayMs = 500 }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "ret_bad", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: clock);
        var task = runner.TestSingleNodeAsync(wf, "ret_bad", ct: CancellationToken.None);

        // Expect 2 retry delays (500ms each) before returning final INVALID_RETURN_CONFIG fault
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(500);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(500);

        var pin = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("faulted", pin.Status);
        Assert.Equal("INVALID_RETURN_CONFIG", pin.ErrorCode);
        Assert.Equal(1000.0, pin.ElapsedMs);
        Assert.Equal(2, runner.RecentLogs.Count(l => l.Level == "WARN" && l.Message.Contains("INVALID_RETURN_CONFIG", StringComparison.Ordinal)));
    }

    private static async Task<JsonDocument> SendRpcAsync(ClientWebSocket ws, string id, string method, object? @params = null)
    {
        var req = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(req), WebSocketMessageType.Text, true, CancellationToken.None);

        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);

            var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetString() == id)
                return doc;
            doc.Dispose();
        }
    }
}
