/**
 * Pure, zero-dependency ES module managing workflow graph state, bounded undo/redo
 * history, copy/paste/duplicate, typed variable CRUD, wire customization, Ghost Node
 * port inference, config value coercion, DFS cycle back-edge detection, edge routing
 * geometry, collision-free Tidy layout, dashboard filtering/sorting, and fit-view math.
 *
 * Intentionally free of any DOM or browser globals so it runs identically in
 * browsers (<script type="module">) and offline `node --test` suites.
 */

const VALID_VAR_TYPES = new Set(['string', 'int', 'float', 'bool', 'json']);
const VALID_ROUTINGS = new Set(['bezier', 'step', 'straight']);
const VALID_WHEEL_MODES = new Set(['zoom', 'auto', 'pan']);
const VALID_ALIGN_MODES = new Set([
  'left',
  'centerX',
  'right',
  'top',
  'centerY',
  'bottom',
  'distributeH',
  'distributeV'
]);
const OUTPUT_ONLY_PORTS = new Set([
  'exec.out',
  'exec.true',
  'exec.false',
  'exec.body',
  'exec.done',
  'exec.error'
]);

const PORT_LABELS = {
  'exec.in': 'In',
  'exec.out': 'Out',
  'exec.true': 'True',
  'exec.false': 'False',
  'exec.body': 'Body',
  'exec.done': 'Done',
  'exec.error': 'OnError'
};

const PORT_RANK = {
  'exec.out': 0,
  'exec.body': 0,
  'exec.true': 0,
  'exec.false': 1,
  'exec.done': 1,
  'exec.error': 2
};

/**
 * Pure declarative keyboard shortcut reference grouped for the '?' Shortcut Sheet modal.
 * Zero DOM references so it can be verified offline with `node --test`.
 */
export const KEYBOARD_SHORTCUTS = Object.freeze([
  Object.freeze({
    id: 'navigation',
    title: 'Navigation & Pan',
    items: Object.freeze([
      Object.freeze({ keys: Object.freeze(['Space', 'Drag']), label: 'Pan Canvas', description: 'Hold Space and left-drag anywhere on the canvas to pan.' }),
      Object.freeze({ keys: Object.freeze(['Middle-Drag']), label: 'Pan Anywhere', description: 'Drag with the middle mouse button even over nodes or wires.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'Drag']), label: 'Pan Empty Canvas', description: 'Hold Ctrl/Cmd and left-drag empty canvas to pan.' }),
      Object.freeze({ keys: Object.freeze(['V']), label: 'Select / Marquee Tool', description: 'Switch bottom toolbar to Select & box-selection mode.' }),
      Object.freeze({ keys: Object.freeze(['H']), label: 'Hand / Pan Tool', description: 'Switch bottom toolbar to sticky Hand / Pan mode.' }),
      Object.freeze({ keys: Object.freeze(['Wheel']), label: 'Zoom / Pan Canvas', description: 'Zoom toward cursor (or pan in Auto/Pan wheel mode); Ctrl+Wheel always zooms.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'K']), label: 'Command Palette', description: 'Quickly search nodes, workflows, and canvas commands.' }),
      Object.freeze({ keys: Object.freeze(['M']), label: 'Toggle Minimap', description: 'Show or hide the bottom-right canvas minimap overview.' })
    ])
  }),
  Object.freeze({
    id: 'editing',
    title: 'Selection & Editing',
    items: Object.freeze([
      Object.freeze({ keys: Object.freeze(['Left-Drag']), label: 'Marquee Box Select', description: 'Drag on empty canvas to select multiple nodes; hold Shift to add.' }),
      Object.freeze({ keys: Object.freeze(['Shift', 'Click']), label: 'Toggle Selection', description: 'Add or remove a node card from the current multi-selection.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'A']), label: 'Select All Nodes', description: 'Select every node in the active workflow.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'C']), label: 'Copy Selection', description: 'Copy the selected node or subgraph with internal wires.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'V']), label: 'Paste Nodes', description: 'Paste copied nodes onto the canvas.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'D']), label: 'Duplicate Selection', description: 'Duplicate selected nodes and internal connections in 1 undo step.' }),
      Object.freeze({ keys: Object.freeze(['D']), label: 'Mute / Bypass Node', description: 'Toggle bypass mode on selected nodes during execution.' }),
      Object.freeze({ keys: Object.freeze(['Del']), label: 'Delete Selection', description: 'Delete selected nodes or wire (Start node is protected).' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'Z']), label: 'Undo', description: 'Undo the previous graph edit.' }),
      Object.freeze({ keys: Object.freeze(['Ctrl', 'Y']), label: 'Redo', description: 'Redo an undone edit (or Ctrl+Shift+Z).' }),
      Object.freeze({ keys: Object.freeze(['Esc']), label: 'Cancel / Clear', description: 'Close active modal/popover or clear current selection.' })
    ])
  }),
  Object.freeze({
    id: 'workflow',
    title: 'Workflow & Debug',
    items: Object.freeze([
      Object.freeze({ keys: Object.freeze(['Ctrl', 'S']), label: 'Save Workflow', description: 'Save workflow atomically and snapshot the previous version to backups.' }),
      Object.freeze({ keys: Object.freeze(['Topbar']), label: 'Run / Pause / Step / Stop', description: 'Control live off-thread workflow execution and breakpoint stepping.' }),
      Object.freeze({ keys: Object.freeze(['?']), label: 'Keyboard Shortcuts', description: 'Open or close this keyboard shortcut reference sheet.' })
    ])
  })
]);

const DEFAULT_NODE_WIDTH = 284;
const DEFAULT_START_WIDTH = 210;
const DEFAULT_NODE_HEIGHT = 180;
const DEFAULT_START_HEIGHT = 128;
const MIN_ZOOM = 0.35;
const MAX_FIT_ZOOM = 1.0;

export const MAX_WATCHED_ITEMS = 64;
export const HQ_ITEM_ID_OFFSET = 1000000;
export const MIN_STUCK_WATCHDOG_THRESHOLD = 5;
export const MAX_STUCK_WATCHDOG_THRESHOLD = 100;

export const ANNOTATION_COLORS = Object.freeze(['amber', 'indigo', 'emerald', 'rose', 'slate']);

export const DEFAULT_STUDIO_SETTINGS = {
  webServerPort: 38412,
  autoStartWebServer: true,
  abortOnLogout: true,
  pauseOnDeath: true,
  pauseOnZoneChange: true,
  pauseOnCutscene: true,
  pauseOnDutyPop: true,
  pauseOnTell: false,
  pauseOnGmChat: true,
  stuckWatchdogThreshold: 0,
  showMiniHudWhenRunning: false,
  emergencyStopHotkey: 'Ctrl+Shift+Backspace',
  defaultNodeTimeoutMs: 10000,
  defaultMaxRetries: 0,
  theme: 'dark',
  language: 'auto',
  defaultEdgeStyle: 'bezier',
  floatLoopEdgesAboveNodes: true,
  showEdgeArrows: true,
  snapToGrid: false,
  autoFitOnOpen: true,
  showMinimap: true,
  canvasWheelMode: 'zoom',
  logLevel: 'INFO',
  sessionLogPath: '',
  watchedItemIds: [],
  persistExecutionHistory: true,
  maxExecutionHistoryRecords: 200,
  maxLogsPerRunRecord: 500,
  triggersArmed: false,
  disarmTriggersOnEmergencyStop: true
};

export const DEFAULT_COMPLETION_CONFIG = {
  enabled: false,
  preset: 'custom',
  presetTarget: '',
  condition: '',
  pollIntervalMs: 100,
  timeoutMs: 5000,
  stableForMs: 0,
  onTimeout: 'fault'
};

export const COMPLETION_PRESETS = [
  { id: 'custom', label: 'Custom Expression', needsTarget: false, suggestedStableForMs: 0, description: 'Evaluate any boolean expression using live state and $before.' },
  { id: 'addonClosed', label: 'Addon Closed', needsTarget: true, suggestedStableForMs: 0, description: 'Wait until the target UI addon closes.' },
  { id: 'addonOpened', label: 'Addon Opened', needsTarget: true, suggestedStableForMs: 0, description: 'Wait until the target UI addon opens.' },
  { id: 'notOccupied', label: 'Not Occupied', needsTarget: false, suggestedStableForMs: 200, description: 'Wait until character.isOccupied stays false.' },
  { id: 'levesDecreased', label: 'Leve Allowances Decreased', needsTarget: false, suggestedStableForMs: 0, description: 'Wait until leves.allowances < $before.leveAllowances.' },
  { id: 'acceptedLevesChanged', label: 'Accepted Leves Changed', needsTarget: false, suggestedStableForMs: 0, description: 'Wait until leves.accepted != $before.acceptedLeves.' },
  { id: 'gilChanged', label: 'Gil Changed', needsTarget: false, suggestedStableForMs: 0, description: 'Wait until character.gil != $before.gil.' }
];

export function resolveCompletionPresetExpression(completion) {
  if (!completion || typeof completion !== 'object') return '';
  const preset = String(completion.preset || 'custom').trim();
  const target = String(completion.presetTarget || '').trim();
  const escapedTarget = target.replace(/\\/g, '\\\\').replace(/"/g, '\\"');
  switch (preset) {
    case 'addonClosed':
      return target ? `!ui.addonVisible("${escapedTarget}")` : '!ui.addonVisible("<AddonName>")';
    case 'addonOpened':
      return target ? `ui.addonVisible("${escapedTarget}")` : 'ui.addonVisible("<AddonName>")';
    case 'notOccupied':
      return '!character.isOccupied';
    case 'levesDecreased':
      return 'leves.allowances < $before.leveAllowances';
    case 'acceptedLevesChanged':
      return 'leves.accepted != $before.acceptedLeves';
    case 'gilChanged':
      return 'character.gil != $before.gil';
    case 'custom':
    default:
      return String(completion.condition || '').trim();
  }
}

export function getRecommendedCompletionPreset(nodeType) {
  switch (nodeType) {
    case 'game.handOverItem':
      return { enabled: true, preset: 'addonClosed', presetTarget: 'Request' };
    case 'game.completeTurnIn':
      return { enabled: true, preset: 'levesDecreased', presetTarget: '' };
    case 'game.selectYesNo':
      return { enabled: true, preset: 'addonClosed', presetTarget: 'SelectYesno' };
    case 'game.selectMenu':
      return { enabled: true, preset: 'addonClosed', presetTarget: 'SelectString' };
    case 'game.interactNpc':
      return { enabled: true, preset: 'addonOpened', presetTarget: 'SelectString' };
    case 'game.talkAdvance':
    case 'game.closeAddons':
      return { enabled: true, preset: 'notOccupied', presetTarget: '', stableForMs: 200 };
    case 'game.leveAction':
      return { enabled: true, preset: 'acceptedLevesChanged', presetTarget: '' };
    default:
      return { enabled: true, preset: 'notOccupied', presetTarget: '', stableForMs: 200 };
  }
}

export function getLowSettleHint(node, schema) {
  if (!node || typeof node.type !== 'string' || !node.type.startsWith('game.')) return null;
  if (node.completion && node.completion.enabled) return null;
  const params = schema && Array.isArray(schema.parameters) ? schema.parameters : [];
  const settleParam = params.find(p => p && p.key === 'settleMs');
  if (!settleParam) return null;
  const recommendedSettleMs = Number.isFinite(Number(settleParam.defaultValue)) ? Math.trunc(Number(settleParam.defaultValue)) : 450;
  if (recommendedSettleMs < 350) return null;
  if (!node.config || !Object.prototype.hasOwnProperty.call(node.config, 'settleMs')) return null;
  const raw = node.config.settleMs;
  if (typeof raw === 'string' && raw.includes('{{')) return null;
  const currentSettleMs = typeof raw === 'number'
    ? raw
    : (typeof raw === 'string' && raw.trim() !== '' ? Number(raw) : NaN);
  if (!Number.isFinite(currentSettleMs) || currentSettleMs >= 350) return null;
  return {
    currentSettleMs: Math.trunc(currentSettleMs),
    recommendedSettleMs,
    recommendedCompletion: getRecommendedCompletionPreset(node.type)
  };
}

function deepClone(value) {
  return JSON.parse(JSON.stringify(value));
}

function serializeWorkflow(workflow) {
  return JSON.stringify(workflow);
}

function toIdSet(nodeIds) {
  if (typeof nodeIds === 'string') {
    return nodeIds.length > 0 ? new Set([nodeIds]) : new Set();
  }
  if (nodeIds && typeof nodeIds[Symbol.iterator] === 'function') {
    const set = new Set();
    for (const id of nodeIds) {
      if (typeof id === 'string' && id.length > 0) set.add(id);
    }
    return set;
  }
  return new Set();
}

function formatPortLabel(portId) {
  if (Object.prototype.hasOwnProperty.call(PORT_LABELS, portId)) {
    return PORT_LABELS[portId];
  }
  return portId.startsWith('exec.') ? portId.slice(5) : portId;
}

function coerceVariableDefault(raw, type) {
  switch (type) {
    case 'int': {
      if (typeof raw === 'number' && Number.isFinite(raw)) return Math.trunc(raw);
      if (typeof raw === 'string' && raw.trim() !== '') {
        const n = Number(raw);
        if (Number.isFinite(n)) return Math.trunc(n);
      }
      return 0;
    }
    case 'float': {
      if (typeof raw === 'number' && Number.isFinite(raw)) return raw;
      if (typeof raw === 'string' && raw.trim() !== '') {
        const n = Number(raw);
        if (Number.isFinite(n)) return n;
      }
      return 0;
    }
    case 'bool': {
      if (typeof raw === 'boolean') return raw;
      if (typeof raw === 'number') return raw !== 0;
      return String(raw ?? '').trim().toLowerCase() === 'true';
    }
    case 'json': {
      if (raw !== null && raw !== undefined && typeof raw === 'object') {
        try {
          return JSON.parse(JSON.stringify(raw));
        } catch {
          return {};
        }
      }
      if (typeof raw === 'string') {
        const trimmed = raw.trim();
        if (trimmed === '') return {};
        try {
          return JSON.parse(trimmed);
        } catch {
          return {};
        }
      }
      return {};
    }
    case 'string':
    default:
      return raw === null || raw === undefined ? '' : String(raw);
  }
}

export const VALID_VAR_DIRECTIONS = ['local', 'input', 'output', 'inout'];
export const RESERVED_VAR_NAMES = new Set(['__proto__', 'constructor', 'prototype']);
const VAR_NAME_RE = /^[a-zA-Z_][a-zA-Z0-9_]*$/;

export function isValidVariableName(name) {
  if (typeof name !== 'string') return false;
  const trimmed = name.trim();
  return trimmed.length > 0 && VAR_NAME_RE.test(trimmed) && !RESERVED_VAR_NAMES.has(trimmed);
}

export function normalizeVarDirection(raw) {
  const lower = String(raw || 'local').trim().toLowerCase();
  return VALID_VAR_DIRECTIONS.includes(lower) ? lower : 'local';
}

function normalizeVariableDef(name, def = {}) {
  const type = VALID_VAR_TYPES.has(def.type) ? def.type : 'string';
  const defaultVal = Object.prototype.hasOwnProperty.call(def, 'default')
    ? coerceVariableDefault(def.default, type)
    : coerceVariableDefault(undefined, type);
  const direction = normalizeVarDirection(def.direction);
  const out = {
    type,
    default: defaultVal,
    exposed: Boolean(def.exposed),
    label: typeof def.label === 'string' && def.label.trim() !== '' ? def.label : name
  };
  if (direction !== 'local') out.direction = direction;
  if (def.required) out.required = true;
  if (typeof def.description === 'string' && def.description.trim() !== '') out.description = def.description.trim();
  return out;
}

/**
 * Parse comma-separated key=expr pairs or a JSON object string into a plain key -> expression map.
 */
export function parseBindingsText(raw) {
  const map = {};
  if (raw && typeof raw === 'object' && !Array.isArray(raw)) {
    for (const [k, v] of Object.entries(raw)) {
      if (k.trim()) {
        if (typeof v === 'string') {
          map[k.trim()] = v.includes('{{') ? v : JSON.stringify(v);
        } else {
          map[k.trim()] = v === null || v === undefined ? '' : JSON.stringify(v);
        }
      }
    }
    return map;
  }
  const text = String(raw ?? '').trim();
  if (!text) return map;
  if (text.startsWith('{')) {
    try {
      const parsed = JSON.parse(text);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        for (const [k, v] of Object.entries(parsed)) {
          if (k.trim()) {
            if (typeof v === 'string') {
              map[k.trim()] = v.includes('{{') ? v : JSON.stringify(v);
            } else {
              map[k.trim()] = JSON.stringify(v);
            }
          }
        }
        return map;
      }
    } catch {
      // Fallback to comma parser.
    }
  }
  let depth = 0;
  let quote = '';
  let start = 0;
  const segments = [];
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quote) {
      if (c === '\\' && i + 1 < text.length) { i++; continue; }
      if (c === quote) quote = '';
      continue;
    }
    if (c === '"' || c === '\'') { quote = c; continue; }
    if (c === '(' || c === '[' || c === '{') { depth++; continue; }
    if (c === ')' || c === ']' || c === '}') { if (depth > 0) depth--; continue; }
    if (c === ',' && depth === 0) {
      const seg = text.slice(start, i).trim();
      if (seg) segments.push(seg);
      start = i + 1;
    }
  }
  const tail = text.slice(start).trim();
  if (tail) segments.push(tail);
  for (const seg of segments) {
    const eq = seg.indexOf('=');
    if (eq > 0) {
      const key = seg.slice(0, eq).trim();
      const val = seg.slice(eq + 1).trim();
      if (key) map[key] = val;
    }
  }
  return map;
}

/**
 * Serialize a plain key -> expression map back into canonical comma-separated key=expr pairs.
 */
export function serializeBindingsText(map) {
  if (!map || typeof map !== 'object') return '';
  const pairs = [];
  for (const [k, v] of Object.entries(map)) {
    const key = String(k || '').trim();
    const val = String(v ?? '').trim();
    if (!key || !val) continue;
    pairs.push(`${key}=${val}`);
  }
  return pairs.join(', ');
}

/**
 * Filter candidate sub-workflows for WorkflowPicker, excluding self, cycle-creating IDs,
 * and non-matching search queries.
 */
export function filterWorkflowPickerCandidates(workflows, currentWorkflowId, cycleCreatingIds = [], searchQuery = '') {
  if (!Array.isArray(workflows)) return [];
  const blocked = new Set(Array.isArray(cycleCreatingIds) ? cycleCreatingIds : []);
  if (typeof currentWorkflowId === 'string' && currentWorkflowId.trim() !== '') {
    blocked.add(currentWorkflowId.trim());
  }
  const q = String(searchQuery ?? '').trim().toLowerCase();
  return workflows.filter((w) => {
    if (!w || typeof w.id !== 'string' || !w.id.trim()) return false;
    if (blocked.has(w.id)) return false;
    if (!q) return true;
    const idMatch = w.id.toLowerCase().includes(q);
    const nameMatch = typeof w.name === 'string' && w.name.toLowerCase().includes(q);
    return idMatch || nameMatch;
  });
}

/**
 * Classify a parsed input binding expression as Fixed (literal) or Expression mode for contract rows.
 */
export function classifyContractBinding(rawExpr, varType = 'string') {
  const raw = String(rawExpr ?? '').trim();
  if (!raw) return { mode: 'fixed', value: '' };
  if (raw.includes('{{')) return { mode: 'expression', value: raw };

  const type = String(varType || 'string').toLowerCase();
  if (type === 'string') {
    if (raw.startsWith('"') && raw.endsWith('"') && raw.length >= 2) {
      try {
        const parsed = JSON.parse(raw);
        if (typeof parsed === 'string') return { mode: 'fixed', value: parsed };
      } catch {
        // Fall through to expression mode.
      }
    }
    if (raw.startsWith('\'') && raw.endsWith('\'') && raw.length >= 2) {
      const inner = raw.slice(1, -1);
      if (!/(?<!\\)'/.test(inner)) {
        return { mode: 'fixed', value: inner.replace(/\\'/g, '\'').replace(/\\\\/g, '\\') };
      }
    }
    return { mode: 'expression', value: raw };
  }
  if (type === 'int') {
    return /^-?\d+$/.test(raw) ? { mode: 'fixed', value: raw } : { mode: 'expression', value: raw };
  }
  if (type === 'float') {
    return /^-?\d+(?:\.\d+)?$/.test(raw) ? { mode: 'fixed', value: raw } : { mode: 'expression', value: raw };
  }
  if (type === 'bool') {
    const lower = raw.toLowerCase();
    return (lower === 'true' || lower === 'false')
      ? { mode: 'fixed', value: lower }
      : { mode: 'expression', value: raw };
  }
  if (type === 'json') {
    if ((raw.startsWith('{') && raw.endsWith('}')) || (raw.startsWith('[') && raw.endsWith(']'))) {
      try {
        JSON.parse(raw);
        return { mode: 'fixed', value: raw };
      } catch {
        return { mode: 'expression', value: raw };
      }
    }
    return { mode: 'expression', value: raw };
  }
  return { mode: 'expression', value: raw };
}

/**
 * Format a contract input row value into an expression string suitable for inputBindings.
 */
export function formatContractBinding(rawValue, mode = 'expression', varType = 'string') {
  const rawStr = rawValue === null || rawValue === undefined ? '' : String(rawValue);
  if (mode !== 'fixed') {
    return rawStr.trim();
  }
  if (rawStr === '') return '';

  const type = String(varType || 'string').toLowerCase();
  if (type === 'string') {
    return JSON.stringify(rawStr);
  }
  const trimmed = rawStr.trim();
  if (!trimmed) return '';
  if (type === 'bool') {
    const lower = trimmed.toLowerCase();
    return (lower === 'true' || lower === '1') ? 'true' : 'false';
  }
  if (type === 'int') {
    const n = Number.parseInt(trimmed, 10);
    return Number.isFinite(n) ? String(n) : trimmed;
  }
  if (type === 'float') {
    const n = Number.parseFloat(trimmed);
    return Number.isFinite(n) ? String(n) : trimmed;
  }
  return trimmed;
}

/**
 * Format a workflow-scoped breakpoint key ("workflowId:nodeId").
 */
export function formatScopedBreakpoint(workflowId, nodeId) {
  const wf = String(workflowId ?? '').trim();
  const nid = String(nodeId ?? '').trim();
  if (!nid) return '';
  return wf ? `${wf}:${nid}` : nid;
}

/**
 * Returns true if `breakpoints` (Set or Array) enables a breakpoint on `(workflowId, nodeId)`.
 * Bare `nodeId` entries match only when `isRootWorkflow` is true (preserving Depth 0 compatibility).
 */
export function hasScopedBreakpoint(breakpoints, workflowId, nodeId, isRootWorkflow = false) {
  if (!breakpoints || !nodeId) return false;
  const has = (key) => (breakpoints instanceof Set ? breakpoints.has(key) : Array.isArray(breakpoints) && breakpoints.includes(key));
  const scoped = formatScopedBreakpoint(workflowId, nodeId);
  if (scoped && has(scoped)) return true;
  return Boolean(isRootWorkflow) && has(nodeId);
}

/**
 * Toggles a workflow-scoped breakpoint in `breakpoints`, returning `{ enabled, breakpoints }`
 * (normalized sorted array of strings, removing any redundant legacy bare `nodeId` entry).
 */
export function toggleScopedBreakpoint(breakpoints, workflowId, nodeId, isRootWorkflow = false) {
  const next = new Set(breakpoints instanceof Set ? breakpoints : (Array.isArray(breakpoints) ? breakpoints : []));
  const scoped = formatScopedBreakpoint(workflowId, nodeId);
  const wasEnabled = hasScopedBreakpoint(next, workflowId, nodeId, isRootWorkflow);
  if (wasEnabled) {
    if (scoped) next.delete(scoped);
    if (isRootWorkflow) next.delete(nodeId);
  } else {
    if (scoped) next.add(scoped);
    if (isRootWorkflow) next.delete(nodeId);
  }
  return {
    enabled: !wasEnabled,
    breakpoints: Array.from(next).sort()
  };
}

/**
 * Resolve the effective per-frame RunSnapshot view (nodePins, lastEdgeId, activeNodeId, variables)
 * for `viewedWorkflowId` given `runSnapshot` and an optional user-selected `selectedFrameIndex`.
 */
export function resolveDebugFrameState(runSnapshot, viewedWorkflowId, selectedFrameIndex = null) {
  const empty = {
    callStack: [],
    activeFrame: null,
    activeFrameIndex: -1,
    frame: null,
    frameIndex: -1,
    isLiveFrame: false,
    isViewingActive: false,
    nodePins: {},
    lastEdgeId: null,
    activeNodeId: null,
    variables: {}
  };
  if (!runSnapshot || typeof runSnapshot !== 'object') return empty;

  const status = String(runSnapshot.status || 'idle').toLowerCase();
  const isActiveRun = status === 'running' || status === 'paused';
  const callStack = Array.isArray(runSnapshot.callStack) ? runSnapshot.callStack : [];
  const activeFrameIndex = callStack.length > 0 ? callStack.length - 1 : -1;
  const activeFrame = activeFrameIndex >= 0 ? callStack[activeFrameIndex] : null;

  let frame = null;
  let frameIndex = -1;
  if (viewedWorkflowId && callStack.length > 0) {
    if (
      typeof selectedFrameIndex === 'number' &&
      Number.isInteger(selectedFrameIndex) &&
      selectedFrameIndex >= 0 &&
      selectedFrameIndex < callStack.length &&
      callStack[selectedFrameIndex] &&
      callStack[selectedFrameIndex].workflowId === viewedWorkflowId
    ) {
      frameIndex = selectedFrameIndex;
      frame = callStack[selectedFrameIndex];
    } else {
      for (let i = callStack.length - 1; i >= 0; i--) {
        if (callStack[i] && callStack[i].workflowId === viewedWorkflowId) {
          frameIndex = i;
          frame = callStack[i];
          break;
        }
      }
    }
  }

  const matchesRoot = Boolean(viewedWorkflowId && runSnapshot.workflowId === viewedWorkflowId);
  const nodePins = (frame && frame.nodePins && typeof frame.nodePins === 'object')
    ? frame.nodePins
    : (matchesRoot && runSnapshot.nodePins && typeof runSnapshot.nodePins === 'object' ? runSnapshot.nodePins : {});
  const lastEdgeId = frame
    ? (frame.lastEdgeId || null)
    : (matchesRoot ? (runSnapshot.lastEdgeId || null) : null);
  const activeNodeId = frame
    ? (frame.activeNodeId || null)
    : (matchesRoot ? (runSnapshot.activeNodeId || null) : null);
  const variables = (frame && frame.variables && typeof frame.variables === 'object')
    ? frame.variables
    : (matchesRoot && runSnapshot.variables && typeof runSnapshot.variables === 'object' ? runSnapshot.variables : {});

  return {
    callStack,
    activeFrame,
    activeFrameIndex,
    frame,
    frameIndex,
    isLiveFrame: isActiveRun && Boolean(frame || matchesRoot),
    isViewingActive: Boolean(frame && frameIndex === activeFrameIndex) || (!frame && matchesRoot && activeFrameIndex <= 0),
    nodePins,
    lastEdgeId,
    activeNodeId,
    variables
  };
}

