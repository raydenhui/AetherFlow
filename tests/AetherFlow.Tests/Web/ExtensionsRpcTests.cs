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

    private static async Task<(JsonDocument Response, List<string> SeenEvents)> SendRpcAndCollectEventsAsync(
        ClientWebSocket ws,
        string id,
        string method,
        object? @params = null)
    {
        var req = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(req), WebSocketMessageType.Text, true, CancellationToken.None);

        var seenEvents = new List<string>();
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
                return (doc, seenEvents);

            if (doc.RootElement.TryGetProperty("event", out var evProp) && evProp.GetString() is { } evName)
                seenEvents.Add(evName);

            doc.Dispose();
        }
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

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // 1. Initially empty.
        var (list0, _) = await SendRpcAndCollectEventsAsync(ws, "e1", "extensions.list");
        using (list0)
        {
            Assert.True(list0.RootElement.GetProperty("ok").GetBoolean());
            var result = list0.RootElement.GetProperty("result");
            Assert.Equal(packsDir, result.GetProperty("packsDirectory").GetString());
            Assert.Equal(0, result.GetProperty("extensions").GetArrayLength());
        }

        // 2. Drop vnavmesh.pack.json and invoke extensions.reloadPacks -> returns Active pack + broadcasts events.
        File.Copy(
            RepoPaths.PathFromRoot("docs", "examples", "packs", "vnavmesh.pack.json"),
            Path.Combine(packsDir, "vnavmesh.pack.json"));

        var allEvents = new List<string>();
        var (reloadRes, reloadEvents) = await SendRpcAndCollectEventsAsync(ws, "e2", "extensions.reloadPacks");
        allEvents.AddRange(reloadEvents);
        using (reloadRes)
        {
            Assert.True(reloadRes.RootElement.GetProperty("ok").GetBoolean());
            var exts = reloadRes.RootElement.GetProperty("result").GetProperty("extensions");
            Assert.Equal(1, exts.GetArrayLength());
            Assert.Equal("vnavmesh", exts[0].GetProperty("id").GetString());
            Assert.Equal("Active", exts[0].GetProperty("status").GetString());
            Assert.Equal(2, exts[0].GetProperty("nodeCount").GetInt32());
        }

        // Verify live schemas and expression catalog RPCs now expose pack.vnavmesh.* and ext.vnavmesh.*.
        var (schemasRes, schemasEvents) = await SendRpcAndCollectEventsAsync(ws, "e3", "registry.getNodeSchemas");
        allEvents.AddRange(schemasEvents);
        using (schemasRes)
        {
            var raw = schemasRes.RootElement.GetRawText();
            Assert.Contains("pack.vnavmesh.moveTo", raw, StringComparison.Ordinal);
        }

        var (catalogRes, catalogEvents) = await SendRpcAndCollectEventsAsync(ws, "e4", "expression.getCatalog");
        allEvents.AddRange(catalogEvents);
        using (catalogRes)
        {
            var raw = catalogRes.RootElement.GetRawText();
            Assert.Contains("ext.vnavmesh.isReady", raw, StringComparison.Ordinal);
            Assert.Contains("ext.vnavmesh.isMoving", raw, StringComparison.Ordinal);
        }

        // At least one dynamic update push event fired during reload (registry.changed / expression.catalogChanged / extensions.changed).
        await WaitForAnyEventAsync(ws, allEvents, "registry.changed", "expression.catalogChanged", "extensions.changed");
    }

    private static async Task WaitForAnyEventAsync(ClientWebSocket ws, List<string> alreadySeen, params string[] expectedEvents)
    {
        if (alreadySeen.Any(e => expectedEvents.Contains(e, StringComparer.Ordinal)))
            return;

        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, cts.Token);
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("event", out var evProp) &&
                evProp.GetString() is { } evName)
            {
                alreadySeen.Add(evName);
                if (expectedEvents.Contains(evName, StringComparer.Ordinal))
                    return;
            }
        }

        Assert.Fail($"Expected one of [{string.Join(", ", expectedEvents)}] push events.");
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

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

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

        var (listRes, events) = await SendRpcAndCollectEventsAsync(ws, "c1", "extensions.list");
        using (listRes)
        {
            Assert.True(listRes.RootElement.GetProperty("ok").GetBoolean());
            var exts = listRes.RootElement.GetProperty("result").GetProperty("extensions").EnumerateArray().ToArray();
            Assert.Equal(2, exts.Length);
            Assert.Contains(exts, e => e.GetProperty("id").GetString() == "vnavmesh" && e.GetProperty("tier").GetString() == "tier1-pack");
            Assert.Contains(exts, e => e.GetProperty("id").GetString() == "artisan" && e.GetProperty("tier").GetString() == "tier3-addon");
        }

        await WaitForAnyEventAsync(ws, events, "registry.changed", "expression.catalogChanged", "extensions.changed");

        // Unregister Tier 3 addon -> disappears from extensions.list cleanly while Tier 1 pack stays Active.
        Assert.True(addonManager.UnregisterAddon("artisan"));
        var (listAfter, _) = await SendRpcAndCollectEventsAsync(ws, "c2", "extensions.list");
        using (listAfter)
        {
            var exts = listAfter.RootElement.GetProperty("result").GetProperty("extensions");
            Assert.Equal(1, exts.GetArrayLength());
            Assert.Equal("vnavmesh", exts[0].GetProperty("id").GetString());
        }
    }
}
