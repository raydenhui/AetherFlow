// Pure zero-DOM WebSocket JSON-RPC client and session-token URL helper.
// No browser DOM or storage globals are referenced directly so this module runs offline under node --test.

export const DEFAULT_RPC_TIMEOUT_MS = 15000;
export const TEST_NODE_RPC_TIMEOUT_MS = 60000;
export const DEFAULT_BACKOFF_MIN_MS = 1000;
export const DEFAULT_BACKOFF_MAX_MS = 8000;
export const EXPIRED_SESSION_FAILURE_THRESHOLD = 3;

const WS_OPEN = 1;

/**
 * Extracts the session token from query params, persists it into caller-supplied tab storage,
 * and returns a sanitized path+query+hash URL with only the `token` query parameter removed.
 * Falls back to the stored token on page reload when `?token=` is absent.
 */
export function extractAndSanitizeSessionToken({
  search = '',
  pathname = '/',
  hash = '',
  host = '',
  storage = null,
  replaceUrl = null
} = {}) {
  const storageKey = `aetherflow.token:${String(host || '')}`;
  const rawSearch = typeof search === 'string' ? search : '';
  const params = new URLSearchParams(rawSearch);
  const urlToken = params.get('token');

  if (urlToken !== null) {
    const trimmed = urlToken.trim();
    if (trimmed && storage && typeof storage.setItem === 'function') {
      try {
        storage.setItem(storageKey, trimmed);
      } catch {
        // Ignore storage quota or restricted context errors.
      }
    }

    params.delete('token');
    const qs = params.toString();
    const cleanPath = pathname || '/';
    const cleanUrl = `${cleanPath}${qs ? `?${qs}` : ''}${hash || ''}`;
    if (typeof replaceUrl === 'function') {
      try {
        replaceUrl(cleanUrl);
      } catch {
        // Ignore history API restrictions.
      }
    }
    return trimmed;
  }

  if (storage && typeof storage.getItem === 'function') {
    try {
      return String(storage.getItem(storageKey) || '').trim();
    } catch {
      return '';
    }
  }
  return '';
}

export function buildWebSocketUrl(protocol, host, token) {
  const wsProtocol = protocol === 'https:' ? 'wss:' : 'ws:';
  return `${wsProtocol}//${host}/ws?token=${encodeURIComponent(String(token || ''))}`;
}

export function defaultRpcTimeoutForMethod(method) {
  return method === 'run.testNode' ? TEST_NODE_RPC_TIMEOUT_MS : DEFAULT_RPC_TIMEOUT_MS;
}

export class StudioWsClient {
  constructor({
    url,
    createSocket,
    setTimeoutFn = setTimeout,
    clearTimeoutFn = clearTimeout,
    backoffMinMs = DEFAULT_BACKOFF_MIN_MS,
    backoffMaxMs = DEFAULT_BACKOFF_MAX_MS,
    expiredFailureThreshold = EXPIRED_SESSION_FAILURE_THRESHOLD,
    defaultTimeoutMs = DEFAULT_RPC_TIMEOUT_MS,
    onStatusChange = null,
    onOpen = null,
    onEvent = null,
    onClose = null
  }) {
    if (typeof createSocket !== 'function') {
      throw new Error('StudioWsClient requires a createSocket factory.');
    }

    this._url = String(url || '');
    this._createSocket = createSocket;
    this._setTimeout = setTimeoutFn;
    this._clearTimeout = clearTimeoutFn;
    this._backoffMinMs = Math.max(1, backoffMinMs);
    this._backoffMaxMs = Math.max(this._backoffMinMs, backoffMaxMs);
    this._expiredFailureThreshold = Math.max(1, expiredFailureThreshold);
    this._defaultTimeoutMs = Math.max(1, defaultTimeoutMs);
    this._onStatusChange = onStatusChange;
    this._onOpen = onOpen;
    this._onEvent = onEvent;
    this._onClose = onClose;

    this._ws = null;
    this._rpcSeq = 1;
    this._pending = new Map();
    this._reconnectTimer = null;
    this._reconnectDelayMs = this._backoffMinMs;
    this._consecutiveHandshakeFailures = 0;
    this._disposed = false;
  }

  get socket() {
    return this._ws;
  }

  get isOpen() {
    return Boolean(this._ws && this._ws.readyState === WS_OPEN);
  }

  get pendingCount() {
    return this._pending.size;
  }

  get consecutiveHandshakeFailures() {
    return this._consecutiveHandshakeFailures;
  }

  get isLikelyExpiredSession() {
    return this._consecutiveHandshakeFailures >= this._expiredFailureThreshold;
  }

  get reconnectDelayMs() {
    return this._reconnectDelayMs;
  }

  setUrl(nextUrl) {
    this._url = String(nextUrl || '');
  }

  _clearReconnectTimer() {
    if (this._reconnectTimer !== null) {
      this._clearTimeout(this._reconnectTimer);
      this._reconnectTimer = null;
    }
  }

