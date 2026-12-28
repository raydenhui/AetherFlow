using AetherFlow.Core.Extensions;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Plugin.Diagnostics;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace AetherFlow.Plugin.Extensions;

/// <summary>
/// Standalone Dalamud JSON-over-IPC host for Tier 3 third-party plugin addons.
/// Registers the <c>AetherFlow.*</c> CallGate providers (zero binary reference to <c>AetherFlow.dll</c>
/// required by addons), routes <c>{ipcPrefix}.Start</c>/<c>Poll</c>/<c>Cancel</c> off-thread by default
/// (or through <see cref="MainThreadMicroDispatcher"/> with <c>RunContinuationsAsynchronously</c> when a
/// node opts into <c>mainThread: true</c>), runs the 2 s unload watchdog and optional <c>QueryState</c>
/// pull fallback on a background <see cref="PeriodicTimer"/>, and unregisters all CallGates cleanly on dispose.
/// </summary>
public sealed class AddonIpcHost : ITier3AddonTransport, IDisposable
{
    public const string GateApiVersion = "AetherFlow.ApiVersion";
    public const string GateRegisterAddon = "AetherFlow.RegisterAddon";
    public const string GateUnregisterAddon = "AetherFlow.UnregisterAddon";
    public const string GatePushState = "AetherFlow.PushState";
    public const string GateOnHostReady = "AetherFlow.OnHostReady";

    private const int MaintenanceTickMs = 250;
    private static readonly long PluginCacheTtlTicks = Stopwatch.Frequency; // 1 second

    private sealed class AddonCallGateClients
    {
        public required ICallGateSubscriber<string, string, string> Start { get; init; }
        public required ICallGateSubscriber<string, string> Poll { get; init; }
        public required ICallGateSubscriber<string, object> Cancel { get; init; }
        public required ICallGateSubscriber<string> QueryState { get; init; }
    }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly MainThreadMicroDispatcher _dispatcher;
    private readonly AetherFlowLog _log;
    private readonly ConcurrentDictionary<string, AddonCallGateClients> _clientCache = new(StringComparer.Ordinal);
    private readonly object _pluginCacheLock = new();

    private readonly ICallGateProvider<int> _apiVersionGate;
    private readonly ICallGateProvider<string, string> _registerAddonGate;
    private readonly ICallGateProvider<string, bool> _unregisterAddonGate;
    private readonly ICallGateProvider<string, string, bool> _pushStateGate;
    private readonly ICallGateProvider<int, object> _onHostReadyGate;

    private BackgroundPeriodicWorker? _maintenanceWorker;
    private HashSet<string> _loadedPluginNames = new(StringComparer.OrdinalIgnoreCase);
    private long _pluginCacheExpiresAt;
    private int _started;
    private int _disposed;

    public AddonIpcHost(
        IDalamudPluginInterface pluginInterface,
        BuiltInNodeRegistry registry,
        IExternalStateStore stateStore,
        MainThreadMicroDispatcher dispatcher,
        AetherFlowLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        Manager = new Tier3AddonManager(
            registry,
            stateStore,
            this,
            TimeProvider.System,
            onWarning: msg => _log.Warning(msg, "Extensions"));

        _apiVersionGate = _pluginInterface.GetIpcProvider<int>(GateApiVersion);
        _registerAddonGate = _pluginInterface.GetIpcProvider<string, string>(GateRegisterAddon);
        _unregisterAddonGate = _pluginInterface.GetIpcProvider<string, bool>(GateUnregisterAddon);
        _pushStateGate = _pluginInterface.GetIpcProvider<string, string, bool>(GatePushState);
        _onHostReadyGate = _pluginInterface.GetIpcProvider<int, object>(GateOnHostReady);
    }

    public Tier3AddonManager Manager { get; }

