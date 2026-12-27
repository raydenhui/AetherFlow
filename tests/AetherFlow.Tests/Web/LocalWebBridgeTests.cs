using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class LocalWebBridgeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-ws-{Guid.NewGuid():N}");

    [Fact]
    public async Task EnforcesTokenAndHostSecurityAndHandlesWebSocketRpc()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, path =>
            path == "index.html" ? (Encoding.UTF8.GetBytes("<h1>AetherFlow</h1>"), "text/html") : null);

        bridge.Start(preferredPort: 0);
        Assert.True(bridge.BoundPort > 0);

        // 1. Static HTTP asset works on valid loopback Host
        using var http = new HttpClient();
        var html = await http.GetStringAsync($"http://127.0.0.1:{bridge.BoundPort}/");
        Assert.Contains("AetherFlow", html);

        // 2. DNS-rebinding Host header is rejected with 403
        using (var tcp = new TcpClient("127.0.0.1", bridge.BoundPort))
        using (var stream = tcp.GetStream())
        {
            var evilReq = "GET / HTTP/1.1\r\nHost: evil.attacker.example\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(evilReq));
            var buf = new byte[512];
            var n = await stream.ReadAsync(buf);
            var resp = Encoding.ASCII.GetString(buf, 0, n);
            Assert.StartsWith("HTTP/1.1 403", resp);
        }

        // 3. WebSocket without valid token is rejected
        using (var badWs = new ClientWebSocket())
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                badWs.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token=wrong"), CancellationToken.None));
        }

        // 4. WebSocket with mismatched Origin is rejected
        using (var crossOriginWs = new ClientWebSocket())
        {
            crossOriginWs.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAnyAsync<Exception>(() =>
                crossOriginWs.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None));
        }

        // 5. Authorized WebSocket receives initial push events and answers JSON-RPC
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain initial 2 push events (run.state & game.status)
        var push1 = await ReceiveTextAsync(ws);
        var push2 = await ReceiveTextAsync(ws);
        Assert.Contains("run.state", push1);
        Assert.Contains("game.status", push2);

        // Send capture.targetNpc RPC
        var rpcPayload = Encoding.UTF8.GetBytes("""{"id":"req-1","method":"capture.targetNpc","params":{}}""");
        await ws.SendAsync(rpcPayload, WebSocketMessageType.Text, true, CancellationToken.None);

        using var doc = await ReceiveRpcReplyAsync(ws, "req-1");
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1037282, doc.RootElement.GetProperty("result").GetProperty("dataId").GetInt32());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task LocalWebBridge_PushesGameStatusAt2HzFromBackgroundTimerUsingTimeProvider()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, Gil = 100 } };
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, time: clock);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, time: clock);

        bridge.Start(preferredPort: 0);
        await clock.WaitForActiveTimersAsync(1);

        // Advance timer with zero connected clients: must perform zero pushes and stay healthy.
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 150 };
        clock.AdvanceMilliseconds(500);
        clock.AdvanceMilliseconds(500);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain initial connect pushes (run.state & initial game.status with Gil = 150).
        _ = await ReceiveTextAsync(ws);
        var initialGameStatus = await ReceiveTextAsync(ws);
        Assert.Contains("\"gil\": 150", initialGameStatus, StringComparison.Ordinal);

        // Advance 500 ms -> 1st background 2 Hz push with Gil = 250 (no manual BroadcastGameStatus call!).
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 250 };
        clock.AdvanceMilliseconds(500);
        using (var push1 = await ReceiveEventAsync(ws, "game.status"))
        {
            Assert.Equal(250, push1.RootElement.GetProperty("payload").GetProperty("gil").GetInt32());
        }

        // Advance another 500 ms -> 2nd background 2 Hz push with Gil = 500.
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 500 };
        clock.AdvanceMilliseconds(500);
        using (var push2 = await ReceiveEventAsync(ws, "game.status"))
        {
            Assert.Equal(500, push2.RootElement.GetProperty("payload").GetProperty("gil").GetInt32());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task LocalWebBridge_OnSettingsChanged_OffloadsJsonSerializationOffCallerThread()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new AetherFlow.Core.Abstractions.InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, time: clock);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, time: clock);

        bridge.Start(preferredPort: 0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);

        // Trigger a burst of 64 settings updates on a dedicated caller thread and verify immediate non-blocking return.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 64; i++)
        {
            settings.UpdateSettings(new AetherFlow.Core.Abstractions.PluginSettingsUpdate
            {
                WebServerPort = 38412 + (i % 100),
                Theme = i % 2 == 0 ? "light" : "dark"
            });
        }
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(500),
            $"Burst settings updates should enqueue without synchronous serialization stall; took {sw.ElapsedMilliseconds} ms.");

        // Confirm the background broadcast pump delivers the final settings.changed snapshot.
        using var finalEvt = await ReceiveEventMatchingAsync(
            ws,
            "settings.changed",
            payload => payload.GetProperty("webServerPort").GetInt32() == 38412 + 63 &&
                       payload.GetProperty("theme").GetString() == "dark");
        Assert.Equal("dark", finalEvt.RootElement.GetProperty("payload").GetProperty("theme").GetString());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task LocalWebBridge_RestartAfterStop_Resumes2HzGameStatusAndBroadcastPump()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, Gil = 11 } };
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new AetherFlow.Core.Abstractions.InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, time: clock);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, time: clock);

        // Start #1 -> Stop
        bridge.Start(preferredPort: 0);
        await clock.WaitForActiveTimersAsync(1);
        bridge.Stop();
        Assert.False(bridge.IsRunning);

        // Start #2 -> verify both the 2 Hz timer and the async broadcast pump resume cleanly.
        bridge.Start(preferredPort: 0);
        Assert.True(bridge.IsRunning);
        await clock.WaitForActiveTimersAsync(1);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);

        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 777 };
        clock.AdvanceMilliseconds(500);
        using (var gameEvt = await ReceiveEventAsync(ws, "game.status"))
        {
            Assert.Equal(777, gameEvt.RootElement.GetProperty("payload").GetProperty("gil").GetInt32());
        }

        settings.UpdateSettings(new AetherFlow.Core.Abstractions.PluginSettingsUpdate { Theme = "light" });
        using (var settingsEvt = await ReceiveEventAsync(ws, "settings.changed"))
        {
            Assert.Equal("light", settingsEvt.RootElement.GetProperty("payload").GetProperty("theme").GetString());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task ServesNodeCatalogModuleWithJavaScriptContentTypeAndStrictCsp()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        var catalogBytes = File.ReadAllBytes(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js"));
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, path =>
            path == "node-catalog.js" ? (catalogBytes, "application/javascript; charset=utf-8") : null);

        bridge.Start(preferredPort: 0);

        using var http = new HttpClient();
        using var resp = await http.GetAsync($"http://127.0.0.1:{bridge.BoundPort}/node-catalog.js");
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/javascript", resp.Content.Headers.ContentType?.MediaType);
        Assert.True(resp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
        Assert.Contains("default-src 'self'", string.Join(" ", cspValues), StringComparison.Ordinal);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("export function groupNodeCatalog", body, StringComparison.Ordinal);
        Assert.Contains("export function buildSampleNodeId", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServesPluginIconPngWithImagePngContentType()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);

        var iconBytes = File.ReadAllBytes(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "icon.png"));
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, path =>
            path == "icon.png" ? (iconBytes, "image/png") : null);

        bridge.Start(preferredPort: 0);

        using var http = new HttpClient();
        using var resp = await http.GetAsync($"http://127.0.0.1:{bridge.BoundPort}/icon.png");
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("image/png", resp.Content.Headers.ContentType?.MediaType);

        var payload = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(iconBytes.Length, payload.Length);
        Assert.True(payload.Length >= 8 && payload[0] == 0x89 && payload[1] == 0x50 && payload[2] == 0x4E && payload[3] == 0x47);
    }

    private static async Task<JsonDocument> ReceiveRpcReplyAsync(ClientWebSocket ws, string expectedId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == expectedId)
                return doc;
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for RPC reply '{expectedId}'.");
    }

    private static async Task<JsonDocument> ReceiveEventAsync(ClientWebSocket ws, string eventName)
        => await ReceiveEventMatchingAsync(ws, eventName, static _ => true);

    private static async Task<JsonDocument> ReceiveEventMatchingAsync(
        ClientWebSocket ws,
        string eventName,
        Func<JsonElement, bool> predicate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evt) &&
                evt.GetString() == eventName &&
                doc.RootElement.TryGetProperty("payload", out var payload) &&
                predicate(payload))
            {
                return doc;
            }
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for event '{eventName}'.");
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct = default)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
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
