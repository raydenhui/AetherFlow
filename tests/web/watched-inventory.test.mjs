import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_STUDIO_SETTINGS,
  HQ_ITEM_ID_OFFSET,
  MAX_WATCHED_ITEMS,
  normalizeItemId,
  normalizeSettings,
  normalizeWatchedItemIds,
  togglePinnedItemId
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import { GAME_STATE_GROUPS } from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

function createRng(seed) {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(1664525, state) + 1013904223) >>> 0;
    return state / 0x100000000;
  };
}

test('normalizeItemId strips HQ offsets and ignores zero/invalid inputs', () => {
  assert.equal(normalizeItemId(36116), 36116);
  assert.equal(normalizeItemId('36116'), 36116);
  assert.equal(normalizeItemId(1036116), 36116);
  assert.equal(normalizeItemId('1000002'), 2);
  assert.equal(normalizeItemId(1000000), 0);
  assert.equal(normalizeItemId(0), 0);
  assert.equal(normalizeItemId(-42), 0);
  assert.equal(normalizeItemId('not-a-number'), 0);
  assert.equal(normalizeItemId(null), 0);
});

test('normalizeWatchedItemIds deduplicates, normalizes HQ offsets, and caps at 64', () => {
  const raw = [0, 'abc', 1036116, 36116, 2];
  for (let i = 100; i < 200; i++) raw.push(i);

  const normalized = normalizeWatchedItemIds(raw);
  assert.equal(normalized.length, MAX_WATCHED_ITEMS);
  assert.equal(normalized[0], 36116);
  assert.equal(normalized[1], 2);
  assert.equal(new Set(normalized).size, MAX_WATCHED_ITEMS);
  assert.ok(normalized.every((id) => id > 0 && id < HQ_ITEM_ID_OFFSET));
});

test('togglePinnedItemId pins, deduplicates, unpins, and respects 64-item cap', () => {
  let ids = [];
  ids = togglePinnedItemId(ids, 1036116, true);
  assert.deepEqual(ids, [36116]);

  // Duplicate pin is a no-op
  ids = togglePinnedItemId(ids, 36116, true);
  assert.deepEqual(ids, [36116]);

  // Invalid pin is a no-op
  ids = togglePinnedItemId(ids, 0, true);
  assert.deepEqual(ids, [36116]);

  // Unpin removes item even when passed with HQ offset
  ids = togglePinnedItemId(ids, 1036116, false);
  assert.deepEqual(ids, []);

  // Cap enforced at 64
  const full = Array.from({ length: MAX_WATCHED_ITEMS }, (_, i) => i + 1);
  const afterOver = togglePinnedItemId(full, 999, true);
  assert.equal(afterOver.length, MAX_WATCHED_ITEMS);
  assert.ok(!afterOver.includes(999));
});

test('normalizeSettings preserves and normalizes watchedItemIds', () => {
  const def = normalizeSettings(DEFAULT_STUDIO_SETTINGS);
  assert.deepEqual(def.watchedItemIds, []);

  const custom = normalizeSettings({ watchedItemIds: [1036116, 0, 2, 36116] });
  assert.deepEqual(custom.watchedItemIds, [36116, 2]);
});

test('GAME_STATE_GROUPS marks inventory group with hasWatchedInventory', () => {
  const inv = GAME_STATE_GROUPS.find((g) => g.id === 'inventory');
  assert.ok(inv, 'Expected inventory group in GAME_STATE_GROUPS');
  assert.equal(inv.hasWatchedInventory, true);
});

test('seeded property: random pin/unpin command sequences preserve uniqueness, normalization, and 64-item cap', () => {
  const rng = createRng(20260420);
  let ids = [];

  for (let step = 0; step < 300; step++) {
    const base = Math.floor(rng() * 100);
    const raw = rng() < 0.35 ? base + HQ_ITEM_ID_OFFSET : base;
    const shouldPin = rng() < 0.65;
    ids = togglePinnedItemId(ids, raw, shouldPin);

    assert.ok(ids.length <= MAX_WATCHED_ITEMS);
    assert.equal(new Set(ids).size, ids.length);
    for (const id of ids) {
      assert.ok(Number.isInteger(id) && id > 0 && id < HQ_ITEM_ID_OFFSET);
    }
  }
});
