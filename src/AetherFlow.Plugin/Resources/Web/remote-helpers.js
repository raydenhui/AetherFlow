// Pure zero-DOM helpers for the AetherFlow LAN Phone Remote (/remote).
// No DOM, storage, or browser globals are referenced directly so this module runs offline under node --test
// and stays self-contained without importing studio-only modules blocked on the remote scope.

export const REMOTE_TABS = Object.freeze(['live', 'workflows', 'triggers', 'executions', 'game']);
export const REMOTE_THEMES = Object.freeze(['auto', 'dark', 'light']);
export const REMOTE_DENSITIES = Object.freeze(['comfortable', 'compact']);
export const REMOTE_LAUNCH_MODES = Object.freeze(['live', 'dryRun', 'startPaused']);
export const REMOTE_LOG_FONT_SIZES = Object.freeze(['sm', 'md', 'lg']);
export const REMOTE_LANGUAGES = Object.freeze(['auto', 'en', 'zh-TW', 'zh-CN', 'ja']);
export const MAX_PINNED_WORKFLOWS = 32;

const SENSITIVE_AUTH_PARAMS = ['pair', 'deviceToken', 'token'];
const LOG_SEVERITY_RANK = Object.freeze({
  DEBUG: 0,
  TRACE: 0,
  INFO: 1,
  WARN: 2,
  WARNING: 2,
  ERROR: 3,
  FATAL: 4
});

function deviceTokenKey(host) {
  return `aetherflow.remote.deviceToken:${String(host || '')}`;
}

function studioTokenKey(host) {
  return `aetherflow.remote.studioToken:${String(host || '')}`;
}

function prefsKey(host) {
  return `aetherflow.remote.prefs:${String(host || '')}`;
}

function safeGet(storage, key) {
  if (!storage || typeof storage.getItem !== 'function') return '';
  try {
    return String(storage.getItem(key) || '').trim();
  } catch {
    return '';
  }
}

function safeSet(storage, key, value) {
  if (!storage || typeof storage.setItem !== 'function') return false;
  try {
    storage.setItem(key, String(value));
    return true;
  } catch {
    return false;
  }
}

function safeRemove(storage, key) {
  if (!storage || typeof storage.removeItem !== 'function') return false;
  try {
    storage.removeItem(key);
    return true;
  } catch {
    return false;
  }
}

export function persistRemoteDeviceToken(storage, host, deviceToken) {
  const clean = String(deviceToken || '').trim();
  if (!clean) return false;
  return safeSet(storage, deviceTokenKey(host), clean);
}

export function clearRemoteAuthTokens(storage, host) {
  safeRemove(storage, deviceTokenKey(host));
  safeRemove(storage, studioTokenKey(host));
}

/**
 * Extracts pairing code, persisted device token, or loopback studio token from query params,
 * strips sensitive auth params via replaceUrl, and falls back to per-host stored tokens.
 */
