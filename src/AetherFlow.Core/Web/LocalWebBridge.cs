using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Core.Web;

/// <summary>
/// Wine/Linux/Windows-safe embedded loopback HTTP + WebSocket bridge using pure .NET 10 BCL
/// TcpListener + WebSocket.CreateFromStream (never System.Net.HttpListener / http.sys).
/// Enforces 127.0.0.1 loopback bind, 256-bit per-session token, strict Host/Origin/method/header
/// validation, bounded per-client outbound queues, and 2 MiB WebSocket frame limits.
/// </summary>
public sealed class LocalWebBridge : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxWebSocketMessageBytes = 2 * 1024 * 1024;
    public const int ClientOutboundQueueCapacity = 128;
    public const int MaxConcurrentHttpConnections = 32;
    public const int MaxWebSocketClients = 16;
    public const int MaxLanHttpConnections = 16;
    public const int MaxLanWebSocketClients = 4;
    public const WebSocketCloseStatus RevokedCloseStatus = (WebSocketCloseStatus)4001;
    public const int MaxConcurrentRpcsPerClient = 8;
    public const int MaxPendingRpcsPerClient = 32;
    public const int PreflightItemLookupConcurrency = 4;
    public static readonly TimeSpan PreflightItemLookupBudget = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultGameStatusInterval = TimeSpan.FromMilliseconds(500);
    private const int BroadcastQueueCapacity = 512;

    private readonly WorkflowRunner _runner;
    private readonly WorkflowRepository _repository;
    private readonly INodeRegistry _registry;
    private readonly IGameGateway _game;
    private readonly Func<string, (byte[] Bytes, string ContentType)?> _assetResolver;
    private readonly IPluginSettingsStore _settings;
    private readonly ExpressionCatalog _expressionCatalog;
    private readonly IExecutionHistoryStore? _historyStore;
    private readonly ITriggerEngine? _triggerEngine;
    private readonly IExtensionHost? _extensionHost;
    private readonly TimeProvider _time;
    private readonly TimeSpan _gameStatusInterval;
    private readonly EmergencyStopCoordinator _emergencyStop;
    private readonly bool _ownsEmergencyStop;
    private readonly RemotePairingManager _pairing;

    private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();
    private readonly object _stateLock = new();
    private readonly object _watchLock = new();
    private int _activeHttpConnections;
    private int _activeWsClientCount;
    private int _activeLanHttpConnections;
    private int _activeLanWsClientCount;
    private ServerPushEvent? _pendingRunStateBroadcast;
    private ServerPushEvent? _pendingGameStatusBroadcast;
    private IReadOnlyList<uint> _autoDiscoveredItemIds = [];
    private IReadOnlyList<uint> _lastSyncedPinnedItemIds = [];

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private TcpListener? _lanListener;
    private CancellationTokenSource? _lanCts;
    private Task? _lanAcceptLoop;
    private string? _lanBoundAddress;
    private int _lanBoundPort;
    private string? _lanLastError;
    private Channel<ServerPushEvent>? _broadcastChannel;
    private Channel<byte>? _broadcastSignal;
    private Task? _acceptLoop;
    private Task? _broadcastLoop;
    private Task? _gameStatusLoop;
    private bool _disposed;

    public LocalWebBridge(
        WorkflowRunner runner,
        WorkflowRepository repository,
        INodeRegistry registry,
        IGameGateway game,
        Func<string, (byte[] Bytes, string ContentType)?> assetResolver,
        IPluginSettingsStore? settings = null,
        ExpressionCatalog? expressionCatalog = null,
        IExecutionHistoryStore? historyStore = null,
        ITriggerEngine? triggerEngine = null,
        IExtensionHost? extensionHost = null,
        TimeProvider? time = null,
        EmergencyStopCoordinator? emergencyStop = null,
        TimeSpan? gameStatusInterval = null,
        string? remoteDevicesPath = null)
    {
        if (gameStatusInterval is { } interval && interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(gameStatusInterval), "Game status interval must be greater than zero.");

        _runner = runner;
        _repository = repository;
        _registry = registry;
        _game = game;
        _assetResolver = assetResolver;
        _settings = settings ?? new InMemoryPluginSettingsStore();
        _expressionCatalog = expressionCatalog ?? ExpressionCatalog.Default;
        _historyStore = historyStore;
        _triggerEngine = triggerEngine;
        _extensionHost = extensionHost;
        _time = time ?? TimeProvider.System;
        _gameStatusInterval = gameStatusInterval ?? DefaultGameStatusInterval;
        _ownsEmergencyStop = emergencyStop is null;
        _emergencyStop = emergencyStop ?? new EmergencyStopCoordinator(_runner, _settings, _triggerEngine);
        _pairing = new RemotePairingManager(remoteDevicesPath, _settings.GetSettings().LanRemotePersistPairedDevices, _time);
        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        _runner.SnapshotChanged += OnSnapshotChanged;
        _runner.LogAdded += OnLogAdded;
        _registry.CatalogChanged += OnCatalogChanged;
        _repository.Changed += OnRepositoryChanged;
        _settings.SettingsChanged += OnSettingsChanged;
        _expressionCatalog.CatalogChanged += OnExpressionCatalogChanged;
        if (_historyStore is not null)
            _historyStore.HistoryChanged += OnHistoryChanged;
        if (_triggerEngine is not null)
        {
            _triggerEngine.StateChanged += OnTriggerStateChanged;
            _triggerEngine.TriggerFired += OnTriggerFired;
        }
        if (_extensionHost is not null)
            _extensionHost.ExtensionsChanged += OnExtensionsChanged;

        var initialPinned = _settings.GetSettings().WatchedItemIds;
        if (initialPinned.Count > 0)
            SyncWatchedItemsToGateway(initialPinned);
    }

    public string SessionToken { get; }
    public int BoundPort { get; private set; }
    public bool IsRunning => Volatile.Read(ref _listener) is not null && Volatile.Read(ref _cts) is { IsCancellationRequested: false };
    public string EditorUrl => $"http://127.0.0.1:{BoundPort}/?token={SessionToken}";
    public bool IsLanRemoteRunning => Volatile.Read(ref _lanListener) is not null && Volatile.Read(ref _lanCts) is { IsCancellationRequested: false };
    public string? LanBoundAddress => Volatile.Read(ref _lanBoundAddress);
    public int LanBoundPort => Volatile.Read(ref _lanBoundPort);
    public string? LanRemoteUrl
    {
        get
        {
            var addr = Volatile.Read(ref _lanBoundAddress);
            var port = Volatile.Read(ref _lanBoundPort);
            return IsLanRemoteRunning && !string.IsNullOrEmpty(addr) && port > 0
                ? $"http://{addr}:{port}/remote"
                : null;
        }
    }
    public string RemoteLoopbackUrl => $"http://127.0.0.1:{BoundPort}/remote?token={SessionToken}";
    public string? LanLastError => Volatile.Read(ref _lanLastError);

    private sealed record ListenerContext(WebClientScope Scope, string? BoundAddress, int Port)
    {
        public bool IsLan => Scope == WebClientScope.RemoteRunner;

        public string BuildContentSecurityPolicy()
            => IsLan
                ? $"default-src 'self'; connect-src 'self' ws://{BoundAddress}:{Port}; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'"
                : $"default-src 'self'; connect-src 'self' ws://127.0.0.1:{Port} ws://localhost:{Port}; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";

        public bool IsAllowedHost(string host)
            => IsLan
                ? string.Equals(host, $"{BoundAddress}:{Port}", StringComparison.OrdinalIgnoreCase)
                : string.Equals(host, $"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(host, $"localhost:{Port}", StringComparison.OrdinalIgnoreCase);

        public bool IsAllowedOrigin(string origin)
            => IsLan
                ? string.Equals(origin, $"http://{BoundAddress}:{Port}", StringComparison.OrdinalIgnoreCase)
                : string.Equals(origin, $"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(origin, $"http://localhost:{Port}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReserveSlot(ref int counter, int limit)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (current >= limit)
                return false;
            if (Interlocked.CompareExchange(ref counter, current + 1, current) == current)
                return true;
        }
    }

    public void Start(int preferredPort = 38412)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) return;

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, preferredPort);
                listener.Start();
            }
            catch (SocketException) when (preferredPort != 0)
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
            }

            _listener = listener;
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;
            var broadcastChannel = Channel.CreateBounded<ServerPushEvent>(new BoundedChannelOptions(BroadcastQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            var broadcastSignal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            Volatile.Write(ref _broadcastChannel, broadcastChannel);
            Volatile.Write(ref _broadcastSignal, broadcastSignal);
            Volatile.Write(ref _pendingRunStateBroadcast, null);
            Volatile.Write(ref _pendingGameStatusBroadcast, null);
            var loopbackContext = new ListenerContext(WebClientScope.LocalStudio, null, BoundPort);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, loopbackContext, token));
            _broadcastLoop = Task.Run(() => BroadcastLoopAsync(broadcastSignal.Reader, broadcastChannel.Reader, token));
            _gameStatusLoop = Task.Run(() => GameStatusLoopAsync(token));
        }
    }

    public bool StartLanRemote(IPAddress bindAddress, int preferredPort = PluginSettingsSnapshot.DefaultLanRemotePort)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (!LanNetworkDiscovery.IsAllowedPrivateIpv4(bindAddress))
        {
            var err = $"Bind address '{bindAddress}' is not an allowed private LAN or VPN IPv4 address.";
            Volatile.Write(ref _lanLastError, err);
            throw new ArgumentException(err, nameof(bindAddress));
        }

        return StartLanRemoteCore(bindAddress, preferredPort, allowLoopback: false);
    }

    internal bool StartLanRemoteForTests(IPAddress bindAddress, int preferredPort = 0)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        var isPrivate = LanNetworkDiscovery.IsAllowedPrivateIpv4(bindAddress);
        var isLoopbackIpv4 = bindAddress.AddressFamily == AddressFamily.InterNetwork && IPAddress.IsLoopback(bindAddress);
        if (!isPrivate && !isLoopbackIpv4)
        {
            var err = $"Bind address '{bindAddress}' is not an allowed private or loopback IPv4 address.";
            Volatile.Write(ref _lanLastError, err);
            throw new ArgumentException(err, nameof(bindAddress));
        }

        return StartLanRemoteCore(bindAddress, preferredPort, allowLoopback: true);
    }

    private bool StartLanRemoteCore(IPAddress bindAddress, int preferredPort, bool allowLoopback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preferredPort != 0 &&
            (preferredPort < PluginSettingsSnapshot.MinWebServerPort || preferredPort > PluginSettingsSnapshot.MaxWebServerPort))
        {
            Volatile.Write(ref _lanLastError, $"LAN remote port must be between {PluginSettingsSnapshot.MinWebServerPort} and {PluginSettingsSnapshot.MaxWebServerPort}.");
            return false;
        }

        var canonicalAddress = bindAddress.ToString();
        bool alreadyMatches;
        lock (_stateLock)
        {
            alreadyMatches = IsLanRemoteRunning
                && string.Equals(_lanBoundAddress, canonicalAddress, StringComparison.OrdinalIgnoreCase)
                && (preferredPort == 0 || _lanBoundPort == preferredPort);
        }

        if (alreadyMatches)
            return true;

        // Release any prior LAN listener outside _stateLock before binding the replacement endpoint.
        StopLanRemoteCore(broadcast: false);

        var started = false;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var loopbackCts = _cts;
            if (_listener is null || loopbackCts is null || loopbackCts.IsCancellationRequested)
            {
                Volatile.Write(ref _lanLastError, "Loopback web bridge is not running.");
                return false;
            }

            if (!allowLoopback && !LanNetworkDiscovery.IsAllowedPrivateIpv4(bindAddress))
            {
                Volatile.Write(ref _lanLastError, $"Bind address '{canonicalAddress}' is not an allowed private LAN or VPN IPv4 address.");
                return false;
            }

            TcpListener listener;
            try
            {
                // Always bind to the exact validated IPv4 address; never fall back to a wildcard bind.
                listener = new TcpListener(bindAddress, preferredPort);
                listener.Start();
            }
            catch (SocketException ex)
            {
                Volatile.Write(ref _lanLastError, $"Failed to bind LAN remote listener to {canonicalAddress}:{preferredPort}: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lanLastError, $"Failed to start LAN remote listener: {ex.Message}");
                return false;
            }

            var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var lanCts = CancellationTokenSource.CreateLinkedTokenSource(loopbackCts.Token);
            _lanListener = listener;
            _lanCts = lanCts;
            Volatile.Write(ref _lanBoundAddress, canonicalAddress);
            Volatile.Write(ref _lanBoundPort, boundPort);
            Volatile.Write(ref _lanLastError, null);
            var lanContext = new ListenerContext(WebClientScope.RemoteRunner, canonicalAddress, boundPort);
            _lanAcceptLoop = Task.Run(() => AcceptLoopAsync(listener, lanContext, lanCts.Token));
            started = true;
        }

        if (started)
            BroadcastRemoteDevicesChanged();

        return started;
    }

    public void StopLanRemote() => StopLanRemoteCore(broadcast: true);

    private void StopLanRemoteCore(bool broadcast)
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        lock (_stateLock)
        {
            listener = _lanListener;
            cts = _lanCts;
            acceptLoop = _lanAcceptLoop;
            _lanListener = null;
            _lanCts = null;
            _lanAcceptLoop = null;
            Volatile.Write(ref _lanBoundAddress, null);
            Volatile.Write(ref _lanBoundPort, 0);
        }

        if (listener is null && cts is null && acceptLoop is null)
            return;

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        foreach (var (id, client) in _clients)
        {
            if (client.Scope == WebClientScope.RemoteRunner && _clients.TryRemove(id, out _))
                client.Dispose();
        }

        if (acceptLoop is not null)
        {
            try { acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        cts?.Dispose();

        if (broadcast && !_disposed)
            BroadcastRemoteDevicesChanged();
    }

    public RemoteStatusSnapshot GetLanRemoteStatus()
    {
        var s = _settings.GetSettings();
        return new RemoteStatusSnapshot(
            Enabled: s.LanRemoteEnabled,
            IsRunning: IsLanRemoteRunning,
            BindAddress: LanBoundAddress,
            BoundPort: LanBoundPort,
            RemoteUrl: LanRemoteUrl,
            LastError: LanLastError,
            AllowTriggerArming: s.LanRemoteAllowTriggerArming,
            AllowDebugStep: s.LanRemoteAllowDebugStep,
            PersistPairedDevices: s.LanRemotePersistPairedDevices,
            ActivePairing: _pairing.GetActivePairingInfo(),
            Devices: _pairing.GetDeviceSnapshots());
    }

    public (RemotePairingCodeResponse Info, QrMatrix Matrix) CreateLanPairingCode()
    {
        var addr = LanBoundAddress;
        var port = LanBoundPort;
        if (!IsLanRemoteRunning || string.IsNullOrEmpty(addr) || port <= 0)
            throw new InvalidOperationException("LAN Phone Remote is not running.");

        var result = _pairing.CreatePairingCode($"http://{addr}:{port}");
        BroadcastRemoteDevicesChanged();
        return result;
    }

    public RemoteDeviceSnapshot? RenameLanDevice(string deviceId, string newLabel)
    {
        if (!_pairing.RenameDevice(deviceId, newLabel))
            return null;

        BroadcastRemoteDevicesChanged();
        return _pairing.GetDeviceSnapshots()
            .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
    }

    public bool RevokeLanDevice(string deviceId)
    {
        var removed = _pairing.RevokeDevice(deviceId);
        var notified = StartRevokeClients(
            c => string.Equals(c.DeviceId, deviceId, StringComparison.Ordinal),
            "Device revoked");
        if (removed || notified > 0)
            BroadcastRemoteDevicesChanged();
        return removed;
    }

    public int RevokeAllLanDevices()
    {
        var count = _pairing.RevokeAll();
        var notified = StartRevokeClients(static _ => true, "All devices revoked");
        if (count > 0 || notified > 0)
            BroadcastRemoteDevicesChanged();
        return count;
    }

    private int StartRevokeClients(Func<WebSocketClient, bool> predicate, string reason)
    {
        var notified = 0;
        foreach (var (_, client) in _clients)
        {
            if (client.Scope != WebClientScope.RemoteRunner || !predicate(client))
                continue;

            var revokedEvt = new ServerPushEvent("remote.revoked", new
            {
                deviceId = client.DeviceId,
                reason
            });
            notified++;
            _ = Task.Run(() => client.RevokeAsync(revokedEvt, RevokedCloseStatus, reason), CancellationToken.None);
        }

        return notified;
    }

    private RemoteSessionInfo GetRemoteSessionInfo(WebClientScope scope, string? deviceId)
    {
        var settings = _settings.GetSettings();
        string? label = null;
        if (!string.IsNullOrEmpty(deviceId))
        {
            label = _pairing.GetDeviceSnapshots()
                .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal))
                ?.Label;
        }

        return new RemoteSessionInfo(
            Scope: scope == WebClientScope.RemoteRunner ? "runner" : "studio",
            DeviceId: deviceId,
            Label: label,
            Language: settings.Language,
            Theme: settings.Theme,
            AllowTriggerArming: settings.LanRemoteAllowTriggerArming,
            AllowDebugStep: settings.LanRemoteAllowDebugStep,
            BoundPort: scope == WebClientScope.RemoteRunner ? LanBoundPort : BoundPort);
    }

    public void Stop()
    {
        StopLanRemoteCore(broadcast: false);

        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        Task? broadcastLoop;
        Task? gameStatusLoop;
        Channel<ServerPushEvent>? broadcastChannel;
        Channel<byte>? broadcastSignal;
        lock (_stateLock)
        {
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            broadcastLoop = _broadcastLoop;
            gameStatusLoop = _gameStatusLoop;
            broadcastChannel = Interlocked.Exchange(ref _broadcastChannel, null);
            broadcastSignal = Interlocked.Exchange(ref _broadcastSignal, null);
            Volatile.Write(ref _pendingRunStateBroadcast, null);
            Volatile.Write(ref _pendingGameStatusBroadcast, null);
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            _broadcastLoop = null;
            _gameStatusLoop = null;
        }

        broadcastChannel?.Writer.TryComplete();
        broadcastSignal?.Writer.TryComplete();
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        foreach (var (id, client) in _clients)
        {
            if (_clients.TryRemove(id, out _))
                client.Dispose();
        }

        var loops = new List<Task>(3);
        if (acceptLoop is not null) loops.Add(acceptLoop);
        if (broadcastLoop is not null) loops.Add(broadcastLoop);
        if (gameStatusLoop is not null) loops.Add(gameStatusLoop);
        if (loops.Count > 0)
        {
            try { Task.WhenAll(loops).Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, ListenerContext context, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            var reserved = context.IsLan
                ? TryReserveSlot(ref _activeLanHttpConnections, MaxLanHttpConnections)
                : TryReserveSlot(ref _activeHttpConnections, MaxConcurrentHttpConnections);
            if (!reserved)
            {
                _ = Task.Run(() => RejectSaturatedConnectionAsync(tcp, context, "Too many concurrent HTTP connections.", ct), CancellationToken.None);
                continue;
            }

            // Do not pass ct to Task.Run so every accepted TcpClient always runs cleanup/Dispose.
            _ = Task.Run(() => HandleConnectionAsync(tcp, context, ct), CancellationToken.None);
        }
    }

    private static async Task RejectSaturatedConnectionAsync(TcpClient tcp, ListenerContext context, string message, CancellationToken ct)
    {
        try
        {
            if (!ct.IsCancellationRequested)
            {
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                tcp.NoDelay = true;
                var stream = tcp.GetStream();
                await WriteHttpResponseAsync(
                    stream,
                    503,
                    "Service Unavailable",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes(message),
                    context,
                    writeCts.Token).ConfigureAwait(false);
                await GracefulCloseAfterResponseAsync(tcp, stream, writeCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort 503 rejection when overloaded.
        }
        finally
        {
            try { tcp.Dispose(); } catch { }
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, ListenerContext context, CancellationToken ct)
    {
        var holdsHttpSlot = true;
        var holdsWsSlot = false;
        var handedOffToWebSocket = false;
        try
        {
            if (ct.IsCancellationRequested)
                return;

            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var headResult = await ReadHttpRequestHeadAsync(stream, ct).ConfigureAwait(false);

            switch (headResult.Status)
            {
                case HttpHeadStatus.Closed:
                case HttpHeadStatus.TimedOut:
                    return;

                case HttpHeadStatus.HeaderTooLarge:
                    await WriteHttpResponseAsync(
                        stream,
                        431,
                        "Request Header Fields Too Large",
                        "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("Request header exceeds 16 KiB limit."),
                        context,
                        ct).ConfigureAwait(false);
                    await GracefulCloseAfterResponseAsync(tcp, stream, ct).ConfigureAwait(false);
                    return;

                case HttpHeadStatus.BadRequest:
                    await WriteHttpResponseAsync(
                        stream,
                        400,
                        "Bad Request",
                        "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes(headResult.Error ?? "Malformed HTTP request."),
                        context,
                        ct).ConfigureAwait(false);
                    await GracefulCloseAfterResponseAsync(tcp, stream, ct).ConfigureAwait(false);
                    return;
            }

            var request = headResult.Head!;

            // Strict Host check against DNS rebinding
            if (!request.Headers.TryGetValue("host", out var host) || !context.IsAllowedHost(host))
            {
                await WriteHttpResponseAsync(
                    stream,
                    403,
                    "Forbidden",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Invalid Host header."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            // Only GET is supported for static assets and WebSocket upgrades
            if (!string.Equals(request.Method, "GET", StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(
                    stream,
                    405,
                    "Method Not Allowed",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Only GET is allowed."),
                    context,
                    ct,
                    extraHeaders: "Allow: GET\r\n").ConfigureAwait(false);
                return;
            }

            if (request.Headers.ContainsKey("transfer-encoding"))
            {
                await WriteHttpResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("GET requests must not include Transfer-Encoding."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            if (request.Headers.TryGetValue("content-length", out var contentLength) &&
                !string.Equals(contentLength.Trim(), "0", StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("GET requests must not include a non-zero Content-Length."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            if (!TryParseRequestTarget(request.RawTarget, out var path, out var query, out var targetError))
            {
                await WriteHttpResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes(targetError ?? "Malformed request target."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/ws", StringComparison.Ordinal))
            {
                PairedDeviceSession? pairedSession = null;
                ServerPushEvent? initialPairedEvent = null;

                if (context.IsLan)
                {
                    // Check Origin, cross-listener token rejection, upgrade headers, and WS capacity
                    // before redeeming a single-use pairing code so malformed requests cannot burn it.
                    if (!IsAllowedWebSocketOrigin(context, request.Headers))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            401,
                            "Unauthorized",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Invalid Origin header."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (query.ContainsKey("token"))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            401,
                            "Unauthorized",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Studio session token is not accepted on the LAN listener."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (!HasValidWebSocketUpgradeHeaders(request.Headers, out var lanUpgradeError))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes(lanUpgradeError),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (!request.Headers.TryGetValue("sec-websocket-version", out var lanWsVersion) ||
                        !string.Equals(lanWsVersion.Trim(), "13", StringComparison.Ordinal))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            426,
                            "Upgrade Required",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Unsupported WebSocket version; version 13 is required."),
                            context,
                            ct,
                            extraHeaders: "Sec-WebSocket-Version: 13\r\n").ConfigureAwait(false);
                        return;
                    }

                    if (!TryReserveSlot(ref _activeLanWsClientCount, MaxLanWebSocketClients))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            503,
                            "Service Unavailable",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Too many active LAN WebSocket clients."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    holdsWsSlot = true;

                    var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                    var hasPair = query.TryGetValue("pair", out var pairCode);
                    var hasDeviceToken = query.TryGetValue("deviceToken", out var deviceToken);
                    if (hasPair && hasDeviceToken)
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            401,
                            "Unauthorized",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Provide either pair or deviceToken, not both."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (hasPair)
                    {
                        query.TryGetValue("label", out var label);
                        if (!_pairing.TryRedeemPairingCode(pairCode ?? string.Empty, remoteIp, label, out pairedSession, out var rateLimited, out var pairError))
                        {
                            var status = rateLimited ? 429 : 401;
                            var reason = rateLimited ? "Too Many Requests" : "Unauthorized";
                            var extra = rateLimited ? "Retry-After: 60\r\n" : null;
                            await WriteHttpResponseAsync(
                                stream,
                                status,
                                reason,
                                "text/plain; charset=utf-8",
                                Encoding.UTF8.GetBytes(pairError ?? "Invalid pairing code."),
                                context,
                                ct,
                                extraHeaders: extra).ConfigureAwait(false);
                            return;
                        }

                        initialPairedEvent = new ServerPushEvent("remote.paired", new
                        {
                            deviceId = pairedSession!.DeviceId,
                            deviceToken = pairedSession.Token,
                            label = pairedSession.Label,
                            scope = "runner",
                            persistent = pairedSession.Persistent
                        });
                    }
                    else if (hasDeviceToken)
                    {
                        if (!_pairing.TryAuthenticateDeviceToken(deviceToken ?? string.Empty, remoteIp, out pairedSession, out var rateLimited))
                        {
                            var status = rateLimited ? 429 : 401;
                            var reason = rateLimited ? "Too Many Requests" : "Unauthorized";
                            var extra = rateLimited ? "Retry-After: 60\r\n" : null;
                            await WriteHttpResponseAsync(
                                stream,
                                status,
                                reason,
                                "text/plain; charset=utf-8",
                                Encoding.UTF8.GetBytes(rateLimited ? "Too many failed attempts." : "Invalid or revoked device token."),
                                context,
                                ct,
                                extraHeaders: extra).ConfigureAwait(false);
                            return;
                        }
                    }
                    else
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            401,
                            "Unauthorized",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Missing pairing code or device token."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    if (!IsAuthorizedLoopbackWebSocket(context, query, request.Headers))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            401,
                            "Unauthorized",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Invalid session token or Origin."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (!HasValidWebSocketUpgradeHeaders(request.Headers, out var upgradeError))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes(upgradeError),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    if (!request.Headers.TryGetValue("sec-websocket-version", out var wsVersion) ||
                        !string.Equals(wsVersion.Trim(), "13", StringComparison.Ordinal))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            426,
                            "Upgrade Required",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Unsupported WebSocket version; version 13 is required."),
                            context,
                            ct,
                            extraHeaders: "Sec-WebSocket-Version: 13\r\n").ConfigureAwait(false);
                        return;
                    }

                    if (!TryReserveSlot(ref _activeWsClientCount, MaxWebSocketClients))
                    {
                        await WriteHttpResponseAsync(
                            stream,
                            503,
                            "Service Unavailable",
                            "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("Too many active WebSocket clients."),
                            context,
                            ct).ConfigureAwait(false);
                        return;
                    }

                    holdsWsSlot = true;
                }

                // Release HTTP handshake slot once promoted so active WebSockets count only against their WS limit.
                holdsHttpSlot = false;
                if (context.IsLan)
                    Interlocked.Decrement(ref _activeLanHttpConnections);
                else
                    Interlocked.Decrement(ref _activeHttpConnections);
                holdsWsSlot = false;
                handedOffToWebSocket = true;
                await UpgradeAndPumpWebSocketAsync(
                    tcp,
                    stream,
                    request.Headers,
                    request.TrailingBytes,
                    context,
                    pairedSession,
                    initialPairedEvent,
                    ct).ConfigureAwait(false);
                return;
            }

            // Static embedded web editor / remote assets
            string assetPath;
            if (context.IsLan)
            {
                assetPath = path is "/" or "" or "/remote" or "/remote/" ? "remote.html" : path.TrimStart('/');
            }
            else
            {
                assetPath = path switch
                {
                    "/" or "" => "index.html",
                    "/remote" or "/remote/" => "remote.html",
                    _ => path.TrimStart('/')
                };
            }

            if (assetPath.Contains("..", StringComparison.Ordinal) ||
                assetPath.Contains('\\', StringComparison.Ordinal) ||
                assetPath.Contains('\0', StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(
                    stream,
                    400,
                    "Bad Request",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Invalid path."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            if (!RemoteAccessPolicy.IsStaticAssetAllowed(context.Scope, assetPath))
            {
                await WriteHttpResponseAsync(
                    stream,
                    404,
                    "Not Found",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Not found."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            var asset = _assetResolver(assetPath);
            if (asset is null)
            {
                await WriteHttpResponseAsync(
                    stream,
                    404,
                    "Not Found",
                    "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("Not found."),
                    context,
                    ct).ConfigureAwait(false);
                return;
            }

            await WriteHttpResponseAsync(stream, 200, "OK", asset.Value.ContentType, asset.Value.Bytes, context, ct).ConfigureAwait(false);
        }
        catch
        {
            // Isolate per-connection network or protocol faults so the accept loop never dies.
        }
        finally
        {
            if (holdsHttpSlot)
            {
                if (context.IsLan)
                    Interlocked.Decrement(ref _activeLanHttpConnections);
                else
                    Interlocked.Decrement(ref _activeHttpConnections);
            }

            if (holdsWsSlot)
            {
                if (context.IsLan)
                    Interlocked.Decrement(ref _activeLanWsClientCount);
                else
                    Interlocked.Decrement(ref _activeWsClientCount);
            }

            if (!handedOffToWebSocket)
            {
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private static bool IsAllowedWebSocketOrigin(ListenerContext context, Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("origin", out var origin) && !string.IsNullOrWhiteSpace(origin))
            return context.IsAllowedOrigin(origin);

        return true;
    }

    private bool IsAuthorizedLoopbackWebSocket(
        ListenerContext context,
        Dictionary<string, string> query,
        Dictionary<string, string> headers)
    {
        if (query.ContainsKey("deviceToken") || query.ContainsKey("pair"))
            return false;

        if (!query.TryGetValue("token", out var token) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(SessionToken)))
        {
            return false;
        }

        return IsAllowedWebSocketOrigin(context, headers);
    }

    private static bool HasValidWebSocketUpgradeHeaders(Dictionary<string, string> headers, out string error)
    {
        if (!headers.TryGetValue("upgrade", out var upgrade) ||
            !HeaderContainsToken(upgrade, "websocket"))
        {
            error = "Missing or invalid 'Upgrade: websocket' header.";
            return false;
        }

        if (!headers.TryGetValue("connection", out var connection) ||
            !HeaderContainsToken(connection, "upgrade"))
        {
            error = "Missing or invalid 'Connection: Upgrade' header.";
            return false;
        }

        if (!headers.TryGetValue("sec-websocket-key", out var key) ||
            string.IsNullOrWhiteSpace(key))
        {
            error = "Missing 'Sec-WebSocket-Key' header.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool HeaderContainsToken(string headerValue, string expectedToken)
    {
        foreach (var part in headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part.Trim(), expectedToken, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsHighPriorityControlMethod(string method)
        => method is "run.stop" or "run.pause" or "run.resume" or "run.step" or "run.stepInto" or "run.stepOver" or "run.stepOut";

    private async Task UpgradeAndPumpWebSocketAsync(
        TcpClient tcp,
        NetworkStream stream,
        Dictionary<string, string> headers,
        byte[]? trailingBytes,
        ListenerContext context,
        PairedDeviceSession? session,
        ServerPushEvent? initialPairedEvent,
        CancellationToken ct)
    {
        WebSocketClient? client = null;
        var clientId = Guid.NewGuid();
        var clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clientToken = clientCts.Token;
        var rpcGate = new SemaphoreSlim(MaxConcurrentRpcsPerClient, MaxConcurrentRpcsPerClient);
        var inFlightRpcs = new ConcurrentDictionary<long, Task>();
        long rpcTaskSeq = 0;
        var pendingNonPriority = 0;
        var deviceMarkedConnected = false;

        try
        {
            var key = headers["sec-websocket-key"].Trim();
#pragma warning disable CA5350 // RFC 6455 §1.3 mandates SHA-1 for Sec-WebSocket-Accept.
            var acceptHash = SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid));
#pragma warning restore CA5350
            var accept = Convert.ToBase64String(acceptHash);

            var handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            Stream wsStream = trailingBytes is { Length: > 0 }
                ? new PrefixedStream(stream, trailingBytes)
                : stream;
            var ws = WebSocket.CreateFromStream(wsStream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
            client = new WebSocketClient(tcp, ws, context.Scope, session?.DeviceId, ct);
            _clients[clientId] = client;

            if (context.IsLan && session is not null)
            {
                if (!_pairing.MarkConnected(session.DeviceId, true))
                {
                    client.TryEnqueueJson(new ServerPushEvent("remote.revoked", new
                    {
                        deviceId = session.DeviceId,
                        reason = "Device revoked"
                    }));
                    await client.CloseOutputAsync(RevokedCloseStatus, "Device revoked", drainAfterClose: false, ct).ConfigureAwait(false);
                    return;
                }

                deviceMarkedConnected = true;
                if (initialPairedEvent is not null && RemoteAccessPolicy.IsEventAllowed(context.Scope, initialPairedEvent.Event))
                    client.TryEnqueueJson(initialPairedEvent);
                BroadcastRemoteDevicesChanged();
            }

            // Push initial live state immediately upon connect
            if (RemoteAccessPolicy.IsEventAllowed(context.Scope, "run.state"))
                client.TryEnqueueJson(new ServerPushEvent("run.state", _runner.LatestSnapshot));
            if (RemoteAccessPolicy.IsEventAllowed(context.Scope, "game.status"))
                client.TryEnqueueJson(new ServerPushEvent("game.status", _game.LatestSnapshot));

            var buffer = new byte[16 * 1024];
            using var ms = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                var oversized = false;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", drainAfterClose: false, ct).ConfigureAwait(false);
                        return;
                    }

                    if (ms.Length + result.Count > MaxWebSocketMessageBytes)
                    {
                        oversized = true;
                        break;
                    }

                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (oversized)
                {
                    await client.CloseOutputAsync(
                        WebSocketCloseStatus.MessageTooBig,
                        "WebSocket message exceeded 2 MiB limit.",
                        drainAfterClose: true,
                        ct).ConfigureAwait(false);
                    return;
                }

                if (result.MessageType != WebSocketMessageType.Text) continue;

                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                if (!TryParseRpcRequest(text, out var req, out var parseError))
                {
                    client.TryEnqueueJson(parseError!);
                    continue;
                }

                var isPriority = IsHighPriorityControlMethod(req!.Method);
                if (!isPriority && !TryReserveSlot(ref pendingNonPriority, MaxPendingRpcsPerClient))
                {
                    client.TryEnqueueJson(new RpcResponse(req.Id, false, Error: "Too many concurrent RPC requests in flight."));
                    continue;
                }

                var taskKey = Interlocked.Increment(ref rpcTaskSeq);
                var wsClient = client;
                var scope = context.Scope;
                var deviceId = session?.DeviceId;
                var dispatchTask = Task.Run(async () =>
                {
                    var acquired = false;
                    try
                    {
                        if (!isPriority)
                        {
                            await rpcGate.WaitAsync(clientToken).ConfigureAwait(false);
                            acquired = true;
                        }

                        var response = await HandleParsedRpcAsync(req, scope, deviceId, clientToken).ConfigureAwait(false);
                        if (!clientToken.IsCancellationRequested)
                            wsClient.TryEnqueueJson(response);
                    }
                    catch (OperationCanceledException)
                    {
                        // Client disconnected or bridge shut down.
                    }
                    catch (Exception ex)
                    {
                        if (!clientToken.IsCancellationRequested)
                            wsClient.TryEnqueueJson(new RpcResponse(req.Id, false, Error: ex.Message));
                    }
                    finally
                    {
                        if (acquired)
                            rpcGate.Release();
                        if (!isPriority)
                            Interlocked.Decrement(ref pendingNonPriority);
                        inFlightRpcs.TryRemove(taskKey, out _);
                    }
                }, CancellationToken.None);
                inFlightRpcs[taskKey] = dispatchTask;
                if (dispatchTask.IsCompleted)
                    inFlightRpcs.TryRemove(taskKey, out _);
            }
        }
        finally
        {
            try { clientCts.Cancel(); } catch { }

            var allDone = true;
            var remaining = inFlightRpcs.Values.ToArray();
            if (remaining.Length > 0)
            {
                try
                {
                    await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    allDone = remaining.All(static t => t.IsCompleted);
                }
            }

            if (allDone)
            {
                try { rpcGate.Dispose(); } catch { }
                try { clientCts.Dispose(); } catch { }
            }

            _clients.TryRemove(clientId, out _);
            if (context.IsLan)
                Interlocked.Decrement(ref _activeLanWsClientCount);
            else
                Interlocked.Decrement(ref _activeWsClientCount);

            if (deviceMarkedConnected && session is not null)
            {
                var stillConnected = _clients.Values.Any(c =>
                    c.Scope == WebClientScope.RemoteRunner &&
                    string.Equals(c.DeviceId, session.DeviceId, StringComparison.Ordinal));
                if (!stillConnected)
                    _pairing.MarkConnected(session.DeviceId, false);
                if (!ct.IsCancellationRequested && !_disposed)
                    BroadcastRemoteDevicesChanged();
            }

            if (client is not null)
            {
                client.SignalReaderExited();
                client.Dispose();
            }
            else
            {
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private static bool TryParseRpcRequest(string rawJson, out RpcRequest? req, out RpcResponse? errorResponse)
    {
        try
        {
            req = WorkflowJson.Deserialize<RpcRequest>(rawJson);
        }
        catch (Exception ex)
        {
            req = null;
            errorResponse = new RpcResponse(null, false, Error: $"Malformed JSON: {ex.Message}");
            return false;
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Method))
        {
            errorResponse = new RpcResponse(req?.Id, false, Error: "Missing RPC method.");
            return false;
        }

        errorResponse = null;
        return true;
    }

    private async Task<RpcResponse> HandleParsedRpcAsync(
        RpcRequest req,
        WebClientScope scope,
        string? deviceId,
        CancellationToken ct)
    {
        try
        {
            if (scope == WebClientScope.RemoteRunner)
            {
                var settings = _settings.GetSettings();
                bool? armedVal = string.Equals(req.Method, "triggers.setArmed", StringComparison.Ordinal)
                    ? GetOptionalBool(req.Params, "armed")
                    : null;
                if (!RemoteAccessPolicy.IsMethodAllowed(
                        scope,
                        req.Method,
                        settings.LanRemoteAllowTriggerArming,
                        settings.LanRemoteAllowDebugStep,
                        armedVal))
                {
                    return new RpcResponse(req.Id, false, Error: "Forbidden for Remote Runner scope.");
                }
            }

            object? result = req.Method switch
            {
                "registry.getNodeSchemas" => _registry.GetDefinitions(),
                "expression.getCatalog" => _expressionCatalog.GetSymbols(),
                "workflow.list" => ListWorkflows(),
                "workflow.get" => GetWorkflow(req.Params),
                "workflow.save" => SaveWorkflow(req.Params),
                "workflow.rename" => RenameWorkflow(req.Params),
                "workflow.duplicate" => DuplicateWorkflow(req.Params),
                "workflow.delete" => DeleteWorkflow(req.Params),
                "workflow.import" => ImportWorkflow(req.Params),
                "workflow.export" => ExportWorkflow(req.Params),
                "workflow.exportShareCode" => ExportWorkflowShareCode(req.Params),
                "workflow.preflightImport" => await PreflightImportWorkflowAsync(req.Params, ct).ConfigureAwait(false),
                "template.list" => WorkflowTemplates.GetSummaries(),
                "template.instantiate" => InstantiateTemplate(req.Params),
                "workflow.validate" => ValidateWorkflow(req.Params),
                "workflow.getContract" => GetWorkflowContract(req.Params),
                "workflow.references" => GetWorkflowReferences(req.Params),
                "workflow.extractSubWorkflow" => ExtractSubWorkflow(req.Params),
                "workflow.listBackups" => ListWorkflowBackups(req.Params),
                "workflow.restoreBackup" => RestoreWorkflowBackup(req.Params),
                "run.start" => StartWorkflow(req.Params, scope),
                "run.pause" => PauseWorkflow(),
                "run.resume" => ResumeWorkflow(),
                "run.step" => StepWorkflow(),
                "run.stepInto" => StepIntoWorkflow(),
                "run.stepOut" => StepOutWorkflow(),
                "run.stop" => StopWorkflow(scope),
                "run.logs" => _runner.RecentLogs,
                "run.history" => _historyStore?.GetSummaries() ?? _runner.RecentRuns,
                "run.testNode" => await TestSingleNodeAsync(req.Params, ct).ConfigureAwait(false),
                "history.list" => ListHistory(req.Params),
                "history.get" => await GetHistoryDetailAsync(req.Params, ct).ConfigureAwait(false),
                "history.delete" => await DeleteHistoryAsync(req.Params, ct).ConfigureAwait(false),
                "history.clear" => await ClearHistoryAsync(req.Params, ct).ConfigureAwait(false),
                "history.export" => await ExportHistoryAsync(req.Params, ct).ConfigureAwait(false),
                "logs.clear" => ClearLogs(),
                "debug.setBreakpoints" => SetBreakpoints(req.Params),
                "capture.targetNpc" => await _game.CaptureTargetNpcAsync(ct).ConfigureAwait(false),
                "capture.openAddons" => await _game.CaptureOpenAddonsAsync(ct).ConfigureAwait(false),
                "capture.openMenu" => await _game.CaptureOpenMenuAsync(ct).ConfigureAwait(false),
                "capture.openLeves" => await _game.CaptureOpenLevesAsync(ct).ConfigureAwait(false),
                "capture.inventoryItems" => await _game.CaptureInventoryItemsAsync(ct).ConfigureAwait(false),
                "game.status" => _game.LatestSnapshot,
                "game.searchItems" => await SearchItemsAsync(req.Params, ct).ConfigureAwait(false),
                "game.setWatchedItems" => SetWatchedItems(req.Params),
                "game.watchWorkflow" => WatchWorkflowRpc(req.Params),
                "expression.eval" => await EvalExpressionAsync(req.Params, ct).ConfigureAwait(false),
                "settings.get" => _settings.GetSettings(),
                "settings.update" => UpdateSettings(req.Params),
                "settings.reset" => _settings.ResetSettings(),
                "triggers.status" => GetTriggersStatus(),
                "triggers.setArmed" => SetTriggersArmed(req.Params),
                "triggers.setWorkflowEnabled" => SetWorkflowTriggersEnabled(req.Params),
                "extensions.list" => ListExtensions(),
                "extensions.reloadPacks" => await ReloadExtensionPacksAsync(ct).ConfigureAwait(false),
                "extensions.listSamplePacks" => ListSamplePacks(),
                "extensions.installSamplePack" => await InstallSamplePackAsync(req.Params, ct).ConfigureAwait(false),
                "extensions.importPack" => await ImportPackAsync(req.Params, ct).ConfigureAwait(false),
                "i18n.getBundle" => GetI18nBundle(req.Params),
                "remote.sessionInfo" => GetRemoteSessionInfo(scope, deviceId),
                "remote.status" => GetLanRemoteStatus(),
                "remote.listInterfaces" => LanNetworkDiscovery.DiscoverPrivateInterfaces(),
                "remote.createPairingCode" => CreateLanPairingCode().Info,
                "remote.renameDevice" => RenameLanDevice(GetRequiredString(req.Params, "deviceId"), GetRequiredString(req.Params, "label")),
                "remote.revokeDevice" => new { revoked = RevokeLanDevice(GetRequiredString(req.Params, "deviceId")) },
                "remote.revokeAll" => new { revokedCount = RevokeAllLanDevices() },
                _ => throw new InvalidOperationException($"Unknown RPC method '{req.Method}'.")
            };

            return new RpcResponse(req.Id, true, Result: result);
        }
        catch (Exception ex)
        {
            return new RpcResponse(req.Id, false, Error: ex.Message);
        }
    }

    private WorkflowListItem[] ListWorkflows()
    {
        var all = _repository.ListAll();
        var items = new WorkflowListItem[all.Count];
        for (var i = 0; i < all.Count; i++)
        {
            var wf = all[i];
            var health = WorkflowGraphEditor.EvaluateHealth(wf, _registry, _repository);
            var exposedCount = wf.Variables.Values.Count(static v => v.Exposed);
            items[i] = new WorkflowListItem(
                Id: wf.Id,
                Name: wf.Name,
                Description: wf.Description,
                NodeCount: wf.Nodes.Count,
                EdgeCount: wf.Edges.Count,
                ExposedVarCount: exposedCount,
                RequiredPacks: wf.RequiredPacks,
                UpdatedAtUtc: wf.UpdatedAtUtc,
                HealthStatus: health.Status.ToString().ToLowerInvariant(),
                CanSave: health.CanSave,
                CanRun: health.CanRun,
                ErrorCount: health.ErrorCount,
                WarningCount: health.WarningCount,
                FirstIssueMessage: health.FirstIssueMessage,
                FirstIssueSeverity: health.FirstIssueSeverity);
        }
        return items;
    }

    private WorkflowGraph GetWorkflow(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        return _repository.Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
    }

    private object SaveWorkflow(JsonElement? p)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("workflow", out var wfEl))
            throw new InvalidOperationException("Missing 'workflow' payload.");
        var wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options)
                 ?? throw new InvalidOperationException("Invalid workflow payload.");
        _repository.Save(wf);
        return new { saved = true, id = wf.Id };
    }

    private object RenameWorkflow(JsonElement? p)
    {
        var oldId = GetRequiredString(p, "oldId");
        var newId = GetRequiredString(p, "newId");
        var newName = GetOptionalString(p, "newName");
        var updateReferences = GetOptionalBool(p, "updateReferences") ?? false;
        var res = _repository.RenameWithReferences(oldId, newId, newName, updateReferences);
        return new
        {
            renamed = true,
            oldId,
            id = res.Workflow.Id,
            name = res.Workflow.Name,
            workflow = res.Workflow,
            updatedCallers = res.UpdatedCallerIds
        };
    }

    private object DuplicateWorkflow(JsonElement? p)
    {
        var sourceId = GetRequiredString(p, "id");
        var newId = GetOptionalString(p, "newId");
        var newName = GetOptionalString(p, "newName");
        var copy = _repository.Duplicate(sourceId, newId, newName);
        return new { duplicated = true, id = copy.Id, name = copy.Name, workflow = copy };
    }

    private object DeleteWorkflow(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var force = GetOptionalBool(p, "force") ?? false;
        var res = _repository.DeleteGuarded(id, force);
        return new { deleted = res.Deleted, id, blockedBy = res.BlockedBy };
    }

    private WorkflowContractInfo GetWorkflowContract(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var wf = _repository.Get(id)
            ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
        return WorkflowContractInfo.FromGraph(wf);
    }

    private WorkflowDependencyReport GetWorkflowReferences(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        if (!WorkflowGraph.IsValidId(id))
            throw new ArgumentException($"Invalid workflow id '{id}'.");
        var all = _repository.ListAll();
        var index = WorkflowDependencyIndex.Build(all);
        return index.GetReport(id);
    }

    private object ExtractSubWorkflow(JsonElement? p)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj)
            throw new ArgumentException("Missing workflow.extractSubWorkflow parameters.");

        WorkflowGraph? wf = null;
        if (obj.TryGetProperty("workflow", out var wfEl) && wfEl.ValueKind == JsonValueKind.Object)
            wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options);
        else
            wf = _repository.Get(GetRequiredString(p, "id"));

        if (wf is null)
            throw new InvalidOperationException("Parent workflow not found.");

        var nodeIds = new List<string>();
        if (obj.TryGetProperty("nodeIds", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in idsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    nodeIds.Add(item.GetString()!.Trim());
            }
        }

        var preview = GetOptionalBool(p, "preview") ?? false;
        var existingIds = _repository.ListAll()
            .Select(static w => w.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var requestedName = GetOptionalString(p, "newName")?.Trim();
        var requestedId = GetOptionalString(p, "newId")?.Trim();

        if (preview)
        {
            var effectiveName = string.IsNullOrEmpty(requestedName) ? $"{wf.Name} (Sub)" : requestedName;
            var suggestedId = !string.IsNullOrEmpty(requestedId)
                ? requestedId
                : WorkflowGraphEditor.SlugifyId($"{wf.Id}-sub", existingIds);

            var previewRes = WorkflowGraphEditor.ExtractToSubWorkflow(
                wf,
                nodeIds,
                suggestedId,
                effectiveName,
                _registry,
                existingIds,
                _repository);

            return new
            {
                ok = previewRes.Success,
                error = previewRes.Error,
                suggestedId,
                childWorkflow = previewRes.ChildWorkflow,
                parentWorkflow = previewRes.ParentWorkflow,
                createdCallNodeId = previewRes.CreatedCallNodeId,
                inferredInputs = previewRes.InferredInputs ?? [],
                inferredOutputs = previewRes.InferredOutputs ?? [],
                inferredInOuts = previewRes.InferredInOuts ?? []
            };
        }

        var newId = GetRequiredString(p, "newId");
        var newName = GetRequiredString(p, "newName");

        var result = WorkflowGraphEditor.ExtractToSubWorkflow(
            wf,
            nodeIds,
            newId,
            newName,
            _registry,
            existingIds,
            _repository);

        if (!result.Success || result.ChildWorkflow is null || result.ParentWorkflow is null)
            throw new InvalidOperationException(result.Error ?? "Failed to extract selection into a sub-workflow.");

        // Undo & Save Contract: atomically create ONLY the new child workflow on disk.
        // The parent workflow is returned in memory so the editor applies it as 1 undoable step.
        var savedChild = _repository.CreateNew(result.ChildWorkflow);

        return new
        {
            childWorkflow = savedChild,
            parentWorkflow = result.ParentWorkflow,
            createdCallNodeId = result.CreatedCallNodeId,
            inferredInputs = result.InferredInputs ?? [],
            inferredOutputs = result.InferredOutputs ?? [],
            inferredInOuts = result.InferredInOuts ?? []
        };
    }

    private object ImportWorkflow(JsonElement? p)
    {
        var input = GetOptionalString(p, "input") ?? GetRequiredString(p, "json");
        var overwrite = GetOptionalBool(p, "overwrite") ?? false;

        if (input.TrimStart().StartsWith(WorkflowShareCodec.BundlePrefix, StringComparison.Ordinal))
        {
            List<WorkflowRepository.BundleWorkflowResolution>? resolutions = null;
            if (p is { ValueKind: JsonValueKind.Object } obj &&
                obj.TryGetProperty("resolutions", out var resEl) &&
                resEl.ValueKind == JsonValueKind.Array)
            {
                resolutions = [];
                foreach (var item in resEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    var origId = item.TryGetProperty("originalId", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() ?? "" : "";
                    var tgtId = item.TryGetProperty("targetId", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : origId;
                    var itemOverwrite = item.TryGetProperty("overwrite", out var ov) && ov.ValueKind is JsonValueKind.True or JsonValueKind.False && ov.GetBoolean();
                    var itemSkip = item.TryGetProperty("skip", out var sk) && sk.ValueKind is JsonValueKind.True or JsonValueKind.False && sk.GetBoolean();
                    if (!string.IsNullOrWhiteSpace(origId))
                        resolutions.Add(new WorkflowRepository.BundleWorkflowResolution(origId, tgtId, itemOverwrite, itemSkip));
                }
            }

            var bundleResult = _repository.ImportBundle(input, resolutions, defaultOverwrite: overwrite);
            return new
            {
                imported = true,
                isBundle = true,
                id = bundleResult.RootWorkflow.Id,
                name = bundleResult.RootWorkflow.Name,
                workflow = bundleResult.RootWorkflow,
                importedIds = bundleResult.ImportedWorkflows.Select(static w => w.Id).ToArray(),
                skippedIds = bundleResult.SkippedIds,
                workflows = bundleResult.ImportedWorkflows
            };
        }

        var targetId = GetOptionalString(p, "targetId");
        var imported = _repository.ImportInput(input, targetId, overwrite);
        return new { imported = true, id = imported.Id, name = imported.Name, workflow = imported };
    }

    private object ExportWorkflow(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var sanitize = GetOptionalBool(p, "sanitize") ?? false;
        var json = _repository.ExportJson(id, sanitize);
        return new { id, json };
    }

    private object ExportWorkflowShareCode(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var sanitize = GetOptionalBool(p, "sanitize") ?? false;
        var includeSubWorkflows = GetOptionalBool(p, "includeSubWorkflows") ?? false;
        if (includeSubWorkflows)
        {
            var root = _repository.Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
            var closure = WorkflowShareCodec.CollectStaticClosure(root, _repository);
            var code = WorkflowShareCodec.EncodeBundle(root, _repository, sanitize);
            return new { id, code, byteLength = Encoding.UTF8.GetByteCount(code), isBundle = true, workflowCount = closure.Count };
        }

        var singleCode = _repository.ExportShareCode(id, sanitize);
        return new { id, code = singleCode, byteLength = Encoding.UTF8.GetByteCount(singleCode) };
    }

    private async Task<object> PreflightImportWorkflowAsync(JsonElement? p, CancellationToken ct)
    {
        var input = GetOptionalString(p, "input") ?? GetOptionalString(p, "json") ?? string.Empty;
        if (!WorkflowShareCodec.TryDecodeAnyInput(input, out var decoded, out var bundle, out var format, out var error) ||
            (decoded is null && bundle is null))
        {
            return new { ok = false, error = error ?? "Failed to decode import input." };
        }

        var existingIds = _repository.ListAll()
            .Select(static w => w.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Best-effort off-thread item name lookup for referenced items (never blocks or fails preflight).
        Dictionary<uint, string>? itemNames = null;
        var itemIdSet = new HashSet<uint>();
        if (bundle is not null)
        {
            foreach (var wf in bundle.Workflows)
            {
                foreach (var itemId in WorkflowItemExtractor.ExtractItemIds(wf, _registry))
                    itemIdSet.Add(itemId);
            }
        }
        else if (decoded is not null)
        {
            foreach (var itemId in WorkflowItemExtractor.ExtractItemIds(decoded, _registry))
                itemIdSet.Add(itemId);
        }

        var itemIds = itemIdSet.OrderBy(static id => id).ToList();
        if (itemIds.Count > 0)
        {
            var resolvedNames = new ConcurrentDictionary<uint, string>();
            var cap = Math.Min(itemIds.Count, 16);
            var lookupIds = itemIds.Take(cap).ToArray();
            using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupCts.CancelAfter(PreflightItemLookupBudget);
            try
            {
                await Parallel.ForEachAsync(
                    lookupIds,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = PreflightItemLookupConcurrency,
                        CancellationToken = lookupCts.Token
                    },
                    async (id, lookupCt) =>
                    {
                        try
                        {
                            var matches = await _game.SearchItemsAsync(
                                id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                5,
                                lookupCt).ConfigureAwait(false);
                            var exact = matches.FirstOrDefault(m => m.ItemId == id);
                            if (exact is not null && !string.IsNullOrWhiteSpace(exact.Name))
                                resolvedNames[id] = exact.Name;
                        }
                        catch (OperationCanceledException) when (lookupCt.IsCancellationRequested)
                        {
                            // Propagate to outer timeout/cancellation handler.
                            throw;
                        }
                        catch
                        {
                            // Best-effort name resolution only.
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Budget expired; return whichever names resolved in time.
            }

            if (!resolvedNames.IsEmpty)
                itemNames = new Dictionary<uint, string>(resolvedNames);
        }

        var loadedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_extensionHost is not null)
        {
            foreach (var ext in _extensionHost.ListExtensions())
            {
                if (!string.Equals(ext.Status, "Active", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var ns in ext.StateNamespaces)
                {
                    if (!string.IsNullOrWhiteSpace(ns))
                        loadedNamespaces.Add(ns);
                }
            }
        }
        var snapshotExtValues = _game.LatestSnapshot.ExtensionValues;
        if (snapshotExtValues is not null)
        {
            foreach (var ns in snapshotExtValues.Keys)
            {
                if (!string.IsNullOrWhiteSpace(ns))
                    loadedNamespaces.Add(ns);
            }
        }

        var preflight = bundle is not null
            ? WorkflowShareCodec.AnalyzeBundlePreflight(
                bundle,
                _registry,
                _repository,
                existingIds,
                itemNames,
                loadedNamespaces)
            : WorkflowShareCodec.AnalyzePreflight(
                decoded!,
                format,
                _registry,
                _repository,
                existingIds,
                itemNames,
                loadedNamespaces);

        return new { ok = true, preflight };
    }

    private object InstantiateTemplate(JsonElement? p)
    {
        var templateId = GetRequiredString(p, "templateId");
        var id = GetOptionalString(p, "id");
        var name = GetOptionalString(p, "name");
        var created = _repository.InstantiateTemplate(templateId, id, name);
        WatchWorkflow(created);
        return new { id = created.Id, name = created.Name, workflow = created };
    }

    private object ListWorkflowBackups(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var backups = _repository.ListBackups(id);
        return new { id, backups };
    }

    private object RestoreWorkflowBackup(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        var backupId = GetRequiredString(p, "backupId");
        var restored = _repository.RestoreBackup(id, backupId);
        return new { restored = true, id = restored.Id, backupId, workflow = restored };
    }

    private WorkflowValidationResponse ValidateWorkflow(JsonElement? p)
    {
        WorkflowGraph? wf = null;
        if (p is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("workflow", out var wfEl))
            wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options);
        else
            wf = _repository.Get(GetRequiredString(p, "id"));

        if (wf is null)
            throw new InvalidOperationException("Workflow not found.");

        var saveIssues = WorkflowValidator.ValidateForSave(wf, _registry, _repository);
        var runIssues = WorkflowValidator.ValidateForRun(wf, _registry, _repository);
        var canSave = !saveIssues.Any(static i => i.Severity == ValidationSeverity.Error);
        var canRun = !runIssues.Any(static i => i.Severity == ValidationSeverity.Error);

        return new WorkflowValidationResponse(saveIssues, runIssues, canSave, canRun);
    }

    private object StartWorkflow(JsonElement? p, WebClientScope scope = WebClientScope.LocalStudio)
    {
        var hasInlineWorkflow = p is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("workflow", out _);
        WorkflowGraph? wf = null;
        if (scope == WebClientScope.RemoteRunner)
        {
            if (hasInlineWorkflow)
                throw new InvalidOperationException("Remote Runner cannot execute inline workflows.");

            if (p is { ValueKind: JsonValueKind.Object } seedCheck && seedCheck.TryGetProperty("seededNodeOutputs", out _))
                throw new InvalidOperationException("Remote Runner cannot supply seededNodeOutputs.");

            wf = _repository.Get(GetRequiredString(p, "id"));
        }
        else if (hasInlineWorkflow)
        {
            wf = p!.Value.GetProperty("workflow").Deserialize<WorkflowGraph>(WorkflowJson.Options);
        }
        else
        {
            wf = _repository.Get(GetRequiredString(p, "id"));
        }

        if (wf is null) throw new InvalidOperationException("Workflow not found.");

        Dictionary<string, WorkflowValue>? overrides = null;
        if (p is { ValueKind: JsonValueKind.Object } varsParent &&
            varsParent.TryGetProperty("variables", out var varsEl) &&
            varsEl.ValueKind == JsonValueKind.Object)
        {
            overrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in varsEl.EnumerateObject())
            {
                if (scope == WebClientScope.RemoteRunner &&
                    (!wf.Variables.TryGetValue(prop.Name, out var varDef) || !varDef.Exposed))
                {
                    throw new InvalidOperationException($"Variable '{prop.Name}' is not exposed for remote execution.");
                }

                overrides[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
            }
        }

        var startPaused = GetOptionalBool(p, "startPaused") ?? false;
        var dryRun = GetOptionalBool(p, "dryRun") ?? false;
        var startFromNodeId = GetOptionalString(p, "startFromNodeId") ?? GetOptionalString(p, "startNodeId");

        if (scope == WebClientScope.RemoteRunner)
        {
            var allowDebug = _settings.GetSettings().LanRemoteAllowDebugStep;
            if (!allowDebug && startPaused)
                throw new InvalidOperationException("Remote debug stepping is disabled.");
            if (!allowDebug && !string.IsNullOrWhiteSpace(startFromNodeId))
                throw new InvalidOperationException("Remote startFromNodeId is disabled.");
        }

        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? seededOutputs = null;
        if (scope != WebClientScope.RemoteRunner &&
            p is { ValueKind: JsonValueKind.Object } seedParent &&
            seedParent.TryGetProperty("seededNodeOutputs", out var seedEl) &&
            seedEl.ValueKind == JsonValueKind.Object)
        {
            seededOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
            foreach (var nodeProp in seedEl.EnumerateObject())
            {
                if (nodeProp.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var map = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
                foreach (var field in nodeProp.Value.EnumerateObject())
                    map[field.Name] = WorkflowValue.FromJsonElement(field.Value);
                seededOutputs[nodeProp.Name] = map;
            }
        }

        WatchWorkflow(wf);
        _ = _runner.StartAsync(
            wf,
            new RunStartOptions(
                StartPaused: startPaused,
                StartFromNodeId: startFromNodeId,
                DryRun: dryRun,
                SeededNodeOutputs: seededOutputs),
            overrides);
        return new { started = true, startPaused, dryRun, startFromNodeId };
    }

    private object PauseWorkflow() { _runner.Pause(); return new { paused = true }; }
    private object ResumeWorkflow() { _runner.Resume(); return new { resumed = true }; }
    private object StepWorkflow() { _runner.StepOver(); return new { stepped = true, mode = "over" }; }
    private object StepIntoWorkflow() { _runner.StepInto(); return new { stepped = true, mode = "into" }; }
    private object StepOutWorkflow() { _runner.StepOut(); return new { stepped = true, mode = "out" }; }
    private object StopWorkflow(WebClientScope scope = WebClientScope.LocalStudio)
    {
        var reason = scope == WebClientScope.RemoteRunner ? "Stopped from LAN Remote" : "Stopped from Web Editor";
        var result = _emergencyStop.Trigger(reason);
        return new { stopped = true, disarmedTriggers = result.DisarmedTriggers };
    }
    private object ClearLogs() { _runner.ClearLogs(); return new { cleared = true }; }

    private async Task<NodePinSnapshot> TestSingleNodeAsync(JsonElement? p, CancellationToken ct)
    {
        var nodeId = GetRequiredString(p, "nodeId");
        WorkflowGraph? wf = null;
        if (p is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("workflow", out var wfEl))
            wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options);
        else
            wf = _repository.Get(GetRequiredString(p, "id"));

        if (wf is null)
            throw new InvalidOperationException("Workflow not found.");

        Dictionary<string, WorkflowValue>? overrides = null;
        if (p is { ValueKind: JsonValueKind.Object } varsParent &&
            varsParent.TryGetProperty("variables", out var varsEl) &&
            varsEl.ValueKind == JsonValueKind.Object)
        {
            overrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in varsEl.EnumerateObject())
                overrides[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
        }

        return await _runner.TestSingleNodeAsync(wf, nodeId, overrides, ct).ConfigureAwait(false);
    }

    private async Task<ExpressionEvalResult> EvalExpressionAsync(JsonElement? p, CancellationToken ct)
    {
        var expression = GetOptionalString(p, "expression") ?? string.Empty;
        var isTemplate = GetOptionalBool(p, "isTemplate") ?? false;

        WorkflowGraph? wf = null;
        if (p is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("workflow", out var wfEl) && wfEl.ValueKind == JsonValueKind.Object)
            {
                wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options);
            }
            else if (obj.TryGetProperty("workflowId", out var wfIdEl) && wfIdEl.ValueKind == JsonValueKind.String)
            {
                var wfId = wfIdEl.GetString();
                if (!string.IsNullOrWhiteSpace(wfId))
                    wf = _repository.Get(wfId);
            }
        }

        Dictionary<string, WorkflowValue>? overrides = null;
        if (p is { ValueKind: JsonValueKind.Object } ovParent &&
            ovParent.TryGetProperty("variableOverrides", out var ovEl) &&
            ovEl.ValueKind == JsonValueKind.Object)
        {
            overrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in ovEl.EnumerateObject())
                overrides[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
        }

        return await _runner.EvaluateExpressionAsync(expression, isTemplate, wf, overrides, ct).ConfigureAwait(false);
    }

    private PluginSettingsSnapshot UpdateSettings(JsonElement? p)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj)
            throw new InvalidOperationException("Missing settings payload.");

        var patchEl = obj.TryGetProperty("settings", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : obj;

        var update = patchEl.Deserialize<PluginSettingsUpdate>(WorkflowJson.Options)
            ?? throw new InvalidOperationException("Invalid settings payload.");

        return _settings.UpdateSettings(update);
    }

    private Localization.LocalizationBundle GetI18nBundle(JsonElement? p)
    {
        var requested = GetOptionalString(p, "lang");
        if (string.IsNullOrWhiteSpace(requested))
            requested = _settings.GetSettings().Language;

        var clientLang = _game.LatestSnapshot.ClientLanguage;
        return Localization.LocalizationCatalog.Default.GetBundle(requested, clientLang);
    }

    /// <summary>
    /// Updates the auto-discovered watched inventory IDs from the given workflow (or clears them when null)
    /// and merges them with the current persisted pinned item IDs on the gateway.
    /// </summary>
    public IReadOnlyList<uint> WatchWorkflow(WorkflowGraph? workflow)
    {
        var autoIds = WorkflowItemExtractor.ExtractItemIds(workflow, _registry);
        lock (_watchLock)
        {
            _autoDiscoveredItemIds = autoIds;
            var pinnedIds = _settings.GetSettings().WatchedItemIds;
            _lastSyncedPinnedItemIds = pinnedIds;
            _game.SetWatchedItemIds(pinnedIds, autoIds);
        }

        return autoIds;
    }

    private async Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(JsonElement? p, CancellationToken ct)
    {
        var query = GetOptionalString(p, "query") ?? string.Empty;
        var limit = Math.Clamp(GetOptionalInt(p, "limit") ?? 25, 1, 100);
        return await _game.SearchItemsAsync(query, limit, ct).ConfigureAwait(false);
    }

    private object SetWatchedItems(JsonElement? p)
    {
        if (p is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("pinnedItemIds", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Missing 'pinnedItemIds' array.");
        }

        var rawIds = new List<uint>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var num))
            {
                var norm = WorkflowItemExtractor.NormalizeItemId(num);
                if (norm != 0) rawIds.Add(norm);
            }
            else if (el.ValueKind == JsonValueKind.String &&
                     long.TryParse(el.GetString()?.Trim(), out var parsed))
            {
                var norm = WorkflowItemExtractor.NormalizeItemId(parsed);
                if (norm != 0) rawIds.Add(norm);
            }
        }

        var updated = _settings.UpdateSettings(new PluginSettingsUpdate
        {
            WatchedItemIds = WorkflowItemExtractor.NormalizeItemIds(rawIds, PluginSettingsSnapshot.MaxWatchedItems)
        });
        return new { pinnedItemIds = updated.WatchedItemIds };
    }

    private object WatchWorkflowRpc(JsonElement? p)
    {
        WorkflowGraph? wf = null;
        if (p is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("workflow", out var wfEl))
            {
                if (wfEl.ValueKind != JsonValueKind.Null)
                {
                    wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options)
                         ?? throw new InvalidOperationException("Invalid workflow payload.");
                }
            }
            else if (obj.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                var id = idEl.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    wf = _repository.Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
                }
            }
        }

        var autoIds = WatchWorkflow(wf);
        return new
        {
            autoDiscoveredItemIds = autoIds,
            pinnedItemIds = _settings.GetSettings().WatchedItemIds
        };
    }

    private void SyncWatchedItemsToGateway(IReadOnlyList<uint> pinnedIds)
    {
        lock (_watchLock)
        {
            _lastSyncedPinnedItemIds = pinnedIds;
            _game.SetWatchedItemIds(pinnedIds, _autoDiscoveredItemIds);
        }
    }

    private void SyncWatchedItemsIfPinnedChanged(IReadOnlyList<uint> pinnedIds)
    {
        lock (_watchLock)
        {
            if (_lastSyncedPinnedItemIds.SequenceEqual(pinnedIds))
                return;

            _lastSyncedPinnedItemIds = pinnedIds;
            _game.SetWatchedItemIds(pinnedIds, _autoDiscoveredItemIds);
        }
    }

    private object SetBreakpoints(JsonElement? p)
    {
        var ids = new List<string>();
        if (p is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("nodeIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                        ids.Add(s);
            }
            else if (obj.TryGetProperty("breakpoints", out var bpArr) && bpArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in bpArr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                        ids.Add(s);
            }
        }
        _runner.SetBreakpoints(ids);
        return new { breakpoints = _runner.LatestSnapshot.Breakpoints };
    }

    private static string GetRequiredString(JsonElement? p, string name)
    {
        if (p is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String &&
            prop.GetString() is { Length: > 0 } val)
        {
            return val;
        }
        throw new InvalidOperationException($"Missing required parameter '{name}'.");
    }

    private static string? GetOptionalString(JsonElement? p, string name)
    {
        if (p is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }
        return null;
    }

    private ExecutionHistoryListResult ListHistory(JsonElement? p)
    {
        var query = new ExecutionHistoryQuery(
            WorkflowId: GetOptionalString(p, "workflowId"),
            Status: GetOptionalString(p, "status"),
            Search: GetOptionalString(p, "search"),
            Limit: GetOptionalInt(p, "limit") ?? 50,
            Offset: GetOptionalInt(p, "offset") ?? 0);

        if (_historyStore is not null)
            return _historyStore.QuerySummaries(query);

        // Fallback when running standalone without a persisted store: query in-memory RecentRuns newest-first.
        var all = _runner.RecentRuns.Reverse().ToList();
        var filtered = all.Where(r =>
            (string.IsNullOrWhiteSpace(query.WorkflowId) || string.Equals(r.WorkflowId, query.WorkflowId, StringComparison.Ordinal)) &&
            (string.IsNullOrWhiteSpace(query.Status) || string.Equals(query.Status, "all", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Status.ToString(), query.Status, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(query.Search) ||
             r.RunId.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ||
             r.WorkflowId.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ||
             (r.WorkflowName?.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ?? false))).ToList();
        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 1000);
        var page = offset >= filtered.Count ? (IReadOnlyList<RunSummary>)[] : filtered.Skip(offset).Take(limit).ToArray();
        var snap = _settings.GetSettings();
        return new ExecutionHistoryListResult(page, filtered.Count, snap.MaxExecutionHistoryRecords, false);
    }

    private async Task<RunHistoryDetail> GetHistoryDetailAsync(JsonElement? p, CancellationToken ct)
    {
        var runId = GetRequiredString(p, "runId");
        if (!WorkflowGraph.IsValidId(runId))
            throw new InvalidOperationException($"Invalid runId '{runId}'.");

        if (_historyStore is null)
            throw new InvalidOperationException("Execution history store is not configured.");

        return await _historyStore.GetDetailAsync(runId, ct).ConfigureAwait(false)
               ?? throw new InvalidOperationException($"Execution record '{runId}' not found or expired.");
    }

    private async Task<object> DeleteHistoryAsync(JsonElement? p, CancellationToken ct)
    {
        var runId = GetRequiredString(p, "runId");
        if (!WorkflowGraph.IsValidId(runId))
            throw new InvalidOperationException($"Invalid runId '{runId}'.");

        if (_historyStore is null)
            return new { deleted = false };

        var deleted = await _historyStore.DeleteAsync(runId, ct).ConfigureAwait(false);
        return new { deleted };
    }

    private async Task<object> ClearHistoryAsync(JsonElement? p, CancellationToken ct)
    {
        var workflowId = GetOptionalString(p, "workflowId");
        if (_historyStore is null)
            return new { deletedCount = 0 };

        var deletedCount = await _historyStore.ClearAsync(workflowId, ct).ConfigureAwait(false);
        return new { deletedCount };
    }

    private async Task<object> ExportHistoryAsync(JsonElement? p, CancellationToken ct)
    {
        var runId = GetRequiredString(p, "runId");
        if (!WorkflowGraph.IsValidId(runId))
            throw new InvalidOperationException($"Invalid runId '{runId}'.");

        if (_historyStore is null)
            throw new InvalidOperationException("Execution history store is not configured.");

        var json = await _historyStore.ExportJsonAsync(runId, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"Execution record '{runId}' not found or expired.");
        return new { runId, json };
    }

    private static int? GetOptionalInt(JsonElement? p, string name)
    {
        if (p is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out var val))
        {
            return val;
        }
        return null;
    }

    private static bool? GetOptionalBool(JsonElement? p, string name)
    {
        if (p is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }
        return null;
    }

    private void OnSnapshotChanged(RunSnapshot snapshot) => Broadcast(new ServerPushEvent("run.state", snapshot));

    private void OnLogAdded(RunLogEntry entry) => Broadcast(new ServerPushEvent("run.log", entry));

    private void OnCatalogChanged() => Broadcast(new ServerPushEvent("registry.changed", _registry.GetDefinitions()));

    private void OnExpressionCatalogChanged() => Broadcast(new ServerPushEvent("expression.catalogChanged", _expressionCatalog.GetSymbols()));

    private void OnRepositoryChanged(WorkflowRepositoryChangedEventArgs args)
        => Broadcast(new ServerPushEvent("workflow.changed", new
        {
            kind = args.Kind.ToString().ToLowerInvariant(),
            workflowId = args.WorkflowId,
            previousWorkflowId = args.PreviousWorkflowId
        }));

    private TriggerStatusSnapshot GetTriggersStatus()
        => _triggerEngine?.GetStatusSnapshot()
           ?? new TriggerStatusSnapshot(_settings.GetSettings().TriggersArmed, null, 0, 0, 0, []);

    private TriggerStatusSnapshot SetTriggersArmed(JsonElement? p)
    {
        var armed = GetOptionalBool(p, "armed")
            ?? throw new InvalidOperationException("Missing required boolean parameter 'armed'.");
        var reason = GetOptionalString(p, "reason");

        if (_triggerEngine is not null)
            return _triggerEngine.SetArmed(armed, reason);

        _settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = armed });
        return new TriggerStatusSnapshot(armed, armed ? null : reason, 0, 0, 0, []);
    }

    private object SetWorkflowTriggersEnabled(JsonElement? p)
    {
        var workflowId = GetRequiredString(p, "workflowId");
        var enabled = GetOptionalBool(p, "enabled")
            ?? throw new InvalidOperationException("Missing required boolean parameter 'enabled'.");

        if (_triggerEngine is not null)
        {
            var status = _triggerEngine.SetWorkflowEnabled(workflowId, enabled);
            return new { workflowId, triggersEnabled = enabled, status };
        }

        var wf = _repository.Get(workflowId)
            ?? throw new InvalidOperationException($"Workflow '{workflowId}' not found.");
        _repository.Save(wf with { TriggersEnabled = enabled });
        return new { workflowId, triggersEnabled = enabled, status = GetTriggersStatus() };
    }

    private void OnTriggerStateChanged(TriggerStatusSnapshot status)
        => Broadcast(new ServerPushEvent("triggers.state", status));

    private void OnTriggerFired(TriggerFiredEvent evt)
        => Broadcast(new ServerPushEvent("triggers.fired", evt));

    private void OnHistoryChanged(ExecutionHistoryChangedEventArgs args)
        => Broadcast(new ServerPushEvent("history.changed", new
        {
            kind = args.Kind.ToString().ToLowerInvariant(),
            runId = args.RunId,
            totalCount = args.TotalCount
        }));

    private object ListExtensions() => new
    {
        packsDirectory = _extensionHost?.PacksDirectory ?? string.Empty,
        extensions = _extensionHost?.ListExtensions() ?? []
    };

    private async Task<object> ReloadExtensionPacksAsync(CancellationToken ct)
    {
        if (_extensionHost is null)
            return new { packsDirectory = string.Empty, extensions = Array.Empty<ExtensionSummary>() };

        var updated = await Task.Run(() => _extensionHost.ReloadPacks(), ct).ConfigureAwait(false);
        return new
        {
            packsDirectory = _extensionHost.PacksDirectory,
            extensions = updated,
            samples = _extensionHost.ListSamplePacks()
        };
    }

    private object ListSamplePacks() => new
    {
        samples = _extensionHost?.ListSamplePacks() ?? SamplePackCatalog.GetSamples()
    };

    private async Task<object> InstallSamplePackAsync(JsonElement? p, CancellationToken ct)
    {
        if (_extensionHost is null)
            throw new InvalidOperationException("Extension host is not configured.");

        var packId = GetRequiredString(p, "packId");
        var overwrite = GetOptionalBool(p, "overwrite") ?? false;
        var res = await Task.Run(() => _extensionHost.InstallSamplePack(packId, overwrite), ct).ConfigureAwait(false);
        return new
        {
            installed = res.Installed,
            packId = res.PackId,
            name = res.Name,
            fileName = res.FileName,
            packsDirectory = _extensionHost.PacksDirectory,
            extensions = res.Extensions,
            samples = _extensionHost.ListSamplePacks()
        };
    }

    private async Task<object> ImportPackAsync(JsonElement? p, CancellationToken ct)
    {
        if (_extensionHost is null)
            throw new InvalidOperationException("Extension host is not configured.");

        var rawJson = GetOptionalString(p, "json") ?? GetRequiredString(p, "rawJson");
        var overwrite = GetOptionalBool(p, "overwrite") ?? false;
        var res = await Task.Run(() => _extensionHost.ImportPackJson(rawJson, overwrite), ct).ConfigureAwait(false);
        return new
        {
            installed = res.Installed,
            packId = res.PackId,
            name = res.Name,
            fileName = res.FileName,
            packsDirectory = _extensionHost.PacksDirectory,
            extensions = res.Extensions,
            samples = _extensionHost.ListSamplePacks()
        };
    }

    private void OnExtensionsChanged()
        => Broadcast(new ServerPushEvent("extensions.changed", ListExtensions()));

    private void OnSettingsChanged(PluginSettingsSnapshot snapshot)
    {
        SyncWatchedItemsIfPinnedChanged(snapshot.WatchedItemIds);
        if (_pairing.PersistenceEnabled != snapshot.LanRemotePersistPairedDevices)
        {
            _pairing.SetPersistenceEnabled(snapshot.LanRemotePersistPairedDevices);
            BroadcastRemoteDevicesChanged();
        }
        Broadcast(new ServerPushEvent("settings.changed", snapshot));
    }

    private void BroadcastRemoteDevicesChanged()
    {
        if (_clients.IsEmpty)
            return;

        Broadcast(new ServerPushEvent("remote.devicesChanged", GetLanRemoteStatus()));
    }

    public void BroadcastGameStatus(GameStateSnapshot snapshot) => Broadcast(new ServerPushEvent("game.status", snapshot));

    private void Broadcast(ServerPushEvent evt)
    {
        if (_clients.IsEmpty) return;

        if (string.Equals(evt.Event, "run.state", StringComparison.Ordinal))
        {
            Volatile.Write(ref _pendingRunStateBroadcast, evt);
            Volatile.Read(ref _broadcastSignal)?.Writer.TryWrite(0);
            return;
        }

        if (string.Equals(evt.Event, "game.status", StringComparison.Ordinal))
        {
            Volatile.Write(ref _pendingGameStatusBroadcast, evt);
            Volatile.Read(ref _broadcastSignal)?.Writer.TryWrite(0);
            return;
        }

        if (Volatile.Read(ref _broadcastChannel)?.Writer.TryWrite(evt) == true)
            Volatile.Read(ref _broadcastSignal)?.Writer.TryWrite(0);
    }

    private async Task BroadcastLoopAsync(ChannelReader<byte> signalReader, ChannelReader<ServerPushEvent> reader, CancellationToken ct)
    {
        try
        {
            while (await signalReader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (signalReader.TryRead(out _)) { }

                while (true)
                {
                    if (ct.IsCancellationRequested)
                        return;

                    if (DrainPendingCoalescedBroadcasts(ct))
                        continue;

                    if (!reader.TryRead(out var evt))
                        break;

                    DispatchBroadcastEvent(evt, isRunState: false, isGameStatus: false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Stop()/Dispose().
        }
        catch
        {
            // Never allow unobserved exceptions out of the background broadcast pump.
        }
    }

    private bool DrainPendingCoalescedBroadcasts(CancellationToken ct)
    {
        var dispatched = false;

        var runState = Interlocked.Exchange(ref _pendingRunStateBroadcast, null);
        if (runState is not null && !ct.IsCancellationRequested)
        {
            DispatchBroadcastEvent(runState, isRunState: true, isGameStatus: false);
            dispatched = true;
        }

        var gameStatus = Interlocked.Exchange(ref _pendingGameStatusBroadcast, null);
        if (gameStatus is not null && !ct.IsCancellationRequested)
        {
            DispatchBroadcastEvent(gameStatus, isRunState: false, isGameStatus: true);
            dispatched = true;
        }

        return dispatched;
    }

    private void DispatchBroadcastEvent(ServerPushEvent evt, bool isRunState, bool isGameStatus)
    {
        if (_clients.IsEmpty)
            return;

        var anyEligible = false;
        foreach (var (_, client) in _clients)
        {
            if (RemoteAccessPolicy.IsEventAllowed(client.Scope, evt.Event))
            {
                anyEligible = true;
                break;
            }
        }

        if (!anyEligible)
            return;

        string json;
        try
        {
            json = WorkflowJson.Serialize(evt);
        }
        catch
        {
            return;
        }

        if (isRunState)
        {
            foreach (var (_, client) in _clients)
            {
                if (RemoteAccessPolicy.IsEventAllowed(client.Scope, evt.Event))
                    client.TryEnqueueLatestRunState(json);
            }
        }
        else if (isGameStatus)
        {
            foreach (var (_, client) in _clients)
            {
                if (RemoteAccessPolicy.IsEventAllowed(client.Scope, evt.Event))
                    client.TryEnqueueLatestGameStatus(json);
            }
        }
        else
        {
            foreach (var (_, client) in _clients)
            {
                if (RemoteAccessPolicy.IsEventAllowed(client.Scope, evt.Event))
                    client.TryEnqueueEventRaw(json);
            }
        }
    }

    private async Task GameStatusLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_gameStatusInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_clients.IsEmpty)
                    continue;

                BroadcastGameStatus(_game.LatestSnapshot);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Stop()/Dispose().
        }
        catch
        {
            // Never allow unobserved exceptions out of the 2 Hz game status loop.
        }
    }

    private enum HttpHeadStatus
    {
        Ok,
        Closed,
        TimedOut,
        HeaderTooLarge,
        BadRequest
    }

    private sealed record HttpHead(string Method, string RawTarget, Dictionary<string, string> Headers, byte[]? TrailingBytes = null);

    private readonly record struct HttpHeadReadResult(HttpHeadStatus Status, HttpHead? Head = null, string? Error = null);

    private static async Task<HttpHeadReadResult> ReadHttpRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[MaxHeaderBytes];
        var total = 0;
        var headerEnd = -1;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HeaderReadTimeout);

        while (total < buf.Length)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new HttpHeadReadResult(HttpHeadStatus.TimedOut);
            }

            if (n == 0)
                return new HttpHeadReadResult(HttpHeadStatus.Closed);

            total += n;
            headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0)
            return new HttpHeadReadResult(HttpHeadStatus.HeaderTooLarge);

        // Reject NUL, DEL, and disallowed control characters in HTTP headers (allow HTAB, CR, LF here).
        var headSpan = buf.AsSpan(0, headerEnd);
        for (var idx = 0; idx < headSpan.Length; idx++)
        {
            var b = headSpan[idx];
            if (b == 0x00 || b == 0x7F || (b < 0x20 && b != 0x09 && b != 0x0D && b != 0x0A))
                return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid control character in HTTP header.");
        }

        var headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Empty HTTP request line.");

        if (lines[0].IndexOfAny('\r', '\n') >= 0)
            return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid bare CR/LF in HTTP header.");
        if (lines[0].Contains('\t', StringComparison.Ordinal))
            return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid HTAB in HTTP request line.");

        var parts = lines[0].Split(' ');
        if (parts.Length != 3 ||
            string.IsNullOrWhiteSpace(parts[0]) ||
            string.IsNullOrWhiteSpace(parts[1]) ||
            !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Malformed HTTP request line.");
        }

        if (!IsValidHttpToken(parts[0]))
            return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid HTTP method token.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.IndexOfAny('\r', '\n') >= 0)
                return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid bare CR/LF in HTTP header.");
            if (line.Length == 0)
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0)
                return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Malformed HTTP header line.");

            var name = line[..colon].Trim();
            if (name.Length == 0 || !IsValidHttpToken(name))
                return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Invalid HTTP header name.");

            var value = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out var existing))
            {
                // Duplicate Host headers are invalid per RFC 9112 and enable request smuggling.
                if (string.Equals(name, "host", StringComparison.OrdinalIgnoreCase))
                    return new HttpHeadReadResult(HttpHeadStatus.BadRequest, Error: "Duplicate Host header.");

                headers[name] = $"{existing}, {value}";
            }
            else
            {
                headers[name] = value;
            }
        }

        byte[]? trailing = null;
        var bodyOffset = headerEnd + 4;
        if (total > bodyOffset)
            trailing = buf.AsSpan(bodyOffset, total - bodyOffset).ToArray();

        return new HttpHeadReadResult(HttpHeadStatus.Ok, new HttpHead(parts[0], parts[1], headers, trailing));
    }

    private static bool TryParseRequestTarget(
        string rawTarget,
        out string path,
        out Dictionary<string, string> query,
        out string? error)
    {
        path = string.Empty;
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;

        if (string.IsNullOrEmpty(rawTarget) || rawTarget[0] != '/')
        {
            error = "Request target must start with '/'.";
            return false;
        }

        var qIdx = rawTarget.IndexOf('?');
        var rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

        if (!TryDecodePercentEncoded(rawPath, out var decodedPath))
        {
            error = "Malformed percent-encoding in request path.";
            return false;
        }

        path = decodedPath;

        if (qIdx >= 0 && qIdx + 1 < rawTarget.Length)
        {
            foreach (var pair in rawTarget[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq >= 0)
                {
                    if (!TryDecodePercentEncoded(pair[..eq], out var key) ||
                        !TryDecodePercentEncoded(pair[(eq + 1)..], out var val))
                    {
                        error = "Malformed percent-encoding in query string.";
                        return false;
                    }

                    if (key.Length > 0)
                        query[key] = val;
                }
                else
                {
                    if (!TryDecodePercentEncoded(pair, out var key))
                    {
                        error = "Malformed percent-encoding in query string.";
                        return false;
                    }

                    if (key.Length > 0)
                        query[key] = string.Empty;
                }
            }
        }

        return true;
    }

    private static bool TryDecodePercentEncoded(string raw, out string decoded)
    {
        decoded = string.Empty;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%')
            {
                if (i + 2 >= raw.Length ||
                    !Uri.IsHexDigit(raw[i + 1]) ||
                    !Uri.IsHexDigit(raw[i + 2]))
                {
                    return false;
                }
                i += 2;
            }
            else if (raw[i] < 0x20 || raw[i] == 0x7F)
            {
                return false;
            }
        }

        try
        {
            decoded = Uri.UnescapeDataString(raw);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool IsValidHttpToken(string value)
    {
        foreach (var ch in value)
        {
            if (ch <= 0x20 || ch >= 0x7F)
                return false;
        }
        return value.Length > 0;
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        return -1;
    }

    private static void TryShutdownSend(TcpClient tcp)
    {
        try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
    }

    private static async Task GracefulCloseAfterResponseAsync(TcpClient tcp, NetworkStream stream, CancellationToken ct)
    {
        // Half-close send then briefly drain unread client request bytes (RFC 9112 §9.6) so
        // disposing the socket does not emit a Windows TCP RST before the peer reads the response.
        TryShutdownSend(tcp);
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drainCts.CancelAfter(TimeSpan.FromMilliseconds(150));
        var discard = new byte[1024];
        var drained = 0;
        try
        {
            while (drained < 16 * 1024)
            {
                var n = await stream.ReadAsync(discard, drainCts.Token).ConfigureAwait(false);
                if (n == 0)
                    break;
                drained += n;
            }
        }
        catch
        {
            // Peer closed/reset or lingered past the short drain budget.
        }
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int code,
        string reason,
        string contentType,
        byte[] body,
        ListenerContext context,
        CancellationToken ct,
        string? extraHeaders = null)
    {
        var head =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            $"Content-Security-Policy: {context.BuildContentSecurityPolicy()}\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            (extraHeaders ?? string.Empty) +
            "Connection: close\r\n\r\n";

        var headBytes = Encoding.ASCII.GetBytes(head);
        if (body.Length == 0)
        {
            await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        }
        else
        {
            var combined = new byte[headBytes.Length + body.Length];
            Buffer.BlockCopy(headBytes, 0, combined, 0, headBytes.Length);
            Buffer.BlockCopy(body, 0, combined, headBytes.Length, body.Length);
            await stream.WriteAsync(combined, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class WebSocketClient : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly WebSocket _ws;
        private readonly Channel<string> _rpcReplyOutbound;
        private string? _latestRunStateJson;
        private string? _latestGameStatusJson;
        private readonly Channel<string> _broadcastOutbound;
        private readonly Channel<byte> _signal;
        private readonly CancellationTokenSource _cts;
        private readonly Task _writerTask;
        private readonly object _closeLock = new();
        private readonly TaskCompletionSource _readerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _closeTask;
        private int _disposed;

        public WebSocketClient(
            TcpClient tcp,
            WebSocket ws,
            WebClientScope scope,
            string? deviceId,
            CancellationToken serverCt)
        {
            _tcp = tcp;
            _ws = ws;
            Scope = scope;
            DeviceId = deviceId;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            _rpcReplyOutbound = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _broadcastOutbound = Channel.CreateBounded<string>(new BoundedChannelOptions(ClientOutboundQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _writerTask = Task.Run(WriteLoopAsync, CancellationToken.None);
        }

        public WebClientScope Scope { get; }
        public string? DeviceId { get; }

        public void SignalReaderExited() => _readerExited.TrySetResult();

        public async Task RevokeAsync(ServerPushEvent revokedEvent, WebSocketCloseStatus status, string reason)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            TryEnqueueJson(revokedEvent);
            await CloseOutputAsync(status, reason, drainAfterClose: false, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await _readerExited.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
                // Force-dispose unresponsive clients after the grace window so LAN slots are never leaked.
            }

            Dispose();
        }

        public void TryEnqueueJson<T>(T payload)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // Priority 1: RPC replies and initial connect frames never drop under broadcast bursts.
            if (_rpcReplyOutbound.Writer.TryWrite(WorkflowJson.Serialize(payload)))
                _signal.Writer.TryWrite(0);
        }

        public void TryEnqueueLatestRunState(string json)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // Priority 2: coalesced run.state slot ensures terminal state is never evicted by logs.
            Volatile.Write(ref _latestRunStateJson, json);
            _signal.Writer.TryWrite(0);
        }

        public void TryEnqueueLatestGameStatus(string json)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            Volatile.Write(ref _latestGameStatusJson, json);
            _signal.Writer.TryWrite(0);
        }

        public void TryEnqueueEventRaw(string json)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // Priority 3: bounded event stream drops oldest log/info frames under slow consumers.
            if (_broadcastOutbound.Writer.TryWrite(json))
                _signal.Writer.TryWrite(0);
        }

        /// <summary>
        /// Completes the outbound writer pump before sending an RFC 6455 close frame so
        /// SendAsync and CloseOutputAsync never run concurrently on the WebSocket.
        /// Serializes concurrent callers (e.g. client close racing with device revocation).
        /// </summary>
        public Task CloseOutputAsync(
            WebSocketCloseStatus status,
            string description,
            bool drainAfterClose,
            CancellationToken ct)
        {
            lock (_closeLock)
            {
                _closeTask ??= CloseOutputCoreAsync(status, description, drainAfterClose, ct);
                return _closeTask;
            }
        }

        private async Task CloseOutputCoreAsync(
            WebSocketCloseStatus status,
            string description,
            bool drainAfterClose,
            CancellationToken ct)
        {
            _rpcReplyOutbound.Writer.TryComplete();
            _broadcastOutbound.Writer.TryComplete();
            _signal.Writer.TryComplete();
            try
            {
                await _writerTask.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch
            {
                // Writer exited or timed out; proceed with close attempt.
            }

            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await _ws.CloseOutputAsync(status, description, closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort close handshake.
                }
            }

            if (drainAfterClose && _ws.State == WebSocketState.CloseSent && !ct.IsCancellationRequested)
            {
                // Drain remaining client payload briefly so the client finishes sending and reads
                // our 1009 Close frame without hitting a premature TCP RST.
                try
                {
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drainCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                    var discard = new byte[16 * 1024];
                    long drained = 0;
                    const long maxDrainBytes = 4 * 1024 * 1024;
                    while (_ws.State == WebSocketState.CloseSent && drained < maxDrainBytes)
                    {
                        var r = await _ws.ReceiveAsync(discard, drainCts.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close)
                            break;
                        drained += r.Count;
                    }
                }
                catch
                {
                    // Timeout or client disconnect after reading Close frame is expected.
                }
            }
        }

        private string? TryDequeueNext(ChannelReader<string> rpcReplyReader, ChannelReader<string> broadcastReader)
        {
            if (rpcReplyReader.TryRead(out var replyJson))
                return replyJson;

            var runStateJson = Interlocked.Exchange(ref _latestRunStateJson, null);
            if (runStateJson is not null)
                return runStateJson;

            var gameStatusJson = Interlocked.Exchange(ref _latestGameStatusJson, null);
            if (gameStatusJson is not null)
                return gameStatusJson;

            return broadcastReader.TryRead(out var eventJson) ? eventJson : null;
        }

        private async Task WriteLoopAsync()
        {
            try
            {
                var signalReader = _signal.Reader;
                var rpcReplyReader = _rpcReplyOutbound.Reader;
                var broadcastReader = _broadcastOutbound.Reader;
                var token = _cts.Token;
                while (await signalReader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (signalReader.TryRead(out _)) { }

                    while (true)
                    {
                        var json = TryDequeueNext(rpcReplyReader, broadcastReader);
                        if (json is null)
                            break;

                        if (_ws.State != WebSocketState.Open || token.IsCancellationRequested)
                            return;

                        var bytes = Encoding.UTF8.GetBytes(json);
                        await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token).ConfigureAwait(false);
                    }
                }

                // Drain any remaining queued frames after graceful TryComplete().
                while (_ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                {
                    var json = TryDequeueNext(rpcReplyReader, broadcastReader);
                    if (json is null)
                        break;

                    var bytes = Encoding.UTF8.GetBytes(json);
                    await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Swallow disconnect/cancellation faults so no unobserved task exception escapes.
            }
            finally
            {
                // Dispose _cts only after the loop exits to prevent ObjectDisposedException races.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    try { _cts.Dispose(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _rpcReplyOutbound.Writer.TryComplete();
            _broadcastOutbound.Writer.TryComplete();
            _signal.Writer.TryComplete();
            try { _cts.Cancel(); } catch { }
            try
            {
                if (_ws.State == WebSocketState.Open)
                    _ws.Abort();
            }
            catch { }
            try { _ws.Dispose(); } catch { }
            try { _tcp.Dispose(); } catch { }

            if (_writerTask.IsCompleted)
            {
                try { _cts.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runner.SnapshotChanged -= OnSnapshotChanged;
        _runner.LogAdded -= OnLogAdded;
        _registry.CatalogChanged -= OnCatalogChanged;
        _repository.Changed -= OnRepositoryChanged;
        _settings.SettingsChanged -= OnSettingsChanged;
        _expressionCatalog.CatalogChanged -= OnExpressionCatalogChanged;
        if (_historyStore is not null)
            _historyStore.HistoryChanged -= OnHistoryChanged;
        if (_triggerEngine is not null)
        {
            _triggerEngine.StateChanged -= OnTriggerStateChanged;
            _triggerEngine.TriggerFired -= OnTriggerFired;
        }
        if (_extensionHost is not null)
            _extensionHost.ExtensionsChanged -= OnExtensionsChanged;
        Stop();
        if (_ownsEmergencyStop)
            _emergencyStop.Dispose();
    }

    private sealed class PrefixedStream(Stream inner, byte[] prefix) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var copied = CopyPrefix(buffer.AsSpan(offset, count));
            return copied > 0 ? copied : inner.Read(buffer, offset, count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var copied = CopyPrefix(buffer.AsSpan(offset, count));
            return copied > 0 ? Task.FromResult(copied) : inner.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var copied = CopyPrefix(buffer.Span);
            return copied > 0 ? ValueTask.FromResult(copied) : inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private int CopyPrefix(Span<byte> dest)
        {
            var remaining = prefix.Length - _prefixOffset;
            if (remaining <= 0 || dest.Length == 0)
                return 0;
            var toCopy = Math.Min(remaining, dest.Length);
            prefix.AsSpan(_prefixOffset, toCopy).CopyTo(dest);
            _prefixOffset += toCopy;
            return toCopy;
        }
    }
}
