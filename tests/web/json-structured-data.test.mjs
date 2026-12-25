import test from 'node:test';
import assert from 'node:assert/strict';
import { GraphStore } from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import { EXPRESSION_CATALOG_DEFAULTS, NODE_GUIDE_META } from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

test('GraphStore supports json variable type with object, array, string, and empty defaults plus undo/redo', () => {
  const store = new GraphStore();
  store.load({
    schemaVersion: 1,
    id: 'wf-json-vars',
    name: 'JSON Vars',
    variables: {
      cfg: { type: 'json', default: { retries: 2 }, exposed: false, label: 'Config' }
    },
    nodes: [{ id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} }],
    edges: []
  });

  assert.equal(store.workflow.variables.cfg.type, 'json');
  assert.deepEqual(store.workflow.variables.cfg.default, { retries: 2 });

  assert.equal(store.addVariable('items', { type: 'json', default: '[1, 2, 3]' }), true);
  assert.deepEqual(store.workflow.variables.items.default, [1, 2, 3]);

  assert.equal(store.addVariable('emptyObj', { type: 'json', default: '' }), true);
  assert.deepEqual(store.workflow.variables.emptyObj.default, {});

  assert.equal(store.updateVariable('items', { default: { nested: [true, 'ok'] } }), true);
  assert.deepEqual(store.workflow.variables.items.default, { nested: [true, 'ok'] });

  assert.equal(store.undo(), true);
  assert.deepEqual(store.workflow.variables.items.default, [1, 2, 3]);
});

test('NODE_GUIDE_META covers core.switch, core.forEach, and core.transform and EXPRESSION_CATALOG_DEFAULTS covers all 23 pure helpers', () => {
  for (const id of ['core.switch', 'core.forEach', 'core.transform']) {
    assert.ok(NODE_GUIDE_META[id], `Missing NODE_GUIDE_META for ${id}`);
    assert.ok(NODE_GUIDE_META[id].shortDesc.length > 0);
  }

  const expectedHelpers = [
    'jsonParse', 'jsonStringify', 'keys', 'values', 'hasKey', 'jsonMerge',
    'first', 'last', 'slice', 'pluck', 'where', 'find', 'includes', 'sum',
    'split', 'join', 'trim', 'lower', 'upper', 'round', 'coalesce', 'typeOf', 'isNull'
  ];
  const ids = new Set(EXPRESSION_CATALOG_DEFAULTS.map((s) => s.id));
  for (const fn of expectedHelpers) {
    assert.ok(ids.has(fn), `Missing helper '${fn}' in EXPRESSION_CATALOG_DEFAULTS`);
  }
});
