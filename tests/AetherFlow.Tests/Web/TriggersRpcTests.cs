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

    [Fact]
    public async Task RunStopRpc_DisarmsArmedTriggersWhenSettingEnabledAndStopsActiveRun()
    {
        var clock = new ManualTimeProvider();
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-runstop-on"));
        var longWf = new WorkflowGraph
        {
            Id = "wf-long-rpc",
            Name = "Long RPC WF",
            TriggersEnabled = true,
            Triggers = [new WorkflowTrigger { Id = "t1", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F9" }],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "d",
                    Type = "core.delay",
                    Config = new Dictionary<string, WorkflowValue> { ["durationMs"] = WorkflowValue.FromInt(30_000) }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
        };
        repo.Save(longWf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        using var runner = new WorkflowRunner(registry, gw, time: clock, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: clock, settings: settings, autoStart: false);
        using var disarmed = new ManualResetEventSlim(false);
        engine.StateChanged += snap => { if (!snap.Armed) disarmed.Set(); };
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, triggerEngine: engine);
        bridge.Start(0);

        engine.SetArmed(true);
        var runTask = runner.StartAsync(longWf);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        using (var stopDoc = await SendRpcAsync(ws, "rs1", "run.stop"))
        {
            Assert.True(stopDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = stopDoc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("stopped").GetBoolean());
            Assert.True(res.GetProperty("disarmedTriggers").GetBoolean());
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.True(disarmed.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(engine.IsArmed);
        Assert.False(settings.GetSettings().TriggersArmed);
    }

    [Fact]
    public async Task RunStopRpc_PreservesArmedTriggersWhenDisarmSettingDisabled()
    {
        var clock = new ManualTimeProvider();
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-runstop-off"));
        var longWf = new WorkflowGraph
        {
            Id = "wf-long-rpc-off",
            Name = "Long RPC WF Off",
            TriggersEnabled = true,
            Triggers = [new WorkflowTrigger { Id = "t1", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F9" }],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "d",
                    Type = "core.delay",
                    Config = new Dictionary<string, WorkflowValue> { ["durationMs"] = WorkflowValue.FromInt(30_000) }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
        };
        repo.Save(longWf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = false });
        using var runner = new WorkflowRunner(registry, gw, time: clock, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: clock, settings: settings, autoStart: false);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, triggerEngine: engine);
        bridge.Start(0);

        engine.SetArmed(true);
        var runTask = runner.StartAsync(longWf);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        using (var stopDoc = await SendRpcAsync(ws, "rs2", "run.stop"))
        {
            Assert.True(stopDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = stopDoc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("stopped").GetBoolean());
            Assert.False(res.GetProperty("disarmedTriggers").GetBoolean());
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
        Assert.True(engine.IsArmed);
        Assert.True(settings.GetSettings().TriggersArmed);
    }

    [Fact]
    public async Task TriggerEngineStateAndFire_PushTriggersStateAndTriggersFiredEventsOverWebSocket()
    {
        var time = new ManualTimeProvider();
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-trig-push"));
        repo.Save(new WorkflowGraph
        {
            Id = "wf-trig-push",
            Name = "Push Trigger WF",
            TriggersEnabled = true,
            Triggers =
            [
                new WorkflowTrigger
                {
                    Id = "t_chat",
                    Kind = WorkflowTriggerKind.Chat,
                    Enabled = true,
                    ChatTypes = ["say"],
                    ChatPattern = "go"
                }
            ],
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = []
        });

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, time: time, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: time, settings: settings, autoStart: false);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settings, triggerEngine: engine);
        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        // Drain initial connect frames (run.state + game.status) so client is registered before mutations.
        using (await ReceiveJsonAsync(ws)) { }
        using (await ReceiveJsonAsync(ws)) { }

        // 1. Arm triggers -> triggers.state push with armed: true.
        engine.SetArmed(true);
        using (var armedEvt = await ReceiveEventAsync(ws, "triggers.state", static p => p.GetProperty("armed").GetBoolean()))
        {
            Assert.Equal("triggers.state", armedEvt.RootElement.GetProperty("event").GetString());
            var payload = armedEvt.RootElement.GetProperty("payload");
            Assert.True(payload.GetProperty("armed").GetBoolean());
            Assert.Equal(1, payload.GetProperty("armedWorkflowCount").GetInt32());
            Assert.Equal(1, payload.GetProperty("activeTriggerCount").GetInt32());
            Assert.Equal(0, payload.GetProperty("queuedCount").GetInt32());
            var workflows = payload.GetProperty("workflows");
            Assert.Equal(1, workflows.GetArrayLength());
            Assert.Equal("wf-trig-push", workflows[0].GetProperty("workflowId").GetString());
        }

        // 2. Reseed tick then chat event -> triggers.fired push with full structured payload.
        await engine.TickOnceAsync();
        engine.EnqueueChatEvent(new ChatTriggerEvent(time.GetUtcNow(), "say", "Tester", "go"));
        await engine.TickOnceAsync();

        using (var firedEvt = await ReceiveEventAsync(ws, "triggers.fired", static _ => true))
        {
            Assert.Equal("triggers.fired", firedEvt.RootElement.GetProperty("event").GetString());
            var payload = firedEvt.RootElement.GetProperty("payload");
            Assert.Equal("wf-trig-push", payload.GetProperty("workflowId").GetString());
            Assert.Equal("Push Trigger WF", payload.GetProperty("workflowName").GetString());
            Assert.Equal("t_chat", payload.GetProperty("triggerId").GetString());
            Assert.Equal("trigger:chat", payload.GetProperty("triggerSource").GetString());
            Assert.Equal("chat", payload.GetProperty("kind").GetString());
            Assert.Equal("started", payload.GetProperty("outcome").GetString());
            Assert.True(payload.GetProperty("firedAtUtc").TryGetDateTimeOffset(out _));
        }

        await (runner.ActiveRunTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));

        // 3. Disarm triggers -> triggers.state push with armed: false and disarmReason.
        engine.SetArmed(false, "Manual test disarm");
        using (var disarmedEvt = await ReceiveEventAsync(ws, "triggers.state", static p => !p.GetProperty("armed").GetBoolean()))
        {
            Assert.Equal("triggers.state", disarmedEvt.RootElement.GetProperty("event").GetString());
            var payload = disarmedEvt.RootElement.GetProperty("payload");
            Assert.False(payload.GetProperty("armed").GetBoolean());
            Assert.Equal("Manual test disarm", payload.GetProperty("disarmReason").GetString());
        }
    }

    private static async Task<JsonDocument> ReceiveEventAsync(
        ClientWebSocket ws,
        string eventName,
        Func<JsonElement, bool> payloadPredicate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var doc = await ReceiveJsonAsync(ws, cts.Token);
            if (doc.RootElement.TryGetProperty("event", out var evtProp) &&
                evtProp.GetString() == eventName &&
                doc.RootElement.TryGetProperty("payload", out var payload) &&
                payloadPredicate(payload))
            {
                return doc;
            }
            doc.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for event '{eventName}'.");
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct = default)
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

        return JsonDocument.Parse(ms.ToArray());
    }
}
