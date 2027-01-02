import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  MAX_PINNED_WORKFLOWS,
  REMOTE_DENSITIES,
  REMOTE_LANGUAGES,
  REMOTE_LAUNCH_MODES,
  REMOTE_LOG_FONT_SIZES,
  REMOTE_TABS,
  REMOTE_THEMES,
  buildRemoteWsUrl,
  buildStepTimeline,
  clearRemoteAuthTokens,
  coerceExposedOverrides,
  defaultRemotePrefs,
  deriveSafetyAlert,
  escapeHtml,
  extractRemoteAuthParams,
  filterRemoteLogs,
  filterRemoteWorkflows,
  formatDurationMs,
  formatI18nText,
  formatRelativeTime,
  formatValuePreview,
  loadRemotePrefs,
  normalizeRemotePrefs,
  persistRemoteDeviceToken,
  resolveEffectiveTheme,
  saveRemotePrefs
} from '../../src/AetherFlow.Plugin/Resources/Web/remote-helpers.js';

function createFakeStorage(initial = {}) {
  const map = new Map(Object.entries(initial));
  return {
    map,
    getItem(key) {
      return map.has(key) ? map.get(key) : null;
    },
    setItem(key, value) {
      map.set(key, String(value));
    },
    removeItem(key) {
      map.delete(key);
    }
  };
}

describe('extractRemoteAuthParams and token storage helpers', () => {
  it('extracts pair code, strips sensitive params, and prefers pair over deviceToken/token', () => {
    const storage = createFakeStorage();
    let replacedUrl = null;
    const auth = extractRemoteAuthParams({
      search: '?foo=1&pair=CODE22&deviceToken=old&token=studio#top',
      pathname: '/remote',
      hash: '#sec',
      host: '192.168.1.5:38413',
      storage,
      replaceUrl: (u) => { replacedUrl = u; }
    });

    assert.deepEqual(auth, { mode: 'pair', pair: 'CODE22', deviceToken: '', token: '' });
    assert.equal(replacedUrl, '/remote?foo=1#sec');
    assert.equal(storage.map.size, 0);
  });

  it('persists deviceToken and studio token per host and strips bare query strings', () => {
    const storage = createFakeStorage();
    let replaced = null;
    const deviceAuth = extractRemoteAuthParams({
      search: '?deviceToken= dev-tok-1 ',
      pathname: '/remote',
      hash: '',
      host: '192.168.1.5:38413',
      storage,
      replaceUrl: (u) => { replaced = u; }
    });
    assert.deepEqual(deviceAuth, { mode: 'device', pair: '', deviceToken: 'dev-tok-1', token: '' });
    assert.equal(replaced, '/remote');
    assert.equal(storage.getItem('aetherflow.remote.deviceToken:192.168.1.5:38413'), 'dev-tok-1');

    const fallbackDevice = extractRemoteAuthParams({
      search: '',
      host: '192.168.1.5:38413',
      storage
    });
    assert.deepEqual(fallbackDevice, { mode: 'device', pair: '', deviceToken: 'dev-tok-1', token: '' });

    const studioAuth = extractRemoteAuthParams({
      search: '?token=local-tok',
      host: '127.0.0.1:38412',
      storage
    });
    assert.deepEqual(studioAuth, { mode: 'loopback', pair: '', deviceToken: '', token: 'local-tok' });

    const fallbackStudio = extractRemoteAuthParams({
      search: '',
      host: '127.0.0.1:38412',
      storage
    });
    assert.deepEqual(fallbackStudio, { mode: 'loopback', pair: '', deviceToken: '', token: 'local-tok' });

    clearRemoteAuthTokens(storage, '127.0.0.1:38412');
    assert.deepEqual(extractRemoteAuthParams({ search: '', host: '127.0.0.1:38412', storage }), {
      mode: 'none',
      pair: '',
      deviceToken: '',
      token: ''
    });
  });

  it('handles persistRemoteDeviceToken empty values, missing storage, and throwing storage/replaceUrl', () => {
    const broken = {
      getItem() { throw new Error('denied'); },
      setItem() { throw new Error('quota'); },
      removeItem() { throw new Error('blocked'); }
    };
    assert.equal(persistRemoteDeviceToken(null, 'h', 'tok'), false);
    assert.equal(persistRemoteDeviceToken(createFakeStorage(), 'h', '   '), false);
    assert.equal(persistRemoteDeviceToken(broken, 'h', 'tok'), false);
    clearRemoteAuthTokens(broken, 'h');

    const auth = extractRemoteAuthParams({
      search: '?pair=abc',
      pathname: '',
      host: '192.168.1.5:38413',
      storage: broken,
      replaceUrl() { throw new Error('blocked'); }
    });
    assert.equal(auth.mode, 'pair');
    assert.equal(auth.pair, 'abc');

    const empty = extractRemoteAuthParams({
      search: 42,
      host: '192.168.1.5:38413',
      storage: broken
    });
    assert.equal(empty.mode, 'none');
  });
});

