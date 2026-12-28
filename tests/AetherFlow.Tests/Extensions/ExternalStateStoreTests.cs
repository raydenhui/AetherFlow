using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class ExternalStateStoreTests
{
    [Fact]
    public void TryRegisterNamespace_RegistersSymbolsValuesAndRejectsCaseInsensitiveDuplicateCollisions()
    {
        var catalog = new ExpressionCatalog();
        var catalogChanges = 0;
        catalog.CatalogChanged += () => Interlocked.Increment(ref catalogChanges);

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new ExternalStateStore(catalog, time);
        var schemaChanges = 0;
        store.SchemaChanged += () => Interlocked.Increment(ref schemaChanges);

        var manifest = new ExternalNamespaceManifest(
            NamespaceId: "vnavmesh",
            Label: "vnavmesh",
            OwnerId: "pack.vnavmesh",
            Fields:
            [
                new ExternalStateFieldDescriptor("isReady", "NavMesh Ready", "bool", WorkflowValue.FromBool(false)),
                new ExternalStateFieldDescriptor("isMoving", "Path Running", "bool", WorkflowValue.FromBool(false))
            ]);

        Assert.True(store.TryRegisterNamespace(manifest, out var err));
        Assert.Null(err);
        Assert.Equal(1, schemaChanges);
        Assert.Equal(1, catalogChanges);

        // Duplicate registration (exact and different casing) must fail cleanly without overwriting.
        var colliding = manifest with { NamespaceId = "VNavMesh", OwnerId = "ext.rogue" };
        Assert.False(store.TryRegisterNamespace(colliding, out var dupErr));
        Assert.Contains("already registered", dupErr!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("pack.vnavmesh", store.LatestStates["vnavmesh"].OwnerId);
        Assert.Equal(1, schemaChanges);

        // Descriptors and ExpressionCatalog contain ext.vnavmesh.* symbols.
        var symbols = catalog.GetSymbols();
        Assert.Contains(symbols, s => s.Id == "ext.vnavmesh.isReady" && s.Group == "Extensions");
        Assert.Contains(symbols, s => s.Id == "ext.vnavmesh.isMoving" && s.Group == "Extensions");
        Assert.Equal(2, store.GetDescriptors().Count);

        // Unregister removes symbols, clears LatestValueMap to null, and notifies.
        store.UnregisterNamespace("vnavmesh");
        Assert.Null(store.LatestValueMap);
        Assert.Empty(store.LatestStates);
        Assert.DoesNotContain(catalog.GetSymbols(), s => s.Id.StartsWith("ext.vnavmesh.", StringComparison.Ordinal));
        Assert.Equal(2, schemaChanges);
        Assert.Equal(2, catalogChanges);
    }

    [Fact]
    public void TryRegisterNamespace_RejectsInvalidIdsEmptyFieldsDuplicateFieldsAndOverCap()
    {
        var store = new ExternalStateStore();

        Assert.False(store.TryRegisterNamespace(new ExternalNamespaceManifest("", "Empty", "o", [new("a", "A", "bool", WorkflowValue.FromBool(false))]), out _));
        Assert.False(store.TryRegisterNamespace(new ExternalNamespaceManifest("bad.ns!", "Bad", "o", [new("a", "A", "bool", WorkflowValue.FromBool(false))]), out _));
        Assert.False(store.TryRegisterNamespace(new ExternalNamespaceManifest("valid", "EmptyFields", "o", []), out _));
        Assert.False(store.TryRegisterNamespace(new ExternalNamespaceManifest("valid", "DupField", "o",
            [new("dup", "A", "bool", WorkflowValue.FromBool(false)), new("DUP", "B", "bool", WorkflowValue.FromBool(true))]), out _));

        var tooMany = Enumerable.Range(0, ExternalStateStore.MaxFieldsPerNamespace + 1)
            .Select(i => new ExternalStateFieldDescriptor($"f{i}", $"F{i}", "int", WorkflowValue.FromInt(i)))
            .ToArray();
        Assert.False(store.TryRegisterNamespace(new ExternalNamespaceManifest("overcap", "OverCap", "o", tooMany), out var capErr));
        Assert.Contains("maximum", capErr!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpdateValues_PreservesLatestValueMapReferenceWhenValuesUnchangedAndEmitsStatusChangedOnlyOnTransition()
    {
        var store = new ExternalStateStore();
        var statusEvents = 0;
        store.StatusChanged += () => Interlocked.Increment(ref statusEvents);

        Assert.True(store.TryRegisterNamespace(new ExternalNamespaceManifest(
            "lifestream",
            "Lifestream",
            "pack.lifestream",
            [new("isBusy", "Busy", "bool", WorkflowValue.FromBool(false))]), out _));

        var initialMap = store.LatestValueMap;
        Assert.NotNull(initialMap);

        // Status changes Pending -> Active with same value: LatestValueMap reference stays identical, StatusChanged fires once.
        store.UpdateValues("lifestream", new Dictionary<string, WorkflowValue> { ["isBusy"] = WorkflowValue.FromBool(false) }, "Active", null);
        Assert.Same(initialMap, store.LatestValueMap);
        Assert.Equal(1, statusEvents);

        // Identical update is a complete no-op.
        store.UpdateValues("lifestream", new Dictionary<string, WorkflowValue> { ["isBusy"] = WorkflowValue.FromBool(false) }, "Active", null);
        Assert.Same(initialMap, store.LatestValueMap);
        Assert.Equal(1, statusEvents);

        // Value change swaps LatestValueMap cleanly without emitting StatusChanged.
        store.UpdateValues("lifestream", new Dictionary<string, WorkflowValue> { ["isBusy"] = WorkflowValue.FromBool(true) }, "Active", null);
        Assert.NotSame(initialMap, store.LatestValueMap);
        Assert.True(store.LatestValueMap!["lifestream"]["isBusy"].AsBool());
        Assert.Equal(1, statusEvents);

        // Fault transition with empty values keeps value map reference and emits StatusChanged.
        var afterTrueMap = store.LatestValueMap;
        store.UpdateValues("lifestream", new Dictionary<string, WorkflowValue>(), "Faulted", "IPC timeout");
        Assert.Same(afterTrueMap, store.LatestValueMap);
        Assert.Equal(2, statusEvents);
        Assert.Equal("Faulted", store.LatestStates["lifestream"].Status);
        Assert.Equal("IPC timeout", store.LatestStates["lifestream"].LastError);
    }

    [Fact]
    public async Task ExpressionEvaluator_ResolvesExtNamespaceValuesLockFreeFromSnapshot()
    {
        var store = new ExternalStateStore();
        Assert.True(store.TryRegisterNamespace(new ExternalNamespaceManifest(
            "vnavmesh",
            "vnavmesh",
            "pack.vnavmesh",
            [
                new("isReady", "Ready", "bool", WorkflowValue.FromBool(false)),
                new("progress", "Progress", "double", WorkflowValue.FromDouble(0.0))
            ]), out _));

        store.UpdateValues(
            "vnavmesh",
            new Dictionary<string, WorkflowValue>
            {
                ["isReady"] = WorkflowValue.FromBool(true),
                ["progress"] = WorkflowValue.FromDouble(0.75)
            },
            "Active");

        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                ExtensionValues = store.LatestValueMap
            }
        };

        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(),
            gw);

        var result = await eval.EvaluateAsync("ext.vnavmesh.isReady && ext.vnavmesh.progress >= 0.5", ctx, CancellationToken.None);
        Assert.True(result.AsBool());
    }

    [Fact]
    public async Task ConcurrentUpdatesAndSnapshotReads_RemainThreadSafe()
    {
        var store = new ExternalStateStore();
        using var cts = new CancellationTokenSource();

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 80; i++)
            {
                var ns = $"extns_{i % 4}";
                store.TryRegisterNamespace(new ExternalNamespaceManifest(
                    ns,
                    ns,
                    $"owner.{ns}",
                    [new("counter", "Counter", "int", WorkflowValue.FromInt(0))]), out _);
                store.UpdateValues(ns, new Dictionary<string, WorkflowValue> { ["counter"] = WorkflowValue.FromInt(i) }, "Active");
                if (i % 5 == 0)
                    store.UnregisterNamespace($"extns_{(i + 1) % 4}");
            }
            cts.Cancel();
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var states = store.LatestStates;
                var map = store.LatestValueMap;
                var desc = store.GetDescriptors();
                Assert.NotNull(states);
                Assert.NotNull(desc);
                if (map is not null)
                {
                    foreach (var kv in map)
                        Assert.NotNull(kv.Value);
                }

                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        await Task.WhenAll([writer, .. readers]).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