export function extractRemoteAuthParams({
  search = '',
  pathname = '/remote',
  hash = '',
  host = '',
  storage = null,
  replaceUrl = null
} = {}) {
  const rawSearch = typeof search === 'string' ? search : '';
  const params = new URLSearchParams(rawSearch);
  const hasAny = SENSITIVE_AUTH_PARAMS.some((k) => params.has(k));

  const urlPair = (params.get('pair') || '').trim();
  const urlDeviceToken = (params.get('deviceToken') || '').trim();
  const urlStudioToken = (params.get('token') || '').trim();

  if (hasAny) {
    for (const key of SENSITIVE_AUTH_PARAMS) {
      params.delete(key);
    }
    const qs = params.toString();
    const cleanPath = pathname || '/remote';
    const cleanUrl = `${cleanPath}${qs ? `?${qs}` : ''}${hash || ''}`;
    if (typeof replaceUrl === 'function') {
      try {
        replaceUrl(cleanUrl);
      } catch {
        // Ignore restricted history API contexts.
      }
    }
  }

  if (urlPair) {
    return { mode: 'pair', pair: urlPair, deviceToken: '', token: '' };
  }

  if (urlDeviceToken) {
    persistRemoteDeviceToken(storage, host, urlDeviceToken);
    return { mode: 'device', pair: '', deviceToken: urlDeviceToken, token: '' };
  }

  if (urlStudioToken) {
    safeSet(storage, studioTokenKey(host), urlStudioToken);
    return { mode: 'loopback', pair: '', deviceToken: '', token: urlStudioToken };
  }

  const storedDeviceToken = safeGet(storage, deviceTokenKey(host));
  if (storedDeviceToken) {
    return { mode: 'device', pair: '', deviceToken: storedDeviceToken, token: '' };
  }

  const storedStudioToken = safeGet(storage, studioTokenKey(host));
  if (storedStudioToken) {
    return { mode: 'loopback', pair: '', deviceToken: '', token: storedStudioToken };
  }

  return { mode: 'none', pair: '', deviceToken: '', token: '' };
}

export function buildRemoteWsUrl(protocol, host, auth, deviceLabel = '') {
  const cleanHost = String(host || '').trim();
  if (!cleanHost || !auth || typeof auth !== 'object') return '';
  const wsProtocol = protocol === 'https:' ? 'wss:' : 'ws:';

  const pair = String(auth.pair || '').trim();
  if (pair) {
    const label = String(deviceLabel || '').trim().slice(0, 32);
    const labelQs = label ? `&label=${encodeURIComponent(label)}` : '';
    return `${wsProtocol}//${cleanHost}/ws?pair=${encodeURIComponent(pair)}${labelQs}`;
  }

  const deviceToken = String(auth.deviceToken || '').trim();
  if (deviceToken) {
    return `${wsProtocol}//${cleanHost}/ws?deviceToken=${encodeURIComponent(deviceToken)}`;
  }

  const token = String(auth.token || '').trim();
  if (token) {
    return `${wsProtocol}//${cleanHost}/ws?token=${encodeURIComponent(token)}`;
  }

  return '';
}

export function defaultRemotePrefs() {
  return {
    theme: 'auto',
    language: 'auto',
    density: 'comfortable',
    defaultLaunchMode: 'live',
    haptics: true,
    audioChime: false,
    wakeLock: false,
    logFontSize: 'md',
    pinnedWorkflowIds: [],
    favoriteTab: 'live',
    autoFollowLogs: true,
    confirmBeforeArm: true,
    confirmBeforeLiveRun: false
  };
}

function pickEnum(value, allowed, fallback) {
  const s = typeof value === 'string' ? value.trim() : '';
  return allowed.includes(s) ? s : fallback;
}

export function normalizeRemotePrefs(raw) {
  const base = defaultRemotePrefs();
  if (!raw || typeof raw !== 'object') return base;

  const pinned = [];
  if (Array.isArray(raw.pinnedWorkflowIds)) {
    const seen = new Set();
    for (const item of raw.pinnedWorkflowIds) {
      if (typeof item !== 'string') continue;
      const id = item.trim();
      if (!id || seen.has(id)) continue;
      seen.add(id);
      pinned.push(id);
      if (pinned.length >= MAX_PINNED_WORKFLOWS) break;
    }
  }

  return {
    theme: pickEnum(raw.theme, REMOTE_THEMES, base.theme),
    language: pickEnum(raw.language, REMOTE_LANGUAGES, base.language),
    density: pickEnum(raw.density, REMOTE_DENSITIES, base.density),
    defaultLaunchMode: pickEnum(raw.defaultLaunchMode, REMOTE_LAUNCH_MODES, base.defaultLaunchMode),
    haptics: typeof raw.haptics === 'boolean' ? raw.haptics : base.haptics,
    audioChime: typeof raw.audioChime === 'boolean' ? raw.audioChime : base.audioChime,
    wakeLock: typeof raw.wakeLock === 'boolean' ? raw.wakeLock : base.wakeLock,
    logFontSize: pickEnum(raw.logFontSize, REMOTE_LOG_FONT_SIZES, base.logFontSize),
    pinnedWorkflowIds: pinned,
    favoriteTab: pickEnum(raw.favoriteTab, REMOTE_TABS, base.favoriteTab),
    autoFollowLogs: typeof raw.autoFollowLogs === 'boolean' ? raw.autoFollowLogs : base.autoFollowLogs,
    confirmBeforeArm: typeof raw.confirmBeforeArm === 'boolean' ? raw.confirmBeforeArm : base.confirmBeforeArm,
    confirmBeforeLiveRun: typeof raw.confirmBeforeLiveRun === 'boolean' ? raw.confirmBeforeLiveRun : base.confirmBeforeLiveRun
  };
}

