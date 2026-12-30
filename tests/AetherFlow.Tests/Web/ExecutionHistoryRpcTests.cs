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

public sealed class ExecutionHistoryRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-hist-rpc-{Guid.NewGuid():N}");

    public ExecutionHistoryRpcTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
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

    [Fact]
    public async Task HistoryRpcs_ListGetExportDeleteClearAndRetentionSync_WorkOverLoopbackWebSocket()
    {
        var wfDir = Path.Combine(_tempDir, "workflows");
        var histDir = Path.Combine(_tempDir, "history");

        var repo = new WorkflowRepository(wfDir);
        var wf = new WorkflowGraph
        {
            Id = "wf-rpc-hist",
            Name = "RPC History Workflow",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "l", Type = "core.log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("hi from rpc test") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
        };
        repo.Save(wf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        var settings = new InMemoryPluginSettingsStore();
        using var history = new ExecutionHistoryStore(histDir, persistEnabled: true, maxRecords: 20);
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo, historyStore: history);
        // Mirror Plugin.OnSettingsChanged host runtime sync so settings.update propagates to runner & historyStore.
        settings.SettingsChanged += snap =>
        {
            runner.SetLogLevel(snap.LogLevel);
            runner.StuckWatchdogThreshold = snap.StuckWatchdogThreshold;
            runner.SetMaxLogsPerRunRecord(snap.MaxLogsPerRunRecord);
            history.ApplySettings(snap.PersistExecutionHistory, snap.MaxExecutionHistoryRecords);
        };
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, historyStore: history);
        bridge.Start(0);

        // Execute 12 runs so we can test pagination, detail, export, delete, retention pruning, and clear.
        for (var i = 0; i < 12; i++)
            await runner.StartAsync(wf);
        await history.FlushAsync();

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // 1. Backwards-compatible run.history returns RunSummary[]
        string firstRunId;
        using (var legacy = await SendRpcAsync(ws, "h1", "run.history"))
        {
            Assert.True(legacy.RootElement.GetProperty("ok").GetBoolean());
            var arr = legacy.RootElement.GetProperty("result");
            Assert.Equal(JsonValueKind.Array, arr.ValueKind);
            Assert.Equal(12, arr.GetArrayLength());
            firstRunId = arr[0].GetProperty("runId").GetString()!;
        }

        // 2. history.list supports filtering & pagination
        using (var listed = await SendRpcAsync(ws, "h2", "history.list", new { workflowId = "wf-rpc-hist", status = "completed", limit = 5, offset = 0 }))
        {
            Assert.True(listed.RootElement.GetProperty("ok").GetBoolean());
            var res = listed.RootElement.GetProperty("result");
            Assert.Equal(5, res.GetProperty("items").GetArrayLength());
            Assert.Equal(12, res.GetProperty("totalCount").GetInt32());
            Assert.Equal(20, res.GetProperty("maxRecords").GetInt32());
            Assert.True(res.GetProperty("persistEnabled").GetBoolean());
        }

        // 3. history.get returns full RunHistoryDetail and rejects path traversal
        using (var detail = await SendRpcAsync(ws, "h3", "history.get", new { runId = firstRunId }))
        {
            Assert.True(detail.RootElement.GetProperty("ok").GetBoolean());
            var res = detail.RootElement.GetProperty("result");
            Assert.Equal(firstRunId, res.GetProperty("summary").GetProperty("runId").GetString());
            Assert.Equal(2, res.GetProperty("trace").GetArrayLength());
            Assert.True(res.GetProperty("logs").GetArrayLength() >= 2);
        }

        using (var traversal = await SendRpcAsync(ws, "h4", "history.get", new { runId = "../index" }))
        {
            Assert.False(traversal.RootElement.GetProperty("ok").GetBoolean());
        }

        // 4. history.export returns serialized JSON string
        using (var exported = await SendRpcAsync(ws, "h5", "history.export", new { runId = firstRunId }))
        {
            Assert.True(exported.RootElement.GetProperty("ok").GetBoolean());
            var json = exported.RootElement.GetProperty("result").GetProperty("json").GetString();
            Assert.NotNull(json);
            Assert.Contains(firstRunId, json!, StringComparison.Ordinal);
        }

        // 5. Lowering maxExecutionHistoryRecords via settings.update immediately prunes stored records to 10
        using (var updatedSettings = await SendRpcAsync(ws, "h6", "settings.update", new { settings = new { maxExecutionHistoryRecords = 10 } }))
        {
            Assert.True(updatedSettings.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(10, updatedSettings.RootElement.GetProperty("result").GetProperty("maxExecutionHistoryRecords").GetInt32());
        }
        await history.FlushAsync();
        Assert.Equal(10, history.GetSummaries().Count);

        // 6. history.delete removes a single record
        using (var del = await SendRpcAsync(ws, "h7", "history.delete", new { runId = firstRunId }))
        {
            Assert.True(del.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(del.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());
        }
        Assert.Equal(9, history.GetSummaries().Count);

        // 7. history.clear clears remaining records
        using (var cleared = await SendRpcAsync(ws, "h8", "history.clear", new { workflowId = "wf-rpc-hist" }))
        {
            Assert.True(cleared.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(9, cleared.RootElement.GetProperty("result").GetProperty("deletedCount").GetInt32());
        }
        Assert.Empty(history.GetSummaries());
    }

    [Fact]
    public async Task HistoryStoreMutations_PushHistoryChangedEventsOverWebSocket()
    {
        var wfDir = Path.Combine(_tempDir, "workflows-push");
        var histDir = Path.Combine(_tempDir, "history-push");

        var repo = new WorkflowRepository(wfDir);
        var wf = new WorkflowGraph
        {
            Id = "wf-hist-push",
            Name = "History Push Workflow",
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = []
        };
        repo.Save(wf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        var settings = new InMemoryPluginSettingsStore();
        using var history = new ExecutionHistoryStore(histDir, persistEnabled: true, maxRecords: 20);
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo, historyStore: history);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, historyStore: history);
        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain the 2 initial connect frames (run.state + game.status) so client is registered in _clients.
        using (await ReceiveJsonAsync(ws)) { }
        using (await ReceiveJsonAsync(ws)) { }

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        await history.FlushAsync();
        var expectedRunId = Assert.Single(history.GetSummaries()).RunId;

        using (var addedEvt = await ReceiveEventAsync(ws, "history.changed", static p => p.GetProperty("kind").GetString() == "added"))
        {
            Assert.Equal("history.changed", addedEvt.RootElement.GetProperty("event").GetString());
            var payload = addedEvt.RootElement.GetProperty("payload");
            Assert.Equal("added", payload.GetProperty("kind").GetString());
            Assert.Equal(expectedRunId, payload.GetProperty("runId").GetString());
            Assert.Equal(1, payload.GetProperty("totalCount").GetInt32());
        }

        Assert.True(await history.DeleteAsync(expectedRunId));

        using (var deletedEvt = await ReceiveEventAsync(ws, "history.changed", static p => p.GetProperty("kind").GetString() == "deleted"))
        {
            Assert.Equal("history.changed", deletedEvt.RootElement.GetProperty("event").GetString());
            var payload = deletedEvt.RootElement.GetProperty("payload");
            Assert.Equal("deleted", payload.GetProperty("kind").GetString());
            Assert.Equal(expectedRunId, payload.GetProperty("runId").GetString());
            Assert.Equal(0, payload.GetProperty("totalCount").GetInt32());
        }
    }

    private static async Task<JsonDocument> ReceiveEventAsync(
        ClientWebSocket ws,
        string eventName,
        Func<JsonElement, bool> payloadPredicate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var doc = await ReceiveJsonAsync(ws, cts.Token);
            if (doc.RootElement.TryGetProperty("event", out var evtProp) &&
                evtProp.GetString() == eventName &&
                doc.RootElement.TryGetProperty("payload", out var payload) &&
                payloadPredicate(payload))
            {
                return doc;
            }
            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for event '{eventName}'.");
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct = default)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, timeoutCts.Token);
            ms.Write(buf, 0, r.Count);
        } while (!r.EndOfMessage);

        return JsonDocument.Parse(ms.ToArray());
    }
}
