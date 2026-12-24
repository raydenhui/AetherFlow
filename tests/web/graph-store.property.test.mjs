import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  parseConfigValue,
  computeFitView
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
    execOutputs: ['exec.out'],
    parameters: [{ key: 'message', defaultValue: 'msg' }]
  },
  {
    typeId: 'core.if',
    displayName: 'If',
    execOutputs: ['exec.true', 'exec.false', 'exec.error'],
    parameters: [{ key: 'condition', defaultValue: 'true' }]
  },
  {
    typeId: 'core.delay',
    displayName: 'Delay',
    execOutputs: ['exec.out'],
    parameters: [{ key: 'durationMs', defaultValue: 100 }]
  },
  {
    typeId: 'pack.ghostNode',
    displayName: 'Ghost',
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
}

function executeRandomCommand(store, rng, stepIdx) {
  const wf = store.workflow;
  const op = randInt(rng, 0, 10);

  switch (op) {
    case 0: {
      // addNode
      const schema = SCHEMAS[randInt(rng, 0, SCHEMAS.length)];
      store.addNode(schema, { x: randInt(rng, 0, 1000), y: randInt(rng, 0, 600) });
      break;
    }
    case 1: {
      // moveNode (either direct or batched drag)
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
      // connect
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
      // updateNode
      const node = wf.nodes[randInt(rng, 0, wf.nodes.length)];
      store.updateNode(node.id, {
        label: `L-${stepIdx}`,
        config: { custom: stepIdx }
      });
      break;
    }
    case 4: {
      // deleteNode (including occasionally attempting core.start)
      const node = wf.nodes[randInt(rng, 0, wf.nodes.length)];
      store.deleteNode(node.id);
      break;
    }
    case 5: {
      // deleteEdge
      if (wf.edges.length > 0) {
        const edge = wf.edges[randInt(rng, 0, wf.edges.length)];
        store.deleteEdge(edge.id);
      }
      break;
    }
    case 6: {
      // duplicateNodes
      if (wf.nodes.length >= 2 && wf.nodes.length < 18) {
        const subset = wf.nodes.filter(() => rng() < 0.4).map(n => n.id);
        store.duplicateNodes(subset, { x: 25, y: 25 });
      }
      break;
    }
    case 7: {
      // variable CRUD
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
      store.undo();
      break;
    }
    case 9: {
      store.redo();
      break;
    }
  }
}

test('200 seeded random command sequences preserve graph invariants after every single op', () => {
  const rng = createMulberry32(0xAE7F1001);

  for (let seq = 0; seq < 200; seq++) {
    const store = new GraphStore(createSeedWorkflow(), { maxHistory: 200 });
    const steps = randInt(rng, 20, 40);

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
    const steps = randInt(rng, 10, 28);

    for (let s = 0; s < steps; s++) {
      // Execute mutation ops (0..7) so redo stack stays clean while accumulating history
      const op = randInt(rng, 0, 8);
      if (op === 0) {
        store.addNode(SCHEMAS[randInt(rng, 0, SCHEMAS.length)], { x: randInt(rng, 0, 800), y: randInt(rng, 0, 500) });
      } else if (op === 1) {
        const n = store.workflow.nodes[randInt(rng, 0, store.workflow.nodes.length)];
        store.moveNode(n.id, randInt(rng, 0, 800), randInt(rng, 0, 500));
      } else if (op === 2 && store.workflow.nodes.length >= 2) {
        const a = store.workflow.nodes[randInt(rng, 0, store.workflow.nodes.length)];
        const b = store.workflow.nodes[randInt(rng, 0, store.workflow.nodes.length)];
        store.connect(a.id, 'exec.out', b.id, 'exec.in');
      } else if (op === 3) {
        const n = store.workflow.nodes[randInt(rng, 0, store.workflow.nodes.length)];
        store.updateNode(n.id, { config: { k: s } });
      } else if (op === 4) {
        const n = store.workflow.nodes[randInt(rng, 0, store.workflow.nodes.length)];
        store.deleteNode(n.id);
      } else if (op === 5 && store.workflow.edges.length > 0) {
        store.deleteEdge(store.workflow.edges[randInt(rng, 0, store.workflow.edges.length)].id);
      } else if (op === 6 && store.workflow.nodes.length < 16) {
        store.duplicateNodes(store.workflow.nodes.map(n => n.id), { x: 20, y: 20 });
      } else {
        store.addVariable(`v_${s}`, { type: 'string', default: `val_${s}` });
      }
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
  const fieldTypes = ['string', 'int', 'float', 'bool', 'npcPicker', 'itemPicker', 'expression'];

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
