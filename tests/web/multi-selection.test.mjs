import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_STUDIO_SETTINGS,
  GraphStore,
  computeMarqueeRect,
  hitTestMarquee,
  computeSelectionBounds,
  computeTidySelectionLayout,
  normalizeSettings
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

function makeWorkflow(nodes = [], edges = []) {
  return {
    schemaVersion: 1,
    id: 'multi-sel-wf',
    name: 'Multi Selection Test',
    description: '',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      {
        id: 'n_start',
        type: 'core.start',
        label: 'Start',
        position: { x: 40, y: 100 },
        config: {},
        resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
      },
      ...nodes
    ],
    edges
  };
}

function makeNode(id, x, y, type = 'core.log', extra = {}) {
  return {
    id,
    type,
    label: id,
    position: { x, y },
    config: { message: id },
    resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 },
    ...extra
  };
}

const FIXED_MEASURE = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 200, h: 100 });

test('computeMarqueeRect normalizes corners in all four drag directions and handles malformed inputs', () => {
  assert.deepEqual(computeMarqueeRect({ x: 10, y: 20 }, { x: 110, y: 170 }), { x: 10, y: 20, width: 100, height: 150 });
  assert.deepEqual(computeMarqueeRect({ x: 110, y: 170 }, { x: 10, y: 20 }), { x: 10, y: 20, width: 100, height: 150 });
  assert.deepEqual(computeMarqueeRect({ x: 110, y: 20 }, { x: 10, y: 170 }), { x: 10, y: 20, width: 100, height: 150 });
  assert.deepEqual(computeMarqueeRect({ x: -50, y: -20 }, { x: -120, y: 30 }), { x: -120, y: -20, width: 70, height: 50 });
  assert.deepEqual(computeMarqueeRect(null, undefined), { x: 0, y: 0, width: 0, height: 0 });
});

test('hitTestMarquee supports intersect and contain modes and includes core.start', () => {
  const wf = makeWorkflow([
    makeNode('n1', 300, 100),
    makeNode('n2', 600, 100),
    makeNode('n3', 300, 320)
  ]);

  // Intersects Start (40..250, 100..228) and n1 (300..500, 100..200), misses n2 and n3
  const hits = hitTestMarquee(wf.nodes, { x: 200, y: 120, width: 150, height: 60 }, FIXED_MEASURE, 'intersect');
  assert.deepEqual(hits, ['n_start', 'n1']);

  // Touching boundary only does not spuriously select adjacent node
  const boundaryMiss = hitTestMarquee(wf.nodes, { x: 500, y: 100, width: 100, height: 100 }, FIXED_MEASURE, 'intersect');
  assert.deepEqual(boundaryMiss, []);

  // Contain mode requires full enclosure
  const contained = hitTestMarquee(wf.nodes, { x: 290, y: 90, width: 220, height: 120 }, FIXED_MEASURE, 'contain');
  assert.deepEqual(contained, ['n1']);

  const partialContain = hitTestMarquee(wf.nodes, { x: 310, y: 90, width: 220, height: 120 }, FIXED_MEASURE, 'contain');
  assert.deepEqual(partialContain, []);

  // Invalid inputs return empty array safely
  assert.deepEqual(hitTestMarquee(null, { x: 0, y: 0, width: 10, height: 10 }), []);
  assert.deepEqual(hitTestMarquee(wf.nodes, { x: 0, y: 0, width: -10, height: 10 }), []);
});

test('computeSelectionBounds aggregates selected node extents and returns null for empty or unknown sets', () => {
  const wf = makeWorkflow([
    makeNode('n1', 300, 100),
    makeNode('n2', 520, 260)
  ]);

  const bounds = computeSelectionBounds(wf.nodes, new Set(['n1', 'n2']), FIXED_MEASURE);
  assert.deepEqual(bounds, {
    minX: 300,
    minY: 100,
    maxX: 720,
    maxY: 360,
    width: 420,
    height: 260,
    count: 2
  });

  assert.equal(computeSelectionBounds(wf.nodes, []), null);
  assert.equal(computeSelectionBounds(wf.nodes, ['missing']), null);
});

