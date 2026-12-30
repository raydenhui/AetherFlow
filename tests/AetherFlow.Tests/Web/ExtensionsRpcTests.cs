using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class ExtensionsRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-ext-rpc-{Guid.NewGuid():N}");

    public ExtensionsRpcTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class StubIpcInvoker : IIpcInvoker
    {
        public HashSet<string> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsPluginLoaded(string pluginInternalName) => Loaded.Contains(pluginInternalName);
        public Task<WorkflowValue> InvokeAsync(string gateName, IReadOnlyList<IpcTypedArg> args, string returnType, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult(WorkflowValue.Null);
    }

    private static async Task<ClientWebSocket> ConnectAndDrainInitialFramesAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain initial connect run.state and game.status frames so the client is registered in _clients.
        _ = await ReceiveRawTextAsync(ws);
        _ = await ReceiveRawTextAsync(ws);
        return ws;
    }

    private static async Task<string> ReceiveRawTextAsync(ClientWebSocket ws, CancellationToken ct = default)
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

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<JsonDocument> SendRpcAndBufferEventsAsync(
        ClientWebSocket ws,
        List<(string Event, string RawJson)> bufferedEvents,
        string id,
        string method,
        object? @params = null)
    {
        var req = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(req), WebSocketMessageType.Text, true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveRawTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetString() == id)
                return doc;

            if (doc.RootElement.TryGetProperty("event", out var evProp) && evProp.GetString() is { } evName)
                bufferedEvents.Add((evName, raw));

            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for RPC '{method}' (id={id}).");
    }

    private static async Task<JsonDocument> WaitForEventAsync(
        ClientWebSocket ws,
        List<(string Event, string RawJson)> bufferedEvents,
        string expectedEvent,
        Func<JsonElement, bool>? payloadPredicate = null)
    {
        for (var i = 0; i < bufferedEvents.Count; i++)
        {
            if (bufferedEvents[i].Event != expectedEvent)
                continue;

            var doc = JsonDocument.Parse(bufferedEvents[i].RawJson);
            if (payloadPredicate is null ||
                (doc.RootElement.TryGetProperty("payload", out var payload) && payloadPredicate(payload)))
            {
                bufferedEvents.RemoveAt(i);
                return doc;
            }
            doc.Dispose();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveRawTextAsync(ws, cts.Token);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evProp) &&
                evProp.GetString() is { } evName)
            {
                if (evName == expectedEvent &&
                    (payloadPredicate is null ||
                     (doc.RootElement.TryGetProperty("payload", out var payload) && payloadPredicate(payload))))
                {
                    return doc;
                }

                bufferedEvents.Add((evName, raw));
            }
            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for push event '{expectedEvent}'.");
    }

    [Fact]
    public async Task ExtensionsRpcs_ListReloadAndBroadcastRegistryExpressionAndExtensionsChanged()
    {
        var workflowsDir = Path.Combine(_tempDir, "workflows");
        var packsDir = Path.Combine(_tempDir, "packs");
        Directory.CreateDirectory(packsDir);

        var repo = new WorkflowRepository(workflowsDir);
        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(exprCatalog);
        var ipc = new StubIpcInvoker();
        ipc.Loaded.Add("vnavmesh");

        using var packManager = new DeclarativePackManager(packsDir, registry, stateStore, ipc);
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(
            runner,
            repo,
            registry,
            gw,
            static _ => null,
            expressionCatalog: exprCatalog,
            extensionHost: packManager);
        bridge.Start(0);

        using var ws = await ConnectAndDrainInitialFramesAsync(bridge);
        var bufferedEvents = new List<(string Event, string RawJson)>();

        // 1. Initially empty.
        using (var list0 = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "e1", "extensions.list"))
        {
            Assert.True(list0.RootElement.GetProperty("ok").GetBoolean());
            var result = list0.RootElement.GetProperty("result");
            Assert.Equal(packsDir, result.GetProperty("packsDirectory").GetString());
            Assert.Equal(0, result.GetProperty("extensions").GetArrayLength());
        }

        // 2. Drop vnavmesh.pack.json and invoke extensions.reloadPacks -> returns Active pack + broadcasts all 3 events.
        File.Copy(
            RepoPaths.PathFromRoot("docs", "examples", "packs", "vnavmesh.pack.json"),
            Path.Combine(packsDir, "vnavmesh.pack.json"));

        using (var reloadRes = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "e2", "extensions.reloadPacks"))
        {
            Assert.True(reloadRes.RootElement.GetProperty("ok").GetBoolean());
            var exts = reloadRes.RootElement.GetProperty("result").GetProperty("extensions");
            Assert.Equal(1, exts.GetArrayLength());
            Assert.Equal("vnavmesh", exts[0].GetProperty("id").GetString());
            Assert.Equal("Active", exts[0].GetProperty("status").GetString());
            Assert.Equal(2, exts[0].GetProperty("nodeCount").GetInt32());
        }

        // Verify live schemas and expression catalog RPCs now expose pack.vnavmesh.* and ext.vnavmesh.*.
        using (var schemasRes = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "e3", "registry.getNodeSchemas"))
        {
            var raw = schemasRes.RootElement.GetRawText();
            Assert.Contains("pack.vnavmesh.moveTo", raw, StringComparison.Ordinal);
        }

        using (var catalogRes = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "e4", "expression.getCatalog"))
        {
            var raw = catalogRes.RootElement.GetRawText();
            Assert.Contains("ext.vnavmesh.isReady", raw, StringComparison.Ordinal);
            Assert.Contains("ext.vnavmesh.isMoving", raw, StringComparison.Ordinal);
        }

        // Assert ALL THREE push events individually with payload verification (no OR masking).
        using (var regEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "registry.changed",
            static p => p.ValueKind == JsonValueKind.Array &&
                        p.EnumerateArray().Any(n => n.GetProperty("typeId").GetString() == "pack.vnavmesh.moveTo")))
        {
            Assert.Equal("registry.changed", regEvt.RootElement.GetProperty("event").GetString());
            Assert.Contains(
                regEvt.RootElement.GetProperty("payload").EnumerateArray(),
                n => n.GetProperty("typeId").GetString() == "pack.vnavmesh.moveTo");
        }

        using (var exprEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "expression.catalogChanged",
            static p => p.ValueKind == JsonValueKind.Array &&
                        p.EnumerateArray().Any(s => s.GetProperty("id").GetString() == "ext.vnavmesh.isReady")))
        {
            Assert.Equal("expression.catalogChanged", exprEvt.RootElement.GetProperty("event").GetString());
            var sym = exprEvt.RootElement.GetProperty("payload").EnumerateArray()
                .Single(s => s.GetProperty("id").GetString() == "ext.vnavmesh.isReady");
            Assert.Equal("Extensions", sym.GetProperty("group").GetString());
        }

        using (var extEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "extensions.changed",
            static p => p.TryGetProperty("extensions", out var arr) &&
                        arr.EnumerateArray().Any(e => e.GetProperty("id").GetString() == "vnavmesh")))
        {
            Assert.Equal("extensions.changed", extEvt.RootElement.GetProperty("event").GetString());
            var payload = extEvt.RootElement.GetProperty("payload");
            Assert.Equal(packsDir, payload.GetProperty("packsDirectory").GetString());
            var entry = payload.GetProperty("extensions").EnumerateArray()
                .Single(e => e.GetProperty("id").GetString() == "vnavmesh");
            Assert.Equal("tier1-pack", entry.GetProperty("tier").GetString());
            Assert.Equal("Active", entry.GetProperty("status").GetString());
            Assert.Equal(2, entry.GetProperty("nodeCount").GetInt32());
        }
    }

    private sealed class StubTier3Transport : ITier3AddonTransport
    {
        public HashSet<string> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsPluginLoaded(string pluginInternalName) => Loaded.Contains(pluginInternalName);
        public Task<string> InvokeStartAsync(string ipcPrefix, string execId, string requestJson, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult("""{"status":"completed"}""");
        public Task<string> InvokePollAsync(string ipcPrefix, string execId, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult("""{"status":"completed"}""");
        public Task InvokeCancelAsync(string ipcPrefix, string execId, bool runOnMainThread, CancellationToken ct)
            => Task.CompletedTask;
        public Task<string?> InvokeQueryStateAsync(string ipcPrefix, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task ExtensionsRpcs_CompositeHost_SurfacesTier3AddonsAlongsideTier1PacksAndBroadcastsChanges()
    {
        var workflowsDir = Path.Combine(_tempDir, "workflows-c");
        var packsDir = Path.Combine(_tempDir, "packs-c");
        Directory.CreateDirectory(packsDir);
        File.Copy(
            RepoPaths.PathFromRoot("docs", "examples", "packs", "vnavmesh.pack.json"),
            Path.Combine(packsDir, "vnavmesh.pack.json"));

        var repo = new WorkflowRepository(workflowsDir);
        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(exprCatalog);

        var packIpc = new StubIpcInvoker();
        packIpc.Loaded.Add("vnavmesh");
        var addonTransport = new StubTier3Transport();
        addonTransport.Loaded.Add("Artisan");

        using var packManager = new DeclarativePackManager(packsDir, registry, stateStore, packIpc);
        using var addonManager = new Tier3AddonManager(registry, stateStore, addonTransport);
        using var composite = new CompositeExtensionHost(packManager, addonManager);
        packManager.ReloadPacks();

        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(
            runner,
            repo,
            registry,
            gw,
            static _ => null,
            expressionCatalog: exprCatalog,
            extensionHost: composite);
        bridge.Start(0);

        using var ws = await ConnectAndDrainInitialFramesAsync(bridge);
        var bufferedEvents = new List<(string Event, string RawJson)>();

        // Register a Tier 3 addon live while WebSocket client is connected.
        const string addonManifest = """
            {
              "addonId": "artisan",
              "pluginInternalName": "Artisan",
              "displayName": "Artisan Addon",
              "version": "1.2.0",
              "ipcPrefix": "Artisan.AetherFlow",
              "nodes": [{ "typeId": "ext.artisan.craft", "displayName": "Craft" }],
              "stateNamespace": {
                "namespace": "artisan",
                "label": "Artisan",
                "fields": [{ "key": "isCrafting", "returnType": "bool", "defaultValue": false }]
              }
            }
            """;
        var regReply = addonManager.RegisterAddon(addonManifest);
        using (var regDoc = JsonDocument.Parse(regReply))
            Assert.True(regDoc.RootElement.GetProperty("ok").GetBoolean());

        using (var listRes = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "c1", "extensions.list"))
        {
            Assert.True(listRes.RootElement.GetProperty("ok").GetBoolean());
            var exts = listRes.RootElement.GetProperty("result").GetProperty("extensions").EnumerateArray().ToArray();
            Assert.Equal(2, exts.Length);
            Assert.Contains(exts, e => e.GetProperty("id").GetString() == "vnavmesh" && e.GetProperty("tier").GetString() == "tier1-pack");
            Assert.Contains(exts, e => e.GetProperty("id").GetString() == "artisan" && e.GetProperty("tier").GetString() == "tier3-addon");
        }

        // Assert ALL THREE push events individually for the newly registered Tier 3 addon.
        using (var regEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "registry.changed",
            static p => p.ValueKind == JsonValueKind.Array &&
                        p.EnumerateArray().Any(n => n.GetProperty("typeId").GetString() == "ext.artisan.craft")))
        {
            Assert.Equal("registry.changed", regEvt.RootElement.GetProperty("event").GetString());
            Assert.Contains(
                regEvt.RootElement.GetProperty("payload").EnumerateArray(),
                n => n.GetProperty("typeId").GetString() == "ext.artisan.craft");
        }

        using (var exprEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "expression.catalogChanged",
            static p => p.ValueKind == JsonValueKind.Array &&
                        p.EnumerateArray().Any(s => s.GetProperty("id").GetString() == "ext.artisan.isCrafting")))
        {
            Assert.Equal("expression.catalogChanged", exprEvt.RootElement.GetProperty("event").GetString());
            var sym = exprEvt.RootElement.GetProperty("payload").EnumerateArray()
                .Single(s => s.GetProperty("id").GetString() == "ext.artisan.isCrafting");
            Assert.Equal("Extensions", sym.GetProperty("group").GetString());
        }

        using (var extEvt = await WaitForEventAsync(
            ws,
            bufferedEvents,
            "extensions.changed",
            static p => p.TryGetProperty("extensions", out var arr) &&
                        arr.EnumerateArray().Any(e => e.GetProperty("id").GetString() == "artisan")))
        {
            Assert.Equal("extensions.changed", extEvt.RootElement.GetProperty("event").GetString());
            var entry = extEvt.RootElement.GetProperty("payload").GetProperty("extensions").EnumerateArray()
                .Single(e => e.GetProperty("id").GetString() == "artisan");
            Assert.Equal("tier3-addon", entry.GetProperty("tier").GetString());
            Assert.Equal("Active", entry.GetProperty("status").GetString());
            Assert.Equal(1, entry.GetProperty("nodeCount").GetInt32());
        }

        // Unregister Tier 3 addon -> disappears from extensions.list cleanly while Tier 1 pack stays Active.
        Assert.True(addonManager.UnregisterAddon("artisan"));
        using (var listAfter = await SendRpcAndBufferEventsAsync(ws, bufferedEvents, "c2", "extensions.list"))
        {
            var exts = listAfter.RootElement.GetProperty("result").GetProperty("extensions");
            Assert.Equal(1, exts.GetArrayLength());
            Assert.Equal("vnavmesh", exts[0].GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task SamplePackAndImportRpcs_ListInstallConflictOverwriteAndImportCustomPackOverLoopback()
    {
        var workflowsDir = Path.Combine(_tempDir, "workflows-s");
        var packsDir = Path.Combine(_tempDir, "packs-s");
        Directory.CreateDirectory(packsDir);

        var repo = new WorkflowRepository(workflowsDir);
        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(exprCatalog);
        var ipc = new StubIpcInvoker();
        ipc.Loaded.Add("vnavmesh");
        using var packManager = new DeclarativePackManager(packsDir, registry, stateStore, ipc);
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, expressionCatalog: exprCatalog, extensionHost: packManager);
        bridge.Start(0);

        using var ws = await ConnectAndDrainInitialFramesAsync(bridge);
        var buffered = new List<(string Event, string RawJson)>();

        // 1. listSamplePacks returns vnavmesh and lifestream uninstalled.
        using (var listSamples = await SendRpcAndBufferEventsAsync(ws, buffered, "sp1", "extensions.listSamplePacks"))
        {
            Assert.True(listSamples.RootElement.GetProperty("ok").GetBoolean());
            var samples = listSamples.RootElement.GetProperty("result").GetProperty("samples");
            Assert.Equal(2, samples.GetArrayLength());
            Assert.False(samples[0].GetProperty("installed").GetBoolean());
        }

        // 2. installSamplePack installs vnavmesh and flips installed=true.
        using (var inst = await SendRpcAndBufferEventsAsync(ws, buffered, "sp2", "extensions.installSamplePack", new { packId = "vnavmesh", overwrite = false }))
        {
            Assert.True(inst.RootElement.GetProperty("ok").GetBoolean());
            var res = inst.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("installed").GetBoolean());
            Assert.Equal("vnavmesh.pack.json", res.GetProperty("fileName").GetString());
            Assert.True(res.GetProperty("samples").EnumerateArray().Single(s => s.GetProperty("packId").GetString() == "vnavmesh").GetProperty("installed").GetBoolean());
        }

        // 3. Re-install without overwrite fails cleanly.
        using (var dup = await SendRpcAndBufferEventsAsync(ws, buffered, "sp3", "extensions.installSamplePack", new { packId = "vnavmesh", overwrite = false }))
        {
            Assert.False(dup.RootElement.GetProperty("ok").GetBoolean());
        }

        // 4. Re-install with overwrite succeeds.
        using (var ov = await SendRpcAndBufferEventsAsync(ws, buffered, "sp4", "extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true }))
        {
            Assert.True(ov.RootElement.GetProperty("ok").GetBoolean());
        }

        // 5. importPack rejects invalid manifest cleanly and installs valid custom manifest.
        using (var bad = await SendRpcAndBufferEventsAsync(ws, buffered, "sp5", "extensions.importPack", new { json = """{"packSchemaVersion":1,"packId":"bad"}""" }))
        {
            Assert.False(bad.RootElement.GetProperty("ok").GetBoolean());
        }

        const string customPack = """
            {
              "packSchemaVersion": 1,
              "packId": "rpc_custom",
              "name": "RPC Custom",
              "version": "1.0.0",
              "nodes": [
                {
                  "typeId": "pack.rpc_custom.echo",
                  "displayName": "Echo",
                  "parameters": [],
                  "ipc": { "mode": "call", "gate": "RpcCustom.Echo", "returnType": "void" }
                }
              ]
            }
            """;

        using (var good = await SendRpcAndBufferEventsAsync(ws, buffered, "sp6", "extensions.importPack", new { json = customPack, overwrite = false }))
        {
            Assert.True(good.RootElement.GetProperty("ok").GetBoolean());
            var exts = good.RootElement.GetProperty("result").GetProperty("extensions");
            Assert.Equal(2, exts.GetArrayLength());
            Assert.Contains(exts.EnumerateArray(), e => e.GetProperty("id").GetString() == "rpc_custom");
        }
    }
}
