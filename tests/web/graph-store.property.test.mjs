import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  parseConfigValue,
  computeFitView,
  normalizeVarDirection,
  getLoopClearanceY,
  MIN_STUCK_WATCHDOG_THRESHOLD,
  MAX_STUCK_WATCHDOG_THRESHOLD,
  VALID_TRIGGER_KINDS,
  VALID_CONFLICT_POLICIES
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function createMulberry32(seed) {
  let a = seed >>> 0;
  return function next() {
    a |= 0;
    a = (a + 0x6D2B79F5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function randInt(rng, min, maxExclusive) {
  return min + Math.floor(rng() * (maxExclusive - min));
}

const SCHEMAS = [
  {
    typeId: 'core.log',
    displayName: 'Log',
    execInputs: ['exec.in'],
    execOutputs: ['exec.out'],
    parameters: [{ key: 'message', defaultValue: 'msg' }]
  },
  {
    typeId: 'core.if',
    displayName: 'If',
    execInputs: ['exec.in'],
    execOutputs: ['exec.true', 'exec.false', 'exec.error'],
    parameters: [{ key: 'condition', defaultValue: 'true' }]
  },
  {
    typeId: 'core.delay',
    displayName: 'Delay',
    execInputs: ['exec.in'],
    execOutputs: ['exec.out'],
    parameters: [{ key: 'durationMs', defaultValue: 100 }]
  },
  {
    typeId: 'pack.ghostNode',
    displayName: 'Ghost',
    execInputs: ['exec.in'],
    execOutputs: ['exec.out', 'exec.error'],
    parameters: [{ key: 'raw', defaultValue: 1 }]
  }
];

function createSeedWorkflow() {
  return {
    schemaVersion: 1,
    id: 'prop-wf',
    name: 'Property Workflow',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {
      v0: { type: 'int', default: 1, exposed: true, label: 'v0' }
    },
    nodes: [
      {
        id: 'n_start',
        type: 'core.start',
        label: 'Start',
        position: { x: 40, y: 100 },
        config: {},
        resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
      }
    ],
    edges: []
  };
}

function assertGraphInvariants(wf, context) {
  assert.ok(wf && Array.isArray(wf.nodes) && Array.isArray(wf.edges), `${context}: workflow missing arrays`);

  const nodeIds = new Set();
  let startCount = 0;
  for (const n of wf.nodes) {
    assert.ok(typeof n.id === 'string' && n.id.length > 0, `${context}: empty node id`);
    assert.equal(nodeIds.has(n.id), false, `${context}: duplicate node id ${n.id}`);
    nodeIds.add(n.id);
    if (n.type === 'core.start') startCount++;
    assert.ok(Number.isFinite(n.position.x) && Number.isFinite(n.position.y), `${context}: non-finite pos`);
  }
  assert.equal(startCount, 1, `${context}: expected exactly 1 core.start, got ${startCount}`);

  const edgeIds = new Set();
  const outPorts = new Set();
  for (const e of wf.edges) {
    assert.ok(typeof e.id === 'string' && e.id.length > 0, `${context}: empty edge id`);
    assert.equal(edgeIds.has(e.id), false, `${context}: duplicate edge id ${e.id}`);
    edgeIds.add(e.id);
    assert.equal(nodeIds.has(e.fromNode), true, `${context}: dangling edge fromNode ${e.fromNode}`);
    assert.equal(nodeIds.has(e.toNode), true, `${context}: dangling edge toNode ${e.toNode}`);
    assert.notEqual(e.fromNode, e.toNode, `${context}: self-loop on ${e.fromNode}`);

    const portKey = `${e.fromNode}::${e.fromPort}`;
    assert.equal(outPorts.has(portKey), false, `${context}: duplicate outgoing edge on ${portKey}`);
    outPorts.add(portKey);
  }

  if (Array.isArray(wf.annotations)) {
    const annIds = new Set();
    for (const a of wf.annotations) {
      assert.ok(typeof a.id === 'string' && a.id.length > 0, `${context}: empty annotation id`);
      assert.equal(annIds.has(a.id), false, `${context}: duplicate annotation id ${a.id}`);
      annIds.add(a.id);
      assert.ok(Number.isFinite(a.position.x) && Number.isFinite(a.position.y), `${context}: non-finite annotation pos`);
    }
  }

  if (Array.isArray(wf.triggers)) {
    const trigIds = new Set();
    for (const t of wf.triggers) {
      assert.ok(typeof t.id === 'string' && t.id.length > 0, `${context}: empty trigger id`);
      assert.equal(trigIds.has(t.id), false, `${context}: duplicate trigger id ${t.id}`);
      trigIds.add(t.id);
      assert.ok(VALID_TRIGGER_KINDS.includes(t.kind), `${context}: invalid trigger kind ${t.kind}`);
      assert.ok(VALID_CONFLICT_POLICIES.includes(t.conflictPolicy), `${context}: invalid conflict policy ${t.conflictPolicy}`);
    }
  }
}

function executeMutationCommand(store, rng, stepIdx, op) {
  const wf = store.workflow;

  switch (op) {
    case 0: {
      const schema = SCHEMAS[randInt(rng, 0, SCHEMAS.length)];
      store.addNode(schema, { x: randInt(rng, 0, 1000), y: randInt(rng, 0, 600) });
      break;
    }
    case 1: {
      const node = wf.nodes[randInt(rng, 0, wf.nodes.length)];
      if (rng() < 0.5) {
        store.moveNode(node.id, randInt(rng, 0, 1000), randInt(rng, 0, 600), true);
      } else {
        store.moveNode(node.id, randInt(rng, 0, 1000), randInt(rng, 0, 600), false);
        store.moveNode(node.id, randInt(rng, 0, 1000), randInt(rng, 0, 600), false);
        store.commitSnapshot();
      }
      break;
    }
    case 2: {
      if (wf.nodes.length >= 2) {
        const from = wf.nodes[randInt(rng, 0, wf.nodes.length)];
        const to = wf.nodes[randInt(rng, 0, wf.nodes.length)];
        const outPorts = from.type === 'core.if' ? ['exec.true', 'exec.false', 'exec.error'] : ['exec.out'];
        const port = outPorts[randInt(rng, 0, outPorts.length)];
        store.connect(from.id, port, to.id, 'exec.in');
      }
      break;
    }
    case 3: {
      const node = wf.nodes[randInt(rng, 0, wf.nodes.length)];
      store.updateNode(node.id, {
        label: `L-${stepIdx}`,
        config: { custom: stepIdx }
      });
      break;
    }
    case 4: {
      const node = wf.nodes[randInt(rng, 0, wf.nodes.length)];
      store.deleteNode(node.id);
      break;
    }
    case 5: {
      if (wf.edges.length > 0) {
        const edge = wf.edges[randInt(rng, 0, wf.edges.length)];
        store.deleteEdge(edge.id);
      }
      break;
    }
    case 6: {
      if (wf.nodes.length >= 2 && wf.nodes.length < 18) {
        const subset = wf.nodes.filter(() => rng() < 0.4).map(n => n.id);
        store.duplicateNodes(subset, { x: 25, y: 25 });
      }
      break;
    }
    case 7: {
      const varNames = Object.keys(wf.variables);
      if (rng() < 0.5 || varNames.length === 0) {
        store.addVariable(`var_${stepIdx}`, { type: 'int', default: stepIdx });
      } else {
        const pick = varNames[randInt(rng, 0, varNames.length)];
        if (rng() < 0.5) store.updateVariable(pick, { default: stepIdx });
        else store.deleteVariable(pick);
      }
      break;
    }
    case 8: {
      if (wf.edges.length > 0 && wf.nodes.length < 20) {
        const edge = wf.edges[randInt(rng, 0, wf.edges.length)];
        const schema = SCHEMAS[randInt(rng, 0, SCHEMAS.length)];
        store.insertNodeOnEdge(edge.id, schema, { x: randInt(rng, 100, 900), y: randInt(rng, 80, 500) });
      }
      break;
    }
    case 9: {
      if (wf.nodes.length < 20) {
        const src = wf.nodes[randInt(rng, 0, wf.nodes.length)];
        const outPort = src.type === 'core.if' ? 'exec.true' : 'exec.out';
        const schema = SCHEMAS[randInt(rng, 0, SCHEMAS.length)];
        store.addAndConnectNode({ nodeId: src.id, portId: outPort, dir: 'out' }, schema);
      }
      break;
    }
    case 10: {
      const subset = wf.nodes.filter(() => rng() < 0.5);
      if (subset.length > 0) {
        const map = {};
        for (const n of subset) {
          map[n.id] = { x: randInt(rng, 0, 1000), y: randInt(rng, 0, 600) };
        }
        store.moveNodes(map, true);
      }
      break;
    }
    case 11: {
      const subset = wf.nodes.filter(() => rng() < 0.35).map(n => n.id);
      if (subset.length > 0) store.deleteNodes(subset);
      break;
    }
    case 12: {
      const subset = wf.nodes.filter(() => rng() < 0.45).map(n => n.id);
      if (subset.length > 0) store.disconnectNodes(subset, { externalOnly: rng() < 0.5 });
      break;
    }
    case 13: {
      const subset = wf.nodes.filter(() => rng() < 0.6).map(n => n.id);
      const modes = ['left', 'centerX', 'right', 'top', 'middleY', 'bottom'];
      if (subset.length >= 2) store.alignNodes(subset, modes[randInt(rng, 0, modes.length)]);
      break;
    }
    case 14: {
      const subset = wf.nodes.filter(() => rng() < 0.5).map(n => n.id);
      if (subset.length > 0) store.setNodesDisabled(subset, rng() < 0.5);
      break;
    }
    case 15: {
      const anns = Array.isArray(wf.annotations) ? wf.annotations : [];
      if (anns.length === 0 || rng() < 0.45) {
        store.addAnnotation({
          kind: rng() < 0.5 ? 'note' : 'frame',
          title: `Note ${stepIdx}`,
          text: `t-${stepIdx}`,
          position: { x: randInt(rng, 0, 600), y: randInt(rng, 0, 400) }
        });
      } else {
        const pick = anns[randInt(rng, 0, anns.length)];
        if (rng() < 0.6) {
          const movedNodes = new Map();
          const sample = wf.nodes[randInt(rng, 0, wf.nodes.length)];
          movedNodes.set(sample.id, { x: sample.position.x + 15, y: sample.position.y + 10 });
          store.moveAnnotationWithNodes(pick.id, pick.position.x + 15, pick.position.y + 10, movedNodes, true);
        } else {
          store.deleteAnnotation(pick.id);
        }
      }
      break;
    }
    case 16: {
      const trigs = Array.isArray(wf.triggers) ? wf.triggers : [];
      if (trigs.length === 0 || rng() < 0.45) {
        const kind = VALID_TRIGGER_KINDS[randInt(rng, 0, VALID_TRIGGER_KINDS.length)];
        const conflictPolicy = VALID_CONFLICT_POLICIES[randInt(rng, 0, VALID_CONFLICT_POLICIES.length)];
        store.addTrigger({
          kind,
          conflictPolicy,
          condition: 'character.isLoggedIn',
          intervalMs: 5000,
          hotkey: 'F9',
          chatPattern: 'hello'
        });
      } else {
        const pick = trigs[randInt(rng, 0, trigs.length)];
        if (rng() < 0.55) {
          store.updateTrigger(pick.id, { enabled: rng() < 0.5, conflictPolicy: VALID_CONFLICT_POLICIES[randInt(rng, 0, VALID_CONFLICT_POLICIES.length)] });
        } else {
          store.removeTrigger(pick.id);
        }
      }
      break;
    }
  }
}

function executeRandomCommand(store, rng, stepIdx) {
  const op = randInt(rng, 0, 19);
  if (op === 17) {
    store.undo();
  } else if (op === 18) {
    store.redo();
  } else {
    executeMutationCommand(store, rng, stepIdx, op);
  }
}

test('200 seeded random command sequences preserve graph, annotation, and trigger invariants after every op', () => {
  const rng = createMulberry32(0xAE7F1001);

  for (let seq = 0; seq < 200; seq++) {
    const store = new GraphStore(createSeedWorkflow(), { maxHistory: 200 });
    const steps = randInt(rng, 25, 45);

    for (let s = 0; s < steps; s++) {
      executeRandomCommand(store, rng, s);
      assertGraphInvariants(store.workflow, `seq=${seq} step=${s}`);
    }
  }
});

test('undo x N restores exact initial JSON and redo x N restores exact final JSON across 200 seeded sequences', () => {
  const rng = createMulberry32(0xAE7F1002);

  for (let seq = 0; seq < 200; seq++) {
    const store = new GraphStore(createSeedWorkflow(), { maxHistory: 500 });
    const initialJson = JSON.stringify(store.workflow);
    const steps = randInt(rng, 12, 30);

    for (let s = 0; s < steps; s++) {
      const op = randInt(rng, 0, 17);
      executeMutationCommand(store, rng, s, op);
      assertGraphInvariants(store.workflow, `undo-seq=${seq} step=${s}`);
    }

    const finalJson = JSON.stringify(store.workflow);
    const totalUndos = store.undoCount;

    let undone = 0;
    while (store.canUndo) {
      assert.equal(store.undo(), true);
      assertGraphInvariants(store.workflow, `undo-seq=${seq} undo=${undone}`);
      undone++;
    }

    assert.equal(undone, totalUndos);
    assert.equal(JSON.stringify(store.workflow), initialJson);
    assert.equal(store.isDirty, false);

    let redone = 0;
    while (store.canRedo) {
      assert.equal(store.redo(), true);
      assertGraphInvariants(store.workflow, `undo-seq=${seq} redo=${redone}`);
      redone++;
    }

    assert.equal(redone, totalUndos);
    assert.equal(JSON.stringify(store.workflow), finalJson);
  }
});

test('copy/paste across 100 seeded subgraphs never creates duplicate IDs or dangling edges', () => {
  const rng = createMulberry32(0xAE7F1003);

  for (let seq = 0; seq < 100; seq++) {
    const store = new GraphStore(createSeedWorkflow());
    const added = [];
    for (let i = 0; i < 6; i++) {
      added.push(store.addNode(SCHEMAS[i % SCHEMAS.length], { x: i * 100, y: i * 50 }));
    }
    for (let i = 0; i < added.length - 1; i++) {
      store.connect(added[i].id, 'exec.out', added[i + 1].id, 'exec.in');
    }

    const selection = ['n_start', ...added.filter(() => rng() < 0.6).map(n => n.id)];
    const clip = store.copyNodes(selection);
    const pasted = store.pasteNodes(clip, { x: randInt(rng, 10, 100), y: randInt(rng, 10, 100) });

    assert.ok(pasted.nodes.every(n => n.type !== 'core.start'));
    assertGraphInvariants(store.workflow, `paste-seq=${seq}`);
  }
});

test('parseConfigValue across 300 seeded inputs never corrupts {{ }} templates or produces NaN', () => {
  const rng = createMulberry32(0xAE7F1004);
  const fieldTypes = ['string', 'int', 'float', 'bool', 'npcPicker', 'itemPicker', 'expression', 'code'];

  for (let i = 0; i < 300; i++) {
    const ft = fieldTypes[randInt(rng, 0, fieldTypes.length)];
    const tmpl = `{{ vars.x + ${randInt(rng, 1, 100)} }}`;
    assert.equal(parseConfigValue(tmpl, ft), tmpl);

    const numVal = (rng() - 0.5) * 10000;
    const parsed = parseConfigValue(String(numVal), ft);
    if (typeof parsed === 'number') {
      assert.equal(Number.isNaN(parsed), false);
    }
  }
});

test('computeFitView across 200 seeded layouts always returns finite coords and zoom in [0.35, 1.0]', () => {
  const rng = createMulberry32(0xAE7F1005);

  for (let i = 0; i < 200; i++) {
    const count = randInt(rng, 1, 15);
    const nodes = [];
    for (let n = 0; n < count; n++) {
      nodes.push({
        position: { x: randInt(rng, -2000, 4000), y: randInt(rng, -2000, 4000) }
      });
    }
    const vw = randInt(rng, 320, 2560);
    const vh = randInt(rng, 240, 1440);
    const fit = computeFitView(nodes, vw, vh, randInt(rng, 0, 120));

    assert.ok(Number.isFinite(fit.x), `non-finite x on seed ${i}`);
    assert.ok(Number.isFinite(fit.y), `non-finite y on seed ${i}`);
    assert.ok(fit.zoom >= 0.35 && fit.zoom <= 1.0, `zoom ${fit.zoom} out of [0.35, 1.0] on seed ${i}`);
  }
});

test('direct coverage for getSnapshot, normalizeVarDirection, getLoopClearanceY, and exported constants', () => {
  assert.equal(MIN_STUCK_WATCHDOG_THRESHOLD, 5);
  assert.equal(MAX_STUCK_WATCHDOG_THRESHOLD, 100);
  assert.deepEqual(VALID_TRIGGER_KINDS, ['gameState', 'interval', 'chat', 'hotkey']);
  assert.deepEqual(VALID_CONFLICT_POLICIES, ['skip', 'queueOne', 'preempt']);

  assert.equal(normalizeVarDirection('INPUT'), 'input');
  assert.equal(normalizeVarDirection('output'), 'output');
  assert.equal(normalizeVarDirection('inout'), 'inout');
  assert.equal(normalizeVarDirection('unknown'), 'local');
  assert.equal(normalizeVarDirection(null), 'local');

  const wf = createSeedWorkflow();
  const topY = getLoopClearanceY({ x: 300, y: 120 }, { x: 40, y: 120 }, wf, 'top');
  const bottomY = getLoopClearanceY({ x: 300, y: 120 }, { x: 40, y: 120 }, wf, 'bottom');
  assert.ok(Number.isFinite(topY) && topY < 120);
  assert.ok(Number.isFinite(bottomY) && bottomY > 120);

  const emptyStore = new GraphStore(null);
  assert.equal(emptyStore.getSnapshot(), null);

  const store = new GraphStore(wf);
  const snap = store.getSnapshot();
  assert.equal(snap.id, wf.id);
  snap.name = 'Mutated';
  assert.equal(store.workflow.name, 'Property Workflow');
});
