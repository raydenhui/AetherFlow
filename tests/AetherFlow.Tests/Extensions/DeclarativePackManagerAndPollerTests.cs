using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class DeclarativePackManagerAndPollerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-packs-test-{Guid.NewGuid():N}");

    public DeclarativePackManagerAndPollerTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class DispatchedFakeIpcInvoker : IBatchIpcInvoker
    {
        private readonly MainThreadMicroDispatcher _dispatcher;
        public HashSet<string> LoadedPlugins { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int BatchCallCount;
        public int MainThreadDispatchCount;
        public int LastBatchThreadId = -1;
        public Func<IpcBatchFieldCall, WorkflowValue>? OnFieldRead { get; set; }

        public DispatchedFakeIpcInvoker(MainThreadMicroDispatcher dispatcher) => _dispatcher = dispatcher;

        public bool IsPluginLoaded(string pluginInternalName)
            => string.IsNullOrWhiteSpace(pluginInternalName) || LoadedPlugins.Contains(pluginInternalName);

        public Task<WorkflowValue> InvokeAsync(
            string gateName,
            IReadOnlyList<IpcTypedArg> args,
            string returnType,
            bool runOnMainThread,
            CancellationToken ct)
            => Task.FromResult(WorkflowValue.Null);

        public Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(
            IReadOnlyList<IpcBatchFieldCall> calls,
            bool runOnMainThread,
            CancellationToken ct)
        {
            Interlocked.Increment(ref BatchCallCount);
            IReadOnlyDictionary<string, WorkflowValue> Execute()
            {
                LastBatchThreadId = Environment.CurrentManagedThreadId;
                var map = new Dictionary<string, WorkflowValue>(calls.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var call in calls)
                    map[call.Key] = OnFieldRead is not null ? OnFieldRead(call) : WorkflowValue.FromBool(true);
                return map;
            }

            if (runOnMainThread)
            {
                Interlocked.Increment(ref MainThreadDispatchCount);
                return _dispatcher.DispatchAsync(Execute, ct);
            }

            return Task.FromResult(Execute());
        }
    }

    [Fact]
    public void ReloadPacks_LoadsExamplePacksIsolatesFaultyFilesAndPreservesGhostNodesOnUnload()
    {
        var examplesDir = RepoPaths.PathFromRoot("docs", "examples", "packs");
        File.Copy(Path.Combine(examplesDir, "vnavmesh.pack.json"), Path.Combine(_tempDir, "01-vnavmesh.pack.json"));
        File.Copy(Path.Combine(examplesDir, "lifestream.pack.json"), Path.Combine(_tempDir, "02-lifestream.pack.json"));
        File.WriteAllText(Path.Combine(_tempDir, "03-corrupt.pack.json"), "{ not valid json");
        // Colliding state namespace with vnavmesh must fail per-file without breaking vnavmesh or lifestream.
        File.WriteAllText(Path.Combine(_tempDir, "04-collision.pack.json"), """
            {
              "packSchemaVersion": 1,
              "packId": "collider",
              "name": "Collider Pack",
              "nodes": [
                {
                  "typeId": "pack.collider.noop",
                  "displayName": "Noop",
                  "ipc": { "mode": "call", "gate": "Collider.Noop", "returnType": "void" }
                }
              ],
              "stateProviders": [
                {
                  "namespace": "vnavmesh",
                  "label": "Duplicate",
                  "fields": [{ "key": "x", "gate": "Collider.X", "returnType": "bool", "defaultValue": false }]
                }
              ]
            }
            """);

        using var dispatcher = new MainThreadMicroDispatcher();
        var ipc = new DispatchedFakeIpcInvoker(dispatcher);
        ipc.LoadedPlugins.Add("vnavmesh"); // Lifestream intentionally not loaded

        var registry = new BuiltInNodeRegistry();
        var catalog = new ExpressionCatalog();
        var stateStore = new ExternalStateStore(catalog);
        var warnings = new List<string>();

        using var manager = new DeclarativePackManager(_tempDir, registry, stateStore, ipc, msg => warnings.Add(msg));
        var summaries = manager.ReloadPacks();

        Assert.Equal(4, summaries.Count);

        var vnav = summaries.Single(s => s.Id == "vnavmesh");
        Assert.Equal("Active", vnav.Status);
        Assert.Equal(2, vnav.NodeCount);
        Assert.Equal(2, vnav.StateFieldCount);

        var ls = summaries.Single(s => s.Id == "lifestream");
        Assert.Equal("PluginMissing", ls.Status);
        Assert.Equal(2, ls.NodeCount);
        Assert.Equal(1, ls.StateFieldCount);

        var corrupt = summaries.Single(s => s.SourceFile == "03-corrupt.pack.json");
        Assert.Equal("Faulted", corrupt.Status);
        Assert.Contains("Malformed JSON", corrupt.Error!, StringComparison.Ordinal);

        var collider = summaries.Single(s => s.Id == "collider");
        Assert.Equal("Faulted", collider.Status);
        Assert.Contains("already registered", collider.Error!, StringComparison.OrdinalIgnoreCase);

        // Valid packs registered into BuiltInNodeRegistry and ExpressionCatalog despite faulty siblings.
        Assert.True(registry.TryGet("pack.vnavmesh.moveTo", out _));
        Assert.True(registry.TryGet("pack.lifestream.executeCommand", out _));
        Assert.False(registry.TryGet("pack.collider.noop", out _));
        Assert.Contains(catalog.GetSymbols(), s => s.Id == "ext.vnavmesh.isReady");
        Assert.Contains(catalog.GetSymbols(), s => s.Id == "ext.lifestream.isBusy");
        Assert.True(warnings.Count >= 2);

        // Workflow using pack.vnavmesh.moveTo validates cleanly while loaded.
        var wf = new WorkflowGraph
        {
            Id = "wf-ghost-check",
            Name = "Ghost Check",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "mv",
                    Type = "pack.vnavmesh.moveTo",
                    Config = new() { ["x"] = WorkflowValue.FromDouble(42.0) }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "mv", ToPort = "exec.in" }]
        };
        Assert.Empty(WorkflowValidator.ValidateForRun(wf, registry));

        // Remove vnavmesh pack and reload -> Ghost Node behavior (ValidateForSave warns, ValidateForRun blocks).
        File.Delete(Path.Combine(_tempDir, "01-vnavmesh.pack.json"));
        File.Delete(Path.Combine(_tempDir, "04-collision.pack.json"));
        manager.ReloadPacks();

        Assert.False(registry.TryGet("pack.vnavmesh.moveTo", out _));
        Assert.DoesNotContain(catalog.GetSymbols(), s => s.Id.StartsWith("ext.vnavmesh.", StringComparison.Ordinal));

        var saveIssues = WorkflowValidator.ValidateForSave(wf, registry);
        Assert.DoesNotContain(saveIssues, i => i.Severity == ValidationSeverity.Error);
        Assert.Contains(saveIssues, i => i.Severity == ValidationSeverity.Warning && i.NodeId == "mv");

        var runIssues = WorkflowValidator.ValidateForRun(wf, registry);
        Assert.Contains(runIssues, i => i.Severity == ValidationSeverity.Error && i.NodeId == "mv");
        Assert.Equal(42.0, wf.Nodes[1].Config["x"].AsDouble()); // Raw config preserved!

        // Disposing the manager must unregister remaining packs (lifestream) from registry and catalog cleanly.
        manager.Dispose();
        Assert.False(registry.TryGet("pack.lifestream.executeCommand", out _));
        Assert.DoesNotContain(catalog.GetSymbols(), s => s.Id.StartsWith("ext.lifestream.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PackStatePollScheduler_Enforces250msClampSingleOpBatchingOffMainThreadContinuationAndCircuitBreaker()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 64, time: new ManualTimeProvider());
        var ipc = new DispatchedFakeIpcInvoker(dispatcher);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new ExternalStateStore(time: time);
        var warnings = new List<string>();

        var fields = Enumerable.Range(1, 5)
            .Select(i => new PackStateFieldManifest
            {
                Key = $"f{i}",
                Label = $"Field {i}",
                Gate = $"Demo.Field{i}",
                MainThread = true,
                ReturnType = "int",
                DefaultValue = WorkflowValue.FromInt(0)
            })
            .ToArray();

        Assert.True(store.TryRegisterNamespace(new ExternalNamespaceManifest(
            "demo",
            "Demo",
            "pack.demo",
            fields.Select(static f => new ExternalStateFieldDescriptor(f.Key, f.Label, f.ReturnType, f.DefaultValue)).ToArray(),
            RequiredPlugin: "DemoPlugin",
            PollIntervalMs: 50), out _));

        // Spec asks for 50 ms -> scheduler must clamp strictly >= 250 ms!
        var spec = new PackStatePollSpec("demo", "demo", "DemoPlugin", PollIntervalMs: 50, Fields: fields);
        var scheduler = new PackStatePollScheduler(store, ipc, time, msg => warnings.Add(msg));

        // 1. Plugin not loaded -> skips IPC completely (0 micro-dispatch ops) and sets PluginMissing.
        await scheduler.TickAsync([spec], CancellationToken.None);
        Assert.Equal(0, ipc.BatchCallCount);
        Assert.Equal(0, ipc.MainThreadDispatchCount);
        Assert.Equal("PluginMissing", store.LatestStates["demo"].Status);

        // Advancing only 249 ms must NOT poll again (250 ms minimum clamp!).
        ipc.LoadedPlugins.Add("DemoPlugin");
        time.Advance(TimeSpan.FromMilliseconds(249));
        await scheduler.TickAsync([spec], CancellationToken.None);
        Assert.Equal(0, ipc.BatchCallCount);

        // 2. Advance +1 ms (total 250 ms) with a dedicated fake main thread draining MainThreadMicroDispatcher.
        using var stopFakeMain = new CancellationTokenSource();
        using var drainRecorded = new SemaphoreSlim(0, int.MaxValue);
        var fakeMainThreadId = -1;
        var drainedOps = 0;
        var fakeMain = new Thread(() =>
        {
            fakeMainThreadId = Environment.CurrentManagedThreadId;
            while (!stopFakeMain.IsCancellationRequested)
            {
                var n = dispatcher.Drain(maxOps: 2, maxBudgetMs: 0.5);
                if (n > 0)
                {
                    Interlocked.Add(ref drainedOps, n);
                    drainRecorded.Release(n);
                }
                Thread.Sleep(2);
            }
        })
        { IsBackground = true };
        fakeMain.Start();

        try
        {
            ipc.OnFieldRead = call => WorkflowValue.FromInt(int.Parse(call.Key[1..]));
            time.Advance(TimeSpan.FromMilliseconds(1));

            var continuationThreadId = -1;
            await Task.Run(async () =>
            {
                await scheduler.TickAsync([spec], CancellationToken.None).ConfigureAwait(false);
                continuationThreadId = Environment.CurrentManagedThreadId;
            }).WaitAsync(TimeSpan.FromSeconds(5));

            // All 5 fields executed in EXACTLY 1 micro-dispatch op on fakeMainThread, continuation ran off-thread!
            Assert.Equal(1, ipc.BatchCallCount);
            Assert.Equal(1, ipc.MainThreadDispatchCount);
            Assert.True(await drainRecorded.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, Volatile.Read(ref drainedOps));
            Assert.Equal(fakeMainThreadId, ipc.LastBatchThreadId);
            Assert.NotEqual(fakeMainThreadId, continuationThreadId);
            Assert.Equal("Active", store.LatestStates["demo"].Status);
            Assert.Equal(5, store.LatestValueMap!["demo"]["f5"].AsInt());

            // 3. Circuit breaker: 3 consecutive failures -> marks Faulted, logs warning ONCE, backs off 5 s.
            ipc.OnFieldRead = _ => throw new IpcInvocationException("IPC_ERROR", "simulated boom");

            for (var errNum = 1; errNum <= 3; errNum++)
            {
                time.Advance(TimeSpan.FromMilliseconds(250));
                await scheduler.TickAsync([spec], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Equal(4, ipc.BatchCallCount);
            Assert.Equal("Faulted", store.LatestStates["demo"].Status);
            Assert.Single(warnings);

            // During 5 s backoff (4999 ms elapsed), scheduler must NOT poll!
            time.Advance(TimeSpan.FromMilliseconds(4999));
            await scheduler.TickAsync([spec], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, ipc.BatchCallCount);

            // After 5000 ms, another failure still does NOT spam warnings (still 1 warning!).
            time.Advance(TimeSpan.FromMilliseconds(1));
            await scheduler.TickAsync([spec], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(5, ipc.BatchCallCount);
            Assert.Single(warnings);

            // After another 5 s backoff, a successful poll resets the breaker and restores Active!
            ipc.OnFieldRead = call => WorkflowValue.FromInt(99);
            time.Advance(TimeSpan.FromSeconds(5));
            await scheduler.TickAsync([spec], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(6, ipc.BatchCallCount);
            Assert.Equal("Active", store.LatestStates["demo"].Status);
            Assert.Equal(99, store.LatestValueMap!["demo"]["f1"].AsInt());
        }
        finally
        {
            stopFakeMain.Cancel();
            fakeMain.Join(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public void SamplePackCatalog_MatchesDocsExamplesAndValidatesCleanly()
    {
        var samples = SamplePackCatalog.GetSamples();
        Assert.Equal(2, samples.Count);
        Assert.Equal(["vnavmesh", "lifestream"], samples.Select(static s => s.PackId).ToArray());

        foreach (var sample in samples)
        {
            Assert.True(SamplePackCatalog.TryGetSampleJson(sample.PackId, out var info, out var embeddedJson));
            Assert.Equal(sample.PackId, info.PackId);

            var manifest = WorkflowJson.Deserialize<PackManifest>(embeddedJson);
            Assert.NotNull(manifest);
            Assert.Empty(PackManifestValidator.Validate(manifest!));

            var docsPath = RepoPaths.PathFromRoot("docs", "examples", "packs", sample.FileName);
            Assert.True(File.Exists(docsPath), $"Missing {docsPath}");
            var docsJson = File.ReadAllText(docsPath);
            Assert.Equal(docsJson, embeddedJson);
        }
    }

    [Fact]
    public void DeclarativePackManager_InstallSamplePack_IsAtomicAndTracksInstalledState()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"af-sample-inst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var registry = new BuiltInNodeRegistry();
            var store = new ExternalStateStore(new ExpressionCatalog());
            var ipc = new DispatchedFakeIpcInvoker(new MainThreadMicroDispatcher());
            ipc.LoadedPlugins.Add("vnavmesh");
            using var manager = new DeclarativePackManager(dir, registry, store, ipc);

            Assert.All(manager.ListSamplePacks(), static s => Assert.False(s.Installed));

            var res = manager.InstallSamplePack("vnavmesh", overwrite: false);
            Assert.True(res.Installed);
            Assert.Equal("vnavmesh", res.PackId);
            Assert.Equal("vnavmesh.pack.json", res.FileName);
            Assert.True(File.Exists(Path.Combine(dir, "vnavmesh.pack.json")));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.True(manager.ListSamplePacks().Single(static s => s.PackId == "vnavmesh").Installed);
            Assert.True(registry.TryGet("pack.vnavmesh.moveTo", out _));

            // Duplicate without overwrite must throw cleanly.
            Assert.Throws<InvalidOperationException>(() => manager.InstallSamplePack("vnavmesh", overwrite: false));

            // With overwrite it succeeds cleanly.
            var reinstalled = manager.InstallSamplePack("vnavmesh", overwrite: true);
            Assert.True(reinstalled.Installed);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DeclarativePackManager_ImportPackJson_RejectsInvalidOrOversizedWithoutWritingAndHotReloadsValid()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"af-import-pack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var registry = new BuiltInNodeRegistry();
            var store = new ExternalStateStore(new ExpressionCatalog());
            var ipc = new DispatchedFakeIpcInvoker(new MainThreadMicroDispatcher());
            using var manager = new DeclarativePackManager(dir, registry, store, ipc);

            Assert.Throws<InvalidOperationException>(() => manager.ImportPackJson("{bad json"));
            Assert.Throws<InvalidOperationException>(() => manager.ImportPackJson("""{"packSchemaVersion":1,"packId":"bad"}"""));
            Assert.Throws<InvalidOperationException>(() => manager.ImportPackJson(new string('a', (1024 * 1024) + 16)));
            Assert.Empty(Directory.GetFiles(dir));

            var validJson = """
                {
                  "packSchemaVersion": 1,
                  "packId": "custom_demo",
                  "name": "Custom Demo",
                  "version": "1.2.3",
                  "nodes": [
                    {
                      "typeId": "pack.custom_demo.ping",
                      "displayName": "Ping",
                      "parameters": [],
                      "ipc": {
                        "mode": "call",
                        "gate": "CustomDemo.Ping",
                        "returnType": "bool"
                      }
                    }
                  ]
                }
                """;

            var res = manager.ImportPackJson(validJson, overwrite: false);
            Assert.True(res.Installed);
            Assert.Equal("custom_demo.pack.json", res.FileName);
            Assert.True(registry.TryGet("pack.custom_demo.ping", out _));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
