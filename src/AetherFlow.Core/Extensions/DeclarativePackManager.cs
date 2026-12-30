using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Loads, validates, and hot-reloads Tier 1 declarative JSON/IPC packs (<c>*.pack.json</c>)
/// from <c>&lt;PluginConfigDir&gt;/packs/</c> with strict per-file fault isolation.
/// Registers pack node providers into <see cref="BuiltInNodeRegistry"/> and pack state namespaces
/// into <see cref="IExternalStateStore"/> without restarting FFXIV.
/// </summary>
public sealed class DeclarativePackManager : IExtensionHost, IDisposable
{
    private sealed class PackNodeProvider(string providerId, IReadOnlyList<INodeHandler> handlers) : INodeProvider
    {
        public string ProviderId => providerId;
        public IReadOnlyList<INodeHandler> GetHandlers() => handlers;
    }

    private sealed record LoadedPackRecord(
        string Id,
        string Name,
        string Version,
        string? RequiredPlugin,
        int NodeCount,
        int StateFieldCount,
        IReadOnlyList<string> StateNamespaces,
        string SourceFile,
        string? LoadError);

    private readonly object _gate = new();
    private readonly BuiltInNodeRegistry _registry;
    private readonly IExternalStateStore _stateStore;
    private readonly IIpcInvoker _ipc;
    private readonly Action<string>? _onWarning;

    private readonly List<string> _registeredProviderIds = [];
    private readonly List<string> _registeredNamespaces = [];
    private IReadOnlyList<LoadedPackRecord> _loadedRecords = [];
    private IReadOnlyList<PackStatePollSpec> _activePollSpecs = [];
    private bool _disposed;

    public DeclarativePackManager(
        string packsDirectory,
        BuiltInNodeRegistry registry,
        IExternalStateStore stateStore,
        IIpcInvoker ipc,
        Action<string>? onWarning = null)
    {
        if (string.IsNullOrWhiteSpace(packsDirectory))
            throw new ArgumentException("Packs directory cannot be empty.", nameof(packsDirectory));

        PacksDirectory = packsDirectory;
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _onWarning = onWarning;

        if (_stateStore is ExternalStateStore concreteStore)
            concreteStore.StatusChanged += OnExternalStateStatusChanged;
    }

    public string PacksDirectory { get; }

    public IReadOnlyList<PackStatePollSpec> ActivePollSpecs => Volatile.Read(ref _activePollSpecs);

    public event Action? ExtensionsChanged;

    public IReadOnlyList<ExtensionSummary> ListExtensions()
    {
        var records = Volatile.Read(ref _loadedRecords);
        var extStates = _stateStore.LatestStates;
        var list = new ExtensionSummary[records.Count];

        for (var i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            var status = ResolvePackStatus(rec, extStates, out var error);
            list[i] = new ExtensionSummary(
                Id: rec.Id,
                Name: rec.Name,
                Version: rec.Version,
                Tier: "tier1-pack",
                Status: status,
                RequiredPlugin: rec.RequiredPlugin,
                NodeCount: rec.NodeCount,
                StateFieldCount: rec.StateFieldCount,
                StateNamespaces: rec.StateNamespaces,
                SourceFile: rec.SourceFile,
                Error: error);
        }

        return list;
    }

