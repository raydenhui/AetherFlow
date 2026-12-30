using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class Tier3AddonEngineTests
{
    private sealed class SimulatedAddonTransport : ITier3AddonTransport
    {
        private readonly MainThreadMicroDispatcher? _dispatcher;
        public HashSet<string> LoadedPlugins { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Op, string Prefix, string ExecId, bool MainThread)> Calls { get; } = [];
        public int LastStartThreadId = -1;
        public Func<string, string, string, bool, CancellationToken, string>? OnStart { get; set; }
        public Func<string, string, bool, CancellationToken, string>? OnPoll { get; set; }
        public Action<string, string, bool>? OnCancel { get; set; }
        public Func<string, bool, CancellationToken, string?>? OnQueryState { get; set; }

        public SimulatedAddonTransport(MainThreadMicroDispatcher? dispatcher = null) => _dispatcher = dispatcher;

        public bool IsPluginLoaded(string pluginInternalName)
            => string.IsNullOrWhiteSpace(pluginInternalName) || LoadedPlugins.Contains(pluginInternalName);

        public Task<string> InvokeStartAsync(string ipcPrefix, string execId, string requestJson, bool runOnMainThread, CancellationToken ct)
        {
            Calls.Add(("Start", ipcPrefix, execId, runOnMainThread));
            string Execute()
            {
                LastStartThreadId = Environment.CurrentManagedThreadId;
                return OnStart is not null
                    ? OnStart(ipcPrefix, execId, requestJson, runOnMainThread, ct)
                    : """{"status":"completed"}""";
            }

            if (runOnMainThread && _dispatcher is not null)
                return _dispatcher.DispatchAsync(Execute, ct);
            return Task.Run(Execute, ct);
        }

        public Task<string> InvokePollAsync(string ipcPrefix, string execId, bool runOnMainThread, CancellationToken ct)
        {
            Calls.Add(("Poll", ipcPrefix, execId, runOnMainThread));
            string Execute() => OnPoll is not null
                ? OnPoll(ipcPrefix, execId, runOnMainThread, ct)
                : """{"status":"completed"}""";

            if (runOnMainThread && _dispatcher is not null)
                return _dispatcher.DispatchAsync(Execute, ct);
            return Task.Run(Execute, ct);
        }

        public Task InvokeCancelAsync(string ipcPrefix, string execId, bool runOnMainThread, CancellationToken ct)
        {
            Calls.Add(("Cancel", ipcPrefix, execId, runOnMainThread));
            void Execute() => OnCancel?.Invoke(ipcPrefix, execId, runOnMainThread);

            if (runOnMainThread && _dispatcher is not null)
                return _dispatcher.DispatchAsync(Execute, ct);
            return Task.Run(Execute, ct);
        }

        public Task<string?> InvokeQueryStateAsync(string ipcPrefix, bool runOnMainThread, CancellationToken ct)
        {
            Calls.Add(("QueryState", ipcPrefix, string.Empty, runOnMainThread));
            string? Execute() => OnQueryState?.Invoke(ipcPrefix, runOnMainThread, ct);

            if (runOnMainThread && _dispatcher is not null)
                return _dispatcher.DispatchAsync(Execute, ct);
            return Task.Run(Execute, ct);
        }
    }

    private const string ArtisanManifestJson = """
        {
          "addonId": "artisan",
          "pluginInternalName": "Artisan",
          "displayName": "Artisan Crafting",
          "version": "2.1.0",
          "ipcPrefix": "Artisan.AetherFlow",
          "category": "Crafting (Artisan)",
          "accentColor": "#f59e0b",
          "nodes": [
            {
              "typeId": "ext.artisan.craft",
              "displayName": "Craft Recipe",
              "description": "Runs an Artisan craft asynchronously off-thread.",
              "mainThread": false,
              "pollIntervalMs": 50,
              "execInputs": [{ "id": "exec.in", "label": "In" }],
              "execOutputs": [
                { "id": "exec.out", "label": "Finished" },
                { "id": "exec.outOfMats", "label": "No Materials" },
                { "id": "exec.error", "label": "OnError" }
              ],
              "parameters": [
                { "key": "recipeId", "label": "Recipe ID", "fieldType": "Int", "defaultValue": 0 },
                { "key": "count", "label": "Count", "fieldType": "Int", "defaultValue": 1 },
                {
                  "key": "qualityMode",
                  "label": "Quality Mode",
                  "fieldType": "Select",
                  "defaultValue": "hq",
                  "options": [{ "value": "hq", "label": "High Quality" }, { "value": "fast", "label": "Quick Synth" }]
                }
              ]
            },
            {
              "typeId": "ext.artisan.clickMainThread",
              "displayName": "Main-Thread UI Action",
              "description": "Opt-in main-thread addon node.",
              "mainThread": true,
              "execInputs": [{ "id": "exec.in", "label": "In" }],
              "execOutputs": [
                { "id": "exec.out", "label": "Out" },
                { "id": "exec.error", "label": "OnError" }
              ],
              "parameters": []
            }
          ],
          "stateNamespace": {
            "namespace": "artisan",
            "label": "Artisan",
            "fields": [
              { "key": "isCrafting", "label": "Is Crafting", "returnType": "bool", "defaultValue": false },
              { "key": "progress", "label": "Progress %", "returnType": "int", "defaultValue": 0 }
            ]
          }
        }
        """;

    [Fact]
    public async Task RegisterAddon_EndToEnd_StartPollCancelMainThreadPushStateEvaluateAndGhostNodePreservation()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 64, time: new ManualTimeProvider());
        var transport = new SimulatedAddonTransport(dispatcher);
        transport.LoadedPlugins.Add("Artisan");

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero));
        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(exprCatalog, time);

        var registryChanges = 0;
        var catalogChanges = 0;
        var addonChanges = 0;
        registry.CatalogChanged += () => Interlocked.Increment(ref registryChanges);
        exprCatalog.CatalogChanged += () => Interlocked.Increment(ref catalogChanges);

        using var manager = new Tier3AddonManager(registry, stateStore, transport, time);
        manager.AddonsChanged += () => Interlocked.Increment(ref addonChanges);

        // 1. RegisterAddon succeeds and wires nodes + ext.artisan.* symbols.
        var regJson = manager.RegisterAddon(ArtisanManifestJson);
        using (var regDoc = JsonDocument.Parse(regJson))
        {
            Assert.True(regDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        Assert.True(registry.TryGet("ext.artisan.craft", out var craftHandler));
        Assert.True(registry.TryGet("ext.artisan.clickMainThread", out var mainThreadHandler));
        Assert.True(craftHandler.Definition.SupportsCompletionCondition);
        Assert.True(mainThreadHandler.Definition.SupportsCompletionCondition);
        Assert.Contains(exprCatalog.GetSymbols(), s => s.Id == "ext.artisan.isCrafting" && s.Group == "Extensions");
        Assert.Equal(1, registryChanges);
        Assert.Equal(1, catalogChanges);
        Assert.Equal(1, addonChanges);

        // 2. Off-thread default Start -> Poll -> Completed with custom nextPort and outputs.
        var pollsSeen = 0;
        transport.OnStart = (prefix, execId, reqJson, mainThread, _) =>
        {
            Assert.False(mainThread);
            using var reqDoc = JsonDocument.Parse(reqJson);
            Assert.Equal("ext.artisan.craft", reqDoc.RootElement.GetProperty("nodeTypeId").GetString());
            Assert.Equal(4501, reqDoc.RootElement.GetProperty("parameters").GetProperty("recipeId").GetInt32());
            return """{"status":"running"}""";
        };
        transport.OnPoll = (prefix, execId, mainThread, _) =>
        {
            Assert.False(mainThread);
            pollsSeen++;
            return pollsSeen < 2
                ? """{"status":"running"}"""
                : """{"status":"completed","nextPort":"exec.out","outputs":{"crafted":3}}""";
        };

        var craftNode = new WorkflowNode
        {
            Id = "n_craft",
            Type = "ext.artisan.craft",
            Config = new() { ["recipeId"] = WorkflowValue.FromInt(4501), ["count"] = WorkflowValue.FromInt(3) }
        };
        var execTask = craftHandler.ExecuteAsync(CreateContext(craftNode, new FakeGameGateway(), time), CancellationToken.None);
        for (var i = 0; i < 2; i++)
        {
            await time.WaitForActiveTimersAsync(1);
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        var craftRes = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NodeOutcomeKind.Next, craftRes.Kind);
        Assert.Equal("exec.out", craftRes.ExecOutPort);
        Assert.Equal(3, craftRes.Outputs!["crafted"].AsInt());
        Assert.Equal(2, craftRes.Outputs["polls"].AsInt());

        // 3. Opt-in mainThread: true executes inside fakeMainThread and resumes continuation OFF fakeMainThread!
        using var stopFakeMain = new CancellationTokenSource();
        var fakeMainThreadId = -1;
        var fakeMain = new Thread(() =>
        {
            fakeMainThreadId = Environment.CurrentManagedThreadId;
            while (!stopFakeMain.IsCancellationRequested)
            {
                dispatcher.Drain(maxOps: 2, maxBudgetMs: 0.5);
                Thread.Sleep(2);
            }
        })
        { IsBackground = true };
        fakeMain.Start();

        try
        {
            transport.OnStart = (_, _, _, mainThread, _) =>
            {
                Assert.True(mainThread);
                return """{"status":"completed","outputs":{"clicked":true}}""";
            };
            var mtNode = new WorkflowNode { Id = "n_mt", Type = "ext.artisan.clickMainThread" };
            var continuationThreadId = -1;
            var mtRes = await Task.Run(async () =>
            {
                var r = await mainThreadHandler.ExecuteAsync(CreateContext(mtNode, new FakeGameGateway(), time), CancellationToken.None).ConfigureAwait(false);
                continuationThreadId = Environment.CurrentManagedThreadId;
                return r;
            }).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(NodeOutcomeKind.Next, mtRes.Kind);
            Assert.Equal(fakeMainThreadId, transport.LastStartThreadId);
            Assert.NotEqual(fakeMainThreadId, continuationThreadId);
        }
        finally
        {
            stopFakeMain.Cancel();
            fakeMain.Join(TimeSpan.FromSeconds(3));
        }

        // 4. Cancellation / abort during Poll invokes {ipcPrefix}.Cancel(execId) immediately.
        string? cancelledExecId = null;
        transport.OnStart = (_, _, _, _, _) => """{"status":"running"}""";
        transport.OnPoll = (_, _, _, _) => """{"status":"running"}""";
        transport.OnCancel = (_, execId, _) => cancelledExecId = execId;

        using var abortCts = new CancellationTokenSource();
        var abortTask = craftHandler.ExecuteAsync(CreateContext(craftNode, new FakeGameGateway(), time), abortCts.Token);
        await time.WaitForActiveTimersAsync(1);
        abortCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await abortTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(string.IsNullOrWhiteSpace(cancelledExecId));

        // 5. PushState updates ExternalStateStore lock-free and evaluates via ext.artisan.*!
        Assert.True(manager.PushState("artisan", """{"isCrafting":true,"progress":85}"""));
        var evalGw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                ExtensionValues = stateStore.LatestValueMap
            }
        };
        var evaluator = new ExpressionEvaluator();
        var exprCtx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(),
            evalGw);
        var evalVal = await evaluator.EvaluateAsync("ext.artisan.isCrafting && ext.artisan.progress >= 80", exprCtx, CancellationToken.None);
        Assert.True(evalVal.AsBool());

        // 6. UnregisterAddon removes nodes + namespace and preserves workflow node as Ghost Node.
        var wf = new WorkflowGraph
        {
            Id = "wf-tier3-ghost",
            Name = "Tier 3 Ghost Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                craftNode
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_craft", ToPort = "exec.in" }]
        };
        Assert.Empty(WorkflowValidator.ValidateForRun(wf, registry));

        Assert.True(manager.UnregisterAddon("artisan"));
        Assert.False(manager.UnregisterAddon("artisan"));
        Assert.False(registry.TryGet("ext.artisan.craft", out _));
        Assert.DoesNotContain(exprCatalog.GetSymbols(), s => s.Id.StartsWith("ext.artisan.", StringComparison.Ordinal));

        var saveIssues = WorkflowValidator.ValidateForSave(wf, registry);
        Assert.DoesNotContain(saveIssues, i => i.Severity == ValidationSeverity.Error);
        Assert.Contains(saveIssues, i => i.Severity == ValidationSeverity.Warning && i.NodeId == "n_craft");

        var runIssues = WorkflowValidator.ValidateForRun(wf, registry);
        Assert.Contains(runIssues, i => i.Severity == ValidationSeverity.Error && i.NodeId == "n_craft");
        Assert.Equal(4501, wf.Nodes[1].Config["recipeId"].AsInt());
    }

    [Fact]
    public void Tier3AddonManager_EnforcesPrefixCapsCollisionsHostileNullsAndExact64KiBPushCap()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("Artisan");
        transport.LoadedPlugins.Add("Other");
        var registry = new BuiltInNodeRegistry();
        var stateStore = new ExternalStateStore();
        using var manager = new Tier3AddonManager(registry, stateStore, transport);

        // Reserved core.* / game.* / wrong prefix rejected.
        var badPrefixes = """
            {
              "addonId": "rogue",
              "pluginInternalName": "Rogue",
              "displayName": "Rogue",
              "ipcPrefix": "Rogue.Ipc",
              "nodes": [
                { "typeId": "core.hijack", "displayName": "H1" },
                { "typeId": "game.hijack", "displayName": "H2" },
                { "typeId": "ext.other.hijack", "displayName": "H3" }
              ]
            }
            """;
        using (var d = JsonDocument.Parse(manager.RegisterAddon(badPrefixes)))
        {
            Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
            var err = d.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("reserved 'core.*' or 'game.*'", err, StringComparison.Ordinal);
            Assert.Contains("must start with 'ext.rogue.'", err, StringComparison.Ordinal);
        }

        // > 100 nodes rejected.
        var overNodes = new Tier3AddonManifest
        {
            AddonId = "toomany",
            PluginInternalName = "TooMany",
            DisplayName = "TooMany",
            IpcPrefix = "TooMany.Ipc",
            Nodes = Enumerable.Range(0, 101).Select(i => new Tier3AddonNodeManifest { TypeId = $"ext.toomany.n{i}", DisplayName = $"N{i}" }).ToList()
        };
        using (var d = JsonDocument.Parse(manager.RegisterAddon(WorkflowJson.Serialize(overNodes))))
        {
            Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("maximum is 100", d.RootElement.GetProperty("error").GetString()!, StringComparison.Ordinal);
        }

        // Hostile JSON with explicit null arrays returns structured error without throwing.
        const string hostileNullJson = """
            {
              "addonId": "hostile",
              "pluginInternalName": "Hostile",
              "displayName": "Hostile",
              "ipcPrefix": "Hostile.Ipc",
              "nodes": null,
              "stateNamespace": { "namespace": "hostile", "fields": null }
            }
            """;
        using (var d = JsonDocument.Parse(manager.RegisterAddon(hostileNullJson)))
        {
            Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("must declare at least one field", d.RootElement.GetProperty("error").GetString()!, StringComparison.Ordinal);
        }

        // Duplicate state namespace collision with existing owner (Tier 1 pack or other addon) is rejected cleanly.
        Assert.True(stateStore.TryRegisterNamespace(new ExternalNamespaceManifest(
            "sharedns", "Shared", "pack.existing", [new("ok", "Ok", "bool", WorkflowValue.FromBool(false))]), out _));
        const string collidingAddon = """
            {
              "addonId": "collider",
              "pluginInternalName": "Other",
              "displayName": "Collider",
              "ipcPrefix": "Collider.Ipc",
              "nodes": [{ "typeId": "ext.collider.run", "displayName": "Run" }],
              "stateNamespace": "sharedns",
              "stateFields": [{ "key": "x", "returnType": "bool", "defaultValue": false }]
            }
            """;
        using (var d = JsonDocument.Parse(manager.RegisterAddon(collidingAddon)))
        {
            Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("already registered", d.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
        Assert.False(registry.TryGet("ext.collider.run", out _));

        // Valid addon registration + re-registration (OnHostReady reload) succeeds cleanly.
        Assert.True(JsonDocument.Parse(manager.RegisterAddon(ArtisanManifestJson)).RootElement.GetProperty("ok").GetBoolean());
        Assert.True(JsonDocument.Parse(manager.RegisterAddon(ArtisanManifestJson)).RootElement.GetProperty("ok").GetBoolean());

        // Exact 64 KiB PushState boundary: 65536 bytes accepted, 65537 bytes rejected!
        var prefix = "{\"msg\":\"";
        var suffix = "\"}";
        var exactPadLen = Tier3AddonManifest.MaxPushStateBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        var exact64KiB = prefix + new string('a', exactPadLen) + suffix;
        var over64KiB = prefix + new string('a', exactPadLen + 1) + suffix;
        Assert.Equal(Tier3AddonManifest.MaxPushStateBytes, Encoding.UTF8.GetByteCount(exact64KiB));
        Assert.Equal(Tier3AddonManifest.MaxPushStateBytes + 1, Encoding.UTF8.GetByteCount(over64KiB));

        Assert.True(manager.PushState("artisan", exact64KiB));
        Assert.False(manager.PushState("artisan", over64KiB));
        Assert.False(manager.PushState("artisan", "[1,2,3]"));
        Assert.False(manager.PushState("unknownAddon", """{"ok":true}"""));
    }

    [Fact]
    public async Task Tier3AddonManager_WatchdogOrphanCleanupIpcNotReadyAndQueryStateFallback()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("PullPlugin");
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var registry = new BuiltInNodeRegistry();
        var exprCatalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(exprCatalog, time);
        var warnings = new List<string>();

        using var manager = new Tier3AddonManager(registry, stateStore, transport, time, msg => warnings.Add(msg));

        const string pullManifest = """
            {
              "addonId": "pulladdon",
              "pluginInternalName": "PullPlugin",
              "displayName": "Pull Addon",
              "ipcPrefix": "PullAddon.Ipc",
              "nodes": [{ "typeId": "ext.pulladdon.ping", "displayName": "Ping" }],
              "stateNamespace": {
                "namespace": "pulladdon",
                "label": "Pull Addon",
                "supportsQueryState": true,
                "pollIntervalMs": 100,
                "fields": [{ "key": "count", "label": "Count", "returnType": "int", "defaultValue": 0 }]
              }
            }
            """;
        Assert.True(JsonDocument.Parse(manager.RegisterAddon(pullManifest)).RootElement.GetProperty("ok").GetBoolean());

        // 1. Initial tick runs QueryState immediately and sets next poll >= 500 ms!
        var queryCount = 0;
        transport.OnQueryState = (_, _, _) =>
        {
            queryCount++;
            return $$"""{"count":{{queryCount}}}""";
        };
        await manager.TickMaintenanceAsync(CancellationToken.None);
        Assert.Equal(1, queryCount);
        Assert.Equal(1, stateStore.LatestValueMap!["pulladdon"]["count"].AsInt());

        // Advancing 499 ms must NOT re-poll (500 ms minimum!).
        time.Advance(TimeSpan.FromMilliseconds(499));
        await manager.TickMaintenanceAsync(CancellationToken.None);
        Assert.Equal(1, queryCount);

        // +1 ms (total 500 ms) re-polls.
        time.Advance(TimeSpan.FromMilliseconds(1));
        await manager.TickMaintenanceAsync(CancellationToken.None);
        Assert.Equal(2, queryCount);
        Assert.Equal(2, stateStore.LatestValueMap!["pulladdon"]["count"].AsInt());

        // 2. Crash / forced plugin unload -> watchdog removes orphan after 2 s interval!
        transport.LoadedPlugins.Remove("PullPlugin");
        time.Advance(TimeSpan.FromSeconds(2));
        await manager.TickMaintenanceAsync(CancellationToken.None);

        Assert.False(registry.TryGet("ext.pulladdon.ping", out _));
        Assert.DoesNotContain(exprCatalog.GetSymbols(), s => s.Id.StartsWith("ext.pulladdon.", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("pulladdon", StringComparison.Ordinal));

        // 3. IPC_NOT_READY on Start immediately cleans up orphan provider + state namespace.
        transport.LoadedPlugins.Add("PullPlugin");
        Assert.True(JsonDocument.Parse(manager.RegisterAddon(pullManifest)).RootElement.GetProperty("ok").GetBoolean());
        Assert.True(registry.TryGet("ext.pulladdon.ping", out var pingHandler));

        transport.OnStart = (_, _, _, _, _) => throw new IpcInvocationException("IPC_NOT_READY", "provider gone");
        var res = await pingHandler.ExecuteAsync(
            CreateContext(new WorkflowNode { Id = "p1", Type = "ext.pulladdon.ping" }, new FakeGameGateway(), time),
            CancellationToken.None);

        Assert.Equal(NodeOutcomeKind.Fault, res.Kind);
        Assert.Equal("IPC_NOT_READY", res.ErrorCode);
        Assert.False(registry.TryGet("ext.pulladdon.ping", out _));
        Assert.DoesNotContain(exprCatalog.GetSymbols(), s => s.Id.StartsWith("ext.pulladdon.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tier3AddonNodeHandler_SupportsDryRunAndCompletionConditionInWorkflowRunner()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("Artisan");
        transport.OnStart = (_, _, _, _, _) => """{"status":"completed","nextPort":"exec.out","outputs":{"done":true}}""";

        var registry = new BuiltInNodeRegistry();
        var stateStore = new ExternalStateStore();
        using var manager = new Tier3AddonManager(registry, stateStore, transport);
        Assert.True(JsonDocument.Parse(manager.RegisterAddon(ArtisanManifestJson)).RootElement.GetProperty("ok").GetBoolean());

        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 }
        };
        using var runner = new WorkflowRunner(registry, gw, time: new ManualTimeProvider());

        var wf = new WorkflowGraph
        {
            Id = "wf-tier3-run",
            Name = "Tier 3 Runner Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "c1",
                    Type = "ext.artisan.craft",
                    Config = new() { ["recipeId"] = WorkflowValue.FromInt(1234) },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "world.territoryId == 962",
                        PollIntervalMs = 50,
                        TimeoutMs = 2000
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c1", ToPort = "exec.in" }]
        };

        // 1. Dry-Run must not invoke Start IPC!
        await runner.StartAsync(wf, new RunStartOptions(DryRun: true)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Empty(transport.Calls);

        // 2. Live run invokes Start IPC and evaluates SupportsCompletionCondition!
        await runner.StartAsync(wf, new RunStartOptions(DryRun: false)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Single(transport.Calls);
        Assert.True(runner.LatestSnapshot.NodePins["c1"].Outputs.ContainsKey("_completionPolls"));
    }

    [Fact]
    public void AddonIpcHost_Contract_RegistersAllFiveHostCallGatesAndCleansUpInDispose()
    {
        var src = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Extensions", "AddonIpcHost.cs"));

        foreach (var gate in new[]
        {
            "\"AetherFlow.ApiVersion\"",
            "\"AetherFlow.RegisterAddon\"",
            "\"AetherFlow.UnregisterAddon\"",
            "\"AetherFlow.PushState\"",
            "\"AetherFlow.OnHostReady\"",
            ".Start\"",
            ".Poll\"",
            ".Cancel\"",
            ".QueryState\""
        })
        {
            Assert.Contains(gate, src, StringComparison.Ordinal);
        }

        Assert.Contains("_onHostReadyGate.SendMessage(", src, StringComparison.Ordinal);
        Assert.Contains("_apiVersionGate.UnregisterFunc()", src, StringComparison.Ordinal);
        Assert.Contains("_registerAddonGate.UnregisterFunc()", src, StringComparison.Ordinal);
        Assert.Contains("_unregisterAddonGate.UnregisterFunc()", src, StringComparison.Ordinal);
        Assert.Contains("_pushStateGate.UnregisterFunc()", src, StringComparison.Ordinal);
        Assert.Contains("_onHostReadyGate.UnregisterAction()", src, StringComparison.Ordinal);
        Assert.Contains("_dispatcher.DispatchAsync(", src, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier3Addon_QueryStateCircuitBreakerAndProtocolErrorEdgeCases_BehaveCleanly()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("EdgePlugin");
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 17, 0, 0, TimeSpan.Zero));
        var registry = new BuiltInNodeRegistry();
        var stateStore = new ExternalStateStore(time: time);
        var warnings = new List<string>();

        using var manager = new Tier3AddonManager(registry, stateStore, transport, time, msg => warnings.Add(msg));

        const string manifest = """
            {
              "addonId": "edgeaddon",
              "pluginInternalName": "EdgePlugin",
              "displayName": "Edge Addon",
              "ipcPrefix": "Edge.Ipc",
              "nodes": [
                {
                  "typeId": "ext.edgeaddon.op",
                  "displayName": "Edge Op",
                  "execOutputs": [{ "id": "exec.out", "label": "Out" }, { "id": "exec.error", "label": "Err" }]
                }
              ],
              "stateNamespace": {
                "namespace": "edgeaddon",
                "label": "Edge",
                "supportsQueryState": true,
                "pollIntervalMs": 500,
                "fields": [{ "key": "val", "returnType": "int", "defaultValue": 0 }]
              }
            }
            """;
        using (var d = JsonDocument.Parse(manager.RegisterAddon(manifest)))
            Assert.True(d.RootElement.GetProperty("ok").GetBoolean());

        Assert.True(registry.TryGet("ext.edgeaddon.op", out var handler));
        var node = new WorkflowNode { Id = "n1", Type = "ext.edgeaddon.op" };

        // 1. Addon returns undeclared nextPort -> ADDON_INVALID_PORT fault.
        transport.OnStart = (_, _, _, _, _) => """{"status":"completed","nextPort":"exec.nonexistent"}""";
        var badPort = await handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, badPort.Kind);
        Assert.Equal("ADDON_INVALID_PORT", badPort.ErrorCode);

        // 2. Addon returns explicit faulted envelope -> propagates errorCode and errorMessage.
        transport.OnStart = (_, _, _, _, _) => """{"status":"faulted","errorCode":"CRAFT_FAILED","errorMessage":"Out of crystals"}""";
        var faulted = await handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, faulted.Kind);
        Assert.Equal("CRAFT_FAILED", faulted.ErrorCode);
        Assert.Equal("Out of crystals", faulted.ErrorMessage);

        // 3. Addon returns malformed JSON on Start -> ADDON_PROTOCOL_ERROR and invokes Cancel best-effort.
        var cancelledOnBadJson = false;
        transport.OnStart = (_, _, _, _, _) => "{not-json";
        transport.OnCancel = (_, _, _) => cancelledOnBadJson = true;
        var badJson = await handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, badJson.Kind);
        Assert.Equal("ADDON_PROTOCOL_ERROR", badJson.ErrorCode);
        Assert.True(cancelledOnBadJson);

        // 4. QueryState circuit breaker: 3 failures -> Faulted, 1 warning, 5 s backoff, recovers on success.
        var queryAttempts = 0;
        transport.OnQueryState = (_, _, _) =>
        {
            queryAttempts++;
            throw new IpcInvocationException("IPC_ERROR", "transient boom");
        };

        for (var i = 0; i < 3; i++)
        {
            if (i > 0) time.Advance(TimeSpan.FromMilliseconds(500));
            await manager.TickMaintenanceAsync(CancellationToken.None);
        }

        Assert.Equal(3, queryAttempts);
        Assert.Equal("Faulted", stateStore.LatestStates["edgeaddon"].Status);
        Assert.Single(warnings);

        // 4999 ms later -> still backed off (0 new attempts).
        time.Advance(TimeSpan.FromMilliseconds(4999));
        await manager.TickMaintenanceAsync(CancellationToken.None);
        Assert.Equal(3, queryAttempts);

        // +1 ms (5 s) -> retries and recovers to Active!
        transport.OnQueryState = (_, _, _) => """{"val":77}""";
        time.Advance(TimeSpan.FromMilliseconds(1));
        await manager.TickMaintenanceAsync(CancellationToken.None);
        Assert.Equal(3, queryAttempts); // OnQueryState replaced above; verify value & Active status!
        Assert.Equal("Active", stateStore.LatestStates["edgeaddon"].Status);
        Assert.Equal(77, stateStore.LatestValueMap!["edgeaddon"]["val"].AsInt());
    }

    [Fact]
    public async Task Tier3AddonNodeHandler_UsesOrdinalVariables_AndOmitsThemByDefault()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("VarAddon");

        var capturedRequests = new List<string>();
        transport.OnStart = (_, _, reqJson, _, _) =>
        {
            capturedRequests.Add(reqJson);
            return """{"status":"completed"}""";
        };

        var addon = new Tier3AddonManifest
        {
            AddonId = "varaddon",
            PluginInternalName = "VarAddon",
            DisplayName = "Var Addon",
            IpcPrefix = "VarAddon.AF"
        };

        var defaultNode = new Tier3AddonNodeManifest { TypeId = "ext.varaddon.default", DisplayName = "Default" };
        var optInNode = new Tier3AddonNodeManifest { TypeId = "ext.varaddon.withvars", DisplayName = "With Vars", IncludeVariables = true };

        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["id"] = WorkflowValue.FromInt(1),
            ["Id"] = WorkflowValue.FromInt(2)
        };
        var time = new ManualTimeProvider();
        var gw = new FakeGameGateway();

        var ctxDefault = new NodeExecutionContext(
            new WorkflowNode { Id = "n1", Type = "ext.varaddon.default" },
            gw, new ExpressionEvaluator(), time, vars,
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal), (_, _, _) => { });
        var ctxOptIn = new NodeExecutionContext(
            new WorkflowNode { Id = "n2", Type = "ext.varaddon.withvars" },
            gw, new ExpressionEvaluator(), time, vars,
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal), (_, _, _) => { });

        var res1 = await new Tier3AddonNodeHandler(addon, defaultNode, transport).ExecuteAsync(ctxDefault, CancellationToken.None);
        var res2 = await new Tier3AddonNodeHandler(addon, optInNode, transport).ExecuteAsync(ctxOptIn, CancellationToken.None);

        Assert.Equal(NodeOutcomeKind.Next, res1.Kind);
        Assert.Equal(NodeOutcomeKind.Next, res2.Kind);

        using var doc1 = JsonDocument.Parse(capturedRequests[0]);
        Assert.Empty(doc1.RootElement.GetProperty("variables").EnumerateObject());

        using var doc2 = JsonDocument.Parse(capturedRequests[1]);
        var sentVars = doc2.RootElement.GetProperty("variables");
        Assert.Equal(1, sentVars.GetProperty("id").GetInt32());
        Assert.Equal(2, sentVars.GetProperty("Id").GetInt32());
    }

    [Fact]
    public async Task Tier3AddonNodeHandler_EnforcesResponseByteAndOutputKeyCaps_AndCancels()
    {
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add("BigAddon");
        var cancelCount = 0;
        transport.OnCancel = (_, _, _) => Interlocked.Increment(ref cancelCount);

        var addon = new Tier3AddonManifest
        {
            AddonId = "bigaddon",
            PluginInternalName = "BigAddon",
            DisplayName = "Big Addon",
            IpcPrefix = "BigAddon.AF"
        };
        var nodeSpec = new Tier3AddonNodeManifest { TypeId = "ext.bigaddon.run", DisplayName = "Run", PollIntervalMs = 50 };
        var handler = new Tier3AddonNodeHandler(addon, nodeSpec, transport);
        var wfNode = new WorkflowNode { Id = "n1", Type = "ext.bigaddon.run" };
        var time = new ManualTimeProvider();

        // 1. Oversized Start response (> 256 KiB)
        var hugePayload = "{\"status\":\"completed\",\"outputs\":{\"blob\":\"" + new string('a', Tier3AddonManifest.MaxExecuteResponseBytes) + "\"}}";
        transport.OnStart = (_, _, _, _, _) => hugePayload;
        var resHugeStart = await handler.ExecuteAsync(CreateContext(wfNode, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, resHugeStart.Kind);
        Assert.Equal("ADDON_PROTOCOL_ERROR", resHugeStart.ErrorCode);
        Assert.Equal(1, cancelCount);

        // 2. Too many output keys on Poll (> 64)
        var manyOutputs = string.Join(",", Enumerable.Range(0, Tier3AddonManifest.MaxOutputKeys + 1).Select(i => $"\"k{i}\":{i}"));
        transport.OnStart = (_, _, _, _, _) => """{"status":"running"}""";
        transport.OnPoll = (_, _, _, _) => $"{{\"status\":\"completed\",\"outputs\":{{{manyOutputs}}}}}";

        var pollTask = handler.ExecuteAsync(CreateContext(wfNode, new FakeGameGateway(), time), CancellationToken.None);
        await time.WaitForActiveTimersAsync(1);
        time.Advance(TimeSpan.FromMilliseconds(50));
        var resManyKeys = await pollTask;

        Assert.Equal(NodeOutcomeKind.Fault, resManyKeys.Kind);
        Assert.Equal("ADDON_PROTOCOL_ERROR", resManyKeys.ErrorCode);
        Assert.Equal(2, cancelCount);
    }

    [Fact]
    public void Tier3AddonManifestValidator_RejectsUnsupportedApiVersions()
    {
        var baseManifest = new Tier3AddonManifest
        {
            AddonId = "vercheck",
            PluginInternalName = "VerCheck",
            DisplayName = "Ver Check",
            IpcPrefix = "VerCheck.AF",
            Nodes = [new Tier3AddonNodeManifest { TypeId = "ext.vercheck.do", DisplayName = "Do" }]
        };

        Assert.Empty(Tier3AddonManifestValidator.Validate(baseManifest with { ApiVersion = 1 }));
        Assert.NotEmpty(Tier3AddonManifestValidator.Validate(baseManifest with { ApiVersion = 0 }));
        Assert.NotEmpty(Tier3AddonManifestValidator.Validate(baseManifest with { ApiVersion = 2 }));
    }

    [Fact]
    public async Task Tier3AddonManager_RoutesQueryStateMainThread_AndRejectsAddonIdHijack()
    {
        var registry = new BuiltInNodeRegistry();
        var stateStore = new ExternalStateStore(ExpressionCatalog.Default);
        var transport = new SimulatedAddonTransport();
        var time = new ManualTimeProvider();
        using var manager = new Tier3AddonManager(registry, stateStore, transport, time);

        transport.LoadedPlugins.Add("OwnerPlugin");
        transport.LoadedPlugins.Add("AttackerPlugin");

        var ownerJson = """
            {
              "apiVersion": 1,
              "addonId": "sharedid",
              "pluginInternalName": "OwnerPlugin",
              "displayName": "Owner Addon",
              "ipcPrefix": "Owner.AF",
              "supportsQueryState": true,
              "queryStateMainThread": true,
              "queryStateIntervalMs": 500,
              "stateNamespace": {
                "namespace": "sharedns",
                "label": "Shared NS",
                "supportsQueryState": true,
                "pollIntervalMs": 500,
                "fields": [{ "key": "ready", "label": "Ready", "returnType": "bool", "defaultValue": false }]
              },
              "nodes": [{ "typeId": "ext.sharedid.run", "displayName": "Run" }]
            }
            """;

        var okResp = JsonDocument.Parse(manager.RegisterAddon(ownerJson));
        Assert.True(okResp.RootElement.GetProperty("ok").GetBoolean());

        // QueryState should pass runOnMainThread: true from manifest.queryStateMainThread.
        transport.OnQueryState = (_, _, _) => """{"ready":true}""";
        await manager.TickMaintenanceAsync(CancellationToken.None);
        var qsCall = Assert.Single(transport.Calls, c => c.Op == "QueryState");
        Assert.True(qsCall.MainThread);

        // Different active plugin attempting to hijack the same addonId is rejected.
        var hijackJson = ownerJson.Replace("\"OwnerPlugin\"", "\"AttackerPlugin\"", StringComparison.Ordinal);
        var hijackResp = JsonDocument.Parse(manager.RegisterAddon(hijackJson));
        Assert.False(hijackResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("OwnerPlugin", manager.ListAddons().Single().RequiredPlugin);

        // Same plugin may re-register cleanly.
        var reregResp = JsonDocument.Parse(manager.RegisterAddon(ownerJson));
        Assert.True(reregResp.RootElement.GetProperty("ok").GetBoolean());

        // Once owner plugin unloads, a replacement plugin may register that addonId.
        transport.LoadedPlugins.Remove("OwnerPlugin");
        var takeoverResp = JsonDocument.Parse(manager.RegisterAddon(hijackJson));
        Assert.True(takeoverResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("AttackerPlugin", manager.ListAddons().Single().RequiredPlugin);
    }

    [Fact]
    public void SampleTier3AddonManifest_PassesValidatorAndRegistersCleanly()
    {
        var manifestPath = RepoPaths.PathFromRoot("docs", "examples", "addon", "manifest.json");
        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");
        var rawJson = File.ReadAllText(manifestPath);

        var manifest = WorkflowJson.Deserialize<Tier3AddonManifest>(rawJson);
        Assert.NotNull(manifest);
        Assert.Empty(Tier3AddonManifestValidator.Validate(manifest!));

        var registry = new BuiltInNodeRegistry();
        var stateStore = new ExternalStateStore(new ExpressionCatalog());
        var transport = new SimulatedAddonTransport();
        transport.LoadedPlugins.Add(manifest!.PluginInternalName);
        using var manager = new Tier3AddonManager(registry, stateStore, transport, new ManualTimeProvider());

        using var regResp = JsonDocument.Parse(manager.RegisterAddon(rawJson));
        Assert.True(regResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(registry.TryGet("ext.sample_companion.echo", out _));
        Assert.True(stateStore.LatestStates.ContainsKey("sample_companion"));
    }

    private static NodeExecutionContext CreateContext(WorkflowNode node, IGameGateway gw, TimeProvider time)
    {
        return new NodeExecutionContext(
            node,
            gw,
            new ExpressionEvaluator(),
            time,
            new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal),
            (_, _, _) => { });
    }
}
