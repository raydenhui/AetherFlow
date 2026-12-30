import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  RESERVED_VAR_NAMES,
  parseConfigValue,
  inferGhostPorts,
  computeFitView,
  isParameterVisible,
  isValidVariableName
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

const START_SCHEMA = {
  typeId: 'core.start',
  displayName: 'Start',
  parameters: []
};

const LOG_SCHEMA = {
  typeId: 'core.log',
  displayName: 'Log Message',
  parameters: [
    { key: 'level', defaultValue: 'INFO' },
    { key: 'message', defaultValue: 'Hello' }
  ]
};

const IF_SCHEMA = {
  typeId: 'core.if',
  displayName: 'If / Else',
  parameters: [
    { key: 'condition', defaultValue: 'true' }
  ]
};

function makeBaseWorkflow() {
  return {
    schemaVersion: 1,
    id: 'wf-test',
    name: 'Test Workflow',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {
      count: { type: 'int', default: 3, exposed: true, label: 'Count' }
    },
    nodes: [
      {
        id: 'n_start',
        type: 'core.start',
        label: 'Start',
        position: { x: 40, y: 120 },
        config: {},
        resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
      }
    ],
    edges: []
  };
}

test('load normalizes missing optional fields and initializes clean state', () => {
  const store = new GraphStore({
    id: 'minimal',
    name: 'Minimal',
    nodes: [{ id: 's', type: 'core.start' }]
  });

  assert.equal(store.workflow.schemaVersion, 1);
  assert.deepEqual(store.workflow.edges, []);
  assert.deepEqual(store.workflow.variables, {});
  assert.deepEqual(store.workflow.nodes[0].position, { x: 0, y: 0 });
  assert.equal(store.isDirty, false);
  assert.equal(store.canUndo, false);
  assert.equal(store.canRedo, false);
});

test('addNode creates node from schema defaults with unique ID and marks dirty', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const added = store.addNode(LOG_SCHEMA, { x: 250.4, y: 140.6 });

  assert.ok(added);
  assert.equal(added.type, 'core.log');
  assert.equal(added.label, 'Log Message');
  assert.deepEqual(added.position, { x: 250, y: 141 });
  assert.deepEqual(added.config, { level: 'INFO', message: 'Hello' });
  assert.equal(store.workflow.nodes.length, 2);
  assert.equal(store.isDirty, true);
  assert.equal(store.undoCount, 1);
});

test('addNode rejects duplicate core.start and invalid schemas', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.addNode(START_SCHEMA), null);
  assert.equal(store.addNode(null), null);
  assert.equal(store.addNode({}), null);
  assert.equal(store.workflow.nodes.length, 1);
  assert.equal(store.undoCount, 0);
});

test('moveNode rounds coordinates and skips no-op moves', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.moveNode('n_start', 40, 120), false);
  assert.equal(store.undoCount, 0);

  assert.equal(store.moveNode('n_start', 100.7, 200.2), true);
  assert.deepEqual(store.getNode('n_start').position, { x: 101, y: 200 });
  assert.equal(store.undoCount, 1);
  assert.equal(store.moveNode('missing', 10, 10), false);
});

test('moveNode with recordHistory=false batches drag into single commitSnapshot undo entry', () => {
  const store = new GraphStore(makeBaseWorkflow());
  store.moveNode('n_start', 60, 120, false);
  store.moveNode('n_start', 80, 140, false);
  store.moveNode('n_start', 120, 160, false);
  assert.equal(store.undoCount, 0);

  assert.equal(store.commitSnapshot(), true);
  assert.equal(store.undoCount, 1);
  assert.deepEqual(store.getNode('n_start').position, { x: 120, y: 160 });

  assert.equal(store.undo(), true);
  assert.deepEqual(store.getNode('n_start').position, { x: 40, y: 120 });
});

test('updateNode merges config, supports replaceConfig, and updates resilience', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n = store.addNode(LOG_SCHEMA);

  store.updateNode(n.id, {
    label: 'Custom Log',
    config: { message: 'Updated' },
    resilience: { maxRetries: 3 }
  });
  assert.equal(store.getNode(n.id).label, 'Custom Log');
  assert.deepEqual(store.getNode(n.id).config, { level: 'INFO', message: 'Updated' });
  assert.equal(store.getNode(n.id).resilience.maxRetries, 3);
  assert.equal(store.getNode(n.id).resilience.timeoutMs, 10000);

  store.updateNode(n.id, { config: { rawOnly: 42 }, replaceConfig: true });
  assert.deepEqual(store.getNode(n.id).config, { rawOnly: 42 });
});

