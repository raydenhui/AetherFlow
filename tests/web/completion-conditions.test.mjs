import test from 'node:test';
import assert from 'node:assert/strict';
import {
  COMPLETION_PRESETS,
  DEFAULT_COMPLETION_CONFIG,
  GraphStore,
  getLowSettleHint,
  getRecommendedCompletionPreset,
  resolveCompletionPresetExpression
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

const HANDOVER_SCHEMA = {
  typeId: 'game.handOverItem',
  displayName: 'Hand Over Item (Request)',
  category: 'Quests & Turn-In',
  supportsCompletionCondition: true,
  execInputs: [{ id: 'exec.in', label: 'In' }],
  execOutputs: [
    { id: 'exec.out', label: 'Out' },
    { id: 'exec.error', label: 'OnError' }
  ],
  parameters: [
    { key: 'itemId', label: 'Item ID', fieldType: 'itemPicker', defaultValue: 0 },
    { key: 'settleMs', label: 'Post-Handover Settle (ms)', fieldType: 'int', defaultValue: 600 }
  ]
};

test('COMPLETION_PRESETS covers all 7 presets and resolves canonical expressions cleanly', () => {
  const ids = COMPLETION_PRESETS.map((p) => p.id);
  assert.deepEqual(ids, [
    'custom',
    'addonClosed',
    'addonOpened',
    'notOccupied',
    'levesDecreased',
    'acceptedLevesChanged',
    'gilChanged'
  ]);

  assert.equal(resolveCompletionPresetExpression({ preset: 'addonClosed', presetTarget: 'Request' }), '!ui.addonVisible("Request")');
  assert.equal(resolveCompletionPresetExpression({ preset: 'addonOpened', presetTarget: 'SelectString' }), 'ui.addonVisible("SelectString")');
  assert.equal(resolveCompletionPresetExpression({ preset: 'addonClosed', presetTarget: 'A"B\\C' }), '!ui.addonVisible("A\\"B\\\\C")');
  assert.equal(resolveCompletionPresetExpression({ preset: 'notOccupied' }), '!character.isOccupied');
  assert.equal(resolveCompletionPresetExpression({ preset: 'levesDecreased' }), 'leves.allowances < $before.leveAllowances');
  assert.equal(resolveCompletionPresetExpression({ preset: 'acceptedLevesChanged' }), 'leves.accepted != $before.acceptedLeves');
  assert.equal(resolveCompletionPresetExpression({ preset: 'gilChanged' }), 'character.gil != $before.gil');
  assert.equal(resolveCompletionPresetExpression({ preset: 'custom', condition: 'character.gil > 100' }), 'character.gil > 100');
});

test('getLowSettleHint triggers only for game.* nodes with literal settleMs < 350 and completion disabled', () => {
  const lowNode = {
    id: 'n1',
    type: 'game.handOverItem',
    config: { settleMs: 250 }
  };
  const hint = getLowSettleHint(lowNode, HANDOVER_SCHEMA);
  assert.ok(hint);
  assert.equal(hint.currentSettleMs, 250);
  assert.equal(hint.recommendedSettleMs, 600);
  assert.equal(hint.recommendedCompletion.preset, 'addonClosed');
  assert.equal(hint.recommendedCompletion.presetTarget, 'Request');

  // Does not trigger when completion is already enabled
  assert.equal(getLowSettleHint({ ...lowNode, completion: { enabled: true, preset: 'notOccupied' } }, HANDOVER_SCHEMA), null);

  // Does not trigger when settleMs >= 350, omitted, or expression template
  assert.equal(getLowSettleHint({ ...lowNode, config: { settleMs: 350 } }, HANDOVER_SCHEMA), null);
  assert.equal(getLowSettleHint({ ...lowNode, config: {} }, HANDOVER_SCHEMA), null);
  assert.equal(getLowSettleHint({ ...lowNode, config: { settleMs: '{{ vars.s }}' } }, HANDOVER_SCHEMA), null);

  // Does not trigger on non-game nodes
  assert.equal(getLowSettleHint({ id: 'n2', type: 'core.delay', config: { settleMs: 100 } }, HANDOVER_SCHEMA), null);
});

test('getRecommendedCompletionPreset covers all 8 game.* node types', () => {
  const gameTypes = [
    'game.interactNpc',
    'game.talkAdvance',
    'game.selectMenu',
    'game.selectYesNo',
    'game.leveAction',
    'game.handOverItem',
    'game.completeTurnIn',
    'game.closeAddons'
  ];
  const validPresetIds = new Set(COMPLETION_PRESETS.map((p) => p.id));
  for (const t of gameTypes) {
    const rec = getRecommendedCompletionPreset(t);
    assert.equal(rec.enabled, true, `${t} should recommend enabled=true`);
    assert.ok(validPresetIds.has(rec.preset), `${t} preset should be valid`);
  }
});

test('GraphStore manages node.completion updates, normalization, null omission, undo/redo, and copy/paste', () => {
  const store = new GraphStore();
  store.load({
    schemaVersion: 1,
    id: 'wf-comp',
    name: 'Comp Test',
    variables: {},
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {}, completion: null }
    ],
    edges: []
  });

  // Null completion stripped on load for clean v1 JSON
  assert.equal(Object.prototype.hasOwnProperty.call(store.getNode('n_start'), 'completion'), false);

  const added = store.addNode(HANDOVER_SCHEMA, { x: 240, y: 120 });
  assert.equal(added.config.settleMs, 600);
  assert.equal(Object.prototype.hasOwnProperty.call(added, 'completion'), false);

  // Update completion with out-of-bounds values -> clamped cleanly
  store.updateNode(added.id, {
    completion: {
      enabled: true,
      preset: 'addonClosed',
      presetTarget: 'Request',
      pollIntervalMs: 5,
      timeoutMs: -100,
      stableForMs: -20,
      onTimeout: 'continue'
    }
  });

  const updated = store.getNode(added.id);
  assert.deepEqual(updated.completion, {
    ...DEFAULT_COMPLETION_CONFIG,
    enabled: true,
    preset: 'addonClosed',
    presetTarget: 'Request',
    pollIntervalMs: 20,
    timeoutMs: 0,
    stableForMs: 0,
    onTimeout: 'continue'
  });

  // Copy/paste preserves completion cleanly
  const dup = store.duplicateNodes([added.id]);
  assert.equal(dup.nodes.length, 1);
  assert.equal(dup.nodes[0].completion.presetTarget, 'Request');

  // Clearing with null omits completion again and supports undo
  store.updateNode(added.id, { completion: null });
  assert.equal(Object.prototype.hasOwnProperty.call(store.getNode(added.id), 'completion'), false);

  assert.equal(store.undo(), true);
  assert.equal(store.getNode(added.id).completion.preset, 'addonClosed');
});
