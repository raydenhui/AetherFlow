using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests.E2E;

/// <summary>
/// Background-pumped WebSocket JSON-RPC client for deterministic E2E tests.
/// Separates `"id"` RPC replies from `"event"` push notifications so push events
/// are never dropped while awaiting RPC responses.
/// </summary>
internal sealed class E2EWebSocketClient : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = WorkflowJson.Options;

    private sealed class EventWaiter(
        string eventName,
        Func<JsonElement, bool>? predicate,
        int fromCursor,
        TaskCompletionSource<JsonElement> tcs)
    {
        public string EventName { get; } = eventName;
        public Func<JsonElement, bool>? Predicate { get; } = predicate;
        public int FromCursor { get; } = fromCursor;
        public TaskCompletionSource<JsonElement> Tcs { get; } = tcs;
    }

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRpcs = new(StringComparer.Ordinal);
    private readonly object _eventLock = new();
    private readonly List<(string Event, JsonElement Payload)> _events = [];
    private readonly List<EventWaiter> _waiters = [];
    private readonly CancellationTokenSource _receiveCts = new();
    private Task? _receiveTask;
    private long _rpcSeq;
    private int _disposed;
    private Exception? _terminalError;

    public WebSocketState State => _ws.State;

    public async Task ConnectAsync(Uri uri, string? origin = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.IsNullOrEmpty(origin))
            _ws.Options.SetRequestHeader("Origin", origin);

        await _ws.ConnectAsync(uri, ct).ConfigureAwait(false);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);
    }

    public int MarkEventCursor()
    {
        lock (_eventLock)
            return _events.Count;
    }

    public IReadOnlyList<(string Event, JsonElement Payload)> GetEventsSince(int cursor)
    {
        lock (_eventLock)
        {
            var start = Math.Clamp(cursor, 0, _events.Count);
            var slice = new (string Event, JsonElement Payload)[_events.Count - start];
            _events.CopyTo(start, slice, 0, slice.Length);
            return slice;
        }
    }

    public async Task<JsonElement> RpcAsync(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        var id = await SendRpcNoWaitAsync(method, parameters).ConfigureAwait(false);
        return await WaitForRpcReplyAsync(id, timeout).ConfigureAwait(false);
    }

    public async Task<string> SendRpcNoWaitAsync(string method, object? parameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var id = Interlocked.Increment(ref _rpcSeq).ToString(CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[id] = tcs;

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { id, method, @params = parameters ?? new { } },
            SerializerOptions);

        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pendingRpcs.TryRemove(id, out _);
            tcs.TrySetException(ex);
            throw;
        }
        finally
        {
            _sendLock.Release();
        }

        return id;
    }

    public async Task<JsonElement> WaitForRpcReplyAsync(string id, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!_pendingRpcs.TryGetValue(id, out var tcs))
            throw new InvalidOperationException($"No pending RPC request found for id '{id}'.");

        try
        {
            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        finally
        {
            _pendingRpcs.TryRemove(id, out _);
        }
    }

    public Task<JsonElement> WaitForEventAsync(
        string eventName,
        Func<JsonElement, bool>? predicate = null,
        int fromCursor = 0,
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        TaskCompletionSource<JsonElement> tcs;
        lock (_eventLock)
        {
            var start = Math.Clamp(fromCursor, 0, _events.Count);
            for (var i = start; i < _events.Count; i++)
            {
                var (evt, payload) = _events[i];
                if (string.Equals(evt, eventName, StringComparison.Ordinal) &&
                    (predicate is null || predicate(payload)))
                {
                    return Task.FromResult(payload);
                }
            }

            if (_terminalError is not null)
                return Task.FromException<JsonElement>(_terminalError);

            tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(new EventWaiter(eventName, predicate, start, tcs));
        }

        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
    }

    public void Abort()
    {
        try
        {
            _ws.Abort();
        }
        catch
        {
            // Ignore abort races during abrupt disconnect simulation.
        }
    }

    public async Task CloseAsync(
        WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure,
        string description = "done")
    {
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _ws.CloseAsync(status, description, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Ignore close failures during test teardown.
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var messageStream = new MemoryStream();
        Exception? failure = null;

        try
        {
            while (!ct.IsCancellationRequested && _ws.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                messageStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    messageStream.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || messageStream.Length == 0)
                    continue;

                using var doc = JsonDocument.Parse(messageStream.ToArray());
                var root = doc.RootElement.Clone();

                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    var id = idEl.GetString();
                    if (id is not null && _pendingRpcs.TryGetValue(id, out var rpcTcs))
                        rpcTcs.TrySetResult(root);
                    continue;
                }

                if (root.TryGetProperty("event", out var evtEl) && evtEl.ValueKind == JsonValueKind.String)
                {
                    var eventName = evtEl.GetString() ?? string.Empty;
                    var payload = root.TryGetProperty("payload", out var payloadEl)
                        ? payloadEl
                        : default;

                    lock (_eventLock)
                    {
                        var index = _events.Count;
                        _events.Add((eventName, payload));
                        for (var i = _waiters.Count - 1; i >= 0; i--)
                        {
                            var waiter = _waiters[i];
                            if (index < waiter.FromCursor)
                                continue;
                            if (!string.Equals(waiter.EventName, eventName, StringComparison.Ordinal))
                                continue;

                            bool matches;
                            try
                            {
                                matches = waiter.Predicate is null || waiter.Predicate(payload);
                            }
                            catch (Exception predEx)
                            {
                                _waiters.RemoveAt(i);
                                waiter.Tcs.TrySetException(predEx);
                                continue;
                            }

                            if (matches)
                            {
                                _waiters.RemoveAt(i);
                                waiter.Tcs.TrySetResult(payload);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
            failure = ex;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            var terminal = failure ?? new WebSocketException("WebSocket closed before response arrived.");
            foreach (var key in _pendingRpcs.Keys)
            {
                if (_pendingRpcs.TryRemove(key, out var rpcTcs))
                    rpcTcs.TrySetException(terminal);
            }

            lock (_eventLock)
            {
                _terminalError = terminal;
                foreach (var waiter in _waiters)
                    waiter.Tcs.TrySetException(terminal);
                _waiters.Clear();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await CloseAsync().ConfigureAwait(false);
        try { await _receiveCts.CancelAsync().ConfigureAwait(false); } catch { }
        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore background pump shutdown errors.
            }
        }

        _ws.Dispose();
        _sendLock.Dispose();
        _receiveCts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _receiveCts.Cancel(); } catch { }
        try { _ws.Abort(); } catch { }
        _ws.Dispose();
        _sendLock.Dispose();
        _receiveCts.Dispose();
    }

    /// <summary>
    /// Encodes a single masked RFC 6455 client text frame for raw TCP pipelining tests.
    /// </summary>
    public static byte[] BuildMaskedClientTextFrame(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        Span<byte> mask = [0x12, 0x34, 0x56, 0x78];
        var headerLen = payload.Length < 126 ? 2 : 4;
        var frame = new byte[headerLen + 4 + payload.Length];
        frame[0] = 0x81; // FIN + Text
        if (payload.Length < 126)
        {
            frame[1] = (byte)(0x80 | payload.Length);
        }
        else
        {
            frame[1] = 0x80 | 126;
            frame[2] = (byte)((payload.Length >> 8) & 0xFF);
            frame[3] = (byte)(payload.Length & 0xFF);
        }

        mask.CopyTo(frame.AsSpan(headerLen, 4));
        var payloadStart = headerLen + 4;
        for (var i = 0; i < payload.Length; i++)
            frame[payloadStart + i] = (byte)(payload[i] ^ mask[i & 3]);

        return frame;
    }

    /// <summary>
    /// Reads one unmasked RFC 6455 server frame directly from a raw TCP stream.
    /// </summary>
    public static async Task<(byte Opcode, byte[] Payload)> ReadServerFrameAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var opcode = (byte)(header[0] & 0x0F);
        var length = header[1] & 0x7F;
        if (length == 126)
        {
            var ext = new byte[2];
            await stream.ReadExactlyAsync(ext, ct).ConfigureAwait(false);
            length = (ext[0] << 8) | ext[1];
        }
        else if (length == 127)
        {
            var ext = new byte[8];
            await stream.ReadExactlyAsync(ext, ct).ConfigureAwait(false);
            var longLen = 0L;
            for (var i = 0; i < 8; i++)
                longLen = (longLen << 8) | ext[i];
            length = checked((int)longLen);
        }

        var payload = new byte[length];
        if (length > 0)
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);

        return (opcode, payload);
    }

    /// <summary>
    /// Reads an HTTP response header block terminated by CRLFCRLF and returns headers plus any leftover bytes.
    /// </summary>
    public static async Task<(string HeaderText, byte[] TrailingBytes)> ReadHttpHeadersAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read == 0)
                return (Encoding.ASCII.GetString(ms.ToArray()), []);

            ms.Write(buf, 0, read);
            var data = ms.ToArray();
            for (var i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    var headerEnd = i + 4;
                    var headerText = Encoding.ASCII.GetString(data, 0, headerEnd);
                    var trailing = data.Length > headerEnd ? data[headerEnd..] : [];
                    return (headerText, trailing);
                }
            }
        }
    }
}
