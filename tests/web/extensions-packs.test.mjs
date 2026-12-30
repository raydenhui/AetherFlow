import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  getExpressionCompletions,
  normalizeExtensionListPayload,
  normalizeSamplePacksPayload,
  summarizeExtensions
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';
import {
  filterExpressionCatalog,
  groupNodeCatalog
} from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..', '..');

test('normalizeExtensionListPayload normalizes statuses, tier labels, counts, and handles edge inputs', () => {
  const empty = normalizeExtensionListPayload(null);
  assert.equal(empty.packsDirectory, '');
  assert.deepEqual(empty.extensions, []);

  const payload = normalizeExtensionListPayload({
    packsDirectory: '/config/packs',
    extensions: [
      {
        id: 'vnavmesh',
        name: 'vnavmesh Navigation',
        version: '1.0.0',
        tier: 'tier1-pack',
        status: 'Active',
        requiredPlugin: 'vnavmesh',
        nodeCount: 2,
        stateFieldCount: 2,
        stateNamespaces: ['vnavmesh', '  '],
        sourceFile: 'vnavmesh.pack.json'
      },
      {
        id: 'lifestream',
        name: 'Lifestream Travel',
        version: '1.0.0',
        tier: 'tier1-pack',
        status: 'PluginMissing',
        requiredPlugin: 'Lifestream',
        nodeCount: 2,
        stateFieldCount: 1,
        stateNamespaces: ['lifestream'],
        error: "Plugin 'Lifestream' is not currently loaded."
      },
      {
        id: 'custom-addon',
        name: 'Custom Addon',
        tier: 'tier3-addon',
        status: 'BogusStatus',
        nodeCount: -3,
        stateFieldCount: 'invalid'
      }
    ]
  });

  assert.equal(payload.packsDirectory, '/config/packs');
  assert.equal(payload.extensions.length, 3);
  assert.equal(payload.extensions[0].tierLabel, 'Tier 1 Pack');
  assert.deepEqual(payload.extensions[0].stateNamespaces, ['vnavmesh']);
  assert.equal(payload.extensions[1].status, 'PluginMissing');
  assert.equal(payload.extensions[2].tierLabel, 'Tier 3 Addon');
  assert.equal(payload.extensions[2].status, 'Faulted');
  assert.equal(payload.extensions[2].nodeCount, 0);
  assert.equal(payload.extensions[2].stateFieldCount, 0);
});

test('summarizeExtensions aggregates Active, PluginMissing, Faulted, node, and state field counts', () => {
  const { extensions } = normalizeExtensionListPayload({
    packsDirectory: '/packs',
    extensions: [
      { id: 'a', status: 'Active', nodeCount: 3, stateFieldCount: 2 },
      { id: 'b', status: 'PluginMissing', nodeCount: 2, stateFieldCount: 1 },
      { id: 'c', status: 'Faulted', nodeCount: 0, stateFieldCount: 0 },
      { id: 'd', status: 'Active', nodeCount: 1, stateFieldCount: 4 }
    ]
  });

  const stats = summarizeExtensions(extensions);
  assert.deepEqual(stats, {
    total: 4,
    active: 2,
    pluginMissing: 1,
    faulted: 1,
    totalNodes: 6,
    totalStateFields: 7
  });
});

test('groupNodeCatalog dynamically surfaces Tier 1 pack schemas in palette, search, and inline wire insert', () => {
  const vnavPack = JSON.parse(fs.readFileSync(path.join(repoRoot, 'docs/examples/packs/vnavmesh.pack.json'), 'utf8'));
  const lsPack = JSON.parse(fs.readFileSync(path.join(repoRoot, 'docs/examples/packs/lifestream.pack.json'), 'utf8'));

  const toSchema = (pack, node) => ({
    typeId: node.typeId,
    displayName: node.displayName,
    category: node.category || pack.category || pack.name,
    description: node.description,
    accentColor: node.accentColor || pack.accentColor,
    execInputs: node.execInputs,
    execOutputs: node.execOutputs,
    parameters: node.parameters,
    supportsCompletionCondition: true
  });

  const schemas = [
    {
      typeId: 'core.start',
      displayName: 'Start',
      category: 'Control Flow',
      description: 'Start node',
      accentColor: '#22c55e',
      execInputs: [],
      execOutputs: [{ id: 'exec.out', label: 'Out' }],
      parameters: []
    },
    ...vnavPack.nodes.map((n) => toSchema(vnavPack, n)),
    ...lsPack.nodes.map((n) => toSchema(lsPack, n))
  ];

  const grouped = groupNodeCatalog(schemas, { inlineInsertOnly: true });
  assert.equal(grouped.totalCount, 4);
  assert.ok(grouped.groups.some((g) => g.name === 'Navigation (vnavmesh)' && g.count === 2));
  assert.ok(grouped.groups.some((g) => g.name === 'Travel (Lifestream)' && g.count === 2));

  const searchRes = groupNodeCatalog(schemas, { search: 'vnavmesh' });
  assert.equal(searchRes.filteredCount, 2);
  assert.ok(searchRes.groups[0].items.some((i) => i.typeId === 'pack.vnavmesh.moveTo'));
});

