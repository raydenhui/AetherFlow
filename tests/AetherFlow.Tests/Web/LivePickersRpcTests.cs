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

public sealed class LivePickersRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-pickers-rpc-{Guid.NewGuid():N}");

    [Fact]
    public void NodeSchemas_ExposeMenuPickerAndLevePickerAndParseLeveIdAsInt()
    {
        var registry = new BuiltInNodeRegistry();

        Assert.True(registry.TryGet("game.selectMenu", out var menuHandler));
        var patternParam = Assert.Single(menuHandler!.Definition.Parameters, p => p.Key == "textPattern");
        Assert.Equal(ParameterFieldType.MenuPicker, patternParam.FieldType);

        Assert.True(registry.TryGet("game.leveAction", out var leveHandler));
        var leveIdParam = Assert.Single(leveHandler!.Definition.Parameters, p => p.Key == "leveId");
        Assert.Equal(ParameterFieldType.LevePicker, leveIdParam.FieldType);

        Assert.Equal(WorkflowValue.FromInt(1658), WorkflowGraphEditor.ParseParameterInput("1658", ParameterFieldType.LevePicker));
        Assert.Equal(WorkflowValue.FromString("{{ vars.leveId }}"), WorkflowGraphEditor.ParseParameterInput("{{ vars.leveId }}", ParameterFieldType.LevePicker));
        Assert.Equal(WorkflowValue.FromString("製作委託 \\(HQ\\)"), WorkflowGraphEditor.ParseParameterInput("製作委託 \\(HQ\\)", ParameterFieldType.MenuPicker));
    }

    [Fact]
    public async Task CaptureRpcs_ReturnLiveMenuLevesAndInventoryItemsOverLoopbackWebSocket()
    {
        var gw = new FakeGameGateway
        {
            OpenMenu = new CapturedMenuInfo("SelectIconString",
            [
                new CapturedMenuEntry(0, "製作委託 (HQ) [1]"),
                new CapturedMenuEntry(1, "Turn in Levequest")
            ])
        };
        gw.OpenLeves.AddRange([
            new CapturedLeveEntry(1658, "The Mountain Steeped", IsAccepted: false, ClassJobLevel: 88),
            new CapturedLeveEntry(1659, "高山茶的委託", IsAccepted: true, ClassJobLevel: 88)
        ]);
        gw.SetItemCount(1_036_116, true, 12);
        gw.SetItemCount(36116, false, 4);
        gw.SetItemCount(2, false, 500);

        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        // capture.openMenu
        using (var menuDoc = await RpcAsync(ws, "m1", "capture.openMenu"))
        {
            Assert.True(menuDoc.RootElement.GetProperty("ok").GetBoolean());
            var result = menuDoc.RootElement.GetProperty("result");
            Assert.Equal("SelectIconString", result.GetProperty("addonName").GetString());
            var entries = result.GetProperty("entries");
            Assert.Equal(2, entries.GetArrayLength());
            Assert.Equal("製作委託 (HQ) [1]", entries[0].GetProperty("text").GetString());
            Assert.Equal(1, entries[1].GetProperty("index").GetInt32());
        }

        // capture.openMenu when no menu is open returns null (omitted by WhenWritingNull)
        gw.OpenMenu = null;
        using (var emptyMenuDoc = await RpcAsync(ws, "m2", "capture.openMenu"))
        {
            Assert.True(emptyMenuDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(
                !emptyMenuDoc.RootElement.TryGetProperty("result", out var emptyRes) ||
                emptyRes.ValueKind == JsonValueKind.Null);
        }

        // capture.openLeves
        using (var leveDoc = await RpcAsync(ws, "l1", "capture.openLeves"))
        {
            Assert.True(leveDoc.RootElement.GetProperty("ok").GetBoolean());
            var arr = leveDoc.RootElement.GetProperty("result");
            Assert.Equal(2, arr.GetArrayLength());
            Assert.Equal(1658u, arr[0].GetProperty("leveId").GetUInt32());
            Assert.Equal("The Mountain Steeped", arr[0].GetProperty("title").GetString());
            Assert.False(arr[0].GetProperty("isAccepted").GetBoolean());
            Assert.Equal(88, arr[0].GetProperty("classJobLevel").GetInt32());
            Assert.True(arr[1].GetProperty("isAccepted").GetBoolean());
        }

        // capture.inventoryItems normalizes HQ offset (1036116 -> 36116) and aggregates NQ + HQ
        using (var invDoc = await RpcAsync(ws, "i1", "capture.inventoryItems"))
        {
            Assert.True(invDoc.RootElement.GetProperty("ok").GetBoolean());
            var arr = invDoc.RootElement.GetProperty("result");
            Assert.Equal(2, arr.GetArrayLength());

            var tsai = arr.EnumerateArray().Single(e => e.GetProperty("itemId").GetUInt32() == 36116u);
            Assert.Equal("Tsai tou Vounou", tsai.GetProperty("name").GetString());
            Assert.Equal(4, tsai.GetProperty("nqCount").GetInt32());
            Assert.Equal(12, tsai.GetProperty("hqCount").GetInt32());
            Assert.True(tsai.GetProperty("canBeHq").GetBoolean());
        }
    }

    [Fact]
    public void LeveActionTryMatchOpenLeveId_MatchesOpenByCaseInsensitiveAndCjkSubstringAndSkipsAccepted()
    {
        var leves = new List<CapturedLeveEntry>
        {
            new(1600, "Already Accepted Tea", IsAccepted: true, ClassJobLevel: 88),
            new(1658, "The Mountain Steeped", IsAccepted: false, ClassJobLevel: 88),
            new(1659, "高山茶の納品委託", IsAccepted: false, ClassJobLevel: 88)
        };

        Assert.True(LeveActionNodeHandler.TryMatchOpenLeveId(leves, "mountain", out var enId));
        Assert.Equal(1658u, enId);

        Assert.True(LeveActionNodeHandler.TryMatchOpenLeveId(leves, "高山茶", out var cjkId));
        Assert.Equal(1659u, cjkId);

        // Must skip accepted-only entries
        Assert.False(LeveActionNodeHandler.TryMatchOpenLeveId(leves, "Already Accepted", out var accId));
        Assert.Equal(0u, accId);

        // Must return false when unmatched or blank
        Assert.False(LeveActionNodeHandler.TryMatchOpenLeveId(leves, "Nonexistent Leve", out _));
        Assert.False(LeveActionNodeHandler.TryMatchOpenLeveId(leves, "   ", out _));
    }

    [Fact]
    public async Task LeveActionNodeHandler_WhenLeveIdZeroAndTitleContains_AcceptsMatchedAndFaultsWhenUnmatched()
    {
        var gw = new FakeGameGateway { EnforceLeveTitleMatch = true };
        gw.OpenAddon("GuildLeve");
        gw.OpenLeves.Add(new CapturedLeveEntry(1658, "The Mountain Steeped", IsAccepted: false, ClassJobLevel: 88));

        var time = new ManualTimeProvider();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, time: time);

        // Matching titleContains succeeds and accepts matched ID 1658
        var matchingWf = new WorkflowGraph
        {
            Id = "leve-title-match",
            Name = "Leve Title Match",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "a",
                    Type = "game.leveAction",
                    Config =
                    {
                        ["leveId"] = WorkflowValue.FromInt(0),
                        ["titleContains"] = WorkflowValue.FromString("mountain steeped"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "a", ToPort = "exec.in" }]
        };

        await runner.StartAsync(matchingWf);
        var snapOk = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snapOk.Status);
        Assert.Equal(1658u, gw.LastAcceptedLeveId);

        // Unmatched titleContains faults cleanly with LEVE_ACTION_FAILED instead of blindly clicking index 0
        var unmatchedWf = new WorkflowGraph
        {
            Id = "leve-title-miss",
            Name = "Leve Title Miss",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "a",
                    Type = "game.leveAction",
                    Config =
                    {
                        ["leveId"] = WorkflowValue.FromInt(0),
                        ["titleContains"] = WorkflowValue.FromString("No Such Quest"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "a", ToPort = "exec.in" }]
        };

        await runner.StartAsync(unmatchedWf);
        var snapFail = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Faulted, snapFail.Status);
        Assert.Equal("LEVE_ACTION_FAILED", snapFail.NodePins["a"].ErrorCode);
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
