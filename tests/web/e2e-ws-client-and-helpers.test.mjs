import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DEFAULT_RPC_TIMEOUT_MS,
  TEST_NODE_RPC_TIMEOUT_MS,
  StudioWsClient,
  extractAndSanitizeSessionToken,
  buildWebSocketUrl,
  defaultRpcTimeoutForMethod
} from '../../src/AetherFlow.Plugin/Resources/Web/ws-client.js';
import {
  escapeHtml,
  cssEscape,
  formatExtensionValue,
  normalizeLogEntry,
  filterLogEntries,
  formatLogsForClipboard
} from '../../src/AetherFlow.Plugin/Resources/Web/studio-helpers.js';
import {
  createFakeSocketHarness,
  createFakeStorage,
  createFakeTimers
} from './e2e-helpers.mjs';

// E2E-D8-T1-02 (#105, #94)
test('E2E-D8-T1-02: console log burst normalization, filtering, and clipboard export', () => {
  const fixedNow = new Date('2026-06-15T10:20:30.000Z');
  const raw = Array.from({ length: 250 }, (_, i) => ({
    timestampUtc: i % 5 === 0 ? undefined : '2026-06-15T10:20:30.000Z',
    level: ['debug', 'info', 'warn', 'error'][i % 4],
    nodeId: i % 3 === 0 ? null : `n_${i}`,
    message: i % 10 === 0 ? `needle-${i}` : `msg-${i}`
  }));

  const normalized = raw.map((entry) => normalizeLogEntry(entry, fixedNow)).filter(Boolean);
  assert.equal(normalized.length, 250);
  assert.equal(filterLogEntries(normalized, 'error').length, 62);
  assert.equal(filterLogEntries(normalized, 'warn').length, 124);
  assert.equal(filterLogEntries(normalized, 'all', 'needle-').length, 25);

  const clip = formatLogsForClipboard(normalized.slice(0, 3));
  assert.equal(clip.split('\n').length, 3);
  assert.ok(clip.includes('[DEBUG] needle-0'));
  assert.ok(clip.includes('[INFO] [n_1] msg-1'));
  assert.equal(normalizeLogEntry(null, fixedNow), null);
  assert.ok(normalizeLogEntry({ timestampUtc: 'not-a-date', level: '', message: '' }, fixedNow).time);
  assert.equal(filterLogEntries(null, 'all', '').length, 0);
  assert.equal(formatLogsForClipboard([]), '');
  assert.equal(formatLogsForClipboard([{ message: 'hi' }]), '[] [INFO] hi');
});

// E2E-D8-T2-01 (#89, #94, #108, B5) — closes all 8 ws-client.js regions & both studio-helpers.js regions
test('E2E-D8-T2-01: token extraction, full StudioWsClient lifecycle, and remaining helper branches', () => {
  // ws-client.js line 61: no ?token= and no storage -> ''
  assert.equal(extractAndSanitizeSessionToken({ search: '', host: '127.0.0.1:1', storage: null }), '');

  const storage = createFakeStorage();
  let replaced = null;
  const extracted = extractAndSanitizeSessionToken({
    search: '?token=%20abc123%20&tab=editor',
    pathname: '/studio',
    hash: '#node1',
    host: '127.0.0.1:38412',
    storage,
    replaceUrl: (u) => { replaced = u; }
  });
  assert.equal(extracted, 'abc123');
  assert.equal(replaced, '/studio?tab=editor#node1');
  assert.equal(extractAndSanitizeSessionToken({ search: '', host: '127.0.0.1:38412', storage }), 'abc123');

  // Error isolation on storage & replaceUrl
  const brokenStorage = createFakeStorage({}, { throwOnGet: true, throwOnSet: true });
  assert.equal(extractAndSanitizeSessionToken({
    search: '?token=tok',
    host: '127.0.0.1:1',
    storage: brokenStorage,
    replaceUrl: () => { throw new Error('history blocked'); }
  }), 'tok');
  assert.equal(extractAndSanitizeSessionToken({ search: '', host: '127.0.0.1:1', storage: brokenStorage }), '');
  assert.equal(buildWebSocketUrl('https:', '127.0.0.1:1', 'a b'), 'wss://127.0.0.1:1/ws?token=a%20b');

  // ws-client.js lines 89-90: missing createSocket throws
  assert.throws(() => new StudioWsClient({ url: 'ws://127.0.0.1:1/ws' }), /createSocket/);

  const timers = createFakeTimers();
  const wsHarness = createFakeSocketHarness();
  const statuses = [];
  const opens = [];
  const closes = [];
  const events = [];

  const client = new StudioWsClient({
    url: 'ws://127.0.0.1:38412/ws?token=abc',
    createSocket: wsHarness.createSocket,
    setTimeoutFn: timers.setTimeoutFn,
    clearTimeoutFn: timers.clearTimeoutFn,
    onStatusChange: (mode, detail, meta) => statuses.push({ mode, detail, meta }),
    onOpen: () => opens.push(true),
    onClose: (info) => closes.push(info),
    onEvent: (evt, payload) => events.push({ evt, payload })
  });

  // lines 115-116 (socket getter) & 119-120 (isOpen getter)
  assert.equal(client.socket, null);
  assert.equal(client.isOpen, false);

  const ws1 = client.connect();
  assert.equal(client.socket, ws1);
  assert.equal(client.isOpen, false);

  // lines 180-181: onOpen invoked on open
  ws1.open();
  assert.equal(client.isOpen, true);
  assert.equal(opens.length, 1);

  // lines 159-166: connect() closes existing socket even when prev.close() throws
  ws1.setThrowOnClose(new Error('already closing'));
  const ws2 = client.connect();
  assert.notEqual(ws2, ws1);
  assert.equal(ws1.closedCount, 1);

  // lines 224-230: onClose payload across 3 pre-open closes -> likelyExpired
  ws2.drop();
  assert.equal(closes.length, 1);
  assert.equal(closes[0].opened, false);
  assert.equal(closes[0].consecutiveHandshakeFailures, 1);
  assert.equal(closes[0].likelyExpired, false);

  timers.runNext();
  wsHarness.latest().drop();
  timers.runNext();
  wsHarness.latest().drop();
  assert.equal(closes.at(-1).consecutiveHandshakeFailures, 3);
  assert.equal(closes.at(-1).likelyExpired, true);
  assert.equal(client.isLikelyExpiredSession, true);

  // reconnectNow -> open resets likelyExpired
  const wsRecovered = client.reconnectNow();
  wsRecovered.open();
  assert.equal(client.isLikelyExpiredSession, false);
  assert.equal(statuses.at(-1).meta.likelyExpired, false);

  // lines 301-302: dispose() ignores ws.close() throw
  wsRecovered.setThrowOnClose(new Error('dispose close error'));
  assert.doesNotThrow(() => client.dispose());
  assert.equal(wsRecovered.closedCount, 1);

  // studio-helpers.js lines 17-18: globalThis.CSS.escape branch inside try/finally
  const originalCss = globalThis.CSS;
  try {
    globalThis.CSS = { escape: (v) => `ESC:${v}` };
    assert.equal(cssEscape('a.b'), 'ESC:a.b');
  } finally {
    if (originalCss === undefined) delete globalThis.CSS;
    else globalThis.CSS = originalCss;
  }

  // studio-helpers.js lines 62-63: formatExtensionValue circular catch fallback
  const circular = {};
  circular.self = circular;
  assert.equal(formatExtensionValue(circular), '[object Object]');
  assert.deepEqual(events, []);
});

