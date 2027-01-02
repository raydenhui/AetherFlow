import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_BACKOFF_MAX_MS,
  DEFAULT_BACKOFF_MIN_MS,
  DEFAULT_RPC_TIMEOUT_MS,
  EXPIRED_SESSION_FAILURE_THRESHOLD,
  StudioWsClient,
  TEST_NODE_RPC_TIMEOUT_MS,
  buildWebSocketUrl,
  defaultRpcTimeoutForMethod,
  extractAndSanitizeSessionToken
} from '../../src/AetherFlow.Plugin/Resources/Web/ws-client.js';

function createFakeTimers() {
  let seq = 1;
  const jobs = new Map();
  return {
    jobs,
    setTimeoutFn(fn, delay) {
      const id = seq++;
      jobs.set(id, { id, fn, delay });
      return id;
    },
    clearTimeoutFn(id) {
      jobs.delete(id);
    },
    runNext() {
      const first = jobs.values().next().value;
      if (!first) return null;
      jobs.delete(first.id);
      first.fn();
      return first;
    },
    runByDelay(delay) {
      for (const job of jobs.values()) {
        if (job.delay === delay) {
          jobs.delete(job.id);
          job.fn();
          return job;
        }
      }
      return null;
    }
  };
}

function createFakeStorage(initial = {}) {
  const map = new Map(Object.entries(initial));
  return {
    map,
    getItem(key) {
      return map.has(key) ? map.get(key) : null;
    },
    setItem(key, value) {
      map.set(key, String(value));
    }
  };
}

function createFakeSocketHarness() {
  const sockets = [];
  const createSocket = (url) => {
    const ws = {
      url,
      readyState: 0,
      sent: [],
      closed: false,
      throwOnSend: null,
      onopen: null,
      onmessage: null,
      onclose: null,
      open() {
        ws.readyState = 1;
        if (ws.onopen) ws.onopen();
      },
      receive(data) {
        if (ws.onmessage) ws.onmessage({ data: typeof data === 'string' ? data : JSON.stringify(data) });
      },
      close() {
        if (ws.closed) return;
        ws.closed = true;
        ws.readyState = 3;
        if (ws.onclose) ws.onclose();
      },
      send(payload) {
        if (ws.throwOnSend) throw ws.throwOnSend;
        ws.sent.push(JSON.parse(payload));
      }
    };
    sockets.push(ws);
    return ws;
  };
  return { sockets, createSocket };
}

describe('extractAndSanitizeSessionToken', () => {
  it('extracts query token, stores it per host, and strips only token from URL', () => {
    const storage = createFakeStorage();
    let replacedUrl = null;
    const token = extractAndSanitizeSessionToken({
      search: '?view=editor&token=abc123&lang=en',
      pathname: '/studio',
      hash: '#node-1',
      host: '127.0.0.1:45678',
      storage,
      replaceUrl: (url) => { replacedUrl = url; }
    });

    assert.equal(token, 'abc123');
    assert.equal(storage.getItem('aetherflow.token:127.0.0.1:45678'), 'abc123');
    assert.equal(replacedUrl, '/studio?view=editor&lang=en#node-1');
  });

  it('strips bare token query string cleanly leaving no trailing question mark', () => {
    const storage = createFakeStorage();
    let replacedUrl = null;
    const token = extractAndSanitizeSessionToken({
      search: '?token=  tok-val  ',
      pathname: '/',
      hash: '',
      host: 'localhost:8080',
      storage,
      replaceUrl: (url) => { replacedUrl = url; }
    });

    assert.equal(token, 'tok-val');
    assert.equal(replacedUrl, '/');
    assert.equal(storage.getItem('aetherflow.token:localhost:8080'), 'tok-val');
  });

  it('falls back to stored token when query parameter is absent', () => {
    const storage = createFakeStorage({ 'aetherflow.token:127.0.0.1:9999': 'saved-secret' });
    let replaceCalled = false;
    const token = extractAndSanitizeSessionToken({
      search: '?foo=bar',
      pathname: '/',
      hash: '',
      host: '127.0.0.1:9999',
      storage,
      replaceUrl: () => { replaceCalled = true; }
    });

    assert.equal(token, 'saved-secret');
    assert.equal(replaceCalled, false);
  });

  it('handles throwing storage and replaceUrl gracefully', () => {
    const brokenStorage = {
      getItem() { throw new Error('denied'); },
      setItem() { throw new Error('quota'); }
    };
    const token = extractAndSanitizeSessionToken({
      search: '?token=ok-tok',
      pathname: '/',
      hash: '',
      host: '127.0.0.1:1234',
      storage: brokenStorage,
      replaceUrl() { throw new Error('blocked'); }
    });
    assert.equal(token, 'ok-tok');

    const fallback = extractAndSanitizeSessionToken({
      search: '',
      host: '127.0.0.1:1234',
      storage: brokenStorage
    });
    assert.equal(fallback, '');
  });
});