describe('buildRemoteWsUrl', () => {
  it('builds ws/wss URLs for pair, deviceToken, and loopback token modes', () => {
    assert.equal(
      buildRemoteWsUrl('http:', '192.168.1.8:38413', { pair: 'a+b/c' }, 'My iPhone'),
      'ws://192.168.1.8:38413/ws?pair=a%2Bb%2Fc&label=My%20iPhone'
    );
    assert.equal(
      buildRemoteWsUrl('https:', '10.0.0.2:38413', { pair: 'xyz' }, ''),
      'wss://10.0.0.2:38413/ws?pair=xyz'
    );
    assert.equal(
      buildRemoteWsUrl('http:', '192.168.1.8:38413', { deviceToken: 'tok/1' }),
      'ws://192.168.1.8:38413/ws?deviceToken=tok%2F1'
    );
    assert.equal(
      buildRemoteWsUrl('http:', '127.0.0.1:38412', { token: 'stu=2' }),
      'ws://127.0.0.1:38412/ws?token=stu%3D2'
    );
    assert.equal(buildRemoteWsUrl('http:', '', { token: 'x' }), '');
    assert.equal(buildRemoteWsUrl('http:', '127.0.0.1:1', null), '');
    assert.equal(buildRemoteWsUrl('http:', '127.0.0.1:1', {}), '');
  });
});

describe('remote preferences helpers', () => {
  it('exposes valid enums and normalizes invalid values, dedupes and caps pinned IDs', () => {
    assert.ok(REMOTE_TABS.includes('live'));
    assert.ok(REMOTE_THEMES.includes('auto'));
    assert.ok(REMOTE_DENSITIES.includes('compact'));
    assert.ok(REMOTE_LAUNCH_MODES.includes('dryRun'));
    assert.ok(REMOTE_LOG_FONT_SIZES.includes('lg'));
    assert.ok(REMOTE_LANGUAGES.includes('ja'));

    const defaults = defaultRemotePrefs();
    assert.deepEqual(normalizeRemotePrefs(null), defaults);

    const manyIds = Array.from({ length: MAX_PINNED_WORKFLOWS + 10 }, (_, i) => `wf-${i}`);
    const normalized = normalizeRemotePrefs({
      theme: 'light',
      language: 'zh-TW',
      density: 'compact',
      defaultLaunchMode: 'startPaused',
      haptics: false,
      audioChime: true,
      wakeLock: true,
      logFontSize: 'sm',
      pinnedWorkflowIds: ['  wf-a  ', '', 123, 'wf-a', ...manyIds],
      favoriteTab: 'game',
      autoFollowLogs: false,
      confirmBeforeArm: false,
      confirmBeforeLiveRun: true
    });

    assert.equal(normalized.theme, 'light');
    assert.equal(normalized.language, 'zh-TW');
    assert.equal(normalized.density, 'compact');
    assert.equal(normalized.defaultLaunchMode, 'startPaused');
    assert.equal(normalized.haptics, false);
    assert.equal(normalized.audioChime, true);
    assert.equal(normalized.wakeLock, true);
    assert.equal(normalized.logFontSize, 'sm');
    assert.equal(normalized.favoriteTab, 'game');
    assert.equal(normalized.autoFollowLogs, false);
    assert.equal(normalized.confirmBeforeArm, false);
    assert.equal(normalized.confirmBeforeLiveRun, true);
    assert.equal(normalized.pinnedWorkflowIds.length, MAX_PINNED_WORKFLOWS);
    assert.equal(normalized.pinnedWorkflowIds[0], 'wf-a');

    const bad = normalizeRemotePrefs({
      theme: 'neon',
      language: 'klingon',
      density: 'huge',
      defaultLaunchMode: 'turbo',
      haptics: 'yes',
      favoriteTab: 'secret',
      logFontSize: 'xl'
    });
    assert.deepEqual(bad, defaults);
  });

  it('saves, loads, and recovers from corrupt JSON in storage', () => {
    const storage = createFakeStorage();
    assert.deepEqual(loadRemotePrefs(storage, 'host:1'), defaultRemotePrefs());

    const saved = saveRemotePrefs(storage, 'host:1', { theme: 'dark', pinnedWorkflowIds: ['a', 'b'] });
    assert.equal(saved.theme, 'dark');
    assert.deepEqual(loadRemotePrefs(storage, 'host:1').pinnedWorkflowIds, ['a', 'b']);

    storage.setItem('aetherflow.remote.prefs:host:1', '{bad-json');
    assert.deepEqual(loadRemotePrefs(storage, 'host:1'), defaultRemotePrefs());
  });
});

