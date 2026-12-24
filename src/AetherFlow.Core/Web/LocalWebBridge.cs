using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Core.Web;

/// <summary>
/// Wine/Linux/Windows-safe embedded loopback HTTP + WebSocket bridge using pure .NET 10 BCL
/// TcpListener + WebSocket.CreateFromStream (never System.Net.HttpListener / http.sys).
/// Enforces 127.0.0.1 loopback bind, 256-bit per-session token, and strict Host/Origin validation.
/// </summary>
public sealed class LocalWebBridge : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly WorkflowRunner _runner;
    private readonly WorkflowRepository _repository;
    private readonly INodeRegistry _registry;
    private readonly IGameGateway _game;
    private readonly Func<string, (byte[] Bytes, string ContentType)?> _assetResolver;

    private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();
    private readonly object _stateLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private bool _disposed;

    public LocalWebBridge(
        WorkflowRunner runner,
        WorkflowRepository repository,
        INodeRegistry registry,
        IGameGateway game,
        Func<string, (byte[] Bytes, string ContentType)?> assetResolver)
    {
        _runner = runner;
        _repository = repository;
        _registry = registry;
        _game = game;
        _assetResolver = assetResolver;
        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        _runner.SnapshotChanged += OnSnapshotChanged;
        _runner.LogAdded += OnLogAdded;
    }

    public string SessionToken { get; }
    public int BoundPort { get; private set; }
    public bool IsRunning => _listener is not null && _cts is { IsCancellationRequested: false };
    public string EditorUrl => $"http://127.0.0.1:{BoundPort}/?token={SessionToken}";

    public void Start(int preferredPort = 38412)
    {
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(LocalWebBridge));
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
            _cts = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        foreach (var (_, client) in _clients)
            client.Dispose();
        _clients.Clear();

        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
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

            _ = Task.Run(() => HandleConnectionAsync(tcp, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var request = await ReadHttpRequestHeadAsync(stream, ct).ConfigureAwait(false);
            if (request is null)
            {
                tcp.Dispose();
                return;
            }

            // Strict Host check against DNS rebinding
            if (!request.Headers.TryGetValue("host", out var host) || !IsAllowedHost(host))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", "text/plain", Encoding.UTF8.GetBytes("Invalid Host header."), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (string.Equals(request.Path, "/ws", StringComparison.Ordinal))
            {
                if (!IsAuthorizedWebSocket(request))
                {
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", "text/plain", Encoding.UTF8.GetBytes("Invalid session token or Origin."), ct).ConfigureAwait(false);
                    tcp.Dispose();
                    return;
                }

                await UpgradeAndPumpWebSocketAsync(tcp, stream, request, ct).ConfigureAwait(false);
                return;
            }

            // Static embedded web editor assets
            var assetPath = request.Path is "/" or "" ? "index.html" : request.Path.TrimStart('/');
            if (assetPath.Contains("..", StringComparison.Ordinal))
            {
                await WriteHttpResponseAsync(stream, 400, "Bad Request", "text/plain", Encoding.UTF8.GetBytes("Invalid path."), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            var asset = _assetResolver(assetPath);
            if (asset is null)
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("Not found."), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            await WriteHttpResponseAsync(stream, 200, "OK", asset.Value.ContentType, asset.Value.Bytes, ct).ConfigureAwait(false);
            tcp.Dispose();
        }
        catch
        {
            try { tcp.Dispose(); } catch { }
        }
    }

    private bool IsAllowedHost(string host)
        => string.Equals(host, $"127.0.0.1:{BoundPort}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, $"localhost:{BoundPort}", StringComparison.OrdinalIgnoreCase);

    private bool IsAuthorizedWebSocket(HttpHead request)
    {
        if (!request.Query.TryGetValue("token", out var token) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(SessionToken)))
            return false;

        if (request.Headers.TryGetValue("origin", out var origin) && !string.IsNullOrWhiteSpace(origin))
        {
            if (!string.Equals(origin, $"http://127.0.0.1:{BoundPort}", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(origin, $"http://localhost:{BoundPort}", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return request.Headers.TryGetValue("sec-websocket-key", out var key) && !string.IsNullOrWhiteSpace(key);
    }

    private async Task UpgradeAndPumpWebSocketAsync(TcpClient tcp, NetworkStream stream, HttpHead request, CancellationToken ct)
    {
        var key = request.Headers["sec-websocket-key"].Trim();
        var acceptHash = SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid));
        var accept = Convert.ToBase64String(acceptHash);

        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
        var clientId = Guid.NewGuid();
        var client = new WebSocketClient(tcp, ws);
        _clients[clientId] = client;

        try
        {
            // Push initial live state immediately upon connect
            await client.SendJsonAsync(new ServerPushEvent("run.state", _runner.LatestSnapshot), ct).ConfigureAwait(false);
            await client.SendJsonAsync(new ServerPushEvent("game.status", _game.LatestSnapshot), ct).ConfigureAwait(false);

            var buffer = new byte[16 * 1024];
            var ms = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", ct).ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > 2 * 1024 * 1024)
                        throw new InvalidOperationException("WebSocket message exceeded 2 MiB limit.");
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;

                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var response = await HandleRpcAsync(text, ct).ConfigureAwait(false);
                await client.SendJsonAsync(response, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            client.Dispose();
        }
    }

    private async Task<RpcResponse> HandleRpcAsync(string rawJson, CancellationToken ct)
    {
        RpcRequest? req;
        try
        {
            req = WorkflowJson.Deserialize<RpcRequest>(rawJson);
        }
        catch (Exception ex)
        {
            return new RpcResponse(null, false, Error: $"Malformed JSON: {ex.Message}");
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Method))
            return new RpcResponse(req?.Id, false, Error: "Missing RPC method.");

        try
        {
            object? result = req.Method switch
            {
                "registry.getNodeSchemas" => _registry.GetDefinitions(),
                "workflow.list" => _repository.ListAll().Select(static w => new { w.Id, w.Name, w.Description, NodeCount = w.Nodes.Count }).ToArray(),
                "workflow.get" => GetWorkflow(req.Params),
                "workflow.save" => SaveWorkflow(req.Params),
                "workflow.delete" => DeleteWorkflow(req.Params),
                "run.start" => StartWorkflow(req.Params),
                "run.pause" => PauseWorkflow(),
                "run.resume" => ResumeWorkflow(),
                "run.step" => StepWorkflow(),
                "run.stop" => StopWorkflow(),
                "run.logs" => _runner.RecentLogs,
                "debug.setBreakpoints" => SetBreakpoints(req.Params),
                "capture.targetNpc" => await _game.CaptureTargetNpcAsync(ct).ConfigureAwait(false),
                "capture.openAddons" => await _game.CaptureOpenAddonsAsync(ct).ConfigureAwait(false),
                "game.status" => _game.LatestSnapshot,
                _ => throw new InvalidOperationException($"Unknown RPC method '{req.Method}'.")
            };

            return new RpcResponse(req.Id, true, Result: result);
        }
        catch (Exception ex)
        {
            return new RpcResponse(req.Id, false, Error: ex.Message);
        }
    }

    private WorkflowGraph GetWorkflow(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        return _repository.Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
    }

    private object SaveWorkflow(JsonElement? p)
    {
        if (p is null || !p.Value.TryGetProperty("workflow", out var wfEl))
            throw new InvalidOperationException("Missing 'workflow' payload.");
        var wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options)
                 ?? throw new InvalidOperationException("Invalid workflow payload.");
        _repository.Save(wf);
        return new { saved = true, id = wf.Id };
    }

    private object DeleteWorkflow(JsonElement? p)
    {
        var id = GetRequiredString(p, "id");
        return new { deleted = _repository.Delete(id) };
    }

    private object StartWorkflow(JsonElement? p)
    {
        WorkflowGraph? wf = null;
        if (p is not null && p.Value.TryGetProperty("workflow", out var wfEl))
            wf = wfEl.Deserialize<WorkflowGraph>(WorkflowJson.Options);
        else
            wf = _repository.Get(GetRequiredString(p, "id"));

        if (wf is null) throw new InvalidOperationException("Workflow not found.");

        Dictionary<string, WorkflowValue>? overrides = null;
        if (p is not null && p.Value.TryGetProperty("variables", out var varsEl) && varsEl.ValueKind == JsonValueKind.Object)
        {
            overrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in varsEl.EnumerateObject())
                overrides[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
        }

        _ = _runner.StartAsync(wf, overrides);
        return new { started = true };
    }

    private object PauseWorkflow() { _runner.Pause(); return new { paused = true }; }
    private object ResumeWorkflow() { _runner.Resume(); return new { resumed = true }; }
    private object StepWorkflow() { _runner.StepOver(); return new { stepped = true }; }
    private object StopWorkflow() { _runner.Stop("Stopped from Web Editor"); return new { stopped = true }; }

    private object SetBreakpoints(JsonElement? p)
    {
        var ids = new List<string>();
        if (p is not null && p.Value.TryGetProperty("nodeIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
                if (item.GetString() is { Length: > 0 } s) ids.Add(s);
        }
        _runner.SetBreakpoints(ids);
        return new { breakpoints = _runner.LatestSnapshot.Breakpoints };
    }

    private static string GetRequiredString(JsonElement? p, string name)
    {
        if (p is not null && p.Value.TryGetProperty(name, out var prop) && prop.GetString() is { Length: > 0 } val)
            return val;
        throw new InvalidOperationException($"Missing required parameter '{name}'.");
    }

    private void OnSnapshotChanged(RunSnapshot snapshot) => BroadcastAsync(new ServerPushEvent("run.state", snapshot));

    private void OnLogAdded(RunLogEntry entry) => BroadcastAsync(new ServerPushEvent("run.log", entry));

    public void BroadcastGameStatus(GameStateSnapshot snapshot) => BroadcastAsync(new ServerPushEvent("game.status", snapshot));

    private void BroadcastAsync(ServerPushEvent evt)
    {
        if (_clients.IsEmpty) return;
        foreach (var (_, client) in _clients)
            _ = client.TrySendJsonFireAndForgetAsync(evt);
    }

    private sealed record HttpHead(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers);

    private static async Task<HttpHead?> ReadHttpRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        var total = 0;
        var headerEnd = -1;

        while (total < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return null;
            total += n;

            headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        var headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;

        var rawTarget = parts[1];
        var qIdx = rawTarget.IndexOf('?');
        var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (qIdx >= 0 && qIdx + 1 < rawTarget.Length)
        {
            foreach (var pair in rawTarget[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0)
                    query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        return new HttpHead(parts[0], path, query, headers);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        return -1;
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, int code, string reason, string contentType, byte[] body, CancellationToken ct)
    {
        var head =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class WebSocketClient(TcpClient tcp, WebSocket ws) : IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public async Task SendJsonAsync<T>(T payload, CancellationToken ct)
        {
            if (ws.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(WorkflowJson.Serialize(payload));
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task TrySendJsonFireAndForgetAsync<T>(T payload)
        {
            try { await SendJsonAsync(payload, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }

        public void Dispose()
        {
            try { ws.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
            _sendLock.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runner.SnapshotChanged -= OnSnapshotChanged;
        _runner.LogAdded -= OnLogAdded;
        Stop();
    }
}