test('deleteNode removes node and cascades incident edges', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA);
  const n2 = store.addNode(LOG_SCHEMA);
  store.connect('n_start', 'exec.out', n1.id, 'exec.in');
  store.connect(n1.id, 'exec.out', n2.id, 'exec.in');

  assert.equal(store.workflow.edges.length, 2);
  assert.equal(store.deleteNode(n1.id), true);
  assert.equal(store.getNode(n1.id), null);
  assert.equal(store.workflow.edges.length, 0);
});

test('deleteNode refuses to delete core.start or unknown IDs', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.deleteNode('n_start'), false);
  assert.equal(store.deleteNode('nonexistent'), false);
  assert.equal(store.workflow.nodes.length, 1);
  assert.equal(store.undoCount, 0);
});

test('connect replaces existing outgoing edge on same (fromNode, fromPort)', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA);
  const n2 = store.addNode(LOG_SCHEMA);

  const e1 = store.connect('n_start', 'exec.out', n1.id, 'exec.in');
  assert.ok(e1);
  assert.equal(store.workflow.edges.length, 1);

  const e2 = store.connect('n_start', 'exec.out', n2.id, 'exec.in');
  assert.ok(e2);
  assert.equal(store.workflow.edges.length, 1);
  assert.equal(store.workflow.edges[0].toNode, n2.id);
});

test('connect rejects self-loops, exact duplicates, and missing nodes', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA);

  assert.equal(store.connect(n1.id, 'exec.out', n1.id, 'exec.in'), null);
  assert.equal(store.connect('n_start', 'exec.out', 'ghost_missing', 'exec.in'), null);
  assert.equal(store.connect('ghost_missing', 'exec.out', n1.id, 'exec.in'), null);

  assert.ok(store.connect('n_start', 'exec.out', n1.id, 'exec.in'));
  assert.equal(store.connect('n_start', 'exec.out', n1.id, 'exec.in'), null);
});

test('connect rejects reversed port directions (in->in and out->out)', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA);
  const n2 = store.addNode(IF_SCHEMA);

  assert.equal(store.connect(n1.id, 'exec.in', n2.id, 'exec.in'), null);
  assert.equal(store.connect(n1.id, 'exec.out', n2.id, 'exec.true'), null);
  assert.equal(store.connect(n1.id, 'exec.out', n2.id, 'exec.error'), null);
  assert.equal(store.workflow.edges.length, 0);
});

test('deleteEdge removes target edge and supports undo', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA);
  const edge = store.connect('n_start', 'exec.out', n1.id, 'exec.in');

  assert.equal(store.deleteEdge('no-such-edge'), false);
  assert.equal(store.deleteEdge(edge.id), true);
  assert.equal(store.workflow.edges.length, 0);

  store.undo();
  assert.equal(store.workflow.edges.length, 1);
  assert.equal(store.workflow.edges[0].id, edge.id);
});

test('undo and redo replay multi-step add, move, update, connect, and delete', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const initialJson = JSON.stringify(store.workflow);

  const n1 = store.addNode(LOG_SCHEMA, { x: 200, y: 100 });
  store.moveNode(n1.id, 300, 150);
  store.updateNode(n1.id, { config: { message: 'changed' } });
  store.connect('n_start', 'exec.out', n1.id, 'exec.in');
  store.deleteNode(n1.id);

  assert.equal(store.workflow.nodes.length, 1);
  assert.equal(store.undoCount, 5);

  while (store.canUndo) store.undo();
  assert.equal(JSON.stringify(store.workflow), initialJson);
  assert.equal(store.redoCount, 5);

  while (store.canRedo) store.redo();
  assert.equal(store.workflow.nodes.length, 1);
  assert.equal(store.undoCount, 5);
});

test('new mutation clears redo stack', () => {
  const store = new GraphStore(makeBaseWorkflow());
  store.addNode(LOG_SCHEMA);
  store.addNode(LOG_SCHEMA);
  store.undo();
  assert.equal(store.canRedo, true);

  store.addNode(IF_SCHEMA);
  assert.equal(store.canRedo, false);
  assert.equal(store.redoCount, 0);
});

test('undo stack obeys maxHistory cap', () => {
  const store = new GraphStore(makeBaseWorkflow(), { maxHistory: 3 });
  for (let i = 0; i < 6; i++) {
    store.moveNode('n_start', 50 + i * 10, 120);
  }
  assert.equal(store.undoCount, 3);
});

