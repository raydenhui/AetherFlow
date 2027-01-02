using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class RemotePairingAndScopeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-remote-{Guid.NewGuid():N}");

    private string DevicesFilePath => Path.Combine(_tempDir, "remote-devices.json");

    private static (byte[] Bytes, string ContentType)? ResolveTestAsset(string path)
        => path switch
        {
            "index.html" => (Encoding.UTF8.GetBytes("<h1>Studio</h1>"), "text/html; charset=utf-8"),
            "app.js" => (Encoding.UTF8.GetBytes("// studio app"), "application/javascript; charset=utf-8"),
            "canvas-view.js" => (Encoding.UTF8.GetBytes("// canvas"), "application/javascript; charset=utf-8"),
            "graph-store.js" => (Encoding.UTF8.GetBytes("// store"), "application/javascript; charset=utf-8"),
            "modals-view.js" => (Encoding.UTF8.GetBytes("// modals"), "application/javascript; charset=utf-8"),
            "remote.html" => (Encoding.UTF8.GetBytes("<h1>Remote Runner</h1>"), "text/html; charset=utf-8"),
            "remote.js" => (Encoding.UTF8.GetBytes("// remote app"), "application/javascript; charset=utf-8"),
            "ws-client.js" => (Encoding.UTF8.GetBytes("// ws client"), "application/javascript; charset=utf-8"),
            _ => null
        };

    private sealed class TestFixture : IDisposable
    {
        public required WorkflowRepository Repository { get; init; }
        public required BuiltInNodeRegistry Registry { get; init; }
        public required ExpressionCatalog ExpressionCatalog { get; init; }
        public required FakeGameGateway Gateway { get; init; }
        public required InMemoryPluginSettingsStore Settings { get; init; }
        public required ManualTimeProvider Clock { get; init; }
        public required FakeExtensionHost Extensions { get; init; }
        public required WorkflowRunner Runner { get; init; }
        public required LocalWebBridge Bridge { get; init; }

        public void Dispose()
        {
            Bridge.Dispose();
            Runner.Dispose();
        }
    }

    private sealed class FakeExtensionHost : IExtensionHost
    {
        public string PacksDirectory => string.Empty;
        public event Action? ExtensionsChanged;
        public IReadOnlyList<ExtensionSummary> ListExtensions() => [];
        public IReadOnlyList<ExtensionSummary> ReloadPacks() => [];
        public void RaiseChanged() => ExtensionsChanged?.Invoke();
    }

    private sealed class DummyNodeHandler : INodeHandler
    {
        public string TypeId => "test.dummy";
        public NodeDefinition Definition => new(
            TypeId: TypeId,
            DisplayName: "Dummy",
            Category: "Test",
            Description: "Test node",
            AccentColor: "#888888",
            ExecInputs: [],
            ExecOutputs: [],
            Parameters: []);

        public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
            => Task.FromResult(NodeResult.Next());
    }

    private TestFixture CreateFixture(
        string? remoteDevicesPath = null,
        PluginSettingsSnapshot? initialSettings = null,
        ManualTimeProvider? clock = null)
    {
        Directory.CreateDirectory(_tempDir);
        var time = clock ?? new ManualTimeProvider();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, Gil = 123 } };
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(new WorkflowGraph
        {
            Id = "wf-remote-test",
            Name = "Remote Test Workflow",
            Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
            {
                ["exposedCount"] = new() { Type = "int", Default = WorkflowValue.FromInt(1), Exposed = true, Label = "Count" },
                ["secretInternal"] = new() { Type = "string", Default = WorkflowValue.FromString("keep"), Exposed = false, Label = "Secret" }
            },
            Nodes =
            [
                new WorkflowNode { Id = "start", Type = "core.start" },
                new WorkflowNode { Id = "end", Type = "core.log" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "start", FromPort = "exec.out", ToNode = "end", ToPort = "exec.in" }
            ]
        });

        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var settings = new InMemoryPluginSettingsStore(initialSettings);
        var extensions = new FakeExtensionHost();
        var runner = new WorkflowRunner(registry, gw, time: time);
        var bridge = new LocalWebBridge(
            runner,
            repo,
            registry,
            gw,
            ResolveTestAsset,
            settings: settings,
            expressionCatalog: exprCatalog,
            extensionHost: extensions,
            time: time,
            remoteDevicesPath: remoteDevicesPath);

        bridge.Start(preferredPort: 0);
        Assert.True(bridge.StartLanRemoteForTests(IPAddress.Loopback, 0), bridge.LanLastError);

        return new TestFixture
        {
            Repository = repo,
            Registry = registry,
            ExpressionCatalog = exprCatalog,
            Gateway = gw,
            Settings = settings,
            Clock = time,
            Extensions = extensions,
            Runner = runner,
            Bridge = bridge
        };
    }

    [Fact]
    public void StartLanRemote_RejectsNonPrivateIpv4_AndCreatePairingCodeRequiresRunningListener()
    {
        Directory.CreateDirectory(_tempDir);
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, ResolveTestAsset);
        bridge.Start(preferredPort: 0);

        Assert.Throws<ArgumentException>(() => bridge.StartLanRemote(IPAddress.Any, 0));
        Assert.Throws<ArgumentException>(() => bridge.StartLanRemote(IPAddress.Loopback, 0));
        Assert.Throws<ArgumentException>(() => bridge.StartLanRemote(IPAddress.Parse("8.8.8.8"), 0));
        Assert.Throws<ArgumentException>(() => bridge.StartLanRemote(IPAddress.IPv6Loopback, 0));
        Assert.Throws<ArgumentException>(() => bridge.StartLanRemoteForTests(IPAddress.Any, 0));
        Assert.Throws<ArgumentException>(() => bridge.StartLanRemoteForTests(IPAddress.Parse("8.8.8.8"), 0));
        Assert.Throws<InvalidOperationException>(() => bridge.CreateLanPairingCode());

        Assert.False(bridge.IsLanRemoteRunning);
        Assert.Null(bridge.LanRemoteUrl);
        Assert.Equal($"http://127.0.0.1:{bridge.BoundPort}/remote?token={bridge.SessionToken}", bridge.RemoteLoopbackUrl);
    }

    [Fact]
    public async Task PairingCode_IsSingleUse_ExpiresAfter120s_AndEnforcesLockoutAndMaxDevices()
    {
        using var fx = CreateFixture();
        var port = fx.Bridge.LanBoundPort;

        // 1. Single-use pairing code: first redeem succeeds, second redeem returns 401.
        var (pair1, matrix1) = fx.Bridge.CreateLanPairingCode();
        Assert.True(matrix1.Size >= 21);
        Assert.Contains($"http://127.0.0.1:{port}/remote?pair={pair1.Code}", pair1.Url, StringComparison.Ordinal);

        using (var ws1 = await ConnectLanWithPairingAsync(port, pair1.Code, "Ray Phone"))
        {
            using var pairedDoc = await ReceiveEventAsync(ws1, "remote.paired");
            var payload = pairedDoc.RootElement.GetProperty("payload");
            Assert.Equal("runner", payload.GetProperty("scope").GetString());
            Assert.Equal("Ray Phone", payload.GetProperty("label").GetString());
            Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("deviceToken").GetString()));
            await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        // Reusing the same code must fail with 401.
        var reuseStatus = await SendRawWsUpgradeAsync(port, $"/ws?pair={Uri.EscapeDataString(pair1.Code)}");
        Assert.StartsWith("HTTP/1.1 401", reuseStatus, StringComparison.Ordinal);

        // 2. TTL expiry after 120 seconds using ManualTimeProvider.
        var (expiringPair, _) = fx.Bridge.CreateLanPairingCode();
        fx.Clock.Advance(RemotePairingManager.PairingTtl);
        var expiredStatus = await SendRawWsUpgradeAsync(port, $"/ws?pair={Uri.EscapeDataString(expiringPair.Code)}");
        Assert.StartsWith("HTTP/1.1 401", expiredStatus, StringComparison.Ordinal);

        // 3. 5-strike IP lockout returns 429 Too Many Requests with Retry-After: 60.
        // The 120s clock advance above pruned the earlier reuse failure (idle window is 60s),
        // leaving 1 active failure from the expired code; 4 more bad attempts reach 5.
        for (var i = 0; i < 4; i++)
        {
            var badResp = await SendRawWsUpgradeAsync(port, "/ws?pair=bad-code-attempt");
            Assert.StartsWith("HTTP/1.1 401", badResp, StringComparison.Ordinal);
        }

        var (validDuringLockout, _) = fx.Bridge.CreateLanPairingCode();
        var lockedResp = await SendRawWsUpgradeAsync(port, $"/ws?pair={Uri.EscapeDataString(validDuringLockout.Code)}");
        Assert.StartsWith("HTTP/1.1 429", lockedResp, StringComparison.Ordinal);
        Assert.Contains("Retry-After: 60", lockedResp, StringComparison.OrdinalIgnoreCase);

        // Advance past 60s lockout and verify valid code works again.
        fx.Clock.Advance(RemotePairingManager.LockoutDuration);
        using (var recovered = await ConnectLanWithPairingAsync(port, validDuringLockout.Code, "Phone 2"))
        {
            using var pairedDoc = await ReceiveEventAsync(recovered, "remote.paired");
            Assert.Equal("Phone 2", pairedDoc.RootElement.GetProperty("payload").GetProperty("label").GetString());
            await recovered.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        // 4. Max 8 paired devices (2 already paired above; pair 6 more, closing after each to stay <= MaxLanWebSocketClients).
        for (var idx = 3; idx <= RemotePairingManager.MaxPairedDevices; idx++)
        {
            var (p, _) = fx.Bridge.CreateLanPairingCode();
            using var ws = await ConnectLanWithPairingAsync(port, p.Code, $"Phone {idx}");
            using var _ = await ReceiveEventAsync(ws, "remote.paired");
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        Assert.Equal(RemotePairingManager.MaxPairedDevices, fx.Bridge.GetLanRemoteStatus().Devices.Count);
        var (ninth, _) = fx.Bridge.CreateLanPairingCode();
        var ninthResp = await SendRawWsUpgradeAsync(port, $"/ws?pair={Uri.EscapeDataString(ninth.Code)}");
        Assert.StartsWith("HTTP/1.1 401", ninthResp, StringComparison.Ordinal);
        Assert.Contains("Maximum of 8", ninthResp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PersistentDeviceTokens_ReloadAcrossInstances_AndDisablingPersistenceDeletesFile()
    {
        string deviceId;
        string deviceToken;

        // Instance 1: pair and confirm file contains salted hash, never plaintext token.
        using (var fx1 = CreateFixture(remoteDevicesPath: DevicesFilePath))
        {
            var (pair, _) = fx1.Bridge.CreateLanPairingCode();
            using var ws = await ConnectLanWithPairingAsync(fx1.Bridge.LanBoundPort, pair.Code, "Pocket HUD");
            using var pairedDoc = await ReceiveEventAsync(ws, "remote.paired");
            var p = pairedDoc.RootElement.GetProperty("payload");
            deviceId = p.GetProperty("deviceId").GetString()!;
            deviceToken = p.GetProperty("deviceToken").GetString()!;
            Assert.True(p.GetProperty("persistent").GetBoolean());
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        Assert.True(File.Exists(DevicesFilePath));
        var rawFile = File.ReadAllText(DevicesFilePath);
        Assert.DoesNotContain(deviceToken, rawFile, StringComparison.Ordinal);
        Assert.Contains("saltBase64", rawFile, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tokenHashBase64", rawFile, StringComparison.OrdinalIgnoreCase);

        // Instance 2: reconnect with saved token, then disable persistence while connected.
        using (var fx2 = CreateFixture(remoteDevicesPath: DevicesFilePath))
        {
            using var ws = await ConnectLanWithDeviceTokenAsync(fx2.Bridge.LanBoundPort, deviceToken);
            using var infoReply = await SendRpcAsync(ws, "s-1", "remote.sessionInfo", "{}");
            Assert.True(infoReply.RootElement.GetProperty("ok").GetBoolean());
            var info = infoReply.RootElement.GetProperty("result");
            Assert.Equal("runner", info.GetProperty("scope").GetString());
            Assert.Equal(deviceId, info.GetProperty("deviceId").GetString());
            Assert.Equal("Pocket HUD", info.GetProperty("label").GetString());

            // Disable persistence -> deletes file while keeping active in-memory session alive.
            fx2.Settings.UpdateSettings(new PluginSettingsUpdate { LanRemotePersistPairedDevices = false });
            Assert.False(File.Exists(DevicesFilePath));

            using var stillAlive = await SendRpcAsync(ws, "s-2", "game.status", "{}");
            Assert.True(stillAlive.RootElement.GetProperty("ok").GetBoolean());
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);

            // In-memory reconnect still works while instance 2 is running.
            using var wsReconnect = await ConnectLanWithDeviceTokenAsync(fx2.Bridge.LanBoundPort, deviceToken);
            using var ok = await SendRpcAsync(wsReconnect, "s-3", "game.status", "{}");
            Assert.True(ok.RootElement.GetProperty("ok").GetBoolean());
            await wsReconnect.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        // Instance 3: with persisted file removed, old token is rejected with 401.
        using (var fx3 = CreateFixture(remoteDevicesPath: DevicesFilePath))
        {
            var resp = await SendRawWsUpgradeAsync(fx3.Bridge.LanBoundPort, $"/ws?deviceToken={Uri.EscapeDataString(deviceToken)}");
            Assert.StartsWith("HTTP/1.1 401", resp, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LanHttpSecurity_EnforcesHostOriginCspAssetAllowlist_AndDoesNotBurnPairCode()
    {
        using var fx = CreateFixture();
        var lanPort = fx.Bridge.LanBoundPort;
        var loopbackPort = fx.Bridge.BoundPort;

        // 1. Wrong Host header rejected with 403.
        var badHost = await SendRawHttpGetAsync(lanPort, "/", host: "evil.attacker.example");
        Assert.StartsWith("HTTP/1.1 403", badHost, StringComparison.Ordinal);

        // Wrong port/alias Host header (localhost instead of bound IP) rejected with 403 on LAN.
        var aliasHost = await SendRawHttpGetAsync(lanPort, "/", host: $"localhost:{lanPort}");
        Assert.StartsWith("HTTP/1.1 403", aliasHost, StringComparison.Ordinal);

        // 2. Static asset allowlist on LAN.
        using var http = new HttpClient();
        foreach (var allowed in new[] { "/", "/remote", "/remote.html", "/remote.js", "/ws-client.js" })
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{lanPort}{allowed}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(" ", resp.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains($"ws://127.0.0.1:{lanPort}", csp, StringComparison.Ordinal);
            Assert.DoesNotContain($"ws://localhost:{lanPort}", csp, StringComparison.Ordinal);
            Assert.DoesNotContain($"ws://127.0.0.1:{loopbackPort}", csp, StringComparison.Ordinal);
        }

        foreach (var blocked in new[] { "/index.html", "/app.js", "/canvas-view.js", "/graph-store.js", "/modals-view.js" })
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{lanPort}{blocked}");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Loopback /remote?token=... serves remote.html.
        using (var loopbackRemote = await http.GetAsync(fx.Bridge.RemoteLoopbackUrl))
        {
            Assert.Equal(HttpStatusCode.OK, loopbackRemote.StatusCode);
            var body = await loopbackRemote.Content.ReadAsStringAsync();
            Assert.Contains("Remote Runner", body, StringComparison.Ordinal);
        }

        // 3. Bad Origin and malformed upgrade headers must return 401/400 WITHOUT burning the pairing code.
        var (pair, _) = fx.Bridge.CreateLanPairingCode();
        var badOriginResp = await SendRawWsUpgradeAsync(lanPort, $"/ws?pair={Uri.EscapeDataString(pair.Code)}", origin: "https://evil.example");
        Assert.StartsWith("HTTP/1.1 401", badOriginResp, StringComparison.Ordinal);

        var badUpgradeResp = await SendRawHttpGetAsync(lanPort, $"/ws?pair={Uri.EscapeDataString(pair.Code)}", host: $"127.0.0.1:{lanPort}");
        Assert.StartsWith("HTTP/1.1 400", badUpgradeResp, StringComparison.Ordinal);

        using var ws = await ConnectLanWithPairingAsync(lanPort, pair.Code, "After Bad Origin");
        using var paired = await ReceiveEventAsync(ws, "remote.paired");
        Assert.Equal("After Bad Origin", paired.RootElement.GetProperty("payload").GetProperty("label").GetString());
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task CrossListenerTokens_AreStrictlyIsolated_AndMaxLanWsClientsEnforced()
    {
        using var fx = CreateFixture();
        var lanPort = fx.Bridge.LanBoundPort;
        var loopbackPort = fx.Bridge.BoundPort;

        // Pair a valid LAN device and obtain its token.
        var (pair, _) = fx.Bridge.CreateLanPairingCode();
        string deviceToken;
        using (var ws = await ConnectLanWithPairingAsync(lanPort, pair.Code, "Token Check"))
        {
            using var paired = await ReceiveEventAsync(ws, "remote.paired");
            deviceToken = paired.RootElement.GetProperty("payload").GetProperty("deviceToken").GetString()!;
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        // Studio SessionToken rejected on LAN (both alone and combined with valid deviceToken).
        var studioOnLan = await SendRawWsUpgradeAsync(lanPort, $"/ws?token={Uri.EscapeDataString(fx.Bridge.SessionToken)}");
        Assert.StartsWith("HTTP/1.1 401", studioOnLan, StringComparison.Ordinal);
        var mixedOnLan = await SendRawWsUpgradeAsync(lanPort, $"/ws?token={Uri.EscapeDataString(fx.Bridge.SessionToken)}&deviceToken={Uri.EscapeDataString(deviceToken)}");
        Assert.StartsWith("HTTP/1.1 401", mixedOnLan, StringComparison.Ordinal);

        // LAN deviceToken and pairing code rejected on loopback.
        var lanTokenOnLoopback = await SendRawWsUpgradeAsync(loopbackPort, $"/ws?deviceToken={Uri.EscapeDataString(deviceToken)}");
        Assert.StartsWith("HTTP/1.1 401", lanTokenOnLoopback, StringComparison.Ordinal);
        var (pair2, _) = fx.Bridge.CreateLanPairingCode();
        var pairOnLoopback = await SendRawWsUpgradeAsync(loopbackPort, $"/ws?pair={Uri.EscapeDataString(pair2.Code)}");
        Assert.StartsWith("HTTP/1.1 401", pairOnLoopback, StringComparison.Ordinal);

        // MaxLanWebSocketClients = 4: 5th concurrent client gets 503 without burning its pairing code.
        var openClients = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < LocalWebBridge.MaxLanWebSocketClients; i++)
            {
                var (p, _) = fx.Bridge.CreateLanPairingCode();
                var c = await ConnectLanWithPairingAsync(lanPort, p.Code, $"Client {i + 1}");
                using var _ = await ReceiveEventAsync(c, "remote.paired");
                openClients.Add(c);
            }

            var (fifthPair, _) = fx.Bridge.CreateLanPairingCode();
            var fullResp = await SendRawWsUpgradeAsync(lanPort, $"/ws?pair={Uri.EscapeDataString(fifthPair.Code)}");
            Assert.StartsWith("HTTP/1.1 503", fullResp, StringComparison.Ordinal);

            // Free 1 slot -> fifthPair is still valid!
            await openClients[0].CloseAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None);
            openClients[0].Dispose();
            openClients.RemoveAt(0);

            await WaitUntilAsync(() => fx.Bridge.GetLanRemoteStatus().Devices.Count(d => d.IsConnected) == LocalWebBridge.MaxLanWebSocketClients - 1);

            using var fifthWs = await ConnectLanWithPairingAsync(lanPort, fifthPair.Code, "Client 5");
            using var fifthPaired = await ReceiveEventAsync(fifthWs, "remote.paired");
            Assert.Equal("Client 5", fifthPaired.RootElement.GetProperty("payload").GetProperty("label").GetString());
            await fifthWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }
        finally
        {
            foreach (var c in openClients)
                c.Dispose();
        }
    }

    [Fact]
    public async Task RpcScopeMatrix_RespectsArmingAndDebugFlags_AndSafetyBrakeAlwaysAllowed()
    {
        var restrictedSettings = PluginSettingsSnapshot.Default with
        {
            LanRemoteAllowTriggerArming = false,
            LanRemoteAllowDebugStep = false
        };
        using var fx = CreateFixture(initialSettings: restrictedSettings);

        var (pair, _) = fx.Bridge.CreateLanPairingCode();
        using var ws = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, pair.Code, "Scoped Phone");
        using var paired = await ReceiveEventAsync(ws, "remote.paired");

        // Start a paused run directly so run.stop exercises the active-run stop reason.
        var savedWf = fx.Repository.Get("wf-remote-test")!;
        _ = fx.Runner.StartAsync(savedWf, new RunStartOptions(StartPaused: true));
        await WaitUntilAsync(() => fx.Runner.LatestSnapshot.Status == RunStatus.Paused);

        // Always-allowed methods succeed (run.stop runs before run.resume so the paused workflow aborts cleanly).
        foreach (var (method, paramsJson) in new (string, string)[]
        {
            ("workflow.list", "{}"),
            ("workflow.get", """{"id":"wf-remote-test"}"""),
            ("run.pause", "{}"),
            ("run.stop", "{}"),
            ("run.resume", "{}"),
            ("run.logs", "{}"),
            ("run.history", "{}"),
            ("history.list", "{}"),
            ("game.status", "{}"),
            ("triggers.status", "{}"),
            ("i18n.getBundle", "{}"),
            ("remote.sessionInfo", "{}")
        })
        {
            using var reply = await SendRpcAsync(ws, $"ok-{method}", method, paramsJson);
            Assert.True(reply.RootElement.GetProperty("ok").GetBoolean(), $"Expected '{method}' allowed, got: {reply.RootElement.GetRawText()}");
        }

        await WaitUntilAsync(() => fx.Runner.LatestSnapshot.Status == RunStatus.Aborted);
        Assert.Contains("Stopped from LAN Remote", fx.Runner.LatestSnapshot.StatusReason ?? string.Empty, StringComparison.Ordinal);

        // Safety brake: triggers.setArmed(false) stays allowed when LanRemoteAllowTriggerArming == false.
        using (var disarm = await SendRpcAsync(ws, "disarm", "triggers.setArmed", """{"armed":false}"""))
        {
            Assert.True(disarm.RootElement.GetProperty("ok").GetBoolean());
        }

        // Denied when flags are false: arming true, missing armed, workflow triggers toggle, debug step, and studio-only methods.
        foreach (var (method, paramsJson) in new (string, string)[]
        {
            ("triggers.setArmed", """{"armed":true}"""),
            ("triggers.setArmed", "{}"),
            ("triggers.setWorkflowEnabled", """{"workflowId":"wf-remote-test","enabled":true}"""),
            ("run.step", "{}"),
            ("run.stepInto", "{}"),
            ("run.stepOut", "{}"),
            ("debug.setBreakpoints", """{"nodeIds":["start"]}"""),
            ("workflow.save", """{"workflow":{}}"""),
            ("workflow.delete", """{"id":"wf-remote-test"}"""),
            ("workflow.import", """{"json":"{}"}"""),
            ("workflow.export", """{"id":"wf-remote-test"}"""),
            ("settings.get", "{}"),
            ("settings.update", """{"theme":"light"}"""),
            ("settings.reset", "{}"),
            ("remote.status", "{}"),
            ("remote.listInterfaces", "{}"),
            ("remote.createPairingCode", "{}"),
            ("remote.renameDevice", """{"deviceId":"x","label":"y"}"""),
            ("remote.revokeDevice", """{"deviceId":"x"}"""),
            ("remote.revokeAll", "{}"),
            ("extensions.list", "{}"),
            ("extensions.importPack", """{"json":"{}"}"""),
            ("capture.targetNpc", "{}"),
            ("expression.eval", """{"expression":"1+1"}"""),
            ("logs.clear", "{}"),
            ("history.delete", """{"runId":"r1"}"""),
            ("history.clear", "{}"),
            ("run.testNode", """{"id":"wf-remote-test","nodeId":"start"}"""),
            ("game.searchItems", """{"query":"fire"}"""),
            ("game.setWatchedItems", """{"pinnedItemIds":[]}""")
        })
        {
            using var reply = await SendRpcAsync(ws, $"deny-{method}", method, paramsJson);
            Assert.False(reply.RootElement.GetProperty("ok").GetBoolean(), $"Expected '{method}' forbidden.");
            Assert.Equal("Forbidden for Remote Runner scope.", reply.RootElement.GetProperty("error").GetString());
        }

        // Flip both flags to true -> trigger arming and debug step methods now succeed, studio-only stays forbidden.
        fx.Settings.UpdateSettings(new PluginSettingsUpdate
        {
            LanRemoteAllowTriggerArming = true,
            LanRemoteAllowDebugStep = true
        });

        foreach (var (method, paramsJson) in new (string, string)[]
        {
            ("triggers.setArmed", """{"armed":true}"""),
            ("triggers.setWorkflowEnabled", """{"workflowId":"wf-remote-test","enabled":false}"""),
            ("run.step", "{}"),
            ("run.stepInto", "{}"),
            ("run.stepOut", "{}"),
            ("debug.setBreakpoints", """{"nodeIds":["start"]}""")
        })
        {
            using var reply = await SendRpcAsync(ws, $"allow-{method}", method, paramsJson);
            Assert.True(reply.RootElement.GetProperty("ok").GetBoolean(), $"Expected '{method}' allowed with flags true, got: {reply.RootElement.GetRawText()}");
        }

        using (var stillDenied = await SendRpcAsync(ws, "still-deny", "settings.get", "{}"))
        {
            Assert.False(stillDenied.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("Forbidden for Remote Runner scope.", stillDenied.RootElement.GetProperty("error").GetString());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task RunStart_EnforcesSavedWorkflowExposedVariablesAndDebugFlagOnRemoteRunner()
    {
        var settings = PluginSettingsSnapshot.Default with { LanRemoteAllowDebugStep = false };
        using var fx = CreateFixture(initialSettings: settings);
        var (pair, _) = fx.Bridge.CreateLanPairingCode();
        using var ws = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, pair.Code, "Runner");
        using var _ = await ReceiveEventAsync(ws, "remote.paired");

        // Reject inline workflow.
        using (var r = await SendRpcAsync(ws, "rs-1", "run.start", """{"workflow":{"id":"inline","name":"Inline","nodes":[],"edges":[]}}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());

        // Reject seededNodeOutputs.
        using (var r = await SendRpcAsync(ws, "rs-2", "run.start", """{"id":"wf-remote-test","seededNodeOutputs":{"start":{"x":1}}}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());

        // Reject unexposed variable.
        using (var r = await SendRpcAsync(ws, "rs-3", "run.start", """{"id":"wf-remote-test","variables":{"secretInternal":"hack"}}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());

        // Reject unknown variable.
        using (var r = await SendRpcAsync(ws, "rs-4", "run.start", """{"id":"wf-remote-test","variables":{"doesNotExist":42}}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());

        // Reject startPaused and startFromNodeId when debug step is disabled.
        using (var r = await SendRpcAsync(ws, "rs-5", "run.start", """{"id":"wf-remote-test","startPaused":true}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());
        using (var r = await SendRpcAsync(ws, "rs-6", "run.start", """{"id":"wf-remote-test","startFromNodeId":"end"}"""))
            Assert.False(r.RootElement.GetProperty("ok").GetBoolean());

        // Accept saved id + exposed variable override + dryRun.
        using (var r = await SendRpcAsync(ws, "rs-ok", "run.start", """{"id":"wf-remote-test","dryRun":true,"variables":{"exposedCount":7}}"""))
        {
            Assert.True(r.RootElement.GetProperty("ok").GetBoolean(), r.RootElement.GetRawText());
            Assert.True(r.RootElement.GetProperty("result").GetProperty("started").GetBoolean());
            Assert.True(r.RootElement.GetProperty("result").GetProperty("dryRun").GetBoolean());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task BroadcastFiltering_SuppressesStudioOnlyEventsOnRemoteRunner()
    {
        using var fx = CreateFixture();

        using var studioWs = new ClientWebSocket();
        studioWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{fx.Bridge.BoundPort}");
        await studioWs.ConnectAsync(new Uri($"ws://127.0.0.1:{fx.Bridge.BoundPort}/ws?token={fx.Bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveEventAsync(studioWs, "run.state");
        _ = await ReceiveEventAsync(studioWs, "game.status");

        var (pair, _) = fx.Bridge.CreateLanPairingCode();
        using var remoteWs = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, pair.Code, "Filter Phone");
        using var paired = await ReceiveEventAsync(remoteWs, "remote.paired");
        var deviceId = paired.RootElement.GetProperty("payload").GetProperty("deviceId").GetString()!;
        _ = await ReceiveEventAsync(remoteWs, "run.state");
        _ = await ReceiveEventAsync(remoteWs, "game.status");

        // Trigger all 5 Studio-only events, then push a fenced game.status event.
        fx.Settings.UpdateSettings(new PluginSettingsUpdate { Theme = "light" });
        fx.Registry.Register(new DummyNodeHandler());
        fx.ExpressionCatalog.RegisterExtensionSymbols("test", []);
        fx.Extensions.RaiseChanged();
        Assert.NotNull(fx.Bridge.RenameLanDevice(deviceId, "Renamed Phone"));
        fx.Gateway.LatestSnapshot = fx.Gateway.LatestSnapshot with { Gil = 9999 };
        fx.Bridge.BroadcastGameStatus(fx.Gateway.LatestSnapshot);

        var forbidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "settings.changed",
            "registry.changed",
            "expression.catalogChanged",
            "extensions.changed",
            "remote.devicesChanged"
        };

        // LocalStudio MUST receive all 5 events (ignore interleaved game.status frames).
        var studioSeen = new HashSet<string>(StringComparer.Ordinal);
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!forbidden.IsSubsetOf(studioSeen))
            {
                using var doc = JsonDocument.Parse(await ReceiveTextAsync(studioWs, cts.Token));
                if (doc.RootElement.TryGetProperty("event", out var e))
                    studioSeen.Add(e.GetString()!);
            }
        }

        // RemoteRunner MUST reach the fenced game.status (gil=9999) without seeing any forbidden event.
        var sawFence = false;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!sawFence)
            {
                using var doc = JsonDocument.Parse(await ReceiveTextAsync(remoteWs, cts.Token));
                if (!doc.RootElement.TryGetProperty("event", out var e))
                    continue;
                var name = e.GetString()!;
                Assert.DoesNotContain(name, forbidden);
                if (name == "game.status" && doc.RootElement.GetProperty("payload").GetProperty("gil").GetInt32() == 9999)
                    sawFence = true;
            }
        }

        await remoteWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        await studioWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task Rename_LiveRevokeWith4001_RevokeAll_AndStopLanRemote_IsolateStudio()
    {
        using var fx = CreateFixture();

        using var studioWs = new ClientWebSocket();
        studioWs.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{fx.Bridge.BoundPort}");
        await studioWs.ConnectAsync(new Uri($"ws://127.0.0.1:{fx.Bridge.BoundPort}/ws?token={fx.Bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveEventAsync(studioWs, "run.state");
        _ = await ReceiveEventAsync(studioWs, "game.status");

        // Pair device 1 and rename it.
        var (p1, _) = fx.Bridge.CreateLanPairingCode();
        using var ws1 = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, p1.Code, "Phone One");
        using var paired1 = await ReceiveEventAsync(ws1, "remote.paired");
        var id1 = paired1.RootElement.GetProperty("payload").GetProperty("deviceId").GetString()!;
        var token1 = paired1.RootElement.GetProperty("payload").GetProperty("deviceToken").GetString()!;

        var renamed = fx.Bridge.RenameLanDevice(id1, "Raid iPad");
        Assert.NotNull(renamed);
        Assert.Equal("Raid iPad", renamed!.Label);

        // Live revoke sends unicast remote.revoked + WS close status 4001 + rejects reconnect with 401.
        Assert.True(fx.Bridge.RevokeLanDevice(id1));
        var (revokedEvt, closeStatus) = await ReceiveUntilCloseAsync(ws1);
        Assert.NotNull(revokedEvt);
        Assert.Equal(id1, revokedEvt!.RootElement.GetProperty("payload").GetProperty("deviceId").GetString());
        Assert.Equal("Device revoked", revokedEvt.RootElement.GetProperty("payload").GetProperty("reason").GetString());
        revokedEvt.Dispose();
        Assert.Equal(LocalWebBridge.RevokedCloseStatus, closeStatus);

        var reconnectAfterRevoke = await SendRawWsUpgradeAsync(fx.Bridge.LanBoundPort, $"/ws?deviceToken={Uri.EscapeDataString(token1)}");
        Assert.StartsWith("HTTP/1.1 401", reconnectAfterRevoke, StringComparison.Ordinal);

        // RevokeAll closes multiple remote clients with 4001 while keeping studio alive.
        var (p2, _) = fx.Bridge.CreateLanPairingCode();
        using var ws2 = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, p2.Code, "Phone Two");
        using var _2 = await ReceiveEventAsync(ws2, "remote.paired");
        var (p3, _) = fx.Bridge.CreateLanPairingCode();
        using var ws3 = await ConnectLanWithPairingAsync(fx.Bridge.LanBoundPort, p3.Code, "Phone Three");
        using var _3 = await ReceiveEventAsync(ws3, "remote.paired");

        Assert.Equal(2, fx.Bridge.RevokeAllLanDevices());
        var (rev2, close2) = await ReceiveUntilCloseAsync(ws2);
        var (rev3, close3) = await ReceiveUntilCloseAsync(ws3);
        Assert.NotNull(rev2);
        Assert.NotNull(rev3);
        rev2!.Dispose();
        rev3!.Dispose();
        Assert.Equal(LocalWebBridge.RevokedCloseStatus, close2);
        Assert.Equal(LocalWebBridge.RevokedCloseStatus, close3);

        // StopLanRemote leaves Studio alive and serving RPCs.
        fx.Bridge.StopLanRemote();
        Assert.False(fx.Bridge.IsLanRemoteRunning);
        using var studioStatus = await SendRpcAsync(studioWs, "st-1", "remote.status", "{}");
        Assert.True(studioStatus.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(studioStatus.RootElement.GetProperty("result").GetProperty("isRunning").GetBoolean());

        await studioWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    private static async Task<ClientWebSocket> ConnectLanWithPairingAsync(int port, string code, string label)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
        var uri = new Uri($"ws://127.0.0.1:{port}/ws?pair={Uri.EscapeDataString(code)}&label={Uri.EscapeDataString(label)}");
        await ws.ConnectAsync(uri, CancellationToken.None);
        return ws;
    }

    private static async Task<ClientWebSocket> ConnectLanWithDeviceTokenAsync(int port, string deviceToken)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
        var uri = new Uri($"ws://127.0.0.1:{port}/ws?deviceToken={Uri.EscapeDataString(deviceToken)}");
        await ws.ConnectAsync(uri, CancellationToken.None);
        return ws;
    }

    private static async Task<string> SendRawHttpGetAsync(int port, string target, string host)
    {
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var req = $"GET {target} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
        return await ReadHttpResponseAsync(stream);
    }

    private static async Task<string> SendRawWsUpgradeAsync(int port, string target, string? origin = null)
    {
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var originLine = origin is null ? $"Origin: http://127.0.0.1:{port}\r\n" : $"Origin: {origin}\r\n";
        var req =
            $"GET {target} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            originLine +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
        return await ReadHttpResponseAsync(stream);
    }

    private static async Task<string> ReadHttpResponseAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ms = new MemoryStream();
        var buf = new byte[2048];
        while (true)
        {
            var n = await stream.ReadAsync(buf, cts.Token);
            if (n == 0)
                break;
            ms.Write(buf, 0, n);
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (text.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) &&
                text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return text;
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<JsonDocument> SendRpcAsync(ClientWebSocket ws, string id, string method, string paramsJson)
    {
        var payload = Encoding.UTF8.GetBytes($"{{\"id\":\"{id}\",\"method\":\"{method}\",\"params\":{paramsJson}}}");
        await ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var raw = await ReceiveTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == id)
                return doc;
            doc.Dispose();
        }
    }

    private static async Task<JsonDocument> ReceiveEventAsync(ClientWebSocket ws, string eventName)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var raw = await ReceiveTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evt) && evt.GetString() == eventName)
                return doc;
            doc.Dispose();
        }
    }

    private static async Task<(JsonDocument? RevokedEvent, WebSocketCloseStatus? CloseStatus)> ReceiveUntilCloseAsync(ClientWebSocket ws)
    {
        JsonDocument? revoked = null;
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, cts.Token);
                if (res.MessageType == WebSocketMessageType.Close)
                    return (revoked, res.CloseStatus);
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            if (res.MessageType == WebSocketMessageType.Text)
            {
                var doc = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
                if (doc.RootElement.TryGetProperty("event", out var evt) && evt.GetString() == "remote.revoked")
                    revoked = doc;
                else
                    doc.Dispose();
            }
        }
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

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
