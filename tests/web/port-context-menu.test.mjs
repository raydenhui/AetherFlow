import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  canReachNode,
  computeConnectedNodePosition,
  getConnectableTargets
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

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

const SCHEMAS = new Map([
  ['core.start', {
    typeId: 'core.start',
    displayName: 'Start',
    execInputs: [],
    execOutputs: [{ id: 'exec.out', label: 'Out' }],
    parameters: []
  }],
  ['core.while', {
    typeId: 'core.while',
    displayName: 'While Loop',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [
      { id: 'exec.body', label: 'Body' },
      { id: 'exec.done', label: 'Done' },
      { id: 'exec.error', label: 'OnError' }
    ],
    parameters: [{ key: 'condition', defaultValue: 'true' }]
  }],
  ['core.if', {
    typeId: 'core.if',
    displayName: 'If Branch',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [
      { id: 'exec.true', label: 'True' },
      { id: 'exec.false', label: 'False' },
      { id: 'exec.error', label: 'OnError' }
    ],
    parameters: [{ key: 'condition', defaultValue: 'true' }]
  }],
  ['core.log', {
    typeId: 'core.log',
    displayName: 'Log Message',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [{ id: 'exec.out', label: 'Out' }],
    parameters: [{ key: 'message', defaultValue: 'hi' }]
  }],
  ['core.return', {
    typeId: 'core.return',
    displayName: 'Return',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [{ id: 'exec.error', label: 'OnError' }],
    parameters: []
  }]
]);

function makeTestWorkflow() {
  return {
    schemaVersion: 1,
    id: 'port-ctx-wf',
    name: 'Port Context Menu Workflow',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 100 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_while', type: 'core.while', label: 'Main Loop', position: { x: 340, y: 100 }, config: { condition: 'true' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_if', type: 'core.if', label: 'Check Item', position: { x: 700, y: 100 }, config: { condition: 'true' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_log', type: 'core.log', label: 'Log Step', position: { x: 1060, y: 100 }, config: { message: 'step' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_orphan', type: 'core.log', label: 'Orphan Log', position: { x: 1060, y: 360 }, config: { message: 'orphan' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_ghost', type: 'ext.unknown.action', label: 'Ghost Action', position: { x: 1420, y: 100 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_while', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n_while', fromPort: 'exec.body', toNode: 'n_if', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n_if', fromPort: 'exec.true', toNode: 'n_log', toPort: 'exec.in' },
      { id: 'e4', fromNode: 'n_log', fromPort: 'exec.out', toNode: 'n_ghost', toPort: 'custom.in' }
    ]
  };
}

test('canReachNode performs BFS reachability across DAG, cycles, and malformed inputs', () => {
  const wf = makeTestWorkflow();
  assert.equal(canReachNode(wf, 'n_start', 'n_ghost'), true);
  assert.equal(canReachNode(wf, 'n_while', 'n_log'), true);
  assert.equal(canReachNode(wf, 'n_log', 'n_while'), false);
  assert.equal(canReachNode(wf, 'n_start', 'n_orphan'), false);
  assert.equal(canReachNode(wf, 'n_log', 'n_log'), true);
  assert.equal(canReachNode(wf, 'n_start', 'missing'), false);
  assert.equal(canReachNode(null, 'n_start', 'n_log'), false);
});

test('getConnectableTargets for output port excludes self and core.start, boosts loop nodes, flags cycles, and resolves Ghost ports', () => {
  const wf = makeTestWorkflow();
  const res = getConnectableTargets(wf, { nodeId: 'n_log', portId: 'exec.out', dir: 'out' }, SCHEMAS);

  assert.equal(res.existingOutEdge.id, 'e4');
  assert.equal(res.existingOutTargetLabel, 'Ghost Action');

  // Must not include self (n_log) or core.start (zero execInputs)
  assert.equal(res.items.some(i => i.nodeId === 'n_log'), false);
  assert.equal(res.items.some(i => i.nodeId === 'n_start'), false);

  // Groups: Suggested / Downstream -> Loop Back (Cycle) -> Already Connected
  assert.deepEqual(res.groups.map(g => g.id), ['suggested', 'loopBack', 'alreadyConnected']);

  // Orphan is suggested (not creating a cycle)
  const suggestedIds = res.groups.find(g => g.id === 'suggested').items.map(i => i.nodeId);
  assert.deepEqual(suggestedIds, ['n_orphan']);
  assert.equal(res.groups.find(g => g.id === 'suggested').items[0].willReplaceExistingOutEdge, true);

  // Loop Back boosts core.while to the top ahead of core.if
  const loopGroup = res.groups.find(g => g.id === 'loopBack');
  assert.equal(loopGroup.items[0].nodeId, 'n_while');
  assert.equal(loopGroup.items[0].wouldCreateCycle, true);
  assert.equal(loopGroup.items[1].nodeId, 'n_if');

  // Already Connected contains Ghost Node with inferred port custom.in
  const connected = res.groups.find(g => g.id === 'alreadyConnected').items[0];
  assert.equal(connected.nodeId, 'n_ghost');
  assert.equal(connected.portId, 'custom.in');
  assert.equal(connected.isCurrentTarget, true);
  assert.equal(connected.willReplaceExistingOutEdge, false);
});

