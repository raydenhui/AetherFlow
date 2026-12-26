import test from 'node:test';
import assert from 'node:assert/strict';
import {
  GraphStore,
  VALID_VAR_DIRECTIONS,
  classifyContractBinding,
  filterWorkflowPickerCandidates,
  formatContractBinding,
  isInlineInsertableSchema,
  parseBindingsText,
  serializeBindingsText
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import { NODE_GUIDE_META } from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

const RETURN_SCHEMA = {
  typeId: 'core.return',
  displayName: 'Return',
  category: 'Control Flow',
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [{ id: 'exec.error', label: 'OnError' }],
  parameters: [{ key: 'returnFields', fieldType: 'string', defaultValue: '{}' }]
};

test('GraphStore preserves variable direction, required, and description with 1-step undo', () => {
  assert.deepEqual(VALID_VAR_DIRECTIONS, ['local', 'input', 'output', 'inout']);
  const store = new GraphStore();
  store.load({
    schemaVersion: 1,
    id: 'wf-contract',
    name: 'Contract',
    nodes: [{ id: 's', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} }],
    edges: []
  });

  assert.equal(store.addVariable('itemId', {
    type: 'int',
    default: 0,
    direction: 'input',
    required: true,
    description: 'Target item ID'
  }), true);
  assert.equal(store.workflow.variables.itemId.direction, 'input');
  assert.equal(store.workflow.variables.itemId.required, true);
  assert.equal(store.workflow.variables.itemId.description, 'Target item ID');

  assert.equal(store.updateVariable('itemId', { direction: 'inout', required: false }), true);
  assert.equal(store.workflow.variables.itemId.direction, 'inout');
  assert.equal(store.workflow.variables.itemId.required, undefined);

  assert.equal(store.undo(), true);
  assert.equal(store.workflow.variables.itemId.direction, 'input');
  assert.equal(store.workflow.variables.itemId.required, true);
});

test('parseBindingsText and serializeBindingsText preserve nested expressions and JSON literals cleanly', () => {
  const parsed = parseBindingsText('a=max(1, 2), b={{ vars.foo }}, c="hello, world"');
  assert.deepEqual(parsed, {
    a: 'max(1, 2)',
    b: '{{ vars.foo }}',
    c: '"hello, world"'
  });
  assert.equal(serializeBindingsText(parsed), 'a=max(1, 2), b={{ vars.foo }}, c="hello, world"');

  const fromJson = parseBindingsText('{"msg":"hello world","count":5,"dyn":"{{ vars.x }}"}');
  assert.deepEqual(fromJson, {
    msg: '"hello world"',
    count: '5',
    dyn: '{{ vars.x }}'
  });
  assert.equal(serializeBindingsText(fromJson), 'msg="hello world", count=5, dyn={{ vars.x }}');
});

test('filterWorkflowPickerCandidates excludes self, cycle-creating targets, and applies search query', () => {
  const workflows = [
    { id: 'wf-root', name: 'Root Loop' },
    { id: 'wf-mid', name: 'Middle Step' },
    { id: 'wf-leaf', name: 'Leaf Helper' },
    { id: 'wf-craft', name: 'Craft Turn-In' }
  ];

  // Current workflow is wf-mid; wf-root calls wf-mid so wf-root and wf-mid would create cycles.
  const eligible = filterWorkflowPickerCandidates(workflows, 'wf-mid', ['wf-root', 'wf-mid'], '');
  assert.deepEqual(eligible.map((w) => w.id), ['wf-leaf', 'wf-craft']);

  const searchedByName = filterWorkflowPickerCandidates(workflows, 'wf-mid', ['wf-root', 'wf-mid'], 'turn-in');
  assert.deepEqual(searchedByName.map((w) => w.id), ['wf-craft']);

  const searchedById = filterWorkflowPickerCandidates(workflows, 'wf-mid', ['wf-root', 'wf-mid'], 'LEAF');
  assert.deepEqual(searchedById.map((w) => w.id), ['wf-leaf']);
});

test('classifyContractBinding and formatContractBinding round-trip Fixed and Expression modes across types', () => {
  assert.deepEqual(classifyContractBinding('', 'string'), { mode: 'fixed', value: '' });
  assert.deepEqual(classifyContractBinding('"hello world"', 'string'), { mode: 'fixed', value: 'hello world' });
  assert.deepEqual(classifyContractBinding('vars.title', 'string'), { mode: 'expression', value: 'vars.title' });
  assert.deepEqual(classifyContractBinding('{{ vars.title }}', 'string'), { mode: 'expression', value: '{{ vars.title }}' });
  assert.deepEqual(classifyContractBinding('42', 'int'), { mode: 'fixed', value: '42' });
  assert.deepEqual(classifyContractBinding('vars.n + 1', 'int'), { mode: 'expression', value: 'vars.n + 1' });
  assert.deepEqual(classifyContractBinding('3.5', 'float'), { mode: 'fixed', value: '3.5' });
  assert.deepEqual(classifyContractBinding('true', 'bool'), { mode: 'fixed', value: 'true' });
  assert.deepEqual(classifyContractBinding('{"a":1}', 'json'), { mode: 'fixed', value: '{"a":1}' });

  assert.equal(formatContractBinding('hello world', 'fixed', 'string'), '"hello world"');
  assert.equal(formatContractBinding('vars.x + 1', 'expression', 'int'), 'vars.x + 1');
  assert.equal(formatContractBinding('42', 'fixed', 'int'), '42');
  assert.equal(formatContractBinding('true', 'fixed', 'bool'), 'true');
  assert.equal(formatContractBinding('', 'fixed', 'string'), '');
});

test('core.return is documented, excluded from inline edge insertion (#24), allowed from output ports (#31), and rejected from input ports', () => {
  assert.ok(NODE_GUIDE_META['core.return']);
  assert.equal(isInlineInsertableSchema(RETURN_SCHEMA), false);

  const store = new GraphStore();
  store.load({
    schemaVersion: 1,
    id: 'wf-ret-port',
    name: 'Return Port',
    nodes: [{ id: 's', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} }],
    edges: []
  });

  const res = store.addAndConnectNode(
    { nodeId: 's', portId: 'exec.out', dir: 'out' },
    RETURN_SCHEMA
  );
  assert.ok(res && res.node && res.edge);
  assert.equal(res.node.type, 'core.return');
  assert.equal(res.edge.fromNode, 's');
  assert.equal(res.edge.fromPort, 'exec.out');
  assert.equal(res.edge.toNode, res.node.id);
  assert.equal(res.edge.toPort, 'exec.in');

  // Cannot spawn core.return upstream of an input port because it has zero normal outgoing ports.
  const invalidUpstream = store.addAndConnectNode(
    { nodeId: res.node.id, portId: 'exec.in', dir: 'in' },
    RETURN_SCHEMA
  );
  assert.equal(invalidUpstream, null);
});
