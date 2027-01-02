using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Web;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class WebBridgeProtocolAndSecurityE2ETests
{
    private static WorkflowGraph BuildSlowInteractWorkflow() => new()
    {
        Id = "d5-slow-interact",
        Name = "Slow Interact",
        Nodes =
        [
            new() { Id = "s", Type = "core.start", Label = "Start" },
            new() { Id = "n_npc", Type = "game.interactNpc", Label = "Interact", Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282), ["settleMs"] = WorkflowValue.FromInt(0) } }
        ],
        Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_npc", ToPort = "exec.in" }]
    };

    // E2E-D5-T1-01 (#74, #109)
    [Fact]
    public async Task E2E_D5_T1_01_AllElevenServerPushEvents_ReceivedExplicitlyWithExpectedPayloads()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: true,
            AutoStartTriggerEngine: true,
            GameStatusInterval: TimeSpan.FromMilliseconds(500)));
        await harness.WaitForBackgroundTimersReadyAsync();

        var client = await harness.ConnectClientAsync(drainInitialEvents: true);
        var cursor = client.MarkEventCursor();

        // 1. game.status via 500ms ManualTimeProvider advance
        harness.Time.AdvanceMilliseconds(500);
        var gameStatus = await client.WaitForEventAsync("game.status", fromCursor: cursor);
        Assert.True(gameStatus.TryGetProperty("isLoggedIn", out _));

        // 2. settings.changed
        await client.RpcAsync("settings.update", new { theme = "light" });
        var settingsEvt = await client.WaitForEventAsync("settings.changed", static p => p.GetProperty("theme").GetString() == "light", cursor);
        Assert.Equal("light", settingsEvt.GetProperty("theme").GetString());

        // 3. workflow.changed
        var wf = new WorkflowGraph
        {
            Id = "d5-11-evt",
            Name = "Eleven Events",
            TriggersEnabled = true,
            Triggers = [new() { Id = "tr_hk", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Alt+Z" }],
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "l", Type = "core.log", Label = "Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("evt-log-check") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
        };
        await client.RpcAsync("workflow.save", new { workflow = wf });
        var wfEvt = await client.WaitForEventAsync("workflow.changed", static p => p.GetProperty("workflowId").GetString() == "d5-11-evt", cursor);
        Assert.Equal("d5-11-evt", wfEvt.GetProperty("workflowId").GetString());
        harness.TriggerEngine.RebuildIndex();

        // 4. triggers.state + 5. triggers.fired
        await client.RpcAsync("triggers.setArmed", new { armed = true });
        var trigStateEvt = await client.WaitForEventAsync("triggers.state", static p => p.GetProperty("armed").GetBoolean(), cursor);
        Assert.True(trigStateEvt.GetProperty("armed").GetBoolean());

        harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "d5-11-evt", "tr_hk", "Ctrl+Alt+Z"));
        var trigFiredEvt = await client.WaitForEventAsync("triggers.fired", static p => p.GetProperty("workflowId").GetString() == "d5-11-evt", cursor);
        Assert.Equal("d5-11-evt", trigFiredEvt.GetProperty("workflowId").GetString());

        // 6. run.state + 7. run.log + 8. history.changed
        var runStateEvt = await client.WaitForEventAsync("run.state", static p => p.GetProperty("status").GetString() == "completed" && p.GetProperty("workflowId").GetString() == "d5-11-evt", cursor);
        Assert.Equal("completed", runStateEvt.GetProperty("status").GetString());
        var runLogEvt = await client.WaitForEventAsync("run.log", static p => p.GetProperty("message").GetString() == "evt-log-check", cursor);
        Assert.Equal("evt-log-check", runLogEvt.GetProperty("message").GetString());
        var historyEvt = await client.WaitForEventAsync("history.changed", fromCursor: cursor);
        Assert.NotEqual(JsonValueKind.Undefined, historyEvt.ValueKind);

        // 9. registry.changed + 10. expression.catalogChanged + 11. extensions.changed
        var extRes = await client.RpcAsync("extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true });
        Assert.True(extRes.GetProperty("ok").GetBoolean());
        _ = await client.WaitForEventAsync("registry.changed", fromCursor: cursor);
        _ = await client.WaitForEventAsync("expression.catalogChanged", fromCursor: cursor);
        _ = await client.WaitForEventAsync("extensions.changed", fromCursor: cursor);
    }

    // E2E-D5-T1-02 (#89)
    [Fact]
    public async Task E2E_D5_T1_02_StaticSecurityHeadersAndValidWebSocketUpgrade()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();

        var req = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{harness.Bridge!.BoundPort}\r\nConnection: close\r\n\r\n";
        var (status, headers, _) = await harness.SendRawHttpAsync(req);
        Assert.Equal(200, status);
        Assert.Contains($"ws://127.0.0.1:{harness.Bridge.BoundPort}", headers, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("base-uri 'none'", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("form-action 'none'", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("object-src 'none'", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Frame-Options: DENY", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Referrer-Policy: no-referrer", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Content-Type-Options: nosniff", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cache-Control: no-store", headers, StringComparison.OrdinalIgnoreCase);

        var client = await harness.ConnectClientAsync();
        Assert.Equal(WebSocketState.Open, client.State);
    }

    // E2E-D5-T1-03 (#74, #113)
    [Fact]
    public async Task E2E_D5_T1_03_ZeroGameStatusChurnWithoutClients_AndFourLocaleI18nBundle()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();

        // Advance with 0 clients connected — must not error or leak.
        for (var i = 0; i < 5; i++)
            harness.Time.AdvanceMilliseconds(500);

        var client = await harness.ConnectClientAsync();
        HashSet<string>? enKeys = null;
        foreach (var lang in new[] { "en", "ja", "zh-CN", "zh-TW" })
        {
            var res = await client.RpcAsync("i18n.getBundle", new { language = lang });
            Assert.True(res.GetProperty("ok").GetBoolean());
            var entries = res.GetProperty("result").GetProperty("strings");
            var keys = entries.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            enKeys ??= keys;
            Assert.Equal(enKeys, keys);
        }
    }

    // E2E-D5-T2-01 (#88)
    [Fact]
    public async Task E2E_D5_T2_01_SaturatedEightSlowRpcs_PendingCapAndPriorityStopBypass()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        // Start a separate delay run to test run.stop priority bypass.
        var delayWf = new WorkflowGraph
        {
            Id = "d5-delay",
            Name = "Delay",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "d", Type = "core.delay", Label = "Hold", Config = new(StringComparer.Ordinal) { ["durationMs"] = WorkflowValue.FromInt(60_000) } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
        };
        var runTask = harness.Runner.StartAsync(delayWf, new RunStartOptions());
        await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Running);

        var entered = 0;
        var all8Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Gateway.InteractOverrideAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref entered) >= LocalWebBridge.MaxConcurrentRpcsPerClient)
                all8Entered.TrySetResult(true);

            using var reg = ct.Register(static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true), releaseGate);
            await releaseGate.Task.WaitAsync(ct).ConfigureAwait(false);
            return true;
        };

        try
        {
            var slowWf = BuildSlowInteractWorkflow();
            var slowIds = new List<string>();
            for (var i = 0; i < LocalWebBridge.MaxConcurrentRpcsPerClient; i++)
                slowIds.Add(await client.SendRpcNoWaitAsync("run.testNode", new { workflow = slowWf, nodeId = "n_npc" }));

            await all8Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var overflowIds = new List<string>();
            for (var i = 0; i < LocalWebBridge.MaxPendingRpcsPerClient + 16; i++)
                overflowIds.Add(await client.SendRpcNoWaitAsync("game.status"));

            // Priority run.stop must bypass saturated slow RPCs and abort the active run immediately.
            var stopRes = await client.RpcAsync("run.stop", timeout: TimeSpan.FromSeconds(5));
            Assert.True(stopRes.GetProperty("ok").GetBoolean());
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            var sawCapError = false;
            foreach (var id in overflowIds.Skip(LocalWebBridge.MaxPendingRpcsPerClient))
            {
                var reply = await client.WaitForRpcReplyAsync(id, TimeSpan.FromSeconds(5));
                if (!reply.GetProperty("ok").GetBoolean() &&
                    reply.TryGetProperty("error", out var errEl) &&
                    (errEl.GetString()?.Contains("Too many concurrent RPC requests in flight.", StringComparison.Ordinal) ?? false))
                {
                    sawCapError = true;
                    break;
                }
            }
            Assert.True(sawCapError, "Expected pending RPC cap overflow error.");
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }
    }

    // E2E-D5-T2-02 (#88)
    [Fact]
    public async Task E2E_D5_T2_02_AbruptDisconnectDuringSlowRpcs_ReleasesClientAndSemaphoreSlots()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client1 = await harness.ConnectClientAsync();

        var entered = 0;
        var all8Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Gateway.InteractOverrideAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref entered) >= LocalWebBridge.MaxConcurrentRpcsPerClient)
                all8Entered.TrySetResult(true);
            await releaseGate.Task.WaitAsync(ct).ConfigureAwait(false);
            return true;
        };

        try
        {
            var slowWf = BuildSlowInteractWorkflow();
            for (var i = 0; i < LocalWebBridge.MaxConcurrentRpcsPerClient; i++)
                _ = await client1.SendRpcNoWaitAsync("run.testNode", new { workflow = slowWf, nodeId = "n_npc" });

            await all8Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client1.Abort();
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        var client2 = await harness.ConnectClientAsync();
        var res = await client2.RpcAsync("game.status");
        Assert.True(res.GetProperty("ok").GetBoolean());
    }

    // E2E-D5-T2-03 (#114)
    [Fact]
    public async Task E2E_D5_T2_03_PipelinedWebSocketUpgradeFrame_ReplayedAndProcessed()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();

        var wsKey = Convert.ToBase64String(Encoding.ASCII.GetBytes("0123456789abcdef"));
        var upgradeReq =
            $"GET /ws?token={harness.Bridge!.SessionToken} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{harness.Bridge.BoundPort}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {wsKey}\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        var headerBytes = Encoding.ASCII.GetBytes(upgradeReq);
        var pipelinedFrame = E2EWebSocketClient.BuildMaskedClientTextFrame("{\"id\":\"p1\",\"method\":\"game.status\",\"params\":{}}");
        var combined = new byte[headerBytes.Length + pipelinedFrame.Length];
        Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
        Buffer.BlockCopy(pipelinedFrame, 0, combined, headerBytes.Length, pipelinedFrame.Length);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", harness.Bridge.BoundPort, cts.Token);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(combined, cts.Token);
        await stream.FlushAsync(cts.Token);

        var (headers, trailing) = await E2EWebSocketClient.ReadHttpHeadersAsync(stream, cts.Token);
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols", headers, StringComparison.Ordinal);

        // Decode frames from trailing + stream until RPC reply p1 arrives.
        var foundReply = false;
        using var buffered = new MemoryStream();
        buffered.Write(trailing, 0, trailing.Length);
        var bufPos = 0;

        async Task ReadBytesExactAsync(byte[] target)
        {
            var offset = 0;
            while (offset < target.Length)
            {
                var available = (int)buffered.Length - bufPos;
                if (available > 0)
                {
                    var take = Math.Min(available, target.Length - offset);
                    Array.Copy(buffered.GetBuffer(), bufPos, target, offset, take);
                    bufPos += take;
                    offset += take;
                    continue;
                }

                var read = await stream.ReadAsync(target.AsMemory(offset), cts.Token);
                if (read == 0)
                    throw new EndOfStreamException("Connection closed before pipelined reply arrived.");
                offset += read;
            }
        }

        while (!foundReply)
        {
            var hdr = new byte[2];
            await ReadBytesExactAsync(hdr);
            var opcode = hdr[0] & 0x0F;
            var len = hdr[1] & 0x7F;
            if (len == 126)
            {
                var ext = new byte[2];
                await ReadBytesExactAsync(ext);
                len = (ext[0] << 8) | ext[1];
            }
            else if (len == 127)
            {
                var ext = new byte[8];
                await ReadBytesExactAsync(ext);
                var longLen = 0L;
                for (var i = 0; i < 8; i++)
                    longLen = (longLen << 8) | ext[i];
                len = checked((int)longLen);
            }

            var payload = new byte[len];
            if (len > 0)
                await ReadBytesExactAsync(payload);

            if (opcode != 0x1)
                continue;

            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == "p1")
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                foundReply = true;
            }
        }

        Assert.True(foundReply);
    }

    // E2E-D5-T2-04 (#88)
    [Fact]
    public async Task E2E_D5_T2_04_PreflightItemLookup_EnforcesConcurrencyCapAndBudget()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        var active = 0;
        var peak = 0;
        harness.GatewayDecorator.SearchItemsOverrideAsync = async (q, _, ct) =>
        {
            var now = Interlocked.Increment(ref active);
            int prev;
            while (now > (prev = Volatile.Read(ref peak)) &&
                   Interlocked.CompareExchange(ref peak, now, prev) != prev)
            {
            }

            try
            {
                if (uint.TryParse(q, out var id) && id <= 4)
                {
                    await Task.Delay(50, ct);
                    return [new ItemSearchEntry(id, $"Item {id}", 1, false)];
                }

                // Remaining items wait on lookupCt until PreflightItemLookupBudget (1.5s) cancels them.
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };

        var wf = new WorkflowGraph
        {
            Id = "d5-item-cap",
            Name = "Item Cap",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                .. Enumerable.Range(1, 8).Select(i => new WorkflowNode
                {
                    Id = $"h_{i}",
                    Type = "game.handOverItem",
                    Label = $"Item {i}",
                    Config = new(StringComparer.Ordinal) { ["itemId"] = WorkflowValue.FromInt(i) }
                })
            ],
            Edges = []
        };

        var res = await client.RpcAsync("workflow.preflightImport", new { input = WorkflowJson.Serialize(wf) }, timeout: TimeSpan.FromSeconds(5));
        Assert.True(res.GetProperty("ok").GetBoolean());
        Assert.True(peak <= LocalWebBridge.PreflightItemLookupConcurrency, $"Peak concurrency {peak} exceeded {LocalWebBridge.PreflightItemLookupConcurrency}.");
        var referenced = res.GetProperty("result").GetProperty("preflight").GetProperty("referencedItems");
        Assert.True(referenced.GetArrayLength() >= 1);
    }

    // E2E-D5-T3-01 (#89, #114)
    [Fact]
    public async Task E2E_D5_T3_01_Rfc6455And9110SecurityRejectionMatrix()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var port = harness.Bridge!.BoundPort;
        var wsKey = Convert.ToBase64String(Encoding.ASCII.GetBytes("abcdef0123456789"));

        // Host mismatch -> 403
        var (hostStatus, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: evil.example:{port}\r\nConnection: close\r\n\r\n");
        Assert.Equal(403, hostStatus);

        // Origin mismatch on WS -> 401
        var (originStatus, _, _) = await harness.SendRawHttpAsync(
            $"GET /ws?token={harness.Bridge.SessionToken} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: https://evil.example\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {wsKey}\r\nSec-WebSocket-Version: 13\r\n\r\n");
        Assert.Equal(401, originStatus);

        // GET + Transfer-Encoding -> 400
        var (teStatus, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        Assert.Equal(400, teStatus);

        // GET + Content-Length: 10 -> 400
        var (clStatus, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 10\r\nConnection: close\r\n\r\n");
        Assert.Equal(400, clStatus);

        // Header CTL byte 0x0B -> 400
        var ctlBytes = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nX-Bad: a{(char)0x0B}b\r\nConnection: close\r\n\r\n");
        var ctlResp = await harness.SendRawBytesAsync(ctlBytes);
        Assert.StartsWith("HTTP/1.1 400", ctlResp, StringComparison.Ordinal);

        // Invalid token + Sec-WebSocket-Version: 8 -> 401 strictly BEFORE 426
        var (authFirstStatus, _, _) = await harness.SendRawHttpAsync(
            $"GET /ws?token=wrong HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {wsKey}\r\nSec-WebSocket-Version: 8\r\n\r\n");
        Assert.Equal(401, authFirstStatus);

        // Valid token + Sec-WebSocket-Version: 8 -> 426 + Sec-WebSocket-Version: 13
        var (verStatus, verHeaders, _) = await harness.SendRawHttpAsync(
            $"GET /ws?token={harness.Bridge.SessionToken} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {wsKey}\r\nSec-WebSocket-Version: 8\r\n\r\n");
        Assert.Equal(426, verStatus);
        Assert.Contains("Sec-WebSocket-Version: 13", verHeaders, StringComparison.OrdinalIgnoreCase);

        // POST / -> 405
        var (postStatus, _, _) = await harness.SendRawHttpAsync($"POST / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        Assert.Equal(405, postStatus);

        // WS payload > 2 MiB -> close 1009 (MessageTooBig)
        using (var bigWs = new ClientWebSocket())
        {
            await bigWs.ConnectAsync(harness.WebSocketUri, CancellationToken.None);
            var oversize = new byte[LocalWebBridge.MaxWebSocketMessageBytes + 1024];
            Array.Fill(oversize, (byte)'a');
            await bigWs.SendAsync(oversize, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            var rx = new byte[4096];
            using var rxCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            WebSocketReceiveResult? closeRes = null;
            try
            {
                while (bigWs.State == WebSocketState.Open)
                {
                    var r = await bigWs.ReceiveAsync(rx, rxCts.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        closeRes = r;
                        break;
                    }
                }
            }
            catch (WebSocketException)
            {
                // Server aborted socket after rejecting oversized payload.
            }

            Assert.True(
                closeRes?.CloseStatus == WebSocketCloseStatus.MessageTooBig || bigWs.CloseStatus == WebSocketCloseStatus.MessageTooBig,
                $"Expected close status 1009 MessageTooBig, got {closeRes?.CloseStatus ?? bigWs.CloseStatus}.");
        }

        // 17th concurrent WS client -> 503
        var clients = new List<E2EWebSocketClient>();
        try
        {
            for (var i = 0; i < LocalWebBridge.MaxWebSocketClients; i++)
                clients.Add(await harness.ConnectClientAsync(drainInitialEvents: false));

            var (wsCapStatus, _, _) = await harness.SendRawHttpAsync(
                $"GET /ws?token={harness.Bridge.SessionToken} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {wsKey}\r\nSec-WebSocket-Version: 13\r\n\r\n");
            Assert.Equal(503, wsCapStatus);
        }
        finally
        {
            foreach (var c in clients)
                await c.DisposeAsync();
        }

        // 33rd concurrent HTTP connection -> 503 + recovery after closing
        var sockets = new List<TcpClient>();
        try
        {
            for (var i = 0; i < LocalWebBridge.MaxConcurrentHttpConnections; i++)
            {
                var s = new TcpClient();
                await s.ConnectAsync("127.0.0.1", port);
                var partial = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n");
                await s.GetStream().WriteAsync(partial);
                sockets.Add(s);
            }

            await Task.Delay(150);

            var (httpCapStatus, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n", timeout: TimeSpan.FromSeconds(3));
            Assert.Equal(503, httpCapStatus);
        }
        finally
        {
            foreach (var s in sockets)
                s.Dispose();
        }

        var recoveredStatus = 0;
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var (status, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
            recoveredStatus = status;
            if (recoveredStatus == 200)
                break;
            await Task.Delay(25);
        }

        Assert.Equal(200, recoveredStatus);
    }

    // E2E-D5-T3-02 (#87)
    [Fact]
    public async Task E2E_D5_T3_02_OutboundPriorityQueue_PreservesRpcRepliesAndTerminalStateUnderLogFlood()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();
        var cursor = client.MarkEventCursor();

        var floodWf = new WorkflowGraph
        {
            Id = "d5-log-flood",
            Name = "Log Flood",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "f", Type = "core.for", Label = "For 250", Config = new(StringComparer.Ordinal) { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(250), ["step"] = WorkflowValue.FromInt(1) } },
                new() { Id = "l", Type = "core.log", Label = "Noise", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("noisy-log-entry") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "l", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "l", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        var runTask = harness.Runner.StartAsync(floodWf, new RunStartOptions());
        var statusReply = await client.RpcAsync("game.status");
        Assert.True(statusReply.GetProperty("ok").GetBoolean());
        await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        var terminal = await client.WaitForEventAsync(
            "run.state",
            static p => p.GetProperty("workflowId").GetString() == "d5-log-flood" && p.GetProperty("status").GetString() == "completed",
            cursor);
        Assert.Equal("completed", terminal.GetProperty("status").GetString());
    }

    // E2E-T4-06 (#74, #87, #88, #89, #109, #114)
    [Fact]
    public async Task E2E_T4_06_LoopbackSecuritySaturationAbortAndElevenEventsJourney()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: true,
            AutoStartTriggerEngine: true,
            GameStatusInterval: TimeSpan.FromMilliseconds(500)));
        await harness.WaitForBackgroundTimersReadyAsync();

        var port = harness.Bridge!.BoundPort;
        var (badHost, _, _) = await harness.SendRawHttpAsync($"GET / HTTP/1.1\r\nHost: bad.host:{port}\r\nConnection: close\r\n\r\n");
        Assert.Equal(403, badHost);

        // Saturate + abort client1, verify client2 recovers and receives RPC + push events.
        var c1 = await harness.ConnectClientAsync();
        var entered = 0;
        var all8 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Gateway.InteractOverrideAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref entered) >= LocalWebBridge.MaxConcurrentRpcsPerClient)
                all8.TrySetResult(true);
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return true;
        };

        try
        {
            var slowWf = BuildSlowInteractWorkflow();
            for (var i = 0; i < LocalWebBridge.MaxConcurrentRpcsPerClient; i++)
                _ = await c1.SendRpcNoWaitAsync("run.testNode", new { workflow = slowWf, nodeId = "n_npc" });
            await all8.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c1.Abort();
        }
        finally
        {
            release.TrySetResult(true);
        }

        var c2 = await harness.ConnectClientAsync();
        var cursor = c2.MarkEventCursor();
        harness.Time.AdvanceMilliseconds(500);
        await c2.WaitForEventAsync("game.status", fromCursor: cursor);
        await c2.RpcAsync("settings.update", new { snapToGrid = true });
        await c2.WaitForEventAsync("settings.changed", static p => p.GetProperty("snapToGrid").GetBoolean(), cursor);
        await c2.RpcAsync("extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true });
        await c2.WaitForEventAsync("extensions.changed", fromCursor: cursor);
    }
}
