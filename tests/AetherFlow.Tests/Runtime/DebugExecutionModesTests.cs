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

public sealed class DebugExecutionModesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-debug-modes-{Guid.NewGuid():N}");

    [Fact]
    public void WorkflowNode_DisabledFlag_OmitsFalseInJsonAndDeserializesLegacyV1Cleanly()
    {
        var enabledNode = new WorkflowNode { Id = "n1", Type = "core.log" };
        var disabledNode = new WorkflowNode { Id = "n2", Type = "core.log", Disabled = true };

        var enabledJson = WorkflowJson.Serialize(enabledNode);
        var disabledJson = WorkflowJson.Serialize(disabledNode);

        Assert.DoesNotContain("\"disabled\"", enabledJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"disabled\": true", disabledJson, StringComparison.OrdinalIgnoreCase);

        var legacyJson = """{"id":"n_legacy","type":"core.log","label":"Legacy","position":{"x":10,"y":20},"config":{}}""";
        var parsedLegacy = WorkflowJson.Deserialize<WorkflowNode>(legacyJson);
        Assert.NotNull(parsedLegacy);
        Assert.False(parsedLegacy!.Disabled);

        var parsedDisabled = WorkflowJson.Deserialize<WorkflowNode>(disabledJson);
        Assert.NotNull(parsedDisabled);
        Assert.True(parsedDisabled!.Disabled);
    }

    [Fact]
    public void WorkflowValidator_RejectsDisabledStartAndWarnsOnDisabledBranchNode()
    {
        var registry = new BuiltInNodeRegistry();

        var disabledStart = new WorkflowGraph
        {
            Id = "wf-disabled-start",
            Name = "Disabled Start",
            Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start", Disabled = true }]
        };

        var startIssues = WorkflowValidator.ValidateForSave(disabledStart, registry);
        Assert.Contains(startIssues, static i => i.Severity == ValidationSeverity.Error && i.Code == "START_NODE_DISABLED");

        // Disabled core.if with 2 normal outgoing edges (exec.true + exec.false) -> DISABLED_BRANCH_NODE warning
        var disabledBranch = new WorkflowGraph
        {
            Id = "wf-disabled-branch",
            Name = "Disabled Branch",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Disabled = true,
                    Config = new Dictionary<string, WorkflowValue> { ["condition"] = WorkflowValue.FromString("true") }
                },
                new WorkflowNode { Id = "n_t", Type = "core.log", Config = new Dictionary<string, WorkflowValue> { ["message"] = WorkflowValue.FromString("T") } },
                new WorkflowNode { Id = "n_f", Type = "core.log", Config = new Dictionary<string, WorkflowValue> { ["message"] = WorkflowValue.FromString("F") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_if", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_if", FromPort = "exec.true", ToNode = "n_t", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_if", FromPort = "exec.false", ToNode = "n_f", ToPort = "exec.in" }
            ]
        };

        var branchIssues = WorkflowValidator.ValidateForSave(disabledBranch, registry);
        Assert.Contains(branchIssues, static i => i.Severity == ValidationSeverity.Warning && i.Code == "DISABLED_BRANCH_NODE" && i.NodeId == "n_if");
        Assert.DoesNotContain(branchIssues, static i => i.Severity == ValidationSeverity.Error);

        // Disabled node with 1 normal outgoing edge + 1 exec.error edge should NOT emit DISABLED_BRANCH_NODE
        var disabledSingleWithErr = new WorkflowGraph
        {
            Id = "wf-disabled-single",
            Name = "Disabled Single",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Disabled = true,
                    Config = new Dictionary<string, WorkflowValue> { ["dataId"] = WorkflowValue.FromInt(100) }
                },
                new WorkflowNode { Id = "n_ok", Type = "core.log", Config = new Dictionary<string, WorkflowValue> { ["message"] = WorkflowValue.FromString("ok") } },
                new WorkflowNode { Id = "n_err", Type = "core.log", Config = new Dictionary<string, WorkflowValue> { ["message"] = WorkflowValue.FromString("err") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_ok", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_interact", FromPort = "exec.error", ToNode = "n_err", ToPort = "exec.in" }
            ]
        };

        var singleIssues = WorkflowValidator.ValidateForSave(disabledSingleWithErr, registry);
        Assert.DoesNotContain(singleIssues, static i => i.Code == "DISABLED_BRANCH_NODE");
    }

    [Fact]
    public void WorkflowGraphEditor_SetNodeDisabled_ProtectsCoreStart()
    {
        var graph = new WorkflowGraph
        {
            Id = "wf-editor-mute",
            Name = "Editor Mute",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode { Id = "n_log", Type = "core.log" }
            ]
        };

        var attemptStart = WorkflowGraphEditor.SetNodeDisabled(graph, "n_start", true);
        Assert.False(attemptStart.Nodes[0].Disabled);

        var muted = WorkflowGraphEditor.SetNodeDisabled(graph, "n_log", true);
        Assert.True(muted.Nodes[1].Disabled);

        var unmuted = WorkflowGraphEditor.SetNodeDisabled(muted, "n_log", false);
        Assert.False(unmuted.Nodes[1].Disabled);
    }

    [Fact]
    public async Task WorkflowRunner_MutedNode_SkipsHandlerAndCompletion_RecordsSkippedPinAndContinues()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        RunHistoryDetail? completedDetail = null;
        runner.RunCompleted += d => completedDetail = d;

        var graph = new WorkflowGraph
        {
            Id = "wf-muted-bypass",
            Name = "Muted Bypass",
            Variables = new Dictionary<string, WorkflowVariable>
            {
                ["reachedEnd"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Label = "Muted NPC",
                    Disabled = true,
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    // Impossible completion condition that would timeout if not bypassed!
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "false",
                        TimeoutMs = 200,
                        OnTimeout = "fault"
                    }
                },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Label = "Mark Reached",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["name"] = WorkflowValue.FromString("reachedEnd"),
                        ["expression"] = WorkflowValue.FromString("true")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_set", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(0, gw.InteractCalls);
        Assert.True(snap.Variables["reachedEnd"].AsBool());
        Assert.True(snap.NodePins.TryGetValue("n_interact", out var skippedPin));
        Assert.Equal("skipped", skippedPin!.Status);
        Assert.NotNull(completedDetail);
        Assert.Contains(completedDetail!.Trace, static t => t.NodeId == "n_interact" && t.Status == "skipped");
        Assert.Contains(runner.RecentLogs, static l => l.NodeId == "n_interact" && l.Message.Contains("Skipped muted node"));
    }

    [Fact]
    public async Task WorkflowRunner_MutedWhileBody_StillEnforcesMaxIterationsSafety()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        var graph = new WorkflowGraph
        {
            Id = "wf-muted-while",
            Name = "Muted While Body",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_while",
                    Type = "core.while",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromInt(4)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_muted_body",
                    Type = "game.interactNpc",
                    Disabled = true,
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_muted_body", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_muted_body", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(graph).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(0, gw.InteractCalls);
        Assert.Equal(4, runner.LatestSnapshot.NodePins["n_while"].Outputs["iterations"].AsInt());
    }

    [Fact]
    public async Task DryRunGameGateway_PassesThroughReadsAndNeverDispatchesMutatingActuations()
    {
        var inner = new FakeGameGateway();
        inner.SetItemCount(36116, true, 9);
        inner.OpenAddon("SelectString");

        var logs = new List<(string Level, string? NodeId, string Message)>();
        var dry = new DryRunGameGateway(inner, (lvl, nid, msg) => logs.Add((lvl, nid, msg)), () => "n_test");

        // Read-only calls pass through to inner gateway
        Assert.Same(inner.LatestSnapshot, dry.LatestSnapshot);
        Assert.Equal(9, await dry.GetItemCountAsync(36116, true, CancellationToken.None));
        Assert.NotNull(await dry.CaptureTargetNpcAsync(CancellationToken.None));
        Assert.Contains("SelectString", await dry.CaptureOpenAddonsAsync(CancellationToken.None));
        Assert.NotEmpty(await dry.SearchItemsAsync("Tsai", 5, CancellationToken.None));
        dry.SetWatchedItemIds([36116u], []);
        Assert.Equal(1, inner.SetWatchedItemsCalls);

        // All mutating calls simulate success without touching inner gateway
        Assert.True(await dry.TryInteractNpcAsync(1037282, 6f, CancellationToken.None));
        Assert.True(await dry.IsAddonReadyAsync("Request", CancellationToken.None));
        Assert.True(await dry.AdvanceTalkAsync(true, CancellationToken.None));
        var menu = await dry.SelectMenuAsync("SelectString", "Leve", 2, CancellationToken.None);
        Assert.True(menu.Success);
        Assert.Equal("<dry-run>", menu.MatchedText);
        Assert.Equal(2, menu.MatchedIndex);
        Assert.True(await dry.SelectYesNoAsync(true, "Confirm", false, CancellationToken.None));
        Assert.True(await dry.LeveActionAsync("accept", 1647, null, CancellationToken.None));
        Assert.True(await dry.JournalActionAsync("complete", CancellationToken.None));
        Assert.True(await dry.HandOverItemAsync(36116, true, 3, CancellationToken.None));
        Assert.Equal(1, await dry.CloseAddonsAsync(["GuildLeve", "SelectString"], CancellationToken.None));

        Assert.Equal(0, inner.InteractCalls);
        Assert.Equal(0, inner.AddonReadyPolls);
        Assert.Equal(0, inner.TalkAdvanceCalls);
        Assert.Equal(0, inner.SelectMenuCalls);
        Assert.Equal(0, inner.SelectYesNoCalls);
        Assert.Equal(0, inner.LeveActionCalls);
        Assert.Equal(0, inner.JournalActionCalls);
        Assert.Equal(0, inner.HandOverCalls);
        Assert.Equal(0, inner.CloseAddonsCalls);

        Assert.Equal(9, logs.Count);
        Assert.All(logs, static l =>
        {
            Assert.Equal("INFO", l.Level);
            Assert.Equal("n_test", l.NodeId);
            Assert.StartsWith("[DRY-RUN] Simulated ", l.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task WorkflowRunner_DryRun_ExecutesRealExpressionsBranchesLoopsAndSubWorkflowsWithZeroActuation()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                LeveAllowances = 10,
                Gil = 50_000
            }
        };
        gw.SetItemCount(36116, true, 6);

        var child = new WorkflowGraph
        {
            Id = "wf-dry-child",
            Name = "Dry Child",
            Nodes =
            [
                new WorkflowNode { Id = "c_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c_handover",
                    Type = "game.handOverItem",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["itemId"] = WorkflowValue.FromInt(36116),
                        ["hqOnly"] = WorkflowValue.FromBool(true),
                        ["quantity"] = WorkflowValue.FromInt(3),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "levesDecreased",
                        TimeoutMs = 500
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_handover", ToPort = "exec.in" }
            ]
        };

        var root = new WorkflowGraph
        {
            Id = "wf-dry-root",
            Name = "Dry Root",
            Variables = new Dictionary<string, WorkflowVariable>
            {
                ["branchTaken"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["condition"] = WorkflowValue.FromString("leves.allowances >= 5 && inventory.count(36116, true) >= 6")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["expectedAddon"] = WorkflowValue.FromString("SelectString"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "addonOpened",
                        PresetTarget = "SelectString",
                        TimeoutMs = 300
                    }
                },
                new WorkflowNode
                {
                    Id = "n_sub",
                    Type = "core.subWorkflow",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-dry-child")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["name"] = WorkflowValue.FromString("branchTaken"),
                        ["expression"] = WorkflowValue.FromString("\"true-branch\"")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_if", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_if", FromPort = "exec.true", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_sub", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "n_sub", FromPort = "exec.out", ToNode = "n_set", ToPort = "exec.in" }
            ]
        };

        var resolver = new StubWorkflowResolver(root, child);
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: resolver);

        await runner.StartAsync(root, new RunStartOptions(DryRun: true)).WaitAsync(TimeSpan.FromSeconds(5));

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.True(snap.IsDryRun);
        Assert.Equal("true-branch", snap.Variables["branchTaken"].AsString());

        // Zero live actuations touched FakeGameGateway (including inside sub-workflow!)
        Assert.Equal(0, gw.InteractCalls);
        Assert.Equal(0, gw.HandOverCalls);
        Assert.Equal(0, gw.AddonReadyPolls);

        // Persisted/in-memory run history tagged with TriggerSource == "dry-run"
        var summary = Assert.Single(runner.RecentRuns);
        Assert.Equal("dry-run", summary.TriggerSource);
        Assert.Contains(runner.RecentLogs, static l => l.Message.Contains("[DRY-RUN] Simulated Wait for Completion pass"));
    }

    [Fact]
    public async Task WorkflowRunner_RunFromHere_StartsMidGraphWithSeededOutputsAndTagsTriggerSource()
    {
        var gw = new FakeGameGateway();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        var graph = new WorkflowGraph
        {
            Id = "wf-run-from-here",
            Name = "Run From Here",
            Variables = new Dictionary<string, WorkflowVariable>
            {
                ["capturedText"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_step1",
                    Type = "game.interactNpc",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_step2",
                    Type = "core.setVariable",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["name"] = WorkflowValue.FromString("capturedText"),
                        ["expression"] = WorkflowValue.FromString("nodes.n_step1.matchedText + \"-ok\"")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_step1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_step1", FromPort = "exec.out", ToNode = "n_step2", ToPort = "exec.in" }
            ]
        };

        var seeded = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
        {
            ["n_step1"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["matchedText"] = WorkflowValue.FromString("Tradecraft Leves")
            }
        };

        await runner.StartAsync(
            graph,
            new RunStartOptions(StartFromNodeId: "n_step2", SeededNodeOutputs: seeded))
            .WaitAsync(TimeSpan.FromSeconds(5));

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.False(snap.IsDryRun);
        Assert.Equal(0, gw.InteractCalls); // n_step1 was bypassed because we started at n_step2
        Assert.Equal("Tradecraft Leves-ok", snap.Variables["capturedText"].AsString());

        var summary = Assert.Single(runner.RecentRuns);
        Assert.Equal("manual:from-node", summary.TriggerSource);

        // Missing StartFromNodeId throws clearly
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.StartAsync(graph, new RunStartOptions(StartFromNodeId: "n_does_not_exist")));
    }

    [Fact]
    public async Task LocalWebBridge_RunStartRpc_SupportsDryRunStartFromNodeIdAndSeededOutputs()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);

        var wf = new WorkflowGraph
        {
            Id = "wf-rpc-debug",
            Name = "RPC Debug Modes",
            Variables = new Dictionary<string, WorkflowVariable>
            {
                ["outVal"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_interact",
                    Type = "game.interactNpc",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["name"] = WorkflowValue.FromString("outVal"),
                        ["expression"] = WorkflowValue.FromString("nodes.n_prev.label")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_interact", FromPort = "exec.out", ToNode = "n_set", ToPort = "exec.in" }
            ]
        };

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        var payload = WorkflowJson.Serialize(new
        {
            id = "run-dry-1",
            method = "run.start",
            @params = new
            {
                workflow = wf,
                dryRun = true,
                startFromNodeId = "n_interact",
                seededNodeOutputs = new Dictionary<string, object>
                {
                    ["n_prev"] = new Dictionary<string, object> { ["label"] = "seeded-ok" }
                }
            }
        });

        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonDocument? resp = null;
        while (!cts.IsCancellationRequested && resp is null)
        {
            var raw = await ReceiveTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == "run-dry-1")
                resp = doc;
            else
                doc.Dispose();
        }

        Assert.NotNull(resp);
        using (resp)
        {
            Assert.True(resp!.RootElement.GetProperty("ok").GetBoolean());
            var result = resp.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("dryRun").GetBoolean());
            Assert.Equal("n_interact", result.GetProperty("startFromNodeId").GetString());
        }

        if (runner.ActiveRunTask is { } runTask)
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.True(runner.LatestSnapshot.IsDryRun);
        Assert.Equal(0, gw.InteractCalls);
        Assert.Equal("seeded-ok", runner.LatestSnapshot.Variables["outVal"].AsString());
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, ct);
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class StubWorkflowResolver(params WorkflowGraph[] graphs) : IWorkflowResolver
    {
        public WorkflowGraph? Get(string id)
            => graphs.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.Ordinal));
    }
}
