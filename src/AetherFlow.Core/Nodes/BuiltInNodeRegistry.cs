using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

/// <summary>
/// Thread-safe node registry using immutable snapshot swaps.
/// Built-in core.* handlers are protected against shadowing by external registrations or providers.
/// </summary>
public sealed class BuiltInNodeRegistry : INodeRegistry
{
    public const string BuiltInProviderId = "core.builtin";
    private const string ReservedCorePrefix = "core.";
    private const string ReservedGamePrefix = "game.";

    private sealed record RegistrySnapshot(
        IReadOnlyDictionary<string, INodeHandler> Handlers,
        IReadOnlyList<NodeDefinition> Definitions);

    private readonly object _gate = new();
    private readonly List<INodeHandler> _builtInHandlers = [];
    private readonly Dictionary<string, INodeHandler> _directHandlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<INodeHandler>> _providers = new(StringComparer.Ordinal);
    private RegistrySnapshot _snapshot;

    public BuiltInNodeRegistry()
    {
        _builtInHandlers.AddRange(
        [
            new StartNodeHandler(),
            new IfNodeHandler(),
            new SwitchNodeHandler(),
            new WhileNodeHandler(),
            new ForNodeHandler(),
            new ForEachNodeHandler(),
            new DelayNodeHandler(),
            new WaitUntilNodeHandler(),
            new SubWorkflowNodeHandler(),
            new ReturnNodeHandler(),
            new SetVariableNodeHandler(),
            new TransformNodeHandler(),
            new CodeNodeHandler(),
            new LogNodeHandler(),
            new InteractNpcNodeHandler(),
            new TalkAdvanceNodeHandler(),
            new SelectMenuNodeHandler(),
            new SelectYesNoNodeHandler(),
            new CloseAddonsNodeHandler(),
            new LeveActionNodeHandler(),
            new HandOverItemNodeHandler(),
            new CompleteTurnInNodeHandler()
        ]);

        _snapshot = BuildSnapshotLocked();
    }

    public event Action? CatalogChanged;

    public void Register(INodeHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateExternalHandler(handler);

        lock (_gate)
        {
            _directHandlers[handler.TypeId] = handler;
            Volatile.Write(ref _snapshot, BuildSnapshotLocked());
        }

        RaiseCatalogChanged();
    }

    public void RegisterProvider(INodeProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.ProviderId))
            throw new ArgumentException("ProviderId cannot be empty.", nameof(provider));
        if (string.Equals(provider.ProviderId, BuiltInProviderId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"ProviderId '{BuiltInProviderId}' is reserved for built-in nodes.");

        var handlers = provider.GetHandlers() ?? [];
        var copy = new List<INodeHandler>(handlers.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var handler in handlers)
        {
            ArgumentNullException.ThrowIfNull(handler);
            ValidateExternalHandler(handler);
            if (!seen.Add(handler.TypeId))
                throw new InvalidOperationException($"Provider '{provider.ProviderId}' returned duplicate handler type '{handler.TypeId}'.");
            copy.Add(handler);
        }

        lock (_gate)
        {
            _providers[provider.ProviderId] = copy;
            Volatile.Write(ref _snapshot, BuildSnapshotLocked());
        }

        RaiseCatalogChanged();
    }

    public bool UnregisterProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return false;

        bool removed;
        lock (_gate)
        {
            removed = _providers.Remove(providerId);
            if (removed)
                Volatile.Write(ref _snapshot, BuildSnapshotLocked());
        }

        if (removed)
            RaiseCatalogChanged();

        return removed;
    }

    public IReadOnlyList<string> GetProviderIds()
    {
        lock (_gate)
        {
            var ids = new List<string>(_providers.Count + 1) { BuiltInProviderId };
            ids.AddRange(_providers.Keys.OrderBy(static k => k, StringComparer.Ordinal));
            return ids;
        }
    }

    public bool TryGet(string typeId, out INodeHandler handler)
    {
        if (string.IsNullOrEmpty(typeId))
        {
            handler = null!;
            return false;
        }

        var snap = Volatile.Read(ref _snapshot);
        return snap.Handlers.TryGetValue(typeId, out handler!);
    }

    public IReadOnlyList<NodeDefinition> GetDefinitions() => Volatile.Read(ref _snapshot).Definitions;

    private static void ValidateExternalHandler(INodeHandler handler)
    {
        if (string.IsNullOrWhiteSpace(handler.TypeId))
            throw new ArgumentException("Handler TypeId cannot be empty.", nameof(handler));

        if (handler.TypeId.StartsWith(ReservedCorePrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Cannot register third-party node handler '{handler.TypeId}' in reserved '{ReservedCorePrefix}*' namespace.");

        if (handler.TypeId.StartsWith(ReservedGamePrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Cannot register third-party node handler '{handler.TypeId}' in reserved '{ReservedGamePrefix}*' namespace.");

        if (!string.Equals(handler.TypeId, handler.Definition.TypeId, StringComparison.Ordinal))
            throw new ArgumentException($"Handler TypeId '{handler.TypeId}' does not match Definition.TypeId '{handler.Definition.TypeId}'.", nameof(handler));
    }

    private RegistrySnapshot BuildSnapshotLocked()
    {
        var map = new Dictionary<string, INodeHandler>(StringComparer.Ordinal);
        var order = new List<string>();

        void AddOrReplace(INodeHandler h)
        {
            if (!map.ContainsKey(h.TypeId))
                order.Add(h.TypeId);
            map[h.TypeId] = h;
        }

        foreach (var h in _builtInHandlers)
            AddOrReplace(h);

        foreach (var providerId in _providers.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            foreach (var h in _providers[providerId])
                AddOrReplace(h);
        }

        foreach (var h in _directHandlers.Values)
            AddOrReplace(h);

        var defs = new NodeDefinition[order.Count];
        for (var i = 0; i < order.Count; i++)
            defs[i] = map[order[i]].Definition;

        return new RegistrySnapshot(map, defs);
    }

    private void RaiseCatalogChanged()
    {
        var handlers = CatalogChanged;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch
            {
                // Isolate subscriber failures so registry mutations always finish cleanly.
            }
        }
    }
}