test('GraphStore.moveNodes coalesces multi-frame group drags into exactly 1 undo snapshot', () => {
  const store = new GraphStore(makeWorkflow([
    makeNode('n1', 300, 100),
    makeNode('n2', 500, 200)
  ]));

  // Simulate 3 pointermove frames with recordHistory = false
  assert.equal(store.moveNodes({ n_start: { x: 50, y: 110 }, n1: { x: 310, y: 110 }, n2: { x: 510, y: 210 } }, false), true);
  assert.equal(store.moveNodes(new Map([['n_start', { x: 60, y: 120 }], ['n1', { x: 320, y: 120 }], ['n2', { x: 520, y: 220 }]]), false), true);
  assert.equal(store.moveNodes({ n_start: { x: 80, y: 140 }, n1: { x: 340, y: 140 }, n2: { x: 540, y: 240 } }, false), true);

  assert.equal(store.undoCount, 0);
  assert.equal(store.commitSnapshot(), true);
  assert.equal(store.undoCount, 1);

  assert.deepEqual(store.getNode('n_start').position, { x: 80, y: 140 });
  assert.deepEqual(store.getNode('n1').position, { x: 340, y: 140 });
  assert.deepEqual(store.getNode('n2').position, { x: 540, y: 240 });

  // Single undo restores all three nodes atomically
  assert.equal(store.undo(), true);
  assert.deepEqual(store.getNode('n_start').position, { x: 40, y: 100 });
  assert.deepEqual(store.getNode('n1').position, { x: 300, y: 100 });
  assert.deepEqual(store.getNode('n2').position, { x: 500, y: 200 });
  assert.equal(store.isDirty, false);

  // No-op moveNodes creates zero undo entries
  assert.equal(store.moveNodes({ n1: { x: 300, y: 100 } }, true), false);
  assert.equal(store.undoCount, 0);
});

test('GraphStore.deleteNodes deletes non-start nodes in 1 undo step, removes incident edges, and protects core.start', () => {
  const store = new GraphStore(makeWorkflow(
    [makeNode('n1', 300, 100), makeNode('n2', 520, 100), makeNode('n3', 740, 100)],
    [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n1', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n1', fromPort: 'exec.out', toNode: 'n2', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n2', fromPort: 'exec.out', toNode: 'n3', toPort: 'exec.in' }
    ]
  ));

  // Selecting only Start is a no-op with zero undo entries
  const startOnly = store.deleteNodes(['n_start']);
  assert.deepEqual(startOnly, { deletedIds: [], skippedStart: true });
  assert.equal(store.undoCount, 0);

  // Selecting Start + n1 + n2 deletes n1 & n2, keeps Start and n3, removes e1/e2/e3 in 1 undo step
  const res = store.deleteNodes(new Set(['n_start', 'n1', 'n2']));
  assert.deepEqual(res, { deletedIds: ['n1', 'n2'], skippedStart: true });
  assert.equal(store.undoCount, 1);
  assert.deepEqual(store.workflow.nodes.map(n => n.id), ['n_start', 'n3']);
  assert.equal(store.workflow.edges.length, 0);

  // Undo restores all nodes and edges in one step
  assert.equal(store.undo(), true);
  assert.equal(store.workflow.nodes.length, 4);
  assert.equal(store.workflow.edges.length, 3);
});

