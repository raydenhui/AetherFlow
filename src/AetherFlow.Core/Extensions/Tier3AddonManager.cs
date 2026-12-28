using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Pure-Core lifecycle manager for Tier 3 Standalone Dalamud Plugin Addons.
/// Handles JSON manifest validation and registration, 64 KiB capped <c>PushState</c> ingestion,
/// optional <c>&gt;= 500 ms</c> <c>QueryState</c> pull fallback with circuit breaker, and
/// 2 s unload watchdog + <c>IPC_NOT_READY</c> orphan cleanup.
/// </summary>
public sealed class Tier3AddonManager : IDisposable
{
    public static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(2);
    public const int QueryStateCircuitBreakerFailures = 3;
    public static readonly TimeSpan QueryStateCircuitBreakerBackoff = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyDictionary<string, WorkflowValue> EmptyValues =
        new Dictionary<string, WorkflowValue>(0, StringComparer.OrdinalIgnoreCase);

    private sealed class AddonNodeProvider(string providerId, IReadOnlyList<INodeHandler> handlers) : INodeProvider
    {
        public string ProviderId => providerId;
        public IReadOnlyList<INodeHandler> GetHandlers() => handlers;
    }

    private sealed class RegisteredAddonEntry
    {
        public required Tier3AddonManifest Manifest { get; init; }
        public required string AddonId { get; init; }
        public required string ProviderId { get; init; }
        public string? StateNamespaceId { get; init; }
        public int StateFieldCount { get; init; }
        public bool SupportsQueryState { get; init; }
        public bool QueryStateMainThread { get; init; }
        public int QueryStateIntervalMs { get; init; }
        public DateTimeOffset NextQueryStateUtc;
        public int QueryStateConsecutiveErrors;
        public bool QueryStateLoggedBreaker;
    }

    private readonly object _gate = new();
    private readonly BuiltInNodeRegistry _registry;
    private readonly IExternalStateStore _stateStore;
    private readonly ITier3AddonTransport _transport;
    private readonly TimeProvider _time;
    private readonly Action<string>? _onWarning;

    private readonly Dictionary<string, RegisteredAddonEntry> _addons = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<RegisteredAddonEntry> _snapshot = [];
    private DateTimeOffset _nextWatchdogCheckUtc;
    private bool _disposed;

    public Tier3AddonManager(
        BuiltInNodeRegistry registry,
        IExternalStateStore stateStore,
        ITier3AddonTransport transport,
        TimeProvider? time = null,
        Action<string>? onWarning = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _time = time ?? TimeProvider.System;
        _onWarning = onWarning;

        if (_stateStore is ExternalStateStore concreteStore)
            concreteStore.StatusChanged += OnExternalStateStatusChanged;
    }

    public event Action? AddonsChanged;

