using System.Text.RegularExpressions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Thread-safe, lock-free-read implementation of <see cref="IExternalStateStore"/>.
/// Rejects duplicate namespace registrations cleanly, maintains an immutable
/// <see cref="LatestValueMap"/> for zero-allocation <c>GameStateSnapshot.ExtensionValues</c>
/// publishing, and synchronizes <c>ext.&lt;namespace&gt;.&lt;field&gt;</c> symbols into <see cref="ExpressionCatalog"/>.
/// </summary>
public sealed partial class ExternalStateStore : IExternalStateStore
{
    public const int MaxFieldsPerNamespace = 64;

    private readonly object _gate = new();
    private readonly ExpressionCatalog? _expressionCatalog;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, ExternalNamespaceManifest> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ExternalNamespaceState> _states = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyDictionary<string, ExternalNamespaceState> _latestStates =
        new Dictionary<string, ExternalNamespaceState>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? _latestValueMap;
    private IReadOnlyList<ExpressionSymbolDescriptor> _latestDescriptors = [];

    public ExternalStateStore(ExpressionCatalog? expressionCatalog = null, TimeProvider? time = null)
    {
        _expressionCatalog = expressionCatalog;
        _time = time ?? TimeProvider.System;
    }

    public IReadOnlyDictionary<string, ExternalNamespaceState> LatestStates => Volatile.Read(ref _latestStates);

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? LatestValueMap => Volatile.Read(ref _latestValueMap);

    public IReadOnlyList<ExpressionSymbolDescriptor> GetDescriptors() => Volatile.Read(ref _latestDescriptors);

    public event Action? SchemaChanged;

    public event Action? StatusChanged;

    public bool TryRegisterNamespace(ExternalNamespaceManifest manifest, out string? error)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var ns = (manifest.NamespaceId ?? string.Empty).Trim();
        if (ns.Length == 0 || !SafeIdentifierRegex().IsMatch(ns))
        {
            error = $"Invalid state namespace '{manifest.NamespaceId}'. Use 1-64 characters: letters, digits, '-' or '_'.";
            return false;
        }

        if (manifest.Fields is null || manifest.Fields.Count == 0)
        {
            error = $"State namespace '{ns}' must declare at least one field.";
            return false;
        }

