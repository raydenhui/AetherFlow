import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_STUDIO_SETTINGS,
  GraphStore,
  buildRoundedOrthogonalPath,
  computeBackEdgeIds,
  computeEdgeGeometry,
  computeInsertNodePlacement,
  computeTidyLayout,
  filterAndSortWorkflows,
  formatRelativeTime,
  getInlineInsertPorts,
  isEdgePinnedAbove,
  isInlineInsertableSchema,
  mergeValidationIssues,
  normalizeSettings,
  slugifyWorkflowId
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

const LOG_SCHEMA = {
  typeId: 'core.log',
  displayName: 'Log Message',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: [{ key: 'level', defaultValue: 'INFO' }, { key: 'message', defaultValue: 'Hi' }]
};

const DELAY_SCHEMA = {
  typeId: 'core.delay',
  displayName: 'Delay',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: [{ key: 'durationMs', defaultValue: 300 }]
};

const WHILE_SCHEMA = {
  typeId: 'core.while',
  displayName: 'While Loop',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.body', label: 'Body' }, { id: 'exec.done', label: 'Done' }],
  parameters: [{ key: 'condition', defaultValue: 'true' }, { key: 'maxIterations', defaultValue: 10 }]
};

const START_SCHEMA = {
  typeId: 'core.start',
  displayName: 'Start',
  execInputs: [],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: []
};

