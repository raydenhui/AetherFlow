import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_STUDIO_SETTINGS,
  GraphStore,
  normalizeSettings,
  normalizeTrigger,
  validateTriggerHotkey
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

test('validateTriggerHotkey enforces modifiers on non-function keys and rejects Emergency Stop chord', () => {
  assert.equal(validateTriggerHotkey('Ctrl+Alt+1').ok, true);
  assert.equal(validateTriggerHotkey('F9').ok, true);
  assert.equal(validateTriggerHotkey('Shift+F12').ok, true);

  const bare = validateTriggerHotkey('A');
  assert.equal(bare.ok, false);
  assert.equal(bare.reserved, false);

  const estop = validateTriggerHotkey('Ctrl+Shift+Backspace');
  assert.equal(estop.ok, false);
  assert.equal(estop.reserved, true);
});

test('GraphStore trigger CRUD is 1-step undoable and omits triggers when empty for v1 compatibility', () => {
  const store = new GraphStore();
  store.load({
    schemaVersion: 1,
    id: 'wf-trig-ui',
    name: 'Triggers UI Test',
    nodes: [{ id: 's', type: 'core.start', label: 'Start', position: { x: 0, y: 0 }, config: {} }],
    edges: []
  });

  assert.equal(store.workflow.triggersEnabled, false);
  assert.equal(store.workflow.triggers, undefined);

  assert.equal(store.setTriggersEnabled(true), true);
  assert.equal(store.workflow.triggersEnabled, true);

  const added = store.addTrigger({ kind: 'gameState', condition: 'world.territoryId == 962', holdMs: 300 });
  assert.ok(added);
  assert.equal(store.workflow.triggers.length, 1);
  assert.equal(store.workflow.triggers[0].kind, 'gameState');
  assert.equal(store.workflow.triggers[0].holdMs, 300);

  assert.equal(store.updateTrigger(added.id, { kind: 'hotkey', hotkey: 'Ctrl+Alt+2', conflictPolicy: 'preempt' }), true);
  assert.equal(store.workflow.triggers[0].kind, 'hotkey');
  assert.equal(store.workflow.triggers[0].conflictPolicy, 'preempt');

  assert.equal(store.removeTrigger(added.id), true);
  assert.equal(store.workflow.triggers, undefined);

  // Undo restores removed trigger
  assert.equal(store.undo(), true);
  assert.equal(store.workflow.triggers.length, 1);
});

test('normalizeTrigger and normalizeSettings clamp trigger settings safely', () => {
  const t = normalizeTrigger({ kind: 'interval', intervalMs: 100, cooldownMs: 50 });
  assert.equal(t.intervalMs, 1000);
  assert.equal(t.cooldownMs, 500);

  assert.equal(DEFAULT_STUDIO_SETTINGS.triggersArmed, false);
  assert.equal(DEFAULT_STUDIO_SETTINGS.disarmTriggersOnEmergencyStop, true);
  const s = normalizeSettings({ triggersArmed: true, disarmTriggersOnEmergencyStop: false });
  assert.equal(s.triggersArmed, true);
  assert.equal(s.disarmTriggersOnEmergencyStop, false);
});