        if (manifest.Fields.Count > MaxFieldsPerNamespace)
        {
            error = $"State namespace '{ns}' declares {manifest.Fields.Count} fields (maximum is {MaxFieldsPerNamespace}).";
            return false;
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var initialValues = new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in manifest.Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Key) || !SafeIdentifierRegex().IsMatch(field.Key.Trim()))
            {
                error = $"State namespace '{ns}' contains an invalid field key '{field?.Key}'.";
                return false;
            }

            var key = field.Key.Trim();
            if (!seenKeys.Add(key))
            {
                error = $"State namespace '{ns}' contains duplicate field key '{key}'.";
                return false;
            }

            initialValues[key] = field.DefaultValue;
        }

        List<ExpressionSymbolDescriptor> symbolsForCatalog;
        lock (_gate)
        {
            if (_manifests.TryGetValue(ns, out var existing))
            {
                error = $"State namespace '{ns}' is already registered by '{existing.OwnerId}'.";
                return false;
            }

            var normalized = manifest with { NamespaceId = ns };
            _manifests[ns] = normalized;
            _states[ns] = new ExternalNamespaceState(
                NamespaceId: ns,
                Label: string.IsNullOrWhiteSpace(manifest.Label) ? ns : manifest.Label.Trim(),
                OwnerId: manifest.OwnerId,
                Status: "Pending",
                Values: initialValues,
                UpdatedAtUtc: _time.GetUtcNow(),
                LastError: null);

            symbolsForCatalog = BuildSymbolsForNamespace(normalized);
            RebuildSnapshotsLocked(rebuildValueMap: true, rebuildDescriptors: true);
        }

        _expressionCatalog?.RegisterExtensionSymbols($"ext.{ns}", symbolsForCatalog);
        RaiseEvent(SchemaChanged);
        error = null;
        return true;
    }

    public void UpdateValues(
        string namespaceId,
        IReadOnlyDictionary<string, WorkflowValue> values,
        string status,
        string? error = null)
    {
        if (string.IsNullOrWhiteSpace(namespaceId))
            return;

        var ns = namespaceId.Trim();
        var statusTransitioned = false;

        lock (_gate)
        {
            if (!_states.TryGetValue(ns, out var current))
                return;

            IReadOnlyDictionary<string, WorkflowValue> nextValues;
            bool valuesEqual;
            if (values is null || values.Count == 0)
            {
                nextValues = current.Values;
                valuesEqual = true;
            }
            else
            {
                var merged = new Dictionary<string, WorkflowValue>(current.Values, StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in values)
                {
                    if (string.IsNullOrWhiteSpace(k))
                        continue;

                    var trimmedKey = k.Trim();
                    if (!merged.ContainsKey(trimmedKey) && merged.Count >= MaxFieldsPerNamespace)
                        continue;

                    merged[trimmedKey] = v;
                }

                valuesEqual = DictionariesEqual(current.Values, merged);
                nextValues = valuesEqual ? current.Values : merged;
            }

            var nextStatus = string.IsNullOrWhiteSpace(status) ? current.Status : status;
            var statusEqual = string.Equals(current.Status, nextStatus, StringComparison.Ordinal) &&
                              string.Equals(current.LastError, error, StringComparison.Ordinal);

            if (valuesEqual && statusEqual)
                return;

            statusTransitioned = !statusEqual;
            _states[ns] = current with
            {
                Values = nextValues,
                Status = nextStatus,
                LastError = error,
                UpdatedAtUtc = _time.GetUtcNow()
            };

            RebuildSnapshotsLocked(rebuildValueMap: !valuesEqual, rebuildDescriptors: false);
        }

        if (statusTransitioned)
            RaiseEvent(StatusChanged);
    }

    public void UnregisterNamespace(string namespaceId)
    {
        if (string.IsNullOrWhiteSpace(namespaceId))
            return;

        var ns = namespaceId.Trim();
        bool removed;
        lock (_gate)
        {
            removed = _manifests.Remove(ns);
            _states.Remove(ns);
            if (removed)
                RebuildSnapshotsLocked(rebuildValueMap: true, rebuildDescriptors: true);
        }

        if (removed)
        {
            _expressionCatalog?.UnregisterExtensionSymbols($"ext.{ns}");
            RaiseEvent(SchemaChanged);
        }
    }

    private void RebuildSnapshotsLocked(bool rebuildValueMap, bool rebuildDescriptors)
    {
        var statesCopy = new Dictionary<string, ExternalNamespaceState>(_states, StringComparer.OrdinalIgnoreCase);
        Volatile.Write(ref _latestStates, statesCopy);

        if (rebuildValueMap)
        {
            if (_states.Count == 0)
            {
                Volatile.Write(ref _latestValueMap, null);
            }
            else
            {
                var valueMap = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(_states.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (ns, st) in _states)
                    valueMap[ns] = st.Values;
                Volatile.Write(ref _latestValueMap, valueMap);
            }
        }

        if (rebuildDescriptors)
        {
            var allSymbols = new List<ExpressionSymbolDescriptor>();
            foreach (var manifest in _manifests.Values.OrderBy(static m => m.NamespaceId, StringComparer.OrdinalIgnoreCase))
                allSymbols.AddRange(BuildSymbolsForNamespace(manifest));
            Volatile.Write(ref _latestDescriptors, allSymbols);
        }
    }

    private static List<ExpressionSymbolDescriptor> BuildSymbolsForNamespace(ExternalNamespaceManifest manifest)
    {
        var list = new List<ExpressionSymbolDescriptor>(manifest.Fields.Count);
        foreach (var field in manifest.Fields)
        {
            var id = $"ext.{manifest.NamespaceId}.{field.Key}";
            var label = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
            var desc = string.IsNullOrWhiteSpace(field.Description)
                ? $"{manifest.Label}: {label}."
                : field.Description;
            list.Add(new ExpressionSymbolDescriptor(
                Id: id,
                Group: "Extensions",
                Kind: "property",
                Signature: id,
                ReturnType: string.IsNullOrWhiteSpace(field.ReturnType) ? "string" : field.ReturnType,
                ThreadingMode: "Snapshot",
                Description: desc,
                Example: id,
                LegacyAlias: null,
                SnapshotKey: $"extensionValues.{manifest.NamespaceId}.{field.Key}"));
        }
        return list;
    }

    private static bool DictionariesEqual(
        IReadOnlyDictionary<string, WorkflowValue> left,
        IReadOnlyDictionary<string, WorkflowValue> right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Count != right.Count)
            return false;

        foreach (var (k, v) in left)
        {
            if (!right.TryGetValue(k, out var other) || !v.Equals(other))
                return false;
        }
        return true;
    }

    private static void RaiseEvent(Action? handlers)
    {
        if (handlers is null)
            return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { /* Isolate listener errors from state store mutations. */ }
        }
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex SafeIdentifierRegex();
}