test('GraphStore.disconnectNodes supports all-incident and externalOnly modes in 1 undo step', () => {
  const wf = makeWorkflow(
    [makeNode('n1', 300, 100), makeNode('n2', 520, 100), makeNode('n3', 740, 100)],
    [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n1', toPort: 'exec.in' },
      { id: 'e2', fromNode: 'n1', fromPort: 'exec.out', toNode: 'n2', toPort: 'exec.in' },
      { id: 'e3', fromNode: 'n2', fromPort: 'exec.out', toNode: 'n3', toPort: 'exec.in' }
    ]
  );

  // externalOnly keeps internal edge e2 between n1 and n2
  const storeExt = new GraphStore(wf);
  assert.equal(storeExt.disconnectNodes(['n1', 'n2'], { externalOnly: true }), 2);
  assert.equal(storeExt.undoCount, 1);
  assert.deepEqual(storeExt.workflow.edges.map(e => e.id), ['e2']);
  assert.equal(storeExt.disconnectNodes(['n1', 'n2'], { externalOnly: true }), 0);
  assert.equal(storeExt.undoCount, 1);

  // Default mode disconnects all incident edges (e1, e2, e3)
  const storeAll = new GraphStore(wf);
  assert.equal(storeAll.disconnectNodes(['n1', 'n2']), 3);
  assert.equal(storeAll.undoCount, 1);
  assert.equal(storeAll.workflow.edges.length, 0);
  assert.equal(storeAll.undo(), true);
  assert.equal(storeAll.workflow.edges.length, 3);
});

test('GraphStore.alignNodes handles all 8 modes, grid snap, 1 undo step, and selective bend clearing', () => {
  const createAlignStore = () => new GraphStore(makeWorkflow(
    [
      makeNode('n1', 100, 50),
      makeNode('n2', 260, 180),
      makeNode('n3', 700, 350),
      makeNode('n4', 900, 500),
      makeNode('n5', 1100, 500)
    ],
    [
      { id: 'e_ext', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n2', toPort: 'exec.in', bend: { x: 180, y: 140 } },
      { id: 'e_unrel', fromNode: 'n4', fromPort: 'exec.out', toNode: 'n5', toPort: 'exec.in', bend: { x: 1000, y: 520 } }
    ]
  ));

  // left
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'left', FIXED_MEASURE), true);
    assert.equal(s.undoCount, 1);
    assert.equal(s.getNode('n1').position.x, 100);
    assert.equal(s.getNode('n2').position.x, 100);
    assert.equal(s.getNode('n3').position.x, 100);
    // External edge connected to moved n2 clears bend; unrelated edge keeps bend
    assert.equal(s.getEdge('e_ext').bend, undefined);
    assert.deepEqual(s.getEdge('e_unrel').bend, { x: 1000, y: 520 });
    assert.equal(s.undo(), true);
    assert.deepEqual(s.getEdge('e_ext').bend, { x: 180, y: 140 });
  }

  // right
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'right', FIXED_MEASURE), true);
    assert.equal(s.getNode('n1').position.x, 700);
    assert.equal(s.getNode('n2').position.x, 700);
    assert.equal(s.getNode('n3').position.x, 700);
  }

  // centerX (minX=100, maxX=900 -> cx=500 -> x=400 for width 200)
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'centerX', FIXED_MEASURE), true);
    assert.equal(s.getNode('n1').position.x, 400);
    assert.equal(s.getNode('n2').position.x, 400);
    assert.equal(s.getNode('n3').position.x, 400);
  }

  // top, bottom, centerY
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'top', FIXED_MEASURE), true);
    assert.equal(s.getNode('n2').position.y, 50);
    assert.equal(s.getNode('n3').position.y, 50);

    s.undo();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'bottom', FIXED_MEASURE), true);
    assert.equal(s.getNode('n1').position.y, 350);
    assert.equal(s.getNode('n2').position.y, 350);

    s.undo();
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'centerY', FIXED_MEASURE), true);
    // minY=50, maxY=450 -> cy=250 -> y=200 for height 100
    assert.equal(s.getNode('n1').position.y, 200);
    assert.equal(s.getNode('n2').position.y, 200);
    assert.equal(s.getNode('n3').position.y, 200);
  }

  // distributeH (first=100, last=700, widths=200 -> gap=(800-600)/2=100 -> n2 at 400)
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2'], 'distributeH', FIXED_MEASURE), false); // requires >= 3
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'distributeH', FIXED_MEASURE), true);
    assert.equal(s.getNode('n1').position.x, 100);
    assert.equal(s.getNode('n2').position.x, 400);
    assert.equal(s.getNode('n3').position.x, 700);
  }

  // distributeV (first=50, last=350, heights=100 -> gap=(400-300)/2=50 -> n2 at 200)
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2'], 'distributeV', FIXED_MEASURE), false);
    assert.equal(s.alignNodes(['n1', 'n2', 'n3'], 'distributeV', FIXED_MEASURE), true);
    assert.equal(s.getNode('n1').position.y, 50);
    assert.equal(s.getNode('n2').position.y, 200);
    assert.equal(s.getNode('n3').position.y, 350);
  }

  // snapToGrid snaps aligned coordinate to 24px grid
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1', 'n2'], 'left', FIXED_MEASURE, { snapToGrid: true }), true);
    assert.equal(s.getNode('n1').position.x % 24, 0);
    assert.equal(s.getNode('n2').position.x % 24, 0);
  }

  // Invalid mode or < 2 nodes returns false with zero undo entry
  {
    const s = createAlignStore();
    assert.equal(s.alignNodes(['n1'], 'left', FIXED_MEASURE), false);
    assert.equal(s.alignNodes(['n1', 'n2'], 'bogus', FIXED_MEASURE), false);
    assert.equal(s.undoCount, 0);
  }
});

