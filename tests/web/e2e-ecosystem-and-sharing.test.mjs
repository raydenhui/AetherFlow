import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import {
  normalizeExtensionListPayload,
  summarizeExtensions,
  normalizeSamplePacksPayload,
  filterTemplates,
  isShareCode,
  isBundleShareCode,
  parseConfigValue
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import {
  NODE_GUIDE_META,
  EXPRESSION_FUNCTIONS,
  EXPRESSION_CATALOG_DEFAULTS,
  filterExpressionFunctions,
  filterExpressionCatalog
} from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';
import { resolveRepoPath } from './e2e-helpers.mjs';

// E2E-D8-T1-04 (#110)
test('E2E-D8-T1-04: extension normalization, summary, sample packs, and shipped pack JSON fixtures', () => {
  const normalized = normalizeExtensionListPayload([
    { id: 'vnavmesh', kind: 'pack', status: 'Active', stateNamespaces: ['vnavmesh'], nodeCount: 4 },
    { id: 'lifestream', kind: 'pack', status: 'PluginMissing', stateNamespaces: ['lifestream'], nodeCount: 3 },
    { id: 'my-addon', kind: 'addon', status: 'Active', stateNamespaces: ['myaddon'], nodeCount: 2 }
  ]);
  const summary = summarizeExtensions(normalized.extensions);
  assert.equal(summary.total, 3);
  assert.equal(summary.active, 2);
  assert.equal(summary.pluginMissing, 1);

  const samples = normalizeSamplePacksPayload([
    { packId: 'vnavmesh', displayName: 'vnavmesh', requiredPlugin: 'vnavmesh', installed: true },
    { packId: 'lifestream', displayName: 'Lifestream', requiredPlugin: 'Lifestream', installed: false }
  ]);
  assert.equal(samples.length, 2);
  assert.equal(samples[0].packId, 'vnavmesh');

  for (const file of ['vnavmesh.pack.json', 'lifestream.pack.json']) {
    const raw = fs.readFileSync(resolveRepoPath('docs', 'examples', 'packs', file), 'utf8');
    const parsed = JSON.parse(raw);
    assert.equal(parsed.packSchemaVersion, 1);
    assert.ok(Array.isArray(parsed.nodes) && parsed.nodes.length > 0);
  }
});

// E2E-D8-T1-05 (#116)
test('E2E-D8-T1-05: template gallery filtering across all 7 starter template IDs', () => {
  const allSeven = [
    { id: 'leve-turnin', name: 'Levequest Turn-In', category: 'Leves', description: 'Turn in levequests' },
    { id: 'repeat-npc-menu', name: 'Repeat NPC Menu', category: 'NPC', description: 'Loop NPC menus' },
    { id: 'dialog-yesno-guard', name: 'Dialog Yes/No Guard', category: 'Safety', description: 'Guard prompts' },
    { id: 'resilient-retry-pattern', name: 'Resilient Retry Pattern', category: 'Patterns', description: 'Retry loop' },
    { id: 'subworkflow-caller', name: 'Sub-Workflow Caller', category: 'Patterns', description: 'Calls child' },
    { id: 'json-batch-pipeline', name: 'JSON Batch Pipeline', category: 'Data', description: 'Transform & switch' },
    { id: 'typed-subworkflow-worker', name: 'Typed Sub-Workflow Worker', category: 'Patterns', description: 'Typed contract' }
  ];

  assert.equal(filterTemplates(allSeven, { category: 'all', search: '' }).length, 7);
  assert.equal(filterTemplates(allSeven, { category: 'Data', search: '' })[0].id, 'json-batch-pipeline');
  assert.equal(filterTemplates(allSeven, { category: 'all', search: 'typed' })[0].id, 'typed-subworkflow-worker');
  assert.equal(filterTemplates(allSeven, { category: 'Patterns', search: '' }).length, 3);
});

// E2E-D8-T2-03 (#111A/B)
test('E2E-D8-T2-03: AF1/AF1B share-code detection, code field parsing, and 22-node catalog entry', () => {
  assert.equal(isShareCode('AF1:abcdefghijkl'), true);
  assert.equal(isShareCode('AF1B:abcdefghijkl'), false);
  assert.equal(isBundleShareCode('AF1B:abcdefghijkl'), true);
  assert.equal(isBundleShareCode('AF1:abcdefghijkl'), false);

  const script = 'const x = 1;\nreturn { total: x + 2 };';
  assert.equal(parseConfigValue(script, 'code'), script);

  const nodeIds = Object.keys(NODE_GUIDE_META);
  assert.equal(nodeIds.length, 22);
  assert.ok(nodeIds.includes('core.code'));
});

// E2E-D8-T2-04 (#112)
test('E2E-D8-T2-04: node-catalog includes all 7 new expression helpers and character.clientLanguage', () => {
  for (const fn of ['replace', 'startsWith', 'endsWith', 'floor', 'ceil', 'abs', 'now']) {
    assert.ok(
      EXPRESSION_CATALOG_DEFAULTS.some((entry) => entry.id === fn || String(entry.signature || '').startsWith(`${fn}(`)),
      `Missing expression function ${fn}`
    );
    assert.ok(filterExpressionCatalog(EXPRESSION_CATALOG_DEFAULTS, { query: fn }).items.length >= 1, `filterExpressionCatalog('${fn}') returned empty`);
  }

  assert.ok(
    EXPRESSION_CATALOG_DEFAULTS.some((s) => s.id === 'character.clientLanguage'),
    'Missing character.clientLanguage in EXPRESSION_CATALOG_DEFAULTS'
  );
  assert.ok(filterExpressionCatalog(EXPRESSION_CATALOG_DEFAULTS, { query: 'clientLanguage' }).items.length >= 1);
});