export function loadRemotePrefs(storage, host) {
  const raw = safeGet(storage, prefsKey(host));
  if (!raw) return defaultRemotePrefs();
  try {
    return normalizeRemotePrefs(JSON.parse(raw));
  } catch {
    return defaultRemotePrefs();
  }
}

export function saveRemotePrefs(storage, host, prefs) {
  const normalized = normalizeRemotePrefs(prefs);
  safeSet(storage, prefsKey(host), JSON.stringify(normalized));
  return normalized;
}

export function resolveEffectiveTheme(prefTheme, systemPrefersLight = false, serverTheme = 'dark') {
  if (prefTheme === 'light' || prefTheme === 'dark') return prefTheme;
  if (serverTheme === 'light' || serverTheme === 'dark') {
    return systemPrefersLight ? 'light' : serverTheme;
  }
  return systemPrefersLight ? 'light' : 'dark';
}

export function formatI18nText(strings, key, fallback, args = null) {
  const raw = strings && typeof strings === 'object' && typeof strings[key] === 'string' && strings[key].length > 0
    ? strings[key]
    : fallback;
  if (!Array.isArray(args) || args.length === 0) return raw;
  return raw.replace(/\{(\d+)\}/g, (match, idxStr) => {
    const idx = Number(idxStr);
    return Number.isInteger(idx) && idx >= 0 && idx < args.length ? String(args[idx]) : match;
  });
}

export function escapeHtml(value) {
  return String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;',
    '<': '&lt;',
    '>': '&gt;',
    '"': '&quot;',
    "'": '&#39;'
  }[ch]));
}

export function filterRemoteWorkflows(workflows, {
  query = '',
  health = 'all',
  pinnedIds = [],
  favoritesOnly = false
} = {}) {
  if (!Array.isArray(workflows)) return [];
  const pinnedSet = pinnedIds instanceof Set ? pinnedIds : new Set(Array.isArray(pinnedIds) ? pinnedIds : []);
  const q = String(query || '').trim().toLowerCase();
  const healthMode = String(health || 'all').trim().toLowerCase();

  const filtered = workflows.filter((wf) => {
    if (!wf || typeof wf !== 'object') return false;
    const id = String(wf.id || '');
    const isPinned = pinnedSet.has(id);

    if ((favoritesOnly || healthMode === 'favorites') && !isPinned) return false;

    const status = String(wf.healthStatus || 'valid').toLowerCase();
    const errorCount = Number(wf.errorCount || 0);
    const warningCount = Number(wf.warningCount || 0);
    const canRun = wf.canRun !== false;

    if (healthMode === 'ready' || healthMode === 'valid') {
      if (!canRun || status === 'invalid' || errorCount > 0) return false;
    } else if (healthMode === 'issues') {
      if (canRun && status !== 'invalid' && status !== 'warnings' && errorCount === 0 && warningCount === 0) {
        return false;
      }
    }

    if (!q) return true;
    const name = String(wf.name || '').toLowerCase();
    const desc = String(wf.description || '').toLowerCase();
    return name.includes(q) || id.toLowerCase().includes(q) || desc.includes(q);
  });

  filtered.sort((a, b) => {
    const pinA = pinnedSet.has(String(a.id || '')) ? 0 : 1;
    const pinB = pinnedSet.has(String(b.id || '')) ? 0 : 1;
    if (pinA !== pinB) return pinA - pinB;
    const nameA = String(a.name || a.id || '');
    const nameB = String(b.name || b.id || '');
    return nameA.localeCompare(nameB);
  });

  return filtered;
}