describe('resolveEffectiveTheme, formatI18nText, and escapeHtml', () => {
  it('resolves explicit, auto, and fallback themes', () => {
    assert.equal(resolveEffectiveTheme('light', false, 'dark'), 'light');
    assert.equal(resolveEffectiveTheme('dark', true, 'light'), 'dark');
    assert.equal(resolveEffectiveTheme('auto', true, 'dark'), 'light');
    assert.equal(resolveEffectiveTheme('auto', false, 'dark'), 'dark');
    assert.equal(resolveEffectiveTheme('auto', false, 'light'), 'light');
    assert.equal(resolveEffectiveTheme('auto', true, 'unknown'), 'light');
    assert.equal(resolveEffectiveTheme('auto', false, 'unknown'), 'dark');
  });

  it('formats i18n strings with positional args and escapes HTML special chars', () => {
    const strings = { greet: 'Hi {0}, {1} ready ({9})' };
    assert.equal(formatI18nText(strings, 'greet', 'fallback', ['WOL', 3]), 'Hi WOL, 3 ready ({9})');
    assert.equal(formatI18nText(strings, 'missing', 'fallback'), 'fallback');
    assert.equal(escapeHtml(`<a href="x" data-y='z'>&`), '&lt;a href=&quot;x&quot; data-y=&#39;z&#39;&gt;&amp;');
  });
});

describe('filterRemoteWorkflows', () => {
  const sample = [
    { id: 'c', name: 'Crafting Loop', description: 'Makes food', healthStatus: 'valid', canRun: true, errorCount: 0, warningCount: 0 },
    { id: 'a', name: 'Alpha Leve', description: 'Turn-in levequests', healthStatus: 'warnings', canRun: true, errorCount: 0, warningCount: 1 },
    { id: 'b', name: 'Broken Flow', description: 'Missing node', healthStatus: 'invalid', canRun: false, errorCount: 2, warningCount: 0 }
  ];

  it('sorts pinned items first and filters by query, health, and favoritesOnly', () => {
    assert.deepEqual(filterRemoteWorkflows(null), []);
    const pinnedFirst = filterRemoteWorkflows([...sample, null], { pinnedIds: ['c'] });
    assert.deepEqual(pinnedFirst.map((w) => w.id), ['c', 'a', 'b']);

    assert.deepEqual(filterRemoteWorkflows(sample, { health: 'ready' }).map((w) => w.id), ['a', 'c']);
    assert.deepEqual(filterRemoteWorkflows(sample, { health: 'issues' }).map((w) => w.id), ['a', 'b']);
    assert.deepEqual(filterRemoteWorkflows(sample, { favoritesOnly: true, pinnedIds: new Set(['b']) }).map((w) => w.id), ['b']);
    assert.deepEqual(filterRemoteWorkflows(sample, { health: 'favorites', pinnedIds: ['a'] }).map((w) => w.id), ['a']);
    assert.deepEqual(filterRemoteWorkflows(sample, { query: 'levequests' }).map((w) => w.id), ['a']);
    assert.deepEqual(filterRemoteWorkflows(sample, { query: 'missing-xyz' }), []);
  });
});