test('filterExpressionCatalog and getExpressionCompletions surface dynamic ext.<namespace>.* symbols', () => {
  const dynamicCatalog = [
    {
      id: 'ext.vnavmesh.isReady',
      group: 'Extensions',
      kind: 'property',
      signature: 'ext.vnavmesh.isReady',
      returnType: 'bool',
      threadingMode: 'Snapshot',
      description: 'vnavmesh: NavMesh Ready.',
      example: 'ext.vnavmesh.isReady'
    },
    {
      id: 'ext.vnavmesh.isMoving',
      group: 'Extensions',
      kind: 'property',
      signature: 'ext.vnavmesh.isMoving',
      returnType: 'bool',
      threadingMode: 'Snapshot',
      description: 'vnavmesh: Path Running.',
      example: 'ext.vnavmesh.isMoving'
    }
  ];

  const filtered = filterExpressionCatalog(dynamicCatalog, { group: 'Extensions', search: 'vnavmesh' });
  assert.equal(filtered.filteredCount, 2);
  assert.ok(filtered.items.some((s) => s.id === 'ext.vnavmesh.isReady'));

  const ac = getExpressionCompletions('ext.vnav', 8, { catalog: dynamicCatalog });
  assert.ok(ac.items.some((item) => item.label === 'ext.vnavmesh.isReady'));
  assert.ok(ac.items.some((item) => item.label === 'ext.vnavmesh.isMoving'));
});

test('groupNodeCatalog surfaces Tier 3 ext.<addon>.* schemas cleanly alongside Tier 1 packs', () => {
  const schemas = [
    {
      typeId: 'ext.artisan.craft',
      displayName: 'Craft Recipe',
      category: 'Crafting (Artisan)',
      description: 'Runs an Artisan craft over Tier 3 IPC.',
      accentColor: '#f59e0b',
      execInputs: [{ id: 'exec.in', label: 'In' }],
      execOutputs: [
        { id: 'exec.out', label: 'Finished' },
        { id: 'exec.error', label: 'OnError' }
      ],
      parameters: [{ key: 'recipeId', label: 'Recipe ID', fieldType: 'int', defaultValue: 0 }],
      supportsCompletionCondition: true
    }
  ];

  const grouped = groupNodeCatalog(schemas, { inlineInsertOnly: true });
  assert.equal(grouped.totalCount, 1);
  assert.equal(grouped.groups[0].name, 'Crafting (Artisan)');
  assert.equal(grouped.groups[0].items[0].packPrefix, 'ext');
  assert.equal(grouped.groups[0].items[0].typeId, 'ext.artisan.craft');
});

test('normalizeSamplePacksPayload normalizes sample entries, defaults fields, and handles malformed inputs', () => {
  assert.deepEqual(normalizeSamplePacksPayload(null), []);
  assert.deepEqual(normalizeSamplePacksPayload({}), []);

  const fromWrapper = normalizeSamplePacksPayload({
    samples: [
      {
        packId: ' vnavmesh ',
        name: 'vnavmesh Navigation',
        version: '1.0.0',
        description: 'Navmesh wrap',
        requiredPlugin: 'vnavmesh',
        nodeCount: 2,
        stateFieldCount: 2,
        fileName: 'vnavmesh.pack.json',
        installed: true
      },
      { packId: '' },
      null,
      { packId: 'minimal', nodeCount: -5, stateFieldCount: 'oops' }
    ]
  });

  assert.equal(fromWrapper.length, 2);
  assert.equal(fromWrapper[0].packId, 'vnavmesh');
  assert.equal(fromWrapper[0].installed, true);
  assert.equal(fromWrapper[1].packId, 'minimal');
  assert.equal(fromWrapper[1].name, 'minimal');
  assert.equal(fromWrapper[1].fileName, 'minimal.pack.json');
  assert.equal(fromWrapper[1].nodeCount, 0);
  assert.equal(fromWrapper[1].stateFieldCount, 0);
  assert.equal(fromWrapper[1].installed, false);

  const fromArray = normalizeSamplePacksPayload([{ packId: 'lifestream' }]);
  assert.equal(fromArray.length, 1);
  assert.equal(fromArray[0].packId, 'lifestream');
});