function buildNodeLookup(workflow) {
  const map = new Map();
  if (workflow && Array.isArray(workflow.nodes)) {
    for (const node of workflow.nodes) {
      if (node && typeof node.id === 'string') {
        map.set(node.id, node);
      }
    }
  }
  return map;
}

/**
 * Normalizes a live RunSnapshot or persisted RunHistoryDetail into an ordered execution step timeline.
 */
export function buildStepTimeline(snapshot, workflow = null) {
  if (!snapshot || typeof snapshot !== 'object') return [];
  const nodeMap = buildNodeLookup(workflow);

  const runObj = snapshot.summary && typeof snapshot.summary === 'object' ? snapshot.summary : snapshot;
  const runStatus = String(runObj.status || snapshot.status || '').toLowerCase();
  const activeNodeId = snapshot.activeNodeId || null;
  const activeLabel = snapshot.activeNodeLabel || null;
  const isLiveStatus = runStatus === 'running' || runStatus === 'paused';

  if (Array.isArray(snapshot.trace) && snapshot.trace.length > 0) {
    return snapshot.trace.map((step, index) => {
      const nodeId = String(step.nodeId || '');
      const meta = nodeMap.get(nodeId);
      const status = String(step.status || 'ok').toLowerCase();
      return {
        seq: Number.isFinite(step.seq) ? step.seq : index + 1,
        nodeId,
        label: step.nodeLabel || (meta && meta.label) || nodeId,
        type: step.nodeType || (meta && meta.type) || '',
        status,
        durationMs: Number(step.elapsedMs || 0),
        errorCode: step.errorCode || null,
        errorMessage: step.errorMessage || null,
        outputs: step.outputs && typeof step.outputs === 'object' ? step.outputs : {},
        depth: Number(step.depth || 0),
        workflowId: step.workflowId || runObj.workflowId || null,
        isActive: isLiveStatus && nodeId === activeNodeId
      };
    });
  }

  const timeline = [];
  const seenKeys = new Set();
  const callStack = Array.isArray(snapshot.callStack) ? snapshot.callStack : [];
  const activeFrameIndex = callStack.length > 0 ? callStack.length - 1 : -1;

  const pushPin = (pin, fallbackNodeId, depth, workflowId, isFrameActive) => {
    const nodeId = String((pin && pin.nodeId) || fallbackNodeId || '');
    if (!nodeId) return;
    const key = `${depth}:${workflowId || ''}:${nodeId}`;
    if (seenKeys.has(key)) return;
    seenKeys.add(key);

    const meta = nodeMap.get(nodeId);
    const isActive = isLiveStatus && isFrameActive && nodeId === activeNodeId;
    const rawStatus = pin && pin.status ? String(pin.status).toLowerCase() : (runStatus === 'paused' ? 'paused' : 'running');
    const status = isActive && runStatus === 'paused' ? 'paused' : rawStatus;

    timeline.push({
      seq: timeline.length + 1,
      nodeId,
      label: (isActive && activeLabel) || (meta && meta.label) || nodeId,
      type: (meta && meta.type) || '',
      status,
      durationMs: Number((pin && pin.elapsedMs) || 0),
      errorCode: (pin && pin.errorCode) || null,
      errorMessage: (pin && pin.errorMessage) || null,
      outputs: pin && pin.outputs && typeof pin.outputs === 'object' ? pin.outputs : {},
      depth,
      workflowId: workflowId || snapshot.workflowId || null,
      isActive
    });
  };

  if (snapshot.nodePins && typeof snapshot.nodePins === 'object') {
    for (const [nodeId, pin] of Object.entries(snapshot.nodePins)) {
      const isRootActive = activeFrameIndex <= 0;
      pushPin(pin, nodeId, 0, snapshot.workflowId || null, isRootActive);
    }
  }

  if (callStack.length > 1) {
    for (let i = 1; i < callStack.length; i++) {
      const frame = callStack[i];
      if (!frame || typeof frame !== 'object') continue;
      const depth = Number.isFinite(frame.depth) ? frame.depth : i;
      const framePins = frame.nodePins && typeof frame.nodePins === 'object' ? frame.nodePins : null;
      const isFrameActive = i === activeFrameIndex;
      if (framePins) {
        for (const [nodeId, pin] of Object.entries(framePins)) {
          pushPin(pin, nodeId, depth, frame.workflowId || null, isFrameActive);
        }
      }
      if (isFrameActive && frame.activeNodeId && isLiveStatus) {
        const key = `${depth}:${frame.workflowId || ''}:${frame.activeNodeId}`;
        if (!seenKeys.has(key)) {
          pushPin(
            { nodeId: frame.activeNodeId, status: runStatus === 'paused' ? 'paused' : 'running', elapsedMs: 0, outputs: {} },
            frame.activeNodeId,
            depth,
            frame.workflowId || null,
            true
          );
        }
      }
    }
  }

  if (isLiveStatus && activeNodeId) {
    const activeDepth = activeFrameIndex >= 0 ? Number(callStack[activeFrameIndex]?.depth ?? activeFrameIndex) : 0;
    const activeWfId = activeFrameIndex >= 0 ? (callStack[activeFrameIndex]?.workflowId || snapshot.workflowId || null) : (snapshot.workflowId || null);
    const activeKey = `${activeDepth}:${activeWfId || ''}:${activeNodeId}`;
    if (!seenKeys.has(activeKey)) {
      pushPin(
        { nodeId: activeNodeId, status: runStatus === 'paused' ? 'paused' : 'running', elapsedMs: 0, outputs: {} },
        activeNodeId,
        activeDepth,
        activeWfId,
        true
      );
    }
  }

  return timeline;
}