test('isDirty clears when undoing back to saved snapshot and resets on markSaved', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.isDirty, false);

  store.addNode(LOG_SCHEMA);
  assert.equal(store.isDirty, true);

  store.undo();
  assert.equal(store.isDirty, false);

  store.redo();
  assert.equal(store.isDirty, true);

  store.markSaved();
  assert.equal(store.isDirty, false);
});

test('subscribe fires on mutations and unsubscribes cleanly', () => {
  const store = new GraphStore(makeBaseWorkflow());
  let calls = 0;
  const unsub = store.subscribe(() => { calls++; });

  store.addNode(LOG_SCHEMA);
  assert.equal(calls, 1);

  unsub();
  store.addNode(LOG_SCHEMA);
  assert.equal(calls, 1);
});

test('copyNodes skips core.start and captures only internal edges', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA, { x: 100, y: 100 });
  const n2 = store.addNode(LOG_SCHEMA, { x: 300, y: 100 });
  store.connect('n_start', 'exec.out', n1.id, 'exec.in');
  store.connect(n1.id, 'exec.out', n2.id, 'exec.in');

  const clip = store.copyNodes(['n_start', n1.id, n2.id]);
  assert.equal(clip.nodes.length, 2);
  assert.ok(clip.nodes.every(n => n.type !== 'core.start'));
  assert.equal(clip.edges.length, 1);
  assert.equal(clip.edges[0].fromNode, n1.id);
  assert.equal(clip.edges[0].toNode, n2.id);
});

test('pasteNodes generates fresh unique IDs, offsets coordinates, and remaps internal edges', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA, { x: 100, y: 100 });
  const n2 = store.addNode(LOG_SCHEMA, { x: 300, y: 100 });
  store.connect(n1.id, 'exec.out', n2.id, 'exec.in');

  const clip = store.copyNodes([n1.id, n2.id]);
  const pasted = store.pasteNodes(clip, { x: 50, y: 60 });

  assert.equal(pasted.nodes.length, 2);
  assert.equal(pasted.edges.length, 1);
  assert.notEqual(pasted.nodes[0].id, n1.id);
  assert.notEqual(pasted.nodes[1].id, n2.id);
  assert.deepEqual(pasted.nodes[0].position, { x: 150, y: 160 });
  assert.deepEqual(pasted.nodes[1].position, { x: 350, y: 160 });
  assert.equal(pasted.edges[0].fromNode, pasted.nodes[0].id);
  assert.equal(pasted.edges[0].toNode, pasted.nodes[1].id);
});

test('duplicateNodes clones selection cleanly and skips core.start', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const n1 = store.addNode(LOG_SCHEMA, { x: 120, y: 80 });
  const res = store.duplicateNodes(['n_start', n1.id], { x: 30, y: 30 });

  assert.equal(res.nodes.length, 1);
  assert.deepEqual(res.nodes[0].position, { x: 150, y: 110 });
  assert.equal(store.workflow.nodes.filter(n => n.type === 'core.start').length, 1);
});

test('pasteNodes ignores empty or core.start-only clipboards without polluting history', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const emptyRes = store.pasteNodes({ nodes: [{ id: 's', type: 'core.start' }], edges: [] });
  assert.equal(emptyRes.nodes.length, 0);
  assert.equal(store.undoCount, 0);
  assert.equal(store.pasteNodes(null).nodes.length, 0);
});

test('addVariable creates typed variables and rejects empty or duplicate names', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.addVariable('', { type: 'string' }), false);
  assert.equal(store.addVariable('count', { type: 'int', default: 9 }), false);

  assert.equal(store.addVariable('flag', { type: 'bool', default: 'true', exposed: true }), true);
  assert.equal(store.workflow.variables.flag.default, true);
  assert.equal(store.workflow.variables.flag.exposed, true);

  assert.equal(store.addVariable('ratio', { type: 'float', default: '3.25' }), true);
  assert.equal(store.workflow.variables.ratio.default, 3.25);
});

test('renameVariable preserves definition and guards against collisions', () => {
  const store = new GraphStore(makeBaseWorkflow());
  store.addVariable('other', { type: 'string', default: 'x' });

  assert.equal(store.renameVariable('count', 'other'), false);
  assert.equal(store.renameVariable('missing', 'newName'), false);
  assert.equal(store.renameVariable('count', '   '), false);

  assert.equal(store.renameVariable('count', 'maxRuns'), true);
  assert.equal(store.workflow.variables.count, undefined);
  assert.equal(store.workflow.variables.maxRuns.default, 3);
});

