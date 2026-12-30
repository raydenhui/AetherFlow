/**
 * Pure, zero-dependency ES module for grouping, filtering, and enriching the
 * AetherFlow node catalog and built-in expression reference.
 *
 * Designed to scale dynamically as Tier 1 packs, Tier 3 IPC addons, and future
 * Tier 2 nodes register categories and nodes over `registry.getNodeSchemas` / `registry.changed`.
 * Zero DOM or browser global references so it runs in both browsers and `node --test`.
 */

const BUILTIN_CATEGORY_ORDER = ['Control Flow', 'State & Data', 'NPC & UI', 'Quests & Turn-In'];

const KNOWN_CATEGORY_META = {
  'Control Flow': {
    accent: '#8b5cf6',
    tagline: 'Branching, loops, timing, and sub-workflows',
    icon: 'flow'
  },
  'State & Data': {
    accent: '#f59e0b',
    tagline: 'Variables and structured console logging',
    icon: 'data'
  },
  'NPC & UI': {
    accent: '#ec4899',
    tagline: 'NPC interaction, dialog, selection menus, and window closing',
    icon: 'game'
  },
  'Quests & Turn-In': {
    accent: '#14b8a6',
    tagline: 'Accept leves, hand over items, and complete quest or turn-in rewards',
    icon: 'quest'
  }
};

const FALLBACK_CATEGORY_PALETTE = [
  '#06b6d4',
  '#10b981',
  '#6366f1',
  '#f97316',
  '#14b8a6',
  '#a855f7',
  '#3b82f6',
  '#ef4444'
];

/**
 * Concise supplemental documentation metadata for the 22 built-in nodes.
 * Displayed progressively inside the Node Detail drawer rather than cluttering cards.
 */