function mulberry32(seed) {
  let a = seed >>> 0;
  return () => {
    a |= 0;
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function makeLoopWorkflow() {
  return {
    schemaVersion: 1,
    id: 'loop-wf',
    name: 'Loop Workflow',
    description: 'Loop test',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 160 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_while', type: 'core.while', label: 'While', position: { x: 320, y: 150 }, config: { condition: 'true', maxIterations: 5 }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_body', type: 'core.log', label: 'Body', position: { x: 680, y: 60 }, config: { message: 'loop' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_done', type: 'core.log', label: 'Done', position: { x: 680, y: 340 }, config: { message: 'done' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_while', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n_while', fromPort: 'exec.body', toNode: 'n_body', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n_body', fromPort: 'exec.out', toNode: 'n_while', toPort: 'exec.in' },
      { id: 'e4', fromNode: 'n_while', fromPort: 'exec.done', toNode: 'n_done', toPort: 'exec.in' }
    ]
  };
}

// --- GraphStore wire & workflow mutation tests ---

test('getEdge and updateEdge customize style, color, label, aboveNodes, and support undo/redo', () => {
  const store = new GraphStore(makeLoopWorkflow());
  assert.ok(store.getEdge('e3'));
  assert.equal(store.getEdge('missing'), null);

  store.updateEdge('e3', { routing: 'step', loopSide: 'bottom', aboveNodes: true, color: '#8b5cf6', label: 'Next' });
  const ed = store.getEdge('e3');
  assert.equal(ed.routing, 'step');
  assert.equal(ed.loopSide, 'bottom');
  assert.equal(ed.aboveNodes, true);
  assert.equal(ed.color, '#8b5cf6');
  assert.equal(ed.label, 'Next');
  assert.equal(store.undoCount, 1);

  // Clearing optional fields deletes keys cleanly
  store.updateEdge('e3', { color: null, label: '' });
  assert.equal(Object.prototype.hasOwnProperty.call(store.getEdge('e3'), 'color'), false);
  assert.equal(Object.prototype.hasOwnProperty.call(store.getEdge('e3'), 'label'), false);

  store.undo();
  assert.equal(store.getEdge('e3').label, 'Next');
  store.undo();
  assert.equal(store.getEdge('e3').routing, undefined);
});

test('updateEdge prevents overwriting structural edge fields (id, fromNode, toNode)', () => {
  const store = new GraphStore(makeLoopWorkflow());
  store.updateEdge('e1', { id: 'hacked', fromNode: 'n_done', toNode: 'n_start', routing: 'straight' });
  const e1 = store.getEdge('e1');
  assert.equal(e1.id, 'e1');
  assert.equal(e1.fromNode, 'n_start');
  assert.equal(e1.toNode, 'n_while');
  assert.equal(e1.routing, 'straight');
});

test('updateEdge with recordHistory=false batches bend drag into single commitSnapshot', () => {
  const store = new GraphStore(makeLoopWorkflow());
  store.updateEdge('e3', { bend: { x: 400, y: 20 } }, false);
  store.updateEdge('e3', { bend: { x: 420, y: 10 } }, false);
  store.updateEdge('e3', { bend: { x: 450, y: -15 } }, false);
  assert.equal(store.undoCount, 0);

  assert.equal(store.commitSnapshot(), true);
  assert.equal(store.undoCount, 1);
  assert.deepEqual(store.getEdge('e3').bend, { x: 450, y: -15 });

  store.undo();
  assert.equal(store.getEdge('e3').bend, undefined);
});

test('disconnectNode removes all incident edges and supports undo', () => {
  const store = new GraphStore(makeLoopWorkflow());
  assert.equal(store.disconnectNode('n_while'), true);
  assert.equal(store.workflow.edges.length, 0);
  assert.equal(store.disconnectNode('n_while'), false);

  store.undo();
  assert.equal(store.workflow.edges.length, 4);
});

test('insertNodeOnEdge splits edge into two connected edges and restores cleanly on undo', () => {
  const store = new GraphStore(makeLoopWorkflow());
  const inserted = store.insertNodeOnEdge('e1', DELAY_SCHEMA, { x: 180, y: 150 });
  assert.ok(inserted);
  assert.equal(inserted.type, 'core.delay');
  assert.equal(store.getEdge('e1'), null);
  assert.ok(store.workflow.edges.some(e => e.fromNode === 'n_start' && e.toNode === inserted.id));
  assert.ok(store.workflow.edges.some(e => e.fromNode === inserted.id && e.toNode === 'n_while'));

  store.undo();
  assert.ok(store.getEdge('e1'));
  assert.equal(store.getNode(inserted.id), null);
});

test('insertNodeOnEdge rejects core.start or missing edge IDs', () => {
  const store = new GraphStore(makeLoopWorkflow());
  assert.equal(store.insertNodeOnEdge('e1', START_SCHEMA, { x: 100, y: 100 }), null);
  assert.equal(store.insertNodeOnEdge('missing', DELAY_SCHEMA, { x: 100, y: 100 }), null);
  assert.equal(store.undoCount, 0);
});

test('renameWorkflow and updateWorkflowMeta record undoable edits', () => {
  const store = new GraphStore(makeLoopWorkflow());
  assert.equal(store.renameWorkflow('Renamed Loop'), true);
  assert.equal(store.workflow.name, 'Renamed Loop');
  assert.equal(store.renameWorkflow('Renamed Loop'), false);
  assert.equal(store.renameWorkflow('   '), false);

  assert.equal(store.updateWorkflowMeta({ description: 'Updated desc' }), true);
  assert.equal(store.workflow.description, 'Updated desc');

  store.undo();
  assert.equal(store.workflow.description, 'Loop test');
  store.undo();
  assert.equal(store.workflow.name, 'Loop Workflow');
});

test('applyAutoLayout moves nodes, clears stale bends, and undoes as one step', () => {
  const store = new GraphStore(makeLoopWorkflow());
  store.updateEdge('e3', { bend: { x: 400, y: 20 } });
  const positions = new Map([
    ['n_start', { x: 56, y: 100 }],
    ['n_while', { x: 400, y: 100 }],
    ['n_body', { x: 780, y: 80 }],
    ['n_done', { x: 780, y: 360 }]
  ]);

  assert.equal(store.applyAutoLayout(positions, true), true);
  assert.deepEqual(store.getNode('n_while').position, { x: 400, y: 100 });
  assert.equal(store.getEdge('e3').bend, undefined);

  store.undo();
  assert.deepEqual(store.getEdge('e3').bend, { x: 400, y: 20 });
});

// --- Back-edge detection tests ---

test('computeBackEdgeIds identifies loop back-edge and excludes DAG diamond merges', () => {
  const loopIds = computeBackEdgeIds(makeLoopWorkflow());
  assert.deepEqual(Array.from(loopIds), ['e3']);

  const diamond = {
    nodes: [
      { id: 's', type: 'core.start' },
      { id: 'a', type: 'core.if' },
      { id: 'b', type: 'core.log' },
      { id: 'c', type: 'core.log' },
      { id: 'join', type: 'core.log' }
    ],
    edges: [
      { id: 'e1', fromNode: 's', fromPort: 'exec.out', toNode: 'a', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'a', fromPort: 'exec.true', toNode: 'b', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'a', fromPort: 'exec.false', toNode: 'c', toPort: 'exec.in' },
      { id: 'e4', fromNode: 'b', fromPort: 'exec.out', toNode: 'join', toPort: 'exec.in' },
      { id: 'e5', fromNode: 'c', fromPort: 'exec.out', toNode: 'join', toPort: 'exec.in' }
    ]
  };
  assert.equal(computeBackEdgeIds(diamond).size, 0);
});

test('computeBackEdgeIds detects cycles inside disconnected orphan components', () => {
  const wf = {
    nodes: [
      { id: 's', type: 'core.start' },
      { id: 'o1', type: 'core.log' },
      { id: 'o2', type: 'core.log' }
    ],
    edges: [
      { id: 'eo1', fromNode: 'o1', fromPort: 'exec.out', toNode: 'o2', toPort: 'exec.in' },
      { id: 'eo2', fromNode: 'o2', fromPort: 'exec.out', toNode: 'o1', toPort: 'exec.in' }
    ]
  };
  const back = computeBackEdgeIds(wf);
  assert.equal(back.size, 1);
  assert.ok(back.has('eo2'));
});

// --- Edge geometry & routing tests ---

test('computeEdgeGeometry handles bezier, step, straight, bends, and top/bottom loops', () => {
  const wf = makeLoopWorkflow();
  const a = { x: 250, y: 200 };
  const b = { x: 560, y: 260 };

  const bez = computeEdgeGeometry(a, b, wf.edges[0], wf, { defaultEdgeStyle: 'bezier' });
  assert.ok(bez.d.includes(' C '));
  assert.equal(bez.isLoopBack, false);

  const stp = computeEdgeGeometry(a, b, { ...wf.edges[0], routing: 'step' }, wf);
  assert.ok(stp.d.includes(' Q '));

  const str = computeEdgeGeometry(a, b, { ...wf.edges[0], routing: 'straight' }, wf);
  assert.ok(str.d.startsWith('M ') && str.d.includes(' L '));

  // Bezier custom bend passes through bend point accurately at t=0.5
  const bent = computeEdgeGeometry(a, b, { ...wf.edges[0], routing: 'bezier', bend: { x: 400, y: 90 } }, wf);
  assert.ok(Math.abs(bent.hx - 400) <= 2);
  assert.ok(Math.abs(bent.hy - 90) <= 2);

  // Loop back-edge top vs bottom clearance
  const loopTop = computeEdgeGeometry({ x: 960, y: 140 }, { x: 320, y: 200 }, { ...wf.edges[2], loopSide: 'top' }, wf);
  const loopBot = computeEdgeGeometry({ x: 960, y: 140 }, { x: 320, y: 200 }, { ...wf.edges[2], loopSide: 'bottom' }, wf);
  assert.equal(loopTop.isLoopBack, true);
  assert.equal(loopBot.isLoopBack, true);
  assert.ok(loopTop.hy < 60, `Expected top loop channel above nodes, got ${loopTop.hy}`);
  assert.ok(loopBot.hy > 340, `Expected bottom loop channel below nodes, got ${loopBot.hy}`);
});

test('isEdgePinnedAbove respects explicit true/false override and global loop default', () => {
  assert.equal(isEdgePinnedAbove({ aboveNodes: true }, false, false), true);
  assert.equal(isEdgePinnedAbove({ aboveNodes: false }, true, true), false);
  assert.equal(isEdgePinnedAbove({}, true, true), true);
  assert.equal(isEdgePinnedAbove({}, true, false), false);
  assert.equal(isEdgePinnedAbove({}, false, true), false);
});

test('buildRoundedOrthogonalPath handles degenerate and multi-corner polylines', () => {
  assert.equal(buildRoundedOrthogonalPath([]), '');
  assert.equal(buildRoundedOrthogonalPath([{ x: 0, y: 0 }]), '');
  const d = buildRoundedOrthogonalPath([
    { x: 0, y: 0 },
    { x: 100, y: 0 },
    { x: 100, y: 80 },
    { x: 200, y: 80 }
  ], 12);
  assert.ok(d.startsWith('M 0 0'));
  assert.ok(d.includes('Q 100 0'));
  assert.ok(d.includes('Q 100 80'));
  assert.ok(d.endsWith('L 200 80'));
});

// --- Collision-free Tidy layout tests ---

function assertZeroOverlaps(positions, dims, minPad = 0) {
  const ids = Array.from(positions.keys());
  for (let i = 0; i < ids.length; i++) {
    for (let j = i + 1; j < ids.length; j++) {
      const a = positions.get(ids[i]);
      const b = positions.get(ids[j]);
      const dA = dims.get(ids[i]);
      const dB = dims.get(ids[j]);
      const overlapX = a.x < b.x + dB.w + minPad && a.x + dA.w + minPad > b.x;
      const overlapY = a.y < b.y + dB.h + minPad && a.y + dA.h + minPad > b.y;
      assert.equal(overlapX && overlapY, false, `Nodes ${ids[i]} and ${ids[j]} overlapped`);
    }
  }
}

test('computeTidyLayout guarantees zero overlaps across 100 seeded random graphs with and without grid snap', () => {
  const rng = mulberry32(20260423);

  for (let trial = 0; trial < 100; trial++) {
    const count = 2 + Math.floor(rng() * 12);
    const nodes = [{ id: 'n_0', type: 'core.start', position: { x: 0, y: 0 } }];
    for (let i = 1; i < count; i++) {
      nodes.push({
        id: `n_${i}`,
        type: i % 3 === 0 ? 'core.while' : 'core.log',
        position: { x: Math.floor(rng() * 50), y: Math.floor(rng() * 50) }
      });
    }
    const edges = [];
    const usedOut = new Set();
    const edgeCount = Math.floor(rng() * count * 1.5);
    for (let e = 0; e < edgeCount; e++) {
      const from = nodes[Math.floor(rng() * count)];
      const to = nodes[Math.floor(rng() * count)];
      if (from.id === to.id || to.type === 'core.start') continue;
      const port = from.type === 'core.while' && rng() < 0.5 ? 'exec.body' : 'exec.out';
      const key = `${from.id}::${port}`;
      if (usedOut.has(key)) continue;
      usedOut.add(key);
      edges.push({ id: `e_${e}`, fromNode: from.id, fromPort: port, toNode: to.id, toPort: 'exec.in' });
    }

    const dims = new Map(nodes.map(n => [
      n.id,
      { w: n.type === 'core.start' ? 210 : 284, h: 120 + Math.floor(rng() * 140) }
    ]));
    const measure = n => dims.get(n.id);

    const posFree = computeTidyLayout({ nodes, edges }, measure, { snapToGrid: false });
    assert.equal(posFree.size, nodes.length);
    assertZeroOverlaps(posFree, dims, 24);

    const posSnap = computeTidyLayout({ nodes, edges }, measure, { snapToGrid: true });
    assert.equal(posSnap.size, nodes.length);
    for (const p of posSnap.values()) {
      assert.equal(p.x % 24, 0);
      assert.equal(p.y % 24, 0);
    }
    assertZeroOverlaps(posSnap, dims, 24);
  }
});

test('computeTidyLayout wraps long linear chains into balanced multi-row bands with clean gutter routing', () => {
  const nodes = [{ id: 'n_0', type: 'core.start', position: { x: 0, y: 0 } }];
  const edges = [];
  for (let i = 1; i < 13; i++) {
    nodes.push({ id: `n_${i}`, type: 'core.log', position: { x: 0, y: 0 } });
    edges.push({ id: `e_${i}`, fromNode: `n_${i - 1}`, fromPort: 'exec.out', toNode: `n_${i}`, toPort: 'exec.in' });
  }
  const dims = new Map(nodes.map(n => [n.id, { w: n.type === 'core.start' ? 210 : 284, h: 164 }]));
  const measure = n => dims.get(n.id);

  const pos = computeTidyLayout({ nodes, edges }, measure, { snapToGrid: true });
  assert.equal(pos.size, 13);
  assertZeroOverlaps(pos, dims, 24);

  // 13 layers with default maxColumnsPerRow=5 wrap into 3 balanced rows: 5, 4, 4
  const rowYs = Array.from(new Set(Array.from(pos.values()).map(p => p.y))).sort((a, b) => a - b);
  assert.equal(rowYs.length, 3);

  // Row 1 has n_0..n_4, Row 2 has n_5..n_8, Row 3 has n_9..n_12
  assert.equal(pos.get('n_0').y, rowYs[0]);
  assert.equal(pos.get('n_4').y, rowYs[0]);
  assert.equal(pos.get('n_5').y, rowYs[1]);
  assert.equal(pos.get('n_8').y, rowYs[1]);
  assert.equal(pos.get('n_9').y, rowYs[2]);
  assert.equal(pos.get('n_12').y, rowYs[2]);

  // Bounded width (~5 columns wide instead of 13 columns wide)
  const maxX = Math.max(...Array.from(pos.values()).map(p => p.x));
  assert.ok(maxX < 2000, `Expected wrapped layout width < 2000px, got ${maxX}`);

  // Row-wrap wire from n_4 (end of Row 1) to n_5 (start of Row 2) routes cleanly in the horizontal gutter
  const laidOutWf = {
    nodes: nodes.map(n => ({ ...n, position: pos.get(n.id) })),
    edges
  };
  const p4 = pos.get('n_4');
  const p5 = pos.get('n_5');
  const geom = computeEdgeGeometry(
    { x: p4.x + 284, y: p4.y + 140 },
    { x: p5.x, y: p5.y + 140 },
    edges[4],
    laidOutWf,
    { measureFn: measure }
  );
  assert.equal(geom.isLoopBack, false);
  assert.ok(geom.my > p4.y + 164 && geom.my < p5.y, `Expected gutter Y in (${p4.y + 164}, ${p5.y}), got ${geom.my}`);
});

test('computeTidyLayout keeps short graphs on one row and respects custom maxColumnsPerRow', () => {
  const nodes = [{ id: 'n_0', type: 'core.start', position: { x: 0, y: 0 } }];
  const edges = [];
  for (let i = 1; i < 5; i++) {
    nodes.push({ id: `n_${i}`, type: 'core.log', position: { x: 0, y: 0 } });
    edges.push({ id: `e_${i}`, fromNode: `n_${i - 1}`, fromPort: 'exec.out', toNode: `n_${i}`, toPort: 'exec.in' });
  }
  const measure = () => ({ w: 260, h: 150 });

  const singleRow = computeTidyLayout({ nodes, edges }, measure);
  assert.equal(new Set(Array.from(singleRow.values()).map(p => p.y)).size, 1);

  const wrapped3 = computeTidyLayout({ nodes, edges }, measure, { maxColumnsPerRow: 3 });
  assert.equal(new Set(Array.from(wrapped3.values()).map(p => p.y)).size, 2);
});

// --- Dashboard, validation, settings & slug helper tests ---

test('slugifyWorkflowId creates safe slugs and fallbacks', () => {
  assert.equal(slugifyWorkflowId('Starter: Leve Loop!'), 'starter-leve-loop');
  assert.equal(slugifyWorkflowId('  GC_Delivery_01  '), 'gc_delivery_01');
  assert.equal(slugifyWorkflowId('***', 12345), 'wf-12345');
  assert.ok(slugifyWorkflowId('a'.repeat(100)).length <= 64);
});

test('normalizeSettings clamps ports, timeouts, retries, themes, edge styles, and log levels', () => {
  const n = normalizeSettings({
    webServerPort: 80,
    defaultNodeTimeoutMs: -100,
    defaultMaxRetries: 99,
    theme: 'LIGHT',
    defaultEdgeStyle: 'STEP',
    logLevel: 'debug'
  });
  assert.equal(n.webServerPort, 1024);
  assert.equal(n.defaultNodeTimeoutMs, 0);
  assert.equal(n.defaultMaxRetries, 20);
  assert.equal(n.theme, 'light');
  assert.equal(n.defaultEdgeStyle, 'step');
  assert.equal(n.logLevel, 'DEBUG');

  const fallback = normalizeSettings({ theme: 'neon', defaultEdgeStyle: 'zigzag', logLevel: 'SILLY' });
  assert.equal(fallback.theme, DEFAULT_STUDIO_SETTINGS.theme);
  assert.equal(fallback.defaultEdgeStyle, DEFAULT_STUDIO_SETTINGS.defaultEdgeStyle);
  assert.equal(fallback.logLevel, DEFAULT_STUDIO_SETTINGS.logLevel);
});

test('mergeValidationIssues deduplicates identical issues across runIssues and saveIssues', () => {
  const dup = { severity: 'warning', code: 'UNREACHABLE_NODE', nodeId: 'n1', message: 'Unreachable' };
  const err = { severity: 'error', code: 'UNKNOWN_NODE_TYPE', nodeId: 'g1', message: 'Ghost' };
  const merged = mergeValidationIssues({ runIssues: [err, dup], saveIssues: [dup] });
  assert.equal(merged.length, 2);
  assert.equal(merged[0].code, 'UNKNOWN_NODE_TYPE');
  assert.equal(merged[1].code, 'UNREACHABLE_NODE');
});

test('filterAndSortWorkflows filters by health status and search query and sorts accurately', () => {
  const items = [
    { id: 'c', name: 'Charlie', description: 'Leves', nodeCount: 3, healthStatus: 'valid', updatedAtUtc: '2026-04-20T10:00:00Z' },
    { id: 'a', name: 'Alpha', description: 'Retainers', nodeCount: 8, healthStatus: 'invalid', updatedAtUtc: '2026-04-21T10:00:00Z' },
    { id: 'b', name: 'Bravo', description: 'GC Delivery', nodeCount: 5, healthStatus: 'warnings', updatedAtUtc: '2026-04-19T10:00:00Z' }
  ];

  assert.deepEqual(filterAndSortWorkflows(items, { sort: 'name' }).map(x => x.id), ['a', 'b', 'c']);
  assert.deepEqual(filterAndSortWorkflows(items, { sort: 'nodes' }).map(x => x.id), ['a', 'b', 'c']);
  assert.deepEqual(filterAndSortWorkflows(items, { sort: 'status' }).map(x => x.id), ['a', 'b', 'c']);
  assert.deepEqual(filterAndSortWorkflows(items, { sort: 'updated' }).map(x => x.id), ['a', 'c', 'b']);

  assert.deepEqual(filterAndSortWorkflows(items, { filter: 'valid' }).map(x => x.id), ['c']);
  assert.deepEqual(filterAndSortWorkflows(items, { filter: 'warnings' }).map(x => x.id), ['b']);
  assert.deepEqual(filterAndSortWorkflows(items, { filter: 'invalid' }).map(x => x.id), ['a']);
  assert.deepEqual(filterAndSortWorkflows(items, { search: 'retainer' }).map(x => x.id), ['a']);
});

test('formatRelativeTime formats seconds, minutes, hours, and days cleanly', () => {
  const now = Date.parse('2026-04-21T12:00:00Z');
  assert.equal(formatRelativeTime('2026-04-21T11:59:40Z', now), 'just now');
  assert.equal(formatRelativeTime('2026-04-21T11:50:00Z', now), '10m ago');
  assert.equal(formatRelativeTime('2026-04-21T09:00:00Z', now), '3h ago');
  assert.equal(formatRelativeTime('2026-04-20T10:00:00Z', now), 'Yesterday');
  assert.equal(formatRelativeTime('2026-04-17T10:00:00Z', now), '4d ago');
  assert.equal(formatRelativeTime(null, now), 'recently');
});

// --- Inline wire insertion, schema guards, and downstream auto-nudge tests ---

const IF_SCHEMA = {
  typeId: 'core.if',
  displayName: 'If Branch',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [
    { id: 'exec.error', label: 'OnError' },
    { id: 'exec.true', label: 'True' },
    { id: 'exec.false', label: 'False' }
  ],
  parameters: [{ key: 'condition', defaultValue: 'true' }]
};

const TERMINAL_RETURN_SCHEMA = {
  typeId: 'core.return',
  displayName: 'Return',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.error', label: 'OnError' }],
  parameters: []
};

const ZERO_OUTPUT_SCHEMA = {
  typeId: 'custom.sink',
  displayName: 'Sink',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [],
  parameters: []
};

const ZERO_INPUT_SCHEMA = {
  typeId: 'custom.trigger',
  displayName: 'Trigger',
  execInputs: [],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: []
};

test('isInlineInsertableSchema and insertNodeOnEdge reject core.start, zero-input, zero-output, and error-only schemas', () => {
  assert.equal(isInlineInsertableSchema(START_SCHEMA), false);
  assert.equal(isInlineInsertableSchema(ZERO_INPUT_SCHEMA), false);
  assert.equal(isInlineInsertableSchema(ZERO_OUTPUT_SCHEMA), false);
  assert.equal(isInlineInsertableSchema(TERMINAL_RETURN_SCHEMA), false);
  assert.equal(isInlineInsertableSchema(DELAY_SCHEMA), true);
  assert.equal(isInlineInsertableSchema(IF_SCHEMA), true);
  assert.equal(isInlineInsertableSchema(WHILE_SCHEMA), true);

  assert.deepEqual(getInlineInsertPorts(IF_SCHEMA), { inPort: 'exec.in', outPort: 'exec.true' });
  assert.deepEqual(getInlineInsertPorts(WHILE_SCHEMA), { inPort: 'exec.in', outPort: 'exec.body' });

  const store = new GraphStore(makeLoopWorkflow());
  assert.equal(store.insertNodeOnEdge('e1', ZERO_INPUT_SCHEMA, { x: 200, y: 150 }), null);
  assert.equal(store.insertNodeOnEdge('e1', ZERO_OUTPUT_SCHEMA, { x: 200, y: 150 }), null);
  assert.equal(store.insertNodeOnEdge('e1', TERMINAL_RETURN_SCHEMA, { x: 200, y: 150 }), null);
  assert.equal(store.undoCount, 0);
  assert.equal(store.workflow.edges.length, 4);
});

test('insertNodeOnEdge wires primary non-error output for branching nodes, inherits incoming edge style, and drops bend', () => {
  const store = new GraphStore(makeLoopWorkflow());
  store.updateEdge('e1', { routing: 'step', aboveNodes: true, bend: { x: 260, y: 80 } });

  const inserted = store.insertNodeOnEdge('e1', IF_SCHEMA, { x: 260, y: 150 }, null, { autoNudge: false });
  assert.ok(inserted);
  assert.equal(inserted.type, 'core.if');

  const incoming = store.workflow.edges.find(e => e.fromNode === 'n_start' && e.toNode === inserted.id);
  const outgoing = store.workflow.edges.find(e => e.fromNode === inserted.id && e.toNode === 'n_while');
  assert.ok(incoming);
  assert.ok(outgoing);
  assert.equal(incoming.toPort, 'exec.in');
  assert.equal(incoming.routing, 'step');
  assert.equal(incoming.aboveNodes, true);
  assert.equal(incoming.bend, undefined);
  assert.equal(outgoing.fromPort, 'exec.true');
  assert.equal(outgoing.toPort, 'exec.in');
  assert.equal(outgoing.bend, undefined);

  // Inserting core.while wires exec.body automatically
  const insertedWhile = store.insertNodeOnEdge(outgoing.id, WHILE_SCHEMA, { x: 280, y: 150 }, null, { autoNudge: false });
  assert.ok(insertedWhile);
  const whileOut = store.workflow.edges.find(e => e.fromNode === insertedWhile.id && e.toNode === 'n_while');
  assert.equal(whileOut.fromPort, 'exec.body');
});

test('insertNodeOnEdge auto-nudges overlapping downstream nodes and restores everything atomically in 1 undo step', () => {
  const store = new GraphStore(makeLoopWorkflow());
  const beforeJson = JSON.stringify(store.workflow);
  const measure = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 284, h: 180 });

  // e1 connects n_start (40..250) to n_while (320..604). Gap is only 70px -> auto-nudge must clear both!
  const inserted = store.insertNodeOnEdge('e1', DELAY_SCHEMA, { x: 285, y: 200 }, null, {
    anchorPoint: { x: 285, y: 200 },
    measureFn: measure,
    autoNudge: true,
    snapToGrid: true
  });
  assert.ok(inserted);
  assert.equal(store.undoCount, 1);

  const startNode = store.getNode('n_start');
  const whileNode = store.getNode('n_while');
  const bodyNode = store.getNode('n_body');
  const doneNode = store.getNode('n_done');

  // Start stays anchored; inserted clears Start by >= 28px; n_while clears inserted by >= 28px
  assert.equal(startNode.position.x, 40);
  assert.ok(inserted.position.x >= startNode.position.x + 210 + 28);
  assert.ok(whileNode.position.x >= inserted.position.x + 284 + 28);
  // Downstream DAG nodes (n_body, n_done) shifted by the exact same delta as n_while
  const delta = whileNode.position.x - 320;
  assert.ok(delta > 0);
  assert.equal(bodyNode.position.x, 680 + delta);
  assert.equal(doneNode.position.x, 680 + delta);
  // Grid snap preserved
  assert.equal(inserted.position.x % 24, 0);
  assert.equal(inserted.position.y % 24, 0);

  // Single Ctrl+Z restores original wire AND original positions of all downstream nodes
  assert.equal(store.undo(), true);
  assert.equal(JSON.stringify(store.workflow), beforeJson);
});

