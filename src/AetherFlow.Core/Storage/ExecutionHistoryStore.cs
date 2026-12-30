using System.Threading.Channels;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Storage;

/// <summary>
/// Crash-safe, off-thread execution history store using atomic file replacement,
/// a single-writer async channel pump, corrupt-index recovery, orphan cleanup,
/// retention/size pruning, and lock-free <see cref="Volatile.Read"/> summary reads for ImGui.
/// </summary>
public sealed class ExecutionHistoryStore : IExecutionHistoryStore, IDisposable
{
    public const long DefaultMaxTotalBytes = 25L * 1024 * 1024;
    private const int HotDetailCacheCapacity = 32;

    private readonly string _directory;
    private readonly string _runsDirectory;
    private readonly string _indexPath;
    private readonly long _maxTotalBytes;
    private readonly Action<string>? _onWarning;

    private readonly object _stateLock = new();
    private readonly List<RunSummary> _summaries = [];
    private readonly Dictionary<string, RunHistoryDetail> _hotDetails = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _hotOrder = new();

    // Accessed exclusively by the single-reader background pump thread.
    private readonly Dictionary<string, long> _persistedFileSizes = new(StringComparer.Ordinal);
    private long _persistedTotalBytes;
    private bool _byteTrackingInitialized;

    private IReadOnlyList<RunSummary> _cachedSummaries = [];
    private bool _persistEnabled;
    private int _maxRecords;
    private bool _failOpenInMemory;
    private int _disposed;

    private readonly Channel<HistoryCommand> _channel;
    private readonly Task _pumpTask;

    public ExecutionHistoryStore(
        string directory,
        bool persistEnabled = true,
        int maxRecords = PluginSettingsSnapshot.DefaultMaxExecutionHistoryRecords,
        Action<string>? onWarning = null,
        long maxTotalBytes = DefaultMaxTotalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = directory;
        _runsDirectory = Path.Combine(_directory, "runs");
        _indexPath = Path.Combine(_directory, "index.json");
        _persistEnabled = persistEnabled;
        _maxRecords = Math.Clamp(maxRecords, PluginSettingsSnapshot.MinExecutionHistoryRecords, PluginSettingsSnapshot.MaxExecutionHistoryRecordsLimit);
        _onWarning = onWarning;
        _maxTotalBytes = Math.Max(16 * 1024, maxTotalBytes);

        InitializeStorage();

        _channel = Channel.CreateUnbounded<HistoryCommand>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _pumpTask = Task.Run(PumpCommandsAsync);

        if (!_failOpenInMemory)
            _ = _channel.Writer.TryWrite(HistoryCommand.ReconcileOrphans());
    }

    public event Action<ExecutionHistoryChangedEventArgs>? HistoryChanged;

    public int MaxRecords
    {
        get { lock (_stateLock) return _maxRecords; }
    }

    public bool PersistEnabled
    {
        get { lock (_stateLock) return _persistEnabled; }
    }

    public bool IsInMemoryFailOpen => Volatile.Read(ref _failOpenInMemory);

    public IReadOnlyList<RunSummary> GetSummaries() => Volatile.Read(ref _cachedSummaries);