describe('buildStepTimeline', () => {
  it('returns empty array for null/invalid input', () => {
    assert.deepEqual(buildStepTimeline(null), []);
  });

  it('maps chronological RunHistoryDetail.trace entries with workflow metadata enrichment', () => {
    const wf = { nodes: [{ id: 'n1', label: 'Wait Tick', type: 'core.delay' }] };
    const timeline = buildStepTimeline({
      summary: { workflowId: 'wf-1', status: 'faulted' },
      trace: [
        { seq: 1, nodeId: 'n1', status: 'ok', elapsedMs: 120, outputs: { waited: true }, depth: 0 },
        { seq: 2, nodeId: 'n2', nodeLabel: 'Click NPC', nodeType: 'game.interact', status: 'error', elapsedMs: 45, errorCode: 'E_NO_NPC', errorMessage: 'Missing', depth: 1, workflowId: 'child-1' }
      ]
    }, wf);

    assert.equal(timeline.length, 2);
    assert.equal(timeline[0].label, 'Wait Tick');
    assert.equal(timeline[0].type, 'core.delay');
    assert.equal(timeline[0].durationMs, 120);
    assert.equal(timeline[1].errorCode, 'E_NO_NPC');
    assert.equal(timeline[1].depth, 1);
    assert.equal(timeline[1].isActive, false);
  });

  it('builds timeline from live RunSnapshot nodePins, nested callStack frames, and active node', () => {
    const wf = { nodes: [{ id: 'n1', label: 'Start', type: 'core.start' }] };
    const timeline = buildStepTimeline({
      workflowId: 'root',
      status: 'paused',
      activeNodeId: 'c-active',
      activeNodeLabel: 'Paused Step',
      nodePins: {
        n1: { nodeId: 'n1', status: 'ok', elapsedMs: 5, outputs: {} }
      },
      callStack: [
        { workflowId: 'root', depth: 0, activeNodeId: 'sub-call' },
        {
          workflowId: 'child',
          depth: 1,
          activeNodeId: 'c-active',
          nodePins: {
            c1: { nodeId: 'c1', status: 'ok', elapsedMs: 10, outputs: { x: 1 } }
          }
        }
      ]
    }, wf);

    assert.equal(timeline.length, 3);
    assert.equal(timeline[0].label, 'Start');
    assert.equal(timeline[1].nodeId, 'c1');
    assert.equal(timeline[1].depth, 1);
    assert.equal(timeline[2].nodeId, 'c-active');
    assert.equal(timeline[2].status, 'paused');
    assert.equal(timeline[2].isActive, true);
    assert.equal(timeline[2].label, 'Paused Step');
  });

  it('synthesizes active root node when not yet in nodePins', () => {
    const timeline = buildStepTimeline({
      workflowId: 'root',
      status: 'running',
      activeNodeId: 'n-run',
      nodePins: {}
    });
    assert.equal(timeline.length, 1);
    assert.equal(timeline[0].nodeId, 'n-run');
    assert.equal(timeline[0].status, 'running');
    assert.equal(timeline[0].isActive, true);
  });
});