test('updateVariable coerces default value on type change and toggles exposed', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.updateVariable('missing', { exposed: false }), false);

  assert.equal(store.updateVariable('count', { type: 'string', exposed: false }), true);
  assert.equal(store.workflow.variables.count.type, 'string');
  assert.equal(store.workflow.variables.count.default, '3');
  assert.equal(store.workflow.variables.count.exposed, false);
});

test('deleteVariable removes variable and supports undo/redo', () => {
  const store = new GraphStore(makeBaseWorkflow());
  assert.equal(store.deleteVariable('nonexistent'), false);
  assert.equal(store.deleteVariable('count'), true);
  assert.equal(store.workflow.variables.count, undefined);

  store.undo();
  assert.equal(store.workflow.variables.count.default, 3);
});

test('Ghost Node preserves raw config, resilience, and edges across load, edit, and undo', () => {
  const wf = makeBaseWorkflow();
  wf.nodes.push({
    id: 'n_ghost',
    type: 'addon.vnavmesh.moveTo',
    label: 'Navmesh Move',
    position: { x: 300, y: 120 },
    config: { target: { x: 1, y: 2, z: 3 }, fly: true },
    resilience: { timeoutMs: 25000, maxRetries: 2, retryDelayMs: 750 }
  });
  wf.edges.push({
    id: 'e_1',
    fromNode: 'n_start',
    fromPort: 'exec.out',
    toNode: 'n_ghost',
    toPort: 'exec.in'
  });

  const store = new GraphStore(wf);
  store.moveNode('n_ghost', 360, 180);
  const moved = store.getNode('n_ghost');
  assert.deepEqual(moved.config, { target: { x: 1, y: 2, z: 3 }, fly: true });
  assert.deepEqual(moved.resilience, { timeoutMs: 25000, maxRetries: 2, retryDelayMs: 750 });
  assert.equal(store.workflow.edges.length, 1);

  store.undo();
  assert.deepEqual(store.getNode('n_ghost').position, { x: 300, y: 120 });
});

test('inferGhostPorts infers ports from incident edges and provides fallbacks when disconnected', () => {
  const node = { id: 'g1', type: 'pack.unknown' };
  const fallback = inferGhostPorts(node, []);
  assert.deepEqual(fallback.execInputs, [{ id: 'exec.in', label: 'In' }]);
  assert.deepEqual(fallback.execOutputs, [{ id: 'exec.out', label: 'Out' }]);

  const inferred = inferGhostPorts(node, [
    { fromNode: 's', fromPort: 'exec.out', toNode: 'g1', toPort: 'exec.trigger' },
    { fromNode: 'g1', fromPort: 'exec.true', toNode: 'n2', toPort: 'exec.in' },
    { fromNode: 'g1', fromPort: 'exec.error', toNode: 'n3', toPort: 'exec.in' }
  ]);
  assert.deepEqual(inferred.execInputs, [{ id: 'exec.trigger', label: 'trigger' }]);
  assert.deepEqual(inferred.execOutputs, [
    { id: 'exec.true', label: 'True' },
    { id: 'exec.error', label: 'OnError' }
  ]);
});

test('parseConfigValue preserves {{ }} templates and coerces int, float, and bool values', () => {
  assert.equal(parseConfigValue('{{ vars.itemId }}', 'int'), '{{ vars.itemId }}');
  assert.equal(parseConfigValue('{{ vars.flag }}', 'bool'), '{{ vars.flag }}');
  assert.equal(parseConfigValue('42.9', 'int'), 42);
  assert.equal(parseConfigValue('1037282', 'npcPicker'), 1037282);
  assert.equal(parseConfigValue('3.75', 'float'), 3.75);
  assert.equal(parseConfigValue('true', 'bool'), true);
  assert.equal(parseConfigValue('FALSE', 'bool'), false);
  assert.equal(parseConfigValue('not-a-number', 'int'), 'not-a-number');
  assert.equal(parseConfigValue('42', 'code'), '42');
  assert.equal(parseConfigValue('true', 'code'), 'true');
  assert.equal(parseConfigValue('return { a: "{{ raw }}" };\n// line 2', 'code'), 'return { a: "{{ raw }}" };\n// line 2');
  assert.equal(parseConfigValue(null, 'code'), '');
});

