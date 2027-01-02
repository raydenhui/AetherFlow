using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

internal sealed record E2EHarnessOptions(
    bool StartBridge = true,
    bool AutoStartTriggerEngine = false,
    bool EnableExtensions = true,
    bool ServeRealWebAssets = false,
    PluginSettingsSnapshot? InitialSettings = null,
    bool PersistHistory = true,
    int MaxHistoryRecords = 50,
    long MaxHistoryTotalBytes = ExecutionHistoryStore.DefaultMaxTotalBytes,
    TimeSpan? GameStatusInterval = null,
    bool WirePluginStyleSettingsSync = true,
    int InitialStuckWatchdogThreshold = 0,
    Action<string>? OnRepositoryWarning = null);

/// <summary>
/// Light delegating gateway decorator allowing E2E tests to intercept
/// <see cref="IGameGateway.SearchItemsAsync"/> without changing production contracts.
/// </summary>
internal sealed class InterceptingGameGateway(FakeGameGateway inner) : IGameGateway
{
    public FakeGameGateway Inner { get; } = inner;

    public Func<string, int, CancellationToken, Task<IReadOnlyList<ItemSearchEntry>>>? SearchItemsOverrideAsync { get; set; }

    public GameStateSnapshot LatestSnapshot => Inner.LatestSnapshot;

    public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        => Inner.GetItemCountAsync(itemId, hqOnly, ct);

    public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct)
        => Inner.TryInteractNpcAsync(dataId, maxDistance, ct);

    public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct)
        => Inner.IsAddonReadyAsync(addonName, ct);

    public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct)
        => Inner.AdvanceTalkAsync(skipIfAlreadyClosed, ct);

    public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct)
        => Inner.SelectMenuAsync(addonName, textPattern, fallbackIndex, ct);

    public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
        => Inner.SelectYesNoAsync(accept, promptContains, skipIfAlreadyClosed, ct);

    public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
        => Inner.LeveActionAsync(mode, leveId, titleContains, ct);

    public Task<bool> JournalActionAsync(string action, CancellationToken ct)
        => Inner.JournalActionAsync(action, ct);

    public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
        => Inner.HandOverItemAsync(itemId, hqOnly, quantity, ct);

    public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
        => Inner.CloseAddonsAsync(addonNames, ct);

    public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct)
        => Inner.CaptureTargetNpcAsync(ct);

    public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct)
        => Inner.CaptureOpenAddonsAsync(ct);

    public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct)
        => Inner.CaptureOpenMenuAsync(ct);

    public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct)
        => Inner.CaptureOpenLevesAsync(ct);

    public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct)
        => Inner.CaptureInventoryItemsAsync(ct);

    public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds)
        => Inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);

    public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
    {
        var hook = SearchItemsOverrideAsync;
        return hook is not null
            ? hook(query, limit, ct)
            : Inner.SearchItemsAsync(query, limit, ct);
    }

    public string? ResolveLuminaSheetRef(string sheetRef)
        => Inner.ResolveLuminaSheetRef(sheetRef);
}

internal sealed class RecordingBatchIpcInvoker : IBatchIpcInvoker
{
    private readonly object _gate = new();

    public HashSet<string> LoadedPlugins { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int InvalidatePluginCacheCalls { get; private set; }
    public int ClearDelegateCacheCalls { get; private set; }
    public List<(string GateName, IReadOnlyList<IpcTypedArg> Args, string ReturnType, bool RunOnMainThread)> Invocations { get; } = [];
    public Func<string, IReadOnlyList<IpcTypedArg>, string, bool, CancellationToken, Task<WorkflowValue>>? InvokeHandler { get; set; }
    public Func<IReadOnlyList<IpcBatchFieldCall>, bool, CancellationToken, Task<IReadOnlyDictionary<string, WorkflowValue>>>? BatchHandler { get; set; }

    public bool IsPluginLoaded(string pluginInternalName)
    {
        lock (_gate)
            return LoadedPlugins.Contains(pluginInternalName);
    }

    public void InvalidatePluginCache()
    {
        lock (_gate)
            InvalidatePluginCacheCalls++;
    }

    public void ClearDelegateCache()
    {
        lock (_gate)
            ClearDelegateCacheCalls++;
    }

    public Task<WorkflowValue> InvokeAsync(
        string gateName,
        IReadOnlyList<IpcTypedArg> args,
        string returnType,
        bool runOnMainThread,
        CancellationToken ct)
    {
        lock (_gate)
            Invocations.Add((gateName, args.ToArray(), returnType, runOnMainThread));

        var handler = InvokeHandler;
        return handler is not null
            ? handler(gateName, args, returnType, runOnMainThread, ct)
            : Task.FromResult(WorkflowValue.FromBool(true));
    }

    public Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(
        IReadOnlyList<IpcBatchFieldCall> calls,
        bool runOnMainThread,
        CancellationToken ct)
    {
        var handler = BatchHandler;
        if (handler is not null)
            return handler(calls, runOnMainThread, ct);

        var dict = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var call in calls)
            dict[call.Key] = WorkflowValue.FromBool(true);
        return Task.FromResult<IReadOnlyDictionary<string, WorkflowValue>>(dict);
    }
}

