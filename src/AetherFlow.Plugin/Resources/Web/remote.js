// AetherFlow LAN Phone Remote (/remote) controller.
// Communicates exclusively over StudioWsClient using Runner-scope RPCs and push events.
// Imports only ./ws-client.js and ./remote-helpers.js so all assets stay within RemoteAccessPolicy.

import { StudioWsClient } from './ws-client.js';
import {
  REMOTE_DENSITIES,
  REMOTE_LANGUAGES,
  REMOTE_LAUNCH_MODES,
  REMOTE_LOG_FONT_SIZES,
  REMOTE_TABS,
  REMOTE_THEMES,
  buildRemoteWsUrl,
  buildStepTimeline,
  clearRemoteAuthTokens,
  coerceExposedOverrides,
  deriveSafetyAlert,
  escapeHtml,
  extractRemoteAuthParams,
  filterRemoteLogs,
  filterRemoteWorkflows,
  formatDurationMs,
  formatI18nText,
  formatRelativeTime,
  formatValuePreview,
  loadRemotePrefs,
  persistRemoteDeviceToken,
  resolveEffectiveTheme,
  saveRemotePrefs
} from './remote-helpers.js';

const MAX_LOGS = 500;
const MAX_TRIGGER_FEED = 30;
const HOST = window.location.host || '';
const PROTOCOL = window.location.protocol || 'http:';
const storage = (() => {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
})();

const state = {
  auth: { mode: 'none', pair: '', deviceToken: '', token: '' },
  prefs: loadRemotePrefs(storage, HOST),
  session: {
    scope: 'remoteRunner',
    deviceId: null,
    label: null,
    language: 'auto',
    theme: 'dark',
    allowTriggerArming: true,
    allowDebugStep: true,
    boundPort: 0
  },
  i18n: { lang: 'auto', resolvedLang: 'en', strings: {} },
  connected: false,
  connMode: 'connecting',
  revoked: false,
  activeTab: 'live',
  execView: 'history',
  wfQuery: '',
  wfFilter: 'all',
  histFilter: 'all',
  logLevel: 'all',
  logQuery: '',
  workflows: [],
  workflowCache: new Map(),
  run: null,
  game: null,
  triggers: null,
  triggerFeed: [],
  history: [],
  logs: [],
  lastRunStatus: 'idle',
  elapsedTimer: null,
  wakeLockSentinel: null,
  audioCtx: null,
  sheetCloseCallback: null
};

const els = {
  headerDeviceLabel: document.getElementById('header-device-label'),
  connPill: document.getElementById('conn-pill'),
  connLabel: document.getElementById('conn-label'),
  btnCustomize: document.getElementById('btn-customize'),
  metaThemeColor: document.getElementById('meta-theme-color'),
  screenPair: document.getElementById('screen-pair'),
  pairTitle: document.getElementById('pair-title'),
  pairBody: document.getElementById('pair-body'),
  screenRevoked: document.getElementById('screen-revoked'),
  revokedTitle: document.getElementById('revoked-title'),
  revokedBody: document.getElementById('revoked-body'),
  btnRevokedReset: document.getElementById('btn-revoked-reset'),
  tabPanels: {
    live: document.getElementById('tab-live'),
    workflows: document.getElementById('tab-workflows'),
    triggers: document.getElementById('tab-triggers'),
    executions: document.getElementById('tab-executions'),
    game: document.getElementById('tab-game')
  },
  safetyAlertSlot: document.getElementById('safety-alert-slot'),
  liveHero: document.getElementById('live-hero'),
  liveStatusBadge: document.getElementById('live-status-badge'),
  liveDryRunTag: document.getElementById('live-dryrun-tag'),
  liveWorkflowName: document.getElementById('live-workflow-name'),
  liveWorkflowMeta: document.getElementById('live-workflow-meta'),
  liveElapsed: document.getElementById('live-elapsed'),
  liveSteps: document.getElementById('live-steps'),
  liveLoopLabel: document.getElementById('live-loop-label'),
  liveLoopValue: document.getElementById('live-loop-value'),
  callstackSection: document.getElementById('callstack-section'),
  callstackCrumbs: document.getElementById('callstack-crumbs'),
  pinnedSection: document.getElementById('pinned-section'),
  pinnedSectionTitle: document.getElementById('pinned-section-title'),
  pinnedChips: document.getElementById('pinned-chips'),
  timelineSectionTitle: document.getElementById('timeline-section-title'),
  timelineCount: document.getElementById('timeline-count'),
  liveTimeline: document.getElementById('live-timeline'),
  wfSearch: document.getElementById('wf-search'),
  wfFilterPills: document.getElementById('wf-filter-pills'),
  wfList: document.getElementById('wf-list'),
  triggerMasterCard: document.getElementById('trigger-master-card'),
  triggerMasterTitle: document.getElementById('trigger-master-title'),
  triggerMasterSub: document.getElementById('trigger-master-sub'),
  triggerMasterBadge: document.getElementById('trigger-master-badge'),
  triggerArmedCount: document.getElementById('trigger-armed-count'),
  triggerActiveCount: document.getElementById('trigger-active-count'),
  triggerQueuedCount: document.getElementById('trigger-queued-count'),
  btnTriggerMasterToggle: document.getElementById('btn-trigger-master-toggle'),
  triggerPermissionNote: document.getElementById('trigger-permission-note'),
  triggerWfCount: document.getElementById('trigger-wf-count'),
  triggerWfList: document.getElementById('trigger-wf-list'),
  triggerFeedCount: document.getElementById('trigger-feed-count'),
  triggerFeed: document.getElementById('trigger-feed'),
  segHistory: document.getElementById('seg-history'),
  segLogs: document.getElementById('seg-logs'),
  execPaneHistory: document.getElementById('exec-pane-history'),
  execPaneLogs: document.getElementById('exec-pane-logs'),
  histFilterPills: document.getElementById('hist-filter-pills'),
  historyList: document.getElementById('history-list'),
  logSearch: document.getElementById('log-search'),
  logLevelPills: document.getElementById('log-level-pills'),
  btnLogFollow: document.getElementById('btn-log-follow'),
  btnLogCopy: document.getElementById('btn-log-copy'),
  logStream: document.getElementById('log-stream'),
  gameLoginBadge: document.getElementById('game-login-badge'),
  gameTerritory: document.getElementById('game-territory'),
  gamePosition: document.getElementById('game-position'),
  gameGil: document.getElementById('game-gil'),
  gameLeves: document.getElementById('game-leves'),
  gameFlags: document.getElementById('game-flags'),
  gameInvCount: document.getElementById('game-inv-count'),
  gameInventory: document.getElementById('game-inventory'),
  gameExtSection: document.getElementById('game-ext-section'),
  gameExtList: document.getElementById('game-ext-list'),
  controlBar: document.getElementById('control-bar'),
  btnEstop: document.getElementById('btn-estop'),
  lblEstop: document.getElementById('lbl-estop'),
  btnStep: document.getElementById('btn-step'),
  btnStepMore: document.getElementById('btn-step-more'),
  btnPrimaryRun: document.getElementById('btn-primary-run'),
  lblPrimaryRun: document.getElementById('lbl-primary-run'),
  tabBar: document.getElementById('tab-bar'),
  sheetBackdrop: document.getElementById('sheet-backdrop'),
  sheetTitle: document.getElementById('sheet-title'),
  sheetSubtitle: document.getElementById('sheet-subtitle'),
  sheetBody: document.getElementById('sheet-body'),
  sheetFooter: document.getElementById('sheet-footer'),
  btnSheetClose: document.getElementById('btn-sheet-close'),
  toastStack: document.getElementById('toast-stack')
};

let client = null;
const mediaLight = typeof window.matchMedia === 'function'
  ? window.matchMedia('(prefers-color-scheme: light)')
  : null;

function t(key, fallback, args = null) {
  return formatI18nText(state.i18n.strings, key, fallback, args);
}

function guessDeviceLabel() {
  const ua = String(navigator.userAgent || '');
  if (/iPhone/i.test(ua)) return 'iPhone';
  if (/iPad/i.test(ua)) return 'iPad';
  if (/Android/i.test(ua)) return 'Android Phone';
  return 'Phone Remote';
}

function toast(message, kind = 'info') {
  const el = document.createElement('div');
  el.className = `toast is-${kind}`;
  el.textContent = String(message || '');
  els.toastStack.appendChild(el);
  window.setTimeout(() => {
    el.remove();
  }, 3000);
}

function triggerHaptic(pattern = 18) {
  if (!state.prefs.haptics) return;
  try {
    if (navigator && typeof navigator.vibrate === 'function') {
      navigator.vibrate(pattern);
    }
  } catch {
    // Ignore unsupported vibration APIs.
  }
}

