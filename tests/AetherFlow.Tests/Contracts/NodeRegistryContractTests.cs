using System.Text.RegularExpressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class NodeRegistryContractTests
{
    private static readonly Regex HexColorRegex = new("^#[0-9a-fA-F]{6}$", RegexOptions.Compiled);

    [Fact]
    public void AllBuiltInHandlersSatisfySchemaPortColorAndDefaultContracts()
    {
        var registry = new BuiltInNodeRegistry();
        var defs = registry.GetDefinitions();

        Assert.Equal(22, defs.Count);
        Assert.Equal(defs.Count, defs.Select(d => d.TypeId).Distinct(StringComparer.Ordinal).Count());

        foreach (var def in defs)
        {
            Assert.True(registry.TryGet(def.TypeId, out var handler), $"Missing handler for '{def.TypeId}'.");
            Assert.Equal(def.TypeId, handler.TypeId);
            Assert.Equal(def, handler.Definition);

            Assert.False(string.IsNullOrWhiteSpace(def.DisplayName), $"{def.TypeId} DisplayName empty");
            Assert.False(string.IsNullOrWhiteSpace(def.Category), $"{def.TypeId} Category empty");
            Assert.False(string.IsNullOrWhiteSpace(def.Description), $"{def.TypeId} Description empty");
            Assert.Matches(HexColorRegex, def.AccentColor);

            // Unique port IDs within inputs and outputs
            Assert.Equal(def.ExecInputs.Count, def.ExecInputs.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(def.ExecOutputs.Count, def.ExecOutputs.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.NotEmpty(def.ExecOutputs);

            if (def.TypeId == "core.start")
                Assert.Empty(def.ExecInputs);
            else
                Assert.NotEmpty(def.ExecInputs);

            if (def.TypeId.StartsWith("game.", StringComparison.Ordinal))
                Assert.True(def.SupportsCompletionCondition, $"{def.TypeId} must support completion conditions.");
            else
                Assert.False(def.SupportsCompletionCondition, $"{def.TypeId} should not enable completion conditions by default.");

            if (def.SupportsCompletionCondition)
                Assert.Contains(def.ExecOutputs, p => string.Equals(p.Id, "exec.error", StringComparison.Ordinal));

            // Unique parameter keys & valid Select/Default contracts
            Assert.Equal(def.Parameters.Count, def.Parameters.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count());
            foreach (var param in def.Parameters)
            {
                Assert.False(string.IsNullOrWhiteSpace(param.Key));
                Assert.False(string.IsNullOrWhiteSpace(param.Label));

                if (param.FieldType == ParameterFieldType.Select)
                {
                    Assert.NotNull(param.Options);
                    Assert.NotEmpty(param.Options!);
                    Assert.Contains(param.Options!, o => o.Value == param.DefaultValue.AsString());
                }

                if (param.VisibleWhen is not null)
                {
                    Assert.False(string.IsNullOrWhiteSpace(param.VisibleWhen.ParamKey), $"{def.TypeId}.{param.Key} VisibleWhen.ParamKey empty");
                    Assert.NotEmpty(param.VisibleWhen.Values);
                    Assert.Contains(def.Parameters, p => string.Equals(p.Key, param.VisibleWhen.ParamKey, StringComparison.Ordinal));
                }

                // Default value kind matches declared field type
                switch (param.FieldType)
                {
                    case ParameterFieldType.Int:
                    case ParameterFieldType.NpcPicker:
                    case ParameterFieldType.ItemPicker:
                        Assert.Equal(WorkflowValueKind.Int, param.DefaultValue.Kind);
                        break;
                    case ParameterFieldType.Float:
                        Assert.True(param.DefaultValue.IsNumber);
                        break;
                    case ParameterFieldType.Bool:
                        Assert.Equal(WorkflowValueKind.Bool, param.DefaultValue.Kind);
                        break;
                    case ParameterFieldType.String:
                    case ParameterFieldType.Expression:
                    case ParameterFieldType.Select:
                    case ParameterFieldType.AddonPicker:
                    case ParameterFieldType.Code:
                        Assert.Equal(WorkflowValueKind.String, param.DefaultValue.Kind);
                        break;
                }
            }
        }
    }

    [Fact]
    public void ProtectsCoreAndGameNamespacesAndBuiltInProviderIdFromShadowing()
    {
        var registry = new BuiltInNodeRegistry();
        var rogueCore = new DelegateNodeHandler("core.start", (_, _) => Task.FromResult(NodeResult.Next()));
        var rogueCoreUpper = new DelegateNodeHandler("CORE.custom", (_, _) => Task.FromResult(NodeResult.Next()));
        var rogueGame = new DelegateNodeHandler("game.interactNpc", (_, _) => Task.FromResult(NodeResult.Next()));
        var rogueGameUpper = new DelegateNodeHandler("GAME.custom", (_, _) => Task.FromResult(NodeResult.Next()));

        Assert.Throws<InvalidOperationException>(() => registry.Register(rogueCore));
        Assert.Throws<InvalidOperationException>(() => registry.Register(rogueCoreUpper));
        Assert.Throws<InvalidOperationException>(() => registry.Register(rogueGame));
        Assert.Throws<InvalidOperationException>(() => registry.Register(rogueGameUpper));
        Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterProvider(new StaticNodeProvider("ext.rogueCore", rogueCore)));
        Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterProvider(new StaticNodeProvider("ext.rogueGame", rogueGame)));
        Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterProvider(new StaticNodeProvider(BuiltInNodeRegistry.BuiltInProviderId)));
        Assert.Throws<ArgumentException>(() =>
            registry.RegisterProvider(new StaticNodeProvider("   ")));
    }

    [Fact]
    public void SupportsDynamicProvidersCatalogChangedIsolationAndDuplicateRejection()
    {
        var registry = new BuiltInNodeRegistry();
        var notifications = 0;
        registry.CatalogChanged += () => throw new InvalidOperationException("bad subscriber");
        registry.CatalogChanged += () => Interlocked.Increment(ref notifications);

        var customA = new DelegateNodeHandler("pack.alpha", (_, _) => Task.FromResult(NodeResult.Next()));
        var customB = new DelegateNodeHandler("pack.beta", (_, _) => Task.FromResult(NodeResult.Next()));

        registry.RegisterProvider(new StaticNodeProvider("ext.pack1", customA, customB));

        Assert.Equal(1, notifications);
        Assert.True(registry.TryGet("pack.alpha", out _));
        Assert.True(registry.TryGet("pack.beta", out _));
        Assert.Contains("ext.pack1", registry.GetProviderIds());

        // Duplicate handler TypeId within a single provider must be rejected
        Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterProvider(new StaticNodeProvider("ext.dup", customA, customA)));

        // Unregister removes pack handlers and notifies
        Assert.True(registry.UnregisterProvider("ext.pack1"));
        Assert.Equal(2, notifications);
        Assert.False(registry.TryGet("pack.alpha", out _));
        Assert.False(registry.UnregisterProvider("ext.pack1"));
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task ConcurrentSnapshotReadsAndProviderMutationsAreThreadSafe()
    {
        var registry = new BuiltInNodeRegistry();
        using var cts = new CancellationTokenSource();

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 60; i++)
            {
                var h = new DelegateNodeHandler($"pack.node{i % 5}", (_, _) => Task.FromResult(NodeResult.Next()));
                registry.RegisterProvider(new StaticNodeProvider($"ext.p{i % 3}", h));
                if (i % 4 == 0)
                    registry.UnregisterProvider($"ext.p{(i + 1) % 3}");
            }
            cts.Cancel();
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var defs = registry.GetDefinitions();
                Assert.True(defs.Count >= 22);
                foreach (var d in defs)
                    Assert.False(string.IsNullOrEmpty(d.TypeId));
                Assert.True(registry.TryGet("core.start", out var _));
                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        await Task.WhenAll([writer, .. readers]).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
