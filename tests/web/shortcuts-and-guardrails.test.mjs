import test from 'node:test';
import assert from 'node:assert/strict';
import {
  KEYBOARD_SHORTCUTS
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

test('KEYBOARD_SHORTCUTS defines all 3 required groups with non-empty keycaps and descriptions', () => {
  assert.ok(Array.isArray(KEYBOARD_SHORTCUTS));
  assert.deepEqual(
    KEYBOARD_SHORTCUTS.map((g) => g.title),
    ['Navigation & Pan', 'Selection & Editing', 'Workflow & Debug']
  );

  for (const group of KEYBOARD_SHORTCUTS) {
    assert.ok(typeof group.id === 'string' && group.id.length > 0);
    assert.ok(Array.isArray(group.items) && group.items.length >= 3);
    for (const item of group.items) {
      assert.ok(Array.isArray(item.keys) && item.keys.length > 0);
      assert.ok(item.keys.every((k) => typeof k === 'string' && k.trim().length > 0));
      assert.ok(typeof item.label === 'string' && item.label.trim().length > 0);
      assert.ok(typeof item.description === 'string' && item.description.trim().length > 0);
    }
  }
});

test('KEYBOARD_SHORTCUTS documents core navigation, selection, editing, and debug shortcuts', () => {
  const flatKeys = KEYBOARD_SHORTCUTS.flatMap((g) => g.items.map((i) => i.keys.join('+')));
  for (const expected of [
    'Space+Drag',
    'Middle-Drag',
    'V',
    'H',
    'Ctrl+K',
    'M',
    'Shift+Click',
    'Ctrl+A',
    'Ctrl+C',
    'Ctrl+V',
    'Ctrl+D',
    'D',
    'Ctrl+Z',
    'Ctrl+Y',
    'Ctrl+S',
    '?'
  ]) {
    assert.ok(flatKeys.includes(expected), `Expected shortcut "${expected}" in KEYBOARD_SHORTCUTS`);
  }
});