function playChime(kind = 'info') {
  if (!state.prefs.audioChime) return;
  try {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) return;
    if (!state.audioCtx) state.audioCtx = new AudioCtx();
    const ctx = state.audioCtx;
    if (ctx.state === 'suspended') {
      ctx.resume().catch(() => {});
    }
    const freqs = kind === 'fault' ? [440, 310] : kind === 'paused' ? [520, 420] : [523, 659];
    const now = ctx.currentTime;
    freqs.forEach((freq, idx) => {
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      osc.type = 'sine';
      osc.frequency.setValueAtTime(freq, now + idx * 0.11);
      gain.gain.setValueAtTime(0.001, now + idx * 0.11);
      gain.gain.exponentialRampToValueAtTime(0.08, now + idx * 0.11 + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.001, now + idx * 0.11 + 0.18);
      osc.connect(gain);
      gain.connect(ctx.destination);
      osc.start(now + idx * 0.11);
      osc.stop(now + idx * 0.11 + 0.2);
    });
  } catch {
    // Audio feedback is strictly fail-open.
  }
}

async function syncWakeLock() {
  if (!state.prefs.wakeLock) {
    if (state.wakeLockSentinel) {
      const old = state.wakeLockSentinel;
      state.wakeLockSentinel = null;
      old.release?.().catch(() => {});
    }
    return;
  }
  if (document.visibilityState !== 'visible') return;
  if (!navigator.wakeLock || typeof navigator.wakeLock.request !== 'function') return;
  if (state.wakeLockSentinel) return;
  try {
    const sentinel = await navigator.wakeLock.request('screen');
    state.wakeLockSentinel = sentinel;
    sentinel.addEventListener?.('release', () => {
      if (state.wakeLockSentinel === sentinel) state.wakeLockSentinel = null;
    });
  } catch {
    // Wake Lock requires HTTPS on some mobile browsers; fail open silently.
  }
}

function applyAppearance() {
  const effectiveTheme = resolveEffectiveTheme(
    state.prefs.theme,
    Boolean(mediaLight && mediaLight.matches),
    state.session.theme
  );
  document.documentElement.setAttribute('data-theme', effectiveTheme);
  document.documentElement.setAttribute('data-density', state.prefs.density);
  document.documentElement.setAttribute('data-log-size', state.prefs.logFontSize);
  if (els.metaThemeColor) {
    els.metaThemeColor.setAttribute('content', effectiveTheme === 'light' ? '#F4F5F7' : '#0B0D11');
  }
}

function applyI18nLabels() {
  document.querySelectorAll('[data-i18n]').forEach((node) => {
    const key = node.getAttribute('data-i18n');
    if (key && state.i18n.strings[key]) {
      node.textContent = state.i18n.strings[key];
    }
  });
  els.pairTitle.textContent = t('remote.scanToPairTitle', 'Scan QR Code to Pair');
  els.pairBody.textContent = t('remote.scanToPairBody', 'Open /af -> Settings -> Phone Remote (LAN) in FFXIV and scan the QR code with your phone.');
  els.revokedTitle.textContent = t('remote.revokedTitle', 'Device Access Revoked');
  els.revokedBody.textContent = t('remote.revokedBody', 'This phone was disconnected from AetherFlow. Generate a new QR code in /af to pair again.');
  els.lblEstop.textContent = t('remote.emergencyStop', 'Emergency Stop');
  els.pinnedSectionTitle.textContent = t('remote.pinnedFavorites', 'Favorites');
  els.timelineSectionTitle.textContent = t('remote.stepTimeline', 'Step Timeline');
  els.btnCustomize.setAttribute('aria-label', t('remote.customize', 'Customize'));
  els.btnCustomize.setAttribute('title', t('remote.customize', 'Customize'));
  els.segHistory.textContent = t('remote.tabHistory', 'History');
  els.segLogs.textContent = t('remote.tabLogs', 'Logs');
}

function setConnectionUi(mode, detail = '') {
  state.connMode = mode;
  state.connected = mode === 'online';
  els.connPill.classList.remove('is-online', 'is-connecting', 'is-offline');
  els.connPill.classList.add(mode === 'online' ? 'is-online' : mode === 'connecting' ? 'is-connecting' : 'is-offline');
  const label = mode === 'online'
    ? t('remote.connected', 'Connected')
    : mode === 'connecting'
      ? t('bridge.connecting', 'Connecting')
      : (detail || t('remote.offline', 'Offline'));
  els.connLabel.textContent = label;
}

function updateGateVisibility() {
  const showPair = !state.revoked && state.auth.mode === 'none';
  const showRevoked = state.revoked;
  const showApp = !showPair && !showRevoked;

  els.screenPair.classList.toggle('hidden', !showPair);
  els.screenRevoked.classList.toggle('hidden', !showRevoked);
  els.controlBar.classList.toggle('hidden', !showApp);
  els.tabBar.classList.toggle('hidden', !showApp);

  for (const [tabName, panel] of Object.entries(els.tabPanels)) {
    panel.classList.toggle('hidden', !showApp || tabName !== state.activeTab);
  }
}

function setActiveTab(tab) {
  if (!REMOTE_TABS.includes(tab)) return;
  state.activeTab = tab;
  els.tabBar.querySelectorAll('.tab-item').forEach((btn) => {
    const active = btn.getAttribute('data-tab') === tab;
    btn.classList.toggle('active', active);
    if (active) btn.setAttribute('aria-current', 'page');
    else btn.removeAttribute('aria-current');
  });
  updateGateVisibility();
  if (tab === 'executions' && state.execView === 'logs' && state.prefs.autoFollowLogs) {
    els.logStream.scrollTop = els.logStream.scrollHeight;
  }
}

function setExecView(view) {
  state.execView = view === 'logs' ? 'logs' : 'history';
  els.segHistory.classList.toggle('active', state.execView === 'history');
  els.segHistory.setAttribute('aria-selected', String(state.execView === 'history'));
  els.segLogs.classList.toggle('active', state.execView === 'logs');
  els.segLogs.setAttribute('aria-selected', String(state.execView === 'logs'));
  els.execPaneHistory.classList.toggle('hidden', state.execView !== 'history');
  els.execPaneLogs.classList.toggle('hidden', state.execView !== 'logs');
  if (state.execView === 'logs' && state.prefs.autoFollowLogs) {
    els.logStream.scrollTop = els.logStream.scrollHeight;
  }
}

async function rpc(method, params = {}) {
  if (!client || !client.isOpen) {
    throw new Error('Not connected to AetherFlow.');
  }
  return client.rpc(method, params);
}

function updateElapsedTimer() {
  const status = String((state.run && state.run.status) || 'idle').toLowerCase();
  if (status === 'running' && state.run && state.run.startedAtUtc) {
    const startMs = Date.parse(state.run.startedAtUtc);
    const ms = Number.isFinite(startMs) ? Math.max(0, Date.now() - startMs) : Number(state.run.elapsedMs || 0);
    els.liveElapsed.textContent = formatDurationMs(ms);
    if (!state.elapsedTimer) {
      state.elapsedTimer = window.setInterval(() => {
        if (!state.run || String(state.run.status || '').toLowerCase() !== 'running') {
          window.clearInterval(state.elapsedTimer);
          state.elapsedTimer = null;
          return;
        }
        const sMs = Date.parse(state.run.startedAtUtc || '');
        const dMs = Number.isFinite(sMs) ? Math.max(0, Date.now() - sMs) : Number(state.run.elapsedMs || 0);
        els.liveElapsed.textContent = formatDurationMs(dMs);
      }, 1000);
    }
    return;
  }
  if (state.elapsedTimer) {
    window.clearInterval(state.elapsedTimer);
    state.elapsedTimer = null;
  }
  els.liveElapsed.textContent = formatDurationMs((state.run && state.run.elapsedMs) || 0);
}

function renderControlBar() {
  const status = String((state.run && state.run.status) || 'idle').toLowerCase();
  const isRunning = status === 'running';
  const isPaused = status === 'paused';
  const canStep = state.session.allowDebugStep !== false;

  els.btnEstop.disabled = !state.connected;
  els.btnStep.classList.toggle('hidden', !isPaused || !canStep);
  els.btnStepMore.classList.toggle('hidden', !isPaused || !canStep);
  els.btnStep.disabled = !state.connected;
  els.btnStepMore.disabled = !state.connected;

  if (isRunning) {
    els.lblPrimaryRun.textContent = t('run.pause', 'Pause');
    els.btnPrimaryRun.disabled = !state.connected;
  } else if (isPaused) {
    els.lblPrimaryRun.textContent = t('run.resume', 'Resume');
    els.btnPrimaryRun.disabled = !state.connected;
  } else {
    els.lblPrimaryRun.textContent = t('remote.tabWorkflows', 'Workflows');
    els.btnPrimaryRun.disabled = false;
  }
}