export const NODE_GUIDE_META = {
  'core.start': {
    shortDesc: 'Single entry point that begins a workflow run.',
    tip: 'Every runnable graph needs exactly one Start node.',
    portNotes: {
      'exec.out': 'Fires immediately when the workflow begins.'
    },
    outputs: [
      { key: 'startedAtUtc', type: 'string', desc: 'ISO-8601 UTC run start time.' }
    ],
    errors: [],
    exampleConfig: {}
  },
  'core.if': {
    shortDesc: 'Routes to True or False using an off-thread expression.',
    tip: 'Put lock-free checks before itemCount() so && short-circuits cleanly.',
    portNotes: {
      'exec.in': 'Enters the conditional check.',
      'exec.true': 'Taken when condition evaluates to true.',
      'exec.false': 'Taken when condition evaluates to false.',
      'exec.error': 'Taken if expression evaluation faults.'
    },
    outputs: [
      { key: 'result', type: 'bool', desc: 'Evaluated boolean outcome.' }
    ],
    errors: ['EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { condition: 'leveAllowances() > 0 && itemCount(vars.itemId, true) >= 3' }
  },
  'core.switch': {
    shortDesc: 'Routes to up to 4 branches by matching a value or boolean rules.',
    tip: 'Use value mode for zone/state dispatch or rules mode for ordered priority guards.',
    portNotes: {
      'exec.in': 'Enters the multi-branch check.',
      'exec.case1': 'Taken when Case 1 matches.',
      'exec.case2': 'Taken when Case 2 matches.',
      'exec.case3': 'Taken when Case 3 matches (caseCount >= 3).',
      'exec.case4': 'Taken when Case 4 matches (caseCount == 4).',
      'exec.default': 'Taken when no active case matches.',
      'exec.error': 'Taken if expression evaluation faults.'
    },
    outputs: [
      { key: 'matchedCase', type: 'int', desc: '1–4 for matched case, or 0 for Default.' },
      { key: 'matchedValue', type: 'any', desc: 'Evaluated valueExpression or rule boolean.' }
    ],
    errors: ['INVALID_SWITCH_MODE', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { mode: 'value', valueExpression: 'world.territoryId', caseCount: '2', case1: '962', case2: '129' }
  },
  'core.while': {
    shortDesc: 'Repeats while true, guarded by a maxIterations cap.',
    tip: 'Bind maxIterations to {{ vars.maxLoops }} to adjust limits from the in-game HUD.',
    portNotes: {
      'exec.in': 'Connect initial entry and the end of the loop body here.',
      'exec.body': 'Runs one iteration while true and under cap.',
      'exec.done': 'Exits when false or maxIterations is reached.',
      'exec.error': 'Taken if condition evaluation faults.'
    },
    outputs: [
      { key: 'iteration', type: 'int', desc: 'Current 1-based iteration (on Body).' },
      { key: 'passed', type: 'bool', desc: 'True when entering Body.' },
      { key: 'iterations', type: 'int', desc: 'Total completed iterations (on Done).' },
      { key: 'stoppedByCap', type: 'bool', desc: 'True if stopped by maxIterations (on Done).' }
    ],
    errors: ['EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { condition: 'leveAllowances() >= 1', maxIterations: 50 }
  },
  'core.for': {
    shortDesc: 'Iterates a numeric range and updates an index variable.',
    tip: 'Step must be greater than 0. Loop exits when index >= to.',
    portNotes: {
      'exec.in': 'Connect initial entry and the loop return wire here.',
      'exec.body': 'Runs while current index < to.',
      'exec.done': 'Runs once the range finishes.',
      'exec.error': 'Runs on invalid step (<= 0).'
    },
    outputs: [
      { key: 'index', type: 'int', desc: 'Current numeric index (on Body).' },
      { key: 'iteration', type: 'int', desc: '1-based count (on Body).' },
      { key: 'iterations', type: 'int', desc: 'Total completed iterations (on Done).' }
    ],
    errors: ['INVALID_STEP', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { from: 0, to: 5, step: 1, indexVar: 'i' }
  },
  'core.forEach': {
    shortDesc: 'Iterates a snapshotted JSON array item-by-item or in batches.',
    tip: 'Use $item / $index (or vars.item / vars.index) inside the loop body.',
    portNotes: {
      'exec.in': 'Connect initial entry and the loop body return wire here.',
      'exec.body': 'Runs once per item or batch slice.',
      'exec.done': 'Exits cleanly when array is empty, null, or exhausted.',
      'exec.error': 'Runs on non-array input or maxIterations exceeded.'
    },
    outputs: [
      { key: 'item', type: 'any', desc: 'Current element (batchSize=1) or JSON array slice.' },
      { key: 'index', type: 'int', desc: '0-based iteration index.' },
      { key: 'totalItems', type: 'int', desc: 'Total snapshotted array length.' },
      { key: 'iterations', type: 'int', desc: 'Total completed iterations (on Done).' }
    ],
    errors: ['INVALID_ARRAY', 'MAX_ITERATIONS_EXCEEDED', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { itemsExpression: 'vars.items', batchSize: 1, itemVar: 'item', indexVar: 'index', maxIterations: 200 }
  },
  'core.delay': {
    shortDesc: 'Pauses off-thread for a fixed duration (0–600,000 ms).',
    tip: 'Raise node timeoutMs above durationMs for waits longer than 10s.',
    portNotes: {
      'exec.in': 'Starts the off-thread timer.',
      'exec.out': 'Fires after durationMs elapses.'
    },
    outputs: [
      { key: 'waitedMs', type: 'int', desc: 'Actual clamped duration waited.' }
    ],
    errors: ['EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { durationMs: 300 }
  },
  'core.waitUntil': {
    shortDesc: 'Polls a condition off-thread until it turns true.',
    tip: 'Pair with Resilience timeoutMs so a missed state never hangs.',
    portNotes: {
      'exec.in': 'Starts polling against the lock-free snapshot.',
      'exec.out': 'Fires as soon as condition returns true.',
      'exec.error': 'Fires on TIMEOUT or expression error.'
    },
    outputs: [
      { key: 'polls', type: 'int', desc: 'Number of poll checks performed.' }
    ],
    errors: ['TIMEOUT', 'EXPRESSION_ERROR'],
    exampleConfig: { condition: '!isOccupied() && !isBetweenAreas()', pollIntervalMs: 100 }
  },
  'core.subWorkflow': {
    shortDesc: 'Calls another workflow with isolated scope and bindings.',
    tip: 'Use comma-separated key=value pairs or JSON objects for bindings.',
    portNotes: {
      'exec.in': 'Invokes the target child workflow.',
      'exec.out': 'Fires after child finishes and outputs copy back.',
      'exec.error': 'Fires on missing ID, bad bindings, or child fault.'
    },
    outputs: [
      { key: 'workflowId', type: 'string', desc: 'Invoked child workflow ID.' }
    ],
    errors: [
      'INVALID_SUBWORKFLOW',
      'INVALID_INPUT_BINDINGS',
      'INVALID_OUTPUT_BINDINGS',
      'SUBWORKFLOW_NOT_FOUND',
      'SUBWORKFLOW_INVALID',
      'CALL_DEPTH_EXCEEDED',
      'SUBWORKFLOW_RESOLVER_MISSING',
      'TIMEOUT'
    ],
    exampleConfig: {
      workflowId: 'accept-single-leve',
      inputBindings: 'npcDataId=vars.npcDataId',
      outputBindings: 'doneCount=completed'
    }
  },
  'core.return': {
    shortDesc: 'Ends the current workflow or sub-workflow early with outputs.',
    tip: 'Returned fields merge with output/inout variables onto nodes.<callNodeId>.*.',
    portNotes: {
      'exec.in': 'Terminates the current frame cleanly.',
      'exec.error': 'Taken if returnFields JSON or expression evaluation faults.'
    },
    outputs: [
      { key: '<field>', copyKey: 'result', type: 'any', desc: 'Evaluated fields from returnFields.' }
    ],
    errors: ['INVALID_RETURN_CONFIG', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { returnFields: '{"done":"true","count":"vars.completed"}' }
  },
  'core.setVariable': {
    shortDesc: 'Evaluates an expression and writes to vars.<name>.',
    tip: 'Declare defaults in the Variables tab so counters never start null.',
    portNotes: {
      'exec.in': 'Evaluates and assigns the variable.',
      'exec.out': 'Fires after vars.<name> is updated.',
      'exec.error': 'Fires if variable name is empty or expression faults.'
    },
    outputs: [
      { key: '<name>', copyKey: 'counter', type: 'any', desc: 'Newly assigned variable value.' }
    ],
    errors: ['INVALID_VAR', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { name: 'counter', expression: 'vars.counter + 1' }
  },
  'core.transform': {
    shortDesc: 'Reshapes, parses, filters, or maps structured JSON payloads.',
    tip: 'Use $json / $prev to chain transforms without creating intermediate variables.',
    portNotes: {
      'exec.in': 'Runs the off-thread JSON transform.',
      'exec.out': 'Continues with set fields and full json output.',
      'exec.error': 'Fires on malformed JSON, non-array input, or expression error.'
    },
    outputs: [
      { key: 'json', type: 'json', desc: 'Full resulting JSON object or array.' },
      { key: 'count', type: 'int', desc: 'Result length in filterArray / mapArray modes.' }
    ],
    errors: ['INVALID_TRANSFORM_MODE', 'INVALID_TRANSFORM_CONFIG', 'INVALID_ARRAY', 'EXPRESSION_ERROR', 'TIMEOUT'],
    exampleConfig: { mode: 'setFields', sourceExpression: '$json', fields: '{"ready": "character.gil >= 1000"}', keepOnlySet: false }
  },
  'core.code': {
    shortDesc: 'Runs sandboxed JavaScript off-thread with read-only context.',
    tip: 'Zero direct game actuation: inspect $state/$vars/$json and return plain data.',
    portNotes: {
      'exec.in': 'Executes the sandboxed JavaScript snippet off-thread.',
      'exec.out': 'Continues with returned value (objects merge top-level keys + json).',
      'exec.error': 'Fires on syntax error, thrown error, memory/statement cap, or timeout.'
    },
    outputs: [
      { key: 'result', type: 'any', desc: 'Returned scalar, null, array, or object.' },
      { key: 'json', type: 'json', desc: 'Full returned object or array when applicable.' },
      { key: '<field>', copyKey: 'ready', type: 'any', desc: 'Top-level keys merged when returning an object.' }
    ],
    errors: ['EMPTY_SCRIPT', 'SCRIPT_TOO_LARGE', 'INVALID_SCRIPT', 'SCRIPT_ERROR', 'TIMEOUT'],
    exampleConfig: { script: 'return { ready: $state.character.gil >= 1000 };', targetVar: '' }
  },
  'core.log': {
    shortDesc: 'Writes a formatted message to Console and Runner HUD.',
    tip: 'Use {{ vars.lastErrorCode }} inside OnError recovery logs.',
    portNotes: {
      'exec.in': 'Writes the formatted log entry.',
      'exec.out': 'Always continues after logging.'
    },
    outputs: [
      { key: 'message', type: 'string', desc: 'Final rendered log message.' }
    ],
    errors: ['EXPRESSION_ERROR'],
    exampleConfig: { level: 'INFO', message: 'Leves left: {{ leveAllowances() }}' }
  },
  'game.interactNpc': {
    shortDesc: 'Targets and interacts with the nearest NPC by DataId.',
    tip: 'Set expectedAddon (e.g. SelectString) and wire OnError to Close Addons.',
    portNotes: {
      'exec.in': 'Targets and interacts with the nearest matching NPC.',
      'exec.out': 'Fires after expectedAddon is ready and settleMs elapses.',
      'exec.error': 'Fires if NPC is out of range or addon times out.'
    },
    outputs: [
      { key: 'dataId', type: 'int', desc: 'NPC BaseId interacted with.' },
      { key: 'expectedAddon', type: 'string', desc: 'Addon waited for (if set).' }
    ],
    errors: ['INVALID_NPC', 'NPC_INTERACT_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: {
      dataId: '{{ vars.npcDataId }}',
      maxDistance: 6.0,
      expectedAddon: 'SelectString',
      settleMs: 450
    }
  },
  'game.talkAdvance': {
    shortDesc: 'Advances Talk dialog pages until closed (TextAdvance safe).',
    tip: 'Keep skipIfClosed enabled when using TextAdvance; pair with Wait for Completion (notOccupied) for back-to-back dialogs.',
    portNotes: {
      'exec.in': 'Clicks through open Talk pages.',
      'exec.out': 'Fires once Talk is closed.',
      'exec.error': 'Fires if skipIfClosed is false and Talk was closed.'
    },
    outputs: [
      { key: 'advances', type: 'int', desc: 'Number of Talk clicks performed.' }
    ],
    errors: ['TALK_NOT_OPEN', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { skipIfClosed: true, settleMs: 400 }
  },
  'game.selectMenu': {
    shortDesc: 'Auto-detects SelectString / SelectIconString and clicks a locale-safe match.',
    tip: 'Leave Menu Addon on Auto; use Capture Menu to auto-fill localePatterns[currentLang], or set luminaSheetRef (e.g. Addon:1234) for client-language-safe matching.',
    portNotes: {
      'exec.in': 'Waits for the menu addon and clicks the match.',
      'exec.out': 'Fires after clicking and settling.',
      'exec.error': 'Fires if no option matches or menu times out.'
    },
    outputs: [
      { key: 'addonName', type: 'string', desc: 'Menu addon that was clicked (SelectString or SelectIconString).' },
      { key: 'matchedText', type: 'string', desc: 'Clicked option label text.' },
      { key: 'matchedIndex', type: 'int', desc: '0-based clicked index.' }
    ],
    errors: ['MENU_SELECT_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: {
      addonName: 'auto',
      textPattern: 'Tradecraft Leves',
      localePatterns: 'en=Tradecraft Leves\nzh-TW=製作理符\nja=製作稼業',
      luminaSheetRef: '',
      fallbackIndex: -1,
      settleMs: 450
    }
  },
  'game.selectYesNo': {
    shortDesc: 'Clicks Yes or No on SelectYesno (YesAlready safe).',
    tip: 'Set promptContains to guard against confirming the wrong popup, or waitForOpenMs to avoid open races.',
    portNotes: {
      'exec.in': 'Confirms or cancels SelectYesno.',
      'exec.out': 'Fires after clicking and settling.',
      'exec.error': 'Fires if prompt guard fails or dialog was missing.'
    },
    outputs: [
      { key: 'accepted', type: 'bool', desc: 'True if Yes was clicked, false for No.' }
    ],
    errors: ['YESNO_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { accept: true, promptContains: '', skipIfClosed: true, waitForOpenMs: 0, settleMs: 450 }
  },
  'game.closeAddons': {
    shortDesc: 'Closes all open NPC/UI windows (including nested parent menus).',
    tip: 'Default mode="all" closes GuildLeve and catches the parent SelectString too.',
    portNotes: {
      'exec.in': 'Closes open windows and waits for nested menus to stay closed.',
      'exec.out': 'Always continues with closedCount and passes.',
      'exec.error': 'Fires if expression evaluation or completion condition times out.'
    },
    outputs: [
      { key: 'closedCount', type: 'int', desc: 'Total open windows closed across all passes.' },
      { key: 'passes', type: 'int', desc: 'Number of close passes performed.' },
      { key: 'mode', type: 'string', desc: 'Executed close mode (all or specific).' }
    ],
    errors: ['EXPRESSION_ERROR', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { mode: 'all', closeNested: true, settleMs: 550 }
  },
  'game.leveAction': {
    shortDesc: 'Waits for GuildLeve and accepts a levequest by ID or title.',
    tip: 'Follow Accept Leve with Close Windows (mode="all") or Wait for Completion (acceptedLevesChanged).',
    portNotes: {
      'exec.in': 'Waits for GuildLeve and accepts the matching leve.',
      'exec.out': 'Fires after accepting and settling.',
      'exec.error': 'Fires if GuildLeve times out or accept fails.'
    },
    outputs: [
      { key: 'mode', type: 'string', desc: 'Executed mode (accept).' },
      { key: 'leveId', type: 'int', desc: 'Leve ID passed to the action.' }
    ],
    errors: ['LEVE_ACTION_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { leveId: 1647, titleContains: '', settleMs: 550 }
  },
  'game.handOverItem': {
    shortDesc: 'Submits HQ/NQ items into the Request turn-in addon.',
    tip: 'Verify inventory.count(vars.itemId, true) in a preceding While/If check.',
    portNotes: {
      'exec.in': 'Waits for Request and submits matching items.',
      'exec.out': 'Fires after Hand Over succeeds and settles.',
      'exec.error': 'Fires if item handover fails or times out.'
    },
    outputs: [
      { key: 'itemId', type: 'int', desc: 'Item ID handed over.' },
      { key: 'quantity', type: 'int', desc: 'Quantity handed over.' }
    ],
    errors: ['HANDOVER_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { itemId: '{{ vars.itemId }}', hqOnly: true, quantity: 3, settleMs: 600 }
  },
  'game.completeTurnIn': {
    shortDesc: 'Waits for JournalResult or JournalAccept and clicks Complete/Accept.',
    tip: 'Pair with Wait for Completion (levesDecreased) so the next loop iteration sees updated allowances.',
    portNotes: {
      'exec.in': 'Waits for JournalResult / JournalAccept and clicks the action.',
      'exec.out': 'Fires after clicking and settling.',
      'exec.error': 'Fires if the window times out or the click fails.'
    },
    outputs: [
      { key: 'action', type: 'string', desc: 'Executed button action (complete, accept, or decline).' },
      { key: 'addon', type: 'string', desc: 'Addon interacted with (JournalResult or JournalAccept).' }
    ],
    errors: ['JOURNAL_ACTION_FAILED', 'COMPLETION_TIMEOUT', 'TIMEOUT'],
    exampleConfig: { action: 'complete', settleMs: 600 }
  }
};

/**
 * All 20 built-in expression functions synced with ExpressionEvaluator.BuiltInFunctionNames.
 */
export const EXPRESSION_FUNCTIONS = [
  { name: 'itemCount', sig: 'itemCount(itemId[, hqOnly])', ret: 'int', mode: 'Micro-Dispatched', desc: 'Inventory count for an item ID.', ex: 'itemCount(36116, true) >= 3' },
  { name: 'leveAllowances', sig: 'leveAllowances()', ret: 'int', mode: 'Snapshot', desc: 'Remaining levequest allowances.', ex: 'leveAllowances() >= 1' },
  { name: 'acceptedLeves', sig: 'acceptedLeves()', ret: 'int', mode: 'Snapshot', desc: 'Currently accepted levequests.', ex: 'acceptedLeves() < 16' },
  { name: 'gil', sig: 'gil()', ret: 'int', mode: 'Snapshot', desc: 'Player Gil balance.', ex: 'gil() >= 10000' },
  { name: 'territoryId', sig: 'territoryId()', ret: 'int', mode: 'Snapshot', desc: 'Current zone TerritoryType ID.', ex: 'territoryId() == 962' },
  { name: 'isLoggedIn', sig: 'isLoggedIn()', ret: 'bool', mode: 'Snapshot', desc: 'True when logged into a character.', ex: 'isLoggedIn()' },
  { name: 'isBetweenAreas', sig: 'isBetweenAreas()', ret: 'bool', mode: 'Snapshot', desc: 'True during loading screens.', ex: '!isBetweenAreas()' },
  { name: 'isDead', sig: 'isDead()', ret: 'bool', mode: 'Snapshot', desc: 'True while KO’d.', ex: '!isDead()' },
  { name: 'isInCombat', sig: 'isInCombat()', ret: 'bool', mode: 'Snapshot', desc: 'True while in combat.', ex: '!isInCombat()' },
  { name: 'isMounted', sig: 'isMounted()', ret: 'bool', mode: 'Snapshot', desc: 'True while mounted.', ex: '!isMounted()' },
  { name: 'isOccupied', sig: 'isOccupied()', ret: 'bool', mode: 'Snapshot', desc: 'True during NPC events or cutscenes.', ex: '!isOccupied()' },
  { name: 'targetDataId', sig: 'targetDataId()', ret: 'int', mode: 'Snapshot', desc: 'Current target BaseId (0 if none).', ex: 'targetDataId() == vars.npcDataId' },
  { name: 'targetName', sig: 'targetName()', ret: 'string', mode: 'Snapshot', desc: 'Current target display name.', ex: 'contains(targetName(), "Grigge")' },
  { name: 'addonVisible', sig: 'addonVisible(name)', ret: 'bool', mode: 'Snapshot', desc: 'True if UI addon is open.', ex: 'addonVisible("SelectString")' },
  { name: 'hasCondition', sig: 'hasCondition(flagName)', ret: 'bool', mode: 'Snapshot', desc: 'True if ConditionFlag is active.', ex: 'hasCondition("OccupiedInQuestEvent")' },
  { name: 'distanceTo', sig: 'distanceTo(x, y, z)', ret: 'double', mode: 'Snapshot', desc: '3D distance in yalms to (x, y, z).', ex: 'distanceTo(62.4, -14.0, -108.2) < 5.0' },
  { name: 'len', sig: 'len(value)', ret: 'int', mode: 'Pure', desc: 'Length of string, array, or object.', ex: 'len(vars.lastErrorCode) > 0' },
  { name: 'contains', sig: 'contains(haystack, needle)', ret: 'bool', mode: 'Pure', desc: 'Case-insensitive substring check.', ex: 'contains(nodes.n_menu.matchedText, "Leve")' },
  { name: 'min', sig: 'min(a, b)', ret: 'number', mode: 'Pure', desc: 'Smaller of two numbers.', ex: 'min(leveAllowances(), vars.maxLoops)' },
  { name: 'max', sig: 'max(a, b)', ret: 'number', mode: 'Pure', desc: 'Larger of two numbers.', ex: 'max(vars.retryDelay, 250)' }
];

function hashCategoryName(name) {
  let hash = 0;
  const text = String(name || '');
  for (let i = 0; i < text.length; i++) {
    hash = ((hash << 5) - hash + text.charCodeAt(i)) | 0;
  }
  return Math.abs(hash);
}

function sanitizeHexColor(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  return /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/i.test(trimmed) ? trimmed : null;
}

/**
 * Return consistent accent color, tagline, and icon key for any category name
 * (including custom categories registered by Tier 1 Node Packs or Tier 3 IPC addons).
 */
export function getCategoryAppearance(categoryName, fallbackAccent = null) {
  const clean = typeof categoryName === 'string' && categoryName.trim() !== ''
    ? categoryName.trim()
    : 'Other';
  if (Object.prototype.hasOwnProperty.call(KNOWN_CATEGORY_META, clean)) {
    return {
      name: clean,
      ...KNOWN_CATEGORY_META[clean]
    };
  }
  const paletteAccent = FALLBACK_CATEGORY_PALETTE[hashCategoryName(clean) % FALLBACK_CATEGORY_PALETTE.length];
  return {
    name: clean,
    accent: sanitizeHexColor(fallbackAccent) || paletteAccent,
    tagline: 'Extension pack nodes',
    icon: 'pack'
  };
}

function getExprMode(param) {
  if (!param) return 'fixed';
  const ft = String(param.fieldType || '').toLowerCase();
  if (ft === 'expression') return 'raw';
  if (param.allowExpression === false) return 'fixed';
  if (ft === 'select') return 'fixed';
  return 'template';
}

function formatFieldTypeLabel(fieldType, options) {
  const ft = String(fieldType || 'string').toLowerCase();
  if (ft === 'select' && Array.isArray(options) && options.length > 0) {
    return `Select (${options.map((o) => o.value).join(' | ')})`;
  }
  const labels = {
    string: 'String',
    int: 'Int',
    float: 'Float',
    bool: 'Bool',
    expression: 'Expression',
    npcpicker: 'NpcPicker',
    itempicker: 'ItemPicker',
    addonpicker: 'AddonPicker',
    workflowpicker: 'WorkflowPicker',
    code: 'Code',
    select: 'Select'
  };
  return labels[ft] || String(fieldType || 'String');
}

function truncateClean(text, maxLen = 92) {
  const clean = String(text || '').replace(/\s+/g, ' ').trim();
  if (clean.length <= maxLen) return clean;
  return `${clean.slice(0, maxLen - 1).trimEnd()}…`;
}

/**
 * Merge a live `NodeDefinition` schema with optional curated guide metadata.
 * Works seamlessly for both the 22 built-in nodes and Tier 1 pack / Tier 3 addon nodes.
 */
export function buildNodeCatalogItem(schema) {
  if (!schema || typeof schema !== 'object' || typeof schema.typeId !== 'string' || schema.typeId.trim() === '') {
    return null;
  }

  const typeId = schema.typeId.trim();
  const meta = Object.prototype.hasOwnProperty.call(NODE_GUIDE_META, typeId)
    ? NODE_GUIDE_META[typeId]
    : null;

  const category = typeof schema.category === 'string' && schema.category.trim() !== ''
    ? schema.category.trim()
    : 'Other';
  const safeAccent = sanitizeHexColor(schema.accentColor);
  const catStyle = getCategoryAppearance(category, safeAccent);
  const dotIdx = typeId.indexOf('.');
  const packPrefix = dotIdx > 0 ? typeId.slice(0, dotIdx) : 'custom';

  const execInputs = Array.isArray(schema.execInputs)
    ? schema.execInputs
        .filter((p) => p && typeof p.id === 'string')
        .map((p) => ({
          id: p.id,
          label: p.label || p.id,
          desc: (meta && meta.portNotes && meta.portNotes[p.id]) || 'Execution input.'
        }))
    : [];

  const execOutputs = Array.isArray(schema.execOutputs)
    ? schema.execOutputs
        .filter((p) => p && typeof p.id === 'string')
        .map((p) => ({
          id: p.id,
          label: p.label || p.id,
          desc: (meta && meta.portNotes && meta.portNotes[p.id]) || 'Execution output.'
        }))
    : [];

  const parameters = Array.isArray(schema.parameters)
    ? schema.parameters
        .filter((p) => p && typeof p.key === 'string')
        .map((p) => ({
          key: p.key,
          label: p.label || p.key,
          fieldType: String(p.fieldType || 'string'),
          typeLabel: formatFieldTypeLabel(p.fieldType, p.options),
          defaultValue: p.defaultValue !== undefined ? p.defaultValue : '',
          exprMode: getExprMode(p),
          desc: p.description || '',
          options: Array.isArray(p.options) ? p.options : null,
          visibleWhen: p.visibleWhen && typeof p.visibleWhen === 'object' ? p.visibleWhen : null
        }))
    : [];

  const fullDesc = String(schema.description || '').trim();
  const shortDesc = (meta && meta.shortDesc) || truncateClean(fullDesc || `${schema.displayName || typeId} node.`, 88);

  const defaultConfig = {};
  for (const p of parameters) {
    defaultConfig[p.key] = p.defaultValue;
  }

  return {
    typeId,
    displayName: String(schema.displayName || typeId),
    category,
    packPrefix,
    isBuiltIn: Boolean(meta),
    accentColor: safeAccent || catStyle.accent,
    shortDesc,
    description: fullDesc || shortDesc,
    tip: (meta && meta.tip) || '',
    execInputs,
    execOutputs,
    parameters,
    outputs: (meta && Array.isArray(meta.outputs)) ? meta.outputs : [],
    errors: (meta && Array.isArray(meta.errors)) ? meta.errors : [],
    exampleConfig: (meta && meta.exampleConfig) ? meta.exampleConfig : defaultConfig,
    canAddToCanvas: typeId !== 'core.start'
  };
}

/**
 * Filter and group live node schemas into ordered category groups ready for
 * both the Nodes Guide page and the Canvas Editor palette.
 */
export function groupNodeCatalog(schemas, options = {}) {
  const includeStart = options.includeStart !== false;
  const inlineInsertOnly = Boolean(options.inlineInsertOnly);
  const filterFn = typeof options.filter === 'function' ? options.filter : null;
  const search = String(options.search || '').trim().toLowerCase();
  const selectedCategory = typeof options.category === 'string' && options.category.trim() !== ''
    ? options.category.trim()
    : 'all';

  const deduped = [];
  const seen = new Set();
  for (const raw of Array.isArray(schemas) ? schemas : []) {
    const item = buildNodeCatalogItem(raw);
    if (!item || seen.has(item.typeId)) continue;
    if (!includeStart && item.typeId === 'core.start') continue;
    if (inlineInsertOnly) {
      if (item.typeId === 'core.start') continue;
      if (!Array.isArray(item.execInputs) || item.execInputs.length === 0) continue;
      const normalOutputs = Array.isArray(item.execOutputs)
        ? item.execOutputs.filter((p) => p && typeof p.id === 'string' && p.id !== 'exec.error')
        : [];
      if (normalOutputs.length === 0) continue;
    }
    if (filterFn && !filterFn(item)) continue;
    seen.add(item.typeId);
    deduped.push(item);
  }

  const categoryTotals = new Map();
  const categoryAccentHint = new Map();
  for (const item of deduped) {
    categoryTotals.set(item.category, (categoryTotals.get(item.category) || 0) + 1);
    if (!categoryAccentHint.has(item.category) && item.accentColor) {
      categoryAccentHint.set(item.category, item.accentColor);
    }
  }

  const orderedCategoryNames = Array.from(categoryTotals.keys()).sort((a, b) => {
    const ia = BUILTIN_CATEGORY_ORDER.indexOf(a);
    const ib = BUILTIN_CATEGORY_ORDER.indexOf(b);
    if (ia !== -1 && ib !== -1) return ia - ib;
    if (ia !== -1) return -1;
    if (ib !== -1) return 1;
    return a.localeCompare(b);
  });

  const categories = [
    { id: 'all', name: 'All', count: deduped.length, accent: null },
    ...orderedCategoryNames.map((name) => {
      const style = getCategoryAppearance(name, categoryAccentHint.get(name));
      return {
        id: name,
        name,
        count: categoryTotals.get(name) || 0,
        accent: style.accent,
        tagline: style.tagline
      };
    })
  ];

  const filtered = deduped.filter((item) => {
    if (selectedCategory !== 'all' && item.category !== selectedCategory) return false;
    if (!search) return true;
    const haystack = [
      item.typeId,
      item.displayName,
      item.category,
      item.packPrefix,
      item.shortDesc,
      item.description,
      item.tip,
      ...item.parameters.map((p) => `${p.key} ${p.label} ${p.desc}`),
      ...item.outputs.map((o) => `${o.key} ${o.desc}`),
      ...item.errors
    ].join(' ').toLowerCase();
    return haystack.includes(search);
  });

  const byCategory = new Map();
  for (const item of filtered) {
    if (!byCategory.has(item.category)) byCategory.set(item.category, []);
    byCategory.get(item.category).push(item);
  }

  const groups = [];
  for (const name of orderedCategoryNames) {
    const items = byCategory.get(name);
    if (!items || items.length === 0) continue;
    const style = getCategoryAppearance(name, categoryAccentHint.get(name));
    groups.push({
      id: name,
      name,
      accent: style.accent,
      tagline: style.tagline,
      icon: style.icon,
      count: items.length,
      totalInCategory: categoryTotals.get(name) || items.length,
      items
    });
  }

  return {
    groups,
    categories,
    totalCount: deduped.length,
    filteredCount: filtered.length
  };
}

/**
 * Filter the 20 built-in expression functions by search query.
 */
export function filterExpressionFunctions(query = '') {
  const q = String(query || '').trim().toLowerCase();
  if (!q) return EXPRESSION_FUNCTIONS.slice();
  return EXPRESSION_FUNCTIONS.filter((f) =>
    `${f.name} ${f.sig} ${f.ret} ${f.mode} ${f.desc} ${f.ex}`.toLowerCase().includes(q)
  );
}

export const EXPRESSION_GROUP_ORDER = [
  'Character',
  'World',
  'Target',
  'Inventory',
  'Leves',
  'UI',
  'Crafting',
  'Utilities',
  'Extensions'
];

/**
 * Fallback canonical namespaced expression catalog synced with C# ExpressionCatalog.BuiltInSymbols.
 * Replaced live by `expression.getCatalog` / `expression.catalogChanged` when connected.
 */
export const EXPRESSION_CATALOG_DEFAULTS = [
  { id: 'character.gil', group: 'Character', kind: 'property', signature: 'character.gil', returnType: 'int', threadingMode: 'Snapshot', description: 'Player Gil balance.', example: 'character.gil >= 10000', legacyAlias: 'gil', snapshotKey: 'gil' },
  { id: 'character.isLoggedIn', group: 'Character', kind: 'property', signature: 'character.isLoggedIn', returnType: 'bool', threadingMode: 'Snapshot', description: 'True when logged into a character.', example: 'character.isLoggedIn', legacyAlias: 'isLoggedIn', snapshotKey: 'isLoggedIn' },
  { id: 'character.isDead', group: 'Character', kind: 'property', signature: 'character.isDead', returnType: 'bool', threadingMode: 'Snapshot', description: "True while KO'd.", example: '!character.isDead', legacyAlias: 'isDead', snapshotKey: 'isDead' },
  { id: 'character.isInCombat', group: 'Character', kind: 'property', signature: 'character.isInCombat', returnType: 'bool', threadingMode: 'Snapshot', description: 'True while in combat.', example: '!character.isInCombat', legacyAlias: 'isInCombat', snapshotKey: 'isInCombat' },
  { id: 'character.isMounted', group: 'Character', kind: 'property', signature: 'character.isMounted', returnType: 'bool', threadingMode: 'Snapshot', description: 'True while mounted.', example: '!character.isMounted', legacyAlias: 'isMounted', snapshotKey: 'isMounted' },
  { id: 'character.isOccupied', group: 'Character', kind: 'property', signature: 'character.isOccupied', returnType: 'bool', threadingMode: 'Snapshot', description: 'True during NPC events or cutscenes.', example: '!character.isOccupied', legacyAlias: 'isOccupied', snapshotKey: 'isOccupied' },
  { id: 'character.isInCutscene', group: 'Character', kind: 'property', signature: 'character.isInCutscene', returnType: 'bool', threadingMode: 'Snapshot', description: 'True while watching or occupied in a cutscene.', example: '!character.isInCutscene', legacyAlias: null, snapshotKey: 'isInCutscene' },
  { id: 'character.clientLanguage', group: 'Character', kind: 'property', signature: 'character.clientLanguage', returnType: 'string', threadingMode: 'Snapshot', description: 'Active FFXIV client language code (en, ja, de, fr, etc.).', example: 'character.clientLanguage == "ja"', legacyAlias: null, snapshotKey: 'clientLanguage' },
  { id: 'character.pos.x', group: 'Character', kind: 'property', signature: 'character.pos.x', returnType: 'double', threadingMode: 'Snapshot', description: 'Player world X coordinate.', example: 'character.pos.x > 0', legacyAlias: null, snapshotKey: 'playerPosition.x' },
  { id: 'character.pos.y', group: 'Character', kind: 'property', signature: 'character.pos.y', returnType: 'double', threadingMode: 'Snapshot', description: 'Player world Y (elevation) coordinate.', example: 'character.pos.y > -20', legacyAlias: null, snapshotKey: 'playerPosition.y' },
  { id: 'character.pos.z', group: 'Character', kind: 'property', signature: 'character.pos.z', returnType: 'double', threadingMode: 'Snapshot', description: 'Player world Z coordinate.', example: 'character.pos.z < 100', legacyAlias: null, snapshotKey: 'playerPosition.z' },
  { id: 'character.hasCondition', group: 'Character', kind: 'function', signature: 'character.hasCondition(flagName)', returnType: 'bool', threadingMode: 'Snapshot', description: 'True if ConditionFlag is active.', example: 'character.hasCondition("OccupiedInQuestEvent")', legacyAlias: 'hasCondition', snapshotKey: null },
  { id: 'world.territoryId', group: 'World', kind: 'property', signature: 'world.territoryId', returnType: 'int', threadingMode: 'Snapshot', description: 'Current zone TerritoryType ID.', example: 'world.territoryId == 962', legacyAlias: 'territoryId', snapshotKey: 'territoryType' },
  { id: 'world.isBetweenAreas', group: 'World', kind: 'property', signature: 'world.isBetweenAreas', returnType: 'bool', threadingMode: 'Snapshot', description: 'True during loading screens.', example: '!world.isBetweenAreas', legacyAlias: 'isBetweenAreas', snapshotKey: 'isBetweenAreas' },
  { id: 'world.isBoundByDuty', group: 'World', kind: 'property', signature: 'world.isBoundByDuty', returnType: 'bool', threadingMode: 'Snapshot', description: 'True while inside an instanced duty.', example: '!world.isBoundByDuty', legacyAlias: null, snapshotKey: 'isBoundByDuty' },
  { id: 'world.distanceTo', group: 'World', kind: 'function', signature: 'world.distanceTo(x, y, z)', returnType: 'double', threadingMode: 'Snapshot', description: '3D distance in yalms from player to (x, y, z).', example: 'world.distanceTo(62.4, -14.0, -108.2) < 5.0', legacyAlias: 'distanceTo', snapshotKey: null },
  { id: 'target.dataId', group: 'Target', kind: 'property', signature: 'target.dataId', returnType: 'int', threadingMode: 'Snapshot', description: 'Current target BaseId (0 if none).', example: 'target.dataId == vars.npcDataId', legacyAlias: 'targetDataId', snapshotKey: 'targetDataId' },
  { id: 'target.name', group: 'Target', kind: 'property', signature: 'target.name', returnType: 'string', threadingMode: 'Snapshot', description: 'Current target display name.', example: 'contains(target.name, "Grigge")', legacyAlias: 'targetName', snapshotKey: 'targetName' },
  { id: 'target.distance', group: 'Target', kind: 'property', signature: 'target.distance', returnType: 'double', threadingMode: 'Snapshot', description: '3D distance in yalms to current target.', example: 'target.distance <= 5.0', legacyAlias: null, snapshotKey: 'targetDistance' },
  { id: 'inventory.count', group: 'Inventory', kind: 'function', signature: 'inventory.count(itemId[, hqOnly])', returnType: 'int', threadingMode: 'Micro-Dispatched', description: 'Total or HQ-only inventory count for an item ID.', example: 'inventory.count(36116, true) >= 3', legacyAlias: 'itemCount', snapshotKey: null },
  { id: 'inventory.nq', group: 'Inventory', kind: 'function', signature: 'inventory.nq(itemId)', returnType: 'int', threadingMode: 'Micro-Dispatched', description: 'Normal-quality (NQ) inventory count for an item ID.', example: 'inventory.nq(36116) >= 3', legacyAlias: null, snapshotKey: null },
  { id: 'inventory.hq', group: 'Inventory', kind: 'function', signature: 'inventory.hq(itemId)', returnType: 'int', threadingMode: 'Micro-Dispatched', description: 'High-quality (HQ) inventory count for an item ID.', example: 'inventory.hq(36116) >= 3', legacyAlias: null, snapshotKey: null },
  { id: 'inventory.has', group: 'Inventory', kind: 'function', signature: 'inventory.has(itemId[, minQty[, hqOnly]])', returnType: 'bool', threadingMode: 'Micro-Dispatched', description: 'True if inventory holds at least minQty (default 1) of an item.', example: 'inventory.has(36116, 3, true)', legacyAlias: null, snapshotKey: null },
  { id: 'leves.allowances', group: 'Leves', kind: 'property', signature: 'leves.allowances', returnType: 'int', threadingMode: 'Snapshot', description: 'Remaining levequest allowances.', example: 'leves.allowances >= 1', legacyAlias: 'leveAllowances', snapshotKey: 'leveAllowances' },
  { id: 'leves.accepted', group: 'Leves', kind: 'property', signature: 'leves.accepted', returnType: 'int', threadingMode: 'Snapshot', description: 'Currently accepted levequests.', example: 'leves.accepted < 16', legacyAlias: 'acceptedLeves', snapshotKey: 'acceptedLeveQuests' },
  { id: 'ui.addonVisible', group: 'UI', kind: 'function', signature: 'ui.addonVisible(name)', returnType: 'bool', threadingMode: 'Snapshot', description: 'True if tracked UI addon is open.', example: 'ui.addonVisible("SelectString")', legacyAlias: 'addonVisible', snapshotKey: null },
  { id: 'ui.isDutyPopped', group: 'UI', kind: 'property', signature: 'ui.isDutyPopped', returnType: 'bool', threadingMode: 'Snapshot', description: 'True while the Duty Finder confirmation popup (ContentsFinderConfirm) is open.', example: '!ui.isDutyPopped', legacyAlias: null, snapshotKey: 'isDutyPopped' },
  { id: 'crafting.isCrafting', group: 'Crafting', kind: 'property', signature: 'crafting.isCrafting', returnType: 'bool', threadingMode: 'Snapshot', description: 'True when the Crafting condition flag is active.', example: '!crafting.isCrafting', legacyAlias: null, snapshotKey: 'isCrafting' },
  { id: 'len', group: 'Utilities', kind: 'function', signature: 'len(value)', returnType: 'int', threadingMode: 'Pure', description: 'Length of string, JSON array, or JSON object.', example: 'len(vars.lastErrorCode) > 0', legacyAlias: null, snapshotKey: null },
  { id: 'contains', group: 'Utilities', kind: 'function', signature: 'contains(haystack, needle)', returnType: 'bool', threadingMode: 'Pure', description: 'Case-insensitive substring check.', example: 'contains(nodes.n_menu.matchedText, "Leve")', legacyAlias: null, snapshotKey: null },
  { id: 'min', group: 'Utilities', kind: 'function', signature: 'min(a, b)', returnType: 'number', threadingMode: 'Pure', description: 'Smaller of two numbers.', example: 'min(leves.allowances, vars.maxLoops)', legacyAlias: null, snapshotKey: null },
  { id: 'max', group: 'Utilities', kind: 'function', signature: 'max(a, b)', returnType: 'number', threadingMode: 'Pure', description: 'Larger of two numbers.', example: 'max(vars.retryDelay, 250)', legacyAlias: null, snapshotKey: null },
  { id: 'jsonParse', group: 'Utilities', kind: 'function', signature: 'jsonParse(str)', returnType: 'json', threadingMode: 'Pure', description: 'Parses a JSON string into a cached structured value (max 1 MiB, depth 32).', example: 'jsonParse(vars.rawPayload).items[0]', legacyAlias: null, snapshotKey: null },
  { id: 'jsonStringify', group: 'Utilities', kind: 'function', signature: 'jsonStringify(val[, pretty])', returnType: 'string', threadingMode: 'Pure', description: 'Serializes any value to compact or indented JSON text.', example: 'jsonStringify($json, true)', legacyAlias: null, snapshotKey: null },
  { id: 'keys', group: 'Utilities', kind: 'function', signature: 'keys(obj)', returnType: 'array', threadingMode: 'Pure', description: 'Returns a JSON array of property names from a JSON object.', example: 'keys(vars.config)', legacyAlias: null, snapshotKey: null },
  { id: 'values', group: 'Utilities', kind: 'function', signature: 'values(obj)', returnType: 'array', threadingMode: 'Pure', description: 'Returns a JSON array of property values from a JSON object.', example: 'values(vars.config)', legacyAlias: null, snapshotKey: null },
  { id: 'hasKey', group: 'Utilities', kind: 'function', signature: 'hasKey(obj, key)', returnType: 'bool', threadingMode: 'Pure', description: 'True if the JSON object contains the specified property key.', example: 'hasKey($json, "itemId")', legacyAlias: null, snapshotKey: null },
  { id: 'jsonMerge', group: 'Utilities', kind: 'function', signature: 'jsonMerge(objA, objB)', returnType: 'object', threadingMode: 'Pure', description: 'Shallow-merges two JSON objects (objB keys override objA).', example: 'jsonMerge(vars.defaults, $json)', legacyAlias: null, snapshotKey: null },
  { id: 'first', group: 'Utilities', kind: 'function', signature: 'first(arr)', returnType: 'any', threadingMode: 'Pure', description: 'Returns the first element of a JSON array, or null if empty.', example: 'first(vars.items)', legacyAlias: null, snapshotKey: null },
  { id: 'last', group: 'Utilities', kind: 'function', signature: 'last(arr)', returnType: 'any', threadingMode: 'Pure', description: 'Returns the last element of a JSON array, or null if empty.', example: 'last(vars.items)', legacyAlias: null, snapshotKey: null },
  { id: 'slice', group: 'Utilities', kind: 'function', signature: 'slice(arr, start[, end])', returnType: 'array', threadingMode: 'Pure', description: 'Slices a JSON array or string (supports negative indices).', example: 'slice(vars.items, 0, 5)', legacyAlias: null, snapshotKey: null },
  { id: 'pluck', group: 'Utilities', kind: 'function', signature: 'pluck(arr, fieldPath)', returnType: 'array', threadingMode: 'Pure', description: 'Extracts a dotted field path from every object in a JSON array.', example: 'pluck(vars.items, "itemId")', legacyAlias: null, snapshotKey: null },
  { id: 'where', group: 'Utilities', kind: 'function', signature: 'where(arr, fieldPath, op, value)', returnType: 'array', threadingMode: 'Pure', description: 'Filters a JSON array using ==, !=, <, <=, >, >=, contains, startsWith, or endsWith.', example: 'where(vars.items, "qty", ">=", 3)', legacyAlias: null, snapshotKey: null },
  { id: 'find', group: 'Utilities', kind: 'function', signature: 'find(arr, fieldPath, value)', returnType: 'any', threadingMode: 'Pure', description: 'Returns the first element whose fieldPath equals value, or null.', example: 'find(vars.items, "name", "Tsai tou Vounou")', legacyAlias: null, snapshotKey: null },
  { id: 'includes', group: 'Utilities', kind: 'function', signature: 'includes(arr, value)', returnType: 'bool', threadingMode: 'Pure', description: 'True if a JSON array contains value (or string contains substring).', example: 'includes(vars.zones, world.territoryId)', legacyAlias: null, snapshotKey: null },
  { id: 'sum', group: 'Utilities', kind: 'function', signature: 'sum(arr[, fieldPath])', returnType: 'number', threadingMode: 'Pure', description: 'Sums numeric elements or a numeric field path across a JSON array.', example: 'sum(vars.items, "qty")', legacyAlias: null, snapshotKey: null },
  { id: 'split', group: 'Utilities', kind: 'function', signature: 'split(str, sep)', returnType: 'array', threadingMode: 'Pure', description: 'Splits a string by separator into a JSON array of strings.', example: 'split("a,b,c", ",")', legacyAlias: null, snapshotKey: null },
  { id: 'join', group: 'Utilities', kind: 'function', signature: 'join(arr, sep)', returnType: 'string', threadingMode: 'Pure', description: 'Joins JSON array elements into a string with separator.', example: 'join(vars.names, ", ")', legacyAlias: null, snapshotKey: null },
  { id: 'trim', group: 'Utilities', kind: 'function', signature: 'trim(s)', returnType: 'string', threadingMode: 'Pure', description: 'Removes leading and trailing whitespace.', example: 'trim($json.text)', legacyAlias: null, snapshotKey: null },
  { id: 'lower', group: 'Utilities', kind: 'function', signature: 'lower(s)', returnType: 'string', threadingMode: 'Pure', description: 'Converts a string to lowercase.', example: 'lower(target.name)', legacyAlias: null, snapshotKey: null },
  { id: 'upper', group: 'Utilities', kind: 'function', signature: 'upper(s)', returnType: 'string', threadingMode: 'Pure', description: 'Converts a string to uppercase.', example: 'upper(vars.code)', legacyAlias: null, snapshotKey: null },
  { id: 'replace', group: 'Utilities', kind: 'function', signature: 'replace(str, old, new)', returnType: 'string', threadingMode: 'Pure', description: 'Replaces all literal occurrences of old with new.', example: 'replace(target.name, " ", "_")', legacyAlias: null, snapshotKey: null },
  { id: 'startsWith', group: 'Utilities', kind: 'function', signature: 'startsWith(str, prefix)', returnType: 'bool', threadingMode: 'Pure', description: 'True if str begins with prefix (ordinal).', example: 'startsWith(target.name, "Grigge")', legacyAlias: null, snapshotKey: null },
  { id: 'endsWith', group: 'Utilities', kind: 'function', signature: 'endsWith(str, suffix)', returnType: 'bool', threadingMode: 'Pure', description: 'True if str ends with suffix (ordinal).', example: 'endsWith(target.name, "HQ")', legacyAlias: null, snapshotKey: null },
  { id: 'round', group: 'Utilities', kind: 'function', signature: 'round(n[, digits])', returnType: 'number', threadingMode: 'Pure', description: 'Rounds a number to digits decimal places (default 0).', example: 'round(target.distance, 1)', legacyAlias: null, snapshotKey: null },
  { id: 'floor', group: 'Utilities', kind: 'function', signature: 'floor(n)', returnType: 'number', threadingMode: 'Pure', description: 'Rounds a number down to the nearest integer.', example: 'floor(target.distance)', legacyAlias: null, snapshotKey: null },
  { id: 'ceil', group: 'Utilities', kind: 'function', signature: 'ceil(n)', returnType: 'number', threadingMode: 'Pure', description: 'Rounds a number up to the nearest integer.', example: 'ceil(target.distance)', legacyAlias: null, snapshotKey: null },
  { id: 'abs', group: 'Utilities', kind: 'function', signature: 'abs(n)', returnType: 'number', threadingMode: 'Pure', description: 'Absolute value of a number.', example: 'abs(vars.delta)', legacyAlias: null, snapshotKey: null },
  { id: 'now', group: 'Utilities', kind: 'function', signature: 'now()', returnType: 'int', threadingMode: 'Pure', description: 'Current UTC Unix epoch time in milliseconds (via TimeProvider).', example: 'now() >= vars.nextRunMs', legacyAlias: null, snapshotKey: null },
  { id: 'coalesce', group: 'Utilities', kind: 'function', signature: 'coalesce(a, b, ...)', returnType: 'any', threadingMode: 'Pure', description: 'Returns the first non-null argument.', example: 'coalesce(vars.overrideId, vars.defaultId)', legacyAlias: null, snapshotKey: null },
  { id: 'typeOf', group: 'Utilities', kind: 'function', signature: 'typeOf(v)', returnType: 'string', threadingMode: 'Pure', description: 'Returns null, bool, int, double, string, array, or object.', example: 'typeOf(vars.payload) == "array"', legacyAlias: null, snapshotKey: null },
  { id: 'isNull', group: 'Utilities', kind: 'function', signature: 'isNull(v)', returnType: 'bool', threadingMode: 'Pure', description: 'True only when value is null.', example: 'isNull($json.error)', legacyAlias: null, snapshotKey: null }
];

/**
 * Filter and group canonical expression symbols (live from `expression.getCatalog`
 * or fallback defaults) by namespace group and free-text query.
 */
export function filterExpressionCatalog(symbols, options = {}) {
  const source = Array.isArray(symbols) && symbols.length > 0 ? symbols : EXPRESSION_CATALOG_DEFAULTS;
  const query = String(options.query || '').trim().toLowerCase();
  const selectedGroup = typeof options.group === 'string' && options.group.trim() !== ''
    ? options.group.trim()
    : 'All';

  const normalized = [];
  const seen = new Set();
  for (const raw of source) {
    if (!raw || typeof raw !== 'object' || typeof raw.id !== 'string' || raw.id.trim() === '') continue;
    const id = raw.id.trim();
    if (seen.has(id.toLowerCase())) continue;
    seen.add(id.toLowerCase());
    normalized.push({
      id,
      group: typeof raw.group === 'string' && raw.group.trim() !== '' ? raw.group.trim() : 'Utilities',
      kind: raw.kind === 'property' ? 'property' : 'function',
      signature: String(raw.signature || id),
      returnType: String(raw.returnType || 'any'),
      threadingMode: String(raw.threadingMode || 'Snapshot'),
      description: String(raw.description || ''),
      example: String(raw.example || id),
      legacyAlias: typeof raw.legacyAlias === 'string' && raw.legacyAlias.trim() !== '' ? raw.legacyAlias.trim() : null,
      snapshotKey: typeof raw.snapshotKey === 'string' && raw.snapshotKey.trim() !== '' ? raw.snapshotKey.trim() : null
    });
  }

  const groupCounts = new Map();
  for (const sym of normalized) {
    groupCounts.set(sym.group, (groupCounts.get(sym.group) || 0) + 1);
  }

  const orderedGroups = Array.from(new Set([...EXPRESSION_GROUP_ORDER, ...groupCounts.keys()])).filter(
    (g) => EXPRESSION_GROUP_ORDER.includes(g) || (groupCounts.get(g) || 0) > 0
  );

  const groupPills = [
    { id: 'All', label: 'All', count: normalized.length },
    ...orderedGroups.map((g) => ({ id: g, label: g, count: groupCounts.get(g) || 0 }))
  ];

  const items = normalized.filter((sym) => {
    if (selectedGroup !== 'All' && sym.group.toLowerCase() !== selectedGroup.toLowerCase()) return false;
    if (!query) return true;
    const hay = [
      sym.id,
      sym.group,
      sym.kind,
      sym.signature,
      sym.returnType,
      sym.threadingMode,
      sym.description,
      sym.example,
      sym.legacyAlias ? `${sym.legacyAlias} ${sym.legacyAlias}()` : ''
    ].join(' ').toLowerCase();
    return hay.includes(query);
  });

  return {
    items,
    groupPills,
    totalCount: normalized.length,
    filteredCount: items.length
  };
}

/**
 * Pure declarative group definitions for the Game State dock.
 * Keeps canonical namespaced expressions paired with legacy aliases for tooltips and filtering.
 */
export const GAME_STATE_GROUPS = [
  {
    id: 'character',
    title: 'Character',
    metrics: [
      { key: 'gil', label: 'Gil', expr: 'character.gil', alias: 'gil()', copyTemplate: true },
      { key: 'posX', label: 'Position X', expr: 'character.pos.x', alias: null, copyTemplate: true },
      { key: 'posY', label: 'Position Y', expr: 'character.pos.y', alias: null, copyTemplate: true },
      { key: 'posZ', label: 'Position Z', expr: 'character.pos.z', alias: null, copyTemplate: true }
    ],
    flags: [
      { key: 'isLoggedIn', label: 'Logged In', expr: 'character.isLoggedIn', alias: 'isLoggedIn()', tone: '' },
      { key: 'isOccupied', label: 'Occupied', expr: 'character.isOccupied', alias: 'isOccupied()', tone: 'is-warn' },
      { key: 'isInCutscene', label: 'In Cutscene', expr: 'character.isInCutscene', alias: null, tone: 'is-warn' },
      { key: 'isInCombat', label: 'In Combat', expr: 'character.isInCombat', alias: 'isInCombat()', tone: 'is-danger' },
      { key: 'isMounted', label: 'Mounted', expr: 'character.isMounted', alias: 'isMounted()', tone: 'is-warn' },
      { key: 'isDead', label: 'Dead', expr: 'character.isDead', alias: 'isDead()', tone: 'is-danger' }
    ],
    hasConditions: true
  },
  {
    id: 'world',
    title: 'World',
    metrics: [
      { key: 'territoryType', label: 'Territory ID', expr: 'world.territoryId', alias: 'territoryId()', copyTemplate: true },
      { key: 'playerPosition', label: 'Player Position', expr: 'world.distanceTo(x, y, z)', alias: 'distanceTo(x, y, z)', copyTemplate: false }
    ],
    flags: [
      { key: 'isBetweenAreas', label: 'Zoning', expr: 'world.isBetweenAreas', alias: 'isBetweenAreas()', tone: 'is-warn' },
      { key: 'isBoundByDuty', label: 'Bound by Duty', expr: 'world.isBoundByDuty', alias: null, tone: 'is-warn' }
    ]
  },
  {
    id: 'target',
    title: 'Target',
    metrics: [
      { key: 'targetName', label: 'Target Name', expr: 'target.name', alias: 'targetName()', copyTemplate: true },
      { key: 'targetDataId', label: 'Target DataId', expr: 'target.dataId', alias: 'targetDataId()', copyTemplate: true },
      { key: 'targetDistance', label: 'Target Distance', expr: 'target.distance', alias: null, copyTemplate: true }
    ],
    flags: []
  },
  {
    id: 'inventory',
    title: 'Inventory',
    metrics: [
      { key: 'invCountHelper', label: 'Total / HQ Count', expr: 'inventory.count(itemId, true)', alias: 'itemCount(itemId, true)', copyTemplate: false, staticVal: 'Fn' },
      { key: 'invNqHelper', label: 'NQ Count', expr: 'inventory.nq(itemId)', alias: null, copyTemplate: false, staticVal: 'Fn' },
      { key: 'invHqHelper', label: 'HQ Count', expr: 'inventory.hq(itemId)', alias: null, copyTemplate: false, staticVal: 'Fn' },
      { key: 'invHasHelper', label: 'Has Quantity', expr: 'inventory.has(itemId, 1, false)', alias: null, copyTemplate: false, staticVal: 'Fn' }
    ],
    flags: [],
    hasWatchedInventory: true
  },
  {
    id: 'leves',
    title: 'Leves',
    metrics: [
      { key: 'leveAllowances', label: 'Leve Allowances', expr: 'leves.allowances', alias: 'leveAllowances()', copyTemplate: true },
      { key: 'acceptedLeves', label: 'Accepted Leves', expr: 'leves.accepted', alias: 'acceptedLeves()', copyTemplate: true }
    ],
    flags: []
  },
  {
    id: 'ui',
    title: 'UI & Addons',
    metrics: [],
    flags: [
      { key: 'isDutyPopped', label: 'Duty Popped', expr: 'ui.isDutyPopped', alias: null, tone: 'is-warn' }
    ],
    hasAddons: true
  },
  {
    id: 'crafting',
    title: 'Crafting',
    metrics: [],
    flags: [
      { key: 'isCrafting', label: 'Crafting', expr: 'crafting.isCrafting', alias: 'hasCondition("Crafting")', tone: 'is-warn' }
    ]
  },
  {
    id: 'extensions',
    title: 'Extensions',
    metrics: [],
    flags: [],
    hasExtensions: true
  }
];

/**
 * Pure text filter matcher for Game State rows, flags, and group titles.
 */
export function matchesGameStateQuery(query, ...parts) {
  const q = String(query || '').trim().toLowerCase();
  if (!q) return true;
  return parts.filter(Boolean).join(' ').toLowerCase().includes(q);
}

/**
 * Build a sanitized, valid expression-safe sample node ID for any node typeId
 * (shared by the Detail Drawer's Outputs & Errors tab and JSON snippet tab).
 */
export function buildSampleNodeId(typeId) {
  if (typeof typeId !== 'string' || typeId.trim() === '') return 'n_node';
  const trimmed = typeId.trim();
  const rawSuffix = trimmed.includes('.') ? trimmed.split('.').slice(1).join('_') : trimmed;
  const clean = rawSuffix.replace(/[^a-zA-Z0-9_]/g, '').toLowerCase();
  return `n_${clean || 'node'}`;
}

/**
 * Build a clean `schemaVersion: 1` node JSON snippet for the Node Detail drawer.
 */
export function buildNodeExampleSnippet(item) {
  if (!item || typeof item.typeId !== 'string') return '{}';
  return JSON.stringify(
    {
      id: buildSampleNodeId(item.typeId),
      type: item.typeId,
      label: item.displayName,
      config: item.exampleConfig || {}
    },
    null,
    2
  );
}