    public ExecutionHistoryListResult QuerySummaries(ExecutionHistoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var all = Volatile.Read(ref _cachedSummaries);
        var wfFilter = string.IsNullOrWhiteSpace(query.WorkflowId) ? null : query.WorkflowId.Trim();
        var statusFilter = string.IsNullOrWhiteSpace(query.Status) || string.Equals(query.Status, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : query.Status.Trim();
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();

        var filtered = new List<RunSummary>(all.Count);
        foreach (var run in all)
        {
            if (wfFilter is not null && !string.Equals(run.WorkflowId, wfFilter, StringComparison.Ordinal))
                continue;

            if (statusFilter is not null && !string.Equals(run.Status.ToString(), statusFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (search is not null)
            {
                var matches = run.RunId.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || run.WorkflowId.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || (run.WorkflowName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (run.StatusReason?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (run.ErrorCode?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (run.FailedNodeId?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!matches)
                    continue;
            }

            filtered.Add(run);
        }

        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 1000);
        var page = offset >= filtered.Count
            ? (IReadOnlyList<RunSummary>)[]
            : filtered.Skip(offset).Take(limit).ToArray();

        int maxRec;
        bool persist;
        lock (_stateLock)
        {
            maxRec = _maxRecords;
            persist = _persistEnabled && !_failOpenInMemory;
        }

        return new ExecutionHistoryListResult(page, filtered.Count, maxRec, persist);
    }

    public async Task<RunHistoryDetail?> GetDetailAsync(string runId, CancellationToken ct = default)
    {
        ValidateRunId(runId);

        lock (_stateLock)
        {
            if (_hotDetails.TryGetValue(runId, out var cached))
                return cached;

            if (_failOpenInMemory || !_persistEnabled)
                return null;
        }

        var path = GetRunFilePath(runId);
        if (!File.Exists(path))
            return null;

        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var detail = WorkflowJson.Deserialize<RunHistoryDetail>(json);
            if (detail is not null)
            {
                lock (_stateLock)
                    CacheHotDetailLocked(runId, detail);
            }
            return detail;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Warn($"Failed to read execution history detail '{runId}': {ex.Message}");
            return null;
        }
    }

    public async Task<string?> ExportJsonAsync(string runId, CancellationToken ct = default)
    {
        var detail = await GetDetailAsync(runId, ct).ConfigureAwait(false);
        return detail is null ? null : WorkflowJson.Serialize(detail);
    }

    public void Record(RunHistoryDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ValidateRunId(detail.Summary.RunId);

        var sanitized = ExecutionHistorySanitizer.SanitizeDetail(detail);
        var runId = sanitized.Summary.RunId;

        int totalCount;
        bool shouldPersist;
        List<string> prunedIds = [];
        List<RunSummary> snapshotCopy;

        lock (_stateLock)
        {
            // Insert newest first, replacing any duplicate RunId defensively.
            _summaries.RemoveAll(s => string.Equals(s.RunId, runId, StringComparison.Ordinal));
            _summaries.Insert(0, sanitized.Summary);
            CacheHotDetailLocked(runId, sanitized);

            while (_summaries.Count > _maxRecords)
            {
                var removed = _summaries[^1];
                _summaries.RemoveAt(_summaries.Count - 1);
                prunedIds.Add(removed.RunId);
                RemoveHotDetailLocked(removed.RunId);
            }

            snapshotCopy = [.. _summaries];
            totalCount = snapshotCopy.Count;
            shouldPersist = _persistEnabled && !_failOpenInMemory && Volatile.Read(ref _disposed) == 0;
            Volatile.Write(ref _cachedSummaries, snapshotCopy);
        }

        RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Added, runId, totalCount));

        if (shouldPersist)
            EnqueueCommand(HistoryCommand.Record(sanitized, snapshotCopy, prunedIds));
    }

    public async Task<bool> DeleteAsync(string runId, CancellationToken ct = default)
    {
        ValidateRunId(runId);

        bool removed;
        int totalCount;
        bool shouldPersist;
        List<RunSummary> snapshotCopy;

        lock (_stateLock)
        {
            var removedCount = _summaries.RemoveAll(s => string.Equals(s.RunId, runId, StringComparison.Ordinal));
            removed = removedCount > 0;
            RemoveHotDetailLocked(runId);
            snapshotCopy = [.. _summaries];
            totalCount = snapshotCopy.Count;
            shouldPersist = !_failOpenInMemory && Volatile.Read(ref _disposed) == 0;
            if (removed)
                Volatile.Write(ref _cachedSummaries, snapshotCopy);
        }

        if (!removed)
            return false;

        RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Deleted, runId, totalCount));

        if (shouldPersist)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (EnqueueCommand(HistoryCommand.Delete(runId, snapshotCopy, tcs)))
                await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<int> ClearAsync(string? workflowId = null, CancellationToken ct = default)
    {
        var wfFilter = string.IsNullOrWhiteSpace(workflowId) ? null : workflowId.Trim();
        var deletedIds = new List<string>();
        int totalCount;
        bool shouldPersist;
        List<RunSummary> snapshotCopy;

        lock (_stateLock)
        {
            if (wfFilter is null)
            {
                foreach (var s in _summaries)
                    deletedIds.Add(s.RunId);
                _summaries.Clear();
                _hotDetails.Clear();
                _hotOrder.Clear();
            }
            else
            {
                for (var i = _summaries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_summaries[i].WorkflowId, wfFilter, StringComparison.Ordinal))
                    {
                        var id = _summaries[i].RunId;
                        deletedIds.Add(id);
                        _summaries.RemoveAt(i);
                        RemoveHotDetailLocked(id);
                    }
                }
            }

            snapshotCopy = [.. _summaries];
            totalCount = snapshotCopy.Count;
            shouldPersist = !_failOpenInMemory && Volatile.Read(ref _disposed) == 0;
            Volatile.Write(ref _cachedSummaries, snapshotCopy);
        }