  _emitStatus(mode, detail = '') {
    if (typeof this._onStatusChange === 'function') {
      this._onStatusChange(mode, detail, {
        consecutiveHandshakeFailures: this._consecutiveHandshakeFailures,
        likelyExpired: this.isLikelyExpiredSession
      });
    }
  }

  connect() {
    if (this._disposed) return null;
    this._clearReconnectTimer();

    if (this._ws) {
      const prev = this._ws;
      this._ws = null;
      try {
        prev.close();
      } catch {
        // Ignore close errors during reconnect.
      }
    }

    this._emitStatus('connecting', 'Connecting');
    const ws = this._createSocket(this._url);
    this._ws = ws;
    let opened = false;

    ws.onopen = () => {
      if (this._disposed || this._ws !== ws) return;
      opened = true;
      this._reconnectDelayMs = this._backoffMinMs;
      this._consecutiveHandshakeFailures = 0;
      this._emitStatus('online', '');
      if (typeof this._onOpen === 'function') {
        this._onOpen();
      }
    };

    ws.onmessage = (ev) => {
      if (this._disposed || this._ws !== ws) return;
      let msg;
      try {
        msg = JSON.parse(ev.data);
      } catch {
        return;
      }

      if (msg && msg.id && this._pending.has(msg.id)) {
        const waiter = this._pending.get(msg.id);
        this._pending.delete(msg.id);
        if (waiter.timer !== null) this._clearTimeout(waiter.timer);
        if (msg.ok) waiter.resolve(msg.result);
        else waiter.reject(new Error(msg.error || 'RPC request failed.'));
        return;
      }

      if (msg && msg.event && typeof this._onEvent === 'function') {
        this._onEvent(msg.event, msg.payload);
      }
    };

    ws.onclose = () => {
      if (this._ws !== ws) return;
      this._ws = null;
      this.rejectAllPending('WebSocket connection closed.');
      if (this._disposed) return;

      if (!opened) {
        this._consecutiveHandshakeFailures += 1;
      } else {
        this._consecutiveHandshakeFailures = 0;
      }

      const delay = this._reconnectDelayMs;
      const waitSec = Math.max(1, Math.round(delay / 1000));
      this._emitStatus('offline', `Retry ${waitSec}s`);
      this._reconnectDelayMs = Math.min(this._backoffMaxMs, this._reconnectDelayMs * 2);
      if (typeof this._onClose === 'function') {
        this._onClose({
          opened,
          nextDelayMs: delay,
          consecutiveHandshakeFailures: this._consecutiveHandshakeFailures,
          likelyExpired: this.isLikelyExpiredSession
        });
      }
      this._reconnectTimer = this._setTimeout(() => this.connect(), delay);
    };

    return ws;
  }

  reconnectNow() {
    if (this._disposed) return null;
    this._clearReconnectTimer();
    this._reconnectDelayMs = this._backoffMinMs;
    return this.connect();
  }

  rejectAllPending(reason) {
    const err = new Error(reason);
    for (const [, waiter] of this._pending) {
      if (waiter.timer !== null) this._clearTimeout(waiter.timer);
      waiter.reject(err);
    }
    this._pending.clear();
  }

  rpc(method, params = {}, options = {}) {
    return new Promise((resolve, reject) => {
      if (!this._ws || this._ws.readyState !== WS_OPEN) {
        reject(new Error('WebSocket bridge disconnected.'));
        return;
      }

      const id = String(this._rpcSeq++);
      const requestedTimeout = options && typeof options.timeoutMs === 'number'
        ? options.timeoutMs
        : (method === 'run.testNode' ? TEST_NODE_RPC_TIMEOUT_MS : this._defaultTimeoutMs);
      const timeoutMs = Number.isFinite(requestedTimeout) && requestedTimeout > 0
        ? requestedTimeout
        : 0;

      let timer = null;
      if (timeoutMs > 0) {
        timer = this._setTimeout(() => {
          const waiter = this._pending.get(id);
          if (!waiter) return;
          this._pending.delete(id);
          waiter.reject(new Error(`RPC '${method}' timed out after ${timeoutMs} ms.`));
        }, timeoutMs);
      }

      this._pending.set(id, { resolve, reject, timer });

      try {
        this._ws.send(JSON.stringify({ id, method, params }));
      } catch (err) {
        const waiter = this._pending.get(id);
        this._pending.delete(id);
        if (waiter && waiter.timer !== null) this._clearTimeout(waiter.timer);
        reject(err);
      }
    });
  }

  dispose() {
    this._disposed = true;
    this._clearReconnectTimer();
    const ws = this._ws;
    this._ws = null;
    this.rejectAllPending('WebSocket client disposed.');
    if (ws) {
      try {
        ws.close();
      } catch {
        // Ignore close errors during disposal.
      }
    }
  }
}
