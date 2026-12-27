using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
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

        public BridgeHarness(string tempDir)
        {
            Repository = new WorkflowRepository(tempDir);
            Repository.EnsureStarterWorkflow();
            Runner = new WorkflowRunner(Registry, Gateway, workflowResolver: Repository);
            Bridge = new LocalWebBridge(Runner, Repository, Registry, Gateway, path => path switch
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
        var req = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{h.Bridge.BoundPort}\r\nConnection: close\r\n\r\n";
        var resp = await SendRawHttpAsync(h.Bridge.BoundPort, req);

        Assert.StartsWith("HTTP/1.1 200 OK", resp);
        Assert.Contains("Content-Security-Policy: default-src 'self'; connect-src 'self' ws://127.0.0.1:* ws://localhost:*; style-src 'self' 'unsafe-inline'", resp);
        Assert.Contains("Referrer-Policy: no-referrer", resp);
        Assert.Contains("X-Content-Type-Options: nosniff", resp);
        Assert.Contains("Cache-Control: no-store", resp);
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
            Assert.Equal(21, arr.GetArrayLength());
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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
