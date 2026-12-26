using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class SubWorkflowNestedDebuggingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-subwf-m2-{Guid.NewGuid():N}");
    private readonly BuiltInNodeRegistry _registry = new();

    public SubWorkflowNestedDebuggingTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static (WorkflowGraph Root, WorkflowGraph Mid, WorkflowGraph Leaf) BuildThreeLevelWorkflows()
    {
        var leaf = new WorkflowGraph
        {
            Id = "wf-leaf",
            Name = "Leaf",
            Variables = new(StringComparer.Ordinal)
            {
                ["x"] = new() { Type = "int", Direction = "input", Default = WorkflowValue.FromInt(0) },
                ["leafOut"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ls", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "l_step1",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("leafOut"),
                        ["expression"] = WorkflowValue.FromString("vars.x + 10")
                    }
                },
                new WorkflowNode
                {
                    Id = "l_step2",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("leafOut"),
                        ["expression"] = WorkflowValue.FromString("vars.leafOut * 2")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "le1", FromNode = "ls", FromPort = "exec.out", ToNode = "l_step1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "le2", FromNode = "l_step1", FromPort = "exec.out", ToNode = "l_step2", ToPort = "exec.in" }
            ]
        };

        var mid = new WorkflowGraph
        {
            Id = "wf-mid",
            Name = "Mid",
            Variables = new(StringComparer.Ordinal)
            {
                ["seed"] = new() { Type = "int", Direction = "input", Default = WorkflowValue.FromInt(0) },
                ["midOut"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ms", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m_call_leaf",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-leaf"),
                        ["inputBindings"] = WorkflowValue.FromString("x=vars.seed + 1")
                    }
                },
                new WorkflowNode
                {
                    Id = "m_after",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("midOut"),
                        ["expression"] = WorkflowValue.FromString("nodes.m_call_leaf.leafOut + 5")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "me1", FromNode = "ms", FromPort = "exec.out", ToNode = "m_call_leaf", ToPort = "exec.in" },
                new WorkflowEdge { Id = "me2", FromNode = "m_call_leaf", FromPort = "exec.out", ToNode = "m_after", ToPort = "exec.in" }
            ]
        };

        var root = new WorkflowGraph
        {
            Id = "wf-root",
            Name = "Root",
            Variables = new(StringComparer.Ordinal)
            {
                ["final"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "rs", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "r_call_mid",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-mid"),
                        ["inputBindings"] = WorkflowValue.FromString("seed=4")
                    }
                },
                new WorkflowNode
                {
                    Id = "r_after",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("final"),
                        ["expression"] = WorkflowValue.FromString("nodes.r_call_mid.midOut")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "re1", FromNode = "rs", FromPort = "exec.out", ToNode = "r_call_mid", ToPort = "exec.in" },
                new WorkflowEdge { Id = "re2", FromNode = "r_call_mid", FromPort = "exec.out", ToNode = "r_after", ToPort = "exec.in" }
            ]
        };

        return (root, mid, leaf);
    }

    private static Task<RunSnapshot> WaitForPauseAsync(WorkflowRunner runner, string expectedNodeId, int? expectedDepth = null)
    {
        var tcs = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handler(RunSnapshot snap)
        {
            if (snap.Status == RunStatus.Paused &&
                string.Equals(snap.ActiveNodeId, expectedNodeId, StringComparison.Ordinal) &&
                (!expectedDepth.HasValue || (snap.ActiveFrame?.Depth ?? 0) == expectedDepth.Value))
            {
                tcs.TrySetResult(snap);
            }
        }

        runner.SnapshotChanged += Handler;
        Handler(runner.LatestSnapshot);

        return tcs.Task.ContinueWith(t =>
        {
            runner.SnapshotChanged -= Handler;
            return t.Result;
        }, TaskScheduler.Default);
    }

    [Fact]
    public async Task StepOver_RunsNestedSubWorkflowsAtFullSpeedAndPausesOnNextCallerNode()
    {
        var (root, mid, leaf) = BuildThreeLevelWorkflows();
        var resolver = new InMemoryWorkflowResolver(root, mid, leaf);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);

        var pauseStart = WaitForPauseAsync(runner, "rs", 0);
        var runTask = runner.StartAsync(root, startPaused: true);
        await pauseStart.WaitAsync(TimeSpan.FromSeconds(5));

        var pauseCall = WaitForPauseAsync(runner, "r_call_mid", 0);
        runner.StepOver();
        await pauseCall.WaitAsync(TimeSpan.FromSeconds(5));

        // StepOver on r_call_mid must execute Mid and Leaf completely without pausing inside them,
        // then pause directly on r_after at Depth 0.
        var pausedInsideChild = false;
        runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && (s.CallStack?.Count ?? 0) > 1)
                pausedInsideChild = true;
        };

        var pauseAfter = WaitForPauseAsync(runner, "r_after", 0);
        runner.StepOver();
        var afterSnap = await pauseAfter.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(pausedInsideChild);
        Assert.Single(afterSnap.CallStack!);
        Assert.Equal("completed", afterSnap.NodePins["r_call_mid"].Status);
        // seed=4 -> x=5 -> (5+10)*2=30 -> +5=35
        Assert.Equal(35L, afterSnap.NodePins["r_call_mid"].Outputs["midOut"].AsInt());

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(35L, runner.LatestSnapshot.Variables["final"].AsInt());
    }

    [Fact]
    public async Task StepIntoAndStepOut_NavigateThreeLevelsWithPerFramePinsEdgesAndVariables()
    {
        var (root, mid, leaf) = BuildThreeLevelWorkflows();
        var resolver = new InMemoryWorkflowResolver(root, mid, leaf);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);

        var pauseStart = WaitForPauseAsync(runner, "rs", 0);
        var runTask = runner.StartAsync(root, startPaused: true);
        await pauseStart.WaitAsync(TimeSpan.FromSeconds(5));

        var pauseCallMid = WaitForPauseAsync(runner, "r_call_mid", 0);
        runner.StepInto();
        await pauseCallMid.WaitAsync(TimeSpan.FromSeconds(5));

        // StepInto r_call_mid -> enters wf-mid at Depth 1 (ms).
        var pauseMs = WaitForPauseAsync(runner, "ms", 1);
        runner.StepInto();
        var msSnap = await pauseMs.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, msSnap.CallStack!.Count);
        Assert.Equal("wf-mid", msSnap.CallStack[1].WorkflowId);
        Assert.Equal("r_call_mid", msSnap.CallStack[1].CallingNodeId);
        Assert.Equal(4L, msSnap.CallStack[1].Variables!["seed"].AsInt());
        Assert.Equal(4L, msSnap.ActiveVariables["seed"].AsInt());
        // Root snapshot Variables stays on root frame for backward compatibility.
        Assert.True(msSnap.Variables.ContainsKey("final"));
        Assert.False(msSnap.Variables.ContainsKey("seed"));

        // StepOver ms -> pauses on m_call_leaf at Depth 1 with mid's LastEdgeId = me1 and ms pin completed.
        var pauseCallLeaf = WaitForPauseAsync(runner, "m_call_leaf", 1);
        runner.StepOver();
        var midSnap = await pauseCallLeaf.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("me1", midSnap.CallStack![1].LastEdgeId);
        Assert.Equal("completed", midSnap.CallStack[1].NodePins!["ms"].Status);

        // StepInto m_call_leaf -> enters wf-leaf at Depth 2 (ls), then StepInto to l_step1 and l_step2.
        var pauseLs = WaitForPauseAsync(runner, "ls", 2);
        runner.StepInto();
        await pauseLs.WaitAsync(TimeSpan.FromSeconds(5));

        var pauseL1 = WaitForPauseAsync(runner, "l_step1", 2);
        runner.StepInto();
        var l1Snap = await pauseL1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, l1Snap.CallStack!.Count);
        Assert.Equal("wf-leaf", l1Snap.CallStack[2].WorkflowId);
        Assert.Equal("m_call_leaf", l1Snap.CallStack[2].CallingNodeId);
        Assert.Equal("le1", l1Snap.CallStack[2].LastEdgeId);
        Assert.Equal(5L, l1Snap.CallStack[2].Variables!["x"].AsInt());

        // StepOver l_step1 -> pauses on l_step2 with leafOut updated to 15 on Depth 2 frame!
        var pauseL2 = WaitForPauseAsync(runner, "l_step2", 2);
        runner.StepOver();
        var l2Snap = await pauseL2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(15L, l2Snap.CallStack![2].Variables!["leafOut"].AsInt());
        Assert.Equal("le2", l2Snap.CallStack[2].LastEdgeId);
        Assert.Equal("completed", l2Snap.CallStack[2].NodePins!["l_step1"].Status);

        // StepOut from Leaf (Depth 2) -> finishes l_step2 and pauses at m_after in Mid (Depth 1).
        var pauseMidAfter = WaitForPauseAsync(runner, "m_after", 1);
        runner.StepOut();
        var midAfterSnap = await pauseMidAfter.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, midAfterSnap.CallStack!.Count);
        Assert.Equal("me2", midAfterSnap.CallStack[1].LastEdgeId);
        Assert.Equal("completed", midAfterSnap.CallStack[1].NodePins!["m_call_leaf"].Status);
        Assert.Equal(30L, midAfterSnap.CallStack[1].NodePins!["m_call_leaf"].Outputs["leafOut"].AsInt());

        // StepOut from Mid (Depth 1) -> finishes m_after and pauses at r_after in Root (Depth 0).
        var pauseRootAfter = WaitForPauseAsync(runner, "r_after", 0);
        runner.StepOut();
        var rootAfterSnap = await pauseRootAfter.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(rootAfterSnap.CallStack!);
        Assert.Equal("re2", rootAfterSnap.LastEdgeId);

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(35L, runner.LatestSnapshot.Variables["final"].AsInt());
    }

    [Fact]
    public async Task ScopedBreakpoints_PreventNodeIdCollisionsAcrossFrames_AndWinDuringStepOver()
    {
        // Both parent and child have a node literally named "n_work"!
        var child = new WorkflowGraph
        {
            Id = "wf-child-bp",
            Name = "Child BP",
            Variables = new(StringComparer.Ordinal)
            {
                ["cVal"] = new() { Type = "int", Direction = "output", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_work",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("cVal"), ["expression"] = WorkflowValue.FromInt(99) }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_work", ToPort = "exec.in" }]
        };

        var root = new WorkflowGraph
        {
            Id = "wf-root-bp",
            Name = "Root BP",
            Variables = new(StringComparer.Ordinal)
            {
                ["rVal"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_work",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("rVal"), ["expression"] = WorkflowValue.FromInt(1) }
                },
                new WorkflowNode
                {
                    Id = "call_c",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("wf-child-bp") }
                },
                new WorkflowNode
                {
                    Id = "r_done",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("rVal"), ["expression"] = WorkflowValue.FromString("nodes.call_c.cVal") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_work", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_work", FromPort = "exec.out", ToNode = "call_c", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "call_c", FromPort = "exec.out", ToNode = "r_done", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(root, child);

        // Case 1: Bare "n_work" matches root (Depth 0) ONLY — does NOT collide with child's "n_work".
        using (var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver))
        {
            var pausedDepths = new List<int>();
            runner.SnapshotChanged += s =>
            {
                if (s.Status == RunStatus.Paused)
                    pausedDepths.Add(s.ActiveFrame?.Depth ?? -1);
            };
            runner.SetBreakpoints(["n_work"]);

            var pRoot = WaitForPauseAsync(runner, "n_work", 0);
            var t = runner.StartAsync(root);
            await pRoot.WaitAsync(TimeSpan.FromSeconds(5));
            runner.Resume();
            await t.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.Equal([0], pausedDepths);
            Assert.Equal(99L, runner.LatestSnapshot.Variables["rVal"].AsInt());
        }

        // Case 2: Scoped "wf-child-bp:n_work" skips root's "n_work" AND wins during StepOver on call_c!
        using (var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver))
        {
            runner.SetBreakpoints(["wf-root-bp:call_c", "wf-child-bp:n_work"]);

            var pCall = WaitForPauseAsync(runner, "call_c", 0);
            var t = runner.StartAsync(root);
            await pCall.WaitAsync(TimeSpan.FromSeconds(5));

            // User clicks Step Over on call_c, but child breakpoint MUST win!
            var pChildBp = WaitForPauseAsync(runner, "n_work", 1);
            runner.StepOver();
            var childBpSnap = await pChildBp.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Breakpoint hit", childBpSnap.StatusReason, StringComparison.Ordinal);
            Assert.Equal("wf-child-bp", childBpSnap.ActiveFrame!.WorkflowId);

            // Now Step Out returns cleanly to r_done in root!
            var pRootDone = WaitForPauseAsync(runner, "r_done", 0);
            runner.StepOut();
            await pRootDone.WaitAsync(TimeSpan.FromSeconds(5));

            runner.Resume();
            await t.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        }
    }

    [Fact]
    public async Task NestedExecution_RecordsDepthAndWorkflowIdInRunHistoryDetail_AndSanitizesCallStackFrames()
    {
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.boomWithHugeVar", (ctx, _) =>
        {
            ctx.SetVariable("huge", WorkflowValue.FromString(new string('Z', 6000)));
            return Task.FromResult(NodeResult.Fault("NESTED_FAIL", "deep failure"));
        }));

        var leaf = new WorkflowGraph
        {
            Id = "wf-hist-leaf",
            Name = "Hist Leaf",
            Variables = new(StringComparer.Ordinal) { ["huge"] = new() { Type = "string", Default = WorkflowValue.FromString("") } },
            Nodes =
            [
                new WorkflowNode { Id = "ls", Type = "core.start" },
                new WorkflowNode { Id = "lb", Type = "test.boomWithHugeVar" }
            ],
            Edges = [new WorkflowEdge { Id = "le1", FromNode = "ls", FromPort = "exec.out", ToNode = "lb", ToPort = "exec.in" }]
        };
        var root = new WorkflowGraph
        {
            Id = "wf-hist-root",
            Name = "Hist Root",
            Nodes =
            [
                new WorkflowNode { Id = "rs", Type = "core.start" },
                new WorkflowNode { Id = "rc", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("wf-hist-leaf") } }
            ],
            Edges = [new WorkflowEdge { Id = "re1", FromNode = "rs", FromPort = "exec.out", ToNode = "rc", ToPort = "exec.in" }]
        };

        var resolver = new InMemoryWorkflowResolver(root, leaf);
        using var history = new ExecutionHistoryStore(Path.Combine(_tempDir, "hist"));
        using var runner = new WorkflowRunner(registry, new FakeGameGateway(), workflowResolver: resolver, historyStore: history);

        await runner.StartAsync(root).WaitAsync(TimeSpan.FromSeconds(5));
        await history.FlushAsync();

        var summary = history.GetSummaries()[0];
        var detail = await history.GetDetailAsync(summary.RunId);
        Assert.NotNull(detail);

        Assert.Contains(detail!.Trace, s => s.NodeId == "rs" && s.Depth == 0 && s.WorkflowId == "wf-hist-root");
        Assert.Contains(detail.Trace, s => s.NodeId == "lb" && s.Depth == 1 && s.WorkflowId == "wf-hist-leaf" && s.ErrorCode == "NESTED_FAIL");

        Assert.Equal(2, detail.CallStack.Count);
        Assert.Equal("wf-hist-leaf", detail.CallStack[1].WorkflowId);
        Assert.Equal("rc", detail.CallStack[1].CallingNodeId);
        var hugeSanitized = detail.CallStack[1].Variables!["huge"].AsString();
        Assert.True(hugeSanitized.Length < 4200, $"Expected sanitized child var, got length {hugeSanitized.Length}");
        Assert.Contains("[truncated]", hugeSanitized, StringComparison.Ordinal);
        Assert.Equal("faulted", detail.CallStack[1].NodePins!["lb"].Status);
    }

    [Fact]
    public async Task StepIntoStepOutAndScopedBreakpoints_WorkOverLoopbackWebSocketRpcs()
    {
        var (root, mid, leaf) = BuildThreeLevelWorkflows();
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "rpc-wf"));
        repo.Save(leaf);
        repo.Save(mid);
        repo.Save(root);

        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, _registry, gw, static _ => null);
        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        using (var bpDoc = await SendRpcAsync(ws, "bp1", "debug.setBreakpoints", new { nodeIds = new[] { "wf-mid:m_call_leaf" } }))
        {
            Assert.True(bpDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("wf-mid:m_call_leaf", bpDoc.RootElement.GetProperty("result").GetProperty("breakpoints")[0].GetString());
        }

        var pMidCall = WaitForPauseAsync(runner, "m_call_leaf", 1);
        using (var startDoc = await SendRpcAsync(ws, "s1", "run.start", new { id = "wf-root" }))
        {
            Assert.True(startDoc.RootElement.GetProperty("ok").GetBoolean());
        }
        await pMidCall.WaitAsync(TimeSpan.FromSeconds(5));

        // StepInto via RPC -> enters wf-leaf at Depth 2 (ls)
        var pLeafStart = WaitForPauseAsync(runner, "ls", 2);
        using (var intoDoc = await SendRpcAsync(ws, "s2", "run.stepInto"))
        {
            Assert.True(intoDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("into", intoDoc.RootElement.GetProperty("result").GetProperty("mode").GetString());
        }
        await pLeafStart.WaitAsync(TimeSpan.FromSeconds(5));

        // StepOut via RPC -> returns to m_after in wf-mid at Depth 1
        var pMidAfter = WaitForPauseAsync(runner, "m_after", 1);
        using (var outDoc = await SendRpcAsync(ws, "s3", "run.stepOut"))
        {
            Assert.True(outDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("out", outDoc.RootElement.GetProperty("result").GetProperty("mode").GetString());
        }
        await pMidAfter.WaitAsync(TimeSpan.FromSeconds(5));

        using (var resDoc = await SendRpcAsync(ws, "s4", "run.resume"))
        {
            Assert.True(resDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        var activeTask = runner.ActiveRunTask;
        if (activeTask is not null)
            await activeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(35L, runner.LatestSnapshot.Variables["final"].AsInt());
    }

    [Fact]
    public async Task EvaluateExpressionAsync_ResolvesLiveChildFrameVariablesAndPinsWhenPaused()
    {
        var (root, mid, leaf) = BuildThreeLevelWorkflows();
        var resolver = new InMemoryWorkflowResolver(root, mid, leaf);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver);
        runner.SetBreakpoints(["wf-leaf:l_step2"]);

        var pLeaf2 = WaitForPauseAsync(runner, "l_step2", 2);
        var runTask = runner.StartAsync(root);
        await pLeaf2.WaitAsync(TimeSpan.FromSeconds(5));

        // Evaluate against active leaf frame (both with explicit workflow and workflow=null).
        var evalLeaf = await runner.EvaluateExpressionAsync("vars.leafOut + vars.x", isTemplate: false, workflow: leaf);
        Assert.True(evalLeaf.Ok);
        // x=5, leafOut after l_step1 = 15 -> 15 + 5 = 20
        Assert.Equal(20L, evalLeaf.Value!.Value.AsInt());

        var evalActive = await runner.EvaluateExpressionAsync("vars.leafOut", isTemplate: false, workflow: null);
        Assert.True(evalActive.Ok);
        Assert.Equal(15L, evalActive.Value!.Value.AsInt());

        // Evaluate against caller frame (wf-mid) still resolves mid's live variables (seed=4).
        var evalMid = await runner.EvaluateExpressionAsync("vars.seed * 10", isTemplate: false, workflow: mid);
        Assert.True(evalMid.Ok);
        Assert.Equal(40L, evalMid.Value!.Value.AsInt());

        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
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
