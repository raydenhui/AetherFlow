import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  canOfferExtractSubWorkflow
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function mulberry32(seed) {
  let t = seed >>> 0;
  return () => {
    t += 0x6d2b79f5;
    let x = Math.imul(t ^ (t >>> 15), 1 | t);
    x ^= x + Math.imul(x ^ (x >>> 7), 61 | x);
    return ((x ^ (x >>> 14)) >>> 0) / 4294967296;
  };
}

function makeBranchingWorkflow() {
  return {
    schemaVersion: 1,
    id: 'branch-parent',
    name: 'Branch Parent',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 120 }, config: {} },
      { id: 'n_if', type: 'core.if', label: 'Check', position: { x: 240, y: 120 }, config: { condition: 'true' } },
      { id: 'n_a', type: 'core.log', label: 'True Branch', position: { x: 480, y: 40 }, config: { message: 'A' } },
      { id: 'n_b', type: 'core.log', label: 'False Branch', position: { x: 480, y: 200 }, config: { message: 'B' } },
      { id: 'n_end', type: 'core.log', label: 'Done', position: { x: 720, y: 120 }, config: { message: 'Done' } },
      { id: 'n_err', type: 'core.log', label: 'Recover', position: { x: 720, y: 280 }, config: { message: 'Err' } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_if', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n_if', fromPort: 'exec.true', toNode: 'n_a', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n_if', fromPort: 'exec.false', toNode: 'n_b', toPort: 'exec.in' },
      { id: 'e4', fromNode: 'n_a', fromPort: 'exec.out', toNode: 'n_end', toPort: 'exec.in' },
      { id: 'e5', fromNode: 'n_b', fromPort: 'exec.out', toNode: 'n_end', toPort: 'exec.in' },
      { id: 'e6', fromNode: 'n_if', fromPort: 'exec.error', toNode: 'n_err', toPort: 'exec.in' }
    ]
  };
}

test('canOfferExtractSubWorkflow validates single-entry, single-exit, and non-start rules', () => {
  const wf = makeBranchingWorkflow();

  // Valid: converged diamond subgraph with single entry (n_if), single normal exit (n_end), and single error exit (n_err)
  const diamond = canOfferExtractSubWorkflow(wf, new Set(['n_if', 'n_a', 'n_b']));
  assert.equal(diamond.ok, true);
  assert.deepEqual(diamond.nodeIds, ['n_if', 'n_a', 'n_b']);

  // Valid: single non-start node
  assert.equal(canOfferExtractSubWorkflow(wf, ['n_a']).ok, true);

  // Rejects empty selection and core.start
  assert.equal(canOfferExtractSubWorkflow(wf, []).ok, false);
  assert.equal(canOfferExtractSubWorkflow(wf, ['n_start', 'n_if']).ok, false);

  // Rejects multi-entry (n_a and n_b entered separately from n_if)
  const multiEntry = canOfferExtractSubWorkflow(wf, ['n_a', 'n_b']);
  assert.equal(multiEntry.ok, false);
  assert.match(multiEntry.reason, /entry/i);

  // Rejects multi-exit (n_if alone exits to both n_a and n_b)
  const multiExit = canOfferExtractSubWorkflow(wf, ['n_if']);
  assert.equal(multiExit.ok, false);
  assert.match(multiExit.reason, /exits/i);

  // Rejects unknown node ID
  assert.equal(canOfferExtractSubWorkflow(wf, ['n_does_not_exist']).ok, false);
});

test('GraphStore.replaceWorkflowGraph applies extracted parent in 1 undoable step and preserves dirty tracking', () => {
  const original = makeBranchingWorkflow();
  const store = new GraphStore(original);
  assert.equal(store.isDirty, false);
  assert.equal(store.canUndo, false);

  const extractedParent = {
    ...original,
    nodes: [
      original.nodes[0],
      {
        id: 'n_subWorkflow_1',
        type: 'core.subWorkflow',
        label: 'Extracted Check',
        position: { x: 400, y: 120 },
        config: { workflowId: 'extracted-check' }
      },
      original.nodes[4],
      original.nodes[5]
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_subWorkflow_1', toPort: 'exec.in' },
      { id: 'e4', fromNode: 'n_subWorkflow_1', fromPort: 'exec.out', toNode: 'n_end', toPort: 'exec.in' },
      { id: 'e6', fromNode: 'n_subWorkflow_1', fromPort: 'exec.error', toNode: 'n_err', toPort: 'exec.in' }
    ]
  };

  assert.equal(store.replaceWorkflowGraph(extractedParent, true), true);
  assert.equal(store.isDirty, true);
  assert.equal(store.undoCount, 1);
  assert.equal(store.workflow.nodes.length, 4);
  assert.ok(store.getNode('n_subWorkflow_1'));
  assert.equal(store.getNode('n_if'), null);

  // Single Ctrl+Z restores the exact pre-extraction parent cleanly
  assert.equal(store.undo(), true);
  assert.equal(store.isDirty, false);
  assert.equal(store.workflow.nodes.length, 6);
  assert.ok(store.getNode('n_if'));
  assert.equal(store.getNode('n_subWorkflow_1'), null);

  // Redo re-applies extraction cleanly
  assert.equal(store.redo(), true);
  assert.equal(store.isDirty, true);
  assert.ok(store.getNode('n_subWorkflow_1'));
});

test('seeded property: 50 random contiguous chain selections pass canOfferExtractSubWorkflow and 1-step undo/redo', () => {
  const rand = mulberry32(30302026);

  for (let t = 0; t < 50; t++) {
    const len = 3 + Math.floor(rand() * 6);
    const nodes = [{ id: 'n_start', type: 'core.start', position: { x: 40, y: 120 }, config: {} }];
    const edges = [];
    let prev = 'n_start';
    for (let i = 0; i < len; i++) {
      const id = `n_${i}`;
      nodes.push({ id, type: 'core.delay', position: { x: 240 + i * 180, y: 120 }, config: { durationMs: 100 } });
      edges.push({ id: `e_${i}`, fromNode: prev, fromPort: 'exec.out', toNode: id, toPort: 'exec.in' });
      prev = id;
    }

    const wf = { schemaVersion: 1, id: `chain-${t}`, name: `Chain ${t}`, requiredPacks: ['core.builtin'], variables: {}, nodes, edges };
    const start = Math.floor(rand() * len);
    const end = start + Math.floor(rand() * (len - start));
    const sel = [];
    for (let k = start; k <= end; k++) sel.push(`n_${k}`);

    const check = canOfferExtractSubWorkflow(wf, sel);
    assert.equal(check.ok, true, `Expected contiguous chain slice ${sel.join(',')} to be extractable`);

    const store = new GraphStore(wf);
    const selSet = new Set(sel);
    const nextParent = {
      ...wf,
      nodes: [...nodes.filter((n) => !selSet.has(n.id)), { id: 'n_sub_1', type: 'core.subWorkflow', position: { x: 400, y: 120 }, config: { workflowId: `sub-${t}` } }],
      edges: edges.filter((e) => !selSet.has(e.fromNode) && !selSet.has(e.toNode))
    };

    assert.equal(store.replaceWorkflowGraph(nextParent), true);
    assert.equal(store.undoCount, 1);
    assert.equal(store.undo(), true);
    assert.equal(store.workflow.nodes.length, wf.nodes.length);
    assert.equal(store.isDirty, false);
  }
});
