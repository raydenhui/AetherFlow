using System.Net.Sockets;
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

public sealed class LocalWebBridgeSecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-m2-sec-{Guid.NewGuid():N}");

    private sealed class BridgeHarness : IDisposable
    {
        public FakeGameGateway Gateway { get; } = new();
        public BuiltInNodeRegistry Registry { get; } = new();
        public WorkflowRepository Repository { get; }
        public WorkflowRunner Runner { get; }
        public LocalWebBridge Bridge { get; }

        public BridgeHarness(string tempDir, IGameGateway? gatewayOverride = null)
        {
            var effectiveGateway = gatewayOverride ?? Gateway;
            Repository = new WorkflowRepository(tempDir);
            Repository.EnsureStarterWorkflow();
            Runner = new WorkflowRunner(Registry, effectiveGateway, workflowResolver: Repository);
            Bridge = new LocalWebBridge(Runner, Repository, Registry, effectiveGateway, path => path switch
            {
                "index.html" => (Encoding.UTF8.GetBytes("<h1>AetherFlow</h1>"), "text/html; charset=utf-8"),
                "app.js" => (Encoding.UTF8.GetBytes("console.log('ok');"), "application/javascript; charset=utf-8"),
                _ => null
            });
            Bridge.Start(preferredPort: 0);
        }

        public void Dispose()
        {
            Bridge.Dispose();
            Runner.Dispose();
        }
    }

    private static async Task<string> SendRawHttpAsync(int port, string rawRequest, bool oneByteDrip = false)
    {
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var bytes = Encoding.ASCII.GetBytes(rawRequest);

        if (oneByteDrip)
        {
            for (var i = 0; i < bytes.Length; i++)
                await stream.WriteAsync(bytes.AsMemory(i, 1));
        }
        else
        {
            await stream.WriteAsync(bytes);
        }

        await stream.FlushAsync();
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var n = await stream.ReadAsync(buf, readCts.Token);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<ClientWebSocket> ConnectAuthorizedWsAsync(LocalWebBridge bridge, string? origin = null)
    {
        var ws = new ClientWebSocket();
        if (origin is not null)
            ws.Options.SetRequestHeader("Origin", origin);

        await ws.ConnectAsync(
            new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Drain initial 2 push events (run.state & game.status)
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);
        return ws;
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, TimeSpan? timeout = null)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            if (res.MessageType == WebSocketMessageType.Close)
                return string.Empty;
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<JsonDocument> SendRpcAsync(ClientWebSocket ws, string id, string method, object? parameters = null)
    {
        var payload = WorkflowJson.Serialize(new { id, method, @params = parameters ?? new { } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        // Skip interleaved push events until we match our RPC id
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var msg = await ReceiveTextAsync(ws);
            var doc = JsonDocument.Parse(msg);
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetString() == id)
                return doc;
            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for RPC reply '{id}' ({method}).");
    }

    [Theory]
    [InlineData("127.0.0.1:{PORT}", "HTTP/1.1 200 OK")]
    [InlineData("localhost:{PORT}", "HTTP/1.1 200 OK")]
    [InlineData("LOCALHOST:{PORT}", "HTTP/1.1 200 OK")]
    [InlineData("evil.attacker.example", "HTTP/1.1 403 Forbidden")]
    [InlineData("127.0.0.1:9999", "HTTP/1.1 403 Forbidden")]
    [InlineData("127.0.0.1", "HTTP/1.1 403 Forbidden")]
    [InlineData("[::1]:{PORT}", "HTTP/1.1 403 Forbidden")]
    [InlineData("", "HTTP/1.1 403 Forbidden")]
    public async Task HttpHostHeader_EnforcesStrictLoopbackAndPort(string hostTemplate, string expectedStatusLine)
    {
        using var h = new BridgeHarness(_tempDir);
        var hostLine = string.IsNullOrEmpty(hostTemplate)
            ? string.Empty
            : $"Host: {hostTemplate.Replace("{PORT}", h.Bridge.BoundPort.ToString())}\r\n";

        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, $"GET / HTTP/1.1\r\n{hostLine}Connection: close\r\n\r\n");
        Assert.StartsWith(expectedStatusLine, resp);
    }

    [Fact]
    public async Task DuplicateHostHeader_Returns400BadRequest()
    {
        using var h = new BridgeHarness(_tempDir);
        var req = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nHost: evil.example\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", resp);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("HEAD")]
    public async Task NonGetMethods_Return405WithAllowGetHeader(string method)
    {
        using var h = new BridgeHarness(_tempDir);
        var req = $"{method} / HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);
        Assert.StartsWith("HTTP/1.1 405 Method Not Allowed", resp);
        Assert.Contains("Allow: GET", resp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedHeadersOver16KiB_Return431RequestHeaderFieldsTooLarge()
    {
        using var h = new BridgeHarness(_tempDir);
        var hugeHeaderValue = new string('A', LocalWebBridge.MaxHeaderBytes + 512);
        var req = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nX-Pad: {hugeHeaderValue}\r\n\r\n";

        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);
        Assert.StartsWith("HTTP/1.1 431 Request Header Fields Too Large", resp);
    }

    [Theory]
    [InlineData("/?a=%ZZ")]
    [InlineData("/%2G")]
    [InlineData("/../etc/passwd")]
    [InlineData("/%2e%2e/secret")]
    [InlineData("/foo\\bar")]
    public async Task MalformedRequestTargetOrPathTraversal_Returns400(string target)
    {
        using var h = new BridgeHarness(_tempDir);
        var req = $"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", resp);
    }

    [Fact]
    public async Task PartialOneByteDripHttpRequest_ServesStaticAssetCleanly()
    {
        using var h = new BridgeHarness(_tempDir);
        var req = $"GET /app.js HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req, oneByteDrip: true);

        Assert.StartsWith("HTTP/1.1 200 OK", resp);
        Assert.Contains("console.log('ok');", resp);
    }

    [Fact]
    public async Task StaticHttpResponses_IncludeCspReferrerPolicyAndNosniffHeaders()
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;
        var req = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(port, req);

        Assert.StartsWith("HTTP/1.1 200 OK", resp);
        Assert.Contains(
            $"Content-Security-Policy: default-src 'self'; connect-src 'self' ws://127.0.0.1:{port} ws://localhost:{port}; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'",
            resp,
            StringComparison.Ordinal);
        Assert.Contains("X-Frame-Options: DENY", resp, StringComparison.Ordinal);
        Assert.Contains("Referrer-Policy: no-referrer", resp, StringComparison.Ordinal);
        Assert.Contains("X-Content-Type-Options: nosniff", resp, StringComparison.Ordinal);
        Assert.Contains("Cache-Control: no-store", resp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingStaticAsset_Returns404NotFound()
    {
        using var h = new BridgeHarness(_tempDir);
        var req = $"GET /does-not-exist.js HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);
        Assert.StartsWith("HTTP/1.1 404 Not Found", resp);
    }

    [Theory]
    [InlineData("missing-token")]
    [InlineData("wrong-token")]
    [InlineData("truncated-token")]
    [InlineData("foreign-origin")]
    [InlineData("wrong-port-origin")]
    public async Task WebSocketAuth_RejectsInvalidTokenOrForeignOriginWith401(string scenario)
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;
        var token = h.Bridge.SessionToken;

        var target = scenario switch
        {
            "missing-token" => "/ws",
            "wrong-token" => "/ws?token=deadbeef",
            "truncated-token" => $"/ws?token={token[..(token.Length / 2)]}",
            _ => $"/ws?token={token}"
        };

        var originHeader = scenario switch
        {
            "foreign-origin" => "Origin: https://evil.example\r\n",
            "wrong-port-origin" => "Origin: http://127.0.0.1:12345\r\n",
            _ => $"Origin: http://127.0.0.1:{port}\r\n"
        };

        var req =
            $"GET {target} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            originHeader +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        var resp = await SendRawHttpAsync(port, req);
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", resp);
    }

    [Fact]
    public async Task WebSocketAuth_AcceptsLocalhostOriginAndOmittedOrigin()
    {
        using var h = new BridgeHarness(_tempDir);

        using (var ws1 = await ConnectAuthorizedWsAsync(h.Bridge, $"http://localhost:{h.Bridge.BoundPort}"))
            await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);

        using (var ws2 = await ConnectAuthorizedWsAsync(h.Bridge, origin: null))
            await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Theory]
    [InlineData("missing-upgrade")]
    [InlineData("missing-connection")]
    [InlineData("missing-key")]
    public async Task WebSocketUpgrade_MissingRequiredHeaders_Returns400(string missingHeader)
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;
        var upgradeLine = missingHeader == "missing-upgrade" ? "" : "Upgrade: websocket\r\n";
        var connLine = missingHeader == "missing-connection" ? "" : "Connection: keep-alive, Upgrade\r\n";
        var keyLine = missingHeader == "missing-key" ? "" : "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";

        var req =
            $"GET /ws?token={h.Bridge.SessionToken} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            upgradeLine +
            connLine +
            keyLine +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        var resp = await SendRawHttpAsync(port, req);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", resp);
    }

    [Fact]
    public async Task GetRequests_WithTransferEncodingOrNonZeroContentLength_Return400_AndZeroContentLengthReturns200()
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;

        var teReq =
            "GET / HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            "Transfer-Encoding: chunked\r\n\r\n";
        Assert.StartsWith("HTTP/1.1 400 Bad Request", await SendRawHttpAsync(port, teReq));

        var clNonZeroReq =
            "GET / HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            "Content-Length: 5\r\n\r\n";
        Assert.StartsWith("HTTP/1.1 400 Bad Request", await SendRawHttpAsync(port, clNonZeroReq));

        var clZeroReq =
            "GET / HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            "Content-Length: 0\r\n\r\n";
        Assert.StartsWith("HTTP/1.1 200 OK", await SendRawHttpAsync(port, clZeroReq));
    }

    [Theory]
    [InlineData("X-Test: bad\nvalue\r\n")]
    [InlineData("X-Test: bad\x01value\r\n")]
    [InlineData("X-Test: bad\x7fvalue\r\n")]
    public async Task HttpHeaderValues_WithBareLfOrControlCharacters_Return400(string badHeaderLine)
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;
        var req =
            "GET / HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            badHeaderLine +
            "\r\n";

        var resp = await SendRawHttpAsync(port, req);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", resp);
    }

    [Theory]
    [InlineData("Sec-WebSocket-Version: 8\r\n")]
    [InlineData("")]
    public async Task WebSocketUpgrade_InvalidOrMissingVersion_Returns426AfterAuth(string versionLine)
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;

        var authReq =
            $"GET /ws?token={h.Bridge.SessionToken} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            versionLine + "\r\n";
        var resp = await SendRawHttpAsync(port, authReq);
        Assert.StartsWith("HTTP/1.1 426 Upgrade Required", resp);
        Assert.Contains("Sec-WebSocket-Version: 13", resp, StringComparison.OrdinalIgnoreCase);

        // Unauthorized request must still return 401 before version check.
        var unauthReq =
            "GET /ws?token=wrong HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 8\r\n\r\n";
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", await SendRawHttpAsync(port, unauthReq));
    }

    [Fact]
    public async Task WebSocketUpgrade_PipelinedClientFrameAfterHeaders_IsPreservedAndHandled()
    {
        using var h = new BridgeHarness(_tempDir);
        var port = h.Bridge.BoundPort;

        var handshake = Encoding.ASCII.GetBytes(
            $"GET /ws?token={h.Bridge.SessionToken} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n");

        var payload = Encoding.UTF8.GetBytes("{\"id\":\"p1\",\"method\":\"game.status\"}");
        var frame = new byte[6 + payload.Length];
        frame[0] = 0x81; // FIN + Text
        frame[1] = (byte)(0x80 | payload.Length); // Masked + len (<126)
        byte[] mask = [0x12, 0x34, 0x56, 0x78];
        Array.Copy(mask, 0, frame, 2, 4);
        for (var i = 0; i < payload.Length; i++)
            frame[6 + i] = (byte)(payload[i] ^ mask[i % 4]);

        var combined = new byte[handshake.Length + frame.Length];
        Buffer.BlockCopy(handshake, 0, combined, 0, handshake.Length);
        Buffer.BlockCopy(frame, 0, combined, handshake.Length, frame.Length);

        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        await stream.WriteAsync(combined);
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var readBuf = new byte[16 * 1024];
        var filled = 0;
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(readBuf.AsMemory(filled), cts.Token);
            Assert.True(n > 0);
            filled += n;
            var marker = Encoding.ASCII.GetString(readBuf, 0, filled).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (marker >= 0) headerEnd = marker + 4;
        }

        var responseHead = Encoding.ASCII.GetString(readBuf, 0, headerEnd);
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols", responseHead);

        // Read WS frames until we see our RPC reply for id "p1".
        var wsBytes = new MemoryStream();
        wsBytes.Write(readBuf, headerEnd, filled - headerEnd);
        var sawReply = false;
        while (!sawReply)
        {
            var arr = wsBytes.ToArray();
            var pos = 0;
            while (pos + 2 <= arr.Length)
            {
                var opcode = arr[pos] & 0x0F;
                var masked = (arr[pos + 1] & 0x80) != 0;
                long len = arr[pos + 1] & 0x7F;
                var hdrLen = 2;
                if (len == 126)
                {
                    if (pos + 4 > arr.Length) break;
                    len = (arr[pos + 2] << 8) | arr[pos + 3];
                    hdrLen = 4;
                }
                else if (len == 127)
                {
                    if (pos + 10 > arr.Length) break;
                    len = 0;
                    for (var b = 0; b < 8; b++) len = (len << 8) | arr[pos + 2 + b];
                    hdrLen = 10;
                }
                var totalFrame = hdrLen + (masked ? 4 : 0) + (int)len;
                if (pos + totalFrame > arr.Length) break;
                if (opcode == 1)
                {
                    var text = Encoding.UTF8.GetString(arr, pos + hdrLen + (masked ? 4 : 0), (int)len);
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                        string.Equals(idProp.GetString(), "p1", StringComparison.Ordinal))
                    {
                        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                        sawReply = true;
                        break;
                    }
                }
                pos += totalFrame;
            }
            if (sawReply) break;
            if (pos > 0)
            {
                var rem = arr.AsSpan(pos).ToArray();
                wsBytes.SetLength(0);
                wsBytes.Write(rem, 0, rem.Length);
            }
            var n = await stream.ReadAsync(readBuf, cts.Token);
            Assert.True(n > 0);
            wsBytes.Write(readBuf, 0, n);
        }
        Assert.True(sawReply);
    }

    [Fact]
    public async Task WebSocketMessageOver2MiB_ClosesWithRfc6455Status1009MessageTooBig()
    {
        using var h = new BridgeHarness(_tempDir);
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        var oversized = new byte[LocalWebBridge.MaxWebSocketMessageBytes + 64 * 1024];
        Array.Fill(oversized, (byte)'x');

        // Send in 64 KiB chunks so the server detects >2 MiB and sends Close 1009 cleanly
        const int chunk = 64 * 1024;
        for (var offset = 0; offset < oversized.Length; offset += chunk)
        {
            var remaining = oversized.Length - offset;
            var size = Math.Min(chunk, remaining);
            var end = offset + size >= oversized.Length;
            try
            {
                await ws.SendAsync(oversized.AsMemory(offset, size), WebSocketMessageType.Text, end, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                break;
            }
        }

        var recvBuf = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult? closeResult = null;
        while (!cts.IsCancellationRequested && ws.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            var r = await ws.ReceiveAsync(recvBuf, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                closeResult = r;
                break;
            }
        }

        Assert.NotNull(closeResult);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, closeResult!.CloseStatus);
    }

    [Fact]
    public async Task Rpc_WorkflowValidate_ReturnsSaveAndRunIssuesForGhostAndValidGraphs()
    {
        using var h = new BridgeHarness(_tempDir);
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        // 1. Validate stored starter workflow by ID -> both canSave and canRun are true
        using (var starterReply = await SendRpcAsync(ws, "v1", "workflow.validate", new { id = "starter-leve-turnin" }))
        {
            Assert.True(starterReply.RootElement.GetProperty("ok").GetBoolean());
            var result = starterReply.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("canSave").GetBoolean());
            Assert.True(result.GetProperty("canRun").GetBoolean());
            Assert.Equal(0, result.GetProperty("saveIssues").GetArrayLength());
            Assert.Equal(0, result.GetProperty("runIssues").GetArrayLength());
        }

        // 2. Validate inline Ghost-node workflow -> canSave == true, canRun == false
        var ghostWf = new WorkflowGraph
        {
            Id = "ghost-rpc",
            Name = "Ghost RPC",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "g", Type = "unloaded.customNode" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "g", ToPort = "exec.in" }
            ]
        };

        using (var ghostReply = await SendRpcAsync(ws, "v2", "workflow.validate", new { workflow = ghostWf }))
        {
            Assert.True(ghostReply.RootElement.GetProperty("ok").GetBoolean());
            var result = ghostReply.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("canSave").GetBoolean());
            Assert.False(result.GetProperty("canRun").GetBoolean());
            Assert.Contains("UNKNOWN_NODE_TYPE", result.GetProperty("runIssues").GetRawText());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task Rpc_WorkflowRename_RenamesWorkflowAndRejectsCollision()
    {
        using var h = new BridgeHarness(_tempDir);
        h.Repository.Save(GraphBuilders.MinimalWorkflow("wf-orig", "Orig"));
        h.Repository.Save(GraphBuilders.MinimalWorkflow("wf-taken", "Taken"));

        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        using (var okReply = await SendRpcAsync(ws, "r1", "workflow.rename", new { oldId = "wf-orig", newId = "wf-moved", newName = "Moved Title" }))
        {
            Assert.True(okReply.RootElement.GetProperty("ok").GetBoolean());
            var res = okReply.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("renamed").GetBoolean());
            Assert.Equal("wf-moved", res.GetProperty("id").GetString());
            Assert.Equal("Moved Title", res.GetProperty("name").GetString());
        }

        Assert.Null(h.Repository.Get("wf-orig"));
        Assert.NotNull(h.Repository.Get("wf-moved"));

        using (var collideReply = await SendRpcAsync(ws, "r2", "workflow.rename", new { oldId = "wf-moved", newId = "wf-taken" }))
        {
            Assert.False(collideReply.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("already exists", collideReply.RootElement.GetProperty("error").GetString());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task Rpc_WorkflowCrudRegistryCaptureAndGameStatus_RoundTripCleanly()
    {
        using var h = new BridgeHarness(_tempDir);
        h.Gateway.OpenAddon("GuildLeve");
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        using (var schemas = await SendRpcAsync(ws, "c1", "registry.getNodeSchemas"))
        {
            Assert.True(schemas.RootElement.GetProperty("ok").GetBoolean());
            var arr = schemas.RootElement.GetProperty("result");
            Assert.Equal(22, arr.GetArrayLength());
            Assert.Contains(arr.EnumerateArray(), s => s.GetProperty("typeId").GetString() == "core.code");
            Assert.Contains(arr.EnumerateArray(), s => s.GetProperty("typeId").GetString() == "game.completeTurnIn");
            var closeSchema = arr.EnumerateArray().Single(s => s.GetProperty("typeId").GetString() == "game.closeAddons");
            var addonNamesParam = closeSchema.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("key").GetString() == "addonNames");
            var vis = addonNamesParam.GetProperty("visibleWhen");
            Assert.Equal("mode", vis.GetProperty("paramKey").GetString());
            Assert.Equal("specific", vis.GetProperty("values")[0].GetString());
        }

        var custom = GraphBuilders.MinimalWorkflow("rpc-custom", "RPC Custom");
        using (var save = await SendRpcAsync(ws, "c2", "workflow.save", new { workflow = custom }))
            Assert.True(save.RootElement.GetProperty("ok").GetBoolean());

        using (var list = await SendRpcAsync(ws, "c3", "workflow.list"))
            Assert.Contains("rpc-custom", list.RootElement.GetProperty("result").GetRawText());

        using (var get = await SendRpcAsync(ws, "c4", "workflow.get", new { id = "rpc-custom" }))
            Assert.Equal("RPC Custom", get.RootElement.GetProperty("result").GetProperty("name").GetString());

        using (var del = await SendRpcAsync(ws, "c5", "workflow.delete", new { id = "rpc-custom" }))
            Assert.True(del.RootElement.GetProperty("result").GetProperty("deleted").GetBoolean());

        using (var npc = await SendRpcAsync(ws, "c6", "capture.targetNpc"))
            Assert.Equal(1037282, npc.RootElement.GetProperty("result").GetProperty("dataId").GetInt32());

        using (var addons = await SendRpcAsync(ws, "c7", "capture.openAddons"))
            Assert.Contains("GuildLeve", addons.RootElement.GetProperty("result").GetRawText());

        using (var status = await SendRpcAsync(ws, "c8", "game.status"))
            Assert.Equal(962, status.RootElement.GetProperty("result").GetProperty("territoryType").GetInt32());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task Rpc_RunLifecycleControlsLogsAndHistory_WorkEndToEnd()
    {
        using var h = new BridgeHarness(_tempDir);
        var wf = GraphBuilders.LinearLogs("rpc-run", "n2", "n3");
        h.Repository.Save(wf);

        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        using (var bp = await SendRpcAsync(ws, "d1", "debug.setBreakpoints", new { nodeIds = new[] { "n2" } }))
            Assert.Contains("n2", bp.RootElement.GetProperty("result").GetProperty("breakpoints").GetRawText());

        var pausedAtN2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedAtN3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.SnapshotChanged += s =>
        {
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n2") pausedAtN2.TrySetResult(true);
            if (s.Status == RunStatus.Paused && s.ActiveNodeId == "n3") pausedAtN3.TrySetResult(true);
        };

        using (var start = await SendRpcAsync(ws, "d2", "run.start", new { id = "rpc-run" }))
            Assert.True(start.RootElement.GetProperty("ok").GetBoolean());

        await pausedAtN2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var step = await SendRpcAsync(ws, "d3", "run.step"))
            Assert.True(step.RootElement.GetProperty("ok").GetBoolean());

        await pausedAtN3.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var pause = await SendRpcAsync(ws, "d4", "run.pause"))
            Assert.True(pause.RootElement.GetProperty("ok").GetBoolean());

        using (var stop = await SendRpcAsync(ws, "d5", "run.stop"))
            Assert.True(stop.RootElement.GetProperty("ok").GetBoolean());

        await h.Runner.ActiveRunTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // Clear breakpoints and run to completion via run.start + run.resume check
        using (var clearBp = await SendRpcAsync(ws, "d6", "debug.setBreakpoints", new { nodeIds = Array.Empty<string>() }))
            Assert.True(clearBp.RootElement.GetProperty("ok").GetBoolean());

        using (var start2 = await SendRpcAsync(ws, "d7", "run.start", new { id = "rpc-run" }))
            Assert.True(start2.RootElement.GetProperty("ok").GetBoolean());

        using (var resume = await SendRpcAsync(ws, "d8", "run.resume"))
            Assert.True(resume.RootElement.GetProperty("ok").GetBoolean());

        await h.Runner.ActiveRunTask!.WaitAsync(TimeSpan.FromSeconds(5));

        using (var logs = await SendRpcAsync(ws, "d9", "run.logs"))
            Assert.True(logs.RootElement.GetProperty("result").GetArrayLength() > 0);

        using (var history = await SendRpcAsync(ws, "d10", "run.history"))
        {
            Assert.True(history.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(2, history.RootElement.GetProperty("result").GetArrayLength());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task Rpc_MalformedJsonAndUnknownMethod_ReturnStructuredErrorResponses()
    {
        using var h = new BridgeHarness(_tempDir);
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        await ws.SendAsync(Encoding.UTF8.GetBytes("{not-json"), WebSocketMessageType.Text, true, CancellationToken.None);
        string malformedReply;
        while (true)
        {
            malformedReply = await ReceiveTextAsync(ws);
            using var probe = JsonDocument.Parse(malformedReply);
            if (!probe.RootElement.TryGetProperty("event", out _))
                break;
        }
        using (var doc = JsonDocument.Parse(malformedReply))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("Malformed JSON", doc.RootElement.GetProperty("error").GetString());
        }

        using (var unknownReply = await SendRpcAsync(ws, "u1", "does.not.exist"))
        {
            Assert.False(unknownReply.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("Unknown RPC method", unknownReply.RootElement.GetProperty("error").GetString());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task RegistryCatalogChanged_BroadcastsRegistryChangedPushEventAndUnsubscribesOnDispose()
    {
        using var h = new BridgeHarness(_tempDir);
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        h.Registry.Register(new DelegateNodeHandler("pack.liveAdded", (_, _) => Task.FromResult(NodeResult.Next())));

        string push;
        while (true)
        {
            push = await ReceiveTextAsync(ws);
            using var probe = JsonDocument.Parse(push);
            if (probe.RootElement.TryGetProperty("event", out var evt) && evt.GetString() == "registry.changed")
                break;
        }
        using var doc = JsonDocument.Parse(push);
        Assert.Equal("registry.changed", doc.RootElement.GetProperty("event").GetString());
        Assert.Contains("pack.liveAdded", doc.RootElement.GetProperty("payload").GetRawText());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);

        // Dispose bridge and verify subsequent CatalogChanged mutations do not throw
        h.Bridge.Dispose();
        h.Registry.Register(new DelegateNodeHandler("pack.afterDispose", (_, _) => Task.FromResult(NodeResult.Next())));
    }

    [Fact]
    public async Task MaxWebSocketClients_RejectsSeventeenthWith503AndRecoversAfterClose()
    {
        using var h = new BridgeHarness(_tempDir);
        var clients = new List<ClientWebSocket>(LocalWebBridge.MaxWebSocketClients);
        try
        {
            for (var i = 0; i < LocalWebBridge.MaxWebSocketClients; i++)
                clients.Add(await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}"));

            var port = h.Bridge.BoundPort;
            var req17 =
                $"GET /ws?token={h.Bridge.SessionToken} HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Origin: http://127.0.0.1:{port}\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n";

            var resp17 = await SendRawHttpAsync(port, req17);
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable", resp17);

            await clients[0].CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            clients[0].Dispose();
            clients.RemoveAt(0);

            ClientWebSocket? recovered = null;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && recovered is null)
            {
                try
                {
                    recovered = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{port}");
                }
                catch (WebSocketException)
                {
                    await Task.Delay(25);
                }
            }

            Assert.NotNull(recovered);
            clients.Add(recovered);
        }
        finally
        {
            foreach (var ws in clients)
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "cleanup", CancellationToken.None);
                }
                catch { }
                ws.Dispose();
            }
        }
    }

    [Fact]
    public async Task MaxConcurrentHttpConnections_RejectsThirtyThirdWith503AndRecoversAfterClose()
    {
        using var h = new BridgeHarness(_tempDir);
        var held = new List<TcpClient>(LocalWebBridge.MaxConcurrentHttpConnections);
        try
        {
            var partial = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n");
            for (var i = 0; i < LocalWebBridge.MaxConcurrentHttpConnections; i++)
            {
                var tcp = new TcpClient("127.0.0.1", h.Bridge.BoundPort);
                await tcp.GetStream().WriteAsync(partial);
                await tcp.GetStream().FlushAsync();
                held.Add(tcp);
            }

            await Task.Delay(150);

            var port = h.Bridge.BoundPort;
            var resp33 = await SendRawHttpAsync(port, $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable", resp33);

            foreach (var tcp in held)
                tcp.Dispose();
            held.Clear();

            string? recoveredResp = null;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                var candidate = await SendRawHttpAsync(port, $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
                if (candidate.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal))
                {
                    recoveredResp = candidate;
                    break;
                }
                await Task.Delay(25);
            }

            Assert.NotNull(recoveredResp);
        }
        finally
        {
            foreach (var tcp in held)
                tcp.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentRpc_BlockedTestNodeDoesNotDelayGameStatusOrRunStop()
    {
        using var h = new BridgeHarness(_tempDir);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Register(new DelegateNodeHandler("test.block", async (ctx, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return NodeResult.Next();
        }));

        var wf = new WorkflowGraph
        {
            Id = "block-wf",
            Name = "Block WF",
            Nodes = [new WorkflowNode { Id = "n1", Type = "test.block" }]
        };

        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        // Warm up reply paths before timing.
        using (var _ = await SendRpcAsync(ws, "warm1", "game.status")) { }
        using (var _ = await SendRpcAsync(ws, "warm2", "run.stop")) { }

        try
        {
            var testNodePayload = WorkflowJson.Serialize(new
            {
                id = "blk1",
                method = "run.testNode",
                @params = new { nodeId = "n1", workflow = wf }
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(testNodePayload), WebSocketMessageType.Text, true, CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var statusReply = await SendRpcAsync(ws, "st1", "game.status");
            using var stopReply = await SendRpcAsync(ws, "stop1", "run.stop");
            sw.Stop();

            Assert.True(statusReply.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(stopReply.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(sw.ElapsedMilliseconds < 200, $"Expected concurrent RPCs < 200 ms, took {sw.ElapsedMilliseconds} ms.");

            release.TrySetResult();
            using var doneReply = await WaitForRpcReplyAsync(ws, "blk1", TimeSpan.FromSeconds(5));
            Assert.True(doneReply.RootElement.GetProperty("ok").GetBoolean());
        }
        finally
        {
            release.TrySetResult();
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task ConcurrentRpc_SaturatedTestNodes_RunStopBypassesSemaphore()
    {
        using var h = new BridgeHarness(_tempDir);
        var enteredCount = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Register(new DelegateNodeHandler("test.block8", async (ctx, ct) =>
        {
            if (Interlocked.Increment(ref enteredCount) == LocalWebBridge.MaxConcurrentRpcsPerClient)
                allEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return NodeResult.Next();
        }));

        var wf = new WorkflowGraph
        {
            Id = "block8-wf",
            Name = "Block8 WF",
            Nodes = [new WorkflowNode { Id = "n1", Type = "test.block8" }]
        };

        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");
        using (var _ = await SendRpcAsync(ws, "warm-stop", "run.stop")) { }

        try
        {
            for (var i = 0; i < LocalWebBridge.MaxConcurrentRpcsPerClient; i++)
            {
                var payload = WorkflowJson.Serialize(new
                {
                    id = $"sat-{i}",
                    method = "run.testNode",
                    @params = new { nodeId = "n1", workflow = wf }
                });
                await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);
            }

            await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var stopReply = await SendRpcAsync(ws, "prio-stop", "run.stop");
            sw.Stop();

            Assert.True(stopReply.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(sw.ElapsedMilliseconds < 500, $"Expected priority run.stop < 500 ms, took {sw.ElapsedMilliseconds} ms.");

            release.TrySetResult();
            var remainingIds = Enumerable.Range(0, LocalWebBridge.MaxConcurrentRpcsPerClient)
                .Select(i => $"sat-{i}")
                .ToHashSet(StringComparer.Ordinal);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (remainingIds.Count > 0 && !cts.IsCancellationRequested)
            {
                var msg = await ReceiveTextAsync(ws, TimeSpan.FromSeconds(5));
                using var doc = JsonDocument.Parse(msg);
                if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id && remainingIds.Remove(id))
                    Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            }

            Assert.Empty(remainingIds);
        }
        finally
        {
            release.TrySetResult();
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task SlowClient_LogFlood_PreservesAllRpcRepliesAndTerminalRunState()
    {
        using var h = new BridgeHarness(_tempDir);
        var chunk = new string('L', 2048);
        h.Registry.Register(new DelegateNodeHandler("test.logFlood", (ctx, _) =>
        {
            for (var i = 0; i < 500; i++)
                ctx.Log("INFO", $"flood-{i}-{chunk}");
            return Task.FromResult(NodeResult.Next());
        }));

        var wf = new WorkflowGraph
        {
            Id = "flood-wf",
            Name = "Flood WF",
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "n1", Type = "test.logFlood" }
            ],
            Edges =
            [
                new WorkflowEdge
                {
                    Id = "e1",
                    FromNode = "start",
                    FromPort = "exec.out",
                    ToNode = "n1",
                    ToPort = "exec.in"
                }
            ]
        };
        h.Repository.Save(wf);

        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        // Queue run.start and 5 concurrent RPCs before reading anything from the socket.
        var startPayload = WorkflowJson.Serialize(new { id = "start-1", method = "run.start", @params = new { id = "flood-wf" } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(startPayload), WebSocketMessageType.Text, true, CancellationToken.None);

        var expectedRpcIds = new HashSet<string>(StringComparer.Ordinal) { "start-1" };
        for (var i = 0; i < 5; i++)
        {
            var id = $"rpc-{i}";
            expectedRpcIds.Add(id);
            var payload = WorkflowJson.Serialize(new { id, method = "game.status", @params = new { } });
            await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        var runDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < runDeadline && h.Runner.LatestSnapshot.Status != RunStatus.Completed)
            await Task.Delay(10);
        Assert.Equal(RunStatus.Completed, h.Runner.LatestSnapshot.Status);

        // Allow BroadcastLoopAsync to push all 500 logs + terminal run.state into outbound lanes.
        await Task.Delay(150);

        var receivedRpcIds = new HashSet<string>(StringComparer.Ordinal);
        string? lastRunStatus = null;
        var drainDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < drainDeadline)
        {
            if (receivedRpcIds.Count == expectedRpcIds.Count && string.Equals(lastRunStatus, "completed", StringComparison.OrdinalIgnoreCase))
                break;

            var msg = await ReceiveTextAsync(ws, TimeSpan.FromSeconds(5));
            Assert.False(string.IsNullOrEmpty(msg));
            using var doc = JsonDocument.Parse(msg);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id && expectedRpcIds.Contains(id))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                receivedRpcIds.Add(id);
            }
            else if (doc.RootElement.TryGetProperty("event", out var evtEl) &&
                     evtEl.GetString() == "run.state" &&
                     doc.RootElement.TryGetProperty("payload", out var payloadEl) &&
                     payloadEl.TryGetProperty("status", out var statusEl))
            {
                lastRunStatus = statusEl.GetString();
            }
        }

        Assert.Equal(expectedRpcIds.Count, receivedRpcIds.Count);
        Assert.Equal("completed", lastRunStatus, ignoreCase: true);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    [Fact]
    public async Task PreflightImport_ParallelizesItemLookupsAndEnforcesTimeoutBudget()
    {
        var slowGateway = new SlowSearchGameGateway(new FakeGameGateway());
        using var h = new BridgeHarness(_tempDir, slowGateway);
        using var ws = await ConnectAuthorizedWsAsync(h.Bridge, $"http://127.0.0.1:{h.Bridge.BoundPort}");

        var nodes = new List<WorkflowNode> { new() { Id = "start", Type = "core.start" } };
        var edges = new List<WorkflowEdge>();
        for (var i = 1; i <= 8; i++)
        {
            nodes.Add(new WorkflowNode
            {
                Id = $"item-{i}",
                Type = "game.handOverItem",
                Config = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["itemId"] = WorkflowValue.FromInt(1000 + i)
                }
            });
            edges.Add(new WorkflowEdge
            {
                Id = $"e-{i}",
                FromNode = i == 1 ? "start" : $"item-{i - 1}",
                FromPort = "exec.out",
                ToNode = $"item-{i}",
                ToPort = "exec.in"
            });
        }

        var wf = new WorkflowGraph
        {
            Id = "preflight-slow-items",
            Name = "Preflight Slow Items",
            Nodes = nodes,
            Edges = edges
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var reply = await SendRpcAsync(ws, "pf1", "workflow.preflightImport", new
        {
            input = WorkflowJson.Serialize(wf)
        });
        sw.Stop();

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(reply.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.True(slowGateway.PeakConcurrency >= 2, $"Expected parallel item lookups (>= 2), saw {slowGateway.PeakConcurrency}.");
        Assert.True(sw.ElapsedMilliseconds < 3000, $"Expected preflight timeout budget < 3000 ms, took {sw.ElapsedMilliseconds} ms.");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }

    private sealed class SlowSearchGameGateway(FakeGameGateway inner) : IGameGateway
    {
        private int _active;
        private int _peak;

        public int PeakConcurrency => Volatile.Read(ref _peak);
        public GameStateSnapshot LatestSnapshot => inner.LatestSnapshot;

        public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct) => inner.GetItemCountAsync(itemId, hqOnly, ct);
        public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct) => inner.TryInteractNpcAsync(dataId, maxDistance, ct);
        public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct) => inner.IsAddonReadyAsync(addonName, ct);
        public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct) => inner.AdvanceTalkAsync(skipIfAlreadyClosed, ct);
        public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct) => inner.SelectMenuAsync(addonName, textPattern, fallbackIndex, ct);
        public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct) => inner.SelectYesNoAsync(accept, promptContains, skipIfAlreadyClosed, ct);
        public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct) => inner.LeveActionAsync(mode, leveId, titleContains, ct);
        public Task<bool> JournalActionAsync(string action, CancellationToken ct) => inner.JournalActionAsync(action, ct);
        public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct) => inner.HandOverItemAsync(itemId, hqOnly, quantity, ct);
        public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct) => inner.CloseAddonsAsync(addonNames, ct);
        public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct) => inner.CaptureTargetNpcAsync(ct);
        public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct) => inner.CaptureOpenAddonsAsync(ct);
        public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct) => inner.CaptureOpenMenuAsync(ct);
        public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct) => inner.CaptureOpenLevesAsync(ct);
        public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct) => inner.CaptureInventoryItemsAsync(ct);
        public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds) => inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);

        public async Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
        {
            var current = Interlocked.Increment(ref _active);
            int observed;
            while (current > (observed = Volatile.Read(ref _peak)))
                Interlocked.CompareExchange(ref _peak, current, observed);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                return [];
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    private static async Task<JsonDocument> WaitForRpcReplyAsync(ClientWebSocket ws, string expectedId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var remaining = deadline - DateTime.UtcNow;
            var msg = await ReceiveTextAsync(ws, remaining > TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100));
            var doc = JsonDocument.Parse(msg);
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetString() == expectedId)
                return doc;
            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for RPC reply '{expectedId}'.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