        if (deletedIds.Count > 0)
            RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Cleared, null, totalCount));

        if (shouldPersist && (deletedIds.Count > 0 || wfFilter is null))
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (EnqueueCommand(HistoryCommand.Clear(deletedIds, clearAllFiles: wfFilter is null, snapshotCopy, tcs)))
                await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        return deletedIds.Count;
    }

    public void ApplyRetention(int maxRecords)
    {
        bool persist;
        lock (_stateLock)
            persist = _persistEnabled;
        ApplySettings(persist, maxRecords);
    }

    public void ApplySettings(bool persistEnabled, int maxRecords)
    {
        var clamped = Math.Clamp(
            maxRecords,
            PluginSettingsSnapshot.MinExecutionHistoryRecords,
            PluginSettingsSnapshot.MaxExecutionHistoryRecordsLimit);

        var prunedIds = new List<string>();
        List<RunSummary> snapshotCopy;
        bool changed;
        bool shouldPersistPrune;

        lock (_stateLock)
        {
            _persistEnabled = persistEnabled;
            _maxRecords = clamped;

            while (_summaries.Count > _maxRecords)
            {
                var removed = _summaries[^1];
                _summaries.RemoveAt(_summaries.Count - 1);
                prunedIds.Add(removed.RunId);
                RemoveHotDetailLocked(removed.RunId);
            }

            changed = prunedIds.Count > 0;
            snapshotCopy = [.. _summaries];
            if (changed)
                Volatile.Write(ref _cachedSummaries, snapshotCopy);

            shouldPersistPrune = changed && !_failOpenInMemory && Volatile.Read(ref _disposed) == 0;
        }

        if (changed)
            RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Pruned, null, snapshotCopy.Count));

        if (shouldPersistPrune)
            EnqueueCommand(HistoryCommand.ApplyRetention(prunedIds, snapshotCopy));
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (EnqueueCommand(HistoryCommand.Flush(tcs)))
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        try
        {
            _pumpTask.Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Never throw out of plugin unload.
        }
    }

    private void InitializeStorage()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_runsDirectory);

            // Probe directory writability once at startup so read-only locations fail open cleanly.
            var probePath = Path.Combine(_directory, $".write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probePath, "ok");
            File.Delete(probePath);
        }
        catch (Exception ex)
        {
            _failOpenInMemory = true;
            Warn($"Execution history directory '{_directory}' is unwritable; failing open to in-memory ring buffer: {ex.Message}");
            return;
        }

        if (!File.Exists(_indexPath))
        {
            // If runs exist without index.json, rebuild from disk so no runs are lost.
            var rebuilt = RebuildSummariesFromRunsDirectory();
            if (rebuilt.Count > 0)
            {
                ApplyInitialLoadedSummaries(rebuilt);
                TryWriteIndexAtomic(rebuilt);
            }
            return;
        }

        try
        {
            var json = File.ReadAllText(_indexPath);
            var loaded = WorkflowJson.Deserialize<List<RunSummary>>(json);
            if (loaded is null)
                throw new InvalidDataException("index.json deserialized to null.");

            var valid = loaded
                .Where(static s => s is not null && WorkflowGraph.IsValidId(s.RunId))
                .OrderByDescending(static s => s.StartedAtUtc)
                .ThenByDescending(static s => s.FinishedAtUtc)
                .ToList();
            ApplyInitialLoadedSummaries(valid);
        }
        catch (Exception ex)
        {
            RecoverCorruptIndex(ex);
        }
    }

    private void RecoverCorruptIndex(Exception parseError)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(_directory, $"index.corrupt.{stamp}.json");
        try
        {
            if (File.Exists(_indexPath))
                File.Move(_indexPath, backupPath, overwrite: true);
        }
        catch (Exception moveEx)
        {
            Warn($"Could not quarantine corrupt history index: {moveEx.Message}");
        }

        Warn($"Execution history index.json was corrupt ({parseError.Message}); backed up to '{Path.GetFileName(backupPath)}' and rebuilding from runs/.");
        var rebuilt = RebuildSummariesFromRunsDirectory();
        ApplyInitialLoadedSummaries(rebuilt);
        TryWriteIndexAtomic(rebuilt);
    }

    private List<RunSummary> RebuildSummariesFromRunsDirectory()
    {
        var rebuilt = new List<RunSummary>();
        if (!Directory.Exists(_runsDirectory))
            return rebuilt;

        foreach (var file in Directory.EnumerateFiles(_runsDirectory, "*.json"))
        {
            try
            {
                var detail = WorkflowJson.Deserialize<RunHistoryDetail>(File.ReadAllText(file));
                if (detail?.Summary is { } sum && WorkflowGraph.IsValidId(sum.RunId))
                    rebuilt.Add(sum);
            }
            catch
            {
                // Skip individual corrupt detail files during rebuild.
            }
        }

        rebuilt.Sort(static (a, b) =>
        {
            var cmp = b.StartedAtUtc.CompareTo(a.StartedAtUtc);
            return cmp != 0 ? cmp : b.FinishedAtUtc.CompareTo(a.FinishedAtUtc);
        });
        return rebuilt;
    }

    private void ApplyInitialLoadedSummaries(List<RunSummary> loaded)
    {
        lock (_stateLock)
        {
            _summaries.Clear();
            var limit = Math.Min(loaded.Count, _maxRecords);
            for (var i = 0; i < limit; i++)
                _summaries.Add(loaded[i]);
            Volatile.Write(ref _cachedSummaries, _summaries.ToArray());
        }
    }

    private async Task PumpCommandsAsync()
    {
        await foreach (var cmd in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (cmd.Kind)
                {
                    case HistoryCommandKind.Record:
                        HandleRecordCommand(cmd);
                        break;
                    case HistoryCommandKind.Delete:
                        HandleDeleteCommand(cmd);
                        break;
                    case HistoryCommandKind.Clear:
                        HandleClearCommand(cmd);
                        break;
                    case HistoryCommandKind.ApplyRetention:
                        HandleRetentionCommand(cmd);
                        break;
                    case HistoryCommandKind.ReconcileOrphans:
                        HandleReconcileOrphans();
                        break;
                    case HistoryCommandKind.Flush:
                        cmd.Completion?.TrySetResult(true);
                        break;
                }
            }
            catch (Exception ex)
            {
                Warn($"Execution history background write failed ({cmd.Kind}): {ex.Message}");
                cmd.Completion?.TrySetResult(false);
            }
        }
    }

    private void HandleRecordCommand(HistoryCommand cmd)
    {
        if (_failOpenInMemory || cmd.Detail is null)
            return;

        try
        {
            EnsureByteTrackingInitialized();
            var runId = cmd.Detail.Summary.RunId;

            if (cmd.PrunedIds is not null)
            {
                foreach (var id in cmd.PrunedIds)
                    TryDeleteRunFile(id);
            }

            bool isStillIndexed;
            lock (_stateLock)
                isStillIndexed = _summaries.Exists(s => string.Equals(s.RunId, runId, StringComparison.Ordinal));
            if (!isStillIndexed)
                return;

            Directory.CreateDirectory(_runsDirectory);
            var runPath = GetRunFilePath(runId);
            var json = WorkflowJson.Serialize(cmd.Detail);
            var bytesWritten = WriteAtomic(runPath, json);
            TrackPersistedFileSize(runId, bytesWritten);

            EnforceDiskSizeCapAndRewriteIndex();
        }
        catch (Exception ex)
        {
            Warn($"Failed writing execution history run '{cmd.Detail.Summary.RunId}': {ex.Message}");
        }
    }

    private void HandleDeleteCommand(HistoryCommand cmd)
    {
        try
        {
            if (!_failOpenInMemory && cmd.RunId is not null)
            {
                EnsureByteTrackingInitialized();
                TryDeleteRunFile(cmd.RunId);
                TryWriteIndexAtomic(GetSummaries());
            }
            cmd.Completion?.TrySetResult(true);
        }
        catch (Exception ex)
        {
            Warn($"Failed deleting execution history run '{cmd.RunId}': {ex.Message}");
            cmd.Completion?.TrySetResult(false);
        }
    }

    private void HandleClearCommand(HistoryCommand cmd)
    {
        try
        {
            if (!_failOpenInMemory)
            {
                EnsureByteTrackingInitialized();
                if (cmd.ClearAllFiles && Directory.Exists(_runsDirectory))
                {
                    foreach (var file in Directory.EnumerateFiles(_runsDirectory, "*.json"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    _persistedFileSizes.Clear();
                    _persistedTotalBytes = 0;
                }
                else if (cmd.PrunedIds is not null)
                {
                    foreach (var id in cmd.PrunedIds)
                        TryDeleteRunFile(id);
                }

                TryWriteIndexAtomic(GetSummaries());
            }
            cmd.Completion?.TrySetResult(true);
        }
        catch (Exception ex)
        {
            Warn($"Failed clearing execution history: {ex.Message}");
            cmd.Completion?.TrySetResult(false);
        }
    }

    private void HandleRetentionCommand(HistoryCommand cmd)
    {
        if (_failOpenInMemory)
            return;

        EnsureByteTrackingInitialized();
        if (cmd.PrunedIds is not null)
        {
            foreach (var id in cmd.PrunedIds)
                TryDeleteRunFile(id);
        }

        EnforceDiskSizeCapAndRewriteIndex();
    }

    private void HandleReconcileOrphans()
    {
        if (_failOpenInMemory || !Directory.Exists(_runsDirectory))
            return;

        var currentSummaries = GetSummaries();
        var indexedIds = new HashSet<string>(currentSummaries.Select(static s => s.RunId), StringComparer.Ordinal);
        var existingFiles = new HashSet<string>(StringComparer.Ordinal);

        _persistedFileSizes.Clear();
        _persistedTotalBytes = 0;
        _byteTrackingInitialized = true;

        foreach (var file in Directory.EnumerateFiles(_runsDirectory, "*.json"))
        {
            var runId = Path.GetFileNameWithoutExtension(file);
            if (!indexedIds.Contains(runId))
            {
                try { File.Delete(file); } catch { }
            }
            else
            {
                existingFiles.Add(runId);
                try
                {
                    var len = new FileInfo(file).Length;
                    _persistedFileSizes[runId] = len;
                    _persistedTotalBytes += len;
                }
                catch { }
            }
        }

        // Remove stale index entries whose detail files disappeared on disk (ignoring in-flight hot details).
        List<RunSummary>? prunedSnapshot = null;
        lock (_stateLock)
        {
            var removed = _summaries.RemoveAll(s => !existingFiles.Contains(s.RunId) && !_hotDetails.ContainsKey(s.RunId));
            if (removed > 0)
            {
                prunedSnapshot = [.. _summaries];
                Volatile.Write(ref _cachedSummaries, prunedSnapshot);
            }
        }

        if (prunedSnapshot is not null)
        {
            TryWriteIndexAtomic(prunedSnapshot);
            RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Pruned, null, prunedSnapshot.Count));
        }
        else
        {
            EnforceDiskSizeCapAndRewriteIndex();
        }
    }

    private void EnsureByteTrackingInitialized()
    {
        if (_byteTrackingInitialized || _failOpenInMemory)
            return;

        _persistedFileSizes.Clear();
        _persistedTotalBytes = 0;
        if (Directory.Exists(_runsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(_runsDirectory, "*.json"))
            {
                try
                {
                    var len = new FileInfo(file).Length;
                    var runId = Path.GetFileNameWithoutExtension(file);
                    _persistedFileSizes[runId] = len;
                    _persistedTotalBytes += len;
                }
                catch { }
            }
        }
        _byteTrackingInitialized = true;
    }

    private void TrackPersistedFileSize(string runId, long newSize)
    {
        if (_persistedFileSizes.TryGetValue(runId, out var oldSize))
            _persistedTotalBytes -= oldSize;
        _persistedFileSizes[runId] = newSize;
        _persistedTotalBytes += newSize;
    }

    private void UntrackPersistedFileSize(string runId)
    {
        if (_persistedFileSizes.Remove(runId, out var oldSize))
            _persistedTotalBytes = Math.Max(0, _persistedTotalBytes - oldSize);
    }

    private void EnforceDiskSizeCapAndRewriteIndex()
    {
        if (_failOpenInMemory || !Directory.Exists(_runsDirectory))
            return;

        EnsureByteTrackingInitialized();

        List<string>? idsToDelete = null;
        List<RunSummary> finalSummaries;
        var remainingBytes = _persistedTotalBytes;

        lock (_stateLock)
        {
            // Keep at least the newest single run even if a single test file is large.
            while (remainingBytes > _maxTotalBytes && _summaries.Count > 1)
            {
                var oldest = _summaries[^1];
                _summaries.RemoveAt(_summaries.Count - 1);
                RemoveHotDetailLocked(oldest.RunId);
                idsToDelete ??= [];
                idsToDelete.Add(oldest.RunId);
                if (_persistedFileSizes.TryGetValue(oldest.RunId, out var removedSize))
                    remainingBytes -= removedSize;
            }

            finalSummaries = [.. _summaries];
            if (idsToDelete is not null)
                Volatile.Write(ref _cachedSummaries, finalSummaries);
        }

        if (idsToDelete is not null)
        {
            foreach (var id in idsToDelete)
                TryDeleteRunFile(id);
        }

        TryWriteIndexAtomic(finalSummaries);

        if (idsToDelete is not null)
            RaiseChanged(new ExecutionHistoryChangedEventArgs(ExecutionHistoryChangeKind.Pruned, null, finalSummaries.Count));
    }

    private void CacheHotDetailLocked(string runId, RunHistoryDetail detail)
    {
        var capacity = (_failOpenInMemory || !_persistEnabled)
            ? _maxRecords
            : HotDetailCacheCapacity;

        if (_hotDetails.ContainsKey(runId))
        {
            _hotDetails[runId] = detail;
            return;
        }

        _hotDetails[runId] = detail;
        _hotOrder.AddFirst(runId);

        while (_hotOrder.Count > Math.Max(1, capacity))
        {
            var oldest = _hotOrder.Last!.Value;
            _hotOrder.RemoveLast();
            _hotDetails.Remove(oldest);
        }
    }

    private void RemoveHotDetailLocked(string runId)
    {
        if (_hotDetails.Remove(runId))
            _hotOrder.Remove(runId);
    }

    private bool EnqueueCommand(HistoryCommand cmd)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        return _channel.Writer.TryWrite(cmd);
    }

    private void TryWriteIndexAtomic(IReadOnlyList<RunSummary> summaries)
    {
        if (_failOpenInMemory)
            return;

        try
        {
            Directory.CreateDirectory(_directory);
            _ = WriteAtomic(_indexPath, WorkflowJson.Serialize(summaries));
        }
        catch (Exception ex)
        {
            Warn($"Failed to write execution history index.json: {ex.Message}");
        }
    }

    private static long WriteAtomic(string destinationPath, string json)
    {
        var temp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, destinationPath, overwrite: true);
            return bytes.LongLength;
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch { }
            throw;
        }
    }

    private void TryDeleteRunFile(string runId)
    {
        if (!WorkflowGraph.IsValidId(runId))
            return;

        try
        {
            var path = GetRunFilePath(runId);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
        finally
        {
            UntrackPersistedFileSize(runId);
        }
    }

    private string GetRunFilePath(string runId)
    {
        ValidateRunId(runId);
        return Path.Combine(_runsDirectory, $"{runId}.json");
    }

    private static void ValidateRunId(string runId)
    {
        if (!WorkflowGraph.IsValidId(runId))
            throw new ArgumentException($"Invalid runId '{runId}'. Use 1-64 characters: letters, digits, '-' or '_'.", nameof(runId));
    }

    private void Warn(string message)
    {
        try { _onWarning?.Invoke(message); } catch { }
    }

    private void RaiseChanged(ExecutionHistoryChangedEventArgs args)
    {
        var handlers = HistoryChanged;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<ExecutionHistoryChangedEventArgs>)d)(args); }
            catch { /* Isolate subscriber faults from history store updates. */ }
        }
    }

    private enum HistoryCommandKind
    {
        Record,
        Delete,
        Clear,
        ApplyRetention,
        ReconcileOrphans,
        Flush
    }

    private sealed record HistoryCommand(
        HistoryCommandKind Kind,
        RunHistoryDetail? Detail = null,
        string? RunId = null,
        IReadOnlyList<RunSummary>? Summaries = null,
        IReadOnlyList<string>? PrunedIds = null,
        bool ClearAllFiles = false,
        TaskCompletionSource<bool>? Completion = null)
    {
        public static HistoryCommand Record(RunHistoryDetail detail, IReadOnlyList<RunSummary> summaries, IReadOnlyList<string> prunedIds)
            => new(HistoryCommandKind.Record, Detail: detail, Summaries: summaries, PrunedIds: prunedIds);

        public static HistoryCommand Delete(string runId, IReadOnlyList<RunSummary> summaries, TaskCompletionSource<bool> tcs)
            => new(HistoryCommandKind.Delete, RunId: runId, Summaries: summaries, Completion: tcs);

        public static HistoryCommand Clear(IReadOnlyList<string> prunedIds, bool clearAllFiles, IReadOnlyList<RunSummary> summaries, TaskCompletionSource<bool> tcs)
            => new(HistoryCommandKind.Clear, Summaries: summaries, PrunedIds: prunedIds, ClearAllFiles: clearAllFiles, Completion: tcs);

        public static HistoryCommand ApplyRetention(IReadOnlyList<string> prunedIds, IReadOnlyList<RunSummary> summaries)
            => new(HistoryCommandKind.ApplyRetention, Summaries: summaries, PrunedIds: prunedIds);

        public static HistoryCommand ReconcileOrphans()
            => new(HistoryCommandKind.ReconcileOrphans);

        public static HistoryCommand Flush(TaskCompletionSource<bool> tcs)
            => new(HistoryCommandKind.Flush, Completion: tcs);
    }
}
