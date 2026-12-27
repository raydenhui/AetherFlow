using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class LocalWebBridgeFuzzPropertyTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-m2-fuzz-{Guid.NewGuid():N}");

    [Fact]
    public async Task FuzzedHttpRequestLinesAndHeaders_NeverCrashBridgeOrBypassHostGuard()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, path =>
            path == "index.html" ? (Encoding.UTF8.GetBytes("OK"), "text/html") : null);
        bridge.Start(preferredPort: 0);

        var rng = new Random(20260501);
        var methods = new[] { "GET", "POST", "PUT", "DELETE", "BAD\tMETHOD", "", "TRACE", "OPTIONS", "123" };
        var targets = new[] { "/", "/index.html", "/ws", "/ws?token=bad", "/%ZZ", "/../secret", "http://evil/", "", "/a?x=%2", "/a\0b" };
        var versions = new[] { "HTTP/1.1", "HTTP/1.0", "GARBAGE", "", "HTTP/2" };
        var hosts = new[]
        {
            $"Host: evil{rng.Next(99)}.example\r\n",
            "Host: 127.0.0.1:1\r\n",
            $"Host: 127.0.0.1:{bridge.BoundPort}\r\nHost: evil.example\r\n",
            "BadHeaderWithoutColon\r\n",
            "X-Evil: val\0null\r\n",
            ""
        };

        // 300 seeded malformed / hostile HTTP payloads must never return 200 or crash the bridge.
        for (var i = 0; i < 300; i++)
        {
            var req =
                $"{methods[rng.Next(methods.Length)]} {targets[rng.Next(targets.Length)]} {versions[rng.Next(versions.Length)]}\r\n" +
                $"{hosts[rng.Next(hosts.Length)]}" +
                $"X-Seed: {i}\r\n\r\n";

            var resp = await SendRawAsync(bridge.BoundPort, Encoding.Latin1.GetBytes(req));
            Assert.DoesNotContain("HTTP/1.1 200", resp, StringComparison.Ordinal);
            Assert.DoesNotContain("HTTP/1.1 101", resp, StringComparison.Ordinal);
        }

        // Verify bridge is still completely healthy after 300 hostile requests.
        var healthyReq = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var healthyResp = await SendRawAsync(bridge.BoundPort, Encoding.ASCII.GetBytes(healthyReq));
        Assert.StartsWith("HTTP/1.1 200 OK", healthyResp);
    }

    [Fact]
    public async Task FuzzedPercentEncodedTargetsAndQueryStrings_NeverCrashOrAuthorizeWebSocket()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        var rng = new Random(20260502);
        var chars = "abc01239%?&=/..\\_-~+!@$^*()";

        for (var i = 0; i < 200; i++)
        {
            var sb = new StringBuilder("/ws?");
            var len = rng.Next(1, 35);
            for (var c = 0; c < len; c++)
                sb.Append(chars[rng.Next(chars.Length)]);

            var req =
                $"GET {sb} HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{bridge.BoundPort}\r\n" +
                $"Origin: http://127.0.0.1:{bridge.BoundPort}\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

            var resp = await SendRawAsync(bridge.BoundPort, Encoding.ASCII.GetBytes(req));
            Assert.True(
                resp.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) ||
                resp.StartsWith("HTTP/1.1 401", StringComparison.Ordinal),
                $"Expected 400 or 401 for target '{sb}', got: '{resp[..Math.Min(resp.Length, 40)]}'");
        }
    }

    [Fact]
    public async Task FuzzedWebSocketJsonRpcPayloads_NeverCrashConnectionOrDropSession()
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain initial push events
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);

        var rng = new Random(20260503);
        var templates = new[]
        {
            "",
            "{",
            "null",
            "[]",
            "12345",
            """{"id":"f","method":""}""",
            """{"id":"f","method":"workflow.get","params":{}}""",
            """{"id":"f","method":"workflow.get","params":{"id":"../escape"}}""",
            """{"id":"f","method":"workflow.save","params":{"workflow":"bad"}}""",
            """{"id":"f","method":"workflow.rename","params":{"oldId":"../a","newId":"b"}}""",
            """{"id":"f","method":"workflow.validate","params":{"id":"missing"}}""",
            """{"id":"f","method":"run.start","params":{"id":"missing"}}""",
            """{"id":"f","method":"unknown.rpc","params":[1,2,3]}"""
        };

        for (var i = 0; i < 300; i++)
        {
            var payload = i % 3 == 0
                ? templates[rng.Next(templates.Length)]
                : $"{{\"id\":\"f-{i}\",\"method\":\"bad.{rng.Next(999)}\",\"params\":{(rng.Next(2) == 0 ? "null" : "\"str\"")}}}";

            await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);
            using var doc = await ReceiveRpcReplyAsync(ws);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Session must remain fully responsive after 300 fuzzed RPC frames.
        await ws.SendAsync(
            Encoding.UTF8.GetBytes("""{"id":"alive","method":"game.status","params":{}}"""),
            WebSocketMessageType.Text,
            true,
            CancellationToken.None);
        using var aliveDoc = await ReceiveRpcReplyAsync(ws);
        Assert.True(aliveDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("alive", aliveDoc.RootElement.GetProperty("id").GetString());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveRpcReplyAsync(ClientWebSocket ws)
    {
        while (true)
        {
            var raw = await ReceiveTextAsync(ws);
            var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("event", out _))
                return doc;
            doc.Dispose();
        }
    }

    [Theory]
    [InlineData("uppercase")]
    [InlineData("extra-char")]
    [InlineData("drop-last")]
    [InlineData("flip-first")]
    [InlineData("empty")]
    [InlineData("prefix-only")]
    public async Task FuzzedTokenMutations_NeverBypassFixedTimeTokenCheck(string mutation)
    {
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(preferredPort: 0);

        var t = bridge.SessionToken;
        var mutated = mutation switch
        {
            "uppercase" => t.ToUpperInvariant(),
            "extra-char" => t + "0",
            "drop-last" => t[..^1],
            "flip-first" => (t[0] == 'a' ? 'b' : 'a') + t[1..],
            "empty" => "",
            "prefix-only" => t[..8],
            _ => "bad"
        };

        var req =
            $"GET /ws?token={mutated} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{bridge.BoundPort}\r\n" +
            $"Origin: http://127.0.0.1:{bridge.BoundPort}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

        var resp = await SendRawAsync(bridge.BoundPort, Encoding.ASCII.GetBytes(req));
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", resp);
    }

    private static async Task<string> SendRawAsync(int port, byte[] payload)
    {
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        await stream.WriteAsync(payload);
        await stream.FlushAsync();

        var buf = new byte[2048];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var n = await stream.ReadAsync(buf, cts.Token);
            return n > 0 ? Encoding.ASCII.GetString(buf, 0, n) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        var buf = new byte[16 * 1024];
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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
