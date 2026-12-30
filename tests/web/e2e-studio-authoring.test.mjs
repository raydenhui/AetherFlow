import assert from 'node:assert/strict';
import test from 'node:test';
import {
  GraphStore,
  MIN_STUCK_WATCHDOG_THRESHOLD,
  MAX_STUCK_WATCHDOG_THRESHOLD,
  VALID_TRIGGER_KINDS,
  VALID_CONFLICT_POLICIES,
  normalizeVarDirection,
  getLoopClearanceY,
  getRecommendedCompletionPreset,
  parseBindingsText,
  classifyContractBinding,
  formatContractBinding,
  normalizeLocaleKey,
  parseLocalePatterns,
  parseConfigValue,
  inferGhostPorts,
  computeFitView,
  formatEvalPreview,
  canOfferExtractSubWorkflow,
  isValidVariableName,
  isBundleShareCode,
  computeSelectionBounds
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import {
  StudioWsClient,
  extractAndSanitizeSessionToken
} from '../../src/AetherFlow.Plugin/Resources/Web/ws-client.js';
import {
  normalizeLogEntry,
  filterLogEntries,
  formatLogsForClipboard
} from '../../src/AetherFlow.Plugin/Resources/Web/studio-helpers.js';
import {
  createFakeSocketHarness,
  createFakeStorage,
  createFakeTimers,
  createMulberry32,
  createSeedWorkflow
} from './e2e-helpers.mjs';

const SIMPLE_SCHEMA = {
  typeId: 'core.log',
  displayName: 'Log',
  category: 'Core',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: [{ key: 'message', fieldType: 'string', defaultValue: '' }]
};

const SCHEMA_MAP = new Map([
  ['core.start', {
    typeId: 'core.start',
    execInputs: [],
    execOutputs: [{ id: 'exec.out', label: 'Out' }],
    parameters: []
  }],
  ['core.log', SIMPLE_SCHEMA]
]);

// E2E-D8-T1-01 (#90, B2)
test('E2E-D8-T1-01: round-trip drag, multi-node drag, and coalesced edit revert notify dirty=false', () => {
  const store = new GraphStore();
  store.load(createSeedWorkflow());
  assert.equal(store.isDirty, false);

  const notifications = [];
  store.subscribe((_wf, kind) => {
    notifications.push({ kind, isDirty: store.isDirty });
  });

  // 1. Single-node drag away -> back to exact origin -> commitSnapshot()
  store.moveNode('n_log', 520, 260, false);
  assert.equal(store.isDirty, true);
  store.moveNode('n_log', 300, 120, false);
  store.commitSnapshot();
  assert.equal(store.isDirty, false);
  assert.equal(notifications.at(-1)?.isDirty, false);

  // 2. Multi-node drag away -> back -> commitSnapshot()
  const beforeLen = notifications.length;
  store.moveNodes({ n_start: { x: 140, y: 220 }, n_log: { x: 400, y: 220 } }, false);
  assert.equal(store.isDirty, true);
  store.moveNodes({ n_start: { x: 40, y: 120 }, n_log: { x: 300, y: 120 } }, false);
  store.commitSnapshot();
  assert.equal(store.isDirty, false);
  assert.ok(notifications.length > beforeLen);
  assert.equal(notifications.at(-1)?.isDirty, false);

  // 3. Coalesced text edit away -> back to original -> commitSnapshot()
  const beforeCoalesce = notifications.length;
  store.updateNode('n_log', { label: 'Temp Label' }, { recordHistory: false, coalesceKey: 'label:n_log' });
  assert.equal(store.isDirty, true);
  store.updateNode('n_log', { label: 'Log Count' }, { recordHistory: false, coalesceKey: 'label:n_log' });
  store.commitSnapshot();
  assert.equal(store.isDirty, false);
  assert.ok(notifications.length > beforeCoalesce);
  assert.equal(notifications.at(-1)?.isDirty, false);
});

// E2E-D8-T1-03 (#115)
test('E2E-D8-T1-03: 500-step Mulberry32 property fuzz and 7 previously unreferenced exports', () => {
  // Direct checks for all 7 previously unreferenced exports/methods
  const emptyStore = new GraphStore();
  assert.equal(emptyStore.getSnapshot(), null);
  emptyStore.load(createSeedWorkflow());
  const snap = emptyStore.getSnapshot();
  assert.ok(snap);
  snap.name = 'Mutated Copy';
  assert.equal(emptyStore.workflow.name, 'E2E Seed Workflow');

  assert.equal(normalizeVarDirection('INPUT'), 'input');
  assert.equal(normalizeVarDirection('bogus'), 'local');
  assert.equal(MIN_STUCK_WATCHDOG_THRESHOLD, 5);
  assert.equal(MAX_STUCK_WATCHDOG_THRESHOLD, 100);
  assert.deepEqual(VALID_TRIGGER_KINDS, ['gameState', 'interval', 'chat', 'hotkey']);
  assert.deepEqual(VALID_CONFLICT_POLICIES, ['skip', 'queueOne', 'preempt']);

  const wf = createSeedWorkflow();
  const topY = getLoopClearanceY({ x: 300, y: 120 }, { x: 40, y: 120 }, wf, 'top');
  const bottomY = getLoopClearanceY({ x: 300, y: 120 }, { x: 40, y: 120 }, wf, 'bottom');
  assert.ok(Number.isFinite(topY) && topY < 120);
  assert.ok(Number.isFinite(bottomY) && bottomY > 120);

  // 500-step seeded property fuzz across newer mutators + undo/redo byte equality
  const rand = createMulberry32(0x5eed115);
  const store = new GraphStore({ maxHistory: 600 });
  store.load(createSeedWorkflow());
  const initialJson = JSON.stringify(store.workflow);

  for (let step = 0; step < 500; step += 1) {
    const op = Math.floor(rand() * 12);
    const cur = store.workflow;
    const nodes = cur.nodes || [];
    const edges = cur.edges || [];
    const anns = cur.annotations || [];
    const trigs = cur.triggers || [];

    if (op === 0 && edges.length > 0) {
      const edge = edges[Math.floor(rand() * edges.length)];
      store.insertNodeOnEdge(edge.id, SIMPLE_SCHEMA, { x: 200 + step, y: 160 });
    } else if (op === 1 && nodes.length > 0) {
      const src = nodes[Math.floor(rand() * nodes.length)];
      store.addAndConnectNode(SIMPLE_SCHEMA, { nodeId: src.id, portId: 'exec.out', direction: 'out' }, SCHEMA_MAP);
    } else if (op === 2 && nodes.length > 0) {
      const picks = {};
      for (const n of nodes.slice(0, Math.min(2, nodes.length))) {
        picks[n.id] = { x: Math.round(rand() * 600), y: Math.round(rand() * 400) };
      }
      store.moveNodes(picks, true);
    } else if (op === 3 && nodes.length > 2) {
      const target = nodes.find((n) => n.type !== 'core.start');
      if (target) store.deleteNodes([target.id]);
    } else if (op === 4 && nodes.length > 1) {
      const target = nodes.find((n) => n.type !== 'core.start');
      if (target) store.disconnectNodes([target.id]);
    } else if (op === 5 && nodes.length >= 2) {
      store.alignNodes(nodes.slice(0, 2).map((n) => n.id), 'top');
    } else if (op === 6 && nodes.length > 1) {
      const target = nodes.find((n) => n.type !== 'core.start');
      if (target) store.setNodesDisabled([target.id], rand() > 0.5);
    } else if (op === 7) {
      store.addAnnotation({ kind: 'note', title: `N${step}`, position: { x: step, y: 20 }, width: 180, height: 80 });
    } else if (op === 8 && anns.length > 0) {
      const ann = anns[Math.floor(rand() * anns.length)];
      store.moveAnnotationWithNodes(ann.id, ann.position.x + 10, ann.position.y + 5, [], true);
    } else if (op === 9) {
      store.addTrigger({ kind: 'hotkey', hotkey: 'Ctrl+Alt+F', enabled: false });
    } else if (op === 10 && trigs.length > 0) {
      const tr = trigs[Math.floor(rand() * trigs.length)];
      store.updateTrigger(tr.id, { enabled: rand() > 0.5 });
    } else if (op === 11 && trigs.length > 0) {
      const tr = trigs[Math.floor(rand() * trigs.length)];
      store.removeTrigger(tr.id);
    }

    const latest = store.workflow;
    assert.equal(new Set(latest.nodes.map((n) => n.id)).size, latest.nodes.length, `Duplicate node ID at step ${step}`);
    assert.equal(new Set(latest.edges.map((e) => e.id)).size, latest.edges.length, `Duplicate edge ID at step ${step}`);
    assert.equal(new Set((latest.annotations || []).map((a) => a.id)).size, (latest.annotations || []).length, `Duplicate annotation ID at step ${step}`);
    assert.equal(new Set((latest.triggers || []).map((t) => t.id)).size, (latest.triggers || []).length, `Duplicate trigger ID at step ${step}`);
  }

  let undoCount = 0;
  while (store.undo()) undoCount += 1;
  assert.ok(undoCount > 0);
  const afterUndoJson = JSON.stringify(store.workflow);
  assert.equal(afterUndoJson, initialJson);

  let redoCount = 0;
  while (store.redo()) redoCount += 1;
  assert.equal(redoCount, undoCount);
});

// E2E-D8-T2-06 (#106, B3)
test('E2E-D8-T2-06: flushing coalesced text edit before drag keeps 1-edit + 1-drag undo entries', () => {
  const store = new GraphStore();
  store.load(createSeedWorkflow());

  // Coalesced text edit followed by flush (B3) before node drag
  store.updateNode('n_log', { label: 'Edited Log' }, { recordHistory: false, coalesceKey: 'label:n_log' });
  store.commitSnapshot();

  store.moveNode('n_log', 460, 200, true);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').position.x, 460);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').label, 'Edited Log');

  // Undo 1 reverts ONLY the drag
  assert.equal(store.undo(), true);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').position.x, 300);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').label, 'Edited Log');

  // Undo 2 reverts ONLY the text edit
  assert.equal(store.undo(), true);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').label, 'Log Count');
  assert.equal(store.isDirty, false);
});

