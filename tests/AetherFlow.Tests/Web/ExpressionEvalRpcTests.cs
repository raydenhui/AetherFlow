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

public sealed class ExpressionEvalRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-expreval-{Guid.NewGuid():N}");

    [Fact]
    public async Task EvaluateExpressionAsync_HandlesEmptyRawTemplateOverridesDisconnectedAndErrorsCleanly()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = GameStateSnapshot.Disconnected
        };
        var time = new ManualTimeProvider();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, time: time);

        var wf = new WorkflowGraph
        {
            Id = "eval-wf",
            Name = "Eval WF",
            Variables =
            {
                ["count"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(5) },
                ["label"] = new WorkflowVariable { Type = "string", Default = WorkflowValue.FromString("Tea") }
            }
        };

        // Empty expression -> ok: true, null
        var emptyRes = await runner.EvaluateExpressionAsync("   ", isTemplate: false, workflow: wf);
        Assert.True(emptyRes.Ok);
        Assert.Equal("null", emptyRes.ValueType);
        Assert.Equal(WorkflowValue.Null, emptyRes.Value);

        // Disconnected snapshot evaluates cleanly
        var discRes = await runner.EvaluateExpressionAsync("character.isLoggedIn == false && vars.count == 5", isTemplate: false, workflow: wf);
        Assert.True(discRes.Ok);
        Assert.Equal("bool", discRes.ValueType);
        Assert.Equal(WorkflowValue.FromBool(true), discRes.Value);

        // Template rendering with variableOverrides
        var overrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["count"] = WorkflowValue.FromInt(12)
        };
        var tmplRes = await runner.EvaluateExpressionAsync("Need {{ vars.count }}x {{ vars.label }}", isTemplate: true, workflow: wf, variableOverrides: overrides);
        Assert.True(tmplRes.Ok);
        Assert.Equal("Need 12x Tea", tmplRes.Rendered);

        // Syntax error returns ok: false (not an exception)
        var errRes = await runner.EvaluateExpressionAsync("1 + * 2", isTemplate: false, workflow: wf);
        Assert.False(errRes.Ok);
        Assert.False(string.IsNullOrWhiteSpace(errRes.Error));
    }

    [Fact]
    public async Task EvaluateExpressionAsync_ReadsLivePausedRunVariablesAndNodePinsWithoutMutatingRun()
    {
        var gw = new FakeGameGateway();
        var time = new ManualTimeProvider();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, time: time);

        var wf = new WorkflowGraph
        {
            Id = "live-watch-wf",
            Name = "Live Watch WF",
            Variables =
            {
                ["x"] = new WorkflowVariable { Type = "int", Default = WorkflowValue.FromInt(1) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "set1",
                    Type = "core.setVariable",
                    Config =
                    {
                        ["name"] = WorkflowValue.FromString("x"),
                        ["expression"] = WorkflowValue.FromString("42")
                    }
                },
                new WorkflowNode
                {
                    Id = "log1",
                    Type = "core.log",
                    Config = { ["message"] = WorkflowValue.FromString("done") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "set1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "set1", FromPort = "exec.out", ToNode = "log1", ToPort = "exec.in" }
            ]
        };

        runner.SetBreakpoints(["log1"]);
        var runTask = runner.StartAsync(wf);

        // Wait until runner hits breakpoint on log1 (after set1 set vars.x = 42)
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (runner.LatestSnapshot.Status != RunStatus.Paused && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(RunStatus.Paused, runner.LatestSnapshot.Status);
        var stepsBefore = runner.LatestSnapshot.StepsExecuted;

        // Evaluate expression while paused -> sees live vars.x == 42 and nodes.set1.x == 42
        var liveRes = await runner.EvaluateExpressionAsync("vars.x == 42 && nodes.set1.x == 42", isTemplate: false, workflow: wf);
        Assert.True(liveRes.Ok);
        Assert.Equal(WorkflowValue.FromBool(true), liveRes.Value);
        Assert.Equal(stepsBefore, runner.LatestSnapshot.StepsExecuted);

        runner.Resume();
        await runTask;
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task EvaluateExpressionAsync_EnforcesTimeoutOnSlowGatewayCalls()
    {
        var gw = new SlowItemCountGateway();
        var time = new ManualTimeProvider();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, time: time);

        var evalTask = runner.EvaluateExpressionAsync("inventory.count(36116)", isTemplate: false, timeoutMs: 1500);

        // Wait until slow gateway call starts, then advance ManualTimeProvider past 1500ms
        await gw.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        time.Advance(TimeSpan.FromMilliseconds(1600));

        var res = await evalTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(res.Ok);
        Assert.Contains("timed out", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExpressionEvalRpc_WorksOverLoopbackWebSocket()
    {
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, true, 18);

        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        using (var doc = await RpcAsync(ws, "e1", "expression.eval", new
        {
            expression = "inventory.hq(36116) >= 10 && leves.allowances > 0",
            isTemplate = false
        }))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var res = doc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("ok").GetBoolean());
            Assert.Equal("bool", res.GetProperty("valueType").GetString());
            Assert.True(res.GetProperty("value").GetBoolean());
        }

        // Syntax error returns ok:true on RPC envelope with result.ok:false (not a transport error)
        using (var errDoc = await RpcAsync(ws, "e2", "expression.eval", new
        {
            expression = "bad(syntax",
            isTemplate = false
        }))
        {
            Assert.True(errDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = errDoc.RootElement.GetProperty("result");
            Assert.False(res.GetProperty("ok").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(res.GetProperty("error").GetString()));
        }
    }

    private sealed class SlowItemCountGateway : IGameGateway
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public GameStateSnapshot LatestSnapshot => GameStateSnapshot.Disconnected;

        public async Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return 0;
        }

        public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct) => Task.FromResult(false);
        public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct) => Task.FromResult(new MenuSelectResult(false));
        public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> JournalActionAsync(string action, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct) => Task.FromResult(false);
        public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct) => Task.FromResult(0);
        public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct) => Task.FromResult<CapturedNpcInfo?>(null);
        public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct) => Task.FromResult<CapturedMenuInfo?>(null);
        public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CapturedLeveEntry>>([]);
        public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CapturedInventoryItem>>([]);
        public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds) { }
        public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<ItemSearchEntry>>([]);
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