    /// <summary>
    /// Registers all <c>AetherFlow.*</c> CallGates, starts the background maintenance watchdog loop,
    /// and optionally broadcasts <c>AetherFlow.OnHostReady(1)</c> so already-loaded addons register immediately.
    /// </summary>
    public void Start(bool broadcastOnHostReady = true)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || Volatile.Read(ref _disposed) != 0)
            return;

        _apiVersionGate.RegisterFunc(static () => Tier3AddonManifest.CurrentApiVersion);
        _registerAddonGate.RegisterFunc(Manager.RegisterAddon);
        _unregisterAddonGate.RegisterFunc(Manager.UnregisterAddon);
        _pushStateGate.RegisterFunc(Manager.PushState);

        var worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(MaintenanceTickMs),
            ct => Manager.TickMaintenanceAsync(ct));
        _maintenanceWorker = worker;

        if (!broadcastOnHostReady)
            return;

        // Broadcast OnHostReady off-thread so slow third-party registration callbacks never block plugin load.
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || worker.Token.IsCancellationRequested)
                return;

            BroadcastHostReady();
        });
    }

    /// <summary>
    /// Broadcasts <c>AetherFlow.OnHostReady</c> after initial startup sequencing completes.
    /// Safe to invoke from a background task; no-op once disposed or if not started.
    /// </summary>
    public void BroadcastHostReady()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _started) == 0)
            return;

        var worker = _maintenanceWorker;
        if (worker is not null && worker.Token.IsCancellationRequested)
            return;

        try
        {
            _onHostReadyGate.SendMessage(Tier3AddonManifest.CurrentApiVersion);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "AetherFlow.OnHostReady broadcast encountered a subscriber error.", "Extensions");
        }
    }

    public void InvalidatePluginCache()
        => Volatile.Write(ref _pluginCacheExpiresAt, 0);

    public bool IsPluginLoaded(string pluginInternalName)
    {
        if (string.IsNullOrWhiteSpace(pluginInternalName))
            return true;

        var now = Stopwatch.GetTimestamp();
        var loaded = Volatile.Read(ref _loadedPluginNames);
        if (now >= Volatile.Read(ref _pluginCacheExpiresAt))
            loaded = RefreshLoadedPlugins(now);

        return loaded.Contains(pluginInternalName.Trim());
    }

    private HashSet<string> RefreshLoadedPlugins(long now)
    {
        lock (_pluginCacheLock)
        {
            if (now < Volatile.Read(ref _pluginCacheExpiresAt))
                return Volatile.Read(ref _loadedPluginNames);

            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in _pluginInterface.InstalledPlugins)
                {
                    if (p.IsLoaded && !string.IsNullOrWhiteSpace(p.InternalName))
                        next.Add(p.InternalName.Trim());
                }
            }
            catch
            {
                // Treat query errors conservatively as empty loaded set.
            }

            Volatile.Write(ref _loadedPluginNames, next);
            Volatile.Write(ref _pluginCacheExpiresAt, now + PluginCacheTtlTicks);
            return next;
        }
    }

    public Task<string> InvokeStartAsync(
        string ipcPrefix,
        string execId,
        string requestJson,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var clients = GetClients(ipcPrefix);
        var gateName = $"{ipcPrefix}.Start";

        if (runOnMainThread)
        {
            return _dispatcher.DispatchAsync(
                () => InvokeWithErrorTranslation(gateName, () => clients.Start.InvokeFunc(execId, requestJson)),
                ct);
        }

        return Task.Run(
            () => InvokeWithErrorTranslation(gateName, () => clients.Start.InvokeFunc(execId, requestJson)),
            ct);
    }

    public Task<string> InvokePollAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var clients = GetClients(ipcPrefix);
        var gateName = $"{ipcPrefix}.Poll";

        if (runOnMainThread)
        {
            return _dispatcher.DispatchAsync(
                () => InvokeWithErrorTranslation(gateName, () => clients.Poll.InvokeFunc(execId)),
                ct);
        }

        return Task.Run(
            () => InvokeWithErrorTranslation(gateName, () => clients.Poll.InvokeFunc(execId)),
            ct);
    }

    public Task InvokeCancelAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var clients = GetClients(ipcPrefix);
        var gateName = $"{ipcPrefix}.Cancel";

        if (runOnMainThread)
        {
            return _dispatcher.DispatchAsync(
                () => InvokeActionWithErrorTranslation(gateName, () => clients.Cancel.InvokeAction(execId)),
                ct);
        }

        return Task.Run(
            () => InvokeActionWithErrorTranslation(gateName, () => clients.Cancel.InvokeAction(execId)),
            ct);
    }

    public Task<string?> InvokeQueryStateAsync(
        string ipcPrefix,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var clients = GetClients(ipcPrefix);
        var gateName = $"{ipcPrefix}.QueryState";

        if (runOnMainThread)
        {
            return _dispatcher.DispatchAsync<string?>(
                () => InvokeWithErrorTranslation(gateName, () => clients.QueryState.InvokeFunc()),
                ct);
        }

        return Task.Run<string?>(
            () => InvokeWithErrorTranslation(gateName, () => clients.QueryState.InvokeFunc()),
            ct);
    }

    private AddonCallGateClients GetClients(string ipcPrefix) => _clientCache.GetOrAdd(ipcPrefix, prefix => new AddonCallGateClients
    {
        Start = _pluginInterface.GetIpcSubscriber<string, string, string>($"{prefix}.Start"),
        Poll = _pluginInterface.GetIpcSubscriber<string, string>($"{prefix}.Poll"),
        Cancel = _pluginInterface.GetIpcSubscriber<string, object>($"{prefix}.Cancel"),
        QueryState = _pluginInterface.GetIpcSubscriber<string>($"{prefix}.QueryState")
    });

    private static T InvokeWithErrorTranslation<T>(string gateName, Func<T> call)
    {
        try
        {
            return call();
        }
        catch (IpcNotReadyError ex)
        {
            throw new IpcInvocationException("IPC_NOT_READY", $"Addon IPC gate '{gateName}' is not ready: {ex.Message}", ex);
        }
        catch (IpcError ex)
        {
            throw new IpcInvocationException("IPC_ERROR", $"Addon IPC gate '{gateName}' failed: {ex.Message}", ex);
        }
    }

    private static void InvokeActionWithErrorTranslation(string gateName, Action call)
    {
        try
        {
            call();
        }
        catch (IpcNotReadyError ex)
        {
            throw new IpcInvocationException("IPC_NOT_READY", $"Addon IPC gate '{gateName}' is not ready: {ex.Message}", ex);
        }
        catch (IpcError ex)
        {
            throw new IpcInvocationException("IPC_ERROR", $"Addon IPC gate '{gateName}' failed: {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _maintenanceWorker?.Dispose(); } catch { }

        try { _apiVersionGate.UnregisterFunc(); } catch { }
        try { _registerAddonGate.UnregisterFunc(); } catch { }
        try { _unregisterAddonGate.UnregisterFunc(); } catch { }
        try { _pushStateGate.UnregisterFunc(); } catch { }
        try { _onHostReadyGate.UnregisterAction(); } catch { }

        try { Manager.Dispose(); } catch { }
    }
}