// E2E-D8-T3-01 (#106)
test('E2E-D8-T3-01: variable guards reject prototype pollution and whitespace keys', () => {
  const store = new GraphStore();
  store.load(createSeedWorkflow());

  for (const bad of ['__proto__', 'constructor', 'prototype', '', '   ', 'has space']) {
    assert.equal(isValidVariableName(bad), false, `Expected invalid variable name: ${JSON.stringify(bad)}`);
    assert.equal(store.addVariable(bad, { type: 'string', default: 'x' }), false);
  }
  assert.equal(Object.prototype.polluted, undefined);
  assert.equal(store.workflow.variables.__proto__, Object.prototype);
  assert.equal(Object.hasOwn(store.workflow.variables, 'constructor'), false);
  assert.equal(Object.hasOwn(store.workflow.variables, 'prototype'), false);

  // Atomic saveVariable rejects invalid target names while preserving existing variable
  assert.equal(store.saveVariable('count', '__proto__', { type: 'int', default: 9 }), false);
  assert.equal(store.workflow.variables.count.default, 3);
});

// Tier 5 coverage hardening for uncovered pure helper branches in graph-store.js
test('Tier5: graph-store pure helper edge branches for >=95% line and >=76% branch coverage', () => {
  assert.equal(getRecommendedCompletionPreset('unknown.type').preset, 'notOccupied');
  assert.equal(parseBindingsText({ a: '1', b: '{{ vars.x }}', c: 42, d: null }).a, '"1"');
  assert.equal(parseBindingsText('{invalid json, fallback').fallback, undefined);
  assert.equal(parseBindingsText('k1=v1, k2=v2').k1, 'v1');
  assert.equal(parseBindingsText('k={"nested":1}').k, '{"nested":1}');
  assert.equal(parseBindingsText('{ "x": 1, "y": "hi", "z": "{{ vars.k }}" }').x, '1');

  assert.equal(classifyContractBinding('123', 'int').mode, 'fixed');
  assert.equal(classifyContractBinding('vars.n', 'int').mode, 'expression');
  assert.equal(classifyContractBinding('3.5', 'float').mode, 'fixed');
  assert.equal(classifyContractBinding('vars.f', 'float').mode, 'expression');
  assert.equal(classifyContractBinding('true', 'bool').mode, 'fixed');
  assert.equal(classifyContractBinding('vars.b', 'bool').mode, 'expression');
  assert.equal(classifyContractBinding('{"a":1}', 'json').mode, 'fixed');
  assert.equal(classifyContractBinding('{bad}', 'json').mode, 'expression');
  assert.equal(classifyContractBinding('raw', 'json').mode, 'expression');
  assert.equal(classifyContractBinding("'hello'", 'string').mode, 'fixed');
  assert.equal(classifyContractBinding('"{bad', 'string').mode, 'expression');
  assert.equal(classifyContractBinding('foo', 'custom').mode, 'expression');

  assert.equal(formatContractBinding('3.14', 'fixed', 'float'), '3.14');
  assert.equal(formatContractBinding('nan', 'fixed', 'float'), 'nan');
  assert.equal(formatContractBinding('x', 'fixed', 'custom'), 'x');
  assert.equal(formatContractBinding('true', 'fixed', 'bool'), 'true');
  assert.equal(formatContractBinding('12', 'fixed', 'int'), '12');
  assert.equal(formatContractBinding('', 'fixed', 'int'), '');
  assert.equal(formatContractBinding('   ', 'fixed', 'int'), '');

  assert.equal(normalizeLocaleKey('de-DE'), 'de');
  assert.equal(normalizeLocaleKey('french'), 'fr');
  assert.equal(normalizeLocaleKey('ko-KR'), 'ko-KR');
  assert.equal(normalizeLocaleKey('zh-TW'), 'zh-TW');
  assert.equal(normalizeLocaleKey('zh-CN'), 'zh-CN');
  assert.deepEqual(parseLocalePatterns('{"en":"Yes","de":"Ja"}'), { en: 'Yes', de: 'Ja' });
  assert.deepEqual(parseLocalePatterns('{broken\nen=Accept\n# comment\ninvalidline'), { en: 'Accept' });

  assert.equal(parseConfigValue('notnum', 'int'), 'notnum');
  assert.equal(parseConfigValue({}, 'int') !== null, true);
  assert.equal(parseConfigValue('3.25', 'float'), 3.25);
  assert.equal(parseConfigValue('bad', 'float'), 'bad');
  assert.equal(parseConfigValue({}, 'float') !== null, true);
  assert.equal(parseConfigValue('raw', 'unknown'), 'raw');

  const fallbackPorts = inferGhostPorts(null, []);
  assert.equal(fallbackPorts.execInputs[0].id, 'exec.in');
  assert.equal(fallbackPorts.execOutputs[0].id, 'exec.out');

  const wf = createSeedWorkflow({
    annotations: [
      { id: 'a1', kind: 'note', position: { x: 10, y: 10 }, width: 120, height: 60 },
      null
    ]
  });
  const fit = computeFitView(wf.nodes, 1280, 720, 60, wf.annotations);
  assert.ok(fit.zoom > 0);
  const fitOnlyAnns = computeFitView([], 1280, 720, 60, wf.annotations);
  assert.ok(fitOnlyAnns.zoom > 0);
  assert.equal(computeSelectionBounds(wf.nodes, ['n_start', 'n_log']).width > 0, true);

  const circular = {};
  circular.self = circular;
  assert.equal(formatEvalPreview({ ok: true, value: 'hi', valueType: 'string' }).ok, true);
  assert.equal(formatEvalPreview({ ok: true, value: { a: 'x'.repeat(80) }, valueType: 'json' }).ok, true);
  assert.equal(formatEvalPreview({ ok: true, value: circular, valueType: 'json' }).ok, true);
  assert.equal(formatEvalPreview({ ok: true, value: null, valueType: 'null' }).text, '-> null (null)');
  assert.equal(canOfferExtractSubWorkflow(null, []).ok, false);

  // Also exercise variable coercion fallback paths via GraphStore.addVariable
  const store = new GraphStore();
  store.load(createSeedWorkflow());
  assert.equal(store.addVariable('iBad', { type: 'int', default: 'abc', exposed: false, label: '' }), true);
  assert.equal(store.workflow.variables.iBad.default, 0);
  assert.equal(store.addVariable('fBad', { type: 'float', default: 'abc', exposed: false, label: '' }), true);
  assert.equal(store.workflow.variables.fBad.default, 0);
  assert.equal(store.addVariable('jObj', { type: 'json', default: circular, exposed: false, label: '' }), true);
  assert.deepEqual(store.workflow.variables.jObj.default, {});
  assert.equal(store.addVariable('jBad', { type: 'json', default: '{broken', exposed: false, label: '' }), true);
  assert.deepEqual(store.workflow.variables.jBad.default, {});
  assert.equal(store.addVariable('jNull', { type: 'json', default: null, exposed: false, label: '' }), true);
  assert.deepEqual(store.workflow.variables.jNull.default, {});
  assert.equal(store.addVariable('bNum', { type: 'bool', default: 1, exposed: false, label: '' }), true);
  assert.equal(store.workflow.variables.bNum.default, true);
  assert.equal(store.addVariable('sNull', { type: 'string', default: null, exposed: false, label: '' }), true);
  assert.equal(store.workflow.variables.sNull.default, '');
});