test('getConnectableTargets for input port lists named output ports, excludes already-wired edge, and marks rewires and cycles', () => {
  const wf = makeTestWorkflow();
  const res = getConnectableTargets(wf, { nodeId: 'n_log', portId: 'exec.in', dir: 'in' }, SCHEMAS);

  // Excludes self (n_log) and exact already-wired (n_if, exec.true)
  assert.equal(res.items.some(i => i.nodeId === 'n_log'), false);
  assert.equal(res.items.some(i => i.nodeId === 'n_if' && i.portId === 'exec.true'), false);

  // Includes named free output ports such as If.False, If.OnError, While.Done, While.OnError, Orphan.Out
  const freeGroup = res.groups.find(g => g.id === 'free');
  assert.ok(freeGroup);
  assert.ok(freeGroup.items.some(i => i.nodeId === 'n_if' && i.portId === 'exec.false' && i.portLabel === 'False'));
  assert.ok(freeGroup.items.some(i => i.nodeId === 'n_while' && i.portId === 'exec.done' && i.portLabel === 'Done'));
  assert.ok(freeGroup.items.some(i => i.nodeId === 'n_orphan' && i.portId === 'exec.out'));

  // Wired Output Ports group marks existingTargetLabel
  const wiredGroup = res.groups.find(g => g.id === 'wired');
  assert.ok(wiredGroup);
  const whileBody = wiredGroup.items.find(i => i.nodeId === 'n_while' && i.portId === 'exec.body');
  assert.ok(whileBody);
  assert.equal(whileBody.existingTargetNodeId, 'n_if');
  assert.equal(whileBody.existingTargetLabel, 'Check Item');

  // Downstream Ghost node output is marked as Loop Back (Cycle) because n_log reaches n_ghost
  const loopGroup = res.groups.find(g => g.id === 'loopBack');
  assert.ok(loopGroup);
  assert.ok(loopGroup.items.some(i => i.nodeId === 'n_ghost' && i.wouldCreateCycle === true));
});

test('computeConnectedNodePosition fans out branch ports, places input upstream to the left, and avoids collisions', () => {
  const wf = makeTestWorkflow();
  const measure = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 284, h: 180 });

  // Output port rank 0 (exec.true) collides with n_log at (1060, 100) -> steps vertically below
  const posTrue = computeConnectedNodePosition(
    wf,
    { nodeId: 'n_if', portId: 'exec.true', dir: 'out' },
    SCHEMAS.get('core.log'),
    measure
  );
  assert.equal(posTrue.x, 700 + 284 + 104);
  assert.ok(posTrue.y >= 100 + 180 + 16, `expected collision step below n_log, got y=${posTrue.y}`);

  // Output port rank 1 (exec.false) fans down +140px; rank 2 (exec.error) fans down +240px
  const posFalse = computeConnectedNodePosition(
    wf,
    { nodeId: 'n_while', portId: 'exec.done', dir: 'out' },
    SCHEMAS.get('core.log'),
    measure
  );
  assert.ok(posFalse.y >= 100 + 140);

  const posErr = computeConnectedNodePosition(
    wf,
    { nodeId: 'n_while', portId: 'exec.error', dir: 'out' },
    SCHEMAS.get('core.log'),
    measure
  );
  assert.ok(posErr.y >= 100 + 240);

  // Input port places new node to the left of n_orphan (1060 - 284 - 104 = 672)
  const posIn = computeConnectedNodePosition(
    wf,
    { nodeId: 'n_orphan', portId: 'exec.in', dir: 'in' },
    SCHEMAS.get('core.log'),
    measure,
    { snapToGrid: true }
  );
  assert.equal(posIn.x % 24, 0);
  assert.equal(posIn.y % 24, 0);
  assert.ok(posIn.x < 1060 - 284);
});