function normalizeOffset(offset) {
  if (typeof offset === 'number' && Number.isFinite(offset)) {
    return { x: Math.round(offset), y: Math.round(offset) };
  }
  const dx = offset && Number.isFinite(offset.x) ? Math.round(offset.x) : 40;
  const dy = offset && Number.isFinite(offset.y) ? Math.round(offset.y) : 40;
  return { x: dx, y: dy };
}

function defaultMeasureNode(node) {
  const isStart = node && node.type === 'core.start';
  const w = Number.isFinite(node && node.width) && node.width > 0
    ? node.width
    : (isStart ? DEFAULT_START_WIDTH : DEFAULT_NODE_WIDTH);
  const h = Number.isFinite(node && node.height) && node.height > 0
    ? node.height
    : (isStart ? DEFAULT_START_HEIGHT : DEFAULT_NODE_HEIGHT);
  return { w, h };
}

/**
 * Convert a free-form workflow name into a valid safe ID matching `^[a-zA-Z0-9_-]{1,64}$`.
 */
export function computeToggleMuteTarget(workflow, nodeIds) {
  const nodes = (workflow && Array.isArray(workflow.nodes)) ? workflow.nodes : [];
  const idSet = toIdSet(nodeIds);
  const eligibleIds = [];
  let anyEnabled = false;

  for (const node of nodes) {
    if (!idSet.has(node.id) || node.type === 'core.start') continue;
    eligibleIds.push(node.id);
    if (!node.disabled) anyEnabled = true;
  }

  return {
    eligibleIds,
    nextDisabled: eligibleIds.length > 0 ? anyEnabled : false
  };
}

export function slugifyWorkflowId(name, fallbackTimestamp = null) {
  const slug = String(name || '')
    .toLowerCase()
    .replace(/[^a-z0-9_-]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 64);
  if (slug) return slug;
  const stamp = Number.isFinite(fallbackTimestamp) ? Math.trunc(fallbackTimestamp) : Date.now();
  return `wf-${stamp}`;
}

/**
 * Normalize an FFXIV item ID (stripping >= 1,000,000 HQ offset, dropping <= 0 or invalid values).
 */
export function normalizeItemId(raw) {
  const num = typeof raw === 'number' ? raw : Number(String(raw ?? '').trim());
  if (!Number.isFinite(num) || num <= 0) return 0;
  const intId = Math.trunc(num);
  if (intId <= 0 || intId > 0xffffffff) return 0;
  return intId >= HQ_ITEM_ID_OFFSET ? intId % HQ_ITEM_ID_OFFSET : intId;
}

/**
 * Normalize, deduplicate, and cap a list of pinned watched item IDs.
 */
export function normalizeWatchedItemIds(ids, maxCount = MAX_WATCHED_ITEMS) {
  if (!Array.isArray(ids) || maxCount <= 0) return [];
  const seen = new Set();
  const out = [];
  for (const raw of ids) {
    const id = normalizeItemId(raw);
    if (id === 0 || seen.has(id)) continue;
    seen.add(id);
    out.push(id);
    if (out.length >= maxCount) break;
  }
  return out;
}

/**
 * Pure helper to pin or unpin an item ID in a normalized watched item list.
 */
export function togglePinnedItemId(currentIds, rawItemId, shouldPin, maxCount = MAX_WATCHED_ITEMS) {
  const list = normalizeWatchedItemIds(currentIds, maxCount);
  const id = normalizeItemId(rawItemId);
  if (id === 0) return list;
  if (shouldPin) {
    if (list.includes(id) || list.length >= maxCount) return list;
    return [...list, id];
  }
  return list.filter((x) => x !== id);
}

export function normalizeStuckWatchdogThreshold(value) {
  const n = Number(value);
  if (!Number.isFinite(n)) return 0;
  const truncated = Math.trunc(n);
  if (truncated <= 0) return 0;
  return Math.min(MAX_STUCK_WATCHDOG_THRESHOLD, Math.max(MIN_STUCK_WATCHDOG_THRESHOLD, truncated));
}

export const VALID_LANGUAGES = Object.freeze(['auto', 'en', 'zh-TW', 'zh-CN', 'ja']);

/**
 * Normalize a user UI language setting into one of: 'auto', 'en', 'zh-TW', 'zh-CN', 'ja'.
 */
export function normalizeLanguageSetting(raw) {
  if (raw === null || raw === undefined) return 'auto';
  const clean = String(raw).trim().replace(/_/g, '-').toLowerCase();
  if (!clean || clean === 'auto') return 'auto';
  if (clean === 'en' || clean === 'en-us' || clean === 'en-gb') return 'en';
  if (clean === 'zh-tw' || clean === 'zh-hant' || clean === 'zh-hk' || clean === 'zh-mo') return 'zh-TW';
  if (clean === 'zh-cn' || clean === 'zh-hans' || clean === 'zh-sg') return 'zh-CN';
  if (clean === 'ja' || clean === 'ja-jp' || clean === 'japanese') return 'ja';
  return 'auto';
}

/**
 * Pure zero-DOM translation formatter for Web Studio.
 * Falls back to `fallback` (when provided) or the raw `key`, never throwing on missing params.
 */
export function formatI18n(dict, key, params = null, fallback = null) {
  const safeKey = key === null || key === undefined ? '' : String(key);
  let template = (dict && typeof dict === 'object' && typeof dict[safeKey] === 'string' && dict[safeKey].length > 0)
    ? dict[safeKey]
    : (typeof fallback === 'string' && fallback.length > 0 ? fallback : safeKey);

  if (params === null || params === undefined) return template;

  if (Array.isArray(params)) {
    return template.replace(/\{(\d+)\}/g, (match, idx) => {
      const i = Number(idx);
      return i >= 0 && i < params.length && params[i] !== null && params[i] !== undefined
        ? String(params[i])
        : match;
    });
  }

  if (typeof params === 'object') {
    return template.replace(/\{([a-zA-Z0-9_]+)\}/g, (match, name) => {
      if (Object.prototype.hasOwnProperty.call(params, name) && params[name] !== null && params[name] !== undefined) {
        return String(params[name]);
      }
      return match;
    });
  }

  return template;
}

/**
 * Pure zero-DOM node display name translator.
 * Resolves `node.<typeId>.name` from the active i18n dictionary, falling back cleanly
 * to the node schema's English `fallbackDisplayName` (for untranslated Tier 1 `pack.*` or Tier 3 `ext.*` nodes).
 */
export function formatNodeLabel(dict, typeId, fallbackDisplayName = '') {
  const fallback = (typeof fallbackDisplayName === 'string' && fallbackDisplayName.trim().length > 0)
    ? fallbackDisplayName
    : (typeId === null || typeId === undefined ? '' : String(typeId));
  if (!typeId || typeof typeId !== 'string') return fallback;
  const key = `node.${typeId}.name`;
  if (dict && typeof dict === 'object' && typeof dict[key] === 'string' && dict[key].trim().length > 0) {
    return dict[key];
  }
  return fallback;
}

/**
 * Normalize plugin & studio settings received from server or user drafts.
 */
export function normalizeSettings(raw = {}, base = DEFAULT_STUDIO_SETTINGS) {
  const merged = { ...base, ...(raw && typeof raw === 'object' ? raw : {}) };
  const port = Number.isFinite(Number(merged.webServerPort))
    ? Math.min(65535, Math.max(1024, Math.trunc(Number(merged.webServerPort))))
    : base.webServerPort;
  const timeout = Number.isFinite(Number(merged.defaultNodeTimeoutMs))
    ? Math.min(300000, Math.max(0, Math.trunc(Number(merged.defaultNodeTimeoutMs))))
    : base.defaultNodeTimeoutMs;
  const retries = Number.isFinite(Number(merged.defaultMaxRetries))
    ? Math.min(20, Math.max(0, Math.trunc(Number(merged.defaultMaxRetries))))
    : base.defaultMaxRetries;
  const stuckWatchdogThreshold = normalizeStuckWatchdogThreshold(merged.stuckWatchdogThreshold);
  const theme = String(merged.theme || '').toLowerCase() === 'light' ? 'light' : 'dark';
  const language = normalizeLanguageSetting(merged.language);
  const rawStyle = String(merged.defaultEdgeStyle || '').toLowerCase();
  const defaultEdgeStyle = VALID_ROUTINGS.has(rawStyle) ? rawStyle : 'bezier';
  const rawWheelMode = String(merged.canvasWheelMode || '').trim().toLowerCase();
  const canvasWheelMode = VALID_WHEEL_MODES.has(rawWheelMode) ? rawWheelMode : 'zoom';
  const rawLog = String(merged.logLevel || '').toUpperCase();
  const logLevel = rawLog === 'DEBUG' || rawLog === 'WARN' ? rawLog : 'INFO';
  const watchedItemIds = normalizeWatchedItemIds(merged.watchedItemIds);
  const rawMaxHistory = Number(merged.maxExecutionHistoryRecords);
  const maxExecutionHistoryRecords = Number.isFinite(rawMaxHistory) && rawMaxHistory > 0
    ? Math.min(1000, Math.max(10, Math.trunc(rawMaxHistory)))
    : base.maxExecutionHistoryRecords;
  const rawMaxLogs = Number(merged.maxLogsPerRunRecord);
  const maxLogsPerRunRecord = Number.isFinite(rawMaxLogs) && rawMaxLogs > 0
    ? Math.min(2000, Math.max(50, Math.trunc(rawMaxLogs)))
    : base.maxLogsPerRunRecord;

  return {
    webServerPort: port,
    autoStartWebServer: Boolean(merged.autoStartWebServer),
    abortOnLogout: Boolean(merged.abortOnLogout),
    pauseOnDeath: Boolean(merged.pauseOnDeath),
    pauseOnZoneChange: Boolean(merged.pauseOnZoneChange),
    pauseOnCutscene: Boolean(merged.pauseOnCutscene),
    pauseOnDutyPop: Boolean(merged.pauseOnDutyPop),
    pauseOnTell: Boolean(merged.pauseOnTell),
    pauseOnGmChat: Boolean(merged.pauseOnGmChat),
    stuckWatchdogThreshold,
    showMiniHudWhenRunning: Boolean(merged.showMiniHudWhenRunning),
    emergencyStopHotkey: String(merged.emergencyStopHotkey || 'Ctrl+Shift+Backspace'),
    defaultNodeTimeoutMs: timeout,
    defaultMaxRetries: retries,
    theme,
    language,
    defaultEdgeStyle,
    floatLoopEdgesAboveNodes: Boolean(merged.floatLoopEdgesAboveNodes),
    showEdgeArrows: Boolean(merged.showEdgeArrows),
    snapToGrid: Boolean(merged.snapToGrid),
    autoFitOnOpen: Boolean(merged.autoFitOnOpen),
    showMinimap: merged.showMinimap !== undefined ? Boolean(merged.showMinimap) : Boolean(base.showMinimap),
    canvasWheelMode,
    logLevel,
    sessionLogPath: String(merged.sessionLogPath || ''),
    watchedItemIds,
    persistExecutionHistory: merged.persistExecutionHistory !== undefined ? Boolean(merged.persistExecutionHistory) : Boolean(base.persistExecutionHistory),
    maxExecutionHistoryRecords,
    maxLogsPerRunRecord,
    triggersArmed: merged.triggersArmed !== undefined ? Boolean(merged.triggersArmed) : Boolean(base.triggersArmed),
    disarmTriggersOnEmergencyStop: merged.disarmTriggersOnEmergencyStop !== undefined
      ? Boolean(merged.disarmTriggersOnEmergencyStop)
      : Boolean(base.disarmTriggersOnEmergencyStop)
  };
}

export const VALID_TRIGGER_KINDS = ['gameState', 'interval', 'chat', 'hotkey'];
export const VALID_CONFLICT_POLICIES = ['skip', 'queueOne', 'preempt'];

/**
 * Normalize a workflow trigger definition into canonical camelCase JSON form.
 */
export function normalizeTrigger(raw = {}, fallbackIndex = 1) {
  const src = raw && typeof raw === 'object' ? raw : {};
  const rawKind = String(src.kind || 'gameState').trim();
  const kind = VALID_TRIGGER_KINDS.find((k) => k.toLowerCase() === rawKind.toLowerCase()) || 'gameState';
  const rawPolicy = String(src.conflictPolicy || 'skip').trim();
  const conflictPolicy = VALID_CONFLICT_POLICIES.find((p) => p.toLowerCase() === rawPolicy.toLowerCase()) || 'skip';
  const id = typeof src.id === 'string' && /^[a-zA-Z0-9_-]{1,64}$/.test(src.id.trim())
    ? src.id.trim()
    : `trig_${fallbackIndex}`;

  const clampInt = (v, min, max, fallback) => {
    const n = Number(v);
    if (!Number.isFinite(n)) return fallback;
    return Math.min(max, Math.max(min, Math.trunc(n)));
  };

  const out = {
    id,
    kind,
    enabled: src.enabled !== undefined ? Boolean(src.enabled) : true,
    cooldownMs: clampInt(src.cooldownMs, 500, 3_600_000, 5_000),
    conflictPolicy
  };

  if (typeof src.label === 'string' && src.label.trim() !== '') out.label = src.label.trim();

  if (kind === 'gameState') {
    out.condition = typeof src.condition === 'string' ? src.condition : '';
    out.pollIntervalMs = clampInt(src.pollIntervalMs, 50, 60_000, 250);
    out.holdMs = clampInt(src.holdMs, 0, 60_000, 250);
  } else if (kind === 'interval') {
    out.intervalMs = clampInt(src.intervalMs, 1000, 86_400_000, 60_000);
    out.onlyWhenIdle = src.onlyWhenIdle !== undefined ? Boolean(src.onlyWhenIdle) : true;
    if (typeof src.condition === 'string' && src.condition.trim() !== '') out.condition = src.condition.trim();
  } else if (kind === 'chat') {
    out.chatPattern = typeof src.chatPattern === 'string' ? src.chatPattern : '';
    if (Array.isArray(src.chatTypes) && src.chatTypes.length > 0) {
      out.chatTypes = src.chatTypes.map((s) => String(s).trim()).filter(Boolean);
    }
    if (typeof src.senderFilter === 'string' && src.senderFilter.trim() !== '') {
      out.senderFilter = src.senderFilter.trim();
    }
  } else if (kind === 'hotkey') {
    out.hotkey = typeof src.hotkey === 'string' ? src.hotkey.trim() : '';
  }

  if (src.variableOverrides && typeof src.variableOverrides === 'object' && !Array.isArray(src.variableOverrides)) {
    const ov = deepClone(src.variableOverrides);
    if (Object.keys(ov).length > 0) out.variableOverrides = ov;
  }

  return out;
}

/**
 * Pure client-side validation for hotkey chords matching Core TriggerHotkeyParser rules.
 */
export function validateTriggerHotkey(raw) {
  const text = String(raw || '').trim();
  if (!text) return { ok: false, reserved: false, error: 'Hotkey cannot be empty.' };
  const parts = text.split('+').map((p) => p.trim()).filter(Boolean);
  let ctrl = false;
  let alt = false;
  let shift = false;
  let key = null;
  for (const p of parts) {
    const u = p.toUpperCase();
    if (u === 'CTRL' || u === 'CONTROL') ctrl = true;
    else if (u === 'ALT') alt = true;
    else if (u === 'SHIFT') shift = true;
    else if (key !== null) return { ok: false, reserved: false, error: `Multiple keys in '${text}'.` };
    else key = u;
  }
  if (!key) return { ok: false, reserved: false, error: 'Hotkey must include a non-modifier key.' };
  const isFunc = /^F([1-9]|1[0-2])$/.test(key);
  const isBack = key === 'BACK' || key === 'BACKSPACE';
  if (ctrl && shift && !alt && isBack) {
    return { ok: false, reserved: true, error: 'Ctrl+Shift+Backspace is reserved for Emergency Stop.' };
  }
  if (!isFunc && !ctrl && !alt && !shift) {
    return { ok: false, reserved: false, error: 'Non-function keys require Ctrl, Alt, or Shift.' };
  }
  return { ok: true, reserved: false, error: null };
}

/**
 * Format a duration in milliseconds into a compact human-readable string.
 */
export function formatDurationMs(ms) {
  const n = Number(ms);
  if (!Number.isFinite(n) || n <= 0) return '0 ms';
  if (n < 1000) return `${Math.round(n)} ms`;
  if (n < 60_000) {
    const secs = n / 1000;
    return `${secs < 10 ? secs.toFixed(2) : secs.toFixed(1)} s`;
  }
  const totalSec = Math.floor(n / 1000);
  const mins = Math.floor(totalSec / 60);
  const remSec = totalSec % 60;
  if (mins < 60) return `${mins}m ${remSec}s`;
  const hrs = Math.floor(mins / 60);
  const remMin = mins % 60;
  return `${hrs}h ${remMin}m`;
}

/**
 * Compute execution status counts for the Executions page stat strip.
 */
export function computeExecutionStats(runs = []) {
  const stats = { total: 0, completed: 0, faulted: 0, aborted: 0 };
  if (!Array.isArray(runs)) return stats;
  for (const run of runs) {
    if (!run || typeof run !== 'object') continue;
    stats.total++;
    const st = String(run.status || '').toLowerCase();
    if (st === 'completed') stats.completed++;
    else if (st === 'faulted') stats.faulted++;
    else if (st === 'aborted') stats.aborted++;
  }
  return stats;
}

/**
 * Filter and sort execution summaries newest-first by status, workflowId, and search query.
 */
export function filterAndSortExecutions(runs = [], { search = '', status = 'all', workflowId = '' } = {}) {
  if (!Array.isArray(runs) || runs.length === 0) return [];
  const q = String(search || '').trim().toLowerCase();
  const stFilter = String(status || 'all').trim().toLowerCase();
  const wfFilter = String(workflowId || '').trim();

  const filtered = runs.filter((run) => {
    if (!run || typeof run !== 'object') return false;
    if (wfFilter && String(run.workflowId || '') !== wfFilter) return false;
    if (stFilter && stFilter !== 'all' && String(run.status || '').toLowerCase() !== stFilter) return false;
    if (q) {
      const hay = [
        run.runId,
        run.workflowId,
        run.workflowName,
        run.statusReason,
        run.errorCode,
        run.failedNodeId,
        run.triggerSource
      ].filter(Boolean).join(' ').toLowerCase();
      if (!hay.includes(q)) return false;
    }
    return true;
  });

  filtered.sort((a, b) => {
    const ta = Date.parse(a.startedAtUtc || a.finishedAtUtc || '') || 0;
    const tb = Date.parse(b.startedAtUtc || b.finishedAtUtc || '') || 0;
    if (tb !== ta) return tb - ta;
    const fa = Date.parse(a.finishedAtUtc || '') || 0;
    const fb = Date.parse(b.finishedAtUtc || '') || 0;
    return fb - fa;
  });

  return filtered;
}

/**
 * Escape regex metacharacters while preserving CJK / Unicode characters verbatim.
 */
export function escapeRegexPattern(text) {
  if (text === null || text === undefined) return '';
  return String(text).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/**
 * Normalize a client locale key for game.selectMenu `localePatterns` without cross-mixing zh-TW and zh-CN.
 */
export function normalizeLocaleKey(raw) {
  if (raw === null || raw === undefined) return '';
  const clean = String(raw).trim().replace(/_/g, '-');
  if (!clean) return '';
  switch (clean.toLowerCase()) {
    case 'en':
    case 'en-us':
    case 'en-gb':
    case 'english':
      return 'en';
    case 'ja':
    case 'ja-jp':
    case 'japanese':
      return 'ja';
    case 'de':
    case 'de-de':
    case 'german':
      return 'de';
    case 'fr':
    case 'fr-fr':
    case 'french':
      return 'fr';
    case 'zh-tw':
    case 'zh-hant':
    case 'zh-hk':
    case 'zh-mo':
    case 'chinesetraditional':
      return 'zh-TW';
    case 'zh-cn':
    case 'zh-hans':
    case 'zh-sg':
    case 'chinesesimplified':
      return 'zh-CN';
    default:
      return clean;
  }
}

/**
 * Parse game.selectMenu `localePatterns` from either JSON object map or newline-delimited `lang=pattern` lines.
 */
export function parseLocalePatterns(raw) {
  const map = {};
  if (typeof raw !== 'string' || !raw.trim()) return map;
  const trimmed = raw.trim();
  if (trimmed.startsWith('{') && trimmed.endsWith('}')) {
    try {
      const parsed = JSON.parse(trimmed);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        for (const [k, v] of Object.entries(parsed)) {
          const nk = normalizeLocaleKey(k);
          const nv = v === null || v === undefined ? '' : String(v).trim();
          if (nk && nv) map[nk] = nv;
        }
        return map;
      }
    } catch {
      // Fall through to newline parser if not valid JSON.
    }
  }

  for (const rawLine of trimmed.split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq <= 0 || eq >= line.length - 1) continue;
    const nk = normalizeLocaleKey(line.slice(0, eq));
    const nv = line.slice(eq + 1).trim();
    if (nk && nv) map[nk] = nv;
  }
  return map;
}

/**
 * Upsert a locale pattern entry inside a `localePatterns` string (preserving existing entries for other locales).
 */
export function upsertLocalePattern(existingRaw, locale, pattern) {
  const normLocale = normalizeLocaleKey(locale);
  const cleanPattern = pattern === null || pattern === undefined ? '' : String(pattern).trim();
  const base = existingRaw === null || existingRaw === undefined ? '' : String(existingRaw);
  if (!normLocale || !cleanPattern) return base;

  const trimmed = base.trim();
  if (trimmed.startsWith('{') && trimmed.endsWith('}')) {
    try {
      const parsed = JSON.parse(trimmed);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        const next = {};
        for (const [k, v] of Object.entries(parsed)) {
          const nk = normalizeLocaleKey(k);
          const nv = v === null || v === undefined ? '' : String(v).trim();
          if (nk && nv) next[nk] = nv;
        }
        next[normLocale] = cleanPattern;
        return JSON.stringify(next);
      }
    } catch {
      // Fall through to newline format.
    }
  }

  const lines = [];
  let updated = false;
  if (trimmed.length > 0) {
    for (const rawLine of trimmed.split(/\r?\n/)) {
      const line = rawLine.trim();
      if (!line) continue;
      if (!line.startsWith('#')) {
        const eq = line.indexOf('=');
        if (eq > 0 && normalizeLocaleKey(line.slice(0, eq)).toLowerCase() === normLocale.toLowerCase()) {
          if (!updated) {
            lines.push(`${normLocale}=${cleanPattern}`);
            updated = true;
          }
          continue;
        }
      }
      lines.push(line);
    }
  }

  if (!updated) lines.push(`${normLocale}=${cleanPattern}`);
  return lines.join('\n');
}

/**
 * Coerce a raw Inspector input value according to schema fieldType while
 * preserving `{{ ... }}` expression templates untouched.
 */
export function parseConfigValue(raw, fieldType) {
  if (fieldType === 'code') {
    return typeof raw === 'string' ? raw : (raw === null || raw === undefined ? '' : String(raw));
  }

  if (typeof raw === 'string' && raw.includes('{{')) {
    return raw;
  }

  if (fieldType === 'bool') {
    if (typeof raw === 'boolean') return raw;
    if (typeof raw === 'string') {
      const lowered = raw.trim().toLowerCase();
      if (lowered === 'true') return true;
      if (lowered === 'false') return false;
    }
    return raw;
  }

  if (fieldType === 'int' || fieldType === 'itemPicker' || fieldType === 'npcPicker' || fieldType === 'levePicker') {
    if (typeof raw === 'number' && Number.isFinite(raw)) {
      return Math.trunc(raw);
    }
    if (typeof raw === 'string' && raw.trim() !== '') {
      const n = Number(raw);
      return Number.isFinite(n) ? Math.trunc(n) : raw;
    }
    return raw;
  }

  if (fieldType === 'float') {
    if (typeof raw === 'number' && Number.isFinite(raw)) {
      return raw;
    }
    if (typeof raw === 'string' && raw.trim() !== '') {
      const n = Number(raw);
      return Number.isFinite(n) ? n : raw;
    }
    return raw;
  }

  return raw;
}

/**
 * Infer input and output port lists for an unknown ("Ghost") node from incident
 * edges while keeping fallback `exec.in` / `exec.out` ports when none exist.
 */