// E2E-T4-10 (Cross-Module Pure JS Journey)
test('E2E-T4-10: full pure JS Studio authoring, reconnect, B2/B3, share-code, log burst, and fuzz journey', async () => {
  const storage = createFakeStorage();
  const token = extractAndSanitizeSessionToken({
    search: '?token=sess123&view=canvas',
    pathname: '/',
    hash: '#top',
    host: '127.0.0.1:38412',
    storage
  });
  assert.equal(token, 'sess123');

  const timers = createFakeTimers();
  const wsHarness = createFakeSocketHarness();
  const client = new StudioWsClient({
    url: `ws://127.0.0.1:38412/ws?token=${token}`,
    createSocket: wsHarness.createSocket,
    setTimeoutFn: timers.setTimeoutFn,
    clearTimeoutFn: timers.clearTimeoutFn
  });

  client.connect();
  for (let i = 0; i < 3; i += 1) {
    wsHarness.latest().drop();
    if (i < 2) timers.runNext();
  }
  assert.equal(client.isLikelyExpiredSession, true);

  client.reconnectNow();
  wsHarness.latest().open();
  assert.equal(client.isLikelyExpiredSession, false);
  const rpcPromise = client.rpc('game.status');
  const sent = wsHarness.latest().sent.at(-1);
  wsHarness.latest().receive({ id: sent.id, ok: true, result: { isLoggedIn: true } });
  assert.equal((await rpcPromise).isLoggedIn, true);
  client.dispose();

  const store = new GraphStore();
  store.load(createSeedWorkflow());
  const dirtyEvents = [];
  store.subscribe(() => dirtyEvents.push(store.isDirty));
  store.moveNode('n_log', 500, 120, false);
  store.moveNode('n_log', 300, 120, false);
  store.commitSnapshot();
  assert.equal(dirtyEvents.at(-1), false);

  store.updateNode('n_log', { label: 'Before Drag' }, { recordHistory: false, coalesceKey: 'label:n_log' });
  store.commitSnapshot();
  store.moveNode('n_log', 410, 190, true);
  assert.equal(store.undo(), true);
  assert.equal(store.workflow.nodes.find((n) => n.id === 'n_log').label, 'Before Drag');

  assert.equal(isBundleShareCode('AF1B:abcdefghijkl'), true);
  const logs = Array.from({ length: 20 }, (_, i) =>
    normalizeLogEntry({ level: i % 2 === 0 ? 'WARN' : 'INFO', message: `entry-${i}` }));
  assert.equal(filterLogEntries(logs, 'warn', 'entry-').length, 10);
  assert.ok(formatLogsForClipboard(logs.slice(0, 2)).includes('entry-0'));
});