describe('coerceExposedOverrides', () => {
  it('strictly skips non-exposed vars and coerces int, float, bool, string, and json', () => {
    const vars = {
      secret: { type: 'string', exposed: false },
      count: { type: 'int', exposed: true, label: 'Count' },
      ratio: { type: 'float', exposed: true, label: 'Ratio' },
      enabled: { type: 'bool', exposed: true, label: 'Enabled' },
      disabled: { type: 'boolean', exposed: true },
      rawBool: { type: 'bool', exposed: true },
      payload: { type: 'json', exposed: true, label: 'Payload' },
      objPayload: { type: 'json', exposed: true },
      note: { type: 'string', exposed: true, required: true, label: 'Note' },
      untouched: { type: 'string', exposed: true }
    };

    const ok = coerceExposedOverrides(vars, {
      secret: 'hacked',
      count: '42',
      ratio: '3.25',
      enabled: 'yes',
      disabled: '0',
      rawBool: true,
      payload: '{"ok":true}',
      objPayload: { a: 1 },
      note: 'hello'
    });

    assert.deepEqual(ok.errors, []);
    assert.deepEqual(ok.values, {
      count: 42,
      ratio: 3.25,
      enabled: true,
      disabled: false,
      rawBool: true,
      payload: { ok: true },
      objPayload: { a: 1 },
      note: 'hello'
    });
    assert.equal('secret' in ok.values, false);
    assert.equal('untouched' in ok.values, false);
  });

  it('reports validation errors for invalid values and handles null inputs', () => {
    assert.deepEqual(coerceExposedOverrides(null, {}), { values: {}, errors: [] });

    const vars = {
      i: { type: 'int', exposed: true },
      iBig: { type: 'integer', exposed: true },
      f: { type: 'double', exposed: true },
      fEmpty: { type: 'number', exposed: true },
      b: { type: 'bool', exposed: true },
      j: { type: 'json', exposed: true },
      jEmpty: { type: 'json', exposed: true },
      s: { type: 'string', exposed: true, required: true }
    };
    const bad = coerceExposedOverrides(vars, {
      i: '3.5',
      iBig: '99999999999999999999999',
      f: 'Infinity',
      fEmpty: ' ',
      b: 'maybe',
      j: '{bad',
      jEmpty: '',
      s: '   '
    });
    assert.equal(bad.errors.length, 8);
    assert.deepEqual(bad.values, {});
  });
});

describe('deriveSafetyAlert', () => {
  it('detects all safety supervisor and runner alert causes plus live game fallbacks', () => {
    assert.equal(deriveSafetyAlert({ status: 'idle' }), null);
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: GM chat message detected' }).kind, 'gm-chat');
    assert.equal(deriveSafetyAlert({ status: 'aborted', statusReason: 'Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)' }).kind, 'emergency-stop');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Watchdog: possible stuck loop on Wait' }).kind, 'watchdog');
    assert.equal(deriveSafetyAlert({ status: 'aborted', statusReason: 'Safety Supervisor: player logged out' }).kind, 'logout');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: player unconscious' }).kind, 'death');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: incoming Tell received' }).kind, 'tell');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: Duty Finder ready (ContentsFinderConfirm)' }).kind, 'duty-pop');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: cutscene started' }).kind, 'cutscene');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety Supervisor: zone changed (130 -> 132)' }).kind, 'zone-change');
    assert.equal(deriveSafetyAlert({ status: 'faulted', statusReason: 'Node failed' }).kind, 'fault');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'Safety pause requested' }).kind, 'safety-pause');

    assert.equal(deriveSafetyAlert({ status: 'running' }, { isDead: true }).kind, 'death');
    assert.equal(deriveSafetyAlert({ status: 'running' }, { isDutyPopped: true }).kind, 'duty-pop');
    assert.equal(deriveSafetyAlert({ status: 'running' }, { isInCutscene: true }).kind, 'cutscene');
    assert.equal(deriveSafetyAlert({ status: 'idle' }, { isDead: true }), null);
  });
});