test('computeFitView frames nodes within clamped zoom [0.35, 1.0] and handles empty graphs', () => {
  const empty = computeFitView([], 1000, 700, 60);
  assert.deepEqual(empty, { x: 60, y: 60, zoom: 1 });

  const small = computeFitView([{ position: { x: 40, y: 40 } }], 1200, 800, 60);
  assert.equal(small.zoom, 1);
  assert.ok(Number.isFinite(small.x) && Number.isFinite(small.y));

  const huge = computeFitView([
    { position: { x: 0, y: 0 } },
    { position: { x: 5000, y: 4000 } }
  ], 800, 600, 60);
  assert.equal(huge.zoom, 0.35);
});

test('isParameterVisible evaluates visibleWhen conditions with default fallback and case-insensitivity', () => {
  const allParams = [
    { key: 'mode', defaultValue: 'all' },
    { key: 'addonNames', defaultValue: 'GuildLeve', visibleWhen: { paramKey: 'mode', values: ['specific'] } },
    { key: 'settleMs', defaultValue: 350 }
  ];

  // Unconditional parameter is always visible
  assert.equal(isParameterVisible(allParams[2], {}, allParams), true);
  assert.equal(isParameterVisible(null, {}, allParams), true);

  // Conditional parameter uses controller defaultValue ('all') when config omits 'mode'
  assert.equal(isParameterVisible(allParams[1], {}, allParams), false);
  assert.equal(isParameterVisible(allParams[1], { mode: 'all' }, allParams), false);

  // Matches explicitly and case-insensitively
  assert.equal(isParameterVisible(allParams[1], { mode: 'specific' }, allParams), true);
  assert.equal(isParameterVisible(allParams[1], { mode: 'SPECIFIC' }, allParams), true);

  // Expression templates fail open so runtime-computed modes never hide dependent fields
  assert.equal(isParameterVisible(allParams[1], { mode: '{{ vars.closeMode }}' }, allParams), true);

  // Malformed visibleWhen safely defaults to visible
  assert.equal(isParameterVisible({ key: 'x', visibleWhen: { paramKey: '', values: [] } }, {}, allParams), true);
});

test('GraphStore.load normalizes legacy game.closeAddons without mode to specific while staying clean', () => {
  const store = new GraphStore({
    id: 'legacy-close',
    name: 'Legacy Close',
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} },
      { id: 'n_close', type: 'game.closeAddons', label: 'Close', position: { x: 200, y: 0 }, config: { addonNames: 'GuildLeve,Request' } }
    ],
    edges: []
  });

  assert.equal(store.isDirty, false);
  const closeNode = store.getNode('n_close');
  assert.equal(closeNode.config.mode, 'specific');
  assert.equal(closeNode.config.addonNames, 'GuildLeve,Request');

  // Switching directly to 'all' marks dirty and updates cleanly
  store.updateNode('n_close', { config: { mode: 'all' } });
  assert.equal(store.isDirty, true);
  assert.equal(store.getNode('n_close').config.mode, 'all');
});

test('GraphStore emits layout vs graph change kinds and tracks drag dirty state accurately', () => {
  const store = new GraphStore({
    id: 'kinds-wf',
    name: 'Kinds WF',
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} },
      { id: 'n_log', type: 'core.log', label: 'Log', position: { x: 200, y: 0 }, config: { message: 'a' } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_log', toPort: 'exec.in' }
    ]
  });

  const events = [];
  store.subscribe((_wf, kind) => events.push(kind));

  store.moveNode('n_log', 250, 10, false);
  assert.equal(store.isDirty, true);
  assert.equal(events.at(-1), 'layout');

  store.moveNode('n_log', 200, 0, false);
  store.commitSnapshot();
  assert.equal(store.isDirty, false);

  store.moveNodes({ n_log: { x: 260, y: 20 } }, false);
  store.commitSnapshot();
  assert.equal(store.isDirty, true);
  assert.equal(events.at(-1), 'layout');

  store.updateEdge('e1', { label: 'go' }, false);
  assert.equal(events.at(-1), 'layout');
  store.commitSnapshot();

  store.updateNode('n_log', { config: { message: 'b' } });
  assert.equal(events.at(-1), 'graph');

  store.undo();
  assert.equal(events.at(-1), 'graph');
});

