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

public sealed class WatchedInventoryRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-inv-rpc-{Guid.NewGuid():N}");

    [Fact]
    public async Task GameSearchItems_ReturnsMatchesByNameIdAndHqOffsetRespectingLimit()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null, settings);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        using (var byName = await RpcAsync(ws, "s1", "game.searchItems", new { query = "Tsai", limit = 5 }))
        {
            Assert.True(byName.RootElement.GetProperty("ok").GetBoolean());
            var arr = byName.RootElement.GetProperty("result");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(36116u, arr[0].GetProperty("itemId").GetUInt32());
            Assert.Equal("Tsai tou Vounou", arr[0].GetProperty("name").GetString());
            Assert.True(arr[0].GetProperty("canBeHq").GetBoolean());
        }

        // HQ offset ID normalizes cleanly to base ID
        using (var byHqId = await RpcAsync(ws, "s2", "game.searchItems", new { query = "1036116", limit = 5 }))
        {
            Assert.True(byHqId.RootElement.GetProperty("ok").GetBoolean());
            var arr = byHqId.RootElement.GetProperty("result");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(36116u, arr[0].GetProperty("itemId").GetUInt32());
        }

        // Limit cap enforced
        using (var capped = await RpcAsync(ws, "s3", "game.searchItems", new { query = "Shard", limit = 1 }))
        {
            Assert.True(capped.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, capped.RootElement.GetProperty("result").GetArrayLength());
        }
    }

    [Fact]
    public async Task GameSetWatchedItems_PersistsNormalizedPinsSyncsSettingsChangedAndUpdatesGameStatus()
    {
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, false, 4);
        gw.SetItemCount(36116, true, 12);
        gw.SetItemCount(2, false, 500);
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null, settings);
        bridge.Start(0);

        using var ws1 = await ConnectAsync(bridge);
        using var ws2 = await ConnectAsync(bridge);

        // Pin HQ-offset ID, duplicate, zero, and unknown ID 999999
        using (var setDoc = await RpcAsync(ws1, "w1", "game.setWatchedItems", new
        {
            pinnedItemIds = new object[] { 1_036_116, 0, 36116, 2, 999_999 }
        }))
        {
            Assert.True(setDoc.RootElement.GetProperty("ok").GetBoolean());
            var pinned = setDoc.RootElement.GetProperty("result").GetProperty("pinnedItemIds")
                .EnumerateArray().Select(e => e.GetUInt32()).ToArray();
            Assert.Equal([36116u, 2u, 999_999u], pinned);
        }

        // Persisted in settings store
        Assert.Equal([36116u, 2u, 999_999u], settings.GetSettings().WatchedItemIds);

        // Second client receives live settings.changed push event with watchedItemIds
        var pushJson = await ReceiveEventAsync(ws2, "settings.changed");
        using (var pushDoc = JsonDocument.Parse(pushJson))
        {
            var pushedIds = pushDoc.RootElement.GetProperty("payload").GetProperty("watchedItemIds")
                .EnumerateArray().Select(e => e.GetUInt32()).ToArray();
            Assert.Equal([36116u, 2u, 999_999u], pushedIds);
        }

        // game.status exposes live Total/NQ/HQ counts and clean fallback name for unknown ID
        using (var statusDoc = await RpcAsync(ws1, "w2", "game.status"))
        {
            var watched = statusDoc.RootElement.GetProperty("result").GetProperty("watchedItems");
            Assert.Equal(3, watched.GetArrayLength());

            Assert.Equal(36116u, watched[0].GetProperty("itemId").GetUInt32());
            Assert.Equal("Tsai tou Vounou", watched[0].GetProperty("name").GetString());
            Assert.Equal(4, watched[0].GetProperty("nqCount").GetInt32());
            Assert.Equal(12, watched[0].GetProperty("hqCount").GetInt32());
            Assert.Equal(16, watched[0].GetProperty("totalCount").GetInt32());
            Assert.True(watched[0].GetProperty("isPinned").GetBoolean());
            Assert.False(watched[0].GetProperty("isAutoDiscovered").GetBoolean());

            Assert.Equal(2u, watched[1].GetProperty("itemId").GetUInt32());
            Assert.Equal(500, watched[1].GetProperty("totalCount").GetInt32());

            Assert.Equal(999_999u, watched[2].GetProperty("itemId").GetUInt32());
            Assert.Equal("Item #999999", watched[2].GetProperty("name").GetString());
        }

        // Missing pinnedItemIds array returns structured RPC error
        using (var errDoc = await RpcAsync(ws1, "w3", "game.setWatchedItems", new { }))
        {
            Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("pinnedItemIds", errDoc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GameWatchWorkflow_AutoDiscoversItemsFromInlineSavedAndClearedWorkflows()
    {
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, true, 9);
        gw.SetItemCount(19904, false, 5);
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { WatchedItemIds = [2u] });
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null, settings);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        // Initial bridge constructor syncs persisted pinned IDs immediately
        Assert.Equal([2u], gw.LastPinnedItemIds);

        // Watch saved starter workflow by ID
        using (var byId = await RpcAsync(ws, "wf1", "game.watchWorkflow", new { id = "starter-leve-turnin" }))
        {
            Assert.True(byId.RootElement.GetProperty("ok").GetBoolean());
            var autoIds = byId.RootElement.GetProperty("result").GetProperty("autoDiscoveredItemIds")
                .EnumerateArray().Select(e => e.GetUInt32()).ToArray();
            Assert.Contains(36116u, autoIds);
        }

        // Watch inline unsaved workflow draft
        var draft = new WorkflowGraph
        {
            Id = "inline-draft",
            Name = "Inline Draft",
            Nodes =
            [
                new WorkflowNode { Id = "n0", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n1",
                    Type = "core.if",
                    Config = { ["condition"] = WorkflowValue.FromString("inventory.count(19904) >= 1 && itemCount(36116, true) >= 3") }
                }
            ]
        };

        using (var inlineDoc = await RpcAsync(ws, "wf2", "game.watchWorkflow", new { workflow = draft }))
        {
            Assert.True(inlineDoc.RootElement.GetProperty("ok").GetBoolean());
            var autoIds = inlineDoc.RootElement.GetProperty("result").GetProperty("autoDiscoveredItemIds")
                .EnumerateArray().Select(e => e.GetUInt32()).ToArray();
            Assert.Equal([19904u, 36116u], autoIds);
        }

        // Pinned item 2 stays first; auto items follow
        Assert.Equal([2u, 19904u, 36116u], gw.LatestSnapshot.WatchedItems.Select(x => x.ItemId).ToArray());

        // Clear auto-discovered workflow while preserving pinned items
        using (var clearDoc = await RpcAsync(ws, "wf3", "game.watchWorkflow", new { workflow = (WorkflowGraph?)null }))
        {
            Assert.True(clearDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Empty(clearDoc.RootElement.GetProperty("result").GetProperty("autoDiscoveredItemIds").EnumerateArray());
        }
        Assert.Equal([2u], gw.LatestSnapshot.WatchedItems.Select(x => x.ItemId).ToArray());

        // Unknown workflow ID returns clean error
        using (var missingDoc = await RpcAsync(ws, "wf4", "game.watchWorkflow", new { id = "does-not-exist" }))
        {
            Assert.False(missingDoc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public void GameStateSnapshotDisconnected_HasEmptyWatchedItems()
    {
        Assert.False(GameStateSnapshot.Disconnected.IsLoggedIn);
        Assert.Empty(GameStateSnapshot.Disconnected.WatchedItems);
    }

    [Fact]
    public void PluginSettingsNormalize_NormalizesAndCapsWatchedItemIdsAt64()
    {
        var rawIds = new List<uint> { 0u, 1_036_116u, 36116u };
        rawIds.AddRange(Enumerable.Range(1, 80).Select(i => (uint)i));

        var normalized = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { WatchedItemIds = rawIds });
        Assert.Equal(PluginSettingsSnapshot.MaxWatchedItems, normalized.WatchedItemIds.Count);
        Assert.Equal(36116u, normalized.WatchedItemIds[0]);
        Assert.DoesNotContain(0u, normalized.WatchedItemIds);
        Assert.Equal(normalized.WatchedItemIds.Count, normalized.WatchedItemIds.Distinct().Count());
    }

    [Fact]
    public void SettingsUpdate_WhenWatchedItemIdsUnchanged_DoesNotRedundantlyResyncGateway()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { WatchedItemIds = [36116u] });
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null, settings);

        var initialCalls = gw.SetWatchedItemsCalls;
        Assert.Equal(1, initialCalls);

        // Updating unrelated settings must not trigger redundant SetWatchedItemIds / Lumina work
        settings.UpdateSettings(new PluginSettingsUpdate { Theme = "light", PauseOnDeath = false });
        Assert.Equal(initialCalls, gw.SetWatchedItemsCalls);

        // Updating WatchedItemIds triggers exactly one resync
        settings.UpdateSettings(new PluginSettingsUpdate { WatchedItemIds = [36116u, 2u] });
        Assert.Equal(initialCalls + 1, gw.SetWatchedItemsCalls);
        Assert.Equal([36116u, 2u], gw.LastPinnedItemIds);
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);
        return ws;
    }

    private static async Task<JsonDocument> RpcAsync(ClientWebSocket ws, string id, string method, object? parameters = null)
    {
        var payload = WorkflowJson.Serialize(new { id, method, @params = parameters ?? new { } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == id)
                return doc;
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for RPC {method}");
    }

    private static async Task<string> ReceiveEventAsync(ClientWebSocket ws, string eventName)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evt) && evt.GetString() == eventName)
                return raw;
        }
        throw new TimeoutException($"Timed out waiting for event '{eventName}'");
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
