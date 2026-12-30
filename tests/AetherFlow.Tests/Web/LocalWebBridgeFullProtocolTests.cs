using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class LocalWebBridgeFullProtocolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-proto-{Guid.NewGuid():N}");

    private sealed class Harness : IDisposable
    {
        public FakeGameGateway Gateway { get; } = new();
        public BuiltInNodeRegistry Registry { get; } = new();
        public WorkflowRepository Repository { get; }
        public WorkflowRunner Runner { get; }
        public LocalWebBridge Bridge { get; }

        public Harness(string dir)
        {
            Repository = new WorkflowRepository(dir);
            Repository.EnsureStarterWorkflow();
            Runner = new WorkflowRunner(Registry, Gateway, workflowResolver: Repository);
            Bridge = new LocalWebBridge(Runner, Repository, Registry, Gateway, _ => null);
            Bridge.Start(0);
        }

        public void Dispose()
        {
            Bridge.Dispose();
            Runner.Dispose();
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);
        return ws;
    }

    private static async Task<JsonDocument> RpcAsync(ClientWebSocket ws, string id, string method, object? parameters = null)
    {
        var payload = WorkflowJson.Serialize(new { id, method, @params = parameters ?? new { } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == id)
                return doc;
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for RPC {method}");
    }

    private static async Task<string> ReceiveEventAsync(ClientWebSocket ws, string eventName)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evt) && evt.GetString() == eventName)
                return raw;
        }
        throw new TimeoutException($"Timed out waiting for event '{eventName}'");
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        var buf = new byte[32 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task WorkflowList_IncludesRichDashboardHealthAndCounts()
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        using var doc = await RpcAsync(ws, "1", "workflow.list");
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var arr = doc.RootElement.GetProperty("result");
        Assert.Equal(1, arr.GetArrayLength());

        var item = arr[0];
        Assert.Equal("starter-leve-turnin", item.GetProperty("id").GetString());
        Assert.Equal("valid", item.GetProperty("healthStatus").GetString());
        Assert.True(item.GetProperty("canSave").GetBoolean());
        Assert.True(item.GetProperty("canRun").GetBoolean());
        Assert.Equal(0, item.GetProperty("errorCount").GetInt32());
        Assert.Equal(0, item.GetProperty("warningCount").GetInt32());
        Assert.Equal(7, item.GetProperty("nodeCount").GetInt32());
        Assert.Equal(7, item.GetProperty("edgeCount").GetInt32());
        Assert.Equal(4, item.GetProperty("exposedVarCount").GetInt32());
    }

    [Fact]
    public async Task WorkflowDuplicateImportExportAndDelete_WorkEndToEndOverWebSocket()
    {
        using var h = new Harness(_tempDir);
        using var ws1 = await ConnectAsync(h.Bridge);
        using var ws2 = await ConnectAsync(h.Bridge);

        // Duplicate starter workflow
        string dupId;
        using (var dupDoc = await RpcAsync(ws1, "dup", "workflow.duplicate", new { id = "starter-leve-turnin" }))
        {
            Assert.True(dupDoc.RootElement.GetProperty("ok").GetBoolean());
            dupId = dupDoc.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            Assert.Equal("starter-leve-turnin-copy", dupId);
        }

        // ws2 receives workflow.changed push event
        var savedEvt = await ReceiveEventAsync(ws2, "workflow.changed");
        Assert.Contains(dupId, savedEvt, StringComparison.Ordinal);

        // Export JSON
        string exportedJson;
        using (var expDoc = await RpcAsync(ws1, "exp", "workflow.export", new { id = dupId }))
        {
            Assert.True(expDoc.RootElement.GetProperty("ok").GetBoolean());
            exportedJson = expDoc.RootElement.GetProperty("result").GetProperty("json").GetString()!;
            Assert.Contains("Next Iteration", exportedJson, StringComparison.Ordinal);
        }

        // Import JSON with overwrite=false deduplicates ID automatically
        string importedId;
        using (var impDoc = await RpcAsync(ws1, "imp", "workflow.import", new { json = exportedJson, overwrite = false }))
        {
            Assert.True(impDoc.RootElement.GetProperty("ok").GetBoolean());
            importedId = impDoc.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            Assert.NotEqual(dupId, importedId);
            Assert.StartsWith(dupId, importedId, StringComparison.Ordinal);
        }

        // Delete imported workflow
        using (var delDoc = await RpcAsync(ws1, "del", "workflow.delete", new { id = importedId }))
        {
            Assert.True(delDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(delDoc.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        }
    }

    [Fact]
    public async Task RunTestNodeAndLogsClear_WorkOverWebSocketRpc()
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        var wf = new WorkflowGraph
        {
            Id = "rpc-test-node",
            Name = "RPC Test Node",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Hello Bridge") }
                }
            ]
        };

        using (var testDoc = await RpcAsync(ws, "t1", "run.testNode", new { workflow = wf, nodeId = "n_log" }))
        {
            Assert.True(testDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = testDoc.RootElement.GetProperty("result");
            Assert.Equal("n_log", res.GetProperty("nodeId").GetString());
            Assert.Equal("completed", res.GetProperty("status").GetString());
        }

        using (var logsBefore = await RpcAsync(ws, "l1", "run.logs"))
        {
            Assert.True(logsBefore.RootElement.GetProperty("result").GetArrayLength() >= 1);
        }

        using (var clearDoc = await RpcAsync(ws, "l2", "logs.clear"))
        {
            Assert.True(clearDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(clearDoc.RootElement.GetProperty("result").GetProperty("cleared").GetBoolean());
        }

        using (var logsAfter = await RpcAsync(ws, "l3", "run.logs"))
        {
            Assert.Equal(0, logsAfter.RootElement.GetProperty("result").GetArrayLength());
        }
    }

    [Fact]
    public async Task ExternalRepositorySaveFromPluginUi_PushesWorkflowChangedToConnectedBrowser()
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        // Simulate in-game ImGui editor saving a new workflow directly into WorkflowRepository
        var created = WorkflowGraphEditor.CreateBlank("imgui-created", "Created In Game");
        h.Repository.Save(created);

        var evtJson = await ReceiveEventAsync(ws, "workflow.changed");
        using var doc = JsonDocument.Parse(evtJson);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("saved", payload.GetProperty("kind").GetString());
        Assert.Equal("imgui-created", payload.GetProperty("workflowId").GetString());
    }

    [Fact]
    public async Task CaptureOpenAddonsGameStatusAndBreakpoints_WorkOverWebSocket()
    {
        using var h = new Harness(_tempDir);
        h.Gateway.LatestSnapshot = h.Gateway.LatestSnapshot with
        {
            TerritoryType = 963,
            LeveAllowances = 77,
            VisibleAddons = new HashSet<string>(["SelectString", "GuildLeve"], StringComparer.OrdinalIgnoreCase)
        };
        h.Gateway.OpenAddon("SelectString");
        using var ws = await ConnectAsync(h.Bridge);

        using (var gsDoc = await RpcAsync(ws, "g1", "game.status"))
        {
            Assert.Equal(963u, gsDoc.RootElement.GetProperty("result").GetProperty("territoryType").GetUInt32());
            Assert.Equal(77, gsDoc.RootElement.GetProperty("result").GetProperty("leveAllowances").GetInt32());
        }

        using (var addonsDoc = await RpcAsync(ws, "g2", "capture.openAddons"))
        {
            Assert.True(addonsDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(addonsDoc.RootElement.GetProperty("result").GetArrayLength() >= 1);
        }

        using (var bpDoc = await RpcAsync(ws, "b1", "debug.setBreakpoints", new { nodeIds = new[] { "n_npc", "n_handover" } }))
        {
            Assert.True(bpDoc.RootElement.GetProperty("ok").GetBoolean());
            var bps = bpDoc.RootElement.GetProperty("result").GetProperty("breakpoints");
            Assert.Equal(2, bps.GetArrayLength());
        }
    }

    [Theory]
    [InlineData("unknown.method")]
    [InlineData("workflow.get")]
    [InlineData("workflow.delete")]
    [InlineData("workflow.duplicate")]
    [InlineData("workflow.import")]
    [InlineData("workflow.export")]
    [InlineData("run.testNode")]
    public async Task InvalidOrMissingParamRpcCalls_ReturnStructuredErrorWithoutDroppingSocket(string method)
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        using var errDoc = await RpcAsync(ws, "err1", method, new { });
        Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(errDoc.RootElement.GetProperty("error").GetString()));

        // Socket must remain healthy after an RPC error
        using var okDoc = await RpcAsync(ws, "ok1", "registry.getNodeSchemas");
        Assert.True(okDoc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task RunStart_WithStartPaused_PausesCleanlyOverWebSocketWithoutPollutingBreakpoints()
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        var wf = new WorkflowGraph
        {
            Id = "ws-step-wf",
            Name = "WS Step Workflow",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Stepped!") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };

        using (var startDoc = await RpcAsync(ws, "s1", "run.start", new { workflow = wf, startPaused = true }))
        {
            Assert.True(startDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(startDoc.RootElement.GetProperty("result").GetProperty("startPaused").GetBoolean());
        }

        await WaitForSnapshotAsync(h.Runner, static s => s.Status == RunStatus.Paused);

        Assert.Equal(RunStatus.Paused, h.Runner.LatestSnapshot.Status);
        Assert.Empty(h.Runner.LatestSnapshot.Breakpoints);

        var abortedTask = WaitForSnapshotAsync(h.Runner, static s => s.Status == RunStatus.Aborted);
        using (var stopDoc = await RpcAsync(ws, "s2", "run.stop"))
            Assert.True(stopDoc.RootElement.GetProperty("ok").GetBoolean());

        await abortedTask;
        await (h.Runner.ActiveRunTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Aborted, h.Runner.LatestSnapshot.Status);
        Assert.Empty(h.Runner.LatestSnapshot.Breakpoints);
    }

    [Fact]
    public async Task RunnerLogAdded_PushesRunLogEventWithStructuredPayloadOverWebSocket()
    {
        using var h = new Harness(_tempDir);
        using var ws = await ConnectAsync(h.Bridge);

        var wf = new WorkflowGraph
        {
            Id = "ws-run-log-wf",
            Name = "WS Run Log Workflow",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("WARN"),
                        ["message"] = WorkflowValue.FromString("WS push log check")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };

        await h.Runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonDocument? matched = null;
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveEventAsync(ws, "run.log");
            var doc = JsonDocument.Parse(raw);
            var payload = doc.RootElement.GetProperty("payload");
            if (payload.TryGetProperty("nodeId", out var nodeIdProp) &&
                nodeIdProp.GetString() == "n_log")
            {
                matched = doc;
                break;
            }
            doc.Dispose();
        }

        Assert.NotNull(matched);
        using (matched!)
        {
            Assert.Equal("run.log", matched.RootElement.GetProperty("event").GetString());
            var payload = matched.RootElement.GetProperty("payload");
            Assert.Equal("n_log", payload.GetProperty("nodeId").GetString());
            Assert.Equal("WARN", payload.GetProperty("level").GetString());
            Assert.Equal("WS push log check", payload.GetProperty("message").GetString());
            Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("runId").GetString()));
            Assert.True(payload.GetProperty("timestampUtc").TryGetDateTimeOffset(out _));
        }
    }

    private static async Task<RunSnapshot> WaitForSnapshotAsync(
        WorkflowRunner runner,
        Func<RunSnapshot, bool> predicate,
        TimeSpan? timeout = null)
    {
        var tcs = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(RunSnapshot snap)
        {
            if (predicate(snap))
                tcs.TrySetResult(snap);
        }

        runner.SnapshotChanged += Handler;
        try
        {
            var current = runner.LatestSnapshot;
            if (predicate(current))
                return current;

            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
        }
        finally
        {
            runner.SnapshotChanged -= Handler;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
