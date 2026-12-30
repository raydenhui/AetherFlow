import test from 'node:test';
import assert from 'node:assert/strict';
import {
  EXPRESSION_CATALOG_DEFAULTS,
  EXPRESSION_FUNCTIONS,
  EXPRESSION_GROUP_ORDER,
  GAME_STATE_GROUPS,
  NODE_GUIDE_META,
  buildNodeCatalogItem,
  buildNodeExampleSnippet,
  buildSampleNodeId,
  filterExpressionCatalog,
  filterExpressionFunctions,
  getCategoryAppearance,
  groupNodeCatalog,
  matchesGameStateQuery
} from '../../src/AetherFlow.Plugin/Resources/Web/node-catalog.js';

const SAMPLE_SCHEMAS = [
  {
    typeId: 'core.start',
    displayName: 'Start',
    category: 'Control Flow',
    description: 'Entry point for the workflow.',
    accentColor: '#22c55e',
    execInputs: [],
    execOutputs: [{ id: 'exec.out', label: 'Out' }],
    parameters: []
  },
  {
    typeId: 'game.interactNpc',
    displayName: 'Interact NPC',
    category: 'NPC & UI',
    description: 'Targets and interacts with the nearest matching NPC by DataId.',
    accentColor: '#ec4899',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [
      { id: 'exec.out', label: 'Out' },
      { id: 'exec.error', label: 'OnError' }
    ],
    parameters: [
      { key: 'dataId', label: 'NPC DataId', fieldType: 'npcPicker', defaultValue: 0, allowExpression: true, description: 'Stable NPC DataId.' },
      { key: 'settleMs', label: 'Settle (ms)', fieldType: 'int', defaultValue: 250, allowExpression: true }
    ]
  },
  {
    typeId: 'core.setVariable',
    displayName: 'Set Variable',
    category: 'State & Data',
    description: 'Evaluates an expression and stores the result.',
    accentColor: '#f59e0b',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [
      { id: 'exec.out', label: 'Out' },
      { id: 'exec.error', label: 'OnError' }
    ],
    parameters: [
      { key: 'name', label: 'Variable Name', fieldType: 'string', defaultValue: 'counter', allowExpression: false },
      { key: 'expression', label: 'Value Expression', fieldType: 'expression', defaultValue: 'vars.counter + 1', allowExpression: true }
    ]
  },
  {
    typeId: 'vnav.pathfindTo',
    displayName: 'Pathfind To Point',
    category: 'Movement & Travel',
    description: 'Walks or flies to target coordinates via vnavmesh IPC.',
    accentColor: '#06b6d4',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [
      { id: 'exec.out', label: 'Arrived' },
      { id: 'exec.error', label: 'OnError' }
    ],
    parameters: [
      { key: 'x', label: 'X', fieldType: 'float', defaultValue: 0, allowExpression: true },
      { key: 'fly', label: 'Fly', fieldType: 'bool', defaultValue: true, allowExpression: true }
    ]
  },
  {
    typeId: 'alpha.customOp',
    displayName: 'Alpha Custom Op',
    category: 'Alpha Pack',
    description: 'Third-party addon node with no curated metadata.',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [{ id: 'exec.out', label: 'Out' }],
    parameters: [
      {
        key: 'mode',
        label: 'Mode',
        fieldType: 'select',
        defaultValue: 'fast',
        allowExpression: false,
        options: [{ value: 'fast', label: 'Fast' }, { value: 'safe', label: 'Safe' }]
      }
    ]
  }
];

function createRng(seed) {
  let s = seed >>> 0;
  return () => {
    s = (Math.imul(1664525, s) + 1013904223) >>> 0;
    return s / 0x100000000;
  };
}

