import test from 'node:test';
import assert from 'node:assert/strict';

import {
  GraphStore,
  computeToggleMuteTarget
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function createSampleWorkflow() {
  return {
    schemaVersion: 1,
    id: 'wf-debug-modes',
    name: 'Debug Modes Test',
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 100 }, config: {} },
      { id: 'n_1', type: 'core.log', label: 'Step 1', position: { x: 300, y: 100 }, config: { message: '1' } },
      { id: 'n_2', type: 'core.delay', label: 'Step 2', position: { x: 560, y: 100 }, config: { durationMs: 100 } },
      { id: 'n_3', type: 'core.log', label: 'Step 3', position: { x: 820, y: 100 }, config: { message: '3' } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_1', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n_1', fromPort: 'exec.out', toNode: 'n_2', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n_2', fromPort: 'exec.out', toNode: 'n_3', toPort: 'exec.in' }
    ]
  };
}

test('GraphStore.setNodesDisabled mutes/unmutes multi-selection in 1 atomic undo step and protects core.start', () => {
  const store = new GraphStore();
  store.load(createSampleWorkflow());

  const res = store.setNodesDisabled(['n_start', 'n_1', 'n_2'], true);
  assert.deepEqual(res.updatedIds, ['n_1', 'n_2']);
  assert.equal(res.skippedStart, true);
  assert.equal(res.disabled, true);
  assert.equal(store.getNode('n_start').disabled, undefined);
  assert.equal(store.getNode('n_1').disabled, true);
  assert.equal(store.getNode('n_2').disabled, true);
  assert.equal(store.getNode('n_3').disabled, undefined);
  assert.equal(store.canUndo, true);

  // Calling again with same state is a no-op (no duplicate undo snapshot)
  const noop = store.setNodesDisabled(['n_1', 'n_2'], true);
  assert.deepEqual(noop.updatedIds, []);

  // 1 atomic undo restores both nodes cleanly
  assert.equal(store.undo(), true);
  assert.equal(store.getNode('n_1').disabled, undefined);
  assert.equal(store.getNode('n_2').disabled, undefined);
  assert.equal(store.canUndo, false);

  // Redo reapplies both mutes
  assert.equal(store.redo(), true);
  assert.equal(store.getNode('n_1').disabled, true);
  assert.equal(store.getNode('n_2').disabled, true);

  // Unmuting deletes the disabled property so false is omitted from JSON
  const unmuted = store.setNodesDisabled(['n_1', 'n_2'], false);
  assert.deepEqual(unmuted.updatedIds, ['n_1', 'n_2']);
  assert.equal(Object.prototype.hasOwnProperty.call(store.getNode('n_1'), 'disabled'), false);
  assert.equal(Object.prototype.hasOwnProperty.call(store.getNode('n_2'), 'disabled'), false);
});

test('computeToggleMuteTarget mutes when any eligible node is enabled and unmutes when all are muted', () => {
  const wf = createSampleWorkflow();
  const t1 = computeToggleMuteTarget(wf, ['n_start', 'n_1', 'n_2']);
  assert.deepEqual(t1.eligibleIds, ['n_1', 'n_2']);
  assert.equal(t1.nextDisabled, true);

  wf.nodes[1].disabled = true;
  const t2 = computeToggleMuteTarget(wf, ['n_1', 'n_2']);
  assert.equal(t2.nextDisabled, true);

  wf.nodes[2].disabled = true;
  const t3 = computeToggleMuteTarget(wf, ['n_start', 'n_1', 'n_2']);
  assert.equal(t3.nextDisabled, false);

  const startOnly = computeToggleMuteTarget(wf, ['n_start']);
  assert.deepEqual(startOnly.eligibleIds, []);
  assert.equal(startOnly.nextDisabled, false);
});

test('seeded property: random mute/unmute/undo/redo sequences preserve core.start guard and clean JSON', () => {
  let seed = 34034;
  const nextRand = () => {
    seed = (seed * 1664525 + 1013904223) >>> 0;
    return seed / 0x100000000;
  };

  const store = new GraphStore();
  store.load(createSampleWorkflow());
  const allIds = ['n_start', 'n_1', 'n_2', 'n_3'];

  for (let step = 0; step < 60; step++) {
    const roll = nextRand();
    if (roll < 0.65) {
      const subset = allIds.filter(() => nextRand() < 0.6);
      const target = computeToggleMuteTarget(store.workflow, subset);
      store.setNodesDisabled(subset, target.nextDisabled);
    } else if (roll < 0.85) {
      store.undo();
    } else {
      store.redo();
    }

    assert.equal(Boolean(store.getNode('n_start').disabled), false);
    for (const node of store.workflow.nodes) {
      if (Object.prototype.hasOwnProperty.call(node, 'disabled')) {
        assert.equal(node.disabled, true);
      }
    }
  }
});