    public string RegisterAddon(string manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return SerializeResponse(false, "Addon manifest JSON cannot be empty.");

        if (Encoding.UTF8.GetByteCount(manifestJson) > Tier3AddonManifest.MaxManifestBytes)
            return SerializeResponse(false, $"Addon manifest exceeds maximum size of {Tier3AddonManifest.MaxManifestBytes} bytes.");

        Tier3AddonManifest? manifest;
        try
        {
            manifest = WorkflowJson.Deserialize<Tier3AddonManifest>(manifestJson);
        }
        catch (JsonException ex)
        {
            return SerializeResponse(false, $"Malformed addon manifest JSON: {ex.Message}");
        }

        if (manifest is null)
            return SerializeResponse(false, "Addon manifest JSON deserialized to null.");

        var validationErrors = Tier3AddonManifestValidator.Validate(manifest);
        if (validationErrors.Count > 0)
            return SerializeResponse(false, string.Join(" ", validationErrors));

        var addonId = manifest.AddonId.Trim();
        var incomingPlugin = manifest.PluginInternalName.Trim();
        var providerId = $"ext.{addonId}";
        var nodes = manifest.Nodes ?? [];
        var stateSpec = Tier3AddonManifestValidator.ResolveEffectiveStateManifest(manifest);

        lock (_gate)
        {
            if (_disposed)
                return SerializeResponse(false, "AetherFlow addon host is shutting down.");

            // If this addonId is re-registering (for example after OnHostReady), reject hijack by a different active plugin.
            if (_addons.TryGetValue(addonId, out var previous))
            {
                if (!string.Equals(previous.Manifest.PluginInternalName, incomingPlugin, StringComparison.OrdinalIgnoreCase) &&
                    _transport.IsPluginLoaded(previous.Manifest.PluginInternalName))
                {
                    return SerializeResponse(
                        false,
                        $"Addon id '{addonId}' is already registered by active plugin '{previous.Manifest.PluginInternalName}'.");
                }
                UnregisterEntryLocked(previous);
            }

            string? registeredNamespace = null;
            var stateFieldCount = 0;
            var supportsQueryState = false;
            var queryStateIntervalMs = Tier3AddonManifest.MinQueryStateIntervalMs;

            if (stateSpec is not null)
            {
                var fields = stateSpec.Fields ?? [];
                var fieldDescriptors = fields.Select(static f => new ExternalStateFieldDescriptor(
                    Key: f.Key.Trim(),
                    Label: string.IsNullOrWhiteSpace(f.Label) ? f.Key.Trim() : f.Label.Trim(),
                    ReturnType: string.IsNullOrWhiteSpace(f.ReturnType) ? "string" : f.ReturnType.Trim(),
                    DefaultValue: f.DefaultValue,
                    Description: f.Description)).ToArray();

                var nsManifest = new ExternalNamespaceManifest(
                    NamespaceId: stateSpec.Namespace.Trim(),
                    Label: string.IsNullOrWhiteSpace(stateSpec.Label) ? stateSpec.Namespace.Trim() : stateSpec.Label.Trim(),
                    OwnerId: providerId,
                    Fields: fieldDescriptors,
                    RequiredPlugin: incomingPlugin,
                    PollIntervalMs: Math.Max(Tier3AddonManifest.MinQueryStateIntervalMs, stateSpec.PollIntervalMs));

                if (!_stateStore.TryRegisterNamespace(nsManifest, out var nsErr))
                    return SerializeResponse(false, nsErr ?? $"State namespace collision for '{stateSpec.Namespace}'.");

                registeredNamespace = nsManifest.NamespaceId;
                stateFieldCount = fieldDescriptors.Length;
                supportsQueryState = stateSpec.SupportsQueryState;
                queryStateIntervalMs = nsManifest.PollIntervalMs;
            }

            try
            {
                if (nodes.Count > 0)
                {
                    var handlers = new List<INodeHandler>(nodes.Count);
                    foreach (var nodeSpec in nodes)
                        handlers.Add(new Tier3AddonNodeHandler(manifest, nodeSpec, _transport, HandleOrphanDetected));

                    _registry.RegisterProvider(new AddonNodeProvider(providerId, handlers));
                }
            }
            catch (Exception ex)
            {
                if (registeredNamespace is not null)
                    _stateStore.UnregisterNamespace(registeredNamespace);
                return SerializeResponse(false, ex.Message);
            }

            _addons[addonId] = new RegisteredAddonEntry
            {
                Manifest = manifest with
                {
                    AddonId = addonId,
                    PluginInternalName = incomingPlugin,
                    DisplayName = manifest.DisplayName.Trim(),
                    Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim(),
                    IpcPrefix = manifest.IpcPrefix.Trim()
                },
                AddonId = addonId,
                ProviderId = providerId,
                StateNamespaceId = registeredNamespace,
                StateFieldCount = stateFieldCount,
                SupportsQueryState = supportsQueryState,
                QueryStateMainThread = manifest.QueryStateMainThread,
                QueryStateIntervalMs = queryStateIntervalMs,
                NextQueryStateUtc = _time.GetUtcNow()
            };

            RebuildSnapshotLocked();
        }

        _transport.InvalidatePluginCache();
        RaiseAddonsChanged();
        return SerializeResponse(true);
    }

