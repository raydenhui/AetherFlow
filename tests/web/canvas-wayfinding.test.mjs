import test from 'node:test';
import assert from 'node:assert/strict';
import {
  ANNOTATION_COLORS,
  DEFAULT_STUDIO_SETTINGS,
  GraphStore,
  buildCommandPaletteItems,
  computeFitView,
  computeMinimapLayout,
  getNodesInsideFrame,
  minimapPointToPan,
  normalizeSettings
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

function makeWorkflow() {
  return {
    schemaVersion: 1,
    id: 'wayfind-wf',
    name: 'Wayfinding Graph',
    description: 'Leve turn-in test',
    requiredPacks: ['core.builtin'],
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 100 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_npc', type: 'game.interactNpc', label: 'Talk to Levemete', position: { x: 360, y: 100 }, config: { dataId: 1037282, expectedAddon: 'SelectString' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } },
      { id: 'n_log', type: 'core.log', label: 'Log Result', position: { x: 820, y: 360 }, config: { message: 'Tsai tou Vounou complete' }, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }
    ],
    edges: [
      { id: 'e1', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_npc', toPort: 'exec.in' }
    ]
  };
}

test('annotation CRUD supports add, update, recolor, coalesced move/resize, delete, and clean empty omission with undo/redo', () => {
  const store = new GraphStore(makeWorkflow());
  assert.equal(store.workflow.annotations, undefined);

  const note = store.addAnnotation({ kind: 'note', title: 'Prep', text: 'Buy food', position: { x: 60, y: 340 }, color: 'amber' });
  assert.ok(note);
  assert.equal(note.kind, 'note');
  assert.equal(note.color, 'amber');
  assert.equal(store.isDirty, true);
  assert.equal(store.undoCount, 1);

  assert.equal(store.updateAnnotation(note.id, { title: 'Updated Prep', color: 'rose' }), true);
  assert.equal(store.getAnnotation(note.id).title, 'Updated Prep');
  assert.equal(store.getAnnotation(note.id).color, 'rose');

  // Coalesced move & resize record 1 undo snapshot on commitSnapshot
  store.moveAnnotation(note.id, 100, 350, false);
  store.moveAnnotation(note.id, 140, 380, false);
  assert.equal(store.commitSnapshot(), true);
  assert.deepEqual(store.getAnnotation(note.id).position, { x: 140, y: 380 });

  store.resizeAnnotation(note.id, 80, 30, false); // clamps to 140x80
  store.resizeAnnotation(note.id, 300, 190, false);
  assert.equal(store.commitSnapshot(), true);
  assert.equal(store.getAnnotation(note.id).width, 300);
  assert.equal(store.getAnnotation(note.id).height, 190);

  // Deleting last annotation omits workflow.annotations property cleanly
  assert.equal(store.deleteAnnotation(note.id), true);
  assert.equal(Object.prototype.hasOwnProperty.call(store.workflow, 'annotations'), false);

  store.undo();
  assert.ok(store.getAnnotation(note.id));
  assert.equal(ANNOTATION_COLORS.length, 5);
});

test('getNodesInsideFrame detects enclosed nodes and moveAnnotationWithNodes moves frame + members in 1 undo step', () => {
  const store = new GraphStore(makeWorkflow());
  const frame = store.addAnnotation({
    kind: 'frame',
    title: 'Opening Section',
    position: { x: 0, y: 40 },
    width: 720,
    height: 300,
    color: 'indigo'
  });
  const beforeDrag = JSON.stringify(store.workflow);

  const measure = (n) => (n.type === 'core.start' ? { w: 210, h: 128 } : { w: 284, h: 180 });
  const enclosed = getNodesInsideFrame(frame, store.workflow.nodes, measure);
  assert.deepEqual(enclosed, ['n_start', 'n_npc']);

  // Simulate multi-frame drag of frame + enclosed nodes
  store.moveAnnotationWithNodes(frame.id, 50, 90, { n_start: { x: 90, y: 150 }, n_npc: { x: 410, y: 150 } }, false);
  store.moveAnnotationWithNodes(frame.id, 100, 140, { n_start: { x: 140, y: 200 }, n_npc: { x: 460, y: 200 } }, false);
  assert.equal(store.commitSnapshot(), true);

  assert.deepEqual(store.getAnnotation(frame.id).position, { x: 100, y: 140 });
  assert.deepEqual(store.getNode('n_start').position, { x: 140, y: 200 });
  assert.deepEqual(store.getNode('n_npc').position, { x: 460, y: 200 });
  // Outside node untouched
  assert.deepEqual(store.getNode('n_log').position, { x: 820, y: 360 });

  // Single undo restores both frame and enclosed nodes atomically
  assert.equal(store.undo(), true);
  assert.equal(JSON.stringify(store.workflow), beforeDrag);
});

test('buildCommandPaletteItems groups and fuzzy-ranks Jump-to-Node (including param values), Add Node, Actions, and Switch Workflow', () => {
  const wf = makeWorkflow();
  const schemas = [
    { typeId: 'core.start', displayName: 'Start', category: 'Control Flow' },
    { typeId: 'core.delay', displayName: 'Delay', category: 'Control Flow', description: 'Wait milliseconds' },
    { typeId: 'game.interactNpc', displayName: 'Interact NPC', category: 'NPC & UI', description: 'Target and talk to NPC' }
  ];
  const workflows = [
    { id: 'wayfind-wf', name: 'Wayfinding Graph', description: 'Leve turn-in test' },
    { id: 'gc-turnin', name: 'GC Expert Delivery', description: 'Grand Company turn-in' }
  ];

  // Empty query returns all 4 groups and excludes core.start from Add Node
  const all = buildCommandPaletteItems({ view: 'editor', workflow: wf, workflows, schemas, query: '' });
  assert.deepEqual(all.groups.map(g => g.id), ['nodes', 'add-node', 'actions', 'workflows']);
  assert.equal(all.groups.find(g => g.id === 'add-node').items.some(i => i.typeId === 'core.start'), false);

  // Searching parameter value finds the node card
  const byParam = buildCommandPaletteItems({ view: 'editor', workflow: wf, workflows, schemas, query: 'Tsai tou' });
  const nodeHits = byParam.groups.find(g => g.id === 'nodes');
  assert.ok(nodeHits);
  assert.equal(nodeHits.items[0].nodeId, 'n_log');

  // Searching action fuzzy query finds Toggle Minimap
  const byAction = buildCommandPaletteItems({ view: 'editor', workflow: wf, workflows, schemas, query: 'minimap' });
  const actHits = byAction.groups.find(g => g.id === 'actions');
  assert.ok(actHits);
  assert.equal(actHits.items[0].actionId, 'toggle-minimap');

  // Searching workflow name finds GC Expert Delivery
  const byWf = buildCommandPaletteItems({ view: 'dashboard', workflow: wf, workflows, schemas, query: 'grand company' });
  const wfHits = byWf.groups.find(g => g.id === 'workflows');
  assert.ok(wfHits);
  assert.equal(wfHits.items[0].workflowId, 'gc-turnin');
});

test('computeFitView handles empty-node annotation graphs and preserves MIN_ZOOM when frames are huge', () => {
  const onlyNotes = computeFitView([], 1000, 600, 60, [
    { id: 'a1', kind: 'note', position: { x: 100, y: 100 }, width: 240, height: 140 }
  ]);
  assert.ok(Number.isFinite(onlyNotes.x) && Number.isFinite(onlyNotes.y) && onlyNotes.zoom >= 0.35 && onlyNotes.zoom <= 1);

  const hugeFrame = [{ id: 'f1', kind: 'frame', position: { x: -50000, y: -50000 }, width: 100000, height: 100000 }];
  const fitWithHugeFrame = computeFitView(makeWorkflow().nodes, 1000, 600, 60, hugeFrame);
  assert.ok(fitWithHugeFrame.zoom > 0.5, `huge frame should not shrink zoom below MIN_ZOOM; got ${fitWithHugeFrame.zoom}`);
});

test('normalizeSettings preserves showMinimap boolean with default true', () => {
  assert.equal(DEFAULT_STUDIO_SETTINGS.showMinimap, true);
  assert.equal(normalizeSettings({}).showMinimap, true);
  assert.equal(normalizeSettings({ showMinimap: false }).showMinimap, false);
});

test('seeded property: 100 random graphs (empty, normal, and extreme coords) yield finite minimap layouts and accurate pan round-trips', () => {
  const rng = mulberry32(0xAE7F3901);

  // Empty 0-node graph
  const emptyLayout = computeMinimapLayout([], [], { width: 1200, height: 800 }, { x: 0, y: 0 }, 1);
  assert.ok(Number.isFinite(emptyLayout.scale) && emptyLayout.scale > 0);
  assert.ok(Number.isFinite(emptyLayout.viewportRect.x) && Number.isFinite(emptyLayout.viewportRect.width));

  // Extreme coordinates graph
  const extremeNodes = [
    { id: 'n1', type: 'core.start', position: { x: -1_000_000, y: -500_000 } },
    { id: 'n2', type: 'core.log', position: { x: 1_000_000, y: 750_000 } }
  ];
  const extremeLayout = computeMinimapLayout(extremeNodes, [], { width: 1280, height: 720 }, { x: 100, y: -200 }, 0.75);
  assert.ok(Number.isFinite(extremeLayout.scale) && extremeLayout.scale > 0);
  for (const r of [...extremeLayout.nodeRects, extremeLayout.viewportRect]) {
    assert.ok(Number.isFinite(r.x) && Number.isFinite(r.y) && Number.isFinite(r.width) && Number.isFinite(r.height));
  }

  // 100 seeded random graphs & zooms
  for (let seed = 0; seed < 100; seed++) {
    const count = Math.floor(rng() * 15);
    const nodes = [];
    for (let i = 0; i < count; i++) {
      nodes.push({
        id: `n_${i}`,
        type: i === 0 ? 'core.start' : 'core.log',
        position: { x: Math.round((rng() - 0.5) * 4000), y: Math.round((rng() - 0.5) * 3000) }
      });
    }
    const annotations = seed % 2 === 0
      ? [{ id: 'f_1', kind: 'frame', position: { x: Math.round((rng() - 0.5) * 2000), y: Math.round((rng() - 0.5) * 2000) }, width: 400, height: 260, color: 'emerald' }]
      : [];
    const vp = { width: 800 + Math.floor(rng() * 800), height: 500 + Math.floor(rng() * 500) };
    const zoom = 0.35 + rng() * 1.45;
    const pan = { x: Math.round((rng() - 0.5) * 2000), y: Math.round((rng() - 0.5) * 2000) };

    const layout = computeMinimapLayout(nodes, annotations, vp, pan, zoom, { width: 196, height: 128 });
    assert.ok(Number.isFinite(layout.scale) && layout.scale > 0);
    assert.equal(layout.nodeRects.length, count);
    assert.equal(layout.frameRects.length, annotations.length);
    for (const r of [...layout.nodeRects, ...layout.frameRects, layout.viewportRect]) {
      assert.ok(Number.isFinite(r.x) && Number.isFinite(r.y) && r.width > 0 && r.height > 0);
    }

    // Clicking the center of viewportRect returns pan within ±2px of original pan
    const vpCenterX = layout.viewportRect.x + layout.viewportRect.width / 2;
    const vpCenterY = layout.viewportRect.y + layout.viewportRect.height / 2;
    const roundTripPan = minimapPointToPan(vpCenterX, vpCenterY, layout, vp, zoom);
    assert.ok(Number.isFinite(roundTripPan.x) && Number.isFinite(roundTripPan.y));
    assert.ok(Math.abs(roundTripPan.x - pan.x) <= 2, `pan.x drift ${roundTripPan.x} vs ${pan.x} on seed ${seed}`);
    assert.ok(Math.abs(roundTripPan.y - pan.y) <= 2, `pan.y drift ${roundTripPan.y} vs ${pan.y} on seed ${seed}`);
  }
});
