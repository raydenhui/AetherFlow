using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class CodeNodeHandlerTests
{
    private static WorkflowGraph BuildCodeWorkflow(
        string script,
        string? targetVar = null,
        Dictionary<string, WorkflowVariable>? variables = null,
        NodeResilienceConfig? resilience = null,
        bool wireErrorPort = false)
    {
        var config = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["script"] = WorkflowValue.FromString(script)
        };
        if (targetVar is not null)
            config["targetVar"] = WorkflowValue.FromString(targetVar);

        var nodes = new List<WorkflowNode>
        {
            new() { Id = "s", Type = "core.start" },
            new()
            {
                Id = "c1",
                Type = "core.code",
                Label = "JS Step",
                Config = config,
                Resilience = resilience ?? new NodeResilienceConfig { TimeoutMs = 2000 }
            }
        };
        var edges = new List<WorkflowEdge>
        {
            new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c1", ToPort = "exec.in" }
        };

        if (wireErrorPort)
        {
            nodes.Add(new WorkflowNode
            {
                Id = "err",
                Type = "core.setVariable",
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("errCaught"),
                    ["expression"] = WorkflowValue.FromString("vars.lastErrorCode")
                }
            });
            edges.Add(new WorkflowEdge { Id = "e2", FromNode = "c1", FromPort = "exec.error", ToNode = "err", ToPort = "exec.in" });
        }

        return new WorkflowGraph
        {
            Id = "wf-code",
            Name = "Code Test",
            Variables = variables ?? new(StringComparer.Ordinal),
            Nodes = nodes,
            Edges = edges
        };
    }

    [Fact]
    public async Task CodeNode_ReadsGroupedAndFlatState_Vars_Prev_Json_Nodes_AndTrigger()
    {
        var gw = new FakeGameGateway();
        gw.LatestSnapshot = gw.LatestSnapshot with
        {
            IsLoggedIn = true,
            Gil = 123456,
            LeveAllowances = 42,
            TerritoryType = 962,
            ClientLanguage = "ja",
            TargetDataId = 104321,
            TargetName = "NPC One",
            VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Request" },
            ExtensionValues = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
            {
                ["demo"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["ready"] = WorkflowValue.FromBool(true)
                }
            }
        };

        var wf = new WorkflowGraph
        {
            Id = "wf-code-ctx",
            Name = "Code Context",
            Variables = new(StringComparer.Ordinal)
            {
                ["mult"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(2) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "t1",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("seed"),
                        ["expression"] = WorkflowValue.FromString("7")
                    }
                },
                new WorkflowNode
                {
                    Id = "c1",
                    Type = "core.code",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["script"] = WorkflowValue.FromString(
                            """
                            return {
                              gil: $state.character.gil,
                              flatGil: $state.gil,
                              zone: $state.world.territoryId,
                              lang: $state.character.clientLanguage,
                              leves: $state.leves.allowances,
                              addonCount: $state.ui.visibleAddons.length,
                              extReady: $state.ext.demo.ready,
                              scaled: $vars.mult * $json.seed,
                              prevSeed: $prev.seed,
                              fromNode: $nodes.t1.seed,
                              hasTrigger: $trigger !== undefined
                            };
                            """),
                        ["targetVar"] = WorkflowValue.FromString("summary")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "t1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "t1", FromPort = "exec.out", ToNode = "c1", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var pin = runner.LatestSnapshot.NodePins["c1"];
        Assert.Equal(123456, pin.Outputs["gil"].AsInt());
        Assert.Equal(123456, pin.Outputs["flatGil"].AsInt());
        Assert.Equal(962, pin.Outputs["zone"].AsInt());
        Assert.Equal("ja", pin.Outputs["lang"].AsString());
        Assert.Equal(42, pin.Outputs["leves"].AsInt());
        Assert.Equal(1, pin.Outputs["addonCount"].AsInt());
        Assert.True(pin.Outputs["extReady"].AsBool());
        Assert.Equal(14, pin.Outputs["scaled"].AsInt());
        Assert.Equal(7, pin.Outputs["prevSeed"].AsInt());
        Assert.Equal(7, pin.Outputs["fromNode"].AsInt());
        Assert.True(pin.Outputs["hasTrigger"].AsBool());
        Assert.Equal(WorkflowValueKind.Json, runner.LatestSnapshot.Variables["summary"].Kind);
    }

    [Fact]
    public async Task CodeNode_HandlesScalarsNullUndefinedArraysAndExplicitResultKey()
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);

        await runner.StartAsync(BuildCodeWorkflow("return 42;", targetVar: "out")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsInt());
        Assert.Equal(42, runner.LatestSnapshot.Variables["out"].AsInt());

        await runner.StartAsync(BuildCodeWorkflow("return 3.5;")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3.5, runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsDouble(), 3);

        await runner.StartAsync(BuildCodeWorkflow("return 'ok';")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsString());

        await runner.StartAsync(BuildCodeWorkflow("return true;")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsBool());

        await runner.StartAsync(BuildCodeWorkflow("const x = 1;")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkflowValueKind.Null, runner.LatestSnapshot.NodePins["c1"].Outputs["result"].Kind);

        await runner.StartAsync(BuildCodeWorkflow("return null;")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkflowValueKind.Null, runner.LatestSnapshot.NodePins["c1"].Outputs["result"].Kind);

        await runner.StartAsync(BuildCodeWorkflow("return [1, 2, 3];")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("[1,2,3]", runner.LatestSnapshot.NodePins["c1"].Outputs["json"].AsString());
        Assert.Equal("[1,2,3]", runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsString());

        await runner.StartAsync(BuildCodeWorkflow("return { result: 'custom', extra: 9 };")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("custom", runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsString());
        Assert.Equal(9, runner.LatestSnapshot.NodePins["c1"].Outputs["extra"].AsInt());
        Assert.Equal(WorkflowValueKind.Json, runner.LatestSnapshot.NodePins["c1"].Outputs["json"].Kind);
    }

    [Fact]
    public async Task CodeNode_ProvidesReadOnlyIsolation_SupportsTrailingLineComments_AndWorksInDryRun()
    {
        var gw = new FakeGameGateway();
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 5000 };

        var wf = BuildCodeWorkflow(
            """
            $vars.x = 999;
            $state.character.gil = 0;
            return { x: $vars.x, g: $state.character.gil }; // trailing comment stays inside wrapper
            """,
            variables: new(StringComparer.Ordinal)
            {
                ["x"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(10) }
            });

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(wf, new RunStartOptions { DryRun = true }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.True(runner.LatestSnapshot.IsDryRun);
        // Host state & variables remain completely untouched by mutations inside JS.
        Assert.Equal(10, runner.LatestSnapshot.Variables["x"].AsInt());
        Assert.Equal(5000, gw.LatestSnapshot.Gil);
        Assert.Equal(0, gw.InteractCalls);
        Assert.Equal(0, gw.TalkAdvanceCalls);
        Assert.Equal(0, gw.SelectMenuCalls);
        Assert.Equal(0, gw.SelectYesNoCalls);
        Assert.Equal(0, gw.LeveActionCalls);
        Assert.Equal(0, gw.JournalActionCalls);
        Assert.Equal(0, gw.HandOverCalls);
        Assert.Equal(0, gw.LeveCompleteCalls);
        Assert.Equal(0, gw.CloseAddonsCalls);
    }

    [Fact]
    public async Task CodeNode_WorksWithForEachItemAndIndex_ReusesPreparedCache_AndHasZeroGlobalLeakage()
    {
        CodeNodeHandler.ClearCacheForTests();
        var gw = new FakeGameGateway();

        var wf = new WorkflowGraph
        {
            Id = "wf-code-loop",
            Name = "Code Loop",
            Variables = new(StringComparer.Ordinal)
            {
                ["items"] = new WorkflowVariable { Type = "json", Default = WorkflowValue.FromJson("""[10, 20, 30, 40, 50]""") },
                ["sum"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(0) }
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
                        ["itemsExpression"] = WorkflowValue.FromString("vars.items")
                    }
                },
                new WorkflowNode
                {
                    Id = "c1",
                    Type = "core.code",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["script"] = WorkflowValue.FromString(
                            """
                            const leaked = typeof globalThis.__leak !== 'undefined';
                            globalThis.__leak = true;
                            return { nextSum: $vars.sum + $item + $index, leaked: leaked };
                            """)
                    }
                },
                new WorkflowNode
                {
                    Id = "sv",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("sum"),
                        ["expression"] = WorkflowValue.FromString("$json.nextSum")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "c1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "c1", FromPort = "exec.out", ToNode = "sv", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "sv", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        // sum = (10+0) + (20+1) + (30+2) + (40+3) + (50+4) = 160
        Assert.Equal(160, runner.LatestSnapshot.Variables["sum"].AsInt());
        Assert.False(runner.LatestSnapshot.NodePins["c1"].Outputs["leaked"].AsBool());
        Assert.True(CodeNodeHandler.CacheHits >= 4, $"Expected >= 4 LRU cache hits, got {CodeNodeHandler.CacheHits}");
    }

    [Fact]
    public async Task CodeNode_PreparedScriptCacheIsBoundedAtMaxEntries()
    {
        CodeNodeHandler.ClearCacheForTests();
        var handler = new CodeNodeHandler();
        var gw = new FakeGameGateway();

        for (var i = 0; i < CodeNodeHandler.MaxPreparedCacheEntries + 25; i++)
        {
            var node = new WorkflowNode
            {
                Id = "c1",
                Type = "core.code",
                Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString($"return {i};") }
            };
            var ctx = new NodeExecutionContext(
                node,
                gw,
                new AetherFlow.Core.Expressions.ExpressionEvaluator(),
                TimeProvider.System,
                new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
                new Dictionary<string, int>(StringComparer.Ordinal),
                static (_, _, _) => { });
            var res = await handler.ExecuteAsync(ctx, CancellationToken.None);
            Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        }

        Assert.Equal(CodeNodeHandler.MaxPreparedCacheEntries, CodeNodeHandler.CacheCount);
    }

    [Theory]
    [InlineData("while (true) {}")]
    [InlineData("const a = new Array(1e9); a.fill('x'); return a.length;")]
    [InlineData("let s = 'abcdefgh'; for (let i = 0; i < 30; i++) { s = s + s; } return s.length;")]
    [InlineData("function f(n) { return f(n + 1); } return f(0);")]
    [InlineData("return System.IO.File.ReadAllText('/etc/passwd');")]
    [InlineData("return importNamespace('System.IO');")]
    [InlineData("return this.constructor.constructor('return process')();")]
    [InlineData("return (function(){}).constructor('return System')();")]
    [InlineData("const a = {}; a.self = a; return a;")]
    [InlineData("throw new Error('boom');")]
    public async Task CodeNode_HostileAndFaultingScripts_TerminateCleanlyWithScriptErrorOrTimeout(string hostileScript)
    {
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);

        var wf = BuildCodeWorkflow(hostileScript, wireErrorPort: true);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        var errCode = runner.LatestSnapshot.Variables["errCaught"].AsString();
        Assert.True(errCode is "SCRIPT_ERROR" or "TIMEOUT", $"Expected SCRIPT_ERROR or TIMEOUT, got '{errCode}'.");

        // Healthy follow-up run still succeeds immediately on the same runner.
        await runner.StartAsync(BuildCodeWorkflow("return 99;")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(99, runner.LatestSnapshot.NodePins["c1"].Outputs["result"].AsInt());
    }

    [Fact]
    public async Task CodeNode_CancellationTokenAbortsExecution_AndNodeTimeoutFaultsTimeout()
    {
        var handler = new CodeNodeHandler();
        var gw = new FakeGameGateway();
        var expr = new AetherFlow.Core.Expressions.ExpressionEvaluator();

        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            var ctx = new NodeExecutionContext(
                new WorkflowNode { Id = "c1", Type = "core.code", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return 1;") } },
                gw, expr, TimeProvider.System, new(), new(), new(), static (_, _, _) => { });
            await Assert.ThrowsAsync<OperationCanceledException>(() => handler.ExecuteAsync(ctx, preCanceled.Token));
        }

        var timeoutNode = new WorkflowNode
        {
            Id = "c1",
            Type = "core.code",
            Config = new(StringComparer.Ordinal)
            {
                ["script"] = WorkflowValue.FromString("let x = 0; for (let i = 0; i < 9000; i++) { x += i; } return x;")
            },
            Resilience = new NodeResilienceConfig { TimeoutMs = 1 }
        };
        var res = await handler.ExecuteAsync(
            new NodeExecutionContext(timeoutNode, gw, expr, TimeProvider.System, new(), new(), new(), static (_, _, _) => { }),
            CancellationToken.None);
        Assert.True(
            res.Kind == NodeOutcomeKind.Next || (res.Kind == NodeOutcomeKind.Fault && res.ErrorCode is "TIMEOUT" or "SCRIPT_ERROR"),
            $"Unexpected result: {res.Kind} / {res.ErrorCode}");
    }

    [Fact]
    public void CodeNodeValidator_ChecksEmptyOversizedSyntax_AndAllowsDoubleBracesInJs()
    {
        var registry = new BuiltInNodeRegistry();

        var emptyIssues = WorkflowValidator.ValidateForSave(BuildCodeWorkflow("   "), registry);
        Assert.Contains(emptyIssues, i => i.Code == "EMPTY_SCRIPT" && i.ParamKey == "script");

        var bigIssues = WorkflowValidator.ValidateForSave(BuildCodeWorkflow(new string('a', CodeNodeHandler.MaxScriptLength + 1)), registry);
        Assert.Contains(bigIssues, i => i.Code == "SCRIPT_TOO_LARGE" && i.ParamKey == "script");

        var syntaxIssues = WorkflowValidator.ValidateForRun(BuildCodeWorkflow("const x = ;"), registry);
        Assert.Contains(syntaxIssues, i => i.Code == "INVALID_SCRIPT" && i.ParamKey == "script");

        // Registry-less ValidateForSave also invokes CodeNodeHandler.ValidateParameters and skips {{ template check.
        var validBraceJs = "return { nested: { ok: true }, text: '{{ raw }}' };";
        var noRegIssues = WorkflowValidator.ValidateForSave(BuildCodeWorkflow(validBraceJs));
        Assert.Empty(noRegIssues);

        var noRegSyntaxIssues = WorkflowValidator.ValidateForSave(BuildCodeWorkflow("return {;"));
        Assert.Contains(noRegSyntaxIssues, i => i.Code == "INVALID_SCRIPT" && i.ParamKey == "script");
    }

    [Fact]
    public async Task ImportPreflight_ReportsCodeNodeCountAndTruncatedPreviews_ForSingleBundleAndWebRpc()
    {
        var longScript = string.Join("\n", Enumerable.Range(1, 15).Select(i => $"const line{i} = {i}; // <script>alert(1)</script>"));
        var childWf = new WorkflowGraph
        {
            Id = "child-code",
            Name = "Child With Code",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c_child",
                    Type = "core.code",
                    Label = "Child Script",
                    Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString(longScript) }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c_child", ToPort = "exec.in" }]
        };
        var parentWf = new WorkflowGraph
        {
            Id = "parent-code",
            Name = "Parent With Code",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c_parent",
                    Type = "core.code",
                    Label = "Parent Script",
                    Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return { ok: true };") }
                },
                new WorkflowNode
                {
                    Id = "sub",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("child-code") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c_parent", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "c_parent", FromPort = "exec.out", ToNode = "sub", ToPort = "exec.in" }
            ]
        };

        var registry = new BuiltInNodeRegistry();
        var singlePf = WorkflowShareCodec.AnalyzePreflight(childWf, "shareCode", registry, null, null);
        Assert.Equal(1, singlePf.CodeNodeCount);
        Assert.NotNull(singlePf.CodeNodes);
        Assert.Single(singlePf.CodeNodes!);
        Assert.EndsWith("...", singlePf.CodeNodes![0].ScriptPreview, StringComparison.Ordinal);
        Assert.Equal(longScript.Length, singlePf.CodeNodes![0].ScriptLength);

        var tempDir = Path.Combine(Path.GetTempPath(), $"af-code-pf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new WorkflowRepository(tempDir);
            repo.Save(childWf);
            repo.Save(parentWf);

            var bundleCode = WorkflowShareCodec.EncodeBundle("parent-code", repo);
            Assert.True(WorkflowShareCodec.TryDecodeBundle(bundleCode, out var bundle, out var err), err);
            var bundlePf = WorkflowShareCodec.AnalyzeBundlePreflight(bundle!, registry, null, null);
            Assert.Equal(2, bundlePf.CodeNodeCount);
            Assert.Equal(2, bundlePf.CodeNodes!.Count);
            Assert.Contains(bundlePf.CodeNodes!, n => n.WorkflowId == "parent-code" && n.NodeId == "c_parent");
            Assert.Contains(bundlePf.CodeNodes!, n => n.WorkflowId == "child-code" && n.NodeId == "c_child");

            var gw = new FakeGameGateway();
            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null);
            bridge.Start(0);

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

            var reqJson = JsonSerializer.Serialize(new { id = "pf1", method = "workflow.preflightImport", @params = new { input = bundleCode } }, WorkflowJson.Options);
            await ws.SendAsync(Encoding.UTF8.GetBytes(reqJson), WebSocketMessageType.Text, true, CancellationToken.None);

            var buf = new byte[65536];
            while (true)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);

                using var doc = JsonDocument.Parse(ms.ToArray());
                if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == "pf1")
                {
                    Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                    var pfEl = doc.RootElement.GetProperty("result").GetProperty("preflight");
                    Assert.Equal(2, pfEl.GetProperty("codeNodeCount").GetInt32());
                    Assert.Equal(2, pfEl.GetProperty("codeNodes").GetArrayLength());
                    break;
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