function renderStepTimelineHtml(steps) {
  if (!steps.length) {
    return `<div class="empty-state">No steps recorded yet.</div>`;
  }
  return steps.map((step, idx) => {
    const st = String(step.status || 'ok').toLowerCase();
    const dotClass = st === 'error' || st === 'faulted'
      ? 'is-error'
      : st === 'paused'
        ? 'is-paused'
        : st === 'running'
          ? 'is-running'
          : 'is-ok';
    const nestedClass = step.depth > 0 ? ' is-nested' : '';
    const errHtml = step.errorMessage
      ? `<div class="timeline-err">${escapeHtml(step.errorCode ? `${step.errorCode}: ${step.errorMessage}` : step.errorMessage)}</div>`
      : '';
    return `
      <button class="timeline-row${nestedClass}" type="button" data-step-index="${idx}">
        <span class="timeline-node-col">
          <span class="timeline-dot ${dotClass}${step.isActive ? ' is-active' : ''}"></span>
        </span>
        <span class="timeline-main">
          <div class="timeline-label">${escapeHtml(step.label || step.nodeId)}</div>
          <div class="timeline-sub">${escapeHtml(step.type || step.nodeId)}</div>
          ${errHtml}
        </span>
        <span class="timeline-dur tabular">${escapeHtml(formatDurationMs(step.durationMs))}</span>
      </button>
    `;
  }).join('');
}

function renderLive() {
  const run = state.run;
  const status = String((run && run.status) || 'idle').toLowerCase();
  const statusLabel = status.charAt(0).toUpperCase() + status.slice(1);

  els.liveHero.className = `hero-card status-${status}`;
  els.liveStatusBadge.textContent = t(`run.${status}`, statusLabel);
  els.liveDryRunTag.classList.toggle('hidden', !Boolean(run && run.isDryRun));

  if (run && (run.workflowName || run.workflowId)) {
    els.liveWorkflowName.textContent = run.workflowName || run.workflowId;
    const meta = run.activeNodeLabel || run.activeNodeId || run.statusReason || `Run ID: ${run.runId || '—'}`;
    els.liveWorkflowMeta.textContent = meta;
  } else {
    els.liveWorkflowName.textContent = 'Ready to run';
    els.liveWorkflowMeta.textContent = 'Select a workflow or tap a favorite below to launch.';
  }

  els.liveSteps.textContent = String((run && run.stepsExecuted) || 0);
  updateElapsedTimer();

  const callStack = run && Array.isArray(run.callStack) ? run.callStack : [];
  const topFrame = callStack.length > 0 ? callStack[callStack.length - 1] : null;
  if (topFrame && Number.isFinite(topFrame.currentIndex)) {
    els.liveLoopLabel.textContent = 'Loop Index';
    els.liveLoopValue.textContent = `#${topFrame.currentIndex + 1}`;
  } else {
    els.liveLoopLabel.textContent = 'Depth';
    els.liveLoopValue.textContent = callStack.length > 0 ? String(callStack.length) : '—';
  }

  // Safety alert banner
  const alert = deriveSafetyAlert(run, state.game);
  if (alert) {
    const isDanger = alert.severity === 'danger';
    els.safetyAlertSlot.innerHTML = `
      <div class="safety-banner${isDanger ? ' is-danger' : ''}" role="alert">
        <svg class="safety-banner-ico" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
          <path d="M12 9v4M12 17h.01"></path>
          <path d="M10.3 3.9L1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"></path>
        </svg>
        <div>
          <div class="safety-banner-title">${escapeHtml(alert.title)}</div>
          <div class="safety-banner-msg">${escapeHtml(alert.message)}</div>
        </div>
      </div>
    `;
  } else {
    els.safetyAlertSlot.innerHTML = '';
  }

  // Call Stack breadcrumbs
  if (callStack.length > 1) {
    els.callstackSection.classList.remove('hidden');
    els.callstackCrumbs.innerHTML = callStack.map((frame, i) => {
      const isActive = i === callStack.length - 1;
      const sep = i > 0 ? '<span class="crumb-sep" aria-hidden="true">›</span>' : '';
      return `${sep}<span class="crumb${isActive ? ' is-active' : ''}">${escapeHtml(frame.workflowName || frame.workflowId || `Depth ${i}`)}</span>`;
    }).join('');
  } else {
    els.callstackSection.classList.add('hidden');
    els.callstackCrumbs.innerHTML = '';
  }

  // Pinned favorite quick-launch chips
  const pinnedWfs = state.prefs.pinnedWorkflowIds
    .map((id) => state.workflows.find((w) => w.id === id))
    .filter(Boolean);
  if (pinnedWfs.length > 0) {
    els.pinnedSection.classList.remove('hidden');
    els.pinnedChips.innerHTML = pinnedWfs.map((wf) => `
      <button class="quick-chip" type="button" data-launch-wf="${escapeHtml(wf.id)}">
        <span class="quick-chip-name">${escapeHtml(wf.name || wf.id)}</span>
        <span class="quick-chip-play">Run</span>
      </button>
    `).join('');
  } else {
    els.pinnedSection.classList.add('hidden');
    els.pinnedChips.innerHTML = '';
  }

  // Step timeline
  const wfCached = run && run.workflowId ? state.workflowCache.get(run.workflowId) : null;
  const steps = buildStepTimeline(run, wfCached);
  els.timelineCount.textContent = String(steps.length);
  els.liveTimeline.innerHTML = renderStepTimelineHtml(steps);
  els.liveTimeline.querySelectorAll('[data-step-index]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const idx = Number(btn.getAttribute('data-step-index'));
      if (steps[idx]) openStepInspectorSheet(steps[idx]);
    });
  });

  renderControlBar();
}

function renderWorkflows() {
  const list = filterRemoteWorkflows(state.workflows, {
    query: state.wfQuery,
    health: state.wfFilter,
    pinnedIds: state.prefs.pinnedWorkflowIds
  });

  if (!list.length) {
    els.wfList.innerHTML = `<div class="list-card"><div class="empty-state">No matching workflows found.</div></div>`;
    return;
  }

  const pinnedSet = new Set(state.prefs.pinnedWorkflowIds);
  els.wfList.innerHTML = list.map((wf) => {
    const isPinned = pinnedSet.has(wf.id);
    const health = String(wf.healthStatus || 'valid').toLowerCase();
    const badgeClass = health === 'invalid' ? 'badge-invalid' : health === 'warnings' ? 'badge-warnings' : 'badge-valid';
    const badgeText = health === 'invalid' ? 'Invalid' : health === 'warnings' ? `${wf.warningCount || 1} warn` : 'Ready';
    return `
      <article class="wf-card">
        <button class="wf-card-main" type="button" data-open-wf="${escapeHtml(wf.id)}">
          <div class="wf-title-row">
            <span class="wf-name">${escapeHtml(wf.name || wf.id)}</span>
            <span class="status-badge ${badgeClass}">${escapeHtml(badgeText)}</span>
          </div>
          ${wf.description ? `<div class="wf-desc">${escapeHtml(wf.description)}</div>` : ''}
          <div class="wf-meta tabular">
            <span>${Number(wf.nodeCount || 0)} nodes</span>
            ${wf.exposedVarCount ? `<span>${Number(wf.exposedVarCount)} params</span>` : ''}
            <span>${escapeHtml(formatRelativeTime(wf.updatedAtUtc))}</span>
          </div>
        </button>
        <button class="wf-star-btn${isPinned ? ' is-pinned' : ''}" type="button" data-pin-wf="${escapeHtml(wf.id)}" aria-label="${isPinned ? 'Unpin favorite' : 'Pin favorite'}" aria-pressed="${String(isPinned)}">
          <svg class="ico" viewBox="0 0 24 24" aria-hidden="true">
            <polygon points="12 2 15.1 8.3 22 9.3 17 14.1 18.2 21 12 17.7 5.8 21 7 14.1 2 9.3 8.9 8.3 12 2" fill="${isPinned ? 'currentColor' : 'none'}"></polygon>
          </svg>
        </button>
      </article>
    `;
  }).join('');

  els.wfList.querySelectorAll('[data-open-wf]').forEach((btn) => {
    btn.addEventListener('click', () => openWorkflowRunSheet(btn.getAttribute('data-open-wf')));
  });
  els.wfList.querySelectorAll('[data-pin-wf]').forEach((btn) => {
    btn.addEventListener('click', (ev) => {
      ev.stopPropagation();
      togglePinnedWorkflow(btn.getAttribute('data-pin-wf'));
    });
  });
}

function togglePinnedWorkflow(id) {
  if (!id) return;
  const set = new Set(state.prefs.pinnedWorkflowIds);
  if (set.has(id)) set.delete(id);
  else set.add(id);
  state.prefs = saveRemotePrefs(storage, HOST, {
    ...state.prefs,
    pinnedWorkflowIds: Array.from(set)
  });
  triggerHaptic(10);
  renderWorkflows();
  renderLive();
}