internal sealed class RecordingTier3Transport(MainThreadMicroDispatcher? dispatcher = null) : ITier3AddonTransport
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool> _queryStateEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HashSet<string> LoadedPlugins { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int InvalidatePluginCacheCalls { get; private set; }
    public List<(string IpcPrefix, string ExecId, string RequestJson, bool RunOnMainThread)> StartCalls { get; } = [];
    public List<(string IpcPrefix, string ExecId, bool RunOnMainThread)> PollCalls { get; } = [];
    public List<(string IpcPrefix, string ExecId, bool RunOnMainThread)> CancelCalls { get; } = [];
    public List<(string IpcPrefix, bool RunOnMainThread)> QueryStateCalls { get; } = [];

    public Func<string, string, string, bool, CancellationToken, Task<string>>? StartHandler { get; set; }
    public Func<string, string, bool, CancellationToken, Task<string>>? PollHandler { get; set; }
    public Func<string, bool, CancellationToken, Task<string?>>? QueryStateHandler { get; set; }

    public TaskCompletionSource<bool> OnQueryStateEnqueued
    {
        get
        {
            lock (_gate)
                return _queryStateEnqueued;
        }
    }

    public void ResetQueryStateEnqueued()
    {
        lock (_gate)
            _queryStateEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool IsPluginLoaded(string pluginInternalName)
    {
        lock (_gate)
            return LoadedPlugins.Contains(pluginInternalName);
    }

    public void InvalidatePluginCache()
    {
        lock (_gate)
            InvalidatePluginCacheCalls++;
    }

    public Task<string> InvokeStartAsync(
        string ipcPrefix,
        string execId,
        string requestJson,
        bool runOnMainThread,
        CancellationToken ct)
    {
        lock (_gate)
            StartCalls.Add((ipcPrefix, execId, requestJson, runOnMainThread));

        var handler = StartHandler;
        return handler is not null
            ? handler(ipcPrefix, execId, requestJson, runOnMainThread, ct)
            : Task.FromResult("{\"status\":\"completed\",\"outputs\":{}}");
    }

    public Task<string> InvokePollAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct)
    {
        lock (_gate)
            PollCalls.Add((ipcPrefix, execId, runOnMainThread));

        var handler = PollHandler;
        return handler is not null
            ? handler(ipcPrefix, execId, runOnMainThread, ct)
            : Task.FromResult("{\"status\":\"completed\",\"outputs\":{}}");
    }

    public Task InvokeCancelAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct)
    {
        lock (_gate)
            CancelCalls.Add((ipcPrefix, execId, runOnMainThread));
        return Task.CompletedTask;
    }

    public Task<string?> InvokeQueryStateAsync(
        string ipcPrefix,
        bool runOnMainThread,
        CancellationToken ct)
    {
        lock (_gate)
            QueryStateCalls.Add((ipcPrefix, runOnMainThread));

        var handler = QueryStateHandler;
        if (runOnMainThread && dispatcher is not null)
        {
            var task = dispatcher.DispatchAsync<string?>(
                () => handler is not null
                    ? handler(ipcPrefix, runOnMainThread, ct).GetAwaiter().GetResult()
                    : null,
                ct);
            lock (_gate)
                _queryStateEnqueued.TrySetResult(true);
            return task;
        }

        lock (_gate)
            _queryStateEnqueued.TrySetResult(true);

        return handler is not null
            ? handler(ipcPrefix, runOnMainThread, ct)
            : Task.FromResult<string?>(null);
    }
}

/// <summary>
/// Full-stack isolated E2E test harness composing real AetherFlow.Core subsystems
/// over deterministic <see cref="ManualTimeProvider"/>, <see cref="FakeGameGateway"/>,
/// temp storage directories, and an optional ephemeral <c>127.0.0.1:0</c> <see cref="LocalWebBridge"/>.
/// </summary>
internal sealed class E2ETestHarness : IAsyncDisposable, IDisposable
{
    private readonly E2EHarnessOptions _options;
    private readonly List<E2EWebSocketClient> _clients = [];
    private readonly bool _hasSettingsSync;
    private int _disposed;