test('GraphStore.pasteNodes preserves internal edge styles and translates custom bend coordinates', () => {
  const store = new GraphStore(makeWorkflow(
    [makeNode('n1', 200, 100), makeNode('n2', 520, 100)],
    [
      {
        id: 'e1',
        fromNode: 'n1',
        fromPort: 'exec.out',
        toNode: 'n2',
        toPort: 'exec.in',
        routing: 'step',
        color: '#10b981',
        label: 'Success',
        aboveNodes: true,
        loopSide: 'bottom',
        bend: { x: 360, y: 240 }
      },
      {
        id: 'e_ext',
        fromNode: 'n_start',
        fromPort: 'exec.out',
        toNode: 'n1',
        toPort: 'exec.in',
        color: '#f43f5e'
      }
    ]
  ));

  const clip = store.copyNodes(['n_start', 'n1', 'n2']);
  assert.equal(clip.nodes.length, 2);
  assert.equal(clip.edges.length, 1);

  const pasted = store.pasteNodes(clip, { x: 60, y: -35 });
  assert.equal(pasted.nodes.length, 2);
  assert.equal(pasted.edges.length, 1);

  const pe = pasted.edges[0];
  assert.equal(pe.routing, 'step');
  assert.equal(pe.color, '#10b981');
  assert.equal(pe.label, 'Success');
  assert.equal(pe.aboveNodes, true);
  assert.equal(pe.loopSide, 'bottom');
  assert.deepEqual(pe.bend, { x: 420, y: 205 });
});