test('buildNodeCatalogItem enriches built-in nodes and supports arbitrary future pack nodes', () => {
  const npc = buildNodeCatalogItem(SAMPLE_SCHEMAS[1]);
  assert.equal(npc.typeId, 'game.interactNpc');
  assert.equal(npc.isBuiltIn, true);
  assert.equal(npc.canAddToCanvas, true);
  assert.equal(npc.packPrefix, 'game');
  assert.ok(npc.outputs.length >= 2);
  assert.ok(npc.errors.includes('NPC_INTERACT_FAILED'));
  assert.equal(npc.parameters[0].exprMode, 'template');

  const setVar = buildNodeCatalogItem(SAMPLE_SCHEMAS[2]);
  assert.equal(setVar.parameters[0].exprMode, 'fixed');
  assert.equal(setVar.parameters[1].exprMode, 'raw');

  const future = buildNodeCatalogItem(SAMPLE_SCHEMAS[4]);
  assert.equal(future.isBuiltIn, false);
  assert.equal(future.category, 'Alpha Pack');
  assert.equal(future.packPrefix, 'alpha');
  assert.equal(future.parameters[0].exprMode, 'fixed');
  assert.equal(future.parameters[0].typeLabel, 'Select (fast | safe)');
  assert.deepEqual(future.exampleConfig, { mode: 'fast' });

  const start = buildNodeCatalogItem(SAMPLE_SCHEMAS[0]);
  assert.equal(start.canAddToCanvas, false);

  assert.equal(buildNodeCatalogItem(null), null);
  assert.equal(buildNodeCatalogItem({}), null);
  assert.equal(buildNodeCatalogItem({ typeId: '   ' }), null);
});

test('groupNodeCatalog preserves built-in category order and sorts future categories alphabetically', () => {
  const res = groupNodeCatalog(SAMPLE_SCHEMAS);
  assert.equal(res.totalCount, 5);
  assert.equal(res.filteredCount, 5);
  assert.deepEqual(
    res.groups.map((g) => g.name),
    ['Control Flow', 'State & Data', 'NPC & UI', 'Alpha Pack', 'Movement & Travel']
  );
  assert.deepEqual(
    res.categories.map((c) => `${c.id}:${c.count}`),
    ['all:5', 'Control Flow:1', 'State & Data:1', 'NPC & UI:1', 'Alpha Pack:1', 'Movement & Travel:1']
  );
});

test('groupNodeCatalog supports includeStart=false, category filtering, search, and deduplication', () => {
  const withDupes = [...SAMPLE_SCHEMAS, SAMPLE_SCHEMAS[1], null, { typeId: '' }];
  const paletteRes = groupNodeCatalog(withDupes, { includeStart: false });
  assert.equal(paletteRes.totalCount, 4);
  assert.ok(!paletteRes.groups.some((g) => g.items.some((i) => i.typeId === 'core.start')));

  const byCat = groupNodeCatalog(withDupes, { category: 'NPC & UI' });
  assert.equal(byCat.filteredCount, 1);
  assert.equal(byCat.totalCount, 5);
  assert.equal(byCat.groups.length, 1);
  assert.equal(byCat.groups[0].name, 'NPC & UI');

  // Search matches error code inside supplemental metadata
  const byErr = groupNodeCatalog(withDupes, { search: 'NPC_INTERACT_FAILED' });
  assert.equal(byErr.filteredCount, 1);
  assert.equal(byErr.groups[0].items[0].typeId, 'game.interactNpc');

  // Search matches parameter key on future pack node
  const byParam = groupNodeCatalog(withDupes, { search: 'vnavmesh' });
  assert.equal(byParam.filteredCount, 1);
  assert.equal(byParam.groups[0].items[0].typeId, 'vnav.pathfindTo');

  // Empty / malformed inputs never throw
  const empty = groupNodeCatalog(null, { search: 'anything', category: 'Missing' });
  assert.equal(empty.totalCount, 0);
  assert.equal(empty.filteredCount, 0);
  assert.deepEqual(empty.groups, []);
  assert.deepEqual(empty.categories, [{ id: 'all', name: 'All', count: 0, accent: null }]);
});