function renderTriggers() {
  const snap = state.triggers;
  const armed = Boolean(snap && snap.armed);
  const allowArm = state.session.allowTriggerArming !== false;

  els.triggerMasterCard.classList.toggle('is-armed', armed);
  els.triggerMasterCard.classList.toggle('is-disarmed', !armed);
  els.triggerMasterTitle.textContent = armed ? 'Triggers Armed' : 'Triggers Disarmed';
  els.triggerMasterSub.textContent = armed
    ? 'Workflows with enabled triggers can launch automatically.'
    : (snap && snap.disarmReason ? snap.disarmReason : 'Automatic chat and hotkey triggers are paused.');
  els.triggerMasterBadge.textContent = armed ? 'Armed' : 'Off';
  els.triggerArmedCount.textContent = String((snap && snap.armedWorkflowCount) || 0);
  els.triggerActiveCount.textContent = String((snap && snap.activeTriggerCount) || 0);
  els.triggerQueuedCount.textContent = String((snap && snap.queuedCount) || 0);

  // Disarm is always allowed; Arm requires allowTriggerArming permission.
  if (armed) {
    els.btnTriggerMasterToggle.textContent = 'Disarm Triggers';
    els.btnTriggerMasterToggle.className = 'btn btn-danger btn-full';
    els.btnTriggerMasterToggle.disabled = !state.connected;
  } else {
    els.btnTriggerMasterToggle.textContent = 'Arm Triggers';
    els.btnTriggerMasterToggle.className = 'btn btn-primary btn-full';
    els.btnTriggerMasterToggle.disabled = !state.connected || !allowArm;
  }
  els.triggerPermissionNote.classList.toggle('hidden', allowArm);

  const wfs = snap && Array.isArray(snap.workflows) ? snap.workflows : [];
  els.triggerWfCount.textContent = String(wfs.length);
  if (!wfs.length) {
    els.triggerWfList.innerHTML = `<div class="empty-state">No workflows have triggers configured.</div>`;
  } else {
    els.triggerWfList.innerHTML = wfs.map((wf) => `
      <div class="row-item">
        <div class="row-main">
          <div class="row-title">${escapeHtml(wf.workflowName || wf.workflowId)}</div>
          <div class="row-sub tabular">${Number(wf.enabledTriggers || 0)}/${Number(wf.totalTriggers || 0)} active${wf.lastFiredAtUtc ? ` · ${escapeHtml(formatRelativeTime(wf.lastFiredAtUtc))}` : ''}</div>
        </div>
        <label class="switch" aria-label="Toggle triggers for ${escapeHtml(wf.workflowName || wf.workflowId)}">
          <input type="checkbox" data-wf-trigger-toggle="${escapeHtml(wf.workflowId)}" ${wf.triggersEnabled ? 'checked' : ''} ${!allowArm || !state.connected ? 'disabled' : ''} />
          <span class="switch-track"></span>
        </label>
      </div>
    `).join('');
    els.triggerWfList.querySelectorAll('[data-wf-trigger-toggle]').forEach((input) => {
      input.addEventListener('change', async () => {
        const workflowId = input.getAttribute('data-wf-trigger-toggle');
        const enabled = input.checked;
        try {
          const res = await rpc('triggers.setWorkflowEnabled', { workflowId, enabled });
          if (res && res.status) state.triggers = res.status;
          renderTriggers();
          triggerHaptic(12);
        } catch (err) {
          input.checked = !enabled;
          toast(err.message || 'Failed to update trigger.', 'error');
        }
      });
    });
  }

  els.triggerFeedCount.textContent = String(state.triggerFeed.length);
  if (!state.triggerFeed.length) {
    els.triggerFeed.innerHTML = `<div class="empty-state">No trigger events recorded this session.</div>`;
  } else {
    els.triggerFeed.innerHTML = state.triggerFeed.map((evt) => `
      <div class="row-item">
        <div class="row-main">
          <div class="row-title">${escapeHtml(evt.workflowName || evt.workflowId)}</div>
          <div class="row-sub">${escapeHtml(evt.triggerSource || evt.kind || 'trigger')} · ${escapeHtml(evt.outcome || 'fired')}${evt.detail ? ` — ${escapeHtml(evt.detail)}` : ''}</div>
        </div>
        <span class="section-count tabular">${escapeHtml(formatRelativeTime(evt.firedAtUtc))}</span>
      </div>
    `).join('');
  }
}

function renderHistory() {
  const filter = state.histFilter;
  const rows = state.history.filter((r) => {
    if (!r) return false;
    if (filter === 'all') return true;
    return String(r.status || '').toLowerCase() === filter;
  });

  if (!rows.length) {
    els.historyList.innerHTML = `<div class="list-card"><div class="empty-state">No execution records found.</div></div>`;
    return;
  }

  els.historyList.innerHTML = rows.map((run) => {
    const st = String(run.status || 'completed').toLowerCase();
    const badgeClass = st === 'completed' ? 'badge-completed' : st === 'faulted' || st === 'aborted' ? 'badge-faulted' : 'badge-paused';
    return `
      <button class="hist-card" type="button" data-open-run="${escapeHtml(run.runId)}">
        <div class="hist-top">
          <span class="hist-name">${escapeHtml(run.workflowName || run.workflowId)}</span>
          <span class="status-badge ${badgeClass}">${escapeHtml(st)}</span>
        </div>
        <div class="hist-meta tabular">
          <span>${escapeHtml(formatDurationMs(run.durationMs))}</span>
          <span>${Number(run.stepsExecuted || 0)} steps</span>
          <span>${escapeHtml(run.triggerSource || 'manual')}</span>
          <span>${escapeHtml(formatRelativeTime(run.finishedAtUtc || run.startedAtUtc))}</span>
        </div>
      </button>
    `;
  }).join('');

  els.historyList.querySelectorAll('[data-open-run]').forEach((btn) => {
    btn.addEventListener('click', () => openHistoryDetailSheet(btn.getAttribute('data-open-run')));
  });
}

function renderLogs() {
  const filtered = filterRemoteLogs(state.logs, { level: state.logLevel, query: state.logQuery });
  if (!filtered.length) {
    els.logStream.innerHTML = `<div class="empty-state">No log entries match your filter.</div>`;
    return;
  }

  els.logStream.innerHTML = filtered.map((entry) => {
    const date = entry.timestampUtc ? new Date(entry.timestampUtc) : null;
    const time = date && !Number.isNaN(date.getTime()) ? date.toTimeString().slice(0, 8) : '--:--:--';
    const lvl = String(entry.level || 'INFO').toUpperCase();
    const nodePart = entry.nodeId ? `<span class="log-node">[${escapeHtml(entry.nodeId)}]</span>` : '';
    return `
      <div class="log-line">
        <span class="log-time">${escapeHtml(time)}</span>
        <span class="log-lvl is-${escapeHtml(lvl)}">${escapeHtml(lvl.slice(0, 5))}</span>
        <span>${nodePart}${escapeHtml(entry.message || '')}</span>
      </div>
    `;
  }).join('');

  if (state.prefs.autoFollowLogs) {
    els.logStream.scrollTop = els.logStream.scrollHeight;
  }
}

function renderGame() {
  const g = state.game;
  const loggedIn = Boolean(g && g.isLoggedIn);
  els.gameLoginBadge.textContent = loggedIn ? 'Logged In' : 'Offline';
  els.gameLoginBadge.className = `status-badge ${loggedIn ? 'badge-online' : ''}`;

  els.gameTerritory.textContent = g ? String(g.territoryType ?? '—') : '—';
  const pos = g && g.playerPosition;
  els.gamePosition.textContent = pos && Number.isFinite(pos.x)
    ? `${pos.x.toFixed(1)}, ${pos.y.toFixed(1)}, ${pos.z.toFixed(1)}`
    : '—';
  els.gameGil.textContent = g && Number.isFinite(g.gil) ? g.gil.toLocaleString() : '—';
  els.gameLeves.textContent = g && Number.isFinite(g.leveAllowances) ? `${g.leveAllowances} (${g.acceptedLeveQuests || 0} active)` : '—';

  const flags = [];
  if (g) {
    if (g.isDead) flags.push({ label: 'Unconscious', cls: 'is-danger' });
    if (g.isDutyPopped) flags.push({ label: 'Duty Pop', cls: 'is-warn' });
    if (g.isInCutscene) flags.push({ label: 'Cutscene', cls: 'is-warn' });
    if (g.isInCombat) flags.push({ label: 'In Combat', cls: 'is-warn' });
    if (g.isOccupied) flags.push({ label: 'Occupied', cls: '' });
    if (g.isBoundByDuty) flags.push({ label: 'In Duty', cls: '' });
    if (g.isMounted) flags.push({ label: 'Mounted', cls: 'is-ok' });
    if (g.isBetweenAreas) flags.push({ label: 'Zoning', cls: '' });
  }
  els.gameFlags.innerHTML = flags.length
    ? flags.map((f) => `<span class="flag-chip ${f.cls}">${escapeHtml(f.label)}</span>`).join('')
    : `<span class="flag-chip">Idle / Clear</span>`;

  const inv = g && Array.isArray(g.watchedItems) ? g.watchedItems : [];
  els.gameInvCount.textContent = String(inv.length);
  if (!inv.length) {
    els.gameInventory.innerHTML = `<div class="list-card" style="grid-column:1/-1;"><div class="empty-state">No watched items yet.</div></div>`;
  } else {
    els.gameInventory.innerHTML = inv.map((item) => `
      <div class="inv-tile">
        <span class="inv-name">${escapeHtml(item.name || `Item ${item.itemId}`)}</span>
        <span class="inv-total tabular">${Number(item.totalCount || 0).toLocaleString()}</span>
        <span class="inv-split tabular">NQ ${Number(item.nqCount || 0)} · HQ ${Number(item.hqCount || 0)}</span>
      </div>
    `).join('');
  }

  const ext = g && g.extensionValues && typeof g.extensionValues === 'object' ? g.extensionValues : null;
  const extRows = [];
  if (ext) {
    for (const [ns, fields] of Object.entries(ext)) {
      if (!fields || typeof fields !== 'object') continue;
      for (const [k, v] of Object.entries(fields)) {
        extRows.push({ key: `${ns}.${k}`, val: formatValuePreview(v, 80) });
      }
    }
  }
  if (extRows.length > 0) {
    els.gameExtSection.classList.remove('hidden');
    els.gameExtList.innerHTML = extRows.map((row) => `
      <div class="row-item">
        <div class="row-main">
          <div class="row-title" style="font-family:var(--font-mono);font-size:13px;">${escapeHtml(row.key)}</div>
          <div class="row-sub tabular">${escapeHtml(row.val)}</div>
        </div>
      </div>
    `).join('');
  } else {
    els.gameExtSection.classList.add('hidden');
    els.gameExtList.innerHTML = '';
  }
}