    public bool UnregisterAddon(string addonId)
    {
        if (string.IsNullOrWhiteSpace(addonId))
            return false;

        var key = addonId.Trim();
        bool removed;
        lock (_gate)
        {
            if (_addons.TryGetValue(key, out var entry))
            {
                UnregisterEntryLocked(entry);
                RebuildSnapshotLocked();
                removed = true;
            }
            else
            {
                removed = false;
            }
        }

        if (removed)
            RaiseAddonsChanged();

        return removed;
    }

    public bool PushState(string addonId, string stateJson)
    {
        if (string.IsNullOrWhiteSpace(addonId) || string.IsNullOrWhiteSpace(stateJson))
            return false;

        if (Encoding.UTF8.GetByteCount(stateJson) > Tier3AddonManifest.MaxPushStateBytes)
            return false;

        string? namespaceId;
        lock (_gate)
        {
            if (_disposed || !_addons.TryGetValue(addonId.Trim(), out var entry) || entry.StateNamespaceId is null)
                return false;
            namespaceId = entry.StateNamespaceId;
        }

        if (!TryParseStateObject(stateJson, out var values))
            return false;

        _stateStore.UpdateValues(namespaceId, values, "Active", null);
        return true;
    }

    public IReadOnlyList<ExtensionSummary> ListAddons()
    {
        var entries = Volatile.Read(ref _snapshot);
        if (entries.Count == 0)
            return [];

        var extStates = _stateStore.LatestStates;
        var list = new ExtensionSummary[entries.Count];

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var m = entry.Manifest;
            string status;
            string? error = null;

            if (!_transport.IsPluginLoaded(m.PluginInternalName))
            {
                status = "PluginMissing";
                error = $"Plugin '{m.PluginInternalName}' is not currently loaded.";
            }
            else if (entry.StateNamespaceId is not null &&
                     extStates.TryGetValue(entry.StateNamespaceId, out var st) &&
                     string.Equals(st.Status, "Faulted", StringComparison.Ordinal))
            {
                status = "Faulted";
                error = st.LastError ?? $"State provider '{entry.StateNamespaceId}' faulted.";
            }
            else
            {
                status = "Active";
            }

            list[i] = new ExtensionSummary(
                Id: entry.AddonId,
                Name: m.DisplayName,
                Version: m.Version,
                Tier: "tier3-addon",
                Status: status,
                RequiredPlugin: m.PluginInternalName,
                NodeCount: m.Nodes?.Count ?? 0,
                StateFieldCount: entry.StateFieldCount,
                StateNamespaces: entry.StateNamespaceId is not null ? [entry.StateNamespaceId] : [],
                SourceFile: m.IpcPrefix,
                Error: error);
        }