test('getCategoryAppearance is deterministic for arbitrary future categories and handles blanks and invalid accents', () => {
  const a1 = getCategoryAppearance('Fishing Automation');
  const a2 = getCategoryAppearance('Fishing Automation');
  assert.deepEqual(a1, a2);
  assert.match(a1.accent, /^#[0-9a-f]{6}$/i);

  const blank = getCategoryAppearance('   ');
  assert.equal(blank.name, 'Other');

  const badAccent = getCategoryAppearance('Alpha Pack', 'not-a-hex; color:red');
  assert.match(badAccent.accent, /^#[0-9a-f]{6}$/i);

  const badItem = buildNodeCatalogItem({ typeId: 'alpha.bad', displayName: 'Bad', category: 'Alpha Pack', accentColor: 'javascript:alert(1)' });
  assert.match(badItem.accentColor, /^#[0-9a-f]{6}$/i);
});

test('filterExpressionFunctions returns all 20 functions and filters cleanly', () => {
  assert.equal(EXPRESSION_FUNCTIONS.length, 20);
  assert.equal(filterExpressionFunctions('').length, 20);
  assert.equal(filterExpressionFunctions(null).length, 20);

  const micro = filterExpressionFunctions('micro-dispatched');
  assert.equal(micro.length, 1);
  assert.equal(micro[0].name, 'itemCount');

  const none = filterExpressionFunctions('nonexistent_xyz_fn');
  assert.deepEqual(none, []);
});

test('buildSampleNodeId produces valid expression-safe identifiers for built-in, multi-dot, no-dot, and special-char IDs', () => {
  assert.equal(buildSampleNodeId('game.interactNpc'), 'n_interactnpc');
  assert.equal(buildSampleNodeId('pack.v2.walkTo'), 'n_v2_walkto');
  assert.equal(buildSampleNodeId('pack-1.weird-op!'), 'n_weirdop');
  assert.equal(buildSampleNodeId('customNode'), 'n_customnode');
  assert.equal(buildSampleNodeId('pack.---!'), 'n_node');
  assert.equal(buildSampleNodeId(''), 'n_node');
  assert.equal(buildSampleNodeId(null), 'n_node');
});

test('buildNodeExampleSnippet outputs valid JSON for built-in and custom nodes', () => {
  const npc = buildNodeCatalogItem(SAMPLE_SCHEMAS[1]);
  const parsedNpc = JSON.parse(buildNodeExampleSnippet(npc));
  assert.equal(parsedNpc.id, buildSampleNodeId(npc.typeId));
  assert.equal(parsedNpc.type, 'game.interactNpc');
  assert.equal(parsedNpc.config.expectedAddon, 'SelectString');

  const custom = buildNodeCatalogItem({
    typeId: 'pack-1.weird-op!',
    displayName: 'Weird Op',
    category: 'Experimental',
    parameters: [{ key: 'limit', fieldType: 'int', defaultValue: 42 }]
  });
  const parsedCustom = JSON.parse(buildNodeExampleSnippet(custom));
  assert.equal(parsedCustom.id, buildSampleNodeId(custom.typeId));
  assert.equal(parsedCustom.id, 'n_weirdop');
  assert.equal(parsedCustom.config.limit, 42);
  assert.equal(buildNodeExampleSnippet(null), '{}');
});

test('100 seeded multi-pack node catalogs satisfy grouping, count, uniqueness, and JSON invariants', () => {
  const rng = createRng(20261224);
  const poolCategories = [
    'Control Flow',
    'State & Data',
    'NPC & UI',
    'Movement & Travel',
    'Crafting & Gathering',
    'Retainers',
    'Marketboard',
    'Community JS',
    ''
  ];

  for (let trial = 0; trial < 100; trial++) {
    const count = 1 + Math.floor(rng() * 45);
    const schemas = [];
    for (let i = 0; i < count; i++) {
      const cat = poolCategories[Math.floor(rng() * poolCategories.length)];
      const pack = ['core', 'game', 'vnav', 'craft', 'ipc'][Math.floor(rng() * 5)];
      const idNum = Math.floor(rng() * 30);
      schemas.push({
        typeId: `${pack}.node_${idNum}`,
        displayName: `Node ${idNum}`,
        category: cat,
        description: `Generated node ${idNum} in ${cat || 'default'}.`,
        execInputs: [{ id: 'exec.in', label: 'In' }],
        execOutputs: [{ id: 'exec.out', label: 'Out' }],
        parameters: [
          { key: 'val', label: 'Val', fieldType: 'int', defaultValue: i, allowExpression: true }
        ]
      });
    }

    const filterCat = rng() < 0.35 ? poolCategories[Math.floor(rng() * 6)] : 'all';
    const search = rng() < 0.35 ? 'node_1' : '';
    const res = groupNodeCatalog(schemas, { category: filterCat, search });

    const seen = new Set();
    let sum = 0;
    for (const grp of res.groups) {
      assert.equal(grp.count, grp.items.length);
      sum += grp.items.length;
      for (const item of grp.items) {
        assert.ok(!seen.has(item.typeId), `Duplicate typeId ${item.typeId}`);
        seen.add(item.typeId);
        assert.ok(item.displayName.length > 0);
        assert.ok(item.shortDesc.length > 0);
        assert.ok(item.category.length > 0);
        assert.ok(item.accentColor.length > 0);
        assert.doesNotThrow(() => JSON.parse(buildNodeExampleSnippet(item)));
      }
    }

    assert.equal(sum, res.filteredCount);
    assert.ok(res.filteredCount <= res.totalCount);
    assert.equal(res.categories[0].id, 'all');
    assert.equal(res.categories[0].count, res.totalCount);
  }
});

test('NODE_GUIDE_META covers all 22 built-in node IDs with concise shortDesc', () => {
  const keys = Object.keys(NODE_GUIDE_META);
  assert.equal(keys.length, 22);
  assert.ok(NODE_GUIDE_META['core.code']);
  assert.ok(NODE_GUIDE_META['game.completeTurnIn']);
  for (const key of keys) {
    const meta = NODE_GUIDE_META[key];
    assert.ok(meta.shortDesc && meta.shortDesc.length <= 80, `shortDesc for ${key} should stay concise`);
    assert.ok(Array.isArray(meta.outputs));
    assert.ok(Array.isArray(meta.errors));
  }
});

test('buildNodeCatalogItem formats ParameterFieldType.Code as Code with fixed exprMode', () => {
  const item = buildNodeCatalogItem({
    typeId: 'core.code',
    displayName: 'Code (JavaScript)',
    category: 'State & Data',
    description: 'Runs sandboxed JS.',
    accentColor: '#f59e0b',
    execInputs: [{ id: 'exec.in', label: 'In' }],
    execOutputs: [{ id: 'exec.out', label: 'Out' }, { id: 'exec.error', label: 'OnError' }],
    parameters: [
      { key: 'script', label: 'JavaScript', fieldType: 'code', defaultValue: 'return { ok: true };', allowExpression: false }
    ]
  });

  assert.equal(item.parameters[0].fieldType, 'code');
  assert.equal(item.parameters[0].typeLabel, 'Code');
  assert.equal(item.parameters[0].exprMode, 'fixed');
});

test('groupNodeCatalog places Quests & Turn-In right after NPC & UI and preserves visibleWhen metadata', () => {
  const schemas = [
    ...SAMPLE_SCHEMAS,
    {
      typeId: 'game.completeTurnIn',
      displayName: 'Complete Turn-In',
      category: 'Quests & Turn-In',
      description: 'Clicks Complete on JournalResult.',
      accentColor: '#14b8a6',
      execInputs: [{ id: 'exec.in', label: 'In' }],
      execOutputs: [{ id: 'exec.out', label: 'Out' }, { id: 'exec.error', label: 'OnError' }],
      parameters: [
        { key: 'action', label: 'Action', fieldType: 'select', defaultValue: 'complete', options: [{ value: 'complete', label: 'Complete' }] }
      ]
    },
    {
      typeId: 'game.closeAddons',
      displayName: 'Close Windows',
      category: 'NPC & UI',
      description: 'Closes windows.',
      accentColor: '#ec4899',
      execInputs: [{ id: 'exec.in', label: 'In' }],
      execOutputs: [{ id: 'exec.out', label: 'Out' }],
      parameters: [
        { key: 'mode', label: 'Close Mode', fieldType: 'select', defaultValue: 'all', options: [{ value: 'all', label: 'All' }, { value: 'specific', label: 'Specific' }] },
        { key: 'addonNames', label: 'Window Names', fieldType: 'addonPicker', defaultValue: 'GuildLeve', visibleWhen: { paramKey: 'mode', values: ['specific'] } }
      ]
    }
  ];

  const grouped = groupNodeCatalog(schemas);
  assert.deepEqual(
    grouped.groups.map((g) => g.name),
    ['Control Flow', 'State & Data', 'NPC & UI', 'Quests & Turn-In', 'Alpha Pack', 'Movement & Travel']
  );

  const closeItem = buildNodeCatalogItem(schemas[schemas.length - 1]);
  assert.deepEqual(closeItem.parameters[1].visibleWhen, { paramKey: 'mode', values: ['specific'] });
});

test('filterExpressionCatalog groups symbols, supports legacy alias search, and surfaces dynamic extension symbols', () => {
  const all = filterExpressionCatalog(null);
  assert.equal(all.totalCount, EXPRESSION_CATALOG_DEFAULTS.length);
  assert.equal(all.filteredCount, EXPRESSION_CATALOG_DEFAULTS.length);
  assert.equal(all.groupPills[0].id, 'All');
  for (const grp of EXPRESSION_GROUP_ORDER) {
    assert.ok(all.groupPills.some((p) => p.id === grp), `Missing group pill ${grp}`);
  }

  const invOnly = filterExpressionCatalog(EXPRESSION_CATALOG_DEFAULTS, { group: 'Inventory' });
  assert.equal(invOnly.filteredCount, 4);
  assert.deepEqual(
    invOnly.items.map((s) => s.id),
    ['inventory.count', 'inventory.nq', 'inventory.hq', 'inventory.has']
  );

  // Searching by legacy alias finds canonical namespaced symbol
  const byAlias = filterExpressionCatalog(EXPRESSION_CATALOG_DEFAULTS, { query: 'leveAllowances()' });
  assert.equal(byAlias.filteredCount, 1);
  assert.equal(byAlias.items[0].id, 'leves.allowances');

  // Dynamic extension symbol merges cleanly and deduplicates
  const withExt = [
    ...EXPRESSION_CATALOG_DEFAULTS,
    { id: 'ext.vnavmesh.isReady', group: 'Extensions', kind: 'property', signature: 'ext.vnavmesh.isReady', returnType: 'bool', threadingMode: 'IPC', description: 'Navmesh ready.', example: 'ext.vnavmesh.isReady' },
    { id: 'EXT.VNAVMESH.ISREADY', group: 'Extensions', kind: 'property', signature: 'duplicate' }
  ];
  const extFiltered = filterExpressionCatalog(withExt, { group: 'Extensions' });
  assert.equal(extFiltered.filteredCount, 1);
  assert.equal(extFiltered.items[0].id, 'ext.vnavmesh.isReady');
});

test('GAME_STATE_GROUPS defines all 8 namespace sections and matchesGameStateQuery filters accurately', () => {
  assert.deepEqual(
    GAME_STATE_GROUPS.map((g) => g.id),
    ['character', 'world', 'target', 'inventory', 'leves', 'ui', 'crafting', 'extensions']
  );
  assert.equal(matchesGameStateQuery('', 'Character', 'Gil'), true);
  assert.equal(matchesGameStateQuery('gil()', 'Character', 'Gil', 'character.gil', 'gil()'), true);
  assert.equal(matchesGameStateQuery('character.pos.x', 'Character', 'Position X', 'character.pos.x'), true);
  assert.equal(matchesGameStateQuery('missing_xyz', 'Character', 'Gil', 'character.gil'), false);
});

test('groupNodeCatalog with inlineInsertOnly excludes core.start, zero-input, and terminal zero-normal-output schemas', () => {
  const schemas = [
    { typeId: 'core.start', displayName: 'Start', category: 'Control Flow', execInputs: [], execOutputs: [{ id: 'exec.out', label: 'Out' }] },
    { typeId: 'core.return', displayName: 'Return', category: 'Control Flow', execInputs: [{ id: 'exec.in', label: 'In' }], execOutputs: [{ id: 'exec.error', label: 'OnError' }] },
    { typeId: 'custom.sink', displayName: 'Sink', category: 'Control Flow', execInputs: [{ id: 'exec.in', label: 'In' }], execOutputs: [] },
    { typeId: 'custom.trigger', displayName: 'Trigger', category: 'Control Flow', execInputs: [], execOutputs: [{ id: 'exec.out', label: 'Out' }] },
    { typeId: 'core.if', displayName: 'If Branch', category: 'Control Flow', execInputs: [{ id: 'exec.in', label: 'In' }], execOutputs: [{ id: 'exec.true', label: 'True' }, { id: 'exec.false', label: 'False' }, { id: 'exec.error', label: 'OnError' }] },
    { typeId: 'ext.vnav.move', displayName: 'Move To', category: 'Movement', execInputs: [{ id: 'exec.in', label: 'In' }], execOutputs: [{ id: 'exec.out', label: 'Out' }] }
  ];

  const grouped = groupNodeCatalog(schemas, { includeStart: false, inlineInsertOnly: true });
  const ids = grouped.groups.flatMap((g) => g.items.map((i) => i.typeId));
  assert.deepEqual(ids, ['core.if', 'ext.vnav.move']);

  const customFiltered = groupNodeCatalog(schemas, {
    includeStart: false,
    filter: (item) => item.category === 'Movement'
  });
  assert.deepEqual(customFiltered.groups.flatMap((g) => g.items.map((i) => i.typeId)), ['ext.vnav.move']);
});

