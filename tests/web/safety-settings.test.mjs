import test from 'node:test';
import assert from 'node:assert/strict';

import {
  DEFAULT_STUDIO_SETTINGS,
  normalizeSettings,
  normalizeStuckWatchdogThreshold
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import {
  EXPRESSION_CATALOG_DEFAULTS,
  GAME_STATE_GROUPS
} from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

test('normalizeStuckWatchdogThreshold clamps to 0 or 5..100', () => {
  assert.equal(normalizeStuckWatchdogThreshold(0), 0);
  assert.equal(normalizeStuckWatchdogThreshold(-12), 0);
  assert.equal(normalizeStuckWatchdogThreshold(null), 0);
  assert.equal(normalizeStuckWatchdogThreshold('invalid'), 0);
  assert.equal(normalizeStuckWatchdogThreshold(1), 5);
  assert.equal(normalizeStuckWatchdogThreshold(4), 5);
  assert.equal(normalizeStuckWatchdogThreshold(5), 5);
  assert.equal(normalizeStuckWatchdogThreshold(24.9), 24);
  assert.equal(normalizeStuckWatchdogThreshold(100), 100);
  assert.equal(normalizeStuckWatchdogThreshold(500), 100);
});

test('normalizeSettings preserves and normalizes extra safety fail-safe and Mini-HUD settings', () => {
  const defaults = normalizeSettings({});
  assert.equal(defaults.pauseOnCutscene, true);
  assert.equal(defaults.pauseOnDutyPop, true);
  assert.equal(defaults.pauseOnTell, false);
  assert.equal(defaults.pauseOnGmChat, true);
  assert.equal(defaults.stuckWatchdogThreshold, 0);
  assert.equal(defaults.showMiniHudWhenRunning, false);

  const custom = normalizeSettings({
    pauseOnCutscene: false,
    pauseOnDutyPop: false,
    pauseOnTell: true,
    pauseOnGmChat: false,
    stuckWatchdogThreshold: 3,
    showMiniHudWhenRunning: true
  }, DEFAULT_STUDIO_SETTINGS);

  assert.equal(custom.pauseOnCutscene, false);
  assert.equal(custom.pauseOnDutyPop, false);
  assert.equal(custom.pauseOnTell, true);
  assert.equal(custom.pauseOnGmChat, false);
  assert.equal(custom.stuckWatchdogThreshold, 5);
  assert.equal(custom.showMiniHudWhenRunning, true);
});

test('node-catalog exposes character.isInCutscene, world.isBoundByDuty, and ui.isDutyPopped in catalog and Game State groups', () => {
  const byId = new Map(EXPRESSION_CATALOG_DEFAULTS.map((s) => [s.id, s]));
  assert.equal(byId.get('character.isInCutscene')?.snapshotKey, 'isInCutscene');
  assert.equal(byId.get('world.isBoundByDuty')?.snapshotKey, 'isBoundByDuty');
  assert.equal(byId.get('ui.isDutyPopped')?.snapshotKey, 'isDutyPopped');

  const charGroup = GAME_STATE_GROUPS.find((g) => g.id === 'character');
  const worldGroup = GAME_STATE_GROUPS.find((g) => g.id === 'world');
  const uiGroup = GAME_STATE_GROUPS.find((g) => g.id === 'ui');

  assert.ok(charGroup.flags.some((f) => f.key === 'isInCutscene' && f.expr === 'character.isInCutscene'));
  assert.ok(worldGroup.flags.some((f) => f.key === 'isBoundByDuty' && f.expr === 'world.isBoundByDuty'));
  assert.ok(uiGroup.flags.some((f) => f.key === 'isDutyPopped' && f.expr === 'ui.isDutyPopped'));
});
