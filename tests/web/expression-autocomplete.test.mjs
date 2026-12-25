import test from 'node:test';
import assert from 'node:assert/strict';
import {
  formatEvalPreview,
  getExpressionCompletions
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function createRng(seed) {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(1664525, state) + 1013904223) >>> 0;
    return state / 0x100000000;
  };
}

test('getExpressionCompletions suggests workflow vars, prior node outputs, and catalog namespaces', () => {
  const opts = {
    variables: {
      itemId: { type: 'int', default: 36116, label: 'Turn-In Item' },
      maxLoops: { type: 'int', default: 20 }
    },
    priorNodes: [
      { id: 'n_menu', label: 'Select Menu', type: 'game.selectMenu', outputs: ['addonName', 'matchedText', 'matchedIndex'] },
      { id: 'n_set', label: 'Compute', type: 'core.setVariable', outputs: ['value'] }
    ],
    catalog: [
      { id: 'character.gil', group: 'Character', kind: 'property', signature: 'character.gil', returnType: 'int', description: 'Gil' },
      { id: 'inventory.count', group: 'Inventory', kind: 'function', signature: 'inventory.count(itemId, hqOnly)', returnType: 'int', description: 'Count' },
      { id: 'ext.vnav.isReady', group: 'Extensions', kind: 'property', signature: 'ext.vnav.isReady', returnType: 'bool', description: 'Navmesh ready' }
    ]
  };

  // vars. completion
  const varComp = getExpressionCompletions('vars.it', 7, opts);
  assert.equal(varComp.active, true);
  assert.equal(varComp.replaceStart, 0);
  assert.equal(varComp.replaceEnd, 7);
  assert.equal(varComp.items[0].insertText, 'vars.itemId');

  // nodes. completion
  const nodeComp = getExpressionCompletions('nodes.n_m', 9, opts);
  assert.equal(nodeComp.active, true);
  assert.equal(nodeComp.items[0].insertText, 'nodes.n_menu.');

  // nodes.<id>.<output> completion
  const outComp = getExpressionCompletions('nodes.n_menu.mat', 16, opts);
  assert.equal(outComp.active, true);
  assert.ok(outComp.items.some((i) => i.insertText === 'nodes.n_menu.matchedText'));
  assert.ok(outComp.items.some((i) => i.insertText === 'nodes.n_menu.matchedIndex'));

  // Namespace + extension symbol completion
  const invComp = getExpressionCompletions('inventory.co', 12, opts);
  assert.equal(invComp.active, true);
  assert.equal(invComp.items[0].insertText, 'inventory.count(itemId, hqOnly)');

  const extComp = getExpressionCompletions('ext.', 4, opts);
  assert.equal(extComp.active, true);
  assert.equal(extComp.items[0].insertText, 'ext.vnav.isReady');

  // $before. completion
  const beforeComp = getExpressionCompletions('$before.leve', 12, opts);
  assert.equal(beforeComp.active, true);
  assert.equal(beforeComp.items[0].insertText, '$before.leveAllowances');
});

test('getExpressionCompletions activates only inside {{ ... }} when isTemplate is true and works with fallback catalog', () => {
  // Outside {{ }} -> inactive
  const outside = getExpressionCompletions('Hello world', 11, { isTemplate: true });
  assert.equal(outside.active, false);
  assert.equal(outside.items.length, 0);

  // After closing }} -> inactive
  const afterClose = getExpressionCompletions('{{ vars.a }} tail', 17, { isTemplate: true, variables: ['a'] });
  assert.equal(afterClose.active, false);

  // Immediately after {{ -> active with root namespaces & fallback catalog
  const justOpened = getExpressionCompletions('Item: {{ ', 9, { isTemplate: true, variables: ['itemId'] });
  assert.equal(justOpened.active, true);
  assert.equal(justOpened.replaceStart, 9);
  assert.ok(justOpened.items.some((i) => i.insertText === 'vars.itemId'));

  // Fallback catalog when catalog is empty
  const fallback = getExpressionCompletions('leves.all', 9, { isTemplate: false, catalog: [] });
  assert.equal(fallback.active, true);
  assert.equal(fallback.items[0].insertText, 'leves.allowances');
});

test('formatEvalPreview formats primitive, template, json, null, and error responses cleanly', () => {
  assert.deepEqual(formatEvalPreview({ ok: true, value: true, valueType: 'bool' }), { ok: true, text: '-> true (bool)' });
  assert.deepEqual(formatEvalPreview({ ok: true, value: 12, valueType: 'int' }), { ok: true, text: '-> 12 (int)' });
  assert.deepEqual(formatEvalPreview({ ok: true, value: null, valueType: 'null' }), { ok: true, text: '-> null (null)' });
  assert.deepEqual(formatEvalPreview({ ok: true, rendered: 'Need 3x Tea', valueType: 'string' }), { ok: true, text: '-> "Need 3x Tea" (template)' });
  assert.deepEqual(formatEvalPreview({ ok: false, error: 'Unexpected token' }), { ok: false, text: 'Error: Unexpected token' });
});

test('seeded property: getExpressionCompletions always returns bounded valid replace spans without throwing', () => {
  const rng = createRng(20260433);
  const fragments = ['vars.', 'nodes.n1.', 'character.', 'inventory.', '$before.', '$prev.', '{{ ', ' }} ', 'leves', 'gil', ' + '];

  for (let trial = 0; trial < 100; trial++) {
    let text = '';
    const count = 1 + Math.floor(rng() * 5);
    for (let i = 0; i < count; i++) text += fragments[Math.floor(rng() * fragments.length)];
    const pos = Math.floor(rng() * (text.length + 1));
    const isTemplate = rng() < 0.5;

    const res = getExpressionCompletions(text, pos, {
      isTemplate,
      variables: { x: { type: 'int', default: 1 } },
      priorNodes: [{ id: 'n1', label: 'N1', outputs: ['ok', 'count'] }]
    });

    assert.ok(res.replaceStart >= 0 && res.replaceStart <= res.replaceEnd && res.replaceEnd <= text.length);
    assert.ok(Array.isArray(res.items) && res.items.length <= 25);
  }
});
