import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  computeBackEdgeIds,
  computeEdgeGeometry,
  computeTidyLayout,
  filterAndSortWorkflows,
  formatRelativeTime,
  mergeValidationIssues,
  normalizeSettings,
  slugifyWorkflowId
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

const LOG_SCHEMA = {
  typeId: 'core.log',
  displayName: 'Log',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.out', label: 'Out' }],
  parameters: [{ key: 'message', defaultValue: 'hi' }]
};

function makeEmptyGraph() {
  return {
    schemaVersion: 1,
    id: 'edge-cases',
    name: 'Edge Cases',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [{ id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 120 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }],
    edges: []
  };
}

test('computeEdgeGeometry handles horizontally reversed non-loop wires across all 3 routing modes', () => {
  const wf = {
    nodes: [
      { id: 'n_start', type: 'core.start', position: { x: 600, y: 80 } },
      { id: 'n_next', type: 'core.log', position: { x: 100, y: 320 } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_next', toPort: 'exec.in' }
    ]
  };
  const a = { x: 810, y: 140 };
  const b = { x: 100, y: 380 };

  for (const routing of ['bezier', 'step', 'straight']) {
    const geom = computeEdgeGeometry(a, b, { ...wf.edges[0], routing }, wf);
    assert.equal(geom.isLoopBack, false);
    assert.ok(geom.d.startsWith('M '), `Expected valid SVG path for ${routing}`);
    assert.ok(Number.isFinite(geom.hx) && Number.isFinite(geom.hy));
  }
});

test('computeEdgeGeometry handles straight custom bend and step custom bend accurately', () => {
  const wf = makeEmptyGraph();
  const a = { x: 100, y: 100 };
  const b = { x: 500, y: 200 };

  const straightBent = computeEdgeGeometry(a, b, { id: 'e1', routing: 'straight', bend: { x: 300, y: 40 } }, wf);
  assert.equal(straightBent.hx, 300);
  assert.equal(straightBent.hy, 40);
  assert.ok(straightBent.d.includes('300 40'));

  const stepBent = computeEdgeGeometry(a, b, { id: 'e1', routing: 'step', bend: { x: 280, y: 50 } }, wf);
  assert.equal(stepBent.hy, 50);
  assert.ok(stepBent.d.includes(' Q '));
});

test('computeEdgeGeometry tolerates zero-distance ports and invalid bend objects', () => {
  const wf = makeEmptyGraph();
  const pt = { x: 200, y: 200 };
  const geom = computeEdgeGeometry(pt, pt, { id: 'e1', routing: 'straight', bend: { x: Number.NaN, y: 10 } }, wf);
  assert.ok(Number.isFinite(geom.hx) && Number.isFinite(geom.hy));
});

test('computeTidyLayout handles empty graph, single node, and multi-layer disconnected orphan chains', () => {
  assert.equal(computeTidyLayout({ nodes: [], edges: [] }).size, 0);

  const single = computeTidyLayout(makeEmptyGraph());
  assert.equal(single.size, 1);
  assert.ok(single.has('n_start'));

  const withOrphans = {
    nodes: [
      { id: 'n_start', type: 'core.start', position: { x: 0, y: 0 } },
      { id: 'n_main', type: 'core.log', position: { x: 0, y: 0 } },
      { id: 'n_orph1', type: 'core.log', position: { x: 0, y: 0 } },
      { id: 'n_orph2', type: 'core.log', position: { x: 0, y: 0 } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_main', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n_orph1', fromPort: 'exec.out', toNode: 'n_orph2', toPort: 'exec.in' }
    ]
  };
  const pos = computeTidyLayout(withOrphans);
  assert.equal(pos.size, 4);
  // Orphans sit below main graph and preserve left-to-right topological order
  assert.ok(pos.get('n_orph1').y > pos.get('n_main').y);
  assert.ok(pos.get('n_orph2').x > pos.get('n_orph1').x);
});

test('GraphStore addNode applies custom resilience defaults', () => {
  const store = new GraphStore(makeEmptyGraph());
  const n = store.addNode(LOG_SCHEMA, { x: 300, y: 120 }, { timeoutMs: 25000, maxRetries: 4 });
  assert.equal(n.resilience.timeoutMs, 25000);
  assert.equal(n.resilience.maxRetries, 4);
});

test('GraphStore pasteNodes supports scalar numeric offset and drops external edges cleanly', () => {
  const store = new GraphStore(makeEmptyGraph());
  const a = store.addNode(LOG_SCHEMA, { x: 200, y: 100 });
  const b = store.addNode(LOG_SCHEMA, { x: 500, y: 100 });
  store.connect('n_start', 'exec.out', a.id, 'exec.in');
  store.connect(a.id, 'exec.out', b.id, 'exec.in');

  const clip = store.copyNodes([a.id, b.id]);
  assert.equal(clip.nodes.length, 2);
  assert.equal(clip.edges.length, 1);

  const pasted = store.pasteNodes(clip, 75);
  assert.equal(pasted.nodes.length, 2);
  assert.equal(pasted.edges.length, 1);
  assert.equal(pasted.nodes[0].position.x, 275);
  assert.equal(pasted.nodes[0].position.y, 175);
});

test('GraphStore variable edge cases: custom label preserved on rename, invalid type falls back, missing key no-ops', () => {
  const store = new GraphStore(makeEmptyGraph());
  assert.equal(store.addVariable('myVar', { type: 'bogus', default: 123, exposed: true, label: 'Pretty Label' }), true);
  assert.equal(store.workflow.variables.myVar.type, 'string');
  assert.equal(store.workflow.variables.myVar.default, '123');

  assert.equal(store.renameVariable('myVar', 'nextVar'), true);
  assert.equal(store.workflow.variables.nextVar.label, 'Pretty Label');

  assert.equal(store.deleteVariable('nonexistent'), false);
  assert.equal(store.updateVariable('nonexistent', { exposed: false }), false);
});

test('computeBackEdgeIds handles null, empty, and dangling-edge workflows without throwing', () => {
  assert.equal(computeBackEdgeIds(null).size, 0);
  assert.equal(computeBackEdgeIds({ nodes: [], edges: [] }).size, 0);
  assert.equal(computeBackEdgeIds({
    nodes: [{ id: 's', type: 'core.start' }],
    edges: [{ id: 'dangling', fromNode: 's', fromPort: 'exec.out', toNode: 'missing', toPort: 'exec.in' }]
  }).size, 0);
});

test('filterAndSortWorkflows, mergeValidationIssues, normalizeSettings, and formatRelativeTime handle null/malformed inputs safely', () => {
  assert.deepEqual(filterAndSortWorkflows(null), []);
  assert.deepEqual(mergeValidationIssues(null), []);
  assert.deepEqual(mergeValidationIssues({}), []);
  assert.equal(formatRelativeTime('not-a-date'), 'recently');
  assert.equal(normalizeSettings(null).webServerPort, 38412);
  assert.equal(slugifyWorkflowId('___---', 999), '___');
});