// E2E-D8-T3-02 (#87, #94)
test('E2E-D8-T3-02: RPC timeouts, disconnect rejection, malformed frames, stale sockets, and dispose guard', async () => {
  assert.equal(defaultRpcTimeoutForMethod('game.status'), DEFAULT_RPC_TIMEOUT_MS);
  assert.equal(defaultRpcTimeoutForMethod('run.testNode'), TEST_NODE_RPC_TIMEOUT_MS);

  const timers = createFakeTimers();
  const wsHarness = createFakeSocketHarness();
  const events = [];
  const client = new StudioWsClient({
    url: 'ws://127.0.0.1:38412/ws?token=t',
    createSocket: wsHarness.createSocket,
    setTimeoutFn: timers.setTimeoutFn,
    clearTimeoutFn: timers.clearTimeoutFn,
    onEvent: (evt) => events.push(evt)
  });

  const ws1 = client.connect();
  ws1.open();

  // Default 15s timeout & run.testNode 60s timeout
  const pDefault = client.rpc('game.status');
  const pTestNode = client.rpc('run.testNode', { nodeId: 'n1' });
  assert.deepEqual(timers.peekDelays(), [DEFAULT_RPC_TIMEOUT_MS, TEST_NODE_RPC_TIMEOUT_MS]);
  timers.runByDelay(DEFAULT_RPC_TIMEOUT_MS);
  await assert.rejects(pDefault, /timed out after 15000 ms/);
  timers.runByDelay(TEST_NODE_RPC_TIMEOUT_MS);
  await assert.rejects(pTestNode, /timed out after 60000 ms/);

  // Empty msg.error fallback & malformed JSON ignored
  const pErr = client.rpc('workflow.save', {});
  const errId = ws1.sent.at(-1).id;
  ws1.receive('{not valid json');
  ws1.receive({ id: errId, ok: false, error: '' });
  await assert.rejects(pErr, /RPC request failed\./);

  // Mid-flight disconnect rejects pending RPCs
  const pDrop = client.rpc('game.status');
  ws1.drop();
  await assert.rejects(pDrop, /closed/i);
  const ws2 = client.reconnectNow();
  // Stale superseded socket events must be ignored
  ws1.receive({ event: 'stale.event', payload: {} });
  ws2.open();
  ws2.receive({ event: 'fresh.event', payload: {} });
  assert.deepEqual(events, ['fresh.event']);

  // Post-dispose guards
  client.dispose();
  assert.equal(client.connect(), null);
  assert.equal(client.reconnectNow(), null);
});

// E2E-D8-T3-03 (#94, #111B)
test('E2E-D8-T3-03: XSS escaping protects HTML and CSS selectors including core.code previews', () => {
  const payload = `<script>alert("x'&")</script>`;
  const escaped = escapeHtml(payload);
  assert.equal(escaped.includes('<script>'), false);
  assert.equal(escaped, '&lt;script&gt;alert(&quot;x&#39;&amp;&quot;)&lt;/script&gt;');
  assert.equal(cssEscape(`node"][onclick="x`).includes('"'), true);
  assert.ok(cssEscape(`node"][onclick="x`).includes('\\"'));
});