/**
 * Coerces user-edited draft values strictly for variables where exposed === true.
 * Non-exposed variables are always dropped so remote callers cannot override internal state.
 */
export function coerceExposedOverrides(variables, draftValues) {
  const values = {};
  const errors = [];
  if (!variables || typeof variables !== 'object' || !draftValues || typeof draftValues !== 'object') {
    return { values, errors };
  }

  for (const [name, def] of Object.entries(variables)) {
    if (!def || typeof def !== 'object' || def.exposed !== true) continue;
    if (!Object.prototype.hasOwnProperty.call(draftValues, name)) continue;

    const raw = draftValues[name];
    const type = String(def.type || 'string').trim().toLowerCase();
    const label = String(def.label || name);

    if (type === 'int' || type === 'integer') {
      const str = typeof raw === 'number' ? String(raw) : String(raw ?? '').trim();
      if (!str || !/^-?\d+$/.test(str)) {
        errors.push({ name, message: `${label} must be a whole integer.` });
        continue;
      }
      const parsed = Number(str);
      if (!Number.isSafeInteger(parsed)) {
        errors.push({ name, message: `${label} is outside safe integer range.` });
        continue;
      }
      values[name] = parsed;
      continue;
    }

    if (type === 'float' || type === 'double' || type === 'number') {
      const str = typeof raw === 'number' ? String(raw) : String(raw ?? '').trim();
      if (!str) {
        errors.push({ name, message: `${label} must be a valid number.` });
        continue;
      }
      const parsed = Number(str);
      if (!Number.isFinite(parsed)) {
        errors.push({ name, message: `${label} must be a finite number.` });
        continue;
      }
      values[name] = parsed;
      continue;
    }

    if (type === 'bool' || type === 'boolean') {
      if (typeof raw === 'boolean') {
        values[name] = raw;
        continue;
      }
      const lower = String(raw ?? '').trim().toLowerCase();
      if (lower === 'true' || lower === '1' || lower === 'yes') {
        values[name] = true;
        continue;
      }
      if (lower === 'false' || lower === '0' || lower === 'no') {
        values[name] = false;
        continue;
      }
      errors.push({ name, message: `${label} must be true or false.` });
      continue;
    }

    if (type === 'json') {
      if (raw !== null && typeof raw === 'object') {
        values[name] = raw;
        continue;
      }
      const str = String(raw ?? '').trim();
      if (!str) {
        errors.push({ name, message: `${label} must be valid JSON.` });
        continue;
      }
      try {
        values[name] = JSON.parse(str);
      } catch {
        errors.push({ name, message: `${label} contains invalid JSON.` });
      }
      continue;
    }

    const text = raw === null || raw === undefined ? '' : String(raw);
    if (def.required === true && text.trim().length === 0) {
      errors.push({ name, message: `${label} is required.` });
      continue;
    }
    values[name] = text;
  }

  return { values, errors };
}