test('insertNodeOnEdge on loop back-edge and Ghost Node wire preserves Ghost ports and does not right-nudge backward targets', () => {
  const wf = {
    schemaVersion: 1,
    id: 'ghost-loop',
    name: 'Ghost Loop',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 160 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_ghost', type: 'pack.unknownAction', label: 'Ghost', position: { x: 420, y: 160 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }
    ],
    edges: [
      { id: 'e_fwd', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_ghost', toPort: 'custom.in' },
      { id: 'e_back', fromNode: 'n_ghost', fromPort: 'custom.loop', toNode: 'n_start', toPort: 'exec.in' }
    ]
  };
  const store = new GraphStore(wf);

  // Insert on wire attached to Ghost Node preserves custom.in
  const insertedFwd = store.insertNodeOnEdge('e_fwd', DELAY_SCHEMA, { x: 280, y: 160 });
  assert.ok(insertedFwd);
  const toGhost = store.workflow.edges.find(e => e.fromNode === insertedFwd.id && e.toNode === 'n_ghost');
  assert.equal(toGhost.toPort, 'custom.in');

  // Insert on loop back-edge (toNode.x < fromNode.x) does not push n_start right
  const startXBefore = store.getNode('n_start').position.x;
  const placement = computeInsertNodePlacement(store.workflow, 'e_back', { x: 260, y: 10 });
  assert.equal(placement.nudges.size, 0);
  const insertedLoop = store.insertNodeOnEdge('e_back', LOG_SCHEMA, { x: 260, y: 10 }, null, { anchorPoint: { x: 260, y: 10 } });
  assert.ok(insertedLoop);
  assert.equal(store.getNode('n_start').position.x, startXBefore);
  assert.ok(store.workflow.edges.some(e => e.fromNode === 'n_ghost' && e.fromPort === 'custom.loop' && e.toNode === insertedLoop.id));
});