describe('filterRemoteLogs', () => {
  const logs = [
    { level: 'DEBUG', nodeId: 'n1', message: 'Trace tick' },
    { level: 'INFO', nodeId: 'n2', message: 'Started loop' },
    { level: 'WARN', nodeId: 'n3', message: 'Slow frame' },
    { level: 'ERROR', nodeId: 'n4', message: 'NPC missing' }
  ];

  it('filters by minimum severity threshold and case-insensitive search query', () => {
    assert.deepEqual(filterRemoteLogs(null), []);
    assert.equal(filterRemoteLogs(logs, { level: 'all' }).length, 4);
    assert.equal(filterRemoteLogs(logs, { level: 'debug' }).length, 4);
    assert.equal(filterRemoteLogs(logs, { level: 'info' }).length, 3);
    assert.equal(filterRemoteLogs(logs, { level: 'warn' }).length, 2);
    assert.equal(filterRemoteLogs(logs, { level: 'error' }).length, 1);
    assert.equal(filterRemoteLogs(logs, { level: 'unknown' }).length, 4);
    assert.deepEqual(filterRemoteLogs(logs, { query: 'n3' }).map((l) => l.nodeId), ['n3']);
    assert.deepEqual(filterRemoteLogs(logs, { level: 'warn', query: 'npc' }).map((l) => l.nodeId), ['n4']);
    assert.equal(filterRemoteLogs([null, { message: 'ok' }], { level: 'info' }).length, 1);
  });
});

describe('formatRelativeTime, formatDurationMs, and formatValuePreview', () => {
  it('formats relative timestamps across all buckets', () => {
    const now = Date.parse('2027-01-02T12:00:00Z');
    assert.equal(formatRelativeTime(null, now), '—');
    assert.equal(formatRelativeTime('invalid', now), '—');
    assert.equal(formatRelativeTime(now - 2000, now), 'just now');
    assert.equal(formatRelativeTime(now - 32000, now), '32s ago');
    assert.equal(formatRelativeTime(now - 5 * 60000, now), '5m ago');
    assert.equal(formatRelativeTime(now - 3 * 3600000, now), '3h ago');
    assert.equal(formatRelativeTime(now - 4 * 86400000, now), '4d ago');
    assert.equal(formatRelativeTime(Date.parse('2026-12-01T00:00:00Z'), now), '2026-12-01');
  });

  it('formats durations cleanly across ms, s, m, and h ranges', () => {
    assert.equal(formatDurationMs(-5), '0ms');
    assert.equal(formatDurationMs(NaN), '0ms');
    assert.equal(formatDurationMs(249.6), '250ms');
    assert.equal(formatDurationMs(2340), '2.3s');
    assert.equal(formatDurationMs(14400), '14s');
    assert.equal(formatDurationMs(125000), '2m 05s');
    assert.equal(formatDurationMs(3900000), '1h 05m');
  });

  it('formats value previews safely with truncation and circular objects', () => {
    assert.equal(formatValuePreview(null), 'null');
    assert.equal(formatValuePreview(123), '123');
    assert.equal(formatValuePreview('exact', 5), 'exact');
    assert.equal(formatValuePreview({ a: 1 }), '{"a":1}');
    assert.equal(formatValuePreview('abcdefghij', 5), 'abcd…');
    assert.equal(formatValuePreview('abc', 1), 'a…');
    const circ = {};
    circ.self = circ;
    assert.equal(formatValuePreview(circ), '[object Object]');
  });
});