test('GraphStore.updateNode coalesces text edits per coalesceKey into single undo entries', () => {
  const store = new GraphStore({
    id: 'coalesce-wf',
    name: 'Coalesce WF',
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} },
      { id: 'n_log', type: 'core.log', label: 'Log', position: { x: 200, y: 0 }, config: { message: '' } }
    ],
    edges: []
  });

  store.updateNode('n_log', { config: { message: 'h' } }, { recordHistory: false, coalesceKey: 'n_log:message' });
  store.updateNode('n_log', { config: { message: 'he' } }, { recordHistory: false, coalesceKey: 'n_log:message' });
  store.updateNode('n_log', { config: { message: 'hello' } }, { recordHistory: false, coalesceKey: 'n_log:message' });
  assert.equal(store.isDirty, true);
  assert.equal(store.undoCount, 0);

  store.commitSnapshot();
  assert.equal(store.undoCount, 1);
  assert.equal(store.getNode('n_log').config.message, 'hello');

  // Switching coalesceKey flushes previous edit into its own undo entry.
  store.updateNode('n_log', { config: { message: 'world' } }, { recordHistory: false, coalesceKey: 'n_log:message' });
  store.updateNode('n_log', { label: 'Log Step' }, { recordHistory: false, coalesceKey: 'n_log:label' });
  store.commitSnapshot();
  assert.equal(store.undoCount, 3);

  assert.equal(store.undo(), true);
  assert.equal(store.getNode('n_log').label, 'Log');
  assert.equal(store.getNode('n_log').config.message, 'world');

  assert.equal(store.undo(), true);
  assert.equal(store.getNode('n_log').config.message, 'hello');

  assert.equal(store.undo(), true);
  assert.equal(store.getNode('n_log').config.message, '');
});

test('GraphStore validates variable identifiers against spaces, punctuation, and prototype keys and supports atomic saveVariable', () => {
  assert.ok(RESERVED_VAR_NAMES.has('__proto__'));
  assert.ok(RESERVED_VAR_NAMES.has('constructor'));
  assert.ok(RESERVED_VAR_NAMES.has('prototype'));

  assert.equal(isValidVariableName('maxLoops'), true);
  assert.equal(isValidVariableName('_flag_1'), true);
  assert.equal(isValidVariableName(''), false);
  assert.equal(isValidVariableName('bad name'), false);
  assert.equal(isValidVariableName('bad-name'), false);
  assert.equal(isValidVariableName('1stVar'), false);
  assert.equal(isValidVariableName('__proto__'), false);
  assert.equal(isValidVariableName('constructor'), false);
  assert.equal(isValidVariableName('prototype'), false);

  const store = new GraphStore({
    id: 'var-wf',
    name: 'Var WF',
    nodes: [{ id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} }],
    edges: [],
    variables: {}
  });

  assert.equal(store.addVariable('bad name', { type: 'string', default: '' }), false);
  assert.equal(store.addVariable('__proto__', { type: 'string', default: '' }), false);
  assert.equal(store.addVariable('constructor', { type: 'string', default: '' }), false);
  assert.equal(store.addVariable('prototype', { type: 'string', default: '' }), false);
  assert.equal(store.addVariable('count', { type: 'int', default: 1 }), true);
  assert.equal(store.renameVariable('count', 'bad-name'), false);
  assert.equal(store.renameVariable('count', '__proto__'), false);
  assert.equal(store.undoCount, 1);

  // Atomic rename + edit records exactly 1 undo step.
  assert.equal(store.saveVariable('count', 'totalRuns', { type: 'int', default: 5, label: 'Total Runs', exposed: true }), true);
  assert.equal(store.undoCount, 2);
  assert.equal(store.workflow.variables.count, undefined);
  assert.equal(store.workflow.variables.totalRuns.default, 5);
  assert.equal(store.workflow.variables.totalRuns.label, 'Total Runs');

  assert.equal(store.undo(), true);
  assert.equal(store.workflow.variables.totalRuns, undefined);
  assert.equal(store.workflow.variables.count.default, 1);
});

test('commitSnapshot notifies listeners when pending drag or text edit reverts to clean saved state (B2)', () => {
  const store = new GraphStore(makeBaseWorkflow());
  const events = [];
  store.subscribe((_wf, kind) => events.push({ kind, isDirty: store.isDirty }));

  // Start batched move (dirty becomes true)
  store.moveNode('n_start', 100, 120, false);
  assert.equal(store.isDirty, true);
  // Revert to exact saved coordinates before commit
  store.moveNode('n_start', 40, 120, false);
  events.length = 0;

  const pushed = store.commitSnapshot();
  assert.equal(pushed, false);
  assert.equal(store.isDirty, false);
  assert.equal(events.length, 1);
  assert.equal(events[0].isDirty, false);
});
