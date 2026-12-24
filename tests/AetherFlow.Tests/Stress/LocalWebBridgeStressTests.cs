using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class LocalWebBridgeStressTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-m2-stress-{Guid.NewGuid():N}");

    [Fact]
    public async Task MultiClientBroadcastWithMidSendDisconnects_NeverThrowsOrLeaks()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        var wf = new WorkflowGraph
        {
            Id = "burst-wf",
            Name = "Burst WF",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "f", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(30), ["step"] = WorkflowValue.FromInt(1) } },
                new WorkflowNode { Id = "l", Type = "core.log", Config = new() { ["message"] = WorkflowValue.FromString("tick {{ vars.i }}") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "l", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "l", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        using var stopCts = new CancellationTokenSource();

        // 8 concurrent WS clients connecting, reading a few frames, and abruptly aborting/reconnecting
        var clientTasks = Enumerable.Range(0, 8).Select(clientIdx => Task.Run(async () =>
        {
            var buf = new byte[8192];
            for (var round = 0; round < 3 && !stopCts.IsCancellationRequested; round++)
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
                try
                {
                    await ws.ConnectAsync(
                        new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
                        stopCts.Token);

                    // Read a few pushed frames then either close cleanly or abruptly abort mid-broadcast
                    for (var f = 0; f < 4; f++)
                    {
                        using var readCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                        var r = await ws.ReceiveAsync(buf, readCts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                    }

                    if ((clientIdx + round) % 2 == 0)
                        ws.Abort();
                    else
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                catch
                {
                    // Abrupt aborts / timeouts are intentional stress behavior.
                }
            }
        })).ToArray();

        // Simultaneously hammer SnapshotChanged + LogAdded + BroadcastGameStatus
        var broadcaster = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
                for (var j = 0; j < 20; j++)
                    bridge.BroadcastGameStatus(gw.LatestSnapshot with { Gil = 1000 + j });
            }
        });

        await Task.WhenAll([broadcaster, .. clientTasks]).WaitAsync(TimeSpan.FromSeconds(10));

        // Verify bridge remains healthy and serves a fresh client cleanly
        using var verifyWs = new ClientWebSocket();
        verifyWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await verifyWs.ConnectAsync(
            new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await verifyWs.SendAsync(
            Encoding.UTF8.GetBytes("""{"id":"check","method":"game.status","params":{}}"""),
            WebSocketMessageType.Text,
            true,
            CancellationToken.None);

        var matched = false;
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!verifyCts.IsCancellationRequested)
        {
            var txt = await ReceiveTextAsync(verifyWs, verifyCts.Token);
            if (string.IsNullOrEmpty(txt)) break;
            using var doc = JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == "check")
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                matched = true;
                break;
            }
        }
        Assert.True(matched);
        await verifyWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task StopDuringActiveConnectionsAndBroadcasts_ShutsDownCleanlyWithoutHanging()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        var clients = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
                await ws.ConnectAsync(
                    new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
                    CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                clients.Add(ws);
            }

            // Fire rapid broadcasts concurrently while stopping the bridge
            var broadcastTask = Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                    bridge.BroadcastGameStatus(gw.LatestSnapshot with { Gil = i });
            });

            var stopTask = Task.Run(() => bridge.Stop());
            await Task.WhenAll(broadcastTask, stopTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(bridge.IsRunning);
        }
        finally
        {
            foreach (var ws in clients)
                ws.Dispose();
        }
    }

    [Fact]
    public async Task OutboundChannelDropOldest_SlowClientDoesNotBlockFastClient()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        // Slow client connects and NEVER reads from the socket
        using var slowWs = new ClientWebSocket();
        slowWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await slowWs.ConnectAsync(
            new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Fast client connects and sends an RPC after 300 broadcasts (> 128 channel capacity)
        using var fastWs = new ClientWebSocket();
        fastWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await fastWs.ConnectAsync(
            new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 0; i < 300; i++)
            bridge.BroadcastGameStatus(gw.LatestSnapshot with { Gil = i });

        await fastWs.SendAsync(
            Encoding.UTF8.GetBytes("""{"id":"fast-ping","method":"game.status","params":{}}"""),
            WebSocketMessageType.Text,
            true,
            CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var gotPong = false;
        while (!cts.IsCancellationRequested)
        {
            var msg = await ReceiveTextAsync(fastWs, cts.Token);
            if (string.IsNullOrEmpty(msg)) break;
            using var doc = JsonDocument.Parse(msg);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == "fast-ping")
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                gotPong = true;
                break;
            }
        }

        Assert.True(gotPong);
    }

    [Fact]
    public async Task ConcurrentHttpAndWebSocketTraffic_NeverDeadlocksOrDropsValidRequests()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, path =>
            path == "index.html" ? (Encoding.UTF8.GetBytes("<h1>ok</h1>"), "text/html") : null);
        bridge.Start(preferredPort: 0);

        using var http = new HttpClient();
        var httpTasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var i = 0; i < 5; i++)
            {
                var body = await http.GetStringAsync($"http://127.0.0.1:{bridge.BoundPort}/");
                Assert.Contains("ok", body);
            }
        });

        var wsTasks = Enumerable.Range(0, 8).Select(async idx =>
        {
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
            await ws.ConnectAsync(
                new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
                CancellationToken.None);

            await ws.SendAsync(
                Encoding.UTF8.GetBytes($"{{\"id\":\"p-{idx}\",\"method\":\"workflow.list\",\"params\":{{}}}}"),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None);

            var found = false;
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var attempt = 0; attempt < 10 && !found; attempt++)
            {
                var txt = await ReceiveTextAsync(ws, readCts.Token);
                if (string.IsNullOrEmpty(txt)) break;
                using var doc = JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == $"p-{idx}")
                {
                    Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                    found = true;
                }
            }
            Assert.True(found);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
        });

        await Task.WhenAll(httpTasks.Concat(wsTasks)).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close)
                return string.Empty;
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