export function inferGhostPorts(node, edges = []) {
  if (!node || typeof node.id !== 'string') {
    return {
      execInputs: [{ id: 'exec.in', label: 'In' }],
      execOutputs: [{ id: 'exec.out', label: 'Out' }]
    };
  }

  const inIds = [];
  const inSeen = new Set();
  const outIds = [];
  const outSeen = new Set();

  for (const edge of Array.isArray(edges) ? edges : []) {
    if (!edge) continue;
    if (edge.toNode === node.id && typeof edge.toPort === 'string' && edge.toPort.length > 0 && !inSeen.has(edge.toPort)) {
      inSeen.add(edge.toPort);
      inIds.push(edge.toPort);
    }
    if (edge.fromNode === node.id && typeof edge.fromPort === 'string' && edge.fromPort.length > 0 && !outSeen.has(edge.fromPort)) {
      outSeen.add(edge.fromPort);
      outIds.push(edge.fromPort);
    }
  }

  if (inIds.length === 0 && node.type !== 'core.start') {
    inIds.push('exec.in');
  }
  if (outIds.length === 0) {
    outIds.push('exec.out');
  }

  return {
    execInputs: inIds.map(id => ({ id, label: formatPortLabel(id) })),
    execOutputs: outIds.map(id => ({ id, label: formatPortLabel(id) }))
  };
}

/**
 * Compute pan `{ x, y }` and `zoom` to frame all workflow nodes comfortably
 * inside the given viewport dimensions.
 */
export function computeFitView(nodes, viewportWidth, viewportHeight, padding = 60, annotations = null) {
  const safePad = Number.isFinite(padding) && padding >= 0 ? padding : 60;
  const nodeList = Array.isArray(nodes) ? nodes : [];
  const annotList = Array.isArray(annotations) ? annotations : [];
  if (
    (nodeList.length === 0 && annotList.length === 0) ||
    !Number.isFinite(viewportWidth) ||
    !Number.isFinite(viewportHeight) ||
    viewportWidth <= 0 ||
    viewportHeight <= 0
  ) {
    return { x: Math.round(safePad), y: Math.round(safePad), zoom: 1 };
  }

  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;

  const includeRect = (x, y, w, h) => {
    if (x < minX) minX = x;
    if (y < minY) minY = y;
    if (x + w > maxX) maxX = x + w;
    if (y + h > maxY) maxY = y + h;
  };

  if (nodeList.length > 0) {
    for (const node of nodeList) {
      const pos = node && node.position ? node.position : { x: 0, y: 0 };
      const nx = Number.isFinite(pos.x) ? pos.x : 0;
      const ny = Number.isFinite(pos.y) ? pos.y : 0;
      const nw = Number.isFinite(node && node.width) && node.width > 0 ? node.width : 215;
      const nh = Number.isFinite(node && node.height) && node.height > 0 ? node.height : 110;
      includeRect(nx, ny, nw, nh);
    }

    // Include group frames only if doing so does not push zoom below MIN_ZOOM
    const availW = Math.max(1, viewportWidth - safePad * 2);
    const availH = Math.max(1, viewportHeight - safePad * 2);
    for (const ann of annotList) {
      if (!ann || ann.kind !== 'frame') continue;
      const pos = ann.position || { x: 0, y: 0 };
      const ax = Number.isFinite(pos.x) ? pos.x : 0;
      const ay = Number.isFinite(pos.y) ? pos.y : 0;
      const aw = Number.isFinite(ann.width) && ann.width > 0 ? ann.width : 240;
      const ah = Number.isFinite(ann.height) && ann.height > 0 ? ann.height : 140;
      const candMinX = Math.min(minX, ax);
      const candMinY = Math.min(minY, ay);
      const candMaxX = Math.max(maxX, ax + aw);
      const candMaxY = Math.max(maxY, ay + ah);
      const candZoom = Math.min(availW / Math.max(1, candMaxX - candMinX), availH / Math.max(1, candMaxY - candMinY));
      if (candZoom >= MIN_ZOOM) {
        minX = candMinX;
        minY = candMinY;
        maxX = candMaxX;
        maxY = candMaxY;
      }
    }
  } else {
    for (const ann of annotList) {
      if (!ann) continue;
      const pos = ann.position || { x: 0, y: 0 };
      const ax = Number.isFinite(pos.x) ? pos.x : 0;
      const ay = Number.isFinite(pos.y) ? pos.y : 0;
      const aw = Number.isFinite(ann.width) && ann.width > 0 ? ann.width : 240;
      const ah = Number.isFinite(ann.height) && ann.height > 0 ? ann.height : 140;
      includeRect(ax, ay, aw, ah);
    }
  }

  const graphW = Math.max(1, maxX - minX);
  const graphH = Math.max(1, maxY - minY);
  const availW = Math.max(1, viewportWidth - safePad * 2);
  const availH = Math.max(1, viewportHeight - safePad * 2);

  const rawZoom = Math.min(availW / graphW, availH / graphH, MAX_FIT_ZOOM);
  const clampedZoom = Math.max(MIN_ZOOM, Math.min(MAX_FIT_ZOOM, rawZoom));
  const zoom = Math.round(clampedZoom * 10000) / 10000;

  const x = Math.round((viewportWidth - graphW * zoom) / 2 - minX * zoom);
  const y = Math.round((viewportHeight - graphH * zoom) / 2 - minY * zoom);

  return { x, y, zoom };
}

/**
 * Return IDs of nodes whose visual center lies inside a Group Frame annotation.
 */
export function getNodesInsideFrame(frame, nodes, measureFn = defaultMeasureNode) {
  if (!frame || !Array.isArray(nodes) || nodes.length === 0) return [];
  const pos = frame.position && typeof frame.position === 'object' ? frame.position : { x: 0, y: 0 };
  const fx = Number.isFinite(pos.x) ? pos.x : 0;
  const fy = Number.isFinite(pos.y) ? pos.y : 0;
  const fw = Number.isFinite(frame.width) && frame.width > 0 ? frame.width : 240;
  const fh = Number.isFinite(frame.height) && frame.height > 0 ? frame.height : 140;
  const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;

  const inside = [];
  for (const node of nodes) {
    if (!node || typeof node.id !== 'string' || !node.position) continue;
    const nx = Number.isFinite(node.position.x) ? node.position.x : 0;
    const ny = Number.isFinite(node.position.y) ? node.position.y : 0;
    const dims = measure(node) || defaultMeasureNode(node);
    const nw = Number.isFinite(dims.w) && dims.w > 0 ? dims.w : DEFAULT_NODE_WIDTH;
    const nh = Number.isFinite(dims.h) && dims.h > 0 ? dims.h : DEFAULT_NODE_HEIGHT;
    const cx = nx + nw / 2;
    const cy = ny + nh / 2;
    if (cx >= fx && cx <= fx + fw && cy >= fy && cy <= fy + fh) {
      inside.push(node.id);
    }
  }
  return inside;
}