/* ---------- Bottom Sheet Helpers ---------- */
function openSheet({ title, subtitle = '', bodyHtml = '', footerHtml = '', onClose = null }) {
  els.sheetTitle.textContent = title || 'Details';
  if (subtitle) {
    els.sheetSubtitle.textContent = subtitle;
    els.sheetSubtitle.classList.remove('hidden');
  } else {
    els.sheetSubtitle.textContent = '';
    els.sheetSubtitle.classList.add('hidden');
  }
  els.sheetBody.innerHTML = bodyHtml;
  if (footerHtml) {
    els.sheetFooter.innerHTML = footerHtml;
    els.sheetFooter.classList.remove('hidden');
  } else {
    els.sheetFooter.innerHTML = '';
    els.sheetFooter.classList.add('hidden');
  }
  state.sheetCloseCallback = onClose;
  els.sheetBackdrop.classList.remove('hidden');
}

function closeSheet() {
  els.sheetBackdrop.classList.add('hidden');
  const cb = state.sheetCloseCallback;
  state.sheetCloseCallback = null;
  if (typeof cb === 'function') cb();
}

function openInlineConfirmSheet({ title, body, confirmLabel, danger = false, onConfirm }) {
  openSheet({
    title,
    bodyHtml: `<p style="margin:0;color:var(--text-secondary);">${escapeHtml(body)}</p>`,
    footerHtml: `
      <div class="sheet-footer-row">
        <button id="sheet-cancel-btn" class="btn btn-secondary" type="button">Cancel</button>
        <button id="sheet-ok-btn" class="btn ${danger ? 'btn-danger' : 'btn-primary'}" type="button">${escapeHtml(confirmLabel)}</button>
      </div>
    `
  });
  document.getElementById('sheet-cancel-btn')?.addEventListener('click', closeSheet);
  document.getElementById('sheet-ok-btn')?.addEventListener('click', async () => {
    closeSheet();
    await onConfirm();
  });
}

function openStepInspectorSheet(step) {
  const errHtml = step.errorMessage
    ? `<div class="error-box"><strong>${escapeHtml(step.errorCode || 'Error')}:</strong> ${escapeHtml(step.errorMessage)}</div>`
    : '';
  const outputsText = JSON.stringify(step.outputs || {}, null, 2);
  openSheet({
    title: step.label || step.nodeId,
    subtitle: step.type || step.nodeId,
    bodyHtml: `
      <div class="hero-metrics" style="margin:0;padding:0;border:0;">
        <div class="metric-item"><dt>Status</dt><dd style="font-size:15px;">${escapeHtml(step.status || 'ok')}</dd></div>
        <div class="metric-item"><dt>Duration</dt><dd class="tabular" style="font-size:15px;">${escapeHtml(formatDurationMs(step.durationMs))}</dd></div>
        <div class="metric-item"><dt>Depth</dt><dd class="tabular" style="font-size:15px;">${Number(step.depth || 0)}</dd></div>
      </div>
      ${errHtml}
      <div class="field">
        <span class="field-label">Outputs</span>
        <pre class="json-box">${escapeHtml(outputsText)}</pre>
      </div>
    `,
    footerHtml: `<button id="sheet-done-btn" class="btn btn-secondary btn-full" type="button">Done</button>`
  });
  document.getElementById('sheet-done-btn')?.addEventListener('click', closeSheet);
}

async function openWorkflowRunSheet(workflowId) {
  if (!workflowId || !state.connected) return;
  openSheet({
    title: t('remote.quickTweak', 'Quick-Tweak'),
    subtitle: workflowId,
    bodyHtml: `<div class="empty-state">Loading workflow parameters...</div>`
  });

  let wf;
  try {
    wf = await rpc('workflow.get', { id: workflowId });
    state.workflowCache.set(workflowId, wf);
  } catch (err) {
    openSheet({
      title: 'Load Failed',
      subtitle: workflowId,
      bodyHtml: `<div class="error-box">${escapeHtml(err.message || 'Could not load workflow.')}</div>`,
      footerHtml: `<button id="sheet-done-btn" class="btn btn-secondary btn-full" type="button">Close</button>`
    });
    document.getElementById('sheet-done-btn')?.addEventListener('click', closeSheet);
    return;
  }

  const vars = wf && wf.variables && typeof wf.variables === 'object' ? wf.variables : {};
  const exposedEntries = Object.entries(vars).filter(([, def]) => def && def.exposed === true);
  const canStep = state.session.allowDebugStep !== false;
  const allowArm = state.session.allowTriggerArming !== false;
  const defaultMode = (!canStep && state.prefs.defaultLaunchMode === 'startPaused')
    ? 'live'
    : state.prefs.defaultLaunchMode;

  const varsHtml = exposedEntries.length
    ? exposedEntries.map(([name, def]) => {
      const type = String(def.type || 'string').toLowerCase();
      const label = def.label || name;
      const hint = def.description ? `<span class="field-hint">${escapeHtml(def.description)}</span>` : '';
      const val = def.default;
      if (type === 'bool' || type === 'boolean') {
        return `
          <div class="switch-row">
            <div class="switch-label">
              <span class="switch-title">${escapeHtml(label)}</span>
              ${hint}
            </div>
            <label class="switch">
              <input type="checkbox" data-var-input="${escapeHtml(name)}" ${val ? 'checked' : ''} />
              <span class="switch-track"></span>
            </label>
          </div>
        `;
      }
      if (type === 'json') {
        const jsonVal = val !== null && val !== undefined ? (typeof val === 'string' ? val : JSON.stringify(val, null, 2)) : '{}';
        return `
          <div class="field">
            <label class="field-label" for="var-${escapeHtml(name)}">${escapeHtml(label)} (JSON)</label>
            <textarea id="var-${escapeHtml(name)}" class="field-textarea" data-var-input="${escapeHtml(name)}">${escapeHtml(jsonVal)}</textarea>
            ${hint}
          </div>
        `;
      }
      const isInt = type === 'int' || type === 'integer';
      const isFloat = type === 'float' || type === 'double' || type === 'number';
      const inputType = isInt || isFloat ? 'text' : 'text';
      const inputMode = isInt ? 'numeric' : isFloat ? 'decimal' : 'text';
      return `
        <div class="field">
          <label class="field-label" for="var-${escapeHtml(name)}">${escapeHtml(label)}</label>
          <input id="var-${escapeHtml(name)}" class="field-input" type="${inputType}" inputmode="${inputMode}" data-var-input="${escapeHtml(name)}" value="${escapeHtml(val ?? '')}" />
          ${hint}
        </div>
      `;
    }).join('')
    : `<div class="field-hint">This workflow has no exposed parameters.</div>`;

  const hasTriggers = Array.isArray(wf.triggers) && wf.triggers.length > 0;
  const triggerToggleHtml = hasTriggers && allowArm ? `
    <div class="switch-row">
      <div class="switch-label">
        <span class="switch-title">Workflow Triggers</span>
        <span class="switch-sub">Allow automatic triggers for this workflow</span>
      </div>
      <label class="switch">
        <input type="checkbox" id="sheet-wf-trig-toggle" ${wf.triggersEnabled ? 'checked' : ''} />
        <span class="switch-track"></span>
      </label>
    </div>
  ` : '';

  const modesHtml = `
    <div class="field">
      <span class="field-label">${escapeHtml(t('remote.defaultLaunchMode', 'Launch Mode'))}</span>
      <div class="launch-modes" id="sheet-launch-modes">
        <button class="pill${defaultMode === 'live' ? ' active' : ''}" type="button" data-launch-mode="live">Live</button>
        <button class="pill${defaultMode === 'dryRun' ? ' active' : ''}" type="button" data-launch-mode="dryRun">Dry Run</button>
        ${canStep ? `<button class="pill${defaultMode === 'startPaused' ? ' active' : ''}" type="button" data-launch-mode="startPaused">Paused</button>` : ''}
      </div>
    </div>
  `;

  openSheet({
    title: wf.name || wf.id,
    subtitle: wf.id,
    bodyHtml: `
      ${wf.description ? `<p style="margin:0;color:var(--text-secondary);font-size:13.5px;">${escapeHtml(wf.description)}</p>` : ''}
      <div id="sheet-var-errors" class="error-box hidden"></div>
      ${modesHtml}
      ${triggerToggleHtml}
      <div class="pref-group-title">${escapeHtml(t('remote.quickTweak', 'Quick-Tweak'))}</div>
      ${varsHtml}
    `,
    footerHtml: `
      <button id="sheet-run-btn" class="btn btn-primary btn-full" type="button">Run Workflow</button>
    `
  });

  let selectedMode = defaultMode;
  els.sheetBody.querySelectorAll('[data-launch-mode]').forEach((btn) => {
    btn.addEventListener('click', () => {
      selectedMode = btn.getAttribute('data-launch-mode') || 'live';
      els.sheetBody.querySelectorAll('[data-launch-mode]').forEach((b) => b.classList.toggle('active', b === btn));
    });
  });

  document.getElementById('sheet-wf-trig-toggle')?.addEventListener('change', async (ev) => {
    const input = ev.currentTarget;
    try {
      const res = await rpc('triggers.setWorkflowEnabled', { workflowId: wf.id, enabled: input.checked });
      if (res && res.status) state.triggers = res.status;
      renderTriggers();
      toast('Trigger preference updated.', 'success');
    } catch (err) {
      input.checked = !input.checked;
      toast(err.message || 'Failed to update trigger.', 'error');
    }
  });

  document.getElementById('sheet-run-btn')?.addEventListener('click', async () => {
    const draft = {};
    els.sheetBody.querySelectorAll('[data-var-input]').forEach((el) => {
      const name = el.getAttribute('data-var-input');
      if (!name) return;
      draft[name] = el.type === 'checkbox' ? el.checked : el.value;
    });

    const { values, errors } = coerceExposedOverrides(vars, draft);
    const errBox = document.getElementById('sheet-var-errors');
    if (errors.length > 0) {
      if (errBox) {
        errBox.textContent = errors.map((e) => e.message).join(' ');
        errBox.classList.remove('hidden');
      }
      triggerHaptic([20, 40, 20]);
      return;
    }
    errBox?.classList.add('hidden');

    const launch = async () => {
      try {
        await rpc('run.start', {
          id: wf.id,
          dryRun: selectedMode === 'dryRun',
          startPaused: selectedMode === 'startPaused' && canStep,
          variables: values
        });
        closeSheet();
        setActiveTab('live');
        triggerHaptic(22);
        toast(`Started ${wf.name || wf.id}`, 'success');
      } catch (err) {
        toast(err.message || 'Failed to start workflow.', 'error');
      }
    };

    if (selectedMode === 'live' && state.prefs.confirmBeforeLiveRun) {
      openInlineConfirmSheet({
        title: `Run "${wf.name || wf.id}" Live?`,
        body: 'This will execute real in-game actions using the current parameters.',
        confirmLabel: 'Run Live',
        onConfirm: launch
      });
      return;
    }
    await launch();
  });
}