    public IReadOnlyList<SamplePackInfo> ListSamplePacks()
    {
        var samples = SamplePackCatalog.GetSamples();
        var records = Volatile.Read(ref _loadedRecords);
        if (records.Count == 0)
            return samples;

        var result = new SamplePackInfo[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var installed = false;
            for (var j = 0; j < records.Count; j++)
            {
                var rec = records[j];
                if (string.Equals(rec.Id, sample.PackId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rec.SourceFile, sample.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    installed = true;
                    break;
                }
            }

            result[i] = installed ? sample with { Installed = true } : sample;
        }

        return result;
    }

    public PackInstallResult InstallSamplePack(string packId, bool overwrite = false)
    {
        if (!SamplePackCatalog.TryGetSampleJson(packId, out _, out var rawJson))
            throw new InvalidOperationException($"Unknown sample pack '{packId}'.");

        return ImportPackJson(rawJson, overwrite);
    }

    public PackInstallResult ImportPackJson(string rawJson, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            throw new InvalidOperationException("Pack JSON cannot be empty.");

        var byteCount = Encoding.UTF8.GetByteCount(rawJson);
        if (byteCount > 1024 * 1024)
            throw new InvalidOperationException($"Pack JSON exceeds the 1 MiB limit ({byteCount} bytes).");

        PackManifest? manifest;
        try
        {
            manifest = WorkflowJson.Deserialize<PackManifest>(rawJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Malformed pack JSON: {ex.Message}", ex);
        }

        if (manifest is null)
            throw new InvalidOperationException("Empty or null JSON pack manifest.");

        var validationErrors = PackManifestValidator.Validate(manifest);
        if (validationErrors.Count > 0)
            throw new InvalidOperationException("Invalid pack manifest: " + string.Join(" ", validationErrors));

        var packId = manifest.PackId.Trim();
        var fileName = $"{packId}.pack.json";
        var baseDir = Path.GetFullPath(PacksDirectory);
        var baseWithSep = baseDir.EndsWith(Path.DirectorySeparatorChar)
            ? baseDir
            : baseDir + Path.DirectorySeparatorChar;
        var destPath = Path.GetFullPath(Path.Combine(baseDir, fileName));
        if (!destPath.StartsWith(baseWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException($"Invalid pack destination path for '{packId}'.");

        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DeclarativePackManager));

            Directory.CreateDirectory(baseDir);
            if (!overwrite && File.Exists(destPath))
                throw new InvalidOperationException($"Pack '{fileName}' already exists. Enable Overwrite to replace it.");

            var tmpPath = Path.Combine(baseDir, $".{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tmpPath, rawJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmpPath, destPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
                throw;
            }
        }

        var updated = ReloadPacks();
        return new PackInstallResult(true, packId, manifest.Name.Trim(), fileName, updated);
    }

    public IReadOnlyList<ExtensionSummary> ReloadPacks()
    {
        if (_ipc is IBatchIpcInvoker batchIpc)
        {
            batchIpc.InvalidatePluginCache();
            batchIpc.ClearDelegateCache();
        }

        List<LoadedPackRecord> nextRecords = [];
        List<PackStatePollSpec> nextPollSpecs = [];

        lock (_gate)
        {
            if (_disposed)
                return [];

            // 1. Unregister previously loaded Tier 1 pack providers and namespaces cleanly.
            UnregisterAllLocked();

            // 2. Ensure packs directory exists and enumerate *.pack.json deterministically.
            string[] files;
            try
            {
                Directory.CreateDirectory(PacksDirectory);
                files = Directory.GetFiles(PacksDirectory, "*.pack.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(static f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                _onWarning?.Invoke($"Could not scan packs directory '{PacksDirectory}': {ex.Message}");
                Volatile.Write(ref _loadedRecords, nextRecords);
                Volatile.Write(ref _activePollSpecs, nextPollSpecs);
                goto Done;
            }

            var seenPackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var filePath in files)
            {
                var fileName = Path.GetFileName(filePath);
                try
                {
                    var fileLen = new FileInfo(filePath).Length;
                    if (fileLen > 1024 * 1024)
                    {
                        RecordFaulted(fileName, fileName, $"Pack file exceeds 1 MiB limit ({fileLen} bytes).", nextRecords, sourceFile: fileName);
                        continue;
                    }

                    var json = File.ReadAllText(filePath);
                    var manifest = WorkflowJson.Deserialize<PackManifest>(json);
                    if (manifest is null)
                    {
                        RecordFaulted(fileName, fileName, "Empty or null JSON pack manifest.", nextRecords, sourceFile: fileName);
                        continue;
                    }

                    var validationErrors = PackManifestValidator.Validate(manifest);
                    if (validationErrors.Count > 0)
                    {
                        var fallbackId = string.IsNullOrWhiteSpace(manifest.PackId) ? fileName : manifest.PackId;
                        var fallbackName = string.IsNullOrWhiteSpace(manifest.Name) ? fileName : manifest.Name;
                        RecordFaulted(fallbackId, fallbackName, string.Join(" ", validationErrors), nextRecords, manifest.Version, manifest.RequiredPlugin, fileName);
                        continue;
                    }

                    var packId = manifest.PackId.Trim();
                    if (!seenPackIds.Add(packId))
                    {
                        RecordFaulted(packId, manifest.Name, $"Duplicate packId '{packId}' in '{fileName}'.", nextRecords, manifest.Version, manifest.RequiredPlugin, fileName);
                        continue;
                    }

                    var manifestNodes = manifest.Nodes ?? [];
                    var manifestStateProviders = manifest.StateProviders ?? [];

                    // Register state providers first; rollback on namespace collision.
                    var registeredForPackNs = new List<string>();
                    var pollSpecsForPack = new List<PackStatePollSpec>();
                    string? stateCollisionError = null;
                    var totalStateFields = 0;

                    foreach (var sp in manifestStateProviders)
                    {
                        var spFields = sp.Fields ?? [];
                        var fieldDescriptors = spFields.Select(static f => new ExternalStateFieldDescriptor(
                            Key: f.Key.Trim(),
                            Label: string.IsNullOrWhiteSpace(f.Label) ? f.Key.Trim() : f.Label.Trim(),
                            ReturnType: f.ReturnType.Trim(),
                            DefaultValue: f.DefaultValue,
                            Description: f.Description)).ToArray();

                        var nsManifest = new ExternalNamespaceManifest(
                            NamespaceId: sp.Namespace.Trim(),
                            Label: string.IsNullOrWhiteSpace(sp.Label) ? sp.Namespace.Trim() : sp.Label.Trim(),
                            OwnerId: $"pack.{packId}",
                            Fields: fieldDescriptors,
                            RequiredPlugin: manifest.RequiredPlugin,
                            PollIntervalMs: Math.Max(PackManifest.MinStatePollIntervalMs, sp.PollIntervalMs));

                        if (!_stateStore.TryRegisterNamespace(nsManifest, out var nsErr))
                        {
                            stateCollisionError = nsErr ?? $"Namespace collision for '{sp.Namespace}'.";
                            break;
                        }

                        registeredForPackNs.Add(nsManifest.NamespaceId);
                        totalStateFields += fieldDescriptors.Length;
                        pollSpecsForPack.Add(new PackStatePollSpec(
                            PackId: packId,
                            NamespaceId: nsManifest.NamespaceId,
                            RequiredPlugin: manifest.RequiredPlugin,
                            PollIntervalMs: nsManifest.PollIntervalMs,
                            Fields: spFields.ToArray()));
                    }

                    if (stateCollisionError is not null)
                    {
                        foreach (var ns in registeredForPackNs)
                            _stateStore.UnregisterNamespace(ns);
                        RecordFaulted(packId, manifest.Name, stateCollisionError, nextRecords, manifest.Version, manifest.RequiredPlugin, fileName);
                        continue;
                    }

                    // Build and register node handlers into BuiltInNodeRegistry.
                    var providerId = $"pack.{packId}";
                    try
                    {
                        if (manifestNodes.Count > 0)
                        {
                            var handlers = new List<INodeHandler>(manifestNodes.Count);
                            foreach (var nodeSpec in manifestNodes)
                                handlers.Add(new DeclarativePackNodeHandler(manifest, nodeSpec, _ipc));

                            _registry.RegisterProvider(new PackNodeProvider(providerId, handlers));
                            _registeredProviderIds.Add(providerId);
                        }
                    }
                    catch (Exception ex)
                    {
                        foreach (var ns in registeredForPackNs)
                            _stateStore.UnregisterNamespace(ns);
                        RecordFaulted(packId, manifest.Name, ex.Message, nextRecords, manifest.Version, manifest.RequiredPlugin, fileName);
                        continue;
                    }

                    _registeredNamespaces.AddRange(registeredForPackNs);
                    nextPollSpecs.AddRange(pollSpecsForPack);

                    nextRecords.Add(new LoadedPackRecord(
                        Id: packId,
                        Name: manifest.Name.Trim(),
                        Version: string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim(),
                        RequiredPlugin: string.IsNullOrWhiteSpace(manifest.RequiredPlugin) ? null : manifest.RequiredPlugin.Trim(),
                        NodeCount: manifestNodes.Count,
                        StateFieldCount: totalStateFields,
                        StateNamespaces: registeredForPackNs,
                        SourceFile: fileName,
                        LoadError: null));
                }
                catch (JsonException ex)
                {
                    RecordFaulted(fileName, fileName, $"Malformed JSON: {ex.Message}", nextRecords, sourceFile: fileName);
                }
                catch (Exception ex)
                {
                    RecordFaulted(fileName, fileName, $"Failed to load pack: {ex.Message}", nextRecords, sourceFile: fileName);
                }
            }

            Volatile.Write(ref _loadedRecords, nextRecords);
            Volatile.Write(ref _activePollSpecs, nextPollSpecs);
        }

    Done:
        RaiseExtensionsChanged();
        return ListExtensions();
    }

    private string ResolvePackStatus(
        LoadedPackRecord rec,
        IReadOnlyDictionary<string, ExternalNamespaceState> extStates,
        out string? error)
    {
        if (!string.IsNullOrEmpty(rec.LoadError))
        {
            error = rec.LoadError;
            return "Faulted";
        }

        if (!string.IsNullOrWhiteSpace(rec.RequiredPlugin) && !_ipc.IsPluginLoaded(rec.RequiredPlugin))
        {
            error = $"Plugin '{rec.RequiredPlugin}' is not currently loaded.";
            return "PluginMissing";
        }

        foreach (var ns in rec.StateNamespaces)
        {
            if (extStates.TryGetValue(ns, out var st) && string.Equals(st.Status, "Faulted", StringComparison.Ordinal))
            {
                error = st.LastError ?? $"State provider '{ns}' faulted.";
                return "Faulted";
            }
        }

        error = null;
        return "Active";
    }

    private void RecordFaulted(
        string id,
        string name,
        string error,
        List<LoadedPackRecord> records,
        string version = "0.0.0",
        string? requiredPlugin = null,
        string? sourceFile = null)
    {
        _onWarning?.Invoke($"Pack '{sourceFile ?? id}' failed to load: {error}");
        records.Add(new LoadedPackRecord(
            Id: id,
            Name: name,
            Version: version,
            RequiredPlugin: requiredPlugin,
            NodeCount: 0,
            StateFieldCount: 0,
            StateNamespaces: [],
            SourceFile: sourceFile ?? id,
            LoadError: error));
    }

    private void UnregisterAllLocked()
    {
        foreach (var providerId in _registeredProviderIds)
            _registry.UnregisterProvider(providerId);
        _registeredProviderIds.Clear();

        foreach (var ns in _registeredNamespaces)
            _stateStore.UnregisterNamespace(ns);
        _registeredNamespaces.Clear();
    }

    private void OnExternalStateStatusChanged() => RaiseExtensionsChanged();

    private void RaiseExtensionsChanged()
    {
        var handlers = ExtensionsChanged;
        if (handlers is null)
            return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { /* Isolate listener errors from pack reloads. */ }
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
            UnregisterAllLocked();
            Volatile.Write(ref _loadedRecords, []);
            Volatile.Write(ref _activePollSpecs, []);
        }
    }
}