test('GraphStore.addAndConnectNode spawns, wires, allows terminal Return on output, rejects terminal on input, and undoes in 1 step', () => {
  const store = new GraphStore(makeTestWorkflow());
  const beforeJson = JSON.stringify(store.workflow);

  // Output port allows terminal core.return (zero normal outputs) and replaces existing out edge atomically
  const resOut = store.addAndConnectNode(
    { nodeId: 'n_log', portId: 'exec.out', dir: 'out' },
    SCHEMAS.get('core.return'),
    { timeoutMs: 5000, maxRetries: 1 }
  );
  assert.ok(resOut);
  assert.equal(resOut.node.type, 'core.return');
  assert.equal(resOut.edge.fromNode, 'n_log');
  assert.equal(resOut.edge.fromPort, 'exec.out');
  assert.equal(resOut.edge.toNode, resOut.node.id);
  assert.equal(resOut.edge.toPort, 'exec.in');
  // Replaced old e4 edge
  assert.equal(store.getEdge('e4'), null);
  assert.equal(store.undoCount, 1);

  assert.equal(store.undo(), true);
  assert.equal(JSON.stringify(store.workflow), beforeJson);

  // Input port rejects core.return (no normal exec output) and rejects core.start
  assert.equal(store.addAndConnectNode({ nodeId: 'n_orphan', portId: 'exec.in', dir: 'in' }, SCHEMAS.get('core.return')), null);
  assert.equal(store.addAndConnectNode({ nodeId: 'n_orphan', portId: 'exec.in', dir: 'in' }, SCHEMAS.get('core.start')), null);
  assert.equal(store.undoCount, 0);

  // Input port accepts branching core.if and wires its primary non-error output (exec.true)
  const resIn = store.addAndConnectNode(
    { nodeId: 'n_orphan', portId: 'exec.in', dir: 'in' },
    SCHEMAS.get('core.if')
  );
  assert.ok(resIn);
  assert.equal(resIn.edge.fromNode, resIn.node.id);
  assert.equal(resIn.edge.fromPort, 'exec.true');
  assert.equal(resIn.edge.toNode, 'n_orphan');
  assert.equal(resIn.edge.toPort, 'exec.in');
  assert.equal(store.undoCount, 1);

  assert.equal(store.undo(), true);
  assert.equal(JSON.stringify(store.workflow), beforeJson);
});

test('GraphStore.disconnectPort removes all edges on a specific port in 1 undo step without disturbing sibling ports', () => {
  const wf = makeTestWorkflow();
  // Add a second incoming wire to n_log (fan-in = 2) and an edge on n_while.exec.done
  wf.edges.push(
    { id: 'e5', fromNode: 'n_orphan', fromPort: 'exec.out', toNode: 'n_log', toPort: 'exec.in' },
    { id: 'e6', fromNode: 'n_while', fromPort: 'exec.done', toNode: 'n_orphan', toPort: 'exec.in' }
  );
  const store = new GraphStore(wf);

  // Disconnect n_log's input port removes both e3 and e5 in 1 undo step while preserving e4 (n_log's output!)
  assert.equal(store.disconnectPort('n_log', 'exec.in', 'in'), 2);
  assert.equal(store.undoCount, 1);
  assert.equal(store.getEdge('e3'), null);
  assert.equal(store.getEdge('e5'), null);
  assert.ok(store.getEdge('e4'));

  // Disconnect n_while's exec.body only removes e2, leaving e6 (exec.done) and e1 (exec.in) intact
  assert.equal(store.disconnectPort('n_while', 'exec.body', 'out'), 1);
  assert.equal(store.getEdge('e2'), null);
  assert.ok(store.getEdge('e6'));
  assert.ok(store.getEdge('e1'));

  // Disconnecting empty port returns 0 with zero undo entries
  assert.equal(store.disconnectPort('n_while', 'exec.error', 'out'), 0);
  assert.equal(store.undoCount, 2);

  store.undo();
  store.undo();
  assert.equal(store.workflow.edges.length, 6);
});

test('seeded property: 80 random addAndConnectNode placements produce zero overlaps and atomic 1-step undo', () => {
  const rng = mulberry32(0xAE7F3101);
  const measure = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 284, h: 180 });

  for (let seed = 0; seed < 80; seed++) {
    const wf = makeTestWorkflow();
    // Add a few random blocker cards around n_if and n_orphan
    for (let k = 0; k < 4; k++) {
      wf.nodes.push({
        id: `n_blk_${k}`,
        type: 'core.log',
        label: `Blocker ${k}`,
        position: { x: 650 + Math.floor(rng() * 500), y: 60 + Math.floor(rng() * 420) },
        config: {},
        resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
      });
    }
    const store = new GraphStore(wf);
    const before = JSON.stringify(store.workflow);
    const dir = seed % 2 === 0 ? 'out' : 'in';
    const source = dir === 'out'
      ? { nodeId: 'n_if', portId: seed % 4 === 0 ? 'exec.false' : 'exec.error', dir: 'out' }
      : { nodeId: 'n_orphan', portId: 'exec.in', dir: 'in' };

    const created = store.addAndConnectNode(source, SCHEMAS.get('core.log'), {
      measureFn: measure,
      snapToGrid: seed % 3 === 0
    });
    assert.ok(created, `seed ${seed} failed`);
    assert.equal(store.undoCount, 1);

    // Verify new card does not overlap any existing card
    const nw = 284;
    const nh = 180;
    for (const other of store.workflow.nodes) {
      if (other.id === created.node.id) continue;
      const d = measure(other);
      const ov = created.node.position.x < other.position.x + d.w &&
        created.node.position.x + nw > other.position.x &&
        created.node.position.y < other.position.y + d.h &&
        created.node.position.y + nh > other.position.y;
      assert.equal(ov, false, `overlap with ${other.id} on seed ${seed}`);
    }

    assert.equal(store.undo(), true);
    assert.equal(JSON.stringify(store.workflow), before);
  }
});