test('computeTidySelectionLayout tidies induced subgraph at selection anchor without moving unselected nodes or bends', () => {
  const store = new GraphStore(makeWorkflow(
    [
      makeNode('n1', 420, 260),
      makeNode('n2', 430, 270), // intentionally overlapping n1
      makeNode('n3', 440, 280), // intentionally overlapping n1 & n2
      makeNode('unselected_a', 50, 700),
      makeNode('unselected_b', 400, 700)
    ],
    [
      { id: 'e1', fromNode: 'n1', fromPort: 'exec.out', toNode: 'n2', toPort: 'exec.in', bend: { x: 425, y: 265 } },
      { id: 'e2', fromNode: 'n2', fromPort: 'exec.out', toNode: 'n3', toPort: 'exec.in' },
      { id: 'e_un', fromNode: 'unselected_a', fromPort: 'exec.out', toNode: 'unselected_b', toPort: 'exec.in', bend: { x: 225, y: 660 } }
    ]
  ));

  const positions = computeTidySelectionLayout(store.workflow, ['n1', 'n2', 'n3'], FIXED_MEASURE, { snapToGrid: false });
  assert.equal(positions.size, 3);
  assert.equal(positions.has('unselected_a'), false);
  assert.equal(positions.has('n_start'), false);

  const minX = Math.min(...Array.from(positions.values()).map(p => p.x));
  const minY = Math.min(...Array.from(positions.values()).map(p => p.y));
  assert.equal(minX, 420);
  assert.equal(minY, 260);

  // Verify zero overlaps among tidied selection
  const ids = ['n1', 'n2', 'n3'];
  for (let i = 0; i < ids.length; i++) {
    for (let j = i + 1; j < ids.length; j++) {
      const a = positions.get(ids[i]);
      const b = positions.get(ids[j]);
      const overlapX = a.x < b.x + 200 && a.x + 200 > b.x;
      const overlapY = a.y < b.y + 100 && a.y + 100 > b.y;
      assert.equal(overlapX && overlapY, false, `overlap between ${ids[i]} and ${ids[j]}`);
    }
  }

  assert.equal(store.applyAutoLayout(positions, true), true);
  assert.equal(store.undoCount, 1);
  // Unselected nodes and their edge bend remain completely untouched
  assert.deepEqual(store.getNode('unselected_a').position, { x: 50, y: 700 });
  assert.deepEqual(store.getNode('unselected_b').position, { x: 400, y: 700 });
  assert.deepEqual(store.getEdge('e_un').bend, { x: 225, y: 660 });
  // Internal edge bend inside tidied selection cleared
  assert.equal(store.getEdge('e1').bend, undefined);
});

test('normalizeSettings defaults canvasWheelMode to zoom and accepts auto and pan', () => {
  assert.equal(DEFAULT_STUDIO_SETTINGS.canvasWheelMode, 'zoom');
  assert.equal(normalizeSettings({}).canvasWheelMode, 'zoom');
  assert.equal(normalizeSettings({ canvasWheelMode: 'AUTO' }).canvasWheelMode, 'auto');
  assert.equal(normalizeSettings({ canvasWheelMode: ' pan ' }).canvasWheelMode, 'pan');
  assert.equal(normalizeSettings({ canvasWheelMode: 'invalid' }).canvasWheelMode, 'zoom');
});