function scoreCommandPaletteMatch(query, primary, secondary = '') {
  const q = String(query || '').trim().toLowerCase();
  if (!q) return 1;
  const p = String(primary || '').toLowerCase();
  const s = String(secondary || '').toLowerCase();
  const combined = `${p} ${s}`;

  if (p === q) return 120;
  if (p.startsWith(q)) return 100;
  const pIdx = p.indexOf(q);
  if (pIdx !== -1) {
    const boundary = pIdx === 0 || /[\s._\-/(:]/.test(p[pIdx - 1]);
    return boundary ? 85 : 70;
  }
  const sIdx = s.indexOf(q);
  if (sIdx !== -1) return 55;

  // Multi-word token AND match
  const tokens = q.split(/\s+/).filter(Boolean);
  if (tokens.length > 1 && tokens.every(t => combined.includes(t))) {
    return 48;
  }

  // Fuzzy ordered subsequence match against primary or combined text
  let qi = 0;
  let consecutive = 0;
  let maxConsecutive = 0;
  for (let i = 0; i < combined.length && qi < q.length; i++) {
    if (combined[i] === q[qi]) {
      qi++;
      consecutive++;
      if (consecutive > maxConsecutive) maxConsecutive = consecutive;
    } else {
      consecutive = 0;
    }
  }
  if (qi === q.length) {
    return 15 + Math.min(25, maxConsecutive * 5);
  }
  return 0;
}

/**
 * Pure Ctrl+K command palette builder returning grouped, fuzzy-ranked items across
 * Jump to Node, Add Node, Actions, and Switch Workflow.
 */
export function buildCommandPaletteItems({
  view = 'editor',
  workflow = null,
  workflows = [],
  schemas = [],
  query = ''
} = {}) {
  const q = String(query || '').trim();
  const groups = [];

  // 1. Jump to Node (current graph labels, IDs, types, and parameter values)
  if (workflow && Array.isArray(workflow.nodes) && workflow.nodes.length > 0) {
    const nodeItems = [];
    for (const node of workflow.nodes) {
      if (!node || typeof node.id !== 'string') continue;
      const paramText = node.config && typeof node.config === 'object'
        ? Object.entries(node.config)
            .map(([k, v]) => `${k} ${v === null || v === undefined ? '' : (typeof v === 'object' ? JSON.stringify(v) : String(v))}`)
            .join(' ')
        : '';
      const title = (typeof node.label === 'string' && node.label.trim() !== '') ? node.label.trim() : node.type;
      const subtitle = `${node.id} · ${node.type}`;
      const score = scoreCommandPaletteMatch(q, title, `${subtitle} ${paramText}`);
      if (score > 0) {
        nodeItems.push({
          kind: 'jump-node',
          id: `jump:${node.id}`,
          nodeId: node.id,
          title,
          subtitle,
          score
        });
      }
    }
    if (nodeItems.length > 0) {
      nodeItems.sort((a, b) => (b.score - a.score) || a.title.localeCompare(b.title));
      groups.push({ id: 'nodes', title: 'Jump to Node', items: nodeItems });
    }
  }

  // 2. Add Node (dynamic catalog, excluding core.start)
  if (Array.isArray(schemas) && schemas.length > 0) {
    const addItems = [];
    for (const schema of schemas) {
      if (!schema || typeof schema.typeId !== 'string' || schema.typeId === 'core.start') continue;
      const title = schema.displayName || schema.typeId;
      const subtitle = `${schema.category || 'Custom'} · ${schema.typeId}`;
      const score = scoreCommandPaletteMatch(q, title, `${subtitle} ${schema.description || ''}`);
      if (score > 0) {
        addItems.push({
          kind: 'add-node',
          id: `add:${schema.typeId}`,
          typeId: schema.typeId,
          title,
          subtitle,
          category: schema.category || 'Custom',
          accentColor: schema.accentColor || null,
          score
        });
      }
    }
    if (addItems.length > 0) {
      addItems.sort((a, b) => (b.score - a.score) || a.title.localeCompare(b.title));
      groups.push({ id: 'add-node', title: 'Add Node', items: addItems });
    }
  }

  // 3. Actions
  const allActions = [
    { actionId: 'run', title: 'Run Workflow', subtitle: 'Start off-thread execution of the active workflow', shortcut: '', keywords: 'start play execute' },
    { actionId: 'pause-resume', title: 'Pause / Resume Workflow', subtitle: 'Pause or resume the active run', shortcut: '', keywords: 'continue break' },
    { actionId: 'step', title: 'Step Execution', subtitle: 'Execute one node step', shortcut: '', keywords: 'debug next' },
    { actionId: 'stop', title: 'Stop Workflow', subtitle: 'Emergency stop the active run', shortcut: '', keywords: 'abort cancel halt' },
    { actionId: 'save', title: 'Save Workflow', subtitle: 'Save active workflow and create rolling backup', shortcut: 'Ctrl+S', keywords: 'write persist' },
    { actionId: 'tidy', title: 'Tidy Layout', subtitle: 'Auto-arrange nodes without overlaps', shortcut: '', keywords: 'layout arrange format' },
    { actionId: 'fit', title: 'Fit View', subtitle: 'Center and fit graph inside viewport', shortcut: '', keywords: 'zoom center reset' },
    { actionId: 'add-note', title: 'Add Sticky Note', subtitle: 'Place a pure-metadata sticky note on the canvas', shortcut: '', keywords: 'annotation comment memo' },
    { actionId: 'add-frame', title: 'Add Group Frame', subtitle: 'Place a colored group frame around related nodes', shortcut: '', keywords: 'annotation section box group' },
    { actionId: 'toggle-minimap', title: 'Toggle Minimap', subtitle: 'Show or hide the bottom-right SVG minimap', shortcut: 'M', keywords: 'overview map wayfinding' },
    { actionId: 'settings', title: 'Open Settings', subtitle: 'Open Plugin & Studio Settings modal', shortcut: '', keywords: 'preferences config theme' }
  ];
  const actionItems = [];
  for (const act of allActions) {
    const score = scoreCommandPaletteMatch(q, act.title, `${act.subtitle} ${act.keywords}`);
    if (score > 0) {
      const editorBoost = view === 'editor' ? 2 : 0;
      actionItems.push({
        kind: 'action',
        id: `action:${act.actionId}`,
        actionId: act.actionId,
        title: act.title,
        subtitle: act.subtitle,
        shortcut: act.shortcut,
        score: score + editorBoost
      });
    }
  }
  if (actionItems.length > 0) {
    actionItems.sort((a, b) => (b.score - a.score) || a.title.localeCompare(b.title));
    groups.push({ id: 'actions', title: 'Actions', items: actionItems });
  }

  // 4. Switch Workflow
  if (Array.isArray(workflows) && workflows.length > 0) {
    const wfItems = [];
    for (const wf of workflows) {
      if (!wf || typeof wf.id !== 'string') continue;
      const title = wf.name || wf.id;
      const isCurrent = Boolean(workflow && workflow.id === wf.id);
      const subtitle = `${wf.id}${isCurrent ? ' · Current' : ''}`;
      const score = scoreCommandPaletteMatch(q, title, `${wf.id} ${wf.description || ''}`);
      if (score > 0) {
        wfItems.push({
          kind: 'switch-workflow',
          id: `wf:${wf.id}`,
          workflowId: wf.id,
          title,
          subtitle,
          isCurrent,
          score
        });
      }
    }
    if (wfItems.length > 0) {
      wfItems.sort((a, b) => (b.score - a.score) || a.title.localeCompare(b.title));
      groups.push({ id: 'workflows', title: 'Switch Workflow', items: wfItems });
    }
  }

  return {
    groups,
    items: groups.flatMap(g => g.items)
  };
}

/**
 * Pure projection math for the SVG minimap widget. Handles empty and extreme-coordinate
 * graphs safely with zero NaN or Infinity values.
 */
export function computeMinimapLayout(
  nodes,
  annotations,
  viewportRect,
  pan,
  zoom,
  minimapSize = { width: 196, height: 128 }
) {
  const mw = Number.isFinite(minimapSize && minimapSize.width) && minimapSize.width > 0 ? minimapSize.width : 196;
  const mh = Number.isFinite(minimapSize && minimapSize.height) && minimapSize.height > 0 ? minimapSize.height : 128;
  const pad = 8;
  const innerW = Math.max(1, mw - pad * 2);
  const innerH = Math.max(1, mh - pad * 2);

  const safeZoom = Number.isFinite(zoom) && zoom > 0 ? zoom : 1;
  const px = pan && Number.isFinite(pan.x) ? pan.x : 0;
  const py = pan && Number.isFinite(pan.y) ? pan.y : 0;
  const vwPx = viewportRect && Number.isFinite(viewportRect.width) && viewportRect.width > 0 ? viewportRect.width : 800;
  const vhPx = viewportRect && Number.isFinite(viewportRect.height) && viewportRect.height > 0 ? viewportRect.height : 600;

  const vpWorldX = -px / safeZoom;
  const vpWorldY = -py / safeZoom;
  const vpWorldW = vwPx / safeZoom;
  const vpWorldH = vhPx / safeZoom;

  let minX = vpWorldX;
  let minY = vpWorldY;
  let maxX = vpWorldX + vpWorldW;
  let maxY = vpWorldY + vpWorldH;

  const rawNodes = [];
  for (const node of Array.isArray(nodes) ? nodes : []) {
    if (!node || typeof node.id !== 'string') continue;
    const pos = node.position && typeof node.position === 'object' ? node.position : { x: 0, y: 0 };
    const nx = Number.isFinite(pos.x) ? pos.x : 0;
    const ny = Number.isFinite(pos.y) ? pos.y : 0;
    const nw = Number.isFinite(node.width) && node.width > 0
      ? node.width
      : (node.type === 'core.start' ? DEFAULT_START_WIDTH : DEFAULT_NODE_WIDTH);
    const nh = Number.isFinite(node.height) && node.height > 0
      ? node.height
      : (node.type === 'core.start' ? DEFAULT_START_HEIGHT : DEFAULT_NODE_HEIGHT);
    rawNodes.push({ id: node.id, type: node.type, x: nx, y: ny, w: nw, h: nh });
    if (nx < minX) minX = nx;
    if (ny < minY) minY = ny;
    if (nx + nw > maxX) maxX = nx + nw;
    if (ny + nh > maxY) maxY = ny + nh;
  }

  const rawFrames = [];
  for (const ann of Array.isArray(annotations) ? annotations : []) {
    if (!ann || typeof ann.id !== 'string') continue;
    const pos = ann.position && typeof ann.position === 'object' ? ann.position : { x: 0, y: 0 };
    const ax = Number.isFinite(pos.x) ? pos.x : 0;
    const ay = Number.isFinite(pos.y) ? pos.y : 0;
    const aw = Number.isFinite(ann.width) && ann.width > 0 ? ann.width : 240;
    const ah = Number.isFinite(ann.height) && ann.height > 0 ? ann.height : 140;
    rawFrames.push({ id: ann.id, kind: ann.kind || 'note', color: ann.color || 'amber', x: ax, y: ay, w: aw, h: ah });
    if (ax < minX) minX = ax;
    if (ay < minY) minY = ay;
    if (ax + aw > maxX) maxX = ax + aw;
    if (ay + ah > maxY) maxY = ay + ah;
  }

  const worldPad = 80;
  minX -= worldPad;
  minY -= worldPad;
  maxX += worldPad;
  maxY += worldPad;

  const worldW = Math.max(1, maxX - minX);
  const worldH = Math.max(1, maxY - minY);
  const rawScale = Math.min(innerW / worldW, innerH / worldH);
  const scale = Number.isFinite(rawScale) && rawScale > 0 ? rawScale : 1e-6;

  const contentW = worldW * scale;
  const contentH = worldH * scale;
  const offsetX = pad + (innerW - contentW) / 2;
  const offsetY = pad + (innerH - contentH) / 2;

  const projX = (wx) => offsetX + (wx - minX) * scale;
  const projY = (wy) => offsetY + (wy - minY) * scale;

  const nodeRects = rawNodes.map(n => ({
    id: n.id,
    type: n.type,
    x: projX(n.x),
    y: projY(n.y),
    width: Math.max(3, n.w * scale),
    height: Math.max(2.5, n.h * scale)
  }));

  const frameRects = rawFrames.map(f => ({
    id: f.id,
    kind: f.kind,
    color: f.color,
    x: projX(f.x),
    y: projY(f.y),
    width: Math.max(4, f.w * scale),
    height: Math.max(3, f.h * scale)
  }));

  const vpRect = {
    x: projX(vpWorldX),
    y: projY(vpWorldY),
    width: Math.max(8, vpWorldW * scale),
    height: Math.max(6, vpWorldH * scale)
  };

  return {
    scale,
    minX,
    minY,
    offsetX,
    offsetY,
    width: mw,
    height: mh,
    nodeRects,
    frameRects,
    viewportRect: vpRect
  };
}

/**
 * Convert a click/drag point `(mx, my)` inside the SVG minimap into canvas pan `{ x, y }`
 * centering that world point in the viewport.
 */
export function minimapPointToPan(mx, my, layout, viewportRect, zoom) {
  const safeZoom = Number.isFinite(zoom) && zoom > 0 ? zoom : 1;
  const vw = viewportRect && Number.isFinite(viewportRect.width) && viewportRect.width > 0 ? viewportRect.width : 800;
  const vh = viewportRect && Number.isFinite(viewportRect.height) && viewportRect.height > 0 ? viewportRect.height : 600;
  if (!layout || !Number.isFinite(layout.scale) || layout.scale <= 0) {
    return { x: 0, y: 0 };
  }
  const safeMx = Number.isFinite(mx) ? mx : layout.offsetX;
  const safeMy = Number.isFinite(my) ? my : layout.offsetY;
  const wx = layout.minX + (safeMx - layout.offsetX) / layout.scale;
  const wy = layout.minY + (safeMy - layout.offsetY) / layout.scale;
  const x = Math.round(vw / 2 - wx * safeZoom);
  const y = Math.round(vh / 2 - wy * safeZoom);
  return {
    x: Number.isFinite(x) ? x : 0,
    y: Number.isFinite(y) ? y : 0
  };
}

/**
 * Detect true cycle back-edges via deterministic DFS starting at core.start.
 * Shared by wire loop routing and collision-free Tidy layout.
 */
export function computeBackEdgeIds(workflow) {
  const backIds = new Set();
  if (!workflow || !Array.isArray(workflow.nodes) || !Array.isArray(workflow.edges) || workflow.nodes.length === 0) {
    return backIds;
  }

  const nodeMap = new Map(workflow.nodes.map(n => [n.id, n]));
  const outEdges = new Map(workflow.nodes.map(n => [n.id, []]));
  for (const e of workflow.edges) {
    if (e && outEdges.has(e.fromNode) && nodeMap.has(e.toNode)) {
      outEdges.get(e.fromNode).push(e);
    }
  }
  for (const list of outEdges.values()) {
    list.sort((a, b) => (PORT_RANK[a.fromPort] ?? 1) - (PORT_RANK[b.fromPort] ?? 1));
  }

  const visited = new Set();
  const onStack = new Set();

  function dfs(id) {
    visited.add(id);
    onStack.add(id);
    for (const e of outEdges.get(id) || []) {
      if (onStack.has(e.toNode)) {
        backIds.add(e.id);
      } else if (!visited.has(e.toNode)) {
        dfs(e.toNode);
      }
    }
    onStack.delete(id);
  }

  const startNode = workflow.nodes.find(n => n.type === 'core.start') || workflow.nodes[0];
  dfs(startNode.id);
  for (const n of workflow.nodes) {
    if (!visited.has(n.id)) dfs(n.id);
  }
  return backIds;
}

/**
 * Build a smooth rounded orthogonal SVG path from polyline points.
 */
export function buildRoundedOrthogonalPath(pts, radius = 14) {
  if (!Array.isArray(pts) || pts.length < 2) return '';
  let d = `M ${pts[0].x} ${pts[0].y}`;
  for (let i = 1; i < pts.length - 1; i++) {
    const prev = pts[i - 1];
    const cur = pts[i];
    const next = pts[i + 1];
    const v1x = cur.x - prev.x;
    const v1y = cur.y - prev.y;
    const v2x = next.x - cur.x;
    const v2y = next.y - cur.y;
    const l1 = Math.hypot(v1x, v1y);
    const l2 = Math.hypot(v2x, v2y);
    if (l1 < 0.5 || l2 < 0.5) {
      d += ` L ${cur.x} ${cur.y}`;
      continue;
    }
    const r = Math.min(radius, l1 / 2, l2 / 2);
    const p1x = cur.x - (v1x / l1) * r;
    const p1y = cur.y - (v1y / l1) * r;
    const p2x = cur.x + (v2x / l2) * r;
    const p2y = cur.y + (v2y / l2) * r;
    d += ` L ${p1x} ${p1y} Q ${cur.x} ${cur.y} ${p2x} ${p2y}`;
  }
  const last = pts[pts.length - 1];
  d += ` L ${last.x} ${last.y}`;
  return d;
}

/**
 * Compute loop clearance Y channel above or below intervening nodes.
 */
export function getLoopClearanceY(a, b, workflow, side = 'top', measureFn = defaultMeasureNode) {
  let minTop = Math.min(a.y, b.y) - 90;
  let maxBot = Math.max(a.y, b.y) + 90;
  if (workflow && Array.isArray(workflow.nodes)) {
    const leftBound = Math.min(a.x, b.x) - 55;
    const rightBound = Math.max(a.x, b.x) + 55;
    for (const n of workflow.nodes) {
      const { w, h } = measureFn(n);
      const pos = n.position || { x: 0, y: 0 };
      if (pos.x + w >= leftBound && pos.x <= rightBound) {
        minTop = Math.min(minTop, pos.y);
        maxBot = Math.max(maxBot, pos.y + h);
      }
    }
  }
  return side === 'bottom' ? maxBot + 56 : minTop - 56;
}

/**
 * Determine whether an edge is pinned above nodes (accounting for global loop-float preference).
 */
export function isEdgePinnedAbove(edge, isLoopBack, floatLoopEdgesAboveNodes = true) {
  if (edge && edge.aboveNodes === true) return true;
  if (edge && edge.aboveNodes === false) return false;
  return Boolean(isLoopBack && floatLoopEdgesAboveNodes);
}

function getRowWrapChannelY(rawA, rawB, edge, workflow, measureFn) {
  const nodes = (workflow && Array.isArray(workflow.nodes)) ? workflow.nodes : [];
  if (nodes.length === 0 || !edge) return Math.round((rawA.y + rawB.y) / 2);

  const srcNode = nodes.find(n => n.id === edge.fromNode);
  const dstNode = nodes.find(n => n.id === edge.toNode);
  if (!srcNode || !dstNode || !srcNode.position || !dstNode.position) {
    return Math.round((rawA.y + rawB.y) / 2);
  }

  const dSrc = measureFn(srcNode);
  const dDst = measureFn(dstNode);
  const srcTop = srcNode.position.y;
  const srcBottom = srcTop + dSrc.h;
  const dstTop = dstNode.position.y;
  const dstBottom = dstTop + dDst.h;

  const spanMinX = Math.min(rawA.x, rawB.x) - 40;
  const spanMaxX = Math.max(rawA.x, rawB.x) + 40;

  if (dstTop > srcBottom + 16) {
    let upperMaxBottom = srcBottom;
    let lowerMinTop = dstTop;
    for (const n of nodes) {
      if (!n.position) continue;
      const d = measureFn(n);
      const nx0 = n.position.x;
      const nx1 = nx0 + d.w;
      if (nx1 < spanMinX || nx0 > spanMaxX) continue;
      const nTop = n.position.y;
      const nBottom = nTop + d.h;
      if (nBottom <= dstTop && nBottom > upperMaxBottom) upperMaxBottom = nBottom;
      if (nTop >= srcBottom && nTop < lowerMinTop) lowerMinTop = nTop;
    }
    if (lowerMinTop > upperMaxBottom + 12) {
      return Math.round((upperMaxBottom + lowerMinTop) / 2);
    }
    return Math.round((srcBottom + dstTop) / 2);
  }

  if (srcTop > dstBottom + 16) {
    let upperMaxBottom = dstBottom;
    let lowerMinTop = srcTop;
    for (const n of nodes) {
      if (!n.position) continue;
      const d = measureFn(n);
      const nx0 = n.position.x;
      const nx1 = nx0 + d.w;
      if (nx1 < spanMinX || nx0 > spanMaxX) continue;
      const nTop = n.position.y;
      const nBottom = nTop + d.h;
      if (nBottom <= srcTop && nBottom > upperMaxBottom) upperMaxBottom = nBottom;
      if (nTop >= dstBottom && nTop < lowerMinTop) lowerMinTop = nTop;
    }
    if (lowerMinTop > upperMaxBottom + 12) {
      return Math.round((upperMaxBottom + lowerMinTop) / 2);
    }
    return Math.round((dstBottom + srcTop) / 2);
  }

  return Math.round((rawA.y + rawB.y) / 2);
}

/**
 * Compute SVG path `d` and midpoint/bend-handle coordinates `(hx, hy, mx, my)` for any wire.
 */
export function computeEdgeGeometry(rawA, rawB, edge, workflow, options = {}) {
  const backEdgeIds = options.backEdgeIds || computeBackEdgeIds(workflow);
  const defaultEdgeStyle = VALID_ROUTINGS.has(options.defaultEdgeStyle) ? options.defaultEdgeStyle : 'bezier';
  const measureFn = typeof options.measureFn === 'function' ? options.measureFn : defaultMeasureNode;

  const isLoopBack = Boolean(edge && backEdgeIds.has(edge.id));
  const routing = (edge && edge.routing && VALID_ROUTINGS.has(edge.routing)) ? edge.routing : defaultEdgeStyle;
  const loopSide = (edge && edge.loopSide === 'bottom') ? 'bottom' : 'top';
  const bend = edge && edge.bend && Number.isFinite(edge.bend.x) && Number.isFinite(edge.bend.y) ? edge.bend : null;

  const PORT_OUT_PAD = 6.5;
  const PORT_IN_PAD = 8.5;
  const a = { x: rawA.x + PORT_OUT_PAD, y: rawA.y };
  const b = { x: rawB.x - PORT_IN_PAD, y: rawB.y };
  const isHorizReversed = b.x < a.x + 12;

  if (routing === 'straight') {
    if (bend) {
      const pullAlong = (fromPt, toPt, pad) => {
        const dx = toPt.x - fromPt.x;
        const dy = toPt.y - fromPt.y;
        const len = Math.hypot(dx, dy);
        return len > pad * 2.5 ? { x: toPt.x - (dx / len) * pad, y: toPt.y - (dy / len) * pad } : toPt;
      };
      const sA = pullAlong(bend, rawA, PORT_OUT_PAD);
      const sB = pullAlong(bend, rawB, PORT_IN_PAD);
      return { d: `M ${sA.x} ${sA.y} L ${bend.x} ${bend.y} L ${sB.x} ${sB.y}`, hx: bend.x, hy: bend.y, mx: bend.x, my: bend.y, isLoopBack };
    }
    if (isLoopBack) {
      const channelY = getLoopClearanceY(rawA, rawB, workflow, loopSide, measureFn);
      const padX = 28;
      const d = `M ${a.x} ${a.y} L ${a.x + padX} ${channelY} L ${b.x - padX} ${channelY} L ${b.x} ${b.y}`;
      const mx = (a.x + b.x) / 2;
      return { d, hx: mx, hy: channelY, mx, my: channelY, isLoopBack: true };
    }
    const dx = rawB.x - rawA.x;
    const dy = rawB.y - rawA.y;
    const dist = Math.hypot(dx, dy);
    const sA = dist > 22 ? { x: rawA.x + (dx / dist) * PORT_OUT_PAD, y: rawA.y + (dy / dist) * PORT_OUT_PAD } : rawA;
    const sB = dist > 22 ? { x: rawB.x - (dx / dist) * PORT_IN_PAD, y: rawB.y - (dy / dist) * PORT_IN_PAD } : rawB;
    const mx = (sA.x + sB.x) / 2;
    const my = (sA.y + sB.y) / 2;
    return { d: `M ${sA.x} ${sA.y} L ${sB.x} ${sB.y}`, hx: mx, hy: my, mx, my, isLoopBack: false };
  }

  if (routing === 'step') {
    if (isLoopBack) {
      const padX = 32;
      const channelY = bend ? bend.y : getLoopClearanceY(rawA, rawB, workflow, loopSide, measureFn);
      const x1 = a.x + padX;
      const x2 = b.x - padX;
      const pts = [
        { x: a.x, y: a.y },
        { x: x1, y: a.y },
        { x: x1, y: channelY },
        { x: x2, y: channelY },
        { x: x2, y: b.y },
        { x: b.x, y: b.y }
      ];
      const minX = Math.min(x1, x2);
      const maxX = Math.max(x1, x2);
      const hx = bend
        ? (maxX - minX >= 36 ? Math.max(minX + 18, Math.min(maxX - 18, bend.x)) : (x1 + x2) / 2)
        : (x1 + x2) / 2;
      return { d: buildRoundedOrthogonalPath(pts, 16), hx, hy: channelY, mx: hx, my: channelY, isLoopBack: true };
    }
    if (bend || isHorizReversed) {
      const padX = 24;
      const x1 = a.x + padX;
      const x2 = b.x - padX;
      const channelY = bend ? bend.y : getRowWrapChannelY(rawA, rawB, edge, workflow, measureFn);
      const pts = [
        { x: a.x, y: a.y },
        { x: x1, y: a.y },
        { x: x1, y: channelY },
        { x: x2, y: channelY },
        { x: x2, y: b.y },
        { x: b.x, y: b.y }
      ];
      const minX = Math.min(x1, x2);
      const maxX = Math.max(x1, x2);
      const hx = bend
        ? (maxX - minX >= 24 ? Math.max(minX + 12, Math.min(maxX - 12, bend.x)) : (x1 + x2) / 2)
        : (x1 + x2) / 2;
      return { d: buildRoundedOrthogonalPath(pts, 14), hx, hy: channelY, mx: hx, my: channelY, isLoopBack: false };
    }
    const midX = (a.x + b.x) / 2;
    const pts = [
      { x: a.x, y: a.y },
      { x: midX, y: a.y },
      { x: midX, y: b.y },
      { x: b.x, y: b.y }
    ];
    const my = (a.y + b.y) / 2;
    return { d: buildRoundedOrthogonalPath(pts, 14), hx: midX, hy: my, mx: midX, my, isLoopBack: false };
  }

  // Bezier routing
  if (isLoopBack) {
    const apexY = bend ? bend.y : getLoopClearanceY(rawA, rawB, workflow, loopSide, measureFn);
    const ctrlY = Math.round((apexY - 0.125 * (a.y + b.y)) / 0.75);
    const targetMidX = bend ? bend.x : (a.x + b.x) / 2;
    const ctrlMidX = (targetMidX - 0.125 * (a.x + b.x)) / 0.75;
    const halfSpan = Math.max(90, Math.abs(a.x - b.x) * 0.5 + 110);
    const c1x = Math.round(ctrlMidX + halfSpan);
    const c1y = ctrlY;
    const c2x = Math.round(ctrlMidX - halfSpan);
    const c2y = ctrlY;
    const mx = Math.round(0.125 * a.x + 0.375 * c1x + 0.375 * c2x + 0.125 * b.x);
    const my = Math.round(0.125 * a.y + 0.375 * c1y + 0.375 * c2y + 0.125 * b.y);
    return { d: `M ${a.x} ${a.y} C ${c1x} ${c1y}, ${c2x} ${c2y}, ${b.x} ${b.y}`, hx: mx, hy: my, mx, my, isLoopBack: true };
  }

  if (bend) {
    const ctrlMidX = (bend.x - 0.125 * (a.x + b.x)) / 0.75;
    const ctrlMidY = (bend.y - 0.125 * (a.y + b.y)) / 0.75;
    const halfSpan = Math.max(36, Math.min(130, Math.abs(b.x - a.x) * 0.25));
    const dir = b.x >= a.x ? 1 : -1;
    const c1x = Math.round(ctrlMidX - dir * halfSpan);
    const c1y = Math.round(ctrlMidY);
    const c2x = Math.round(ctrlMidX + dir * halfSpan);
    const c2y = Math.round(ctrlMidY);
    const mx = Math.round(0.125 * a.x + 0.375 * c1x + 0.375 * c2x + 0.125 * b.x);
    const my = Math.round(0.125 * a.y + 0.375 * c1y + 0.375 * c2y + 0.125 * b.y);
    return { d: `M ${a.x} ${a.y} C ${c1x} ${c1y}, ${c2x} ${c2y}, ${b.x} ${b.y}`, hx: mx, hy: my, mx, my, isLoopBack: false };
  }

  if (isHorizReversed) {
    const midY = getRowWrapChannelY(rawA, rawB, edge, workflow, measureFn);
    const padX = 36;
    const pts = [
      { x: a.x, y: a.y },
      { x: a.x + padX, y: a.y },
      { x: a.x + padX, y: midY },
      { x: b.x - padX, y: midY },
      { x: b.x - padX, y: b.y },
      { x: b.x, y: b.y }
    ];
    const mx = (a.x + b.x) / 2;
    return { d: buildRoundedOrthogonalPath(pts, 18), hx: mx, hy: midY, mx, my: midY, isLoopBack: false };
  }

  const dx = Math.max(56, Math.min(210, Math.abs(b.x - a.x) * 0.5));
  const c1x = a.x + dx;
  const c1y = a.y;
  const c2x = b.x - dx;
  const c2y = b.y;
  const mx = (a.x + b.x) / 2;
  const my = (a.y + b.y) / 2;
  return { d: `M ${a.x} ${a.y} C ${c1x} ${c1y}, ${c2x} ${c2y}, ${b.x} ${b.y}`, hx: mx, hy: my, mx, my, isLoopBack: false };
}

/**
 * Partition an ordered list of layer keys into balanced horizontal row bands
 * so long workflows wrap cleanly onto multiple lines instead of one giant strip.
 */
function partitionColumnBands(colKeys, maxColumnsPerRow) {
  if (colKeys.length === 0) return [];
  const cap = Math.max(2, Math.floor(maxColumnsPerRow || 5));
  if (colKeys.length <= cap) return [colKeys];

  const bandCount = Math.ceil(colKeys.length / cap);
  const baseSize = Math.floor(colKeys.length / bandCount);
  const remainder = colKeys.length % bandCount;
  const bands = [];
  let offset = 0;
  for (let b = 0; b < bandCount; b++) {
    const size = baseSize + (b < remainder ? 1 : 0);
    bands.push(colKeys.slice(offset, offset + size));
    offset += size;
  }
  return bands;
}

/**
 * Collision-free, height-aware multi-row Sugiyama-inspired layered Tidy layout.
 * Wraps long workflows into balanced horizontal lines with clean inter-row wire gutters,
 * and guarantees zero 2D AABB overlaps even when snapToGrid is enabled.
 */
export function computeTidyLayout(workflow, measureFn = defaultMeasureNode, options = {}) {
  const nodes = (workflow && Array.isArray(workflow.nodes)) ? workflow.nodes : [];
  const edges = (workflow && Array.isArray(workflow.edges)) ? workflow.edges : [];
  if (nodes.length === 0) return new Map();

  const snap = Boolean(options.snapToGrid);
  const maxColsPerRow = Number.isFinite(options.maxColumnsPerRow) && options.maxColumnsPerRow >= 2
    ? Math.floor(options.maxColumnsPerRow)
    : 5;
  const nodeMap = new Map(nodes.map(n => [n.id, n]));
  const dims = new Map(nodes.map(n => [n.id, measureFn(n)]));

  const backEdgeIds = computeBackEdgeIds(workflow);
  const startNode = nodes.find(n => n.type === 'core.start') || nodes[0];

  const dagEdges = edges.filter(e => e && !backEdgeIds.has(e.id) && nodeMap.has(e.fromNode) && nodeMap.has(e.toNode));
  const inDeg = new Map(nodes.map(n => [n.id, 0]));
  const dagOut = new Map(nodes.map(n => [n.id, []]));
  const dagIn = new Map(nodes.map(n => [n.id, []]));
  for (const e of dagEdges) {
    dagOut.get(e.fromNode).push(e);
    dagIn.get(e.toNode).push(e);
    inDeg.set(e.toNode, inDeg.get(e.toNode) + 1);
  }

  const reachable = new Set();
  const rQueue = [startNode.id];
  reachable.add(startNode.id);
  while (rQueue.length) {
    const cur = rQueue.shift();
    for (const e of dagOut.get(cur) || []) {
      if (!reachable.has(e.toNode)) {
        reachable.add(e.toNode);
        rQueue.push(e.toNode);
      }
    }
  }

  const layer = new Map();
  const q = [];
  for (const n of nodes) {
    if (inDeg.get(n.id) === 0) {
      layer.set(n.id, 0);
      q.push(n.id);
    }
  }
  while (q.length) {
    const cur = q.shift();
    const curL = layer.get(cur) || 0;
    for (const e of dagOut.get(cur) || []) {
      const nextL = Math.max(layer.get(e.toNode) || 0, curL + 1);
      layer.set(e.toNode, nextL);
      const rem = inDeg.get(e.toNode) - 1;
      inDeg.set(e.toNode, rem);
      if (rem === 0) q.push(e.toNode);
    }
  }
  for (const n of nodes) {
    if (!layer.has(n.id)) layer.set(n.id, 0);
  }

  const cols = new Map();
  const orphanCols = new Map();
  for (const n of nodes) {
    const c = layer.get(n.id);
    const bucket = reachable.has(n.id) ? cols : orphanCols;
    if (!bucket.has(c)) bucket.set(c, []);
    bucket.get(c).push(n);
  }

  const sortedColKeys = Array.from(cols.keys()).sort((a, b) => a - b);
  const rowOrderIndex = new Map();
  for (const colIdx of sortedColKeys) {
    const list = cols.get(colIdx);
    list.sort((a, b) => {
      const score = (node) => {
        const parents = dagIn.get(node.id) || [];
        if (parents.length === 0) return ((node.position && node.position.y) || 0) * 0.001;
        let sum = 0;
        for (const pe of parents) {
          const pRow = rowOrderIndex.get(pe.fromNode) ?? 0;
          const pPort = PORT_RANK[pe.fromPort] ?? 1;
          sum += pRow * 10 + pPort * 3;
        }
        return sum / parents.length;
      };
      return score(a) - score(b);
    });
    list.forEach((n, idx) => rowOrderIndex.set(n.id, idx));
  }

  const H_GAP = 104;
  const V_GAP = 64;
  const BAND_GAP = 104;
  const START_X = 56;
  const positions = new Map();

  const layoutBucketInBands = (bucketMap, colKeys, initialTop) => {
    if (colKeys.length === 0) return initialTop;
    const bands = partitionColumnBands(colKeys, maxColsPerRow);

    // Align relative column slots (0..colsInBand-1) across bands for a crisp multi-line grid.
    const maxSlots = bands.reduce((acc, b) => Math.max(acc, b.length), 0);
    const slotMaxW = new Array(maxSlots).fill(0);
    for (const band of bands) {
      for (let s = 0; s < band.length; s++) {
        for (const n of bucketMap.get(band[s])) {
          slotMaxW[s] = Math.max(slotMaxW[s], dims.get(n.id).w);
        }
      }
    }

    const slotX = new Array(maxSlots).fill(START_X);
    let cursorX = START_X;
    for (let s = 0; s < maxSlots; s++) {
      slotX[s] = cursorX;
      cursorX += slotMaxW[s] + H_GAP;
    }

    let bandTop = initialTop;
    for (const band of bands) {
      let bandTallestH = 0;
      const colHeights = new Map();
      for (const colIdx of band) {
        const list = bucketMap.get(colIdx);
        const totalH = list.reduce((acc, n) => acc + dims.get(n.id).h, 0) + Math.max(0, list.length - 1) * V_GAP;
        colHeights.set(colIdx, totalH);
        bandTallestH = Math.max(bandTallestH, totalH);
      }

      let bandBottom = bandTop;
      for (let s = 0; s < band.length; s++) {
        const colIdx = band[s];
        const list = bucketMap.get(colIdx);
        const totalH = colHeights.get(colIdx);
        let cursorY = bandTop + Math.round((bandTallestH - totalH) * (list.length === 1 ? 0.35 : 0.18));
        for (const n of list) {
          const d = dims.get(n.id);
          positions.set(n.id, { x: Math.round(slotX[s]), y: Math.round(cursorY) });
          cursorY += d.h + V_GAP;
          bandBottom = Math.max(bandBottom, cursorY - V_GAP);
        }
      }

      bandTop = Math.round(bandBottom + BAND_GAP);
    }

    return bandTop - BAND_GAP;
  };

  const BASE_TOP = 90;
  const maxGraphBottom = layoutBucketInBands(cols, sortedColKeys, BASE_TOP);

  if (orphanCols.size > 0) {
    const orphanKeys = Array.from(orphanCols.keys()).sort((a, b) => a - b);
    layoutBucketInBands(orphanCols, orphanKeys, Math.round(maxGraphBottom + BAND_GAP));
  }

  if (snap) {
    for (const p of positions.values()) {
      p.x = Math.round(p.x / 24) * 24;
      p.y = Math.round(p.y / 24) * 24;
    }
  }

  const PAD_X = 36;
  const PAD_Y = 36;
  const orderedIds = Array.from(positions.keys());
  for (let pass = 0; pass < 20; pass++) {
    let moved = false;
    for (let i = 0; i < orderedIds.length; i++) {
      for (let j = i + 1; j < orderedIds.length; j++) {
        const idA = orderedIds[i];
        const idB = orderedIds[j];
        const pA = positions.get(idA);
        const pB = positions.get(idB);
        const dA = dims.get(idA);
        const dB = dims.get(idB);
        const overlapX = pA.x < pB.x + dB.w + PAD_X && pA.x + dA.w + PAD_X > pB.x;
        const overlapY = pA.y < pB.y + dB.h + PAD_Y && pA.y + dA.h + PAD_Y > pB.y;
        if (overlapX && overlapY) {
          if (pA.y <= pB.y) {
            const targetY = pA.y + dA.h + PAD_Y;
            pB.y = snap ? Math.ceil(targetY / 24) * 24 : targetY;
          } else {
            const targetY = pB.y + dB.h + PAD_Y;
            pA.y = snap ? Math.ceil(targetY / 24) * 24 : targetY;
          }
          moved = true;
        }
      }
    }
    if (!moved) break;
  }

  return positions;
}

/**
 * Normalize two canvas-space corner points into a non-negative marquee rectangle.
 */
export function computeMarqueeRect(startPt, endPt) {
  const x1 = startPt && Number.isFinite(startPt.x) ? startPt.x : 0;
  const y1 = startPt && Number.isFinite(startPt.y) ? startPt.y : 0;
  const x2 = endPt && Number.isFinite(endPt.x) ? endPt.x : x1;
  const y2 = endPt && Number.isFinite(endPt.y) ? endPt.y : y1;
  return {
    x: Math.min(x1, x2),
    y: Math.min(y1, y2),
    width: Math.abs(x2 - x1),
    height: Math.abs(y2 - y1)
  };
}

/**
 * Return node IDs intersecting (or contained within) a canvas-space marquee rectangle.
 * Includes `core.start` so players can drag Start along with a selected group.
 */
export function hitTestMarquee(nodes, rect, measureFn = defaultMeasureNode, mode = 'intersect') {
  if (!Array.isArray(nodes) || !rect || typeof rect !== 'object') return [];
  const rx = Number.isFinite(rect.x) ? rect.x : NaN;
  const ry = Number.isFinite(rect.y) ? rect.y : NaN;
  const rw = Number.isFinite(rect.width) ? rect.width : NaN;
  const rh = Number.isFinite(rect.height) ? rect.height : NaN;
  if (!Number.isFinite(rx) || !Number.isFinite(ry) || !Number.isFinite(rw) || !Number.isFinite(rh) || rw < 0 || rh < 0) {
    return [];
  }

  const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;
  const containOnly = mode === 'contain';
  const rRight = rx + rw;
  const rBottom = ry + rh;
  const hits = [];

  for (const node of nodes) {
    if (!node || typeof node.id !== 'string' || node.id.length === 0) continue;
    const pos = node.position && typeof node.position === 'object' ? node.position : { x: 0, y: 0 };
    const nx = Number.isFinite(pos.x) ? pos.x : 0;
    const ny = Number.isFinite(pos.y) ? pos.y : 0;
    const dims = measure(node) || defaultMeasureNode(node);
    const nw = Number.isFinite(dims.w) && dims.w > 0 ? dims.w : DEFAULT_NODE_WIDTH;
    const nh = Number.isFinite(dims.h) && dims.h > 0 ? dims.h : DEFAULT_NODE_HEIGHT;
    const nRight = nx + nw;
    const nBottom = ny + nh;

    if (containOnly) {
      if (nx >= rx && ny >= ry && nRight <= rRight && nBottom <= rBottom) {
        hits.push(node.id);
      }
    } else if (nx < rRight && nRight > rx && ny < rBottom && nBottom > ry) {
      hits.push(node.id);
    }
  }

  return hits;
}

/**
 * Compute axis-aligned bounding box covering all selected nodes in canvas coordinates.
 */
export function computeSelectionBounds(nodes, selectedIds, measureFn = defaultMeasureNode) {
  if (!Array.isArray(nodes) || nodes.length === 0) return null;
  const idSet = toIdSet(selectedIds);
  if (idSet.size === 0) return null;

  const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  let count = 0;

  for (const node of nodes) {
    if (!node || !idSet.has(node.id)) continue;
    const pos = node.position && typeof node.position === 'object' ? node.position : { x: 0, y: 0 };
    const nx = Number.isFinite(pos.x) ? pos.x : 0;
    const ny = Number.isFinite(pos.y) ? pos.y : 0;
    const dims = measure(node) || defaultMeasureNode(node);
    const nw = Number.isFinite(dims.w) && dims.w > 0 ? dims.w : DEFAULT_NODE_WIDTH;
    const nh = Number.isFinite(dims.h) && dims.h > 0 ? dims.h : DEFAULT_NODE_HEIGHT;

    if (nx < minX) minX = nx;
    if (ny < minY) minY = ny;
    if (nx + nw > maxX) maxX = nx + nw;
    if (ny + nh > maxY) maxY = ny + nh;
    count++;
  }

  if (count === 0) return null;
  return {
    minX,
    minY,
    maxX,
    maxY,
    width: maxX - minX,
    height: maxY - minY,
    count
  };
}

/**
 * Run collision-free Tidy layout over the induced subgraph of `selectedIds`,
 * anchored at the selection's current `(minX, minY)` without disturbing other nodes.
 */
export function computeTidySelectionLayout(workflow, selectedIds, measureFn = defaultMeasureNode, options = {}) {
  const result = new Map();
  if (!workflow || !Array.isArray(workflow.nodes) || workflow.nodes.length === 0) return result;
  const idSet = toIdSet(selectedIds);
  if (idSet.size === 0) return result;

  const subNodes = workflow.nodes.filter(n => n && idSet.has(n.id));
  if (subNodes.length === 0) return result;
  if (subNodes.length === 1) {
    const pos = subNodes[0].position || { x: 0, y: 0 };
    result.set(subNodes[0].id, {
      x: Math.round(Number.isFinite(pos.x) ? pos.x : 0),
      y: Math.round(Number.isFinite(pos.y) ? pos.y : 0)
    });
    return result;
  }

  let origMinX = Infinity;
  let origMinY = Infinity;
  for (const n of subNodes) {
    const pos = n.position || { x: 0, y: 0 };
    const nx = Number.isFinite(pos.x) ? pos.x : 0;
    const ny = Number.isFinite(pos.y) ? pos.y : 0;
    if (nx < origMinX) origMinX = nx;
    if (ny < origMinY) origMinY = ny;
  }

  const subEdges = (Array.isArray(workflow.edges) ? workflow.edges : [])
    .filter(e => e && idSet.has(e.fromNode) && idSet.has(e.toNode));
  const rawPositions = computeTidyLayout({ nodes: subNodes, edges: subEdges }, measureFn, options);
  if (rawPositions.size === 0) return result;

  let rawMinX = Infinity;
  let rawMinY = Infinity;
  for (const p of rawPositions.values()) {
    if (p.x < rawMinX) rawMinX = p.x;
    if (p.y < rawMinY) rawMinY = p.y;
  }

  const snap = Boolean(options && options.snapToGrid);
  const anchorX = snap ? Math.round(origMinX / 24) * 24 : Math.round(origMinX);
  const anchorY = snap ? Math.round(origMinY / 24) * 24 : Math.round(origMinY);
  const shiftX = anchorX - rawMinX;
  const shiftY = anchorY - rawMinY;

  for (const [id, p] of rawPositions.entries()) {
    result.set(id, {
      x: Math.round(p.x + shiftX),
      y: Math.round(p.y + shiftY)
    });
  }
  return result;
}

function extractPortId(port) {
  if (typeof port === 'string') return port.trim();
  if (port && typeof port === 'object' && typeof port.id === 'string') return port.id.trim();
  return '';
}

/**
 * Resolve the primary `(inPort, outPort)` pair for inserting a node inline on an
 * existing wire. Returns `null` if the schema is `core.start`, has zero inputs,
 * or has zero non-error execution outputs (e.g., terminal nodes like `core.return`).
 */
export function getInlineInsertPorts(schema) {
  if (!schema || typeof schema !== 'object') return null;
  const typeId = typeof schema.typeId === 'string' && schema.typeId.trim() !== ''
    ? schema.typeId.trim()
    : (typeof schema.type === 'string' ? schema.type.trim() : '');
  if (!typeId || typeId === 'core.start') return null;

  const rawInputs = Array.isArray(schema.execInputs) ? schema.execInputs : [];
  const rawOutputs = Array.isArray(schema.execOutputs) ? schema.execOutputs : [];

  const inPort = rawInputs.map(extractPortId).find(id => id.length > 0) || '';
  const outPort = rawOutputs.map(extractPortId).find(id => id.length > 0 && id !== 'exec.error') || '';
  if (!inPort || !outPort) return null;

  return { inPort, outPort };
}

/**
 * Return true when a node schema can be inserted inline onto an existing wire.
 */
export function isInlineInsertableSchema(schema) {
  return getInlineInsertPorts(schema) !== null;
}

function boxesOverlapWithPadding(a, b, pad) {
  return (
    a.x < b.x + b.w + pad &&
    a.x + a.w + pad > b.x &&
    a.y < b.y + b.h + pad &&
    a.y + a.h + pad > b.y
  );
}

/**
 * Compute placement for inserting a node onto an existing wire plus minimal
 * right-hand auto-nudge deltas for `toNode` and DAG-reachable downstream nodes
 * when the inserted card would overlap `fromNode` or `toNode`.
 */
export function computeInsertNodePlacement(workflow, edgeId, anchorPoint, measureFn = defaultMeasureNode, options = {}) {
  if (!workflow || !Array.isArray(workflow.nodes) || !Array.isArray(workflow.edges)) return null;
  const edge = workflow.edges.find(e => e && e.id === edgeId);
  if (!edge) return null;

  const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;
  const snap = Boolean(options && options.snapToGrid);
  const autoNudge = !options || options.autoNudge !== false;
  const centerAtAnchor = !options || options.centerAtAnchor !== false;
  const newW = Number.isFinite(options && options.newNodeWidth) && options.newNodeWidth > 0
    ? options.newNodeWidth
    : DEFAULT_NODE_WIDTH;
  const newH = Number.isFinite(options && options.newNodeHeight) && options.newNodeHeight > 0
    ? options.newNodeHeight
    : DEFAULT_NODE_HEIGHT;
  const pad = Number.isFinite(options && options.padding) && options.padding >= 0
    ? options.padding
    : 28;

  const ax = anchorPoint && Number.isFinite(anchorPoint.x) ? anchorPoint.x : 200;
  const ay = anchorPoint && Number.isFinite(anchorPoint.y) ? anchorPoint.y : 160;
  let nx = centerAtAnchor ? Math.round(ax - newW / 2) : Math.round(ax);
  let ny = centerAtAnchor ? Math.round(ay - newH / 2) : Math.round(ay);
  if (snap) {
    nx = Math.round(nx / 24) * 24;
    ny = Math.round(ny / 24) * 24;
  }

  const nudges = new Map();
  if (!autoNudge) {
    return { position: { x: nx, y: ny }, nudges };
  }

  const nodeMap = new Map(workflow.nodes.map(n => [n.id, n]));
  const fromNode = nodeMap.get(edge.fromNode);
  const toNode = nodeMap.get(edge.toNode);
  if (!fromNode || !toNode) {
    return { position: { x: nx, y: ny }, nudges };
  }

  const fromPos = fromNode.position || { x: 0, y: 0 };
  const toPos = toNode.position || { x: 0, y: 0 };
  const fromDims = measure(fromNode) || defaultMeasureNode(fromNode);
  const toDims = measure(toNode) || defaultMeasureNode(toNode);

  const fromBox = { x: fromPos.x, y: fromPos.y, w: fromDims.w, h: fromDims.h };
  const toBox = { x: toPos.x, y: toPos.y, w: toDims.w, h: toDims.h };
  const newBox = { x: nx, y: ny, w: newW, h: newH };

  if (toBox.x >= fromBox.x) {
    if (boxesOverlapWithPadding(newBox, fromBox, pad)) {
      nx = Math.round(fromBox.x + fromBox.w + pad);
      if (snap) nx = Math.ceil(nx / 24) * 24;
      newBox.x = nx;
    }

    if (boxesOverlapWithPadding(newBox, toBox, pad)) {
      let deltaX = Math.round((newBox.x + newBox.w + pad) - toBox.x);
      if (snap) deltaX = Math.ceil(deltaX / 24) * 24;
      if (deltaX > 0) {
        const backEdgeIds = computeBackEdgeIds(workflow);
        const dagOut = new Map(workflow.nodes.map(n => [n.id, []]));
        for (const e of workflow.edges) {
          if (e && !backEdgeIds.has(e.id) && dagOut.has(e.fromNode) && nodeMap.has(e.toNode)) {
            dagOut.get(e.fromNode).push(e.toNode);
          }
        }

        const downstream = new Set([toNode.id]);
        const queue = [toNode.id];
        while (queue.length > 0) {
          const cur = queue.shift();
          for (const nextId of dagOut.get(cur) || []) {
            if (nextId === fromNode.id || downstream.has(nextId)) continue;
            downstream.add(nextId);
            queue.push(nextId);
          }
        }

        for (const id of downstream) {
          const dn = nodeMap.get(id);
          if (!dn || !dn.position) continue;
          nudges.set(id, {
            x: Math.round(dn.position.x + deltaX),
            y: Math.round(dn.position.y)
          });
        }
      }
    }
  }

  return { position: { x: nx, y: ny }, nudges };
}

function lookupSchema(schemaMap, typeId) {
  if (!schemaMap || typeof typeId !== 'string' || typeId.length === 0) return null;
  if (schemaMap instanceof Map) return schemaMap.get(typeId) || null;
  if (typeof schemaMap === 'object' && Object.prototype.hasOwnProperty.call(schemaMap, typeId)) {
    return schemaMap[typeId] || null;
  }
  return null;
}

function normalizePortList(rawPorts) {
  if (!Array.isArray(rawPorts)) return [];
  const out = [];
  const seen = new Set();
  for (const p of rawPorts) {
    const id = extractPortId(p);
    if (!id || seen.has(id)) continue;
    seen.add(id);
    const label = p && typeof p === 'object' && typeof p.label === 'string' && p.label.trim() !== ''
      ? p.label.trim()
      : formatPortLabel(id);
    out.push({ id, label });
  }
  return out;
}

function resolveNodePortsForTargets(node, edges, schemaMap) {
  const schema = lookupSchema(schemaMap, node.type);
  if (schema) {
    return {
      execInputs: normalizePortList(schema.execInputs),
      execOutputs: normalizePortList(schema.execOutputs),
      displayName: typeof schema.displayName === 'string' && schema.displayName.length > 0 ? schema.displayName : node.type
    };
  }
  const inferred = inferGhostPorts(node, edges);
  return {
    execInputs: normalizePortList(inferred.execInputs),
    execOutputs: normalizePortList(inferred.execOutputs),
    displayName: node.type
  };
}

/**
 * BFS over outgoing edges to determine whether `targetNodeId` is reachable from
 * `startNodeId`. Adding an edge `A -> B` closes a directed cycle iff
 * `canReachNode(workflow, B, A)` is true.
 */
export function canReachNode(workflow, startNodeId, targetNodeId) {
  if (
    !workflow ||
    !Array.isArray(workflow.nodes) ||
    !Array.isArray(workflow.edges) ||
    typeof startNodeId !== 'string' ||
    startNodeId.length === 0 ||
    typeof targetNodeId !== 'string' ||
    targetNodeId.length === 0
  ) {
    return false;
  }

  const nodeIds = new Set(workflow.nodes.filter(n => n && typeof n.id === 'string').map(n => n.id));
  if (!nodeIds.has(startNodeId) || !nodeIds.has(targetNodeId)) return false;
  if (startNodeId === targetNodeId) return true;

  const adj = new Map();
  for (const e of workflow.edges) {
    if (!e || !nodeIds.has(e.fromNode) || !nodeIds.has(e.toNode)) continue;
    if (!adj.has(e.fromNode)) adj.set(e.fromNode, []);
    adj.get(e.fromNode).push(e.toNode);
  }

  const visited = new Set([startNodeId]);
  const queue = [startNodeId];
  while (queue.length > 0) {
    const cur = queue.shift();
    for (const next of adj.get(cur) || []) {
      if (next === targetNodeId) return true;
      if (!visited.has(next)) {
        visited.add(next);
        queue.push(next);
      }
    }
  }

  return false;
}

/**
 * Enumerate, annotate, and group connectable target nodes/ports for a clicked
 * node port (`{ nodeId, portId, dir: 'in' | 'out' }`).
 */
export function getConnectableTargets(workflow, source, schemaMap = null) {
  const empty = { groups: [], items: [], existingOutEdge: null, existingOutTargetLabel: null };
  if (
    !workflow ||
    !Array.isArray(workflow.nodes) ||
    !Array.isArray(workflow.edges) ||
    !source ||
    typeof source !== 'object'
  ) {
    return empty;
  }

  const { nodeId, portId, dir } = source;
  if (
    typeof nodeId !== 'string' || nodeId.length === 0 ||
    typeof portId !== 'string' || portId.length === 0 ||
    (dir !== 'in' && dir !== 'out')
  ) {
    return empty;
  }

  const nodeMap = new Map(workflow.nodes.filter(n => n && typeof n.id === 'string').map(n => [n.id, n]));
  const srcNode = nodeMap.get(nodeId);
  if (!srcNode) return empty;
  const srcPos = srcNode.position && typeof srcNode.position === 'object' ? srcNode.position : { x: 0, y: 0 };

  const getNodeLabel = (id) => {
    const n = nodeMap.get(id);
    if (!n) return id;
    if (typeof n.label === 'string' && n.label.trim() !== '') return n.label.trim();
    const s = lookupSchema(schemaMap, n.type);
    return (s && typeof s.displayName === 'string' && s.displayName.length > 0) ? s.displayName : n.type;
  };

  if (dir === 'out') {
    const existingOutEdge = workflow.edges.find(e => e && e.fromNode === nodeId && e.fromPort === portId) || null;
    const existingOutTargetLabel = existingOutEdge ? getNodeLabel(existingOutEdge.toNode) : null;

    const suggested = [];
    const loopBack = [];
    const alreadyConnected = [];

    for (const node of workflow.nodes) {
      if (!node || typeof node.id !== 'string' || node.id === nodeId) continue;
      const ports = resolveNodePortsForTargets(node, workflow.edges, schemaMap);
      if (ports.execInputs.length === 0) continue;

      const nodePos = node.position && typeof node.position === 'object' ? node.position : { x: 0, y: 0 };
      const dx = (Number.isFinite(nodePos.x) ? nodePos.x : 0) - (Number.isFinite(srcPos.x) ? srcPos.x : 0);
      const dy = (Number.isFinite(nodePos.y) ? nodePos.y : 0) - (Number.isFinite(srcPos.y) ? srcPos.y : 0);
      const distanceSq = dx * dx + dy * dy;
      const nodeLabel = getNodeLabel(node.id);
      const wouldCreateCycle = canReachNode(workflow, node.id, nodeId);

      for (const inPort of ports.execInputs) {
        const isCurrentTarget = Boolean(
          existingOutEdge &&
          existingOutEdge.toNode === node.id &&
          existingOutEdge.toPort === inPort.id
        );
        const willReplaceExistingOutEdge = Boolean(existingOutEdge && !isCurrentTarget);
        const group = isCurrentTarget
          ? 'alreadyConnected'
          : (wouldCreateCycle ? 'loopBack' : 'suggested');

        const entry = {
          nodeId: node.id,
          nodeLabel,
          nodeType: node.type,
          portId: inPort.id,
          portLabel: inPort.label,
          isCurrentTarget,
          wouldCreateCycle,
          willReplaceExistingOutEdge,
          distanceSq,
          group
        };

        if (group === 'alreadyConnected') alreadyConnected.push(entry);
        else if (group === 'loopBack') loopBack.push(entry);
        else suggested.push(entry);
      }
    }

    suggested.sort((a, b) => (a.distanceSq - b.distanceSq) || a.nodeLabel.localeCompare(b.nodeLabel) || a.nodeId.localeCompare(b.nodeId));
    loopBack.sort((a, b) => {
      const aLoop = (a.nodeType === 'core.while' || a.nodeType === 'core.for') ? 0 : 1;
      const bLoop = (b.nodeType === 'core.while' || b.nodeType === 'core.for') ? 0 : 1;
      return (aLoop - bLoop) || (a.distanceSq - b.distanceSq) || a.nodeLabel.localeCompare(b.nodeLabel);
    });
    alreadyConnected.sort((a, b) => a.nodeLabel.localeCompare(b.nodeLabel));

    const groups = [];
    if (suggested.length > 0) groups.push({ id: 'suggested', title: 'Suggested / Downstream', items: suggested });
    if (loopBack.length > 0) groups.push({ id: 'loopBack', title: 'Loop Back (Cycle)', items: loopBack });
    if (alreadyConnected.length > 0) groups.push({ id: 'alreadyConnected', title: 'Already Connected', items: alreadyConnected });

    return {
      groups,
      items: groups.flatMap(g => g.items),
      existingOutEdge,
      existingOutTargetLabel
    };
  }

  // dir === 'in': enumerate candidate (node, outputPort) pairs from all other nodes
  const occupiedOut = new Map();
  for (const e of workflow.edges) {
    if (e && typeof e.fromNode === 'string' && typeof e.fromPort === 'string') {
      occupiedOut.set(`${e.fromNode}::${e.fromPort}`, e);
    }
  }

  const free = [];
  const wired = [];
  const loopBack = [];

  for (const node of workflow.nodes) {
    if (!node || typeof node.id !== 'string' || node.id === nodeId) continue;
    const ports = resolveNodePortsForTargets(node, workflow.edges, schemaMap);
    if (ports.execOutputs.length === 0) continue;

    const nodePos = node.position && typeof node.position === 'object' ? node.position : { x: 0, y: 0 };
    const dx = (Number.isFinite(nodePos.x) ? nodePos.x : 0) - (Number.isFinite(srcPos.x) ? srcPos.x : 0);
    const dy = (Number.isFinite(nodePos.y) ? nodePos.y : 0) - (Number.isFinite(srcPos.y) ? srcPos.y : 0);
    const distanceSq = dx * dx + dy * dy;
    const nodeLabel = getNodeLabel(node.id);
    const wouldCreateCycle = canReachNode(workflow, nodeId, node.id);

    for (const outPort of ports.execOutputs) {
      const existing = occupiedOut.get(`${node.id}::${outPort.id}`) || null;
      if (existing && existing.toNode === nodeId && existing.toPort === portId) continue;

      const existingTargetNodeId = existing ? existing.toNode : null;
      const existingTargetLabel = existingTargetNodeId ? getNodeLabel(existingTargetNodeId) : null;
      const group = wouldCreateCycle ? 'loopBack' : (existing ? 'wired' : 'free');

      const entry = {
        nodeId: node.id,
        nodeLabel,
        nodeType: node.type,
        portId: outPort.id,
        portLabel: outPort.label,
        isCurrentTarget: false,
        wouldCreateCycle,
        willReplaceExistingOutEdge: Boolean(existing),
        existingTargetNodeId,
        existingTargetLabel,
        distanceSq,
        group
      };

      if (group === 'loopBack') loopBack.push(entry);
      else if (group === 'wired') wired.push(entry);
      else free.push(entry);
    }
  }

  const sortInEntries = (a, b) => {
    const rankA = Object.prototype.hasOwnProperty.call(PORT_RANK, a.portId) ? PORT_RANK[a.portId] : 9;
    const rankB = Object.prototype.hasOwnProperty.call(PORT_RANK, b.portId) ? PORT_RANK[b.portId] : 9;
    return (a.distanceSq - b.distanceSq) || (rankA - rankB) || a.nodeLabel.localeCompare(b.nodeLabel) || a.portLabel.localeCompare(b.portLabel);
  };
  free.sort(sortInEntries);
  wired.sort(sortInEntries);
  loopBack.sort(sortInEntries);

  const groups = [];
  if (free.length > 0) groups.push({ id: 'free', title: 'Free Output Ports', items: free });
  if (wired.length > 0) groups.push({ id: 'wired', title: 'Wired Output Ports (Will Rewire)', items: wired });
  if (loopBack.length > 0) groups.push({ id: 'loopBack', title: 'Loop Back (Cycle)', items: loopBack });

  return {
    groups,
    items: groups.flatMap(g => g.items),
    existingOutEdge: null,
    existingOutTargetLabel: null
  };
}

/**
 * Compute a collision-free canvas position for a newly spawned node wired to
 * `source` (`{ nodeId, portId, dir: 'in' | 'out' }`).
 */
export function computeConnectedNodePosition(workflow, source, newSchema = null, measureFn = defaultMeasureNode, { snapToGrid = false } = {}) {
  if (!workflow || !Array.isArray(workflow.nodes) || !source || typeof source !== 'object') {
    return { x: 200, y: 160 };
  }
  const srcNode = workflow.nodes.find(n => n && n.id === source.nodeId);
  if (!srcNode) return { x: 200, y: 160 };

  const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;
  const srcPos = srcNode.position && typeof srcNode.position === 'object' ? srcNode.position : { x: 0, y: 0 };
  const srcX = Number.isFinite(srcPos.x) ? srcPos.x : 0;
  const srcY = Number.isFinite(srcPos.y) ? srcPos.y : 0;
  const srcDims = measure(srcNode) || defaultMeasureNode(srcNode);
  const srcW = Number.isFinite(srcDims.w) && srcDims.w > 0 ? srcDims.w : DEFAULT_NODE_WIDTH;

  const isStartSchema = newSchema && (newSchema.typeId === 'core.start' || newSchema.type === 'core.start');
  const newW = isStartSchema ? DEFAULT_START_WIDTH : DEFAULT_NODE_WIDTH;
  const newH = isStartSchema ? DEFAULT_START_HEIGHT : DEFAULT_NODE_HEIGHT;

  let x;
  let y;
  if (source.dir === 'in') {
    x = Math.round(srcX - newW - 104);
    y = Math.round(srcY);
  } else {
    const rank = Object.prototype.hasOwnProperty.call(PORT_RANK, source.portId) ? PORT_RANK[source.portId] : 0;
    const verticalOffset = rank === 0 ? 0 : (rank === 1 ? 140 : 240);
    x = Math.round(srcX + srcW + 104);
    y = Math.round(srcY + verticalOffset);
  }

  if (snapToGrid) {
    x = Math.round(x / 24) * 24;
    y = Math.round(y / 24) * 24;
  }

  const existingBoxes = workflow.nodes
    .filter(n => n && n.position)
    .map(n => {
      const dims = measure(n) || defaultMeasureNode(n);
      return {
        x: Number.isFinite(n.position.x) ? n.position.x : 0,
        y: Number.isFinite(n.position.y) ? n.position.y : 0,
        w: Number.isFinite(dims.w) && dims.w > 0 ? dims.w : DEFAULT_NODE_WIDTH,
        h: Number.isFinite(dims.h) && dims.h > 0 ? dims.h : DEFAULT_NODE_HEIGHT
      };
    });

  const pad = 16;
  const maxSteps = existingBoxes.length + 12;
  for (let step = 0; step < maxSteps; step++) {
    const candidate = { x, y, w: newW, h: newH };
    const collides = existingBoxes.some(box => boxesOverlapWithPadding(candidate, box, pad));
    if (!collides) break;
    y = snapToGrid
      ? Math.ceil((y + newH + 40) / 24) * 24
      : Math.round(y + newH + 40);
  }

  return { x, y };
}

/**
 * Evaluate optional `ParameterDefinition.visibleWhen` metadata so inspectors and
 * node cards automatically hide parameters that do not apply to the active mode.
 */
export function isParameterVisible(param, config = {}, allParams = []) {
  if (!param || !param.visibleWhen || typeof param.visibleWhen !== 'object') return true;
  const key = typeof param.visibleWhen.paramKey === 'string' ? param.visibleWhen.paramKey.trim() : '';
  const values = Array.isArray(param.visibleWhen.values) ? param.visibleWhen.values : null;
  if (!key || !values || values.length === 0) return true;

  let actual;
  if (config && typeof config === 'object' && Object.prototype.hasOwnProperty.call(config, key) && config[key] !== undefined) {
    actual = config[key];
  } else if (Array.isArray(allParams)) {
    const controller = allParams.find((p) => p && p.key === key);
    actual = controller ? controller.defaultValue : '';
  } else {
    actual = '';
  }

  const rawStr = String(actual ?? '').trim();
  if (rawStr.includes('{{')) return true;

  const normalized = rawStr.toLowerCase();
  return values.some((v) => String(v ?? '').trim().toLowerCase() === normalized);
}

/**
 * Deduplicate and merge validation issues returned by `workflow.validate`.
 */
export function mergeValidationIssues(validation) {
  if (!validation) return [];
  const runIssues = Array.isArray(validation.runIssues) ? validation.runIssues : [];
  const saveIssues = Array.isArray(validation.saveIssues) ? validation.saveIssues : [];
  const seen = new Set();
  const merged = [];

  for (const issue of [...runIssues, ...saveIssues]) {
    if (!issue) continue;
    const key = `${issue.severity}|${issue.code}|${issue.nodeId || ''}|${issue.edgeId || ''}|${issue.message}`;
    if (seen.has(key)) continue;
    seen.add(key);
    merged.push(issue);
  }
  return merged;
}

/**
 * Group node-scoped validation issues by nodeId, keeping errors and warnings
 * separated with highestSeverity ('error' | 'warning').
 * Pure helper with zero DOM references.
 */
export function indexValidationIssuesByNode(issues) {
  const byNode = new Map();
  if (!Array.isArray(issues)) return byNode;

  for (const issue of issues) {
    if (!issue || !issue.nodeId) continue;
    const nodeId = String(issue.nodeId);
    let bucket = byNode.get(nodeId);
    if (!bucket) {
      bucket = { errors: [], warnings: [], highestSeverity: 'warning' };
      byNode.set(nodeId, bucket);
    }

    const sev = String(issue.severity || '').toLowerCase();
    if (sev === 'error') {
      bucket.errors.push(issue);
      bucket.highestSeverity = 'error';
    } else {
      bucket.warnings.push(issue);
    }
  }

  return byNode;
}

function readNumericPinOutput(outputs, key) {
  if (!outputs || typeof outputs !== 'object' || !(key in outputs)) return null;
  const raw = outputs[key];
  if (typeof raw === 'number' && Number.isFinite(raw)) return Math.trunc(raw);
  if (typeof raw === 'string' && raw.trim() !== '') {
    const parsed = Number(raw.trim());
    if (Number.isFinite(parsed)) return Math.trunc(parsed);
  }
  if (raw && typeof raw === 'object') {
    if (typeof raw.intValue === 'number' && Number.isFinite(raw.intValue)) return Math.trunc(raw.intValue);
    if (typeof raw.doubleValue === 'number' && Number.isFinite(raw.doubleValue)) return Math.trunc(raw.doubleValue);
  }
  return null;
}

/**
 * Format live loop iteration progress for loop nodes (`core.while`, `core.for`, `core.forEach`)
 * from their latest NodePinSnapshot outputs. Safe when total <= 0 (zero division guard).
 */
export function formatLoopProgress(node, pin) {
  if (!pin || !pin.outputs || typeof pin.outputs !== 'object') return null;

  const nodeType = node && typeof node.type === 'string' ? node.type : '';
  const isKnownLoop = nodeType === 'core.while' || nodeType === 'core.for' || nodeType === 'core.forEach';

  const iterActive = readNumericPinOutput(pin.outputs, 'iteration');
  const iterDone = readNumericPinOutput(pin.outputs, 'iterations');
  const current = iterActive !== null && iterActive >= 0
    ? iterActive
    : (iterDone !== null && iterDone >= 0 ? iterDone : null);
  if (current === null) return null;

  const totalExplicit = readNumericPinOutput(pin.outputs, 'totalIterations');
  const maxExplicit = readNumericPinOutput(pin.outputs, 'maxIterations');
  const rawTotal = totalExplicit !== null ? totalExplicit : (maxExplicit !== null ? maxExplicit : 0);

  if (!isKnownLoop && totalExplicit === null && maxExplicit === null) {
    return null;
  }

  const total = rawTotal > 0 ? rawTotal : 0;
  const pct = total > 0 ? Math.max(0, Math.min(100, Math.round((current / total) * 100))) : 0;
  const label = total > 0 ? `Iter ${current} / ${total}` : `Iter ${current}`;

  return { current, total, label, pct };
}

/**
 * Filter and sort dashboard workflow list summaries cleanly.
 */
export function filterAndSortWorkflows(items, { filter = 'all', search = '', sort = 'updated' } = {}) {
  const list = Array.isArray(items) ? items : [];
  const q = String(search || '').trim().toLowerCase();

  const filtered = list.filter((w) => {
    const health = String(w.healthStatus || 'valid').toLowerCase();
    if (filter === 'valid' && health !== 'valid') return false;
    if (filter === 'warnings' && health !== 'warnings') return false;
    if (filter === 'invalid' && health !== 'invalid') return false;
    if (q) {
      const hay = `${w.name || ''} ${w.id || ''} ${w.description || ''} ${w.firstIssueMessage || ''}`.toLowerCase();
      if (!hay.includes(q)) return false;
    }
    return true;
  });

  const sorted = [...filtered];
  if (sort === 'name') {
    sorted.sort((a, b) => String(a.name || '').localeCompare(String(b.name || '')));
  } else if (sort === 'nodes') {
    sorted.sort((a, b) => (Number(b.nodeCount) || 0) - (Number(a.nodeCount) || 0));
  } else if (sort === 'status') {
    const rank = { invalid: 0, warnings: 1, valid: 2 };
    sorted.sort((a, b) => (rank[a.healthStatus] ?? 2) - (rank[b.healthStatus] ?? 2));
  } else {
    sorted.sort((a, b) => {
      const ta = a.updatedAtUtc ? Date.parse(a.updatedAtUtc) : 0;
      const tb = b.updatedAtUtc ? Date.parse(b.updatedAtUtc) : 0;
      return (Number.isFinite(tb) ? tb : 0) - (Number.isFinite(ta) ? ta : 0);
    });
  }

  return sorted;
}

/**
 * Format an ISO timestamp into a concise human-readable relative label.
 */
export function formatRelativeTime(isoOrDate, nowMs = Date.now()) {
  if (!isoOrDate) return 'recently';
  const ts = typeof isoOrDate === 'number' ? isoOrDate : Date.parse(String(isoOrDate));
  if (!Number.isFinite(ts)) return 'recently';
  const diffSec = Math.max(0, Math.floor((nowMs - ts) / 1000));
  if (diffSec < 45) return 'just now';
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `${diffMin}m ago`;
  const diffHr = Math.floor(diffMin / 60);
  if (diffHr < 24) return `${diffHr}h ago`;
  const diffDays = Math.floor(diffHr / 24);
  if (diffDays === 1) return 'Yesterday';
  return `${diffDays}d ago`;
}

const FALLBACK_EXPR_CATALOG = [
  { id: 'character.gil', group: 'Character', kind: 'property', signature: 'character.gil', returnType: 'int', description: 'Player Gil balance', legacyAlias: 'gil' },
  { id: 'character.isLoggedIn', group: 'Character', kind: 'property', signature: 'character.isLoggedIn', returnType: 'bool', description: 'Logged into a character', legacyAlias: 'isLoggedIn' },
  { id: 'character.isDead', group: 'Character', kind: 'property', signature: 'character.isDead', returnType: 'bool', description: 'True while KO', legacyAlias: 'isDead' },
  { id: 'character.isInCombat', group: 'Character', kind: 'property', signature: 'character.isInCombat', returnType: 'bool', description: 'True in combat', legacyAlias: 'isInCombat' },
  { id: 'character.isOccupied', group: 'Character', kind: 'property', signature: 'character.isOccupied', returnType: 'bool', description: 'True while occupied', legacyAlias: 'isOccupied' },
  { id: 'character.isInCutscene', group: 'Character', kind: 'property', signature: 'character.isInCutscene', returnType: 'bool', description: 'True in cutscene' },
  { id: 'world.territoryId', group: 'World', kind: 'property', signature: 'world.territoryId', returnType: 'int', description: 'Current zone territory ID', legacyAlias: 'territoryId' },
  { id: 'world.isBoundByDuty', group: 'World', kind: 'property', signature: 'world.isBoundByDuty', returnType: 'bool', description: 'True inside an instanced duty' },
  { id: 'target.hasTarget', group: 'Target', kind: 'property', signature: 'target.hasTarget', returnType: 'bool', description: 'True when a target is selected' },
  { id: 'target.dataId', group: 'Target', kind: 'property', signature: 'target.dataId', returnType: 'int', description: 'Target BaseId / DataId', legacyAlias: 'targetDataId' },
  { id: 'inventory.freeSlots', group: 'Inventory', kind: 'property', signature: 'inventory.freeSlots', returnType: 'int', description: 'Empty bag slots', legacyAlias: 'freeInventorySlots' },
  { id: 'inventory.count', group: 'Inventory', kind: 'function', signature: 'inventory.count(itemId, hqOnly)', returnType: 'int', description: 'Count matching item in bags', legacyAlias: 'itemCount' },
  { id: 'inventory.hq', group: 'Inventory', kind: 'function', signature: 'inventory.hq(itemId)', returnType: 'int', description: 'Count HQ item in bags' },
  { id: 'inventory.has', group: 'Inventory', kind: 'function', signature: 'inventory.has(itemId, minQty, hqOnly)', returnType: 'bool', description: 'True if at least minQty in bags' },
  { id: 'leves.allowances', group: 'Leves', kind: 'property', signature: 'leves.allowances', returnType: 'int', description: 'Remaining leve allowances', legacyAlias: 'leveAllowances' },
  { id: 'leves.accepted', group: 'Leves', kind: 'property', signature: 'leves.accepted', returnType: 'int', description: 'Active accepted levequests', legacyAlias: 'acceptedLeves' },
  { id: 'ui.isAddonReady', group: 'UI', kind: 'function', signature: 'ui.isAddonReady("Talk")', returnType: 'bool', description: 'True when addon is open & ready', legacyAlias: 'addonReady' },
  { id: 'ui.isDutyPopped', group: 'UI', kind: 'property', signature: 'ui.isDutyPopped', returnType: 'bool', description: 'True when Duty Finder pop is visible' },
  { id: 'crafting.isCrafting', group: 'Crafting', kind: 'property', signature: 'crafting.isCrafting', returnType: 'bool', description: 'True while crafting' },
  { id: 'len', group: 'Utilities', kind: 'function', signature: 'len(value)', returnType: 'int', description: 'Length of string, array, or object' },
  { id: 'min', group: 'Utilities', kind: 'function', signature: 'min(a, b)', returnType: 'number', description: 'Minimum of numbers' },
  { id: 'max', group: 'Utilities', kind: 'function', signature: 'max(a, b)', returnType: 'number', description: 'Maximum of numbers' },
  { id: 'coalesce', group: 'Utilities', kind: 'function', signature: 'coalesce(a, b)', returnType: 'any', description: 'First non-null value' },
  { id: 'jsonParse', group: 'Utilities', kind: 'function', signature: 'jsonParse(text)', returnType: 'json', description: 'Parse JSON string' }
];

const BEFORE_ROOT_FIELDS = [
  { key: 'leveAllowances', type: 'int', detail: 'Leve allowances before node action' },
  { key: 'acceptedLeves', type: 'int', detail: 'Accepted leves before node action' },
  { key: 'gil', type: 'int', detail: 'Gil balance before node action' },
  { key: 'territoryId', type: 'int', detail: 'Territory ID before node action' },
  { key: 'isOccupied', type: 'bool', detail: 'Occupied state before node action' },
  { key: 'targetDataId', type: 'int', detail: 'Target DataId before node action' },
  { key: 'visibleAddons', type: 'json', detail: 'Open addons array before node action' }
];

const EXPR_NAMESPACE_ROOTS = [
  { insertText: 'vars.', detail: 'Workflow variables', group: 'Workflow' },
  { insertText: 'nodes.', detail: 'Prior node outputs by ID', group: 'Workflow' },
  { insertText: '$prev.', detail: 'Previous node output object', group: 'Workflow' },
  { insertText: '$json.', detail: 'Alias for previous node output', group: 'Workflow' },
  { insertText: '$before.', detail: 'Pre-action GameState baseline', group: 'Workflow' },
  { insertText: '$item', detail: 'Current core.forEach item', group: 'Workflow' },
  { insertText: '$index', detail: 'Current core.forEach index', group: 'Workflow' },
  { insertText: 'character.', detail: 'Character snapshot properties', group: 'Character' },
  { insertText: 'world.', detail: 'World / zone / duty properties', group: 'World' },
  { insertText: 'target.', detail: 'Current target properties', group: 'Target' },
  { insertText: 'inventory.', detail: 'Bag slots and item count helpers', group: 'Inventory' },
  { insertText: 'leves.', detail: 'Levequest allowances & counts', group: 'Leves' },
  { insertText: 'ui.', detail: 'Open UI addon helpers', group: 'UI' },
  { insertText: 'crafting.', detail: 'Crafting state properties', group: 'Crafting' },
  { insertText: 'ext.', detail: 'Extension-registered symbols', group: 'Extensions' }
];

/**
 * Pure zero-DOM autocomplete engine for raw Expression inputs and `{{ ... }}` template fields.
 */
export function getExpressionCompletions(text, cursorPos, options = {}) {
  const src = String(text ?? '');
  const pos = Math.max(0, Math.min(src.length, Number.isFinite(cursorPos) ? Math.trunc(cursorPos) : src.length));
  const isTemplate = Boolean(options.isTemplate);
  const explicit = Boolean(options.explicit);
  const before = src.slice(0, pos);

  let exprOrigin = 0;
  let insideTemplate = false;
  if (isTemplate) {
    const lastOpen = before.lastIndexOf('{{');
    if (lastOpen < 0 || before.indexOf('}}', lastOpen + 2) !== -1) {
      return { active: false, replaceStart: pos, replaceEnd: pos, token: '', items: [] };
    }
    exprOrigin = lastOpen + 2;
    insideTemplate = true;
  }

  const exprSlice = before.slice(exprOrigin);
  const match = exprSlice.match(/[\$A-Za-z_][A-Za-z0-9_.]*$/);
  const token = match ? match[0] : '';
  const replaceStart = pos - token.length;
  const replaceEnd = pos;

  if (!insideTemplate && !explicit && token.length === 0) {
    return { active: false, replaceStart, replaceEnd, token, items: [] };
  }

  const varsInput = options.variables || {};
  const varEntries = Array.isArray(varsInput)
    ? varsInput.map((k) => [String(k), { type: 'any', default: '' }])
    : Object.entries(varsInput);
  const priorNodes = Array.isArray(options.priorNodes) ? options.priorNodes : [];
  const catalog = Array.isArray(options.catalog) && options.catalog.length > 0
    ? options.catalog
    : FALLBACK_EXPR_CATALOG;

  const tokenLower = token.toLowerCase();
  const candidates = [];
  const seen = new Set();
  const pushItem = (item) => {
    if (!item || !item.insertText || seen.has(item.insertText)) return;
    seen.add(item.insertText);
    candidates.push(item);
  };

  if (tokenLower.startsWith('vars.') || tokenLower.startsWith('$vars.')) {
    const prefixRoot = token.startsWith('$') ? '$vars.' : 'vars.';
    const memberQ = tokenLower.slice(prefixRoot.length);
    for (const [k, def] of varEntries) {
      if (!memberQ || k.toLowerCase().includes(memberQ)) {
        const typeStr = (def && def.type) || 'any';
        const label = (def && def.label) ? `${def.label} (${typeStr})` : typeStr;
        pushItem({
          label: `${prefixRoot}${k}`,
          insertText: `${prefixRoot}${k}`,
          kind: 'variable',
          detail: label,
          group: 'Variables',
          rank: k.toLowerCase().startsWith(memberQ) ? 0 : 1
        });
      }
    }
  } else if (tokenLower.startsWith('nodes.') || tokenLower.startsWith('$nodes.')) {
    const prefixRoot = token.startsWith('$') ? '$nodes.' : 'nodes.';
    const rest = token.slice(prefixRoot.length);
    const dotIdx = rest.indexOf('.');
    if (dotIdx < 0) {
      const idQ = rest.toLowerCase();
      for (const n of priorNodes) {
        if (!n || !n.id) continue;
        const nid = String(n.id);
        const nLabel = String(n.label || n.type || '');
        if (!idQ || nid.toLowerCase().includes(idQ) || nLabel.toLowerCase().includes(idQ)) {
          pushItem({
            label: `${prefixRoot}${nid}`,
            insertText: `${prefixRoot}${nid}.`,
            kind: 'node',
            detail: nLabel || 'node',
            group: 'Nodes',
            rank: nid.toLowerCase().startsWith(idQ) ? 0 : 1
          });
        }
      }
    } else {
      const targetNodeId = rest.slice(0, dotIdx);
      const keyQ = rest.slice(dotIdx + 1).toLowerCase();
      const targetNode = priorNodes.find((n) => n && String(n.id) === targetNodeId);
      const outputs = targetNode && Array.isArray(targetNode.outputs) ? targetNode.outputs : [];
      for (const outKey of outputs) {
        const keyStr = String(outKey);
        if (!keyQ || keyStr.toLowerCase().includes(keyQ)) {
          pushItem({
            label: `${prefixRoot}${targetNodeId}.${keyStr}`,
            insertText: `${prefixRoot}${targetNodeId}.${keyStr}`,
            kind: 'output',
            detail: `Output of ${targetNode.label || targetNodeId}`,
            group: 'Node Outputs',
            rank: keyStr.toLowerCase().startsWith(keyQ) ? 0 : 1
          });
        }
      }
    }
  } else if (tokenLower.startsWith('$before.')) {
    const memberQ = tokenLower.slice('$before.'.length);
    for (const f of BEFORE_ROOT_FIELDS) {
      if (!memberQ || f.key.toLowerCase().includes(memberQ)) {
        pushItem({
          label: `$before.${f.key}`,
          insertText: `$before.${f.key}`,
          kind: 'property',
          detail: `${f.type} · ${f.detail}`,
          group: 'Baseline',
          rank: f.key.toLowerCase().startsWith(memberQ) ? 0 : 1
        });
      }
    }
  } else if (tokenLower.startsWith('$prev.') || tokenLower.startsWith('$json.')) {
    const prefixRoot = tokenLower.startsWith('$prev.') ? '$prev.' : '$json.';
    const memberQ = tokenLower.slice(prefixRoot.length);
    const lastPrior = priorNodes.length > 0 ? priorNodes[priorNodes.length - 1] : null;
    const outputs = lastPrior && Array.isArray(lastPrior.outputs) ? lastPrior.outputs : [];
    for (const outKey of outputs) {
      const keyStr = String(outKey);
      if (!keyQMatches(keyStr, memberQ)) continue;
      pushItem({
        label: `${prefixRoot}${keyStr}`,
        insertText: `${prefixRoot}${keyStr}`,
        kind: 'output',
        detail: `From ${lastPrior.label || lastPrior.id}`,
        group: 'Previous Output',
        rank: keyStr.toLowerCase().startsWith(memberQ) ? 0 : 1
      });
    }
  } else if (token.includes('.')) {
    const dotIdx = token.indexOf('.');
    const nsPrefix = tokenLower.slice(0, dotIdx + 1);
    const memberQ = tokenLower.slice(dotIdx + 1);
    for (const sym of catalog) {
      if (!sym || !sym.id) continue;
      const idLower = String(sym.id).toLowerCase();
      if (!idLower.startsWith(nsPrefix)) continue;
      const member = idLower.slice(nsPrefix.length);
      if (!memberQ || member.includes(memberQ)) {
        const isFn = String(sym.kind || '').toLowerCase() === 'function';
        pushItem({
          label: sym.signature || sym.id,
          insertText: isFn ? (sym.signature || sym.id) : sym.id,
          kind: isFn ? 'function' : 'property',
          detail: `${sym.returnType || 'any'} · ${sym.description || ''}`.trim(),
          group: sym.group || 'Expression',
          rank: member.startsWith(memberQ) ? 0 : 1
        });
      }
    }
  } else {
    for (const r of EXPR_NAMESPACE_ROOTS) {
      if (!tokenLower || r.insertText.toLowerCase().includes(tokenLower)) {
        pushItem({
          label: r.insertText,
          insertText: r.insertText,
          kind: 'namespace',
          detail: r.detail,
          group: r.group,
          rank: r.insertText.toLowerCase().startsWith(tokenLower) ? 0 : 2
        });
      }
    }

    for (const [k, def] of varEntries) {
      const full = `vars.${k}`;
      if (!tokenLower || k.toLowerCase().includes(tokenLower) || full.toLowerCase().includes(tokenLower)) {
        pushItem({
          label: full,
          insertText: full,
          kind: 'variable',
          detail: (def && def.type) || 'any',
          group: 'Variables',
          rank: k.toLowerCase().startsWith(tokenLower) ? 0 : 2
        });
      }
    }

    for (const sym of catalog) {
      if (!sym || !sym.id) continue;
      const idStr = String(sym.id);
      const sigStr = String(sym.signature || idStr);
      const aliasStr = sym.legacyAlias ? String(sym.legacyAlias) : '';
      const idLow = idStr.toLowerCase();
      const aliasLow = aliasStr.toLowerCase();
      if (!tokenLower || idLow.includes(tokenLower) || aliasLow.includes(tokenLower)) {
        const isFn = String(sym.kind || '').toLowerCase() === 'function';
        const starts = idLow.startsWith(tokenLower) || (aliasLow && aliasLow.startsWith(tokenLower));
        pushItem({
          label: sigStr,
          insertText: isFn ? sigStr : idStr,
          kind: isFn ? 'function' : 'property',
          detail: `${sym.returnType || 'any'} · ${sym.description || ''}`.trim(),
          group: sym.group || 'Expression',
          rank: starts ? 1 : 3
        });
      }
    }
  }

  candidates.sort((a, b) => (a.rank - b.rank) || a.label.localeCompare(b.label));
  const items = candidates.slice(0, 25).map(({ rank, ...rest }) => rest);

  return {
    active: items.length > 0,
    replaceStart,
    replaceEnd,
    token,
    items
  };
}

function keyQMatches(keyStr, memberQ) {
  return !memberQ || keyStr.toLowerCase().includes(memberQ);
}

/**
 * Format an `expression.eval` RPC response into a compact inline preview string.
 */
export function formatEvalPreview(result) {
  if (!result || typeof result !== 'object') {
    return { ok: false, text: 'Error: Empty response' };
  }
  if (!result.ok) {
    return { ok: false, text: `Error: ${result.error || 'Evaluation failed'}` };
  }
  if (typeof result.rendered === 'string') {
    return { ok: true, text: `-> "${result.rendered}" (template)` };
  }
  const typeTag = result.valueType || typeof result.value;
  let formatted;
  if (result.value === null || result.value === undefined) {
    formatted = 'null';
  } else if (typeof result.value === 'string') {
    formatted = `"${result.value}"`;
  } else if (typeof result.value === 'object') {
    try {
      const s = JSON.stringify(result.value);
      formatted = s.length > 64 ? `${s.slice(0, 61)}...` : s;
    } catch {
      formatted = String(result.value);
    }
  } else {
    formatted = String(result.value);
  }
  return { ok: true, text: `-> ${formatted} (${typeTag})` };
}

const SHARE_CODE_RE = /^AF1:[A-Za-z0-9_-]{8,}$/;
const BUNDLE_SHARE_CODE_RE = /^AF1B:[A-Za-z0-9_-]{8,}$/;

/**
 * Detect whether raw pasted text is an AetherFlow AF1 share code.
 */
export function isShareCode(text) {
  if (typeof text !== 'string') return false;
  return SHARE_CODE_RE.test(text.trim());
}

/**
 * Detect whether raw pasted text is an AetherFlow AF1B sub-workflow bundle share code.
 */
export function isBundleShareCode(text) {
  if (typeof text !== 'string') return false;
  return BUNDLE_SHARE_CODE_RE.test(text.trim());
}

/**
 * Filter built-in starter template summaries by category and free-text query.
 */
export function filterTemplates(templates, { category = 'all', search = '' } = {}) {
  const list = Array.isArray(templates) ? templates : [];
  const cat = String(category || 'all').trim().toLowerCase();
  const q = String(search || '').trim().toLowerCase();

  return list.filter((tpl) => {
    if (!tpl) return false;
    if (cat && cat !== 'all' && String(tpl.category || '').toLowerCase() !== cat) {
      return false;
    }
    if (q) {
      const tags = Array.isArray(tpl.tags) ? tpl.tags.join(' ') : '';
      const hay = `${tpl.name || ''} ${tpl.id || ''} ${tpl.category || ''} ${tpl.description || ''} ${tags}`.toLowerCase();
      if (!hay.includes(q)) return false;
    }
    return true;
  });
}

export function canOfferExtractSubWorkflow(workflow, selectedIds) {
  if (!workflow || !Array.isArray(workflow.nodes)) {
    return { ok: false, reason: 'No workflow loaded.', nodeIds: [] };
  }

  const rawList = Array.isArray(selectedIds)
    ? selectedIds
    : (selectedIds instanceof Set ? Array.from(selectedIds) : []);
  const nodesById = new Map(workflow.nodes.map((n) => [n.id, n]));
  const nodeIds = [];
  const selectedSet = new Set();

  for (const raw of rawList) {
    const id = typeof raw === 'string' ? raw.trim() : '';
    if (!id || selectedSet.has(id)) continue;
    const node = nodesById.get(id);
    if (!node) {
      return { ok: false, reason: `Node "${id}" was not found.`, nodeIds: [] };
    }
    if (node.type === 'core.start') {
      return { ok: false, reason: 'Cannot extract the Start node into a sub-workflow.', nodeIds: [] };
    }
    selectedSet.add(id);
    nodeIds.push(id);
  }

  if (nodeIds.length === 0) {
    return { ok: false, reason: 'Select one or more non-start nodes to extract.', nodeIds: [] };
  }

  const edges = Array.isArray(workflow.edges) ? workflow.edges : [];
  const incomingTargets = new Set();
  const internalIncoming = new Set();
  const normalExitTargets = new Set();
  const errorExitTargets = new Set();

  for (const e of edges) {
    const fromIn = selectedSet.has(e.fromNode);
    const toIn = selectedSet.has(e.toNode);
    if (fromIn && toIn) {
      internalIncoming.add(e.toNode);
    } else if (!fromIn && toIn) {
      incomingTargets.add(e.toNode);
    } else if (fromIn && !toIn) {
      const key = `${e.toNode}::${e.toPort}`;
      if (e.fromPort === 'exec.error') errorExitTargets.add(key);
      else normalExitTargets.add(key);
    }
  }

  if (incomingTargets.size > 1) {
    return {
      ok: false,
      reason: `Selection has ${incomingTargets.size} entry nodes; select a single-entry subgraph.`,
      nodeIds
    };
  }

  if (incomingTargets.size === 0) {
    const internalRoots = nodeIds.filter((id) => !internalIncoming.has(id));
    if (internalRoots.length > 1) {
      return {
        ok: false,
        reason: `Selection has ${internalRoots.length} disconnected entry nodes.`,
        nodeIds
      };
    }
  }

  if (normalExitTargets.size > 1) {
    return {
      ok: false,
      reason: `Selection exits to ${normalExitTargets.size} targets; select a single-exit subgraph.`,
      nodeIds
    };
  }

  if (errorExitTargets.size > 1) {
    return {
      ok: false,
      reason: `Selection routes OnError to ${errorExitTargets.size} distinct targets.`,
      nodeIds
    };
  }

  return { ok: true, reason: '', nodeIds };
}

function normalizeLoadedWorkflow(workflow) {
  const cloned = deepClone(workflow);
  if (!Number.isInteger(cloned.schemaVersion)) cloned.schemaVersion = 1;
  if (typeof cloned.description !== 'string') cloned.description = '';
  if (!Array.isArray(cloned.requiredPacks)) cloned.requiredPacks = ['core.builtin'];
  if (!cloned.variables || typeof cloned.variables !== 'object' || Array.isArray(cloned.variables)) {
    cloned.variables = {};
  }
  if (!Array.isArray(cloned.nodes)) cloned.nodes = [];
  if (!Array.isArray(cloned.edges)) cloned.edges = [];
  cloned.triggersEnabled = Boolean(cloned.triggersEnabled);
  if (Array.isArray(cloned.triggers) && cloned.triggers.length > 0) {
    cloned.triggers = cloned.triggers.map((t, idx) => normalizeTrigger(t, idx + 1));
  } else {
    delete cloned.triggers;
  }

  for (const node of cloned.nodes) {
    if (!node.position || typeof node.position !== 'object') {
      node.position = { x: 0, y: 0 };
    }
    if (!node.config || typeof node.config !== 'object' || Array.isArray(node.config)) {
      node.config = {};
    }
    // Normalize legacy game.closeAddons nodes so UI controls match runtime 'specific' mode.
    if (node.type === 'game.closeAddons' &&
        (!Object.prototype.hasOwnProperty.call(node.config, 'mode') || node.config.mode === undefined) &&
        Object.prototype.hasOwnProperty.call(node.config, 'addonNames')) {
      node.config.mode = 'specific';
    }
    if (!node.resilience || typeof node.resilience !== 'object' || Array.isArray(node.resilience)) {
      node.resilience = { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
    }
    if (node.completion === null || node.completion === undefined || typeof node.completion !== 'object' || Array.isArray(node.completion)) {
      delete node.completion;
    }
  }

  return cloned;
}

export class GraphStore {
  constructor(initialOrOptions = {}, maybeOptions = {}) {
    const hasInitialWorkflow =
      initialOrOptions &&
      typeof initialOrOptions === 'object' &&
      Array.isArray(initialOrOptions.nodes);

    const options = hasInitialWorkflow ? maybeOptions : initialOrOptions;
    const maxHistory = Number.isInteger(options && options.maxHistory) && options.maxHistory >= 1
      ? options.maxHistory
      : 100;

    this._maxHistory = maxHistory;
    this._workflow = null;
    this._undoStack = [];
    this._redoStack = [];
    this._savedSnapshot = null;
    this._dirtyFlag = false;
    this._dirtyStale = false;
    this._pendingDragBefore = null;
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    this._idCounter = 1;
    this._listeners = new Set();

    if (hasInitialWorkflow) {
      this.load(initialOrOptions);
    }
  }

  get workflow() {
    return this._workflow;
  }

  get canUndo() {
    return this._undoStack.length > 0;
  }

  get canRedo() {
    return this._redoStack.length > 0;
  }

  get undoCount() {
    return this._undoStack.length;
  }

  get redoCount() {
    return this._redoStack.length;
  }

  get isDirty() {
    if (!this._workflow) return false;
    if (this._dirtyStale) {
      this._dirtyFlag = serializeWorkflow(this._workflow) !== this._savedSnapshot;
      this._dirtyStale = false;
    }
    return this._dirtyFlag;
  }

  getSnapshot() {
    return this._workflow ? deepClone(this._workflow) : null;
  }

  subscribe(listener) {
    if (typeof listener !== 'function') return () => {};
    this._listeners.add(listener);
    return () => this._listeners.delete(listener);
  }

  _notify(kind = 'graph', { dirtyStale = true } = {}) {
    if (dirtyStale) this._dirtyStale = true;
    for (const listener of this._listeners) {
      listener(this._workflow, kind);
    }
  }

  load(workflow) {
    if (!workflow || typeof workflow !== 'object') {
      this._workflow = null;
      this._undoStack = [];
      this._redoStack = [];
      this._savedSnapshot = null;
      this._dirtyFlag = false;
      this._dirtyStale = false;
      this._pendingDragBefore = null;
      this._pendingDragKind = 'layout';
      this._pendingEditKey = null;
      this._notify('graph', { dirtyStale: false });
      return null;
    }

    this._workflow = normalizeLoadedWorkflow(workflow);
    this._undoStack = [];
    this._redoStack = [];
    this._pendingDragBefore = null;
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    this._savedSnapshot = serializeWorkflow(this._workflow);
    this._dirtyFlag = false;
    this._dirtyStale = false;
    this._notify('graph', { dirtyStale: false });
    return this._workflow;
  }

  /**
   * Replaces the active workflow graph (e.g. after Extract Sub-Workflow) as a single atomic
   * undoable edit while preserving `_savedSnapshot` so `isDirty` reflects unsaved parent changes.
   */
  replaceWorkflowGraph(nextWorkflow, recordHistory = true) {
    if (!this._workflow || !nextWorkflow || typeof nextWorkflow !== 'object') return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const normalized = normalizeLoadedWorkflow(nextWorkflow);
    if (serializeWorkflow(normalized) === before) return false;

    this._workflow = normalized;
    if (recordHistory) {
      this._pushUndo(before);
    }
    this._notify('graph');
    return true;
  }

  markSaved() {
    if (!this._workflow) return;
    this.commitSnapshot();
    this._savedSnapshot = serializeWorkflow(this._workflow);
    this._dirtyFlag = false;
    this._dirtyStale = false;
    this._notify('graph', { dirtyStale: false });
  }

  _pushUndo(beforeJson) {
    this._undoStack.push(beforeJson);
    while (this._undoStack.length > this._maxHistory) {
      this._undoStack.shift();
    }
    this._redoStack.length = 0;
  }

  _flushPendingDrag() {
    if (this._pendingDragBefore === null || !this._workflow) {
      this._pendingEditKey = null;
      this._pendingDragKind = 'layout';
      return false;
    }
    const before = this._pendingDragBefore;
    this._pendingDragBefore = null;
    this._pendingEditKey = null;
    this._pendingDragKind = 'layout';
    if (before !== serializeWorkflow(this._workflow)) {
      this._pushUndo(before);
      this._dirtyStale = true;
      return true;
    }
    this._dirtyStale = true;
    return false;
  }

  /**
   * Commit a batched drag sequence (created via `moveNode(..., false)` or `updateEdge(..., false)`)
   * or coalesced text edit as a single undo entry if anything actually changed.
   */
  commitSnapshot() {
    const hadPending = this._pendingDragBefore !== null;
    const wasDirty = this._dirtyFlag;
    const kind = this._pendingDragKind || 'graph';
    const pushed = this._flushPendingDrag();
    if (pushed) {
      this._notify(kind);
    } else if (hadPending && this.isDirty !== wasDirty) {
      this._notify(kind, { dirtyStale: false });
    }
    return pushed;
  }

  undo() {
    if (!this._workflow) return false;
    this._flushPendingDrag();
    if (this._undoStack.length === 0) return false;

    const current = serializeWorkflow(this._workflow);
    const prev = this._undoStack.pop();
    this._redoStack.push(current);
    this._workflow = JSON.parse(prev);
    this._notify('graph');
    return true;
  }

  redo() {
    if (!this._workflow) return false;
    this._flushPendingDrag();
    if (this._redoStack.length === 0) return false;

    const current = serializeWorkflow(this._workflow);
    const next = this._redoStack.pop();
    this._undoStack.push(current);
    while (this._undoStack.length > this._maxHistory) {
      this._undoStack.shift();
    }
    this._workflow = JSON.parse(next);
    this._notify('graph');
    return true;
  }

  _nextUniqueId(prefix, existingIds) {
    while (true) {
      const candidate = `${prefix}_${this._idCounter++}`;
      if (!existingIds.has(candidate)) {
        existingIds.add(candidate);
        return candidate;
      }
    }
  }

  getNode(id) {
    if (!this._workflow || typeof id !== 'string') return null;
    return this._workflow.nodes.find(n => n.id === id) || null;
  }

  getEdge(id) {
    if (!this._workflow || typeof id !== 'string') return null;
    return this._workflow.edges.find(e => e.id === id) || null;
  }

  addNode(schema, position = { x: 200, y: 160 }, resilienceDefaults = null) {
    if (!this._workflow || !schema || typeof schema !== 'object') return null;
    const typeId = typeof schema.typeId === 'string' && schema.typeId.trim() !== ''
      ? schema.typeId.trim()
      : (typeof schema.type === 'string' && schema.type.trim() !== '' ? schema.type.trim() : '');
    if (!typeId) return null;

    if (typeId === 'core.start' && this._workflow.nodes.some(n => n.type === 'core.start')) {
      return null;
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const id = this._nextUniqueId('n', existingNodeIds);
    const config = {};
    for (const param of Array.isArray(schema.parameters) ? schema.parameters : []) {
      if (param && typeof param.key === 'string') {
        config[param.key] = param.defaultValue !== undefined ? deepClone(param.defaultValue) : '';
      }
    }

    const x = position && Number.isFinite(position.x) ? Math.round(position.x) : 200;
    const y = position && Number.isFinite(position.y) ? Math.round(position.y) : 160;
    const timeoutMs = resilienceDefaults && Number.isFinite(resilienceDefaults.timeoutMs) ? resilienceDefaults.timeoutMs : 10000;
    const maxRetries = resilienceDefaults && Number.isFinite(resilienceDefaults.maxRetries) ? resilienceDefaults.maxRetries : 0;

    const node = {
      id,
      type: typeId,
      label: typeof schema.displayName === 'string' && schema.displayName.length > 0 ? schema.displayName : typeId,
      position: { x, y },
      config,
      resilience: { timeoutMs, maxRetries, retryDelayMs: 500 }
    };

    this._workflow.nodes.push(node);
    this._pushUndo(before);
    this._notify('graph');
    return node;
  }

  moveNode(id, x, y, recordHistory = true) {
    if (!this._workflow || !Number.isFinite(x) || !Number.isFinite(y)) return false;
    const node = this.getNode(id);
    if (!node) return false;

    const nextX = Math.round(x);
    const nextY = Math.round(y);
    if (node.position.x === nextX && node.position.y === nextY) {
      return false;
    }

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      node.position = { x: nextX, y: nextY };
      this._pushUndo(before);
      this._notify('layout');
      return true;
    }

    if (this._pendingDragBefore === null) {
      this._pendingDragBefore = serializeWorkflow(this._workflow);
    }
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    node.position = { x: nextX, y: nextY };
    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  /**
   * Move multiple nodes atomically. When `recordHistory === false`, captures
   * `_pendingDragBefore` once so an entire multi-node drag commits as 1 undo step.
   */
  moveNodes(positionsById, recordHistory = true) {
    if (!this._workflow || !positionsById || typeof positionsById !== 'object') return false;
    const entries = positionsById instanceof Map
      ? Array.from(positionsById.entries())
      : Object.entries(positionsById);
    if (entries.length === 0) return false;

    const updates = [];
    for (const [id, pos] of entries) {
      if (!pos || !Number.isFinite(pos.x) || !Number.isFinite(pos.y)) continue;
      const node = this.getNode(id);
      if (!node) continue;
      const nextX = Math.round(pos.x);
      const nextY = Math.round(pos.y);
      if (node.position.x !== nextX || node.position.y !== nextY) {
        updates.push({ node, x: nextX, y: nextY });
      }
    }

    if (updates.length === 0) return false;

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      for (const u of updates) {
        u.node.position = { x: u.x, y: u.y };
      }
      this._pushUndo(before);
      this._notify('layout');
      return true;
    }

    if (this._pendingDragBefore === null) {
      this._pendingDragBefore = serializeWorkflow(this._workflow);
    }
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    for (const u of updates) {
      u.node.position = { x: u.x, y: u.y };
    }
    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  updateNode(id, patch, options = true) {
    if (!this._workflow || !patch || typeof patch !== 'object') return null;
    const node = this.getNode(id);
    if (!node) return null;

    const recordHistory = typeof options === 'boolean'
      ? options
      : (options && options.recordHistory !== undefined ? Boolean(options.recordHistory) : true);
    const coalesceKey = options && typeof options === 'object' && typeof options.coalesceKey === 'string'
      ? options.coalesceKey
      : null;

    let before = null;
    if (recordHistory) {
      this._flushPendingDrag();
      before = serializeWorkflow(this._workflow);
    } else {
      if (
        this._pendingDragBefore !== null &&
        (this._pendingDragKind !== 'graph' || this._pendingEditKey !== coalesceKey)
      ) {
        this._flushPendingDrag();
      }
      if (this._pendingDragBefore === null) {
        this._pendingDragBefore = serializeWorkflow(this._workflow);
        this._pendingDragKind = 'graph';
        this._pendingEditKey = coalesceKey;
      }
    }

    if (typeof patch.label === 'string') {
      node.label = patch.label;
    }

    if (patch.position && typeof patch.position === 'object') {
      const nextX = Number.isFinite(patch.position.x) ? Math.round(patch.position.x) : node.position.x;
      const nextY = Number.isFinite(patch.position.y) ? Math.round(patch.position.y) : node.position.y;
      node.position = { x: nextX, y: nextY };
    }

    if (patch.config && typeof patch.config === 'object' && !Array.isArray(patch.config)) {
      if (patch.replaceConfig) {
        node.config = deepClone(patch.config);
      } else {
        const nextConfig = { ...(node.config || {}) };
        for (const [k, v] of Object.entries(patch.config)) {
          if (v === undefined) delete nextConfig[k];
          else nextConfig[k] = deepClone(v);
        }
        node.config = nextConfig;
      }
    }

    if (patch.resilience && typeof patch.resilience === 'object' && !Array.isArray(patch.resilience)) {
      node.resilience = {
        ...(node.resilience || { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }),
        ...deepClone(patch.resilience)
      };
    }

    if (Object.prototype.hasOwnProperty.call(patch, 'completion')) {
      if (patch.completion === null || patch.completion === undefined) {
        delete node.completion;
      } else if (typeof patch.completion === 'object' && !Array.isArray(patch.completion)) {
        const merged = {
          ...DEFAULT_COMPLETION_CONFIG,
          ...(node.completion && typeof node.completion === 'object' ? node.completion : {}),
          ...deepClone(patch.completion)
        };
        merged.enabled = Boolean(merged.enabled);
        merged.preset = typeof merged.preset === 'string' && merged.preset.trim() !== '' ? merged.preset.trim() : 'custom';
        merged.presetTarget = typeof merged.presetTarget === 'string' ? merged.presetTarget : '';
        merged.condition = typeof merged.condition === 'string' ? merged.condition : '';
        merged.pollIntervalMs = Number.isFinite(Number(merged.pollIntervalMs))
          ? Math.min(5000, Math.max(20, Math.trunc(Number(merged.pollIntervalMs))))
          : 100;
        merged.timeoutMs = Number.isFinite(Number(merged.timeoutMs))
          ? Math.max(0, Math.trunc(Number(merged.timeoutMs)))
          : 5000;
        merged.stableForMs = Number.isFinite(Number(merged.stableForMs))
          ? Math.max(0, Math.trunc(Number(merged.stableForMs)))
          : 0;
        merged.onTimeout = String(merged.onTimeout || '').toLowerCase() === 'continue' ? 'continue' : 'fault';
        if (!merged.presetTarget) delete merged.presetTarget;
        node.completion = merged;
      }
    }

    if (recordHistory) {
      if (serializeWorkflow(this._workflow) !== before) {
        this._pushUndo(before);
        this._notify('graph');
      }
    } else {
      this._dirtyFlag = true;
      this._dirtyStale = false;
      this._notify('graph', { dirtyStale: false });
    }

    return node;
  }

  deleteNode(id) {
    const res = this.deleteNodes(id);
    return res.deletedIds.length > 0;
  }

  /**
   * Delete multiple non-`core.start` nodes and all incident edges in 1 atomic undo step.
   */
  deleteNodes(nodeIds) {
    if (!this._workflow) return { deletedIds: [], skippedStart: false };
    const idSet = toIdSet(nodeIds);
    if (idSet.size === 0) return { deletedIds: [], skippedStart: false };

    let skippedStart = false;
    const deletedIds = [];
    for (const node of this._workflow.nodes) {
      if (!idSet.has(node.id)) continue;
      if (node.type === 'core.start') {
        skippedStart = true;
      } else {
        deletedIds.push(node.id);
      }
    }

    if (deletedIds.length === 0) {
      return { deletedIds: [], skippedStart };
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const delSet = new Set(deletedIds);

    this._workflow.nodes = this._workflow.nodes.filter(n => !delSet.has(n.id));
    this._workflow.edges = this._workflow.edges.filter(e => !delSet.has(e.fromNode) && !delSet.has(e.toNode));

    this._pushUndo(before);
    this._notify();
    return { deletedIds, skippedStart };
  }

  /**
   * Mute or unmute multiple non-`core.start` nodes in 1 atomic undo step.
   * Omits `disabled` when false so saved v1 workflow JSON stays clean.
   */
  setNodesDisabled(nodeIds, disabled) {
    if (!this._workflow) return { updatedIds: [], skippedStart: false, disabled: Boolean(disabled) };
    const idSet = toIdSet(nodeIds);
    const nextVal = Boolean(disabled);
    if (idSet.size === 0) return { updatedIds: [], skippedStart: false, disabled: nextVal };

    let skippedStart = false;
    const targets = [];
    for (const node of this._workflow.nodes) {
      if (!idSet.has(node.id)) continue;
      if (node.type === 'core.start') {
        skippedStart = true;
        continue;
      }
      if (Boolean(node.disabled) !== nextVal) {
        targets.push(node);
      }
    }

    if (targets.length === 0) {
      return { updatedIds: [], skippedStart, disabled: nextVal };
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const updatedIds = [];
    for (const node of targets) {
      if (nextVal) {
        node.disabled = true;
      } else {
        delete node.disabled;
      }
      updatedIds.push(node.id);
    }

    this._pushUndo(before);
    this._notify();
    return { updatedIds, skippedStart, disabled: nextVal };
  }

  disconnectNode(id) {
    return this.disconnectNodes(id) > 0;
  }

  /**
   * Remove edges touching `nodeIds` in 1 atomic undo step.
   * When `externalOnly` is true, keeps edges whose endpoints are both inside `nodeIds`.
   */
  disconnectNodes(nodeIds, { externalOnly = false } = {}) {
    if (!this._workflow) return 0;
    const idSet = toIdSet(nodeIds);
    if (idSet.size === 0) return 0;

    const shouldRemove = (edge) => {
      const fromIn = idSet.has(edge.fromNode);
      const toIn = idSet.has(edge.toNode);
      return externalOnly ? (fromIn !== toIn) : (fromIn || toIn);
    };

    const removeCount = this._workflow.edges.reduce((acc, e) => acc + (shouldRemove(e) ? 1 : 0), 0);
    if (removeCount === 0) return 0;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.edges = this._workflow.edges.filter(e => !shouldRemove(e));
    this._pushUndo(before);
    this._notify();
    return removeCount;
  }

  /**
   * Align or distribute selected nodes in 1 atomic undo step and clear stale custom bends
   * on edges connected to any moved node.
   */
  alignNodes(nodeIds, mode, measureFn = defaultMeasureNode, { snapToGrid = false } = {}) {
    if (!this._workflow || !VALID_ALIGN_MODES.has(mode)) return false;
    const idSet = toIdSet(nodeIds);
    const targets = this._workflow.nodes.filter(n => idSet.has(n.id));

    const isDistribute = mode === 'distributeH' || mode === 'distributeV';
    if (isDistribute ? targets.length < 3 : targets.length < 2) return false;

    const measure = typeof measureFn === 'function' ? measureFn : defaultMeasureNode;
    const entries = targets.map(node => {
      const dims = measure(node) || defaultMeasureNode(node);
      const w = Number.isFinite(dims.w) && dims.w > 0 ? dims.w : DEFAULT_NODE_WIDTH;
      const h = Number.isFinite(dims.h) && dims.h > 0 ? dims.h : DEFAULT_NODE_HEIGHT;
      const x = node.position && Number.isFinite(node.position.x) ? node.position.x : 0;
      const y = node.position && Number.isFinite(node.position.y) ? node.position.y : 0;
      return { node, x, y, w, h, nextX: x, nextY: y };
    });

    const snapVal = (v) => (snapToGrid ? Math.round(v / 24) * 24 : Math.round(v));

    if (mode === 'left') {
      const targetX = snapVal(Math.min(...entries.map(e => e.x)));
      for (const e of entries) e.nextX = targetX;
    } else if (mode === 'right') {
      const maxRight = Math.max(...entries.map(e => e.x + e.w));
      for (const e of entries) e.nextX = snapVal(maxRight - e.w);
    } else if (mode === 'centerX') {
      const minX = Math.min(...entries.map(e => e.x));
      const maxX = Math.max(...entries.map(e => e.x + e.w));
      const cx = (minX + maxX) / 2;
      for (const e of entries) e.nextX = snapVal(cx - e.w / 2);
    } else if (mode === 'top') {
      const targetY = snapVal(Math.min(...entries.map(e => e.y)));
      for (const e of entries) e.nextY = targetY;
    } else if (mode === 'bottom') {
      const maxBottom = Math.max(...entries.map(e => e.y + e.h));
      for (const e of entries) e.nextY = snapVal(maxBottom - e.h);
    } else if (mode === 'centerY') {
      const minY = Math.min(...entries.map(e => e.y));
      const maxY = Math.max(...entries.map(e => e.y + e.h));
      const cy = (minY + maxY) / 2;
      for (const e of entries) e.nextY = snapVal(cy - e.h / 2);
    } else if (mode === 'distributeH') {
      const sorted = [...entries].sort((a, b) => (a.x - b.x) || (a.y - b.y) || a.node.id.localeCompare(b.node.id));
      const first = sorted[0];
      const last = sorted[sorted.length - 1];
      const totalSpan = (last.x + last.w) - first.x;
      const sumWidths = sorted.reduce((acc, e) => acc + e.w, 0);
      const gap = (totalSpan - sumWidths) / (sorted.length - 1);
      let cursor = first.x + first.w + gap;
      for (let i = 1; i < sorted.length - 1; i++) {
        sorted[i].nextX = snapVal(cursor);
        cursor += sorted[i].w + gap;
      }
    } else if (mode === 'distributeV') {
      const sorted = [...entries].sort((a, b) => (a.y - b.y) || (a.x - b.x) || a.node.id.localeCompare(b.node.id));
      const first = sorted[0];
      const last = sorted[sorted.length - 1];
      const totalSpan = (last.y + last.h) - first.y;
      const sumHeights = sorted.reduce((acc, e) => acc + e.h, 0);
      const gap = (totalSpan - sumHeights) / (sorted.length - 1);
      let cursor = first.y + first.h + gap;
      for (let i = 1; i < sorted.length - 1; i++) {
        sorted[i].nextY = snapVal(cursor);
        cursor += sorted[i].h + gap;
      }
    }

    const movedIds = new Set();
    for (const e of entries) {
      if (e.node.position.x !== e.nextX || e.node.position.y !== e.nextY) {
        movedIds.add(e.node.id);
      }
    }
    if (movedIds.size === 0) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    for (const e of entries) {
      if (movedIds.has(e.node.id)) {
        e.node.position = { x: e.nextX, y: e.nextY };
      }
    }
    for (const edge of this._workflow.edges) {
      if (edge.bend && (movedIds.has(edge.fromNode) || movedIds.has(edge.toNode))) {
        delete edge.bend;
      }
    }

    this._pushUndo(before);
    this._notify('layout');
    return true;
  }

  connect(fromNode, fromPort, toNode, toPort) {
    if (!this._workflow) return null;
    if (
      typeof fromNode !== 'string' || fromNode.length === 0 ||
      typeof fromPort !== 'string' || fromPort.length === 0 ||
      typeof toNode !== 'string' || toNode.length === 0 ||
      typeof toPort !== 'string' || toPort.length === 0
    ) {
      return null;
    }

    if (fromNode === toNode) return null;
    if (fromPort === 'exec.in' || OUTPUT_ONLY_PORTS.has(toPort)) return null;
    if (!this.getNode(fromNode) || !this.getNode(toNode)) return null;

    const isDuplicate = this._workflow.edges.some(
      e => e.fromNode === fromNode && e.fromPort === fromPort && e.toNode === toNode && e.toPort === toPort
    );
    if (isDuplicate) return null;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    this._workflow.edges = this._workflow.edges.filter(
      e => !(e.fromNode === fromNode && e.fromPort === fromPort)
    );

    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const edge = {
      id: this._nextUniqueId('e', existingEdgeIds),
      fromNode,
      fromPort,
      toNode,
      toPort
    };

    this._workflow.edges.push(edge);
    this._pushUndo(before);
    this._notify('graph');
    return edge;
  }

  updateEdge(edgeId, patch, recordHistory = true) {
    if (!this._workflow || !patch || typeof patch !== 'object') return null;
    const edge = this.getEdge(edgeId);
    if (!edge) return null;

    const applyPatch = () => {
      for (const [k, v] of Object.entries(patch)) {
        if (k === 'id' || k === 'fromNode' || k === 'fromPort' || k === 'toNode' || k === 'toPort') continue;
        if (v === undefined || v === null || v === '') {
          delete edge[k];
        } else {
          edge[k] = deepClone(v);
        }
      }
    };

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      applyPatch();
      if (serializeWorkflow(this._workflow) !== before) {
        this._pushUndo(before);
        this._notify('layout');
      }
    } else {
      if (this._pendingDragBefore === null) {
        this._pendingDragBefore = serializeWorkflow(this._workflow);
      }
      this._pendingDragKind = 'layout';
      this._pendingEditKey = null;
      applyPatch();
      this._dirtyFlag = true;
      this._dirtyStale = false;
      this._notify('layout', { dirtyStale: false });
    }

    return edge;
  }

  deleteEdge(edgeId) {
    if (!this._workflow || typeof edgeId !== 'string') return false;
    const exists = this._workflow.edges.some(e => e.id === edgeId);
    if (!exists) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.edges = this._workflow.edges.filter(e => e.id !== edgeId);
    this._pushUndo(before);
    this._notify();
    return true;
  }

  insertNodeOnEdge(edgeId, schema, position = { x: 200, y: 160 }, resilienceDefaults = null, options = null) {
    if (!this._workflow || !schema || typeof schema !== 'object') return null;
    const typeId = typeof schema.typeId === 'string' && schema.typeId.trim() !== ''
      ? schema.typeId.trim()
      : (typeof schema.type === 'string' ? schema.type.trim() : '');
    const ports = getInlineInsertPorts(schema);
    if (!typeId || !ports) return null;

    const edge = this.getEdge(edgeId);
    if (!edge) return null;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const opts = options && typeof options === 'object' ? options : {};
    const useAnchor = Boolean(opts.anchorPoint && Number.isFinite(opts.anchorPoint.x) && Number.isFinite(opts.anchorPoint.y));
    const anchor = useAnchor
      ? opts.anchorPoint
      : {
          x: position && Number.isFinite(position.x) ? position.x : 200,
          y: position && Number.isFinite(position.y) ? position.y : 160
        };
    const placement = computeInsertNodePlacement(this._workflow, edgeId, anchor, opts.measureFn, {
      snapToGrid: Boolean(opts.snapToGrid),
      autoNudge: opts.autoNudge !== false,
      centerAtAnchor: useAnchor,
      newNodeWidth: opts.newNodeWidth,
      newNodeHeight: opts.newNodeHeight,
      padding: opts.padding
    });
    const nodePos = placement ? placement.position : { x: Math.round(anchor.x), y: Math.round(anchor.y) };

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const config = {};
    for (const p of Array.isArray(schema.parameters) ? schema.parameters : []) {
      if (p && typeof p.key === 'string') {
        config[p.key] = p.defaultValue !== undefined ? deepClone(p.defaultValue) : '';
      }
    }

    const timeoutMs = resilienceDefaults && Number.isFinite(resilienceDefaults.timeoutMs) ? resilienceDefaults.timeoutMs : 10000;
    const maxRetries = resilienceDefaults && Number.isFinite(resilienceDefaults.maxRetries) ? resilienceDefaults.maxRetries : 0;

    const newNode = {
      id: this._nextUniqueId('n', existingNodeIds),
      type: typeId,
      label: typeof schema.displayName === 'string' && schema.displayName.length > 0 ? schema.displayName : typeId,
      position: { x: nodePos.x, y: nodePos.y },
      config,
      resilience: { timeoutMs, maxRetries, retryDelayMs: 500 }
    };

    if (placement && placement.nudges.size > 0) {
      const nudgedDeltaById = new Map();
      for (const n of this._workflow.nodes) {
        const nextPos = placement.nudges.get(n.id);
        if (nextPos) {
          nudgedDeltaById.set(n.id, {
            dx: nextPos.x - n.position.x,
            dy: nextPos.y - n.position.y
          });
          n.position = { x: nextPos.x, y: nextPos.y };
        }
      }
      for (const existingEdge of this._workflow.edges) {
        if (!existingEdge.bend || existingEdge.id === edgeId) continue;
        const fromDelta = nudgedDeltaById.get(existingEdge.fromNode);
        const toDelta = nudgedDeltaById.get(existingEdge.toNode);
        if (fromDelta && toDelta && fromDelta.dx === toDelta.dx && fromDelta.dy === toDelta.dy) {
          existingEdge.bend = {
            x: Math.round(existingEdge.bend.x + fromDelta.dx),
            y: Math.round(existingEdge.bend.y + fromDelta.dy)
          };
        } else if (fromDelta || toDelta) {
          delete existingEdge.bend;
        }
      }
    }

    const incomingEdge = {
      id: this._nextUniqueId('e', existingEdgeIds),
      fromNode: edge.fromNode,
      fromPort: edge.fromPort,
      toNode: newNode.id,
      toPort: ports.inPort
    };
    if (typeof edge.routing === 'string' && edge.routing.length > 0) {
      incomingEdge.routing = edge.routing;
    }
    if (typeof edge.aboveNodes === 'boolean') {
      incomingEdge.aboveNodes = edge.aboveNodes;
    }

    const outgoingEdge = {
      id: this._nextUniqueId('e', existingEdgeIds),
      fromNode: newNode.id,
      fromPort: ports.outPort,
      toNode: edge.toNode,
      toPort: edge.toPort
    };

    this._workflow.nodes.push(newNode);
    this._workflow.edges = this._workflow.edges.filter(e => e.id !== edgeId);
    this._workflow.edges.push(incomingEdge);
    this._workflow.edges.push(outgoingEdge);

    this._pushUndo(before);
    this._notify();
    return newNode;
  }

  /**
   * Create a new node at a collision-free position relative to `source`
   * (`{ nodeId, portId, dir: 'in' | 'out' }`) and connect it in 1 atomic undo step.
   */
  addAndConnectNode(source, schema, options = {}) {
    if (!this._workflow || !source || typeof source !== 'object' || !schema || typeof schema !== 'object') {
      return null;
    }

    const { nodeId, portId, dir } = source;
    if (
      typeof nodeId !== 'string' || nodeId.length === 0 ||
      typeof portId !== 'string' || portId.length === 0 ||
      (dir !== 'in' && dir !== 'out')
    ) {
      return null;
    }

    if (!this.getNode(nodeId)) return null;

    const typeId = typeof schema.typeId === 'string' && schema.typeId.trim() !== ''
      ? schema.typeId.trim()
      : (typeof schema.type === 'string' ? schema.type.trim() : '');
    if (!typeId || typeId === 'core.start') return null;

    const rawInputs = Array.isArray(schema.execInputs) ? schema.execInputs : [];
    const rawOutputs = Array.isArray(schema.execOutputs) ? schema.execOutputs : [];

    let newInPort = '';
    let newOutPort = '';
    if (dir === 'out') {
      newInPort = rawInputs.map(extractPortId).find(id => id.length > 0) || '';
      if (!newInPort) return null;
    } else {
      newOutPort = rawOutputs.map(extractPortId).find(id => id.length > 0 && id !== 'exec.error') || '';
      if (!newOutPort) return null;
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const opts = options && typeof options === 'object' ? options : {};
    const pos = computeConnectedNodePosition(this._workflow, source, schema, opts.measureFn, {
      snapToGrid: Boolean(opts.snapToGrid)
    });

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const config = {};
    for (const p of Array.isArray(schema.parameters) ? schema.parameters : []) {
      if (p && typeof p.key === 'string') {
        config[p.key] = p.defaultValue !== undefined ? deepClone(p.defaultValue) : '';
      }
    }

    const timeoutMs = Number.isFinite(opts.timeoutMs) ? opts.timeoutMs : 10000;
    const maxRetries = Number.isFinite(opts.maxRetries) ? opts.maxRetries : 0;

    const newNode = {
      id: this._nextUniqueId('n', existingNodeIds),
      type: typeId,
      label: typeof schema.displayName === 'string' && schema.displayName.length > 0 ? schema.displayName : typeId,
      position: { x: pos.x, y: pos.y },
      config,
      resilience: { timeoutMs, maxRetries, retryDelayMs: 500 }
    };

    const fromNode = dir === 'out' ? nodeId : newNode.id;
    const fromPort = dir === 'out' ? portId : newOutPort;
    const toNode = dir === 'out' ? newNode.id : nodeId;
    const toPort = dir === 'out' ? newInPort : portId;

    this._workflow.nodes.push(newNode);
    if (dir === 'out') {
      this._workflow.edges = this._workflow.edges.filter(
        e => !(e.fromNode === fromNode && e.fromPort === fromPort)
      );
    }

    const edge = {
      id: this._nextUniqueId('e', existingEdgeIds),
      fromNode,
      fromPort,
      toNode,
      toPort
    };
    this._workflow.edges.push(edge);

    this._pushUndo(before);
    this._notify();
    return { node: newNode, edge };
  }

  /**
   * Disconnect all edges attached to a specific node port in 1 atomic undo step.
   */
  disconnectPort(nodeId, portId, dir) {
    if (
      !this._workflow ||
      typeof nodeId !== 'string' || nodeId.length === 0 ||
      typeof portId !== 'string' || portId.length === 0 ||
      (dir !== 'in' && dir !== 'out')
    ) {
      return 0;
    }

    const matches = (e) => (
      dir === 'out'
        ? (e.fromNode === nodeId && e.fromPort === portId)
        : (e.toNode === nodeId && e.toPort === portId)
    );

    const removeCount = this._workflow.edges.reduce((acc, e) => acc + (matches(e) ? 1 : 0), 0);
    if (removeCount === 0) return 0;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.edges = this._workflow.edges.filter(e => !matches(e));
    this._pushUndo(before);
    this._notify();
    return removeCount;
  }

  applyAutoLayout(positionsMap, clearBends = true) {
    if (!this._workflow || !positionsMap) return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const affectedIds = new Set();

    for (const n of this._workflow.nodes) {
      const p = positionsMap instanceof Map ? positionsMap.get(n.id) : positionsMap[n.id];
      if (p && Number.isFinite(p.x) && Number.isFinite(p.y)) {
        n.position = { x: Math.round(p.x), y: Math.round(p.y) };
        affectedIds.add(n.id);
      }
    }
    if (clearBends && affectedIds.size > 0) {
      for (const e of this._workflow.edges) {
        if (e.bend && (affectedIds.has(e.fromNode) || affectedIds.has(e.toNode))) {
          delete e.bend;
        }
      }
    }

    if (serializeWorkflow(this._workflow) !== before) {
      this._pushUndo(before);
      this._notify('layout');
      return true;
    }
    return false;
  }

  copyNodes(nodeIds) {
    const empty = { format: 'aetherflow.nodes.v1', nodes: [], edges: [] };
    if (!this._workflow) return empty;

    const selectedSet = toIdSet(nodeIds);

    const copiedNodes = this._workflow.nodes
      .filter(n => selectedSet.has(n.id) && n.type !== 'core.start')
      .map(n => deepClone(n));

    const copiedIds = new Set(copiedNodes.map(n => n.id));
    const copiedEdges = this._workflow.edges
      .filter(e => copiedIds.has(e.fromNode) && copiedIds.has(e.toNode))
      .map(e => deepClone(e));

    return {
      format: 'aetherflow.nodes.v1',
      nodes: copiedNodes,
      edges: copiedEdges
    };
  }

  pasteNodes(clipboard, offset = { x: 40, y: 40 }) {
    if (!this._workflow || !clipboard || !Array.isArray(clipboard.nodes)) {
      return { nodes: [], edges: [] };
    }

    const sourceNodes = clipboard.nodes.filter(n => n && typeof n === 'object' && n.type !== 'core.start');
    if (sourceNodes.length === 0) {
      return { nodes: [], edges: [] };
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const { x: dx, y: dy } = normalizeOffset(offset);

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const idMap = new Map();
    const addedNodes = [];
    const addedEdges = [];

    for (const src of sourceNodes) {
      const cloned = deepClone(src);
      const newId = this._nextUniqueId('n', existingNodeIds);
      if (typeof src.id === 'string') {
        idMap.set(src.id, newId);
      }
      cloned.id = newId;
      const basePos = cloned.position && typeof cloned.position === 'object' ? cloned.position : { x: 0, y: 0 };
      cloned.position = {
        x: Math.round((Number.isFinite(basePos.x) ? basePos.x : 0) + dx),
        y: Math.round((Number.isFinite(basePos.y) ? basePos.y : 0) + dy)
      };
      if (!cloned.config || typeof cloned.config !== 'object') cloned.config = {};
      if (!cloned.resilience || typeof cloned.resilience !== 'object') {
        cloned.resilience = { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
      }

      this._workflow.nodes.push(cloned);
      addedNodes.push(cloned);
    }

    const usedOutPorts = new Set();
    for (const srcEdge of Array.isArray(clipboard.edges) ? clipboard.edges : []) {
      if (!srcEdge) continue;
      const newFrom = idMap.get(srcEdge.fromNode);
      const newTo = idMap.get(srcEdge.toNode);
      if (!newFrom || !newTo || newFrom === newTo) continue;
      if (typeof srcEdge.fromPort !== 'string' || typeof srcEdge.toPort !== 'string') continue;

      const outKey = `${newFrom}::${srcEdge.fromPort}`;
      if (usedOutPorts.has(outKey)) continue;
      usedOutPorts.add(outKey);

      const newEdge = {
        id: this._nextUniqueId('e', existingEdgeIds),
        fromNode: newFrom,
        fromPort: srcEdge.fromPort,
        toNode: newTo,
        toPort: srcEdge.toPort
      };
      if (typeof srcEdge.routing === 'string' && srcEdge.routing.length > 0) {
        newEdge.routing = srcEdge.routing;
      }
      if (typeof srcEdge.color === 'string' && srcEdge.color.length > 0) {
        newEdge.color = srcEdge.color;
      }
      if (typeof srcEdge.label === 'string' && srcEdge.label.length > 0) {
        newEdge.label = srcEdge.label;
      }
      if (typeof srcEdge.aboveNodes === 'boolean') {
        newEdge.aboveNodes = srcEdge.aboveNodes;
      }
      if (typeof srcEdge.loopSide === 'string' && srcEdge.loopSide.length > 0) {
        newEdge.loopSide = srcEdge.loopSide;
      }
      if (srcEdge.bend && Number.isFinite(srcEdge.bend.x) && Number.isFinite(srcEdge.bend.y)) {
        newEdge.bend = {
          x: Math.round(srcEdge.bend.x + dx),
          y: Math.round(srcEdge.bend.y + dy)
        };
      }
      this._workflow.edges.push(newEdge);
      addedEdges.push(newEdge);
    }

    this._pushUndo(before);
    this._notify();
    return { nodes: addedNodes, edges: addedEdges };
  }

  duplicateNodes(nodeIds, offset = { x: 40, y: 40 }) {
    const clip = this.copyNodes(nodeIds);
    return this.pasteNodes(clip, offset);
  }

  addVariable(name, def = {}) {
    if (!this._workflow || typeof name !== 'string') return false;
    const key = name.trim();
    if (!isValidVariableName(key)) return false;
    if (Object.prototype.hasOwnProperty.call(this._workflow.variables, key)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.variables[key] = normalizeVariableDef(key, def);
    this._pushUndo(before);
    this._dirtyStale = true;
    this._notify('graph');
    return true;
  }

  renameVariable(oldName, newName) {
    if (!this._workflow || typeof oldName !== 'string' || typeof newName !== 'string') return false;
    const trimmedNew = newName.trim();
    if (!isValidVariableName(trimmedNew) || trimmedNew === oldName) return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, oldName)) return false;
    if (Object.prototype.hasOwnProperty.call(this._workflow.variables, trimmedNew)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const rebuilt = {};
    for (const [k, v] of Object.entries(this._workflow.variables)) {
      if (k === oldName) {
        const updated = deepClone(v);
        if (!updated.label || updated.label === oldName) {
          updated.label = trimmedNew;
        }
        rebuilt[trimmedNew] = updated;
      } else {
        rebuilt[k] = v;
      }
    }
    this._workflow.variables = rebuilt;

    this._pushUndo(before);
    this._dirtyStale = true;
    this._notify('graph');
    return true;
  }

  /**
   * Atomically rename and update an existing variable in a single undo entry.
   */
  saveVariable(oldName, newName, patch) {
    if (!this._workflow || typeof oldName !== 'string' || typeof newName !== 'string' || !patch || typeof patch !== 'object') {
      return false;
    }
    const trimmedNew = newName.trim();
    if (!isValidVariableName(trimmedNew)) return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, oldName)) return false;
    if (trimmedNew !== oldName && Object.prototype.hasOwnProperty.call(this._workflow.variables, trimmedNew)) {
      return false;
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const current = this._workflow.variables[oldName];
    const nextType = patch.type !== undefined && VALID_VAR_TYPES.has(patch.type)
      ? patch.type
      : (VALID_VAR_TYPES.has(current.type) ? current.type : 'string');
    const rawDefault = Object.prototype.hasOwnProperty.call(patch, 'default')
      ? patch.default
      : current.default;
    const rawLabel = typeof patch.label === 'string' && patch.label.trim() !== ''
      ? patch.label
      : ((current.label && current.label !== oldName) ? current.label : trimmedNew);

    const nextDef = normalizeVariableDef(trimmedNew, {
      type: nextType,
      default: rawDefault,
      exposed: patch.exposed !== undefined ? Boolean(patch.exposed) : Boolean(current.exposed),
      label: rawLabel,
      direction: patch.direction !== undefined ? patch.direction : current.direction,
      required: patch.required !== undefined ? Boolean(patch.required) : Boolean(current.required),
      description: patch.description !== undefined ? patch.description : current.description
    });

    const rebuilt = {};
    for (const [k, v] of Object.entries(this._workflow.variables)) {
      if (k === oldName) {
        rebuilt[trimmedNew] = nextDef;
      } else {
        rebuilt[k] = v;
      }
    }
    this._workflow.variables = rebuilt;

    if (serializeWorkflow(this._workflow) !== before) {
      this._pushUndo(before);
      this._dirtyStale = true;
      this._notify('graph');
    }
    return true;
  }

  updateVariable(name, patch) {
    return this.saveVariable(name, name, patch);
  }

  deleteVariable(name) {
    if (!this._workflow || typeof name !== 'string') return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, name)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    delete this._workflow.variables[name];
    this._pushUndo(before);
    this._dirtyStale = true;
    this._notify('graph');
    return true;
  }

  renameWorkflow(name) {
    const next = String(name || '').trim();
    if (!this._workflow || !next || this._workflow.name === next) return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.name = next;
    this._pushUndo(before);
    this._dirtyStale = true;
    this._notify('graph');
    return true;
  }

  updateWorkflowMeta(patch) {
    if (!this._workflow || !patch || typeof patch !== 'object') return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    if (typeof patch.name === 'string' && patch.name.trim() !== '') {
      this._workflow.name = patch.name.trim();
    }
    if (typeof patch.description === 'string') {
      this._workflow.description = patch.description;
    }
    if (serializeWorkflow(this._workflow) !== before) {
      this._pushUndo(before);
      this._dirtyStale = true;
      this._notify('graph');
      return true;
    }
    return false;
  }

  getAnnotation(id) {
    if (!this._workflow || !Array.isArray(this._workflow.annotations) || typeof id !== 'string') return null;
    return this._workflow.annotations.find(a => a && a.id === id) || null;
  }

  addAnnotation({
    kind = 'note',
    title = '',
    text = '',
    position = { x: 200, y: 140 },
    width,
    height,
    color
  } = {}) {
    if (!this._workflow) return null;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    if (!Array.isArray(this._workflow.annotations)) {
      this._workflow.annotations = [];
    }
    const existingIds = new Set(this._workflow.annotations.filter(a => a && a.id).map(a => a.id));
    const safeKind = kind === 'frame' ? 'frame' : 'note';
    const defaultW = safeKind === 'frame' ? 460 : 240;
    const defaultH = safeKind === 'frame' ? 280 : 140;
    const safeColor = typeof color === 'string' && ANNOTATION_COLORS.includes(color)
      ? color
      : (safeKind === 'frame' ? 'indigo' : 'amber');

    const annotation = {
      id: this._nextUniqueId(safeKind === 'frame' ? 'f' : 'a', existingIds),
      kind: safeKind,
      title: typeof title === 'string' ? title : (safeKind === 'frame' ? 'Group Frame' : 'Note'),
      text: typeof text === 'string' ? text : '',
      position: {
        x: position && Number.isFinite(position.x) ? Math.round(position.x) : 200,
        y: position && Number.isFinite(position.y) ? Math.round(position.y) : 140
      },
      width: Number.isFinite(width) ? Math.max(140, Math.round(width)) : defaultW,
      height: Number.isFinite(height) ? Math.max(80, Math.round(height)) : defaultH,
      color: safeColor
    };

    this._workflow.annotations.push(annotation);
    this._pushUndo(before);
    this._dirtyStale = true;
    this._notify('layout');
    return annotation;
  }

  updateAnnotation(id, patch, recordHistory = true) {
    const ann = this.getAnnotation(id);
    if (!ann || !patch || typeof patch !== 'object') return false;

    let before = null;
    if (recordHistory) {
      this._flushPendingDrag();
      before = serializeWorkflow(this._workflow);
    } else {
      if (this._pendingDragBefore === null) this._pendingDragBefore = serializeWorkflow(this._workflow);
      this._pendingDragKind = 'layout';
      this._pendingEditKey = null;
    }

    if (typeof patch.kind === 'string' && (patch.kind === 'note' || patch.kind === 'frame')) {
      ann.kind = patch.kind;
    }
    if (typeof patch.title === 'string') ann.title = patch.title;
    if (typeof patch.text === 'string') ann.text = patch.text;
    if (typeof patch.color === 'string' && ANNOTATION_COLORS.includes(patch.color)) {
      ann.color = patch.color;
    } else if (patch.color === null) {
      delete ann.color;
    }
    if (patch.position && Number.isFinite(patch.position.x) && Number.isFinite(patch.position.y)) {
      ann.position = { x: Math.round(patch.position.x), y: Math.round(patch.position.y) };
    }
    if (Number.isFinite(patch.width)) ann.width = Math.max(140, Math.round(patch.width));
    if (Number.isFinite(patch.height)) ann.height = Math.max(80, Math.round(patch.height));

    if (recordHistory) {
      if (serializeWorkflow(this._workflow) !== before) {
        this._pushUndo(before);
        this._dirtyStale = true;
        this._notify('layout');
        return true;
      }
      return false;
    }

    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  moveAnnotation(id, x, y, recordHistory = true) {
    const ann = this.getAnnotation(id);
    if (!ann || !Number.isFinite(x) || !Number.isFinite(y)) return false;
    const rx = Math.round(x);
    const ry = Math.round(y);
    if (ann.position && ann.position.x === rx && ann.position.y === ry) return false;

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      ann.position = { x: rx, y: ry };
      this._pushUndo(before);
      this._dirtyStale = true;
      this._notify('layout');
      return true;
    }

    if (this._pendingDragBefore === null) this._pendingDragBefore = serializeWorkflow(this._workflow);
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    ann.position = { x: rx, y: ry };
    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  moveAnnotationWithNodes(id, x, y, nodePositionsMap = null, recordHistory = true) {
    const ann = this.getAnnotation(id);
    if (!ann || !Number.isFinite(x) || !Number.isFinite(y)) return false;

    const rx = Math.round(x);
    const ry = Math.round(y);
    let before = null;
    if (recordHistory) {
      this._flushPendingDrag();
      before = serializeWorkflow(this._workflow);
    } else {
      if (this._pendingDragBefore === null) this._pendingDragBefore = serializeWorkflow(this._workflow);
      this._pendingDragKind = 'layout';
      this._pendingEditKey = null;
    }

    ann.position = { x: rx, y: ry };
    if (nodePositionsMap) {
      const entries = nodePositionsMap instanceof Map
        ? Array.from(nodePositionsMap.entries())
        : Object.entries(nodePositionsMap);
      for (const [nodeId, p] of entries) {
        if (!p || !Number.isFinite(p.x) || !Number.isFinite(p.y)) continue;
        const node = this.getNode(nodeId);
        if (node) {
          node.position = { x: Math.round(p.x), y: Math.round(p.y) };
        }
      }
    }

    if (recordHistory) {
      if (serializeWorkflow(this._workflow) !== before) {
        this._pushUndo(before);
        this._dirtyStale = true;
        this._notify('layout');
        return true;
      }
      return false;
    }

    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  resizeAnnotation(id, width, height, recordHistory = true) {
    const ann = this.getAnnotation(id);
    if (!ann || !Number.isFinite(width) || !Number.isFinite(height)) return false;
    const rw = Math.max(140, Math.round(width));
    const rh = Math.max(80, Math.round(height));
    if (ann.width === rw && ann.height === rh) return false;

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      ann.width = rw;
      ann.height = rh;
      this._pushUndo(before);
      this._dirtyStale = true;
      this._notify('layout');
      return true;
    }

    if (this._pendingDragBefore === null) this._pendingDragBefore = serializeWorkflow(this._workflow);
    this._pendingDragKind = 'layout';
    this._pendingEditKey = null;
    ann.width = rw;
    ann.height = rh;
    this._dirtyFlag = true;
    this._dirtyStale = false;
    this._notify('layout', { dirtyStale: false });
    return true;
  }

  deleteAnnotation(id) {
    if (!this._workflow || !Array.isArray(this._workflow.annotations) || typeof id !== 'string') return false;
    const idx = this._workflow.annotations.findIndex(a => a && a.id === id);
    if (idx === -1) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.annotations.splice(idx, 1);
    if (this._workflow.annotations.length === 0) {
      delete this._workflow.annotations;
    }
    this._pushUndo(before);
    this._notify();
    return true;
  }

  setTriggersEnabled(enabled) {
    if (!this._workflow) return false;
    const next = Boolean(enabled);
    if (Boolean(this._workflow.triggersEnabled) === next) return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.triggersEnabled = next;
    this._pushUndo(before);
    this._notify();
    return true;
  }

  addTrigger(trigger = {}) {
    if (!this._workflow) return null;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const list = Array.isArray(this._workflow.triggers) ? this._workflow.triggers : [];
    const existingIds = new Set(list.map((t) => t.id));
    let idx = list.length + 1;
    let candidate = trigger && typeof trigger.id === 'string' && trigger.id.trim() !== ''
      ? trigger.id.trim()
      : `trig_${idx}`;
    while (existingIds.has(candidate)) {
      idx++;
      candidate = `trig_${idx}`;
    }
    const normalized = normalizeTrigger({ ...trigger, id: candidate }, idx);
    this._workflow.triggers = [...list, normalized];
    this._pushUndo(before);
    this._notify();
    return normalized;
  }

  updateTrigger(triggerId, patch = {}) {
    if (!this._workflow || !Array.isArray(this._workflow.triggers)) return false;
    const idx = this._workflow.triggers.findIndex((t) => t.id === triggerId);
    if (idx < 0) return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const next = normalizeTrigger({ ...this._workflow.triggers[idx], ...patch, id: triggerId }, idx + 1);
    this._workflow.triggers[idx] = next;
    this._pushUndo(before);
    this._notify();
    return true;
  }

  removeTrigger(triggerId) {
    if (!this._workflow || !Array.isArray(this._workflow.triggers)) return false;
    const next = this._workflow.triggers.filter((t) => t.id !== triggerId);
    if (next.length === this._workflow.triggers.length) return false;
    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    if (next.length === 0) delete this._workflow.triggers;
    else this._workflow.triggers = next;
    this._pushUndo(before);
    this._notify();
    return true;
  }
}

/**
 * Pure normalizer for `extensions.list`, `extensions.reloadPacks`, and `extensions.changed` payloads.
 */
export function normalizeExtensionListPayload(raw) {
  const packsDirectory = raw && typeof raw.packsDirectory === 'string' ? raw.packsDirectory : '';
  const items = Array.isArray(raw && raw.extensions)
    ? raw.extensions
    : (Array.isArray(raw) ? raw : []);

  const extensions = items
    .filter((ext) => ext && typeof ext === 'object')
    .map((ext) => {
      const statusRaw = String(ext.status || 'Faulted').trim();
      const status = statusRaw === 'Active' || statusRaw === 'PluginMissing' || statusRaw === 'Faulted'
        ? statusRaw
        : 'Faulted';
      const tierRaw = String(ext.tier || 'tier1-pack').trim();
      const namespaces = Array.isArray(ext.stateNamespaces)
        ? ext.stateNamespaces.filter((n) => typeof n === 'string' && n.trim() !== '').map((n) => n.trim())
        : [];
      return {
        id: String(ext.id || ext.sourceFile || 'unknown').trim(),
        name: String(ext.name || ext.id || 'Unnamed Pack').trim(),
        version: String(ext.version || '1.0.0').trim(),
        tier: tierRaw,
        tierLabel: tierRaw === 'tier3-addon' ? 'Tier 3 Addon' : 'Tier 1 Pack',
        status,
        requiredPlugin: ext.requiredPlugin ? String(ext.requiredPlugin).trim() : null,
        nodeCount: Math.max(0, Number.isFinite(Number(ext.nodeCount)) ? Math.trunc(Number(ext.nodeCount)) : 0),
        stateFieldCount: Math.max(0, Number.isFinite(Number(ext.stateFieldCount)) ? Math.trunc(Number(ext.stateFieldCount)) : 0),
        stateNamespaces: namespaces,
        sourceFile: ext.sourceFile ? String(ext.sourceFile).trim() : null,
        error: ext.error ? String(ext.error).trim() : null
      };
    });

  return { packsDirectory, extensions };
}

/**
 * Aggregate counts across normalized extension entries for the Settings -> Extensions & Packs summary strip.
 */
export function summarizeExtensions(extensions) {
  const list = Array.isArray(extensions) ? extensions : [];
  let active = 0;
  let pluginMissing = 0;
  let faulted = 0;
  let totalNodes = 0;
  let totalStateFields = 0;

  for (const ext of list) {
    if (!ext) continue;
    if (ext.status === 'Active') active++;
    else if (ext.status === 'PluginMissing') pluginMissing++;
    else faulted++;
    totalNodes += Math.max(0, Number(ext.nodeCount) || 0);
    totalStateFields += Math.max(0, Number(ext.stateFieldCount) || 0);
  }

  return {
    total: list.length,
    active,
    pluginMissing,
    faulted,
    totalNodes,
    totalStateFields
  };
}

/**
 * Pure normalizer for `extensions.listSamplePacks` and bundled sample pack lists.
 */
export function normalizeSamplePacksPayload(raw) {
  const items = Array.isArray(raw && raw.samples)
    ? raw.samples
    : (Array.isArray(raw) ? raw : []);

  return items
    .filter((s) => s && typeof s === 'object' && typeof s.packId === 'string' && s.packId.trim() !== '')
    .map((s) => ({
      packId: String(s.packId).trim(),
      name: String(s.name || s.packId).trim(),
      version: String(s.version || '1.0.0').trim(),
      description: String(s.description || '').trim(),
      requiredPlugin: s.requiredPlugin ? String(s.requiredPlugin).trim() : null,
      nodeCount: Math.max(0, Number.isFinite(Number(s.nodeCount)) ? Math.trunc(Number(s.nodeCount)) : 0),
      stateFieldCount: Math.max(0, Number.isFinite(Number(s.stateFieldCount)) ? Math.trunc(Number(s.stateFieldCount)) : 0),
      fileName: String(s.fileName || `${String(s.packId).trim()}.pack.json`).trim(),
      installed: Boolean(s.installed)
    }));
}