describe('additional branch edge cases', () => {
  it('covers fallback branches in auth, prefs, timeline, overrides, alerts, and logs', () => {
    // Empty auth param is still stripped from URL and falls back to none.
    let stripped = '';
    const emptyAuth = extractRemoteAuthParams({
      search: '?token=',
      pathname: '/remote',
      hash: '',
      host: '',
      storage: null,
      replaceUrl: (u) => { stripped = u; }
    });
    assert.equal(stripped, '/remote');
    assert.equal(emptyAuth.mode, 'none');

    // normalizeRemotePrefs with non-array pinnedWorkflowIds and non-string enum.
    assert.deepEqual(normalizeRemotePrefs({ theme: 42, pinnedWorkflowIds: 'nope' }), defaultRemotePrefs());
    assert.equal(saveRemotePrefs(null, 'h', { theme: 'dark' }).theme, 'dark');

    // formatI18nText with non-object strings and missing args.
    assert.equal(formatI18nText(null, 'k', 'fb', null), 'fb');
    assert.equal(formatI18nText({ k: 'val' }, 'k', 'fb', []), 'val');

    // filterRemoteWorkflows with health='valid', missing optional fields, and null pinnedIds.
    const wfMinimal = [{ id: 'x' }, { id: 'y', name: 'Y', healthStatus: 'valid', errorCount: 0, warningCount: 0 }];
    assert.equal(filterRemoteWorkflows(wfMinimal, { health: 'valid', pinnedIds: null }).length, 2);
    assert.equal(filterRemoteWorkflows(wfMinimal, { query: 'y' }).length, 1);

    // buildStepTimeline trace fallbacks & live pin fallbacks.
    const traceOut = buildStepTimeline({
      status: 'running',
      activeNodeId: 't1',
      trace: [{ nodeId: 't1' }]
    });
    assert.equal(traceOut[0].seq, 1);
    assert.equal(traceOut[0].label, 't1');
    assert.equal(traceOut[0].status, 'ok');
    assert.equal(traceOut[0].isActive, true);

    const liveOut = buildStepTimeline({
      status: 'paused',
      workflowId: 'root',
      activeNodeId: 'n1',
      nodePins: {
        n1: { outputs: null, status: '', elapsedMs: null },
        empty: null
      },
      callStack: [
        { workflowId: 'root', depth: 0, activeNodeId: 'n1' },
        null,
        { workflowId: 'child', nodePins: { c1: { nodeId: 'c1', status: 'error', errorCode: 'E1', errorMessage: 'boom', outputs: { ok: false } } } }
      ]
    });
    assert.equal(liveOut[0].status, 'paused');
    assert.equal(liveOut[1].status, 'paused');
    assert.equal(liveOut[2].errorCode, 'E1');

    // Live single-frame completed run with pin fallback.
    const singleOut = buildStepTimeline({
      status: 'completed',
      nodePins: { only: { status: 'ok', elapsedMs: 12, outputs: {} } }
    });
    assert.equal(singleOut[0].isActive, false);
    assert.equal(singleOut[0].label, 'only');

    // coerceExposedOverrides numeric inputs, false/no/true/1 bools, null string, and invalid float.
    const res = coerceExposedOverrides(
      {
        skipNull: null,
        nInt: { type: 'int', exposed: true },
        nFloat: { type: 'float', exposed: true },
        badFloat: { type: 'float', exposed: true },
        bTrue: { type: 'bool', exposed: true },
        bFalse: { type: 'bool', exposed: true },
        sNull: { type: 'string', exposed: true },
        sUndef: { type: 'string', exposed: true }
      },
      {
        nInt: 7,
        nFloat: 2.5,
        badFloat: 'abc',
        bTrue: '1',
        bFalse: 'no',
        sNull: null,
        sUndef: undefined
      }
    );
    assert.equal(res.values.nInt, 7);
    assert.equal(res.values.nFloat, 2.5);
    assert.equal(res.values.bTrue, true);
    assert.equal(res.values.bFalse, false);
    assert.equal(res.values.sNull, '');
    assert.equal(res.values.sUndef, '');
    assert.equal(res.errors.length, 1);

    // deriveSafetyAlert fault without reason & non-safety pause returning null.
    assert.equal(deriveSafetyAlert({ status: 'faulted' }).message, 'Execution halted due to an unhandled node error.');
    assert.equal(deriveSafetyAlert({ status: 'paused', statusReason: 'User clicked Pause' }), null);
    assert.equal(deriveSafetyAlert({ status: 'paused' }, null), null);

    // filterRemoteLogs unknown level falls back to INFO rank.
    assert.equal(filterRemoteLogs([{ level: 'CUSTOM', message: 'hi' }], { level: 'info' }).length, 1);
    assert.equal(filterRemoteLogs([{ level: 'CUSTOM', message: 'hi' }], { level: 'error' }).length, 0);
  });
});