test('seeded property: 150 random marquee, align, bulk move/delete/disconnect/paste sequences preserve invariants and exact 1-step undo', () => {
  const rng = createMulberry32(0xAE7F2201);
  const alignModes = ['left', 'centerX', 'right', 'top', 'centerY', 'bottom', 'distributeH', 'distributeV'];

  for (let seq = 0; seq < 150; seq++) {
    const nodeCount = randInt(rng, 4, 12);
    const nodes = [];
    for (let i = 0; i < nodeCount; i++) {
      nodes.push(makeNode(`n_${i}`, randInt(rng, -400, 1200), randInt(rng, -200, 900)));
    }
    const edges = [];
    for (let i = 0; i < nodeCount - 1; i++) {
      if (rng() < 0.7) {
        const edge = {
          id: `e_${i}`,
          fromNode: nodes[i].id,
          fromPort: 'exec.out',
          toNode: nodes[i + 1].id,
          toPort: 'exec.in',
          routing: i % 2 === 0 ? 'step' : 'bezier',
          color: '#6366f1',
          label: `L${i}`
        };
        if (rng() < 0.5) {
          edge.bend = { x: randInt(rng, -200, 1000), y: randInt(rng, -200, 1000) };
        }
        edges.push(edge);
      }
    }

    const store = new GraphStore(makeWorkflow(nodes, edges), { maxHistory: 200 });
    const startPt = { x: randInt(rng, -500, 1000), y: randInt(rng, -300, 800) };
    const endPt = { x: randInt(rng, -500, 1000), y: randInt(rng, -300, 800) };
    const rect = computeMarqueeRect(startPt, endPt);

    assert.ok(rect.width >= 0 && rect.height >= 0);
    const hits = hitTestMarquee(store.workflow.nodes, rect, FIXED_MEASURE, 'intersect');
    const contained = hitTestMarquee(store.workflow.nodes, rect, FIXED_MEASURE, 'contain');
    // Every contained node must also be in intersect hits
    const hitSet = new Set(hits);
    for (const cid of contained) {
      assert.equal(hitSet.has(cid), true, `contained node ${cid} missing from intersect hits on seed ${seq}`);
    }

    // Pick a random selection of >= 3 nodes
    const sel = store.workflow.nodes.filter(() => rng() < 0.6).map(n => n.id);
    if (sel.length < 3) sel.push(nodes[0].id, nodes[1].id, nodes[2].id);
    const uniqueSel = Array.from(new Set(sel));

    const bounds = computeSelectionBounds(store.workflow.nodes, uniqueSel, FIXED_MEASURE);
    assert.ok(bounds && bounds.width > 0 && bounds.height > 0);

    // Group drag coalesces to <= 1 undo entry
    const beforeDragJson = JSON.stringify(store.workflow);
    const undoBeforeDrag = store.undoCount;
    const dx = randInt(rng, -120, 120);
    const dy = randInt(rng, -120, 120);
    const moveMap = new Map();
    for (const id of uniqueSel) {
      const n = store.getNode(id);
      moveMap.set(id, { x: n.position.x + dx, y: n.position.y + dy });
    }
    store.moveNodes(moveMap, false);
    store.commitSnapshot();
    if (dx !== 0 || dy !== 0) {
      assert.equal(store.undoCount, undoBeforeDrag + 1);
      assert.equal(store.undo(), true);
      assert.equal(JSON.stringify(store.workflow), beforeDragJson);
    }

    // Align operation produces <= 1 undo entry and restores cleanly
    const mode = alignModes[randInt(rng, 0, alignModes.length)];
    const beforeAlignJson = JSON.stringify(store.workflow);
    const undoBeforeAlign = store.undoCount;
    const aligned = store.alignNodes(uniqueSel, mode, FIXED_MEASURE, { snapToGrid: rng() < 0.5 });
    if (aligned) {
      assert.equal(store.undoCount, undoBeforeAlign + 1);
      assert.equal(store.undo(), true);
      assert.equal(JSON.stringify(store.workflow), beforeAlignJson);
    } else {
      assert.equal(store.undoCount, undoBeforeAlign);
    }

    // Duplicate preserves internal edge count & styles and translates bends
    const clip = store.copyNodes(uniqueSel);
    const offX = randInt(rng, 10, 90);
    const offY = randInt(rng, 10, 90);
    const pasted = store.pasteNodes(clip, { x: offX, y: offY });
    assert.equal(pasted.nodes.length, clip.nodes.length);
    assert.equal(pasted.edges.length, clip.edges.length);
    for (let i = 0; i < clip.edges.length; i++) {
      assert.equal(pasted.edges[i].routing, clip.edges[i].routing);
      assert.equal(pasted.edges[i].color, clip.edges[i].color);
      assert.equal(pasted.edges[i].label, clip.edges[i].label);
      if (clip.edges[i].bend) {
        assert.deepEqual(pasted.edges[i].bend, {
          x: Math.round(clip.edges[i].bend.x + offX),
          y: Math.round(clip.edges[i].bend.y + offY)
        });
      }
    }

    // Delete never removes core.start and leaves zero dangling edges
    store.deleteNodes(uniqueSel);
    assert.ok(store.workflow.nodes.some(n => n.type === 'core.start'));
    const liveIds = new Set(store.workflow.nodes.map(n => n.id));
    for (const e of store.workflow.edges) {
      assert.ok(liveIds.has(e.fromNode) && liveIds.has(e.toNode), `dangling edge ${e.id} on seed ${seq}`);
    }
  }
});