    public E2ETestHarness(E2EHarnessOptions? options = null)
    {
        _options = options ?? new E2EHarnessOptions();
        TempRoot = Path.Combine(Path.GetTempPath(), $"af-e2e-{Guid.NewGuid():N}");
        WorkflowsDir = Path.Combine(TempRoot, "workflows");
        HistoryDir = Path.Combine(TempRoot, "history");
        PacksDir = Path.Combine(TempRoot, "packs");
        Directory.CreateDirectory(WorkflowsDir);
        Directory.CreateDirectory(HistoryDir);
        Directory.CreateDirectory(PacksDir);

        Time = new ManualTimeProvider();
        Gateway = new FakeGameGateway();
        GatewayDecorator = new InterceptingGameGateway(Gateway);
        Dispatcher = new MainThreadMicroDispatcher(time: Time);
        Registry = new BuiltInNodeRegistry();
        ExpressionCatalog = new ExpressionCatalog();
        ExternalStateStore = new ExternalStateStore(ExpressionCatalog, Time);
        PackIpc = new RecordingBatchIpcInvoker();
        AddonTransport = new RecordingTier3Transport(Dispatcher);
        PackManager = new DeclarativePackManager(PacksDir, Registry, ExternalStateStore, PackIpc);
        AddonManager = new Tier3AddonManager(Registry, ExternalStateStore, AddonTransport, Time);
        ExtensionHost = new CompositeExtensionHost(PackManager, AddonManager);

        var initial = _options.InitialSettings ?? PluginSettingsSnapshot.Default with
        {
            PersistExecutionHistory = _options.PersistHistory,
            MaxExecutionHistoryRecords = _options.MaxHistoryRecords,
            StuckWatchdogThreshold = _options.InitialStuckWatchdogThreshold
        };
        Settings = new InMemoryPluginSettingsStore(initial);
        Repository = new WorkflowRepository(WorkflowsDir, Time, _options.OnRepositoryWarning);
        HistoryStore = new ExecutionHistoryStore(
            HistoryDir,
            persistEnabled: initial.PersistExecutionHistory,
            maxRecords: initial.MaxExecutionHistoryRecords,
            maxTotalBytes: _options.MaxHistoryTotalBytes);

        var evaluator = new ExpressionEvaluator();
        Runner = new WorkflowRunner(
            Registry,
            GatewayDecorator,
            evaluator,
            Time,
            Repository,
            HistoryStore,
            maxLogsPerRun: initial.MaxLogsPerRunRecord,
            stuckWatchdogThreshold: initial.StuckWatchdogThreshold,
            logLevel: initial.LogLevel);

        TriggerEngine = new WorkflowTriggerEngine(
            Runner,
            Repository,
            Registry,
            GatewayDecorator,
            evaluator,
            Time,
            Settings,
            autoStart: _options.AutoStartTriggerEngine);

        EmergencyStop = new EmergencyStopCoordinator(Runner, Settings, TriggerEngine);
        SafetyPolicy = new SafetyPolicy();

        if (_options.WirePluginStyleSettingsSync)
        {
            _hasSettingsSync = true;
            ApplySettingsToRuntime(Settings.GetSettings());
            Settings.SettingsChanged += ApplySettingsToRuntime;
        }

        if (_options.StartBridge)
        {
            Bridge = new LocalWebBridge(
                Runner,
                Repository,
                Registry,
                GatewayDecorator,
                ResolveWebAsset,
                Settings,
                ExpressionCatalog,
                HistoryStore,
                TriggerEngine,
                _options.EnableExtensions ? ExtensionHost : null,
                Time,
                EmergencyStop,
                _options.GameStatusInterval);
            Bridge.Start(preferredPort: 0);
        }
    }

    public string TempRoot { get; }
    public string WorkflowsDir { get; }
    public string HistoryDir { get; }
    public string PacksDir { get; }
    public ManualTimeProvider Time { get; }
    public FakeGameGateway Gateway { get; }
    public InterceptingGameGateway GatewayDecorator { get; }
    public MainThreadMicroDispatcher Dispatcher { get; }
    public BuiltInNodeRegistry Registry { get; }
    public ExpressionCatalog ExpressionCatalog { get; }
    public ExternalStateStore ExternalStateStore { get; }
    public RecordingBatchIpcInvoker PackIpc { get; }
    public RecordingTier3Transport AddonTransport { get; }
    public DeclarativePackManager PackManager { get; }
    public Tier3AddonManager AddonManager { get; }
    public CompositeExtensionHost ExtensionHost { get; }
    public InMemoryPluginSettingsStore Settings { get; }
    public WorkflowRepository Repository { get; }
    public ExecutionHistoryStore HistoryStore { get; }
    public WorkflowRunner Runner { get; }
    public WorkflowTriggerEngine TriggerEngine { get; }
    public EmergencyStopCoordinator EmergencyStop { get; }
    public SafetyPolicy SafetyPolicy { get; }
    public LocalWebBridge? Bridge { get; }
    public int BaselineActiveTimerCount { get; private set; }