async function openHistoryDetailSheet(runId) {
  if (!runId || !state.connected) return;
  openSheet({
    title: 'Execution Detail',
    subtitle: runId,
    bodyHtml: `<div class="empty-state">Loading execution trace...</div>`
  });

  try {
    const detail = await rpc('history.get', { runId });
    const summary = detail && detail.summary ? detail.summary : {};
    const steps = buildStepTimeline(detail);
    const logs = detail && Array.isArray(detail.logs) ? detail.logs : [];
    const logsHtml = logs.length
      ? logs.slice(-80).map((entry) => `<div class="log-line"><span class="log-time">${escapeHtml(String(entry.timestampUtc || '').slice(11, 19))}</span><span class="log-lvl is-${escapeHtml(String(entry.level || 'INFO').toUpperCase())}">${escapeHtml(String(entry.level || 'INFO').slice(0, 5).toUpperCase())}</span><span>${escapeHtml(entry.message || '')}</span></div>`).join('')
      : `<div class="empty-state">No logs captured.</div>`;

    openSheet({
      title: summary.workflowName || summary.workflowId || 'Execution Detail',
      subtitle: `${summary.status || 'unknown'} · ${formatDurationMs(summary.durationMs)}`,
      bodyHtml: `
        ${summary.statusReason ? `<div class="error-box">${escapeHtml(summary.statusReason)}</div>` : ''}
        <div class="pref-group-title">${escapeHtml(t('remote.stepTimeline', 'Step Timeline'))} (${steps.length})</div>
        <div class="timeline-card">${renderStepTimelineHtml(steps)}</div>
        <div class="pref-group-title">${escapeHtml(t('remote.tabLogs', 'Logs'))} (${logs.length})</div>
        <div class="log-stream" style="max-height:220px;">${logsHtml}</div>
      `,
      footerHtml: `<button id="sheet-done-btn" class="btn btn-secondary btn-full" type="button">Close</button>`
    });
    els.sheetBody.querySelectorAll('[data-step-index]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const idx = Number(btn.getAttribute('data-step-index'));
        if (steps[idx]) openStepInspectorSheet(steps[idx]);
      });
    });
    document.getElementById('sheet-done-btn')?.addEventListener('click', closeSheet);
  } catch (err) {
    openSheet({
      title: 'Execution Detail',
      subtitle: runId,
      bodyHtml: `<div class="error-box">${escapeHtml(err.message || 'Could not load execution detail.')}</div>`,
      footerHtml: `<button id="sheet-done-btn" class="btn btn-secondary btn-full" type="button">Close</button>`
    });
    document.getElementById('sheet-done-btn')?.addEventListener('click', closeSheet);
  }
}

function openStepMoreSheet() {
  if (state.session.allowDebugStep === false) return;
  openSheet({
    title: 'Debug Stepping',
    bodyHtml: `
      <div style="display:flex;flex-direction:column;gap:10px;">
        <button id="sheet-step-over" class="btn btn-secondary btn-full" type="button">Step Over</button>
        <button id="sheet-step-into" class="btn btn-secondary btn-full" type="button">Step Into Sub-Workflow</button>
        <button id="sheet-step-out" class="btn btn-secondary btn-full" type="button">Step Out</button>
      </div>
    `
  });
  const bind = (id, method) => {
    document.getElementById(id)?.addEventListener('click', async () => {
      closeSheet();
      try {
        await rpc(method);
        triggerHaptic(12);
      } catch (err) {
        toast(err.message || 'Step command failed.', 'error');
      }
    });
  };
  bind('sheet-step-over', 'run.step');
  bind('sheet-step-into', 'run.stepInto');
  bind('sheet-step-out', 'run.stepOut');
}

