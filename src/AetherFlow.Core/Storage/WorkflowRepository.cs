using System.Globalization;
using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

public enum WorkflowRepositoryChangeKind
{
    Saved,
    Deleted,
    Renamed
}

public sealed record WorkflowRepositoryChangedEventArgs(
    WorkflowRepositoryChangeKind Kind,
    string WorkflowId,
    string? PreviousWorkflowId = null);

public sealed record WorkflowLoadError(string FilePath, string Error);

public sealed record WorkflowListResult(
    IReadOnlyList<WorkflowGraph> Workflows,
    IReadOnlyList<WorkflowLoadError> Errors);

public sealed record WorkflowBackupSummary(
    string BackupId,
    string WorkflowId,
    DateTimeOffset TimestampUtc,
    long SizeBytes,
    int NodeCount,
    int EdgeCount);

public sealed class WorkflowRepository : IWorkflowResolver
{
    public const int MaxBackupsPerWorkflow = 5;
    private const string BackupsFolderName = ".backups";
    private const string BackupTimestampFormat = "yyyyMMdd-HHmmssfff";
    private static readonly Regex ValidBackupIdRegex = new(@"^[0-9]{8}-[0-9]{9}(-[0-9]{1,3})?$", RegexOptions.Compiled);

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly string _directory;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _onWarning;
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime LastWriteUtc, long Length, WorkflowGraph Graph)> _cache = new(PathComparer);
    private int _backupWarningLogged;

    public WorkflowRepository(string directory)
        : this(directory, null, null)
    {
    }

    public WorkflowRepository(string directory, TimeProvider? timeProvider = null, Action<string>? onWarning = null)
    {
        _directory = directory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onWarning = onWarning;
        Directory.CreateDirectory(_directory);
    }

    public static bool IsValidBackupId(string? backupId) =>
        !string.IsNullOrWhiteSpace(backupId) && ValidBackupIdRegex.IsMatch(backupId);

    public event Action<WorkflowRepositoryChangedEventArgs>? Changed;

    public IReadOnlyList<WorkflowGraph> ListAll() => ListWithDiagnostics().Workflows;

    public WorkflowListResult ListWithDiagnostics()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            var list = new List<WorkflowGraph>();
            var errors = new List<WorkflowLoadError>();
            var seenPaths = new HashSet<string>(PathComparer);

            foreach (var file in Directory.EnumerateFiles(_directory, "*.json").OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                var fullPath = Path.GetFullPath(file);
                seenPaths.Add(fullPath);

                try
                {
                    var info = new FileInfo(fullPath);
                    var lastWriteUtc = info.LastWriteTimeUtc;
                    var length = info.Length;

                    if (_cache.TryGetValue(fullPath, out var cached) &&
                        cached.LastWriteUtc == lastWriteUtc &&
                        cached.Length == length)
                    {
                        var cachedWf = cached.Graph;
                        if (cachedWf.UpdatedAtUtc is null)
                            cachedWf = cachedWf with { UpdatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc)) };
                        list.Add(cachedWf);
                        continue;
                    }

                    var json = File.ReadAllText(fullPath);
                    var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(json);
                    if (!migrated.Success || migrated.Workflow is null || string.IsNullOrWhiteSpace(migrated.Workflow.Id))
                    {
                        _cache.Remove(fullPath);
                        errors.Add(new WorkflowLoadError(file, migrated.Error ?? "Deserialized workflow was null or missing Id."));
                        continue;
                    }

                    var wf = migrated.Workflow;
                    _cache[fullPath] = (lastWriteUtc, length, wf);

                    if (wf.UpdatedAtUtc is null)
                        wf = wf with { UpdatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc)) };

                    list.Add(wf);
                }
                catch (Exception ex)
                {
                    _cache.Remove(fullPath);
                    // Skip unreadable/corrupt files so one bad JSON never blocks other workflows.
                    errors.Add(new WorkflowLoadError(file, ex.Message));
                }
            }

            if (_cache.Count > 0)
            {
                List<string>? staleKeys = null;
                foreach (var key in _cache.Keys)
                {
                    if (!seenPaths.Contains(key))
                    {
                        staleKeys ??= [];
                        staleKeys.Add(key);
                    }
                }
                if (staleKeys is not null)
                {
                    foreach (var key in staleKeys)
                        _cache.Remove(key);
                }
            }

            return new WorkflowListResult(list, errors);
        }
    }

    public WorkflowGraph? Get(string id)
    {
        var path = Path.GetFullPath(GetSafePath(id));
        lock (_lock)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _cache.Remove(path);
                return null;
            }

            var lastWriteUtc = info.LastWriteTimeUtc;
            var length = info.Length;
            if (_cache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtc == lastWriteUtc &&
                cached.Length == length)
            {
                return cached.Graph;
            }

            try
            {
                var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(File.ReadAllText(path));
                if (!migrated.Success)
                {
                    _cache.Remove(path);
                    _onWarning?.Invoke($"Failed to load workflow '{id}': {migrated.Error ?? "invalid JSON"}");
                    return null;
                }

                var wf = migrated.Workflow;
                if (wf is not null)
                    _cache[path] = (lastWriteUtc, length, wf);
                else
                    _cache.Remove(path);
                return wf;
            }
            catch (Exception ex)
            {
                _cache.Remove(path);
                _onWarning?.Invoke($"Failed to load workflow '{id}': {ex.Message}");
                return null;
            }
        }
    }

    private void UpdateCacheAfterWriteLocked(string path, WorkflowGraph graph)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists)
                _cache[fullPath] = (info.LastWriteTimeUtc, info.Length, graph);
            else
                _cache.Remove(fullPath);
        }
        catch
        {
            _cache.Remove(fullPath);
        }
    }

    private void RemoveFromCacheLocked(string path)
        => _cache.Remove(Path.GetFullPath(path));

    public WorkflowGraph Save(WorkflowGraph workflow)
    {
        var errors = WorkflowValidator.ValidateForSave(workflow)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot save invalid workflow: " + string.Join("; ", errors));

        var stamped = workflow with
        {
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
            RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(workflow)
        };
        var path = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            TryBackupExistingFileLocked(stamped.Id, path);
            WriteAtomicLocked(path, json);
            UpdateCacheAfterWriteLocked(path, stamped);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, stamped.Id));
        return stamped;
    }

    /// <summary>
    /// Creates a brand-new workflow file atomically, throwing if an existing workflow already uses the same ID.
    /// </summary>
    public WorkflowGraph CreateNew(WorkflowGraph workflow)
    {
        var errors = WorkflowValidator.ValidateForSave(workflow)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot create invalid workflow: " + string.Join("; ", errors));

        var stamped = workflow with
        {
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
            RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(workflow)
        };
        var path = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (File.Exists(path))
                throw new InvalidOperationException($"Workflow '{stamped.Id}' already exists.");
            WriteAtomicLocked(path, json);
            UpdateCacheAfterWriteLocked(path, stamped);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, stamped.Id));
        return stamped;
    }

    /// <summary>
    /// Atomically saves an edited workflow under a new ID and removes the previous file, emitting one Renamed event.
    /// </summary>
    public WorkflowGraph SaveAndRename(string oldId, WorkflowGraph updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        var errors = WorkflowValidator.ValidateForSave(updated)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot save invalid workflow: " + string.Join("; ", errors));

        var oldPath = GetSafePath(oldId);
        var stamped = updated with
        {
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
            RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(updated)
        };
        var newPath = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (!File.Exists(oldPath))
                throw new InvalidOperationException($"Workflow '{oldId}' not found.");

            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var samePath = string.Equals(oldPath, newPath, pathComparison);
            if (!samePath && File.Exists(newPath))
                throw new InvalidOperationException($"Workflow '{stamped.Id}' already exists.");

            TryBackupExistingFileLocked(oldId, oldPath);
            WriteAtomicLocked(newPath, json);
            UpdateCacheAfterWriteLocked(newPath, stamped);

            if (!samePath && File.Exists(oldPath))
            {
                File.Delete(oldPath);
                RemoveFromCacheLocked(oldPath);
            }
            else if (!samePath)
            {
                RemoveFromCacheLocked(oldPath);
            }
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Renamed, stamped.Id, oldId));
        return stamped;
    }

    public WorkflowGraph Duplicate(string sourceId, string? newId = null, string? newName = null)
    {
        var existing = Get(sourceId)
            ?? throw new InvalidOperationException($"Workflow '{sourceId}' not found.");

        var allIds = ListAll().Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetId = !string.IsNullOrWhiteSpace(newId)
            ? newId.Trim()
            : WorkflowGraphEditor.SlugifyId($"{existing.Id}-copy", allIds);

        if (!WorkflowGraph.IsValidId(targetId))
            throw new InvalidOperationException($"Invalid duplicate workflow id '{targetId}'.");
        if (allIds.Contains(targetId))
            throw new InvalidOperationException($"Workflow '{targetId}' already exists.");

        var copy = WorkflowGraphEditor.Clone(existing) with
        {
            Id = targetId,
            Name = string.IsNullOrWhiteSpace(newName) ? $"{existing.Name} (Copy)" : newName.Trim(),
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        };

        Save(copy);
        return copy;
    }

    public WorkflowGraph ImportJson(string json, bool overwrite = false)
    {
        var existingIds = overwrite ? null : ListAll().Select(static w => w.Id);
        var result = WorkflowGraphEditor.ImportFromJson(json, existingIds: existingIds, overwrite: overwrite);
        if (!result.Success || result.Workflow is null)
            throw new InvalidOperationException(result.Error ?? "Failed to import workflow JSON.");

        var disarmed = result.Workflow with { TriggersEnabled = false };
        Save(disarmed);
        return Get(disarmed.Id) ?? disarmed;
    }

    public WorkflowGraph ImportInput(string input, string? targetId = null, bool overwrite = false)
    {
        if (!WorkflowShareCodec.TryDecodeInput(input, out var decoded, out _, out var decodeError) || decoded is null)
            throw new InvalidOperationException(decodeError ?? "Failed to decode workflow input.");

        var normalized = decoded with { TriggersEnabled = false };
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            var trimmedTarget = targetId.Trim();
            if (!WorkflowGraph.IsValidId(trimmedTarget))
                throw new InvalidOperationException($"Invalid target workflow id '{trimmedTarget}'.");
            normalized = normalized with { Id = trimmedTarget };
        }
        else if (string.IsNullOrWhiteSpace(normalized.Id) || !WorkflowGraph.IsValidId(normalized.Id))
        {
            var existingIds = overwrite ? null : ListAll().Select(static w => w.Id);
            normalized = normalized with
            {
                Id = WorkflowGraphEditor.SlugifyId(
                    string.IsNullOrWhiteSpace(normalized.Name) ? "imported-workflow" : normalized.Name,
                    existingIds)
            };
        }

        if (!overwrite)
        {
            var existing = ListAll().Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (existing.Contains(normalized.Id))
            {
                if (!string.IsNullOrWhiteSpace(targetId))
                    throw new InvalidOperationException($"Workflow '{normalized.Id}' already exists. Choose a different ID or enable Overwrite.");

                normalized = normalized with { Id = WorkflowGraphEditor.SlugifyId(normalized.Id, existing) };
            }
        }

        if (!overwrite)
            return CreateNew(normalized);

        Save(normalized);
        return Get(normalized.Id) ?? normalized;
    }

    public WorkflowGraph InstantiateTemplate(string templateId, string? id = null, string? name = null)
    {
        var existingIds = ListAll().Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = WorkflowTemplates.TryCreate(templateId, idOverride: id, nameOverride: name, existingIds: existingIds)
            ?? throw new InvalidOperationException($"Unknown starter template '{templateId}'.");

        return CreateNew(created);
    }

    public string ExportJson(string id, bool sanitize = false)
    {
        var wf = Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
        var exportWf = sanitize
            ? WorkflowShareCodec.SanitizeForSharing(wf, stripSenderFilters: true)
            : wf with { RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(wf) };
        return WorkflowJson.Serialize(exportWf);
    }

    public string ExportShareCode(string id, bool sanitize = false)
    {
        var wf = Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
        return WorkflowShareCodec.Encode(wf, sanitize);
    }

    public string ExportBundleShareCode(string rootId, bool sanitize = false)
        => WorkflowShareCodec.EncodeBundle(rootId, this, sanitize);

    public sealed record BundleWorkflowResolution(
        string OriginalId,
        string TargetId,
        bool Overwrite = false,
        bool Skip = false);

    public sealed record WorkflowBundleImportResult(
        WorkflowGraph RootWorkflow,
        IReadOnlyList<WorkflowGraph> ImportedWorkflows,
        IReadOnlyList<string> SkippedIds,
        IReadOnlyDictionary<string, string> IdRemap);

    public WorkflowBundleImportResult ImportBundle(
        string bundleCode,
        IReadOnlyList<BundleWorkflowResolution>? resolutions = null,
        bool defaultOverwrite = false)
    {
        if (!WorkflowShareCodec.TryDecodeBundle(bundleCode, out var bundle, out var decodeError) || bundle is null)
            throw new InvalidOperationException(decodeError ?? "Failed to decode AF1B bundle share code.");

        var resMap = new Dictionary<string, BundleWorkflowResolution>(StringComparer.OrdinalIgnoreCase);
        if (resolutions is not null)
        {
            foreach (var r in resolutions)
            {
                if (r is not null && !string.IsNullOrWhiteSpace(r.OriginalId))
                    resMap[r.OriginalId.Trim()] = r;
            }
        }

        var idRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skippedIds = new List<string>();
        var planned = new List<(WorkflowGraph Original, string TargetId, bool Overwrite, bool IsRoot)>();
        var seenTargetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var wf in bundle.Workflows)
        {
            var isRoot = string.Equals(wf.Id, bundle.RootWorkflowId, StringComparison.OrdinalIgnoreCase);
            resMap.TryGetValue(wf.Id, out var res);

            var skip = res?.Skip == true;
            if (skip)
            {
                if (isRoot)
                    throw new InvalidOperationException($"Cannot skip the root workflow '{wf.Id}' of a bundle.");
                skippedIds.Add(wf.Id);
                continue;
            }

            var targetId = !string.IsNullOrWhiteSpace(res?.TargetId) ? res.TargetId.Trim() : wf.Id.Trim();
            if (!WorkflowGraph.IsValidId(targetId))
                throw new InvalidOperationException($"Invalid target workflow id '{targetId}' for bundle entry '{wf.Id}'.");
            if (!seenTargetIds.Add(targetId))
                throw new InvalidOperationException($"Duplicate target workflow id '{targetId}' in bundle import.");

            var overwrite = res?.Overwrite ?? defaultOverwrite;
            if (!string.Equals(wf.Id, targetId, StringComparison.OrdinalIgnoreCase))
                idRemap[wf.Id] = targetId;

            planned.Add((wf, targetId, overwrite, isRoot));
        }

        var now = _timeProvider.GetUtcNow();
        var prepared = new List<(WorkflowGraph Graph, string Path, bool Overwrite, bool IsRoot)>(planned.Count);
        foreach (var (orig, targetId, overwrite, isRoot) in planned)
        {
            var rewritten = RewriteSubWorkflowIds(orig, idRemap);
            var stamped = rewritten with
            {
                Id = targetId,
                TriggersEnabled = false,
                UpdatedAtUtc = now,
                RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(rewritten)
            };

            var errors = WorkflowValidator.ValidateForSave(stamped)
                .Where(static i => i.Severity == ValidationSeverity.Error)
                .Select(static i => i.Message)
                .ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException($"Cannot import invalid bundle workflow '{stamped.Id}': {string.Join("; ", errors)}");

            prepared.Add((stamped, Path.GetFullPath(GetSafePath(stamped.Id)), overwrite, isRoot));
        }

        var backups = new List<(string Path, byte[] Content, (DateTime LastWriteUtc, long Length, WorkflowGraph Graph)? Cached)>();
        var createdPaths = new List<string>();
        var imported = new List<WorkflowGraph>(prepared.Count);
        WorkflowGraph? importedRoot = null;

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);

            // Phase 1: check every conflict up front so partial writes never occur.
            foreach (var (graph, path, overwrite, _) in prepared)
            {
                if (!overwrite && File.Exists(path))
                    throw new InvalidOperationException($"Workflow '{graph.Id}' already exists. Choose a different ID, skip it, or enable Overwrite.");
            }

            // Phase 2: write every workflow atomically, rolling back cleanly on any I/O error.
            try
            {
                foreach (var (graph, path, overwrite, isRoot) in prepared)
                {
                    var existed = File.Exists(path);
                    if (existed)
                    {
                        _cache.TryGetValue(path, out var prevCache);
                        var hasCache = _cache.ContainsKey(path);
                        backups.Add((path, File.ReadAllBytes(path), hasCache ? prevCache : null));
                        TryBackupExistingFileLocked(graph.Id, path);
                    }
                    else
                    {
                        createdPaths.Add(path);
                    }

                    var json = WorkflowJson.Serialize(graph);
                    WriteAtomicLocked(path, json);
                    UpdateCacheAfterWriteLocked(path, graph);

                    imported.Add(graph);
                    if (isRoot)
                        importedRoot = graph;
                }
            }
            catch
            {
                foreach (var created in createdPaths)
                {
                    try
                    {
                        if (File.Exists(created))
                            File.Delete(created);
                    }
                    catch { }
                    _cache.Remove(created);
                }

                for (var i = backups.Count - 1; i >= 0; i--)
                {
                    var (path, content, prevCache) = backups[i];
                    try
                    {
                        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".rollback-{Guid.NewGuid():N}.tmp");
                        File.WriteAllBytes(tmp, content);
                        File.Move(tmp, path, overwrite: true);
                        if (prevCache is { } cached)
                            _cache[path] = cached;
                        else
                            _cache.Remove(path);
                    }
                    catch { }
                }

                throw;
            }
        }

        foreach (var wf in imported)
            RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, wf.Id));

        return new WorkflowBundleImportResult(
            importedRoot ?? imported[0],
            imported,
            skippedIds,
            idRemap);
    }

    private static WorkflowGraph RewriteSubWorkflowIds(WorkflowGraph graph, IReadOnlyDictionary<string, string> idRemap)
    {
        if (idRemap.Count == 0 || graph.Nodes.Count == 0)
            return graph;

        List<WorkflowNode>? updatedNodes = null;
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            var node = graph.Nodes[i];
            if (!string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal))
                continue;

            if (!node.Config.TryGetValue("workflowId", out var subVal) ||
                subVal.Kind != WorkflowValueKind.String ||
                string.IsNullOrWhiteSpace(subVal.StringValue))
            {
                continue;
            }

            var currentTarget = subVal.StringValue.Trim();
            if (currentTarget.Contains("{{", StringComparison.Ordinal) ||
                !idRemap.TryGetValue(currentTarget, out var nextTarget))
            {
                continue;
            }

            updatedNodes ??= new List<WorkflowNode>(graph.Nodes);
            var nextConfig = new Dictionary<string, WorkflowValue>(node.Config, StringComparer.Ordinal)
            {
                ["workflowId"] = WorkflowValue.FromString(nextTarget)
            };
            updatedNodes[i] = node with { Config = nextConfig };
        }

        return updatedNodes is null ? graph : graph with { Nodes = updatedNodes };
    }

    public WorkflowGraph Rename(string oldId, string newId, string? newName = null)
    {
        var oldPath = GetSafePath(oldId);
        var newPath = GetSafePath(newId);
        WorkflowGraph updated;

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (!File.Exists(oldPath))
                throw new InvalidOperationException($"Workflow '{oldId}' not found.");

            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var samePath = string.Equals(oldPath, newPath, pathComparison);
            if (!samePath && File.Exists(newPath))
                throw new InvalidOperationException($"Workflow '{newId}' already exists.");

            var existing = WorkflowJson.Deserialize<WorkflowGraph>(File.ReadAllText(oldPath))
                ?? throw new InvalidOperationException($"Workflow '{oldId}' could not be loaded.");

            updated = existing with
            {
                Id = newId,
                Name = string.IsNullOrWhiteSpace(newName) ? existing.Name : newName,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };

            var errors = WorkflowValidator.ValidateForSave(updated)
                .Where(static i => i.Severity == ValidationSeverity.Error)
                .Select(static i => i.Message)
                .ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException("Cannot rename workflow: " + string.Join("; ", errors));

            var json = WorkflowJson.Serialize(updated);
            TryBackupExistingFileLocked(oldId, oldPath);
            WriteAtomicLocked(newPath, json);
            UpdateCacheAfterWriteLocked(newPath, updated);

            if (!samePath && File.Exists(oldPath))
            {
                File.Delete(oldPath);
                RemoveFromCacheLocked(oldPath);
            }
            else if (!samePath)
            {
                RemoveFromCacheLocked(oldPath);
            }
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Renamed, newId, oldId));
        return updated;
    }

    public bool Delete(string id)
    {
        var path = GetSafePath(id);
        bool deleted;
        lock (_lock)
        {
            if (!File.Exists(path))
            {
                RemoveFromCacheLocked(path);
                return false;
            }
            TryBackupExistingFileLocked(id, path);
            File.Delete(path);
            RemoveFromCacheLocked(path);
            deleted = true;
        }

        if (deleted)
            RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Deleted, id));

        return deleted;
    }

    /// <summary>
    /// Deletes a workflow only if no other saved workflows reference it (unless <paramref name="force"/> is true).
    /// </summary>
    public WorkflowDeleteResult DeleteGuarded(string id, bool force = false)
    {
        _ = GetSafePath(id);
        var all = ListAll();
        var index = WorkflowDependencyIndex.Build(all);
        var usedBy = index.GetUsedBy(id)
            .Where(r => !string.Equals(r.WorkflowId, id, StringComparison.Ordinal))
            .ToList();
        if (usedBy.Count > 0 && !force)
            return new WorkflowDeleteResult(Deleted: false, BlockedBy: usedBy);

        var deleted = Delete(id);
        return new WorkflowDeleteResult(Deleted: deleted, BlockedBy: []);
    }

    /// <summary>
    /// Renames a workflow and optionally rewrites static <c>core.subWorkflow</c> references in all caller workflows.
    /// </summary>
    public WorkflowRenameResult RenameWithReferences(
        string oldId,
        string newId,
        string? newName = null,
        bool updateReferences = false)
    {
        var renamed = Rename(oldId, newId, newName);
        var updatedCallers = updateReferences
            ? RewriteCallerReferences(oldId, renamed.Id)
            : [];

        return new WorkflowRenameResult(renamed, updatedCallers);
    }

    /// <summary>
    /// Saves an edited workflow under a new ID and optionally rewrites static <c>core.subWorkflow</c> references in all caller workflows.
    /// </summary>
    public WorkflowRenameResult SaveAndRenameWithReferences(
        string oldId,
        WorkflowGraph updated,
        bool updateReferences = false)
    {
        var saved = SaveAndRename(oldId, updated);
        var updatedCallers = updateReferences
            ? RewriteCallerReferences(oldId, saved.Id)
            : [];

        return new WorkflowRenameResult(saved, updatedCallers);
    }

    private List<string> RewriteCallerReferences(string oldId, string newId)
    {
        var updatedCallers = new List<string>();
        if (string.Equals(oldId, newId, StringComparison.Ordinal))
            return updatedCallers;

        var all = ListAll();
        foreach (var wf in all)
        {
            if (string.Equals(wf.Id, newId, StringComparison.Ordinal))
                continue;

            var (rewritten, count) = WorkflowGraphEditor.RewriteSubWorkflowReferences(wf, oldId, newId);
            if (count > 0)
            {
                Save(rewritten);
                updatedCallers.Add(wf.Id);
            }
        }

        return updatedCallers;
    }

    /// <summary>
    /// Lists up to <see cref="MaxBackupsPerWorkflow"/> rolling save backups for <paramref name="id"/>, newest first.
    /// </summary>
    public IReadOnlyList<WorkflowBackupSummary> ListBackups(string id)
    {
        var backupDir = GetSafeBackupDirectory(id);
        lock (_lock)
        {
            if (!Directory.Exists(backupDir))
                return [];

            var summaries = new List<WorkflowBackupSummary>();
            foreach (var file in Directory.EnumerateFiles(backupDir, "*.json"))
            {
                var backupId = Path.GetFileNameWithoutExtension(file);
                if (!IsValidBackupId(backupId))
                    continue;

                try
                {
                    var info = new FileInfo(file);
                    var json = File.ReadAllText(file);
                    var wf = WorkflowJson.Deserialize<WorkflowGraph>(json);
                    if (wf is null) continue;

                    var ts = ParseBackupTimestampUtc(backupId, info.LastWriteTimeUtc);
                    summaries.Add(new WorkflowBackupSummary(
                        backupId,
                        id,
                        ts,
                        info.Length,
                        wf.Nodes.Count,
                        wf.Edges.Count));
                }
                catch
                {
                    // Skip unreadable/corrupt backup snapshots without blocking other backups.
                }
            }

            summaries.Sort(static (a, b) => CompareBackupIdsDescending(a.BackupId, b.BackupId));
            return summaries;
        }
    }

    /// <summary>
    /// Restores a rolling backup snapshot for <paramref name="id"/> atomically,
    /// backing up the current live file first so the restore itself is undoable.
    /// </summary>
    public WorkflowGraph RestoreBackup(string id, string backupId)
    {
        var livePath = GetSafePath(id);
        var backupPath = GetSafeBackupFilePath(id, backupId);
        WorkflowGraph restored;

        lock (_lock)
        {
            if (!File.Exists(backupPath))
                throw new InvalidOperationException($"Backup '{backupId}' for workflow '{id}' not found.");

            var backupJson = File.ReadAllText(backupPath);
            var parsed = WorkflowJson.Deserialize<WorkflowGraph>(backupJson)
                ?? throw new InvalidOperationException($"Backup '{backupId}' could not be deserialized.");

            restored = parsed with
            {
                Id = id,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };

            var errors = WorkflowValidator.ValidateForSave(restored)
                .Where(static i => i.Severity == ValidationSeverity.Error)
                .Select(static i => i.Message)
                .ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException("Cannot restore invalid backup: " + string.Join("; ", errors));

            Directory.CreateDirectory(_directory);
            TryBackupExistingFileLocked(id, livePath);
            WriteAtomicLocked(livePath, WorkflowJson.Serialize(restored));
            UpdateCacheAfterWriteLocked(livePath, restored);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, id));
        return restored;
    }

    public void EnsureStarterWorkflow()
    {
        if (ListAll().Count > 0) return;
        Save(CreateStarterLeveTurnInWorkflow());
    }

    public static WorkflowGraph CreateStarterLeveTurnInWorkflow() => new()
    {
        Id = "starter-leve-turnin",
        Name = "Starter: Levequest Turn-In Micro-Loop",
        Description = "Standalone example showing While loop, NPC interaction, Leve acceptance, HQ item handover, and OnError cleanup.",
        Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
        {
            ["npcDataId"] = new() { Type = "int", Default = WorkflowValue.FromInt(1037282), Exposed = true, Label = "Levemete NPC DataId" },
            ["itemId"] = new() { Type = "int", Default = WorkflowValue.FromInt(36116), Exposed = true, Label = "HQ Turn-In Item ID" },
            ["minAllowances"] = new() { Type = "int", Default = WorkflowValue.FromInt(1), Exposed = true, Label = "Min Leve Allowances" },
            ["maxLoops"] = new() { Type = "int", Default = WorkflowValue.FromInt(5), Exposed = true, Label = "Max Turn-Ins" }
        },
        Nodes =
        [
            new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 140) },
            new WorkflowNode
            {
                Id = "n_while",
                Type = "core.while",
                Label = "Has Leves & HQ Items",
                Position = new(240, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["condition"] = WorkflowValue.FromString("leves.allowances >= vars.minAllowances && inventory.hq(vars.itemId) >= 3"),
                    ["maxIterations"] = WorkflowValue.FromString("{{ vars.maxLoops }}")
                }
            },
            new WorkflowNode
            {
                Id = "n_npc",
                Type = "game.interactNpc",
                Label = "Talk to Levemete",
                Position = new(500, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["expectedAddon"] = WorkflowValue.FromString("SelectString")
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 2, RetryDelayMs = 600 }
            },
            new WorkflowNode
            {
                Id = "n_handover",
                Type = "game.handOverItem",
                Label = "Hand Over HQ Item",
                Position = new(760, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["itemId"] = WorkflowValue.FromString("{{ vars.itemId }}"),
                    ["hqOnly"] = WorkflowValue.FromBool(true),
                    ["quantity"] = WorkflowValue.FromInt(3)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new WorkflowNode
            {
                Id = "n_complete",
                Type = "game.completeTurnIn",
                Label = "Complete Turn-In",
                Position = new(1020, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["action"] = WorkflowValue.FromString("complete")
                }
            },
            new WorkflowNode
            {
                Id = "n_recover",
                Type = "game.closeAddons",
                Label = "OnError: Close Windows",
                Position = new(640, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("all")
                }
            },
            new WorkflowNode
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Log Finished",
                Position = new(240, 320),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Leve loop complete! Remaining allowances: {{ leves.allowances }}")
                }
            }
        ],
        Edges =
        [
            new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_npc", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e3", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_handover", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e4", FromNode = "n_handover", FromPort = "exec.out", ToNode = "n_complete", ToPort = "exec.in" },
            new WorkflowEdge
            {
                Id = "e5",
                FromNode = "n_complete",
                FromPort = "exec.out",
                ToNode = "n_while",
                ToPort = "exec.in",
                Routing = "step",
                LoopSide = "top",
                AboveNodes = true,
                Label = "Next Iteration"
            },
            new WorkflowEdge { Id = "e6", FromNode = "n_npc", FromPort = "exec.error", ToNode = "n_recover", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e7", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static void WriteAtomicLocked(string path, string json)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private string GetSafePath(string id)
    {
        if (!WorkflowGraph.IsValidId(id))
            throw new ArgumentException($"Invalid workflow id '{id}'. Use only letters, digits, '-' or '_'.", nameof(id));
        return Path.Combine(_directory, $"{id}.json");
    }

    private string GetSafeBackupDirectory(string workflowId)
    {
        if (!WorkflowGraph.IsValidId(workflowId))
            throw new ArgumentException($"Invalid workflow id '{workflowId}'. Use only letters, digits, '-' or '_'.", nameof(workflowId));
        return Path.Combine(_directory, BackupsFolderName, workflowId);
    }

    private string GetSafeBackupFilePath(string workflowId, string backupId)
    {
        var backupDir = GetSafeBackupDirectory(workflowId);
        if (!IsValidBackupId(backupId))
            throw new ArgumentException($"Invalid backup id '{backupId}'.", nameof(backupId));

        var fullDir = Path.GetFullPath(backupDir);
        var fullFile = Path.GetFullPath(Path.Combine(fullDir, $"{backupId}.json"));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullFile.StartsWith(fullDir + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException($"Invalid backup id '{backupId}'.", nameof(backupId));

        return fullFile;
    }

    private void TryBackupExistingFileLocked(string workflowId, string livePath)
    {
        if (!File.Exists(livePath)) return;

        try
        {
            var backupDir = GetSafeBackupDirectory(workflowId);
            Directory.CreateDirectory(backupDir);

            var baseStamp = _timeProvider.GetUtcNow().ToString(BackupTimestampFormat, CultureInfo.InvariantCulture);
            var candidatePath = Path.Combine(backupDir, $"{baseStamp}.json");
            if (File.Exists(candidatePath))
            {
                var found = false;
                for (var suffix = 1; suffix <= 999; suffix++)
                {
                    var next = Path.Combine(backupDir, $"{baseStamp}-{suffix}.json");
                    if (!File.Exists(next))
                    {
                        candidatePath = next;
                        found = true;
                        break;
                    }
                }
                if (!found) return;
            }

            var bytes = File.ReadAllBytes(livePath);
            WriteAtomicBytesLocked(candidatePath, bytes);
            PruneBackupsLocked(backupDir);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _backupWarningLogged, 1) == 0)
            {
                try
                {
                    _onWarning?.Invoke($"Rolling workflow backup skipped (fail-open): {ex.Message}");
                }
                catch
                {
                    // Never allow warning callback failures to block workflow writes.
                }
            }
        }
    }

    private static void WriteAtomicBytesLocked(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private static void PruneBackupsLocked(string backupDir)
    {
        var files = Directory.EnumerateFiles(backupDir, "*.json")
            .Select(static f => (Path: f, Id: Path.GetFileNameWithoutExtension(f)))
            .Where(static x => IsValidBackupId(x.Id))
            .ToList();

        if (files.Count <= MaxBackupsPerWorkflow) return;

        files.Sort(static (a, b) => CompareBackupIdsDescending(a.Id, b.Id));
        for (var i = MaxBackupsPerWorkflow; i < files.Count; i++)
        {
            try
            {
                File.Delete(files[i].Path);
            }
            catch
            {
                // Best-effort pruning.
            }
        }
    }

    private static DateTimeOffset ParseBackupTimestampUtc(string backupId, DateTime fallbackUtc)
    {
        if (backupId.Length >= 18 &&
            DateTimeOffset.TryParseExact(
                backupId[..18],
                BackupTimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(fallbackUtc, DateTimeKind.Utc));
    }

    private static int CompareBackupIdsDescending(string a, string b)
    {
        var aStamp = a.Length >= 18 ? a[..18] : a;
        var bStamp = b.Length >= 18 ? b[..18] : b;
        var cmp = string.CompareOrdinal(bStamp, aStamp);
        if (cmp != 0) return cmp;

        var aSuffix = a.Length > 19 && int.TryParse(a[19..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var av) ? av : 0;
        var bSuffix = b.Length > 19 && int.TryParse(b[19..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bv) ? bv : 0;
        return bSuffix.CompareTo(aSuffix);
    }

    private void RaiseChanged(WorkflowRepositoryChangedEventArgs args)
    {
        var handlers = Changed;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<WorkflowRepositoryChangedEventArgs>)d)(args);
            }
            catch
            {
                // Isolate subscriber failures from repository writes.
            }
        }
    }
}