        return list;
    }

    /// <summary>
    /// Runs the 2 s unload watchdog (removing addons whose Dalamud plugin unloaded or crashed)
    /// and polls optional <c>{ipcPrefix}.QueryState</c> fallbacks at <c>&gt;= 500 ms</c>.
    /// </summary>
    public async Task TickMaintenanceAsync(CancellationToken ct)
    {
        var entries = Volatile.Read(ref _snapshot);
        if (entries.Count == 0)
            return;

        var now = _time.GetUtcNow();

        // 1. Unload watchdog every 2 seconds.
        if (now >= _nextWatchdogCheckUtc)
        {
            _nextWatchdogCheckUtc = now + WatchdogInterval;
            _transport.InvalidatePluginCache();

            List<string>? orphaned = null;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!_transport.IsPluginLoaded(entry.Manifest.PluginInternalName))
                {
                    orphaned ??= [];
                    orphaned.Add(entry.AddonId);
                }
            }

            if (orphaned is not null)
            {
                foreach (var addonId in orphaned)
                {
                    if (UnregisterAddon(addonId))
                        _onWarning?.Invoke($"Tier 3 addon '{addonId}' plugin unloaded; cleaned up nodes and state namespace.");
                }
                entries = Volatile.Read(ref _snapshot);
            }
        }

        // 2. Optional QueryState pull fallback (>= 500 ms, circuit-breaker protected).
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (!entry.SupportsQueryState || entry.StateNamespaceId is null)
                continue;

            if (now < entry.NextQueryStateUtc)
                continue;

            var intervalMs = Math.Max(Tier3AddonManifest.MinQueryStateIntervalMs, entry.QueryStateIntervalMs);
            entry.NextQueryStateUtc = now + TimeSpan.FromMilliseconds(intervalMs);

            if (!_transport.IsPluginLoaded(entry.Manifest.PluginInternalName))
                continue;

            try
            {
                var raw = await _transport.InvokeQueryStateAsync(entry.Manifest.IpcPrefix, runOnMainThread: entry.QueryStateMainThread, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (Encoding.UTF8.GetByteCount(raw) > Tier3AddonManifest.MaxPushStateBytes)
                    throw new InvalidOperationException($"QueryState payload exceeds {Tier3AddonManifest.MaxPushStateBytes} bytes.");

                if (!TryParseStateObject(raw, out var values))
                    throw new InvalidOperationException("QueryState did not return a valid flat JSON object.");

                entry.QueryStateConsecutiveErrors = 0;
                entry.QueryStateLoggedBreaker = false;
                _stateStore.UpdateValues(entry.StateNamespaceId, values, "Active", null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IpcInvocationException ex) when (string.Equals(ex.ErrorCode, "IPC_NOT_READY", StringComparison.OrdinalIgnoreCase))
            {
                HandleOrphanDetected(entry.AddonId);
            }
            catch (Exception ex)
            {
                entry.QueryStateConsecutiveErrors++;
                if (entry.QueryStateConsecutiveErrors >= QueryStateCircuitBreakerFailures)
                {
                    entry.NextQueryStateUtc = _time.GetUtcNow() + QueryStateCircuitBreakerBackoff;
                    _stateStore.UpdateValues(entry.StateNamespaceId, EmptyValues, "Faulted", ex.Message);
                    if (!entry.QueryStateLoggedBreaker)
                    {
                        entry.QueryStateLoggedBreaker = true;
                        _onWarning?.Invoke(
                            $"Tier 3 addon 'ext.{entry.StateNamespaceId}' QueryState tripped circuit breaker after {entry.QueryStateConsecutiveErrors} errors (backing off 5s): {ex.Message}");
                    }
                }
            }
        }
    }

    private void HandleOrphanDetected(string addonId)
    {
        if (UnregisterAddon(addonId))
            _onWarning?.Invoke($"Tier 3 addon '{addonId}' returned IPC_NOT_READY; cleaned up orphaned provider and state namespace.");
    }

    private static bool TryParseStateObject(string stateJson, out Dictionary<string, WorkflowValue> values)
    {
        values = new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(stateJson, new JsonDocumentOptions { MaxDepth = WorkflowValue.MaxJsonDepth });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var count = 0;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                count++;
                if (count > Tier3AddonManifest.MaxStateFieldsPerAddon)
                    return false;

                if (!string.IsNullOrWhiteSpace(prop.Name))
                    values[prop.Name.Trim()] = WorkflowValue.FromJsonElement(prop.Value);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UnregisterEntryLocked(RegisteredAddonEntry entry)
    {
        _addons.Remove(entry.AddonId);
        _registry.UnregisterProvider(entry.ProviderId);
        if (entry.StateNamespaceId is not null)
            _stateStore.UnregisterNamespace(entry.StateNamespaceId);
    }

    private void RebuildSnapshotLocked()
    {
        var list = _addons.Values
            .OrderBy(static e => e.AddonId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Volatile.Write(ref _snapshot, list);
    }

    private static string SerializeResponse(bool ok, string? error = null)
        => WorkflowJson.Serialize(new Tier3AddonRegisterResponse(ok, error));

    private void OnExternalStateStatusChanged()
    {
        if (Volatile.Read(ref _snapshot).Count > 0)
            RaiseAddonsChanged();
    }

    private void RaiseAddonsChanged()
    {
        var handlers = AddonsChanged;
        if (handlers is null)
            return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { /* Isolate listener errors from addon registration mutations. */ }
        }
    }

    public void Dispose()
    {
        if (_stateStore is ExternalStateStore concreteStore)
            concreteStore.StatusChanged -= OnExternalStateStatusChanged;

        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (var entry in _addons.Values.ToArray())
                UnregisterEntryLocked(entry);
            Volatile.Write(ref _snapshot, []);
        }
    }
}