function openCustomizeSheet() {
  const p = state.prefs;
  const optList = (items, selected) => items.map((item) => `<option value="${escapeHtml(item)}"${item === selected ? ' selected' : ''}>${escapeHtml(item)}</option>`).join('');

  openSheet({
    title: t('remote.customize', 'Customize'),
    subtitle: state.session.label || 'This device',
    bodyHtml: `
      <div class="field">
        <label class="field-label" for="pref-theme">Theme</label>
        <select id="pref-theme" class="field-select">${optList(REMOTE_THEMES, p.theme)}</select>
      </div>
      <div class="field">
        <label class="field-label" for="pref-lang">Language</label>
        <select id="pref-lang" class="field-select">${optList(REMOTE_LANGUAGES, p.language)}</select>
      </div>
      <div class="field">
        <label class="field-label" for="pref-density">${escapeHtml(t('remote.density', 'Layout Density'))}</label>
        <select id="pref-density" class="field-select">${optList(REMOTE_DENSITIES, p.density)}</select>
      </div>
      <div class="field">
        <label class="field-label" for="pref-launch">${escapeHtml(t('remote.defaultLaunchMode', 'Default Launch Mode'))}</label>
        <select id="pref-launch" class="field-select">${optList(REMOTE_LAUNCH_MODES, p.defaultLaunchMode)}</select>
      </div>
      <div class="field">
        <label class="field-label" for="pref-tab">Starting Tab</label>
        <select id="pref-tab" class="field-select">${optList(REMOTE_TABS, p.favoriteTab)}</select>
      </div>
      <div class="field">
        <label class="field-label" for="pref-log-size">Log Font Size</label>
        <select id="pref-log-size" class="field-select">${optList(REMOTE_LOG_FONT_SIZES, p.logFontSize)}</select>
      </div>
      <div class="switch-row">
        <span class="switch-title">Auto-Follow Logs</span>
        <label class="switch"><input type="checkbox" id="pref-follow" ${p.autoFollowLogs ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
      <div class="switch-row">
        <span class="switch-title">Confirm Before Arming Triggers</span>
        <label class="switch"><input type="checkbox" id="pref-confirm-arm" ${p.confirmBeforeArm ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
      <div class="switch-row">
        <span class="switch-title">Confirm Before Live Run</span>
        <label class="switch"><input type="checkbox" id="pref-confirm-live" ${p.confirmBeforeLiveRun ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
      <div class="switch-row">
        <span class="switch-title">${escapeHtml(t('remote.hapticAlerts', 'Haptic Alerts'))}</span>
        <label class="switch"><input type="checkbox" id="pref-haptics" ${p.haptics ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
      <div class="switch-row">
        <span class="switch-title">${escapeHtml(t('remote.audioChime', 'Audio Chime'))}</span>
        <label class="switch"><input type="checkbox" id="pref-chime" ${p.audioChime ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
      <div class="switch-row">
        <span class="switch-title">${escapeHtml(t('remote.wakeLock', 'Keep Screen Awake'))}</span>
        <label class="switch"><input type="checkbox" id="pref-wakelock" ${p.wakeLock ? 'checked' : ''} /><span class="switch-track"></span></label>
      </div>
    `,
    footerHtml: `
      <button id="pref-signout-btn" class="btn btn-danger btn-full" type="button">${escapeHtml(t('remote.signOut', 'Forget This Device'))}</button>
    `
  });

  const saveField = async (partial, refreshLang = false) => {
    state.prefs = saveRemotePrefs(storage, HOST, { ...state.prefs, ...partial });
    applyAppearance();
    renderLogs();
    await syncWakeLock();
    if (refreshLang && state.connected) {
      await loadI18nBundle();
    }
  };

  document.getElementById('pref-theme')?.addEventListener('change', (e) => saveField({ theme: e.target.value }));
  document.getElementById('pref-lang')?.addEventListener('change', (e) => saveField({ language: e.target.value }, true));
  document.getElementById('pref-density')?.addEventListener('change', (e) => saveField({ density: e.target.value }));
  document.getElementById('pref-launch')?.addEventListener('change', (e) => saveField({ defaultLaunchMode: e.target.value }));
  document.getElementById('pref-tab')?.addEventListener('change', (e) => saveField({ favoriteTab: e.target.value }));
  document.getElementById('pref-log-size')?.addEventListener('change', (e) => saveField({ logFontSize: e.target.value }));
  document.getElementById('pref-follow')?.addEventListener('change', (e) => {
    els.btnLogFollow.classList.toggle('is-active', e.target.checked);
    els.btnLogFollow.setAttribute('aria-pressed', String(e.target.checked));
    saveField({ autoFollowLogs: e.target.checked });
  });
  document.getElementById('pref-confirm-arm')?.addEventListener('change', (e) => saveField({ confirmBeforeArm: e.target.checked }));
  document.getElementById('pref-confirm-live')?.addEventListener('change', (e) => saveField({ confirmBeforeLiveRun: e.target.checked }));
  document.getElementById('pref-haptics')?.addEventListener('change', (e) => saveField({ haptics: e.target.checked }));
  document.getElementById('pref-chime')?.addEventListener('change', (e) => saveField({ audioChime: e.target.checked }));
  document.getElementById('pref-wakelock')?.addEventListener('change', (e) => saveField({ wakeLock: e.target.checked }));
  document.getElementById('pref-signout-btn')?.addEventListener('click', () => {
    openInlineConfirmSheet({
      title: t('remote.signOut', 'Forget This Device'),
      body: 'This clears the saved pairing token from this browser. Scan a new QR code in /af to reconnect.',
      confirmLabel: 'Forget Device',
      danger: true,
      onConfirm: () => {
        clearRemoteAuthTokens(storage, HOST);
        state.auth = { mode: 'none', pair: '', deviceToken: '', token: '' };
        state.revoked = false;
        if (client) {
          client.dispose();
          client = null;
        }
        setConnectionUi('offline', t('remote.offline', 'Offline'));
        updateGateVisibility();
      }
    });
  });
}

async function loadI18nBundle() {
  try {
    const requested = state.prefs.language !== 'auto'
      ? state.prefs.language
      : (state.session.language || 'auto');
    const bundle = await rpc('i18n.getBundle', { lang: requested });
    if (bundle && typeof bundle === 'object') {
      state.i18n = {
        lang: bundle.lang || 'auto',
        resolvedLang: bundle.resolvedLang || 'en',
        strings: bundle.strings && typeof bundle.strings === 'object' ? bundle.strings : {}
      };
      applyI18nLabels();
    }
  } catch {
    // Keep English fallback labels on transient RPC failure.
  }
}

async function refreshAll() {
  if (!state.connected) return;
  try {
    const session = await rpc('remote.sessionInfo');
    if (session && typeof session === 'object') {
      state.session = { ...state.session, ...session };
      els.headerDeviceLabel.textContent = state.session.label || 'Remote';
      applyAppearance();
      renderControlBar();
      renderTriggers();
    }
  } catch {
    // Continue loading core snapshots.
  }

  await loadI18nBundle();

  const [workflows, game, triggers, logs, hist] = await Promise.all([
    rpc('workflow.list').catch(() => []),
    rpc('game.status').catch(() => null),
    rpc('triggers.status').catch(() => null),
    rpc('run.logs').catch(() => []),
    rpc('history.list', { limit: 50, offset: 0 }).catch(() => ({ items: [] }))
  ]);

  if (Array.isArray(workflows)) state.workflows = workflows;
  if (game && typeof game === 'object') state.game = game;
  if (triggers && typeof triggers === 'object') state.triggers = triggers;
  if (Array.isArray(logs)) state.logs = logs.slice(-MAX_LOGS);
  if (hist && Array.isArray(hist.items)) state.history = hist.items;

  renderLive();
  renderWorkflows();
  renderTriggers();
  renderHistory();
  renderLogs();
  renderGame();
}

function handleServerEvent(event, payload) {
  if (event === 'remote.paired' && payload && typeof payload === 'object') {
    const token = payload.deviceToken || payload.token || '';
    if (token) {
      persistRemoteDeviceToken(storage, HOST, token);
      state.auth = { mode: 'device', pair: '', deviceToken: token, token: '' };
      if (client) {
        client.setUrl(buildRemoteWsUrl(PROTOCOL, HOST, state.auth));
      }
      if (payload.label) {
        state.session.label = payload.label;
        els.headerDeviceLabel.textContent = payload.label;
      }
      toast('Device paired successfully.', 'success');
      triggerHaptic(20);
      refreshAll();
    }
    return;
  }

  if (event === 'remote.revoked') {
    clearRemoteAuthTokens(storage, HOST);
    state.auth = { mode: 'none', pair: '', deviceToken: '', token: '' };
    state.revoked = true;
    closeSheet();
    if (client) {
      client.dispose();
      client = null;
    }
    setConnectionUi('offline', 'Revoked');
    updateGateVisibility();
    triggerHaptic([40, 60, 40]);
    return;
  }

  if (event === 'run.state' && payload && typeof payload === 'object') {
    const nextStatus = String(payload.status || 'idle').toLowerCase();
    if (nextStatus !== state.lastRunStatus) {
      if (nextStatus === 'faulted') {
        triggerHaptic([35, 50, 35]);
        playChime('fault');
      } else if (nextStatus === 'paused') {
        triggerHaptic(24);
        playChime('paused');
      } else if (nextStatus === 'completed' && state.lastRunStatus === 'running') {
        triggerHaptic(18);
        playChime('completed');
      }
      state.lastRunStatus = nextStatus;
    }
    state.run = payload;
    renderLive();
    return;
  }

  if (event === 'run.log' && payload && typeof payload === 'object') {
    state.logs.push(payload);
    if (state.logs.length > MAX_LOGS) state.logs.splice(0, state.logs.length - MAX_LOGS);
    if (state.activeTab === 'executions' && state.execView === 'logs') renderLogs();
    return;
  }

  if (event === 'game.status' && payload && typeof payload === 'object') {
    state.game = payload;
    renderGame();
    if (state.run) renderLive();
    return;
  }

  if (event === 'workflow.changed') {
    state.workflowCache.clear();
    rpc('workflow.list').then((list) => {
      if (Array.isArray(list)) {
        state.workflows = list;
        renderWorkflows();
        renderLive();
      }
    }).catch(() => {});
    return;
  }

  if (event === 'history.changed') {
    rpc('history.list', { limit: 50, offset: 0 }).then((res) => {
      if (res && Array.isArray(res.items)) {
        state.history = res.items;
        renderHistory();
      }
    }).catch(() => {});
    return;
  }

  if (event === 'triggers.state' && payload && typeof payload === 'object') {
    state.triggers = payload;
    renderTriggers();
    return;
  }

  if (event === 'triggers.fired' && payload && typeof payload === 'object') {
    state.triggerFeed.unshift(payload);
    if (state.triggerFeed.length > MAX_TRIGGER_FEED) state.triggerFeed.length = MAX_TRIGGER_FEED;
    renderTriggers();
  }
}