    public Uri WebSocketUri
    {
        get
        {
            if (Bridge is null)
                throw new InvalidOperationException("LocalWebBridge was not started for this harness.");
            return new Uri($"ws://127.0.0.1:{Bridge.BoundPort}/ws?token={Bridge.SessionToken}");
        }
    }

    public async Task WaitForBackgroundTimersReadyAsync(TimeSpan? timeout = null)
    {
        var expectedCount = (_options.StartBridge ? 1 : 0) + (_options.AutoStartTriggerEngine ? 1 : 0);
        if (expectedCount > 0)
            await Time.WaitForActiveTimersAsync(expectedCount, timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        BaselineActiveTimerCount = expectedCount;
    }

    public async Task DriveClockUntilCompleteAsync(
        Task runTask,
        TimeSpan? maxExpectedActionDelay = null,
        int maxAdvances = 2_000)
    {
        ArgumentNullException.ThrowIfNull(runTask);
        var cap = maxExpectedActionDelay ?? TimeSpan.FromSeconds(2);
        var waitOnlyStartTs = 0L;
        var advances = 0;

        while (advances < maxAdvances && !runTask.IsCompleted)
        {
            var nextDelay = Time.GetNextTimerDelay();
            if (nextDelay is null)
            {
                waitOnlyStartTs = 0;
                var timerWait = Time.WaitForActiveTimersAsync(1, TimeSpan.FromSeconds(2));
                var completed = await Task.WhenAny(runTask, timerWait).ConfigureAwait(false);
                if (completed == runTask)
                    break;
                await timerWait.ConfigureAwait(false);
                continue;
            }

            if (nextDelay.Value > cap)
            {
                if (waitOnlyStartTs == 0)
                    waitOnlyStartTs = Stopwatch.GetTimestamp();

                var waitedMs = (Stopwatch.GetTimestamp() - waitOnlyStartTs) * 1000.0 / Stopwatch.Frequency;
                if (waitedMs < 250)
                {
                    await Task.Yield();
                    continue;
                }
            }

            waitOnlyStartTs = 0;
            advances++;
            var mutationsBefore = Time.TimerMutations;
            var fired = Time.AdvanceAndCountFired(nextDelay.Value);
            if (fired > 0)
            {
                var spinWindowMs = BaselineActiveTimerCount > 0 ? 15 : 2_000;
                var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (spinWindowMs / 1000.0));
                while (!runTask.IsCompleted &&
                       Time.TimerMutations == mutationsBefore &&
                       Stopwatch.GetTimestamp() < deadline)
                {
                    await Task.Yield();
                }
            }
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    public async Task<E2EWebSocketClient> ConnectClientAsync(
        string? origin = null,
        bool drainInitialEvents = true,
        CancellationToken ct = default)
    {
        var client = new E2EWebSocketClient();
        await client.ConnectAsync(WebSocketUri, origin, ct).ConfigureAwait(false);
        lock (_clients)
            _clients.Add(client);

        if (drainInitialEvents)
        {
            await client.WaitForEventAsync("run.state", timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await client.WaitForEventAsync("game.status", timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        return client;
    }

    public async Task<(int StatusCode, string HeaderText, string Body)> SendRawHttpAsync(
        string rawRequest,
        bool oneByteDrip = false,
        TimeSpan? timeout = null)
    {
        var bytes = Encoding.ASCII.GetBytes(rawRequest);
        var response = await SendRawBytesAsync(bytes, oneByteDrip, timeout).ConfigureAwait(false);
        var headerEnd = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = headerEnd >= 0 ? response[..headerEnd] : response;
        var body = headerEnd >= 0 ? response[(headerEnd + 4)..] : string.Empty;
        var statusCode = 0;
        var firstLineEnd = headers.IndexOf("\r\n", StringComparison.Ordinal);
        var statusLine = firstLineEnd >= 0 ? headers[..firstLineEnd] : headers;
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            _ = int.TryParse(parts[1], out statusCode);
        return (statusCode, headers, body);
    }

    public async Task<string> SendRawBytesAsync(byte[] payload, bool oneByteDrip = false, TimeSpan? timeout = null)
    {
        if (Bridge is null)
            throw new InvalidOperationException("LocalWebBridge was not started for this harness.");

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", Bridge.BoundPort, cts.Token).ConfigureAwait(false);
        await using var stream = tcp.GetStream();

        if (oneByteDrip)
        {
            for (var i = 0; i < payload.Length; i++)
                await stream.WriteAsync(payload.AsMemory(i, 1), cts.Token).ConfigureAwait(false);
        }
        else
        {
            await stream.WriteAsync(payload, cts.Token).ConfigureAwait(false);
        }

        await stream.FlushAsync(cts.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                ms.Write(buf, 0, read);
                if (ms.Length > 64 * 1024)
                    break;
            }
        }
        catch (OperationCanceledException) when (ms.Length > 0)
        {
            // Keep-alive or partial response already collected.
        }
        catch (IOException) when (ms.Length > 0)
        {
            // Peer reset after delivering response bytes.
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public Task<RunSnapshot> WaitForRunStatusAsync(Func<RunSnapshot, bool> predicate, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var tcs = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(RunSnapshot snap)
        {
            if (predicate(snap))
                tcs.TrySetResult(snap);
        }

        Runner.SnapshotChanged += Handler;
        var current = Runner.LatestSnapshot;
        if (predicate(current))
        {
            Runner.SnapshotChanged -= Handler;
            return Task.FromResult(current);
        }

        return AwaitWithUnsubscribeAsync(tcs.Task, () => Runner.SnapshotChanged -= Handler, timeout ?? TimeSpan.FromSeconds(10));
    }

    public Task<TriggerStatusSnapshot> WaitForTriggerStatusAsync(
        Func<TriggerStatusSnapshot, bool> predicate,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var tcs = new TaskCompletionSource<TriggerStatusSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(TriggerStatusSnapshot snap)
        {
            if (predicate(snap))
                tcs.TrySetResult(snap);
        }

        TriggerEngine.StateChanged += Handler;
        var current = TriggerEngine.GetStatusSnapshot();
        if (predicate(current))
        {
            TriggerEngine.StateChanged -= Handler;
            return Task.FromResult(current);
        }

        return AwaitWithUnsubscribeAsync(tcs.Task, () => TriggerEngine.StateChanged -= Handler, timeout ?? TimeSpan.FromSeconds(10));
    }

    private static async Task<T> AwaitWithUnsubscribeAsync<T>(Task<T> task, Action unsubscribe, TimeSpan timeout)
    {
        try
        {
            return await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        finally
        {
            unsubscribe();
        }
    }

    private void ApplySettingsToRuntime(PluginSettingsSnapshot settings)
    {
        Runner.StuckWatchdogThreshold = settings.StuckWatchdogThreshold;
        Runner.SetMaxLogsPerRunRecord(settings.MaxLogsPerRunRecord);
        Runner.SetLogLevel(settings.LogLevel);
        HistoryStore.ApplySettings(settings.PersistExecutionHistory, settings.MaxExecutionHistoryRecords);
    }

    private (byte[] Bytes, string ContentType)? ResolveWebAsset(string requestPath)
    {
        var normalized = string.IsNullOrEmpty(requestPath) || requestPath == "/"
            ? "index.html"
            : requestPath.TrimStart('/');
        if (!_options.ServeRealWebAssets)
        {
            return normalized == "index.html"
                ? (Encoding.UTF8.GetBytes("<!doctype html><html><body>E2E</body></html>"), "text/html; charset=utf-8")
                : null;
        }

        var fullPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", normalized);
        if (!File.Exists(fullPath))
            return null;

        var contentType = Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };

        return (File.ReadAllBytes(fullPath), contentType);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        E2EWebSocketClient[] clients;
        lock (_clients)
        {
            clients = [.. _clients];
            _clients.Clear();
        }

        foreach (var client in clients)
            await client.DisposeAsync().ConfigureAwait(false);

        DisposeCore();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        E2EWebSocketClient[] clients;
        lock (_clients)
        {
            clients = [.. _clients];
            _clients.Clear();
        }

        foreach (var client in clients)
            client.Dispose();

        DisposeCore();
    }

    private void DisposeCore()
    {
        Bridge?.Dispose();
        EmergencyStop.Dispose();
        TriggerEngine.Dispose();
        Runner.Dispose();
        HistoryStore.Dispose();
        ExtensionHost.Dispose();
        AddonManager.Dispose();
        PackManager.Dispose();
        Dispatcher.Dispose();
        if (_hasSettingsSync)
            Settings.SettingsChanged -= ApplySettingsToRuntime;

        try
        {
            if (Directory.Exists(TempRoot))
                Directory.Delete(TempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