test('seeded property: 100 random forward graphs maintain non-overlapping neighbors and exact 1-step undo on insertNodeOnEdge', () => {
  const rng = mulberry32(0xAE7F2401);
  const measure = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 284, h: 180 });
  const schemas = [DELAY_SCHEMA, LOG_SCHEMA, IF_SCHEMA, WHILE_SCHEMA];

  for (let seed = 0; seed < 100; seed++) {
    const x1 = Math.floor(rng() * 200);
    const y1 = Math.floor(rng() * 300);
    const gap = Math.floor(rng() * 320); // ranges from 0 (tight) to 320 (wide)
    const x2 = x1 + 210 + gap;
    const y2 = y1 + Math.floor((rng() - 0.5) * 80);
    const x3 = x2 + 284 + 80;

    const wf = {
      schemaVersion: 1,
      id: `p_${seed}`,
      name: `P ${seed}`,
      description: '',
      requiredPacks: ['core.builtin'],
      variables: {},
      nodes: [
        { id: 'n_start', type: 'core.start', label: 'Start', position: { x: x1, y: y1 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
        { id: 'n_mid', type: 'core.log', label: 'Mid', position: { x: x2, y: y2 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
        { id: 'n_tail', type: 'core.log', label: 'Tail', position: { x: x3, y: y2 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }
      ],
      edges: [
        { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_mid', toPort: 'exec.in' },
        { id: 'e2', fromNode: 'n_mid', fromPort: 'exec.out', toNode: 'n_tail', toPort: 'exec.in' }
      ]
    };

    const store = new GraphStore(wf);
    const initialJson = JSON.stringify(store.workflow);
    const schema = schemas[seed % schemas.length];
    const anchor = { x: (x1 + 210 + x2) / 2, y: (y1 + y2) / 2 + 80 };

    const inserted = store.insertNodeOnEdge('e1', schema, anchor, null, {
      anchorPoint: anchor,
      measureFn: measure,
      autoNudge: true,
      snapToGrid: seed % 2 === 0
    });
    assert.ok(inserted, `insert failed on seed ${seed}`);
    assert.equal(store.undoCount, 1);

    const s = store.getNode('n_start');
    const m = store.getNode('n_mid');
    // Inserted node must not overlap n_start or n_mid
    const overlapsStart = inserted.position.x < s.position.x + 210 && inserted.position.x + 284 > s.position.x &&
      inserted.position.y < s.position.y + 128 && inserted.position.y + 180 > s.position.y;
    const overlapsMid = inserted.position.x < m.position.x + 284 && inserted.position.x + 284 > m.position.x &&
      inserted.position.y < m.position.y + 180 && inserted.position.y + 180 > m.position.y;
    assert.equal(overlapsStart, false, `overlaps start on seed ${seed}`);
    assert.equal(overlapsMid, false, `overlaps mid on seed ${seed}`);

    assert.equal(store.undo(), true);
    assert.equal(JSON.stringify(store.workflow), initialJson);
  }
});