function connectSocket() {
  const wsUrl = buildRemoteWsUrl(PROTOCOL, HOST, state.auth, guessDeviceLabel());
  if (!wsUrl) {
    setConnectionUi('offline', 'Pair Required');
    updateGateVisibility();
    return;
  }
  client = new StudioWsClient({
    url: wsUrl,
    createSocket: (url) => new WebSocket(url),
    onStatusChange: (mode, detail) => setConnectionUi(mode, detail),
    onOpen: () => {
      refreshAll();
    },
    onEvent: (event, payload) => handleServerEvent(event, payload)
  });
  client.connect();
}

function bindEvents() {
  // Bottom tabs
  els.tabBar.querySelectorAll('.tab-item').forEach((btn) => {
    btn.addEventListener('click', () => {
      const tab = btn.getAttribute('data-tab');
      if (tab) setActiveTab(tab);
    });
  });

  // Header & gate buttons
  els.btnCustomize.addEventListener('click', openCustomizeSheet);
  els.connPill.addEventListener('click', () => {
    if (client && !client.isOpen) client.reconnectNow();
    else if (state.connected) refreshAll();
  });
  els.btnRevokedReset.addEventListener('click', () => {
    state.revoked = false;
    state.auth = { mode: 'none', pair: '', deviceToken: '', token: '' };
    updateGateVisibility();
  });

  // Sheet backdrop & close button
  els.btnSheetClose.addEventListener('click', closeSheet);
  els.sheetBackdrop.addEventListener('click', (ev) => {
    if (ev.target === els.sheetBackdrop) closeSheet();
  });

  // Pinned quick-launch chips (delegated)
  els.pinnedChips.addEventListener('click', (ev) => {
    const btn = ev.target.closest?.('[data-launch-wf]');
    if (btn) openWorkflowRunSheet(btn.getAttribute('data-launch-wf'));
  });

  // Workflow search & filters
  els.wfSearch.addEventListener('input', () => {
    state.wfQuery = els.wfSearch.value || '';
    renderWorkflows();
  });
  els.wfFilterPills.querySelectorAll('[data-wf-filter]').forEach((pill) => {
    pill.addEventListener('click', () => {
      state.wfFilter = pill.getAttribute('data-wf-filter') || 'all';
      els.wfFilterPills.querySelectorAll('[data-wf-filter]').forEach((p) => {
        const active = p === pill;
        p.classList.toggle('active', active);
        p.setAttribute('aria-selected', String(active));
      });
      renderWorkflows();
    });
  });

  // Triggers master button
  els.btnTriggerMasterToggle.addEventListener('click', async () => {
    const armed = Boolean(state.triggers && state.triggers.armed);
    const perform = async () => {
      try {
        const next = await rpc('triggers.setArmed', {
          armed: !armed,
          reason: !armed ? 'Armed from Phone Remote' : 'Disarmed from Phone Remote'
        });
        if (next && typeof next === 'object') state.triggers = next;
        renderTriggers();
        triggerHaptic(20);
        toast(!armed ? 'Triggers armed.' : 'Triggers disarmed.', !armed ? 'warning' : 'success');
      } catch (err) {
        toast(err.message || 'Failed to update triggers.', 'error');
      }
    };

    if (!armed && state.prefs.confirmBeforeArm) {
      openInlineConfirmSheet({
        title: t('remote.armConfirmTitle', 'Arm Automatic Triggers?'),
        body: t('remote.armConfirmBody', 'Workflows with triggers enabled will start automatically when their conditions fire.'),
        confirmLabel: 'Arm Triggers',
        onConfirm: perform
      });
      return;
    }
    await perform();
  });

  // Executions segmented toggle & filters
  els.segHistory.addEventListener('click', () => setExecView('history'));
  els.segLogs.addEventListener('click', () => {
    setExecView('logs');
    renderLogs();
  });
  els.histFilterPills.querySelectorAll('[data-hist-filter]').forEach((pill) => {
    pill.addEventListener('click', () => {
      state.histFilter = pill.getAttribute('data-hist-filter') || 'all';
      els.histFilterPills.querySelectorAll('[data-hist-filter]').forEach((p) => {
        const active = p === pill;
        p.classList.toggle('active', active);
        p.setAttribute('aria-selected', String(active));
      });
      renderHistory();
    });
  });

  // Logs search, level chips, follow & copy
  els.logSearch.addEventListener('input', () => {
    state.logQuery = els.logSearch.value || '';
    renderLogs();
  });
  els.logLevelPills.querySelectorAll('[data-log-level]').forEach((pill) => {
    pill.addEventListener('click', () => {
      state.logLevel = pill.getAttribute('data-log-level') || 'all';
      els.logLevelPills.querySelectorAll('[data-log-level]').forEach((p) => {
        const active = p === pill;
        p.classList.toggle('active', active);
        p.setAttribute('aria-selected', String(active));
      });
      renderLogs();
    });
  });
  els.btnLogFollow.classList.toggle('is-active', state.prefs.autoFollowLogs);
  els.btnLogFollow.setAttribute('aria-pressed', String(state.prefs.autoFollowLogs));
  els.btnLogFollow.addEventListener('click', () => {
    const next = !state.prefs.autoFollowLogs;
    state.prefs = saveRemotePrefs(storage, HOST, { ...state.prefs, autoFollowLogs: next });
    els.btnLogFollow.classList.toggle('is-active', next);
    els.btnLogFollow.setAttribute('aria-pressed', String(next));
    if (next) els.logStream.scrollTop = els.logStream.scrollHeight;
  });
  els.btnLogCopy.addEventListener('click', async () => {
    const filtered = filterRemoteLogs(state.logs, { level: state.logLevel, query: state.logQuery });
    const text = filtered.map((e) => `[${e.timestampUtc || ''}] [${String(e.level || 'INFO').toUpperCase()}]${e.nodeId ? ` [${e.nodeId}]` : ''} ${e.message || ''}`).join('\n');
    try {
      if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
        await navigator.clipboard.writeText(text);
        toast(`Copied ${filtered.length} log line(s).`, 'success');
      } else {
        throw new Error('Clipboard unavailable');
      }
    } catch {
      toast('Clipboard unavailable on this browser.', 'warning');
    }
  });

  // Sticky control bar actions
  els.btnEstop.addEventListener('click', async () => {
    try {
      await rpc('run.stop');
      triggerHaptic([30, 40, 30]);
      toast('Emergency Stop sent.', 'warning');
    } catch (err) {
      toast(err.message || 'Emergency Stop failed.', 'error');
    }
  });
  els.btnStep.addEventListener('click', async () => {
    try {
      await rpc('run.step');
      triggerHaptic(12);
    } catch (err) {
      toast(err.message || 'Step failed.', 'error');
    }
  });
  els.btnStepMore.addEventListener('click', openStepMoreSheet);
  els.btnPrimaryRun.addEventListener('click', async () => {
    const status = String((state.run && state.run.status) || 'idle').toLowerCase();
    if (status === 'running') {
      try {
        await rpc('run.pause');
        triggerHaptic(16);
      } catch (err) {
        toast(err.message || 'Pause failed.', 'error');
      }
      return;
    }
    if (status === 'paused') {
      try {
        await rpc('run.resume');
        triggerHaptic(16);
      } catch (err) {
        toast(err.message || 'Resume failed.', 'error');
      }
      return;
    }
    setActiveTab('workflows');
  });

  // System theme & visibility listeners
  mediaLight?.addEventListener?.('change', applyAppearance);
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') {
      syncWakeLock();
      if (client && !client.isOpen && state.auth.mode !== 'none' && !state.revoked) {
        client.reconnectNow();
      }
    }
  });
}

function init() {
  state.auth = extractRemoteAuthParams({
    search: window.location.search,
    pathname: window.location.pathname,
    hash: window.location.hash,
    host: HOST,
    storage,
    replaceUrl: (url) => window.history.replaceState(null, '', url)
  });

  applyAppearance();
  applyI18nLabels();
  bindEvents();
  setActiveTab(state.prefs.favoriteTab || 'live');
  renderLive();
  renderWorkflows();
  renderTriggers();
  renderHistory();
  renderLogs();
  renderGame();
  syncWakeLock();
  connectSocket();
}

init();