/**
 * Derives a high-visibility safety alert banner from RunSnapshot.statusReason and live GameStateSnapshot flags.
 */
export function deriveSafetyAlert(runSnapshot, gameSnapshot = null) {
  const status = String((runSnapshot && runSnapshot.status) || '').toLowerCase();
  const reason = String((runSnapshot && runSnapshot.statusReason) || '').trim();
  const lower = reason.toLowerCase();
  const isActiveRun = status === 'running' || status === 'paused';

  if (lower.includes('gm chat')) {
    return {
      kind: 'gm-chat',
      severity: 'danger',
      title: 'GM Chat Detected',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('emergency stop') || lower.includes('ctrl+shift+backspace')) {
    return {
      kind: 'emergency-stop',
      severity: 'danger',
      title: 'Emergency Stop Triggered',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('watchdog') || lower.includes('stuck loop')) {
    return {
      kind: 'watchdog',
      severity: 'warning',
      title: 'Safety Watchdog Paused Run',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('logged out')) {
    return {
      kind: 'logout',
      severity: 'danger',
      title: 'Player Logged Out',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('unconscious') || lower.includes('player dead')) {
    return {
      kind: 'death',
      severity: 'danger',
      title: 'Player Unconscious',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('incoming tell') || /\btell\b/.test(lower)) {
    return {
      kind: 'tell',
      severity: 'warning',
      title: 'Incoming Tell Detected',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('duty finder') || lower.includes('contentsfinderconfirm')) {
    return {
      kind: 'duty-pop',
      severity: 'warning',
      title: 'Duty Finder Ready',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('cutscene')) {
    return {
      kind: 'cutscene',
      severity: 'warning',
      title: 'Cutscene Active',
      message: reason,
      source: 'safety'
    };
  }
  if (lower.includes('zone changed')) {
    return {
      kind: 'zone-change',
      severity: 'warning',
      title: 'Zone Changed',
      message: reason,
      source: 'safety'
    };
  }
  if (status === 'faulted') {
    return {
      kind: 'fault',
      severity: 'danger',
      title: 'Workflow Faulted',
      message: reason || 'Execution halted due to an unhandled node error.',
      source: 'runner'
    };
  }
  if (status === 'paused' && lower.includes('safety')) {
    return {
      kind: 'safety-pause',
      severity: 'warning',
      title: 'Paused by Safety Supervisor',
      message: reason,
      source: 'safety'
    };
  }

  if (isActiveRun && gameSnapshot && typeof gameSnapshot === 'object') {
    if (gameSnapshot.isDead) {
      return {
        kind: 'death',
        severity: 'danger',
        title: 'Player Unconscious',
        message: 'Character is currently unconscious in-game.',
        source: 'game'
      };
    }
    if (gameSnapshot.isDutyPopped) {
      return {
        kind: 'duty-pop',
        severity: 'warning',
        title: 'Duty Finder Ready',
        message: 'A duty confirmation dialog is open.',
        source: 'game'
      };
    }
    if (gameSnapshot.isInCutscene) {
      return {
        kind: 'cutscene',
        severity: 'warning',
        title: 'Cutscene Active',
        message: 'Character is currently inside a cutscene.',
        source: 'game'
      };
    }
  }

  return null;
}

/**
 * Filters log entries by minimum severity threshold and case-insensitive text query.
 */
export function filterRemoteLogs(logs, { level = 'all', query = '' } = {}) {
  if (!Array.isArray(logs) || logs.length === 0) return [];
  const mode = String(level || 'all').trim().toUpperCase();
  const minRank = mode === 'ALL' ? -1 : (Object.prototype.hasOwnProperty.call(LOG_SEVERITY_RANK, mode) ? LOG_SEVERITY_RANK[mode] : -1);
  const q = String(query || '').trim().toLowerCase();

  return logs.filter((entry) => {
    if (!entry || typeof entry !== 'object') return false;
    const entryLevel = String(entry.level || 'INFO').toUpperCase();
    const rank = Object.prototype.hasOwnProperty.call(LOG_SEVERITY_RANK, entryLevel) ? LOG_SEVERITY_RANK[entryLevel] : 1;
    if (minRank >= 0 && rank < minRank) return false;
    if (!q) return true;
    const message = String(entry.message || '').toLowerCase();
    const nodeId = String(entry.nodeId || '').toLowerCase();
    return message.includes(q) || nodeId.includes(q) || entryLevel.toLowerCase().includes(q);
  });
}

export function formatRelativeTime(iso, nowMs = Date.now()) {
  if (!iso) return '—';
  const parsedMs = typeof iso === 'number' ? iso : Date.parse(String(iso));
  if (!Number.isFinite(parsedMs)) return '—';

  const diffSec = Math.floor((nowMs - parsedMs) / 1000);
  if (diffSec < 5) return 'just now';
  if (diffSec < 60) return `${diffSec}s ago`;
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `${diffMin}m ago`;
  const diffHr = Math.floor(diffMin / 60);
  if (diffHr < 24) return `${diffHr}h ago`;
  const diffDay = Math.floor(diffHr / 24);
  if (diffDay < 14) return `${diffDay}d ago`;
  return new Date(parsedMs).toISOString().slice(0, 10);
}

export function formatDurationMs(ms) {
  const num = Number(ms);
  if (!Number.isFinite(num) || num <= 0) return '0ms';
  if (num < 1000) return `${Math.round(num)}ms`;
  if (num < 60000) {
    const secs = num / 1000;
    return `${secs < 10 ? secs.toFixed(1) : Math.round(secs)}s`;
  }
  const totalSec = Math.floor(num / 1000);
  const mins = Math.floor(totalSec / 60);
  const secs = totalSec % 60;
  if (mins < 60) {
    return `${mins}m ${String(secs).padStart(2, '0')}s`;
  }
  const hours = Math.floor(mins / 60);
  const remMins = mins % 60;
  return `${hours}h ${String(remMins).padStart(2, '0')}m`;
}

export function formatValuePreview(value, maxLen = 120) {
  if (value === null || value === undefined) return 'null';
  let text;
  if (typeof value === 'object') {
    try {
      text = JSON.stringify(value);
    } catch {
      text = String(value);
    }
  } else {
    text = String(value);
  }
  return text.length > maxLen ? `${text.slice(0, Math.max(1, maxLen - 1))}…` : text;
}
