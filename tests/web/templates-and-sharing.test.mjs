import test from 'node:test';
import assert from 'node:assert/strict';
import {
  isShareCode,
  isBundleShareCode,
  filterTemplates
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function mulberry32(seed) {
  let t = seed >>> 0;
  return () => {
    t += 0x6d2b79f5;
    let x = Math.imul(t ^ (t >>> 15), 1 | t);
    x ^= x + Math.imul(x ^ (x >>> 7), 61 | x);
    return ((x ^ (x >>> 14)) >>> 0) / 4294967296;
  };
}

const SAMPLE_TEMPLATES = [
  {
    id: 'leve-turnin',
    name: 'Levequest Turn-In Micro-Loop',
    category: 'Quests & Turn-In',
    description: 'Loops while leve allowances and HQ turn-in items remain.',
    nodeCount: 8,
    edgeCount: 10,
    tags: ['leves', 'turn-in', 'loop', 'hq']
  },
  {
    id: 'repeat-npc-menu',
    name: 'Repeat NPC Menu & Dialog Interaction',
    category: 'NPC & UI',
    description: 'Interacts with a target NPC for a fixed count and selects a menu option.',
    nodeCount: 7,
    edgeCount: 7,
    tags: ['npc', 'menu', 'dialog', 'for-loop']
  },
  {
    id: 'dialog-yesno-guard',
    name: 'Safe Talk Advance + Prompt-Guarded Yes/No',
    category: 'NPC & UI',
    description: 'Advances dialogue safely and confirms a prompt-guarded SelectYesno.',
    nodeCount: 5,
    edgeCount: 4,
    tags: ['talk', 'yesno', 'safety', 'guard']
  },
  {
    id: 'resilient-retry-pattern',
    name: 'Retry + OnError Recovery & Logging Blueprint',
    category: 'Patterns',
    description: 'Demonstrates structured retry attempts with OnError recovery.',
    nodeCount: 10,
    edgeCount: 10,
    tags: ['resilience', 'error-handling', 'retry', 'logging']
  },
  {
    id: 'subworkflow-caller',
    name: 'Reusable Sub-Workflow Blueprint',
    category: 'Patterns',
    description: 'Invokes a reusable child workflow inside a counted loop.',
    nodeCount: 6,
    edgeCount: 6,
    tags: ['subworkflow', 'modular', 'reusable', 'batch']
  }
];

test('isShareCode accepts valid AF1 Base64URL codes and rejects malformed or non-string inputs', () => {
  assert.equal(isShareCode('AF1:abcd1234'), true);
  assert.equal(isShareCode('  AF1:AbCd_1234-XyZ90  \n'), true);

  assert.equal(isShareCode(''), false);
  assert.equal(isShareCode('   '), false);
  assert.equal(isShareCode(null), false);
  assert.equal(isShareCode(undefined), false);
  assert.equal(isShareCode(12345), false);
  assert.equal(isShareCode('AF1:1234567'), false); // < 8 payload chars
  assert.equal(isShareCode('AF1B:abcdefghij'), false); // bundle prefix rejected by AF1 check
  assert.equal(isShareCode('AF2:abcdefghij'), false); // wrong version prefix
  assert.equal(isShareCode('af1:abcdefghij'), false); // lowercase prefix
  assert.equal(isShareCode('AF1:abcd+efgh'), false); // non-URL base64 +
  assert.equal(isShareCode('AF1:abcd/efgh'), false); // non-URL base64 /
  assert.equal(isShareCode('AF1:abcdefgh='), false); // padding =
  assert.equal(isShareCode('AF1:abcd efgh'), false); // internal whitespace
  assert.equal(isShareCode('{"schemaVersion":1,"id":"test"}'), false);
});

test('isBundleShareCode accepts valid AF1B Base64URL codes and rejects AF1 or malformed inputs', () => {
  assert.equal(isBundleShareCode('AF1B:abcd1234'), true);
  assert.equal(isBundleShareCode('  AF1B:AbCd_1234-XyZ90  \n'), true);

  assert.equal(isBundleShareCode('AF1:abcd1234'), false);
  assert.equal(isBundleShareCode('af1b:abcd1234'), false);
  assert.equal(isBundleShareCode('AF1B:1234567'), false);
  assert.equal(isBundleShareCode('AF1B:abcd+efgh'), false);
  assert.equal(isBundleShareCode('AF1B:abcd/efgh'), false);
  assert.equal(isBundleShareCode('AF1B:abcdefgh='), false);
  assert.equal(isBundleShareCode(null), false);
  assert.equal(isBundleShareCode(42), false);
});

test('filterTemplates filters accurately by category, name, id, description, and tags', () => {
  assert.equal(filterTemplates(SAMPLE_TEMPLATES).length, 5);
  assert.equal(filterTemplates(SAMPLE_TEMPLATES, { category: 'all' }).length, 5);
  assert.equal(filterTemplates(SAMPLE_TEMPLATES, { category: 'NPC & UI' }).length, 2);
  assert.equal(filterTemplates(SAMPLE_TEMPLATES, { category: 'patterns' }).length, 2);
  assert.equal(filterTemplates(SAMPLE_TEMPLATES, { category: 'Unknown' }).length, 0);

  // Match by tag
  const hq = filterTemplates(SAMPLE_TEMPLATES, { search: 'hq' });
  assert.deepEqual(hq.map((t) => t.id), ['leve-turnin']);

  // Match by id
  const sub = filterTemplates(SAMPLE_TEMPLATES, { search: 'subworkflow-caller' });
  assert.deepEqual(sub.map((t) => t.id), ['subworkflow-caller']);

  // Combined category + search
  const guard = filterTemplates(SAMPLE_TEMPLATES, { category: 'NPC & UI', search: 'yesno' });
  assert.deepEqual(guard.map((t) => t.id), ['dialog-yesno-guard']);

  // Tolerates null/non-array inputs cleanly
  assert.deepEqual(filterTemplates(null), []);
  assert.equal(filterTemplates([null, ...SAMPLE_TEMPLATES]).length, 5);
});

test('seeded property: isShareCode and isBundleShareCode match Base64URL grammar across 100 generated inputs', () => {
  const rand = mulberry32(40402026);
  const b64url = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_';
  const illegal = '+/= !?@#{}[]';

  for (let i = 0; i < 100; i++) {
    const len = 8 + Math.floor(rand() * 48);
    let payload = '';
    for (let c = 0; c < len; c++) {
      payload += b64url[Math.floor(rand() * b64url.length)];
    }
    const valid = `AF1:${payload}`;
    assert.equal(isShareCode(valid), true, `Expected valid share code: ${valid}`);
    assert.equal(isShareCode(` ${valid}\t`), true);
    assert.equal(isBundleShareCode(valid), false);

    const validBundle = `AF1B:${payload}`;
    assert.equal(isBundleShareCode(validBundle), true, `Expected valid bundle code: ${validBundle}`);
    assert.equal(isShareCode(validBundle), false);

    // Mutating one char to an illegal symbol must make both return false
    const pos = Math.floor(rand() * payload.length);
    const badChar = illegal[Math.floor(rand() * illegal.length)];
    const invalid = `AF1:${payload.slice(0, pos)}${badChar}${payload.slice(pos + 1)}`;
    assert.equal(isShareCode(invalid), false, `Expected invalid share code: ${invalid}`);
    const invalidBundle = `AF1B:${payload.slice(0, pos)}${badChar}${payload.slice(pos + 1)}`;
    assert.equal(isBundleShareCode(invalidBundle), false, `Expected invalid bundle code: ${invalidBundle}`);
  }
});

test('seeded property: filterTemplates always returns a deterministic subset honoring category and search', () => {
  const rand = mulberry32(987654);
  const categories = ['all', 'Quests & Turn-In', 'NPC & UI', 'Patterns', 'Other'];
  const queries = ['', 'loop', 'npc', 'retry', 'subworkflow', 'guard', 'nonexistent'];

  for (let i = 0; i < 50; i++) {
    const category = categories[Math.floor(rand() * categories.length)];
    const search = queries[Math.floor(rand() * queries.length)];
    const out = filterTemplates(SAMPLE_TEMPLATES, { category, search });

    assert.ok(out.length <= SAMPLE_TEMPLATES.length);
    for (const item of out) {
      if (category !== 'all') {
        assert.equal(item.category.toLowerCase(), category.toLowerCase());
      }
      if (search) {
        const hay = `${item.name} ${item.id} ${item.category} ${item.description} ${item.tags.join(' ')}`.toLowerCase();
        assert.ok(hay.includes(search.toLowerCase()));
      }
    }
  }
});