describe('buildWebSocketUrl and defaultRpcTimeoutForMethod', () => {
  it('selects ws/wss protocol and encodes session tokens', () => {
    assert.equal(
      buildWebSocketUrl('http:', '127.0.0.1:5000', 'a+b/c='),
      'ws://127.0.0.1:5000/ws?token=a%2Bb%2Fc%3D'
    );
    assert.equal(
      buildWebSocketUrl('https:', 'localhost:5001', 'xyz'),
      'wss://localhost:5001/ws?token=xyz'
    );
  });

  it('uses 60s timeout for run.testNode and 15s default for other methods', () => {
    assert.equal(defaultRpcTimeoutForMethod('run.testNode'), TEST_NODE_RPC_TIMEOUT_MS);
    assert.equal(TEST_NODE_RPC_TIMEOUT_MS, 60000);
    assert.equal(defaultRpcTimeoutForMethod('workflow.list'), DEFAULT_RPC_TIMEOUT_MS);
    assert.equal(DEFAULT_RPC_TIMEOUT_MS, 15000);
  });
});

describe('StudioWsClient', () => {
  it('rejects RPCs when disconnected and routes ok/error replies when connected', async () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const events = [];
    const client = new StudioWsClient({
      url: 'ws://127.0.0.1:1/ws?token=t',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn,
      onEvent: (event, payload) => events.push({ event, payload })
    });

    await assert.rejects(() => client.rpc('workflow.list'), /disconnected/i);

    client.connect();
    const ws = harness.sockets[0];
    ws.open();

    const p1 = client.rpc('workflow.list', { filter: 'all' });
    const p2 = client.rpc('workflow.get', { id: 'missing' });
    assert.equal(client.pendingCount, 2);
    assert.equal(ws.sent[0].method, 'workflow.list');
    assert.deepEqual(ws.sent[0].params, { filter: 'all' });

    // Malformed message is ignored safely.
    ws.receive('{not json');
    // Push event routes to onEvent.
    ws.receive({ event: 'run.log', payload: { message: 'hello' } });
    // RPC responses resolve/reject and clear timers.
    ws.receive({ id: ws.sent[0].id, ok: true, result: [{ id: 'a' }] });
    ws.receive({ id: ws.sent[1].id, ok: false, error: 'Not found' });

    assert.deepEqual(await p1, [{ id: 'a' }]);
    await assert.rejects(() => p2, /Not found/);
    assert.equal(client.pendingCount, 0);
    assert.equal(timers.jobs.size, 0);
    assert.deepEqual(events, [{ event: 'run.log', payload: { message: 'hello' } }]);
  });

  it('enforces default, run.testNode, and custom RPC timeouts', async () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const client = new StudioWsClient({
      url: 'ws://127.0.0.1:1/ws?token=t',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn
    });

    client.connect();
    harness.sockets[0].open();

    const normal = client.rpc('workflow.list');
    const testNode = client.rpc('run.testNode');
    const custom = client.rpc('expression.eval', { expr: '1+1' }, { timeoutMs: 250 });

    const delays = Array.from(timers.jobs.values()).map((j) => j.delay);
    assert.deepEqual(delays, [DEFAULT_RPC_TIMEOUT_MS, TEST_NODE_RPC_TIMEOUT_MS, 250]);

    timers.runByDelay(250);
    timers.runByDelay(DEFAULT_RPC_TIMEOUT_MS);
    timers.runByDelay(TEST_NODE_RPC_TIMEOUT_MS);

    await assert.rejects(() => custom, /250 ms/);
    await assert.rejects(() => normal, /15000 ms/);
    await assert.rejects(() => testNode, /60000 ms/);
    assert.equal(client.pendingCount, 0);
  });

  it('rejects pending RPCs on send failure or disconnect and cleans timers', async () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const client = new StudioWsClient({
      url: 'ws://127.0.0.1:1/ws?token=t',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn
    });

    client.connect();
    const ws = harness.sockets[0];
    ws.open();

    const pending = client.rpc('workflow.list');
    ws.throwOnSend = new Error('send boom');
    await assert.rejects(() => client.rpc('workflow.save'), /send boom/);
    assert.equal(client.pendingCount, 1);

    ws.close();
    await assert.rejects(() => pending, /closed/i);
    assert.equal(client.pendingCount, 0);
    // Only reconnect timer remains.
    assert.equal(timers.jobs.size, 1);
  });

  it('backs off exponentially, flags likely expired sessions after 3 handshake failures, and resets on open', () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const statuses = [];
    const client = new StudioWsClient({
      url: 'ws://127.0.0.1:1/ws?token=t',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn,
      onStatusChange: (mode, detail, meta) => statuses.push({ mode, detail, ...meta })
    });

    client.connect();
    const expectedDelays = [1000, 2000, 4000, 8000, 8000];
    for (let i = 0; i < expectedDelays.length; i++) {
      harness.sockets[i].close();
      assert.equal(client.consecutiveHandshakeFailures, i + 1);
      assert.equal(client.isLikelyExpiredSession, i + 1 >= EXPIRED_SESSION_FAILURE_THRESHOLD);
      const job = timers.runNext();
      assert.equal(job.delay, expectedDelays[i]);
    }

    assert.equal(client.reconnectDelayMs, DEFAULT_BACKOFF_MAX_MS);
    const live = harness.sockets[expectedDelays.length];
    live.open();
    assert.equal(client.consecutiveHandshakeFailures, 0);
    assert.equal(client.isLikelyExpiredSession, false);
    assert.equal(client.reconnectDelayMs, DEFAULT_BACKOFF_MIN_MS);

    // Normal disconnect after a successful open resets failure count to 0.
    live.close();
    assert.equal(client.consecutiveHandshakeFailures, 0);
    assert.equal(client.isLikelyExpiredSession, false);
    assert.ok(statuses.some((s) => s.likelyExpired === true));
  });

  it('reconnectNow resets backoff immediately and dispose halts reconnection', async () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const client = new StudioWsClient({
      url: 'ws://127.0.0.1:1/ws?token=t',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn
    });

    client.connect();
    harness.sockets[0].close();
    assert.equal(client.reconnectDelayMs, 2000);
    assert.equal(timers.jobs.size, 1);

    const ws2 = client.reconnectNow();
    assert.equal(client.reconnectDelayMs, DEFAULT_BACKOFF_MIN_MS);
    assert.equal(timers.jobs.size, 0);
    ws2.open();

    const pending = client.rpc('workflow.list');
    client.dispose();
    await assert.rejects(() => pending, /disposed/i);
    assert.equal(timers.jobs.size, 0);
    assert.equal(client.connect(), null);
    assert.equal(client.reconnectNow(), null);
  });

  it('setUrl switches the target WebSocket URL for subsequent connects and reconnects', () => {
    const timers = createFakeTimers();
    const harness = createFakeSocketHarness();
    const client = new StudioWsClient({
      url: 'ws://192.168.1.10:38413/ws?pair=one-time&label=Phone',
      createSocket: harness.createSocket,
      setTimeoutFn: timers.setTimeoutFn,
      clearTimeoutFn: timers.clearTimeoutFn
    });

    client.connect();
    assert.equal(harness.sockets[0].url, 'ws://192.168.1.10:38413/ws?pair=one-time&label=Phone');
    harness.sockets[0].open();

    client.setUrl('ws://192.168.1.10:38413/ws?deviceToken=tok-perm');
    client.reconnectNow();
    assert.equal(harness.sockets[1].url, 'ws://192.168.1.10:38413/ws?deviceToken=tok-perm');

    client.setUrl('');
    client.reconnectNow();
    assert.equal(harness.sockets[2].url, '');
    client.setUrl(null);
    client.reconnectNow();
    assert.equal(harness.sockets[3].url, '');
  });
});
