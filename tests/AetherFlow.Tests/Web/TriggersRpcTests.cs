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

public sealed class TriggersRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-trig-rpc-{Guid.NewGuid():N}");

    public TriggersRpcTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static async Task<JsonDocument> SendRpcAsync(ClientWebSocket ws, string id, string method, object? @params = null)
    {
        var req = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(req), WebSocketMessageType.Text, true, CancellationToken.None);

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
                return doc;
            doc.Dispose();
        }
    }

    [Fact]
    public async Task TriggersRpcs_StatusSetArmedAndSetWorkflowEnabled_WorkOverLoopbackWebSocket()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "workflows"));
        repo.Save(new WorkflowGraph
        {
            Id = "wf-trig-rpc",
            Name = "RPC Trigger WF",
            TriggersEnabled = false,
            Triggers = [new WorkflowTrigger { Id = "t1", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F9" }],
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = []
        });

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        var settings = new InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, triggerEngine: engine);
        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        using (var st0 = await SendRpcAsync(ws, "t1", "triggers.status"))
        {
            Assert.True(st0.RootElement.GetProperty("ok").GetBoolean());
            var res = st0.RootElement.GetProperty("result");
            Assert.False(res.GetProperty("armed").GetBoolean());
            Assert.Equal(0, res.GetProperty("armedWorkflowCount").GetInt32());
        }

        using (var en = await SendRpcAsync(ws, "t2", "triggers.setWorkflowEnabled", new { workflowId = "wf-trig-rpc", enabled = true }))
        {
            Assert.True(en.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(en.RootElement.GetProperty("result").GetProperty("triggersEnabled").GetBoolean());
        }

        using (var arm = await SendRpcAsync(ws, "t3", "triggers.setArmed", new { armed = true }))
        {
            Assert.True(arm.RootElement.GetProperty("ok").GetBoolean());
            var res = arm.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("armed").GetBoolean());
            Assert.Equal(1, res.GetProperty("armedWorkflowCount").GetInt32());
            Assert.Equal(1, res.GetProperty("activeTriggerCount").GetInt32());
        }

        using (var disarm = await SendRpcAsync(ws, "t4", "triggers.setArmed", new { armed = false, reason = "Test disarm" }))
        {
            Assert.True(disarm.RootElement.GetProperty("ok").GetBoolean());
            var res = disarm.RootElement.GetProperty("result");
            Assert.False(res.GetProperty("armed").GetBoolean());
            Assert.Equal("Test disarm", res.GetProperty("disarmReason").GetString());
        }
    }
}
