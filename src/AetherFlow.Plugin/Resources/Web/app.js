import {
  GraphStore,
  parseConfigValue,
  inferGhostPorts,
  computeFitView
} from './graph-store.js';

const token = new URLSearchParams(window.location.search).get('token') || '';
const wsUrl = `ws://${window.location.host}/ws?token=${encodeURIComponent(token)}`;
const SAFE_ID_RE = /^[a-zA-Z0-9_-]{1,64}$/;
const BACKOFF_MIN_MS = 1000;
const BACKOFF_MAX_MS = 8000;

const store = new GraphStore({ maxHistory: 100 });

const state = {
  ws: null,
  rpcSeq: 1,
  pending: new Map(),
  reconnectDelayMs: BACKOFF_MIN_MS,
  reconnectTimer: null,
  schemas: [],
  schemaById: new Map(),
  workflows: [],
  selectedNodeId: null,
  clipboard: null,
  pasteCount: 0,
  run: null,
  game: null,
  validation: null,
  validationCollapsed: false,
  validationTimer: null,
  validationSeq: 0,
  pan: { x: 40, y: 40 },
  zoom: 1,
  draggingNode: null,
  panning: null,
  connectingFrom: null,
  mouseCanvas: { x: 0, y: 0 },
  modalHandler: null
};

const els = {
  wfSelect: document.getElementById('wf-select'),
  dirtyBadge: document.getElementById('dirty-badge'),
  btnNew: document.getElementById('btn-new'),
  btnRenameWf: document.getElementById('btn-rename-wf'),
  btnDeleteWf: document.getElementById('btn-delete-wf'),
  btnSave: document.getElementById('btn-save'),
  btnExport: document.getElementById('btn-export'),
  btnCopyJson: document.getElementById('btn-copy-json'),
  btnImport: document.getElementById('btn-import'),
  btnUndo: document.getElementById('btn-undo'),
  btnRedo: document.getElementById('btn-redo'),
  btnRun: document.getElementById('btn-run'),
  btnPause: document.getElementById('btn-pause'),
  btnStep: document.getElementById('btn-step'),
  btnStop: document.getElementById('btn-stop'),
  btnFit: document.getElementById('btn-fit'),
  btnAddVar: document.getElementById('btn-add-var'),
  btnDuplicateNode: document.getElementById('btn-duplicate-node'),
  btnDeleteNode: document.getElementById('btn-delete-node'),
  paletteSearch: document.getElementById('palette-search'),
  paletteList: document.getElementById('palette-list'),
  varList: document.getElementById('var-list'),
  canvasWrap: document.getElementById('canvas-wrap'),
  canvasStage: document.getElementById('canvas-stage'),
  edgeLayer: document.getElementById('edge-layer'),
  nodeLayer: document.getElementById('node-layer'),
  inspHeading: document.getElementById('insp-heading'),
  inspBody: document.getElementById('inspector-body'),
  wsPill: document.getElementById('ws-pill'),
  runPill: document.getElementById('run-pill'),
  gamePill: document.getElementById('game-pill'),
  stepCounter: document.getElementById('step-counter'),
  logList: document.getElementById('log-list'),
  zoomLabel: document.getElementById('zoom-label'),
  validationBanner: document.getElementById('validation-banner'),
  valErrBadge: document.getElementById('val-err-badge'),
  valWarnBadge: document.getElementById('val-warn-badge'),
  valOkBadge: document.getElementById('val-ok-badge'),
  valHint: document.getElementById('val-hint'),
  btnToggleValidation: document.getElementById('btn-toggle-validation'),
  validationList: document.getElementById('validation-list'),
  modalBackdrop: document.getElementById('modal-backdrop'),
  modalTitle: document.getElementById('modal-title'),
  modalClose: document.getElementById('modal-close'),
  modalForm: document.getElementById('modal-form'),
  modalContent: document.getElementById('modal-content'),
  modalError: document.getElementById('modal-error'),
  modalCancel: document.getElementById('modal-cancel'),
  modalConfirm: document.getElementById('modal-confirm')
};

function cssEscape(value) {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return CSS.escape(String(value));
  }
  return String(value).replace(/([^\w-])/g, '\\$1');
}

function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, c => ({
    '&': '&amp;',
    '<': '&lt;',
    '>': '&gt;',
    '"': '&quot;',
    "'": '&#39;'
  }[c]));
}

function slugifyWorkflowId(name) {
  const slug = String(name || '')
    .toLowerCase()
    .replace(/[^a-z0-9_-]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 64);
  return slug || `wf-${Date.now()}`;
}

function isEditableElement(target) {
  if (!target || typeof target !== 'object') return false;
  const tag = (target.tagName || '').toUpperCase();
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || Boolean(target.isContentEditable);
}

function isModalOpen() {
  return !els.modalBackdrop.classList.contains('hidden');
}

function updateToolbarState() {
  const hasWf = Boolean(store.workflow);
  els.dirtyBadge.classList.toggle('hidden', !store.isDirty);
  els.btnUndo.disabled = !store.canUndo;
  els.btnRedo.disabled = !store.canRedo;
  els.btnSave.disabled = !hasWf;
  els.btnRenameWf.disabled = !hasWf;
  els.btnDeleteWf.disabled = !hasWf;
  els.btnExport.disabled = !hasWf;
  els.btnCopyJson.disabled = !hasWf;
}

store.subscribe(() => {
  updateToolbarState();
  if (store.workflow && state.ws && state.ws.readyState === WebSocket.OPEN) {
    scheduleValidation();
  }
});

// ---------------------------------------------------------------------------
// WebSocket RPC + exponential backoff
// ---------------------------------------------------------------------------

function rejectPendingRpc(reason) {
  const error = new Error(reason);
  for (const [, waiter] of state.pending) {
    waiter.reject(error);
  }
  state.pending.clear();
}

function rpc(method, params = {}) {
  return new Promise((resolve, reject) => {
    if (!state.ws || state.ws.readyState !== WebSocket.OPEN) {
      reject(new Error('WebSocket disconnected.'));
      return;
    }
    const id = String(state.rpcSeq++);
    state.pending.set(id, { resolve, reject });
    try {
      state.ws.send(JSON.stringify({ id, method, params }));
    } catch (err) {
      state.pending.delete(id);
      reject(err);
    }
  });
}

function appendLog(entry) {
  const div = document.createElement('div');
  div.className = `log-${entry.level || 'INFO'}`;
  const time = entry.timestampUtc ? new Date(entry.timestampUtc).toTimeString().slice(0, 8) : '--:--:--';
  const node = entry.nodeId ? `[${entry.nodeId}] ` : '';
  div.textContent = `${time} [${entry.level || 'INFO'}] ${node}${entry.message}`;
  els.logList.prepend(div);
  while (els.logList.children.length > 200) els.logList.lastChild.remove();
}

function applyNodeSchemas(schemas) {
  state.schemas = Array.isArray(schemas) ? schemas : [];
  state.schemaById = new Map(state.schemas.map(s => [s.typeId, s]));
  renderPalette();
}

function connect() {
  if (state.reconnectTimer) {
    clearTimeout(state.reconnectTimer);
    state.reconnectTimer = null;
  }

  els.wsPill.textContent = 'Connecting...';
  els.wsPill.className = 'pill pill-warn';

  const ws = new WebSocket(wsUrl);
  state.ws = ws;

  ws.onopen = async () => {
    state.reconnectDelayMs = BACKOFF_MIN_MS;
    els.wsPill.textContent = 'Connected';
    els.wsPill.className = 'pill pill-ok';
    try {
      const schemas = await rpc('registry.getNodeSchemas');
      applyNodeSchemas(schemas);
      await refreshWorkflows();
      const logs = await rpc('run.logs');
      els.logList.innerHTML = '';
      if (Array.isArray(logs)) {
        logs.forEach(appendLog);
      }
    } catch (err) {
      appendLog({ level: 'ERROR', message: err.message });
    }
  };

  ws.onmessage = (ev) => {
    let msg;
    try {
      msg = JSON.parse(ev.data);
    } catch {
      return;
    }

    if (msg.id && state.pending.has(msg.id)) {
      const { resolve, reject } = state.pending.get(msg.id);
      state.pending.delete(msg.id);
      if (msg.ok) resolve(msg.result);
      else reject(new Error(msg.error || 'RPC failed'));
      return;
    }

    if (msg.event === 'run.state') {
      state.run = msg.payload;
      applyRunStateIncremental();
    } else if (msg.event === 'run.log') {
      appendLog(msg.payload);
    } else if (msg.event === 'game.status') {
      state.game = msg.payload;
      updateGamePill();
    } else if (msg.event === 'registry.changed') {
      applyNodeSchemas(msg.payload);
      renderCanvas();
      if (state.selectedNodeId && !isEditableElement(document.activeElement)) {
        renderInspector();
      }
      scheduleValidation();
      appendLog({ level: 'INFO', message: `Node catalog updated (${state.schemas.length} nodes).` });
    }
  };

  ws.onclose = () => {
    if (state.ws === ws) {
      state.ws = null;
    }
    rejectPendingRpc('WebSocket connection closed.');
    const waitSec = Math.round(state.reconnectDelayMs / 1000);
    els.wsPill.textContent = `Disconnected (retry in ${waitSec}s)`;
    els.wsPill.className = 'pill pill-err';
    const delay = state.reconnectDelayMs;
    state.reconnectDelayMs = Math.min(BACKOFF_MAX_MS, state.reconnectDelayMs * 2);
    state.reconnectTimer = setTimeout(connect, delay);
  };
}

// ---------------------------------------------------------------------------
// Inline HTML Modal System (zero browser prompt/confirm)
// ---------------------------------------------------------------------------

function closeModal() {
  els.modalBackdrop.classList.add('hidden');
  els.modalContent.innerHTML = '';
  els.modalError.textContent = '';
  els.modalError.classList.add('hidden');
  els.modalConfirm.className = 'btn btn-primary';
  els.modalConfirm.textContent = 'Confirm';
  state.modalHandler = null;
}

function setModalError(message) {
  if (!message) {
    els.modalError.textContent = '';
    els.modalError.classList.add('hidden');
  } else {
    els.modalError.textContent = message;
    els.modalError.classList.remove('hidden');
  }
}

function openModal({ title, confirmLabel = 'Confirm', confirmClass = 'btn btn-primary', bodyHtml, onInit, onSubmit }) {
  els.modalTitle.textContent = title;
  els.modalConfirm.textContent = confirmLabel;
  els.modalConfirm.className = confirmClass;
  els.modalContent.innerHTML = bodyHtml;
  setModalError('');
  state.modalHandler = onSubmit;
  els.modalBackdrop.classList.remove('hidden');

  if (typeof onInit === 'function') {
    onInit(els.modalContent);
  }

  const firstInput = els.modalContent.querySelector('input, textarea, select');
  if (firstInput) {
    firstInput.focus();
    if (typeof firstInput.select === 'function' && firstInput.type !== 'checkbox' && firstInput.type !== 'file') {
      firstInput.select();
    }
  }
}

els.modalClose.addEventListener('click', closeModal);
els.modalCancel.addEventListener('click', closeModal);
els.modalBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.modalBackdrop) closeModal();
});
els.modalForm.addEventListener('submit', async (e) => {
  e.preventDefault();
  if (!state.modalHandler) {
    closeModal();
    return;
  }
  setModalError('');
  try {
    const keepOpen = await state.modalHandler(els.modalContent);
    if (!keepOpen) closeModal();
  } catch (err) {
    setModalError(err && err.message ? err.message : String(err));
  }
});

// ---------------------------------------------------------------------------
// Workflow Loading, Saving & Validation Banner
// ---------------------------------------------------------------------------

async function refreshWorkflows(selectId) {
  state.workflows = await rpc('workflow.list');
  els.wfSelect.innerHTML = '';
  for (const w of state.workflows) {
    const opt = document.createElement('option');
    opt.value = w.id;
    opt.textContent = w.name;
    els.wfSelect.appendChild(opt);
  }

  const currentId = store.workflow && store.workflow.id;
  const target =
    selectId ||
    (currentId && state.workflows.some(w => w.id === currentId) ? currentId : null) ||
    (state.workflows[0] && state.workflows[0].id) ||
    null;

  if (target) {
    els.wfSelect.value = target;
    await loadWorkflow(target);
  } else {
    store.load(null);
    state.selectedNodeId = null;
    state.validation = null;
    renderVariables();
    renderCanvas();
    renderInspector();
    renderValidationBanner();
  }
}

async function loadWorkflow(id) {
  const wf = await rpc('workflow.get', { id });
  store.load(wf);
  state.selectedNodeId = null;
  renderVariables();
  renderCanvas();
  renderInspector();
  updateToolbarState();
  await runValidation();
}

function scheduleValidation() {
  if (state.validationTimer) clearTimeout(state.validationTimer);
  state.validationTimer = setTimeout(() => {
    state.validationTimer = null;
    runValidation();
  }, 250);
}

async function runValidation() {
  if (!store.workflow || !state.ws || state.ws.readyState !== WebSocket.OPEN) {
    state.validation = null;
    renderValidationBanner();
    return null;
  }

  const seq = ++state.validationSeq;
  try {
    const result = await rpc('workflow.validate', { workflow: store.workflow });
    if (seq !== state.validationSeq) return result;
    state.validation = result;
    renderValidationBanner();
    return result;
  } catch (err) {
    if (seq === state.validationSeq) {
      appendLog({ level: 'WARN', message: `Validation check failed: ${err.message}` });
    }
    return null;
  }
}

function collectDisplayIssues(validation) {
  if (!validation) return [];
  const runIssues = Array.isArray(validation.runIssues) ? validation.runIssues : [];
  const saveIssues = Array.isArray(validation.saveIssues) ? validation.saveIssues : [];
  const seen = new Set();
  const merged = [];

  for (const issue of [...runIssues, ...saveIssues]) {
    const key = `${issue.severity}|${issue.code}|${issue.nodeId || ''}|${issue.edgeId || ''}|${issue.message}`;
    if (seen.has(key)) continue;
    seen.add(key);
    merged.push(issue);
  }
  return merged;
}

function renderValidationBanner() {
  const val = state.validation;
  if (!val || !store.workflow) {
    els.validationBanner.classList.add('hidden');
    return;
  }

  const issues = collectDisplayIssues(val);
  const errors = issues.filter(i => i.severity === 'error');
  const warnings = issues.filter(i => i.severity === 'warning');

  els.validationBanner.classList.remove('hidden');
  els.valErrBadge.classList.toggle('hidden', errors.length === 0);
  els.valErrBadge.textContent = `${errors.length} ${errors.length === 1 ? 'Error' : 'Errors'}`;

  els.valWarnBadge.classList.toggle('hidden', warnings.length === 0);
  els.valWarnBadge.textContent = `${warnings.length} ${warnings.length === 1 ? 'Warning' : 'Warnings'}`;

  els.valOkBadge.classList.toggle('hidden', issues.length > 0);
  els.valHint.textContent = issues.length === 0
    ? 'Workflow passed save & run validation.'
    : (val.canSave && !val.canRun
      ? 'Save allowed (Ghost Nodes preserved), but run is blocked until errors are resolved.'
      : 'Click an issue to focus its node on the canvas.');

  els.btnToggleValidation.classList.toggle('hidden', issues.length === 0);
  els.btnToggleValidation.textContent = state.validationCollapsed ? `Show (${issues.length})` : 'Hide';

  els.validationList.innerHTML = '';
  els.validationList.classList.toggle('hidden', issues.length === 0 || state.validationCollapsed);

  for (const issue of issues) {
    const item = document.createElement('button');
    item.type = 'button';
    const hasNode = Boolean(issue.nodeId && store.getNode(issue.nodeId));
    item.className = `validation-item severity-${issue.severity}${hasNode ? ' clickable' : ''}`;
    item.innerHTML = `
      <span>${escapeHtml(issue.message)}</span>
      <span class="validation-code">${escapeHtml(issue.code || '')}${issue.nodeId ? ` · ${escapeHtml(issue.nodeId)}` : ''}</span>
    `;
    if (hasNode) {
      item.addEventListener('click', () => focusNode(issue.nodeId));
    }
    els.validationList.appendChild(item);
  }
}

function focusNode(nodeId) {
  const node = store.getNode(nodeId);
  if (!node) return;

  state.selectedNodeId = node.id;
  const viewW = els.canvasWrap.clientWidth || 800;
  const viewH = els.canvasWrap.clientHeight || 500;
  const cardW = 215;
  const cardH = 110;
  state.pan.x = Math.round(viewW / 2 - (node.position.x + cardW / 2) * state.zoom);
  state.pan.y = Math.round(viewH / 2 - (node.position.y + cardH / 2) * state.zoom);

  applyStageTransform();
  renderEdges();
  renderInspector();
  updateSelectedCardClasses();

  const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
  if (card) {
    card.classList.add('focus-pulse');
    setTimeout(() => card.classList.remove('focus-pulse'), 900);
  }
}

// ---------------------------------------------------------------------------
// Incremental Run State & Game Status Updates (zero Inspector focus loss)
// ---------------------------------------------------------------------------

function updateRunBadges() {
  if (!state.run) return;
  const st = String(state.run.status || 'idle').toUpperCase();
  els.runPill.textContent = st;
  els.runPill.className = 'pill ' + (
    st === 'RUNNING' || st === 'COMPLETED'
      ? 'pill-ok'
      : (st === 'FAULTED' || st === 'ABORTED' ? 'pill-err' : 'pill-warn')
  );
  els.stepCounter.textContent = `${state.run.stepsExecuted || 0} steps`;
  els.btnPause.textContent = st === 'PAUSED' ? '▶ Resume' : '⏸ Pause';
}

function updateGamePill() {
  const g = state.game;
  if (!g || !g.isLoggedIn) {
    els.gamePill.textContent = 'FFXIV: Offline';
    els.gamePill.className = 'pill';
    return;
  }
  const tgt = g.targetName ? ` · Target: ${g.targetName} (${g.targetDataId})` : '';
  els.gamePill.textContent = `Zone ${g.territoryType} · Leves ${g.leveAllowances}${tgt}`;
  els.gamePill.className = 'pill pill-ok';
}

function applyRunStateIncremental() {
  updateRunBadges();
  if (!store.workflow) return;

  const bps = new Set((state.run && state.run.breakpoints) || []);
  const pins = (state.run && state.run.nodePins) || {};
  const activeEdgeId = state.run && state.run.lastEdgeId;

  // Update each .node-card status class, breakpoint dot, and elapsed badge in place
  for (const node of store.workflow.nodes) {
    const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
    if (!card) continue;

    card.classList.remove('state-running', 'state-completed', 'state-faulted', 'state-paused', 'state-skipped');
    const pin = pins[node.id];
    if (pin && pin.status) {
      card.classList.add(`state-${pin.status}`);
    }

    const bpDot = card.querySelector('.bp-dot');
    if (bpDot) {
      bpDot.classList.toggle('hidden', !bps.has(node.id));
    }

    const elapsedEl = card.querySelector('.node-elapsed');
    if (elapsedEl) {
      elapsedEl.textContent = pin && Number.isFinite(pin.elapsedMs)
        ? ` · ${Math.round(pin.elapsedMs)}ms`
        : '';
    }
  }

  // Update active edge animation class in place
  const edgePaths = els.edgeLayer.querySelectorAll('.edge-path[data-edge-id]');
  for (const path of edgePaths) {
    path.classList.toggle('active-edge', Boolean(activeEdgeId) && path.dataset.edgeId === activeEdgeId);
  }

  // Update Inspector Pin Data <pre> and breakpoint toggle in place without rebuilding the form
  if (state.selectedNodeId) {
    const pinPre = document.getElementById('insp-pin-pre');
    if (pinPre) {
      const pin = pins[state.selectedNodeId];
      pinPre.textContent = pin ? JSON.stringify(pin, null, 2) : 'Not executed yet.';
    }
    const bpCheckbox = document.getElementById('f-bp');
    if (bpCheckbox && document.activeElement !== bpCheckbox) {
      bpCheckbox.checked = bps.has(state.selectedNodeId);
    }
  }
}

// ---------------------------------------------------------------------------
// Palette & Variable Editor
// ---------------------------------------------------------------------------

function renderPalette() {
  const q = els.paletteSearch.value.trim().toLowerCase();
  els.paletteList.innerHTML = '';
  const groups = new Map();

  for (const s of state.schemas) {
    if (s.typeId === 'core.start') continue;
    if (
      q &&
      !s.displayName.toLowerCase().includes(q) &&
      !s.typeId.toLowerCase().includes(q) &&
      !s.category.toLowerCase().includes(q)
    ) {
      continue;
    }
    if (!groups.has(s.category)) groups.set(s.category, []);
    groups.get(s.category).push(s);
  }

  for (const [cat, items] of groups) {
    const h = document.createElement('div');
    h.className = 'cat-label';
    h.textContent = cat;
    els.paletteList.appendChild(h);

    for (const s of items) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'palette-item';
      btn.style.borderLeftColor = s.accentColor || '#3b82f6';
      btn.innerHTML = `<div class="title">${escapeHtml(s.displayName)}</div><div class="desc">${escapeHtml(s.description)}</div>`;
      btn.addEventListener('click', () => addNodeToCanvas(s));
      els.paletteList.appendChild(btn);
    }
  }
}

function addNodeToCanvas(schema) {
  if (!store.workflow) return;
  const x = Math.round((240 - state.pan.x) / state.zoom);
  const y = Math.round((160 - state.pan.y) / state.zoom);
  const node = store.addNode(schema, { x, y });
  if (!node) return;

  state.selectedNodeId = node.id;
  renderCanvas();
  renderInspector();
}

function renderVariables() {
  els.varList.innerHTML = '';
  if (!store.workflow) return;

  const entries = Object.entries(store.workflow.variables || {});
  if (entries.length === 0) {
    els.varList.innerHTML = '<div class="empty-state">No variables defined yet.</div>';
    return;
  }

  for (const [key, def] of entries) {
    const row = document.createElement('div');
    row.className = 'var-row';
    const currentType = def.type || 'string';

    row.innerHTML = `
      <div class="var-head">
        <span class="var-name" title="${escapeHtml(key)}">${escapeHtml(key)}</span>
        <div class="var-actions">
          <button type="button" class="btn btn-xs var-edit-btn" title="Rename or edit variable">Edit</button>
          <button type="button" class="btn btn-xs btn-danger-outline var-del-btn" title="Delete variable">✕</button>
        </div>
      </div>
      <div class="var-controls">
        <select class="input var-type-select" aria-label="Variable type">
          <option value="string" ${currentType === 'string' ? 'selected' : ''}>string</option>
          <option value="int" ${currentType === 'int' ? 'selected' : ''}>int</option>
          <option value="float" ${currentType === 'float' ? 'selected' : ''}>float</option>
          <option value="bool" ${currentType === 'bool' ? 'selected' : ''}>bool</option>
        </select>
        ${currentType === 'bool'
          ? `<label class="var-exposed"><input type="checkbox" class="var-default-bool" ${def.default ? 'checked' : ''} /><span>${def.default ? 'true' : 'false'}</span></label>`
          : `<input class="input var-default-input" value="${escapeHtml(String(def.default ?? ''))}" aria-label="Default value" />`
        }
      </div>
      <label class="var-exposed">
        <input type="checkbox" class="var-exposed-cb" ${def.exposed ? 'checked' : ''} />
        <span>Expose in Runner HUD</span>
      </label>
    `;

    row.querySelector('.var-type-select').addEventListener('change', (e) => {
      store.updateVariable(key, { type: e.target.value });
      renderVariables();
    });

    const boolInput = row.querySelector('.var-default-bool');
    if (boolInput) {
      boolInput.addEventListener('change', (e) => {
        store.updateVariable(key, { default: e.target.checked });
        const span = boolInput.nextElementSibling;
        if (span) span.textContent = e.target.checked ? 'true' : 'false';
      });
    } else {
      const defInput = row.querySelector('.var-default-input');
      defInput.addEventListener('change', (e) => {
        store.updateVariable(key, { default: e.target.value });
        renderVariables();
      });
    }

    row.querySelector('.var-exposed-cb').addEventListener('change', (e) => {
      store.updateVariable(key, { exposed: e.target.checked });
    });

    row.querySelector('.var-edit-btn').addEventListener('click', () => openVariableModal(key));
    row.querySelector('.var-del-btn').addEventListener('click', () => {
      if (store.deleteVariable(key)) {
        renderVariables();
      }
    });

    els.varList.appendChild(row);
  }
}

function openVariableModal(existingName = null) {
  if (!store.workflow) return;
  const existing = existingName ? store.workflow.variables[existingName] : null;
  const isEdit = Boolean(existing);

  openModal({
    title: isEdit ? `Edit Variable "${existingName}"` : 'Add Workflow Variable',
    confirmLabel: isEdit ? 'Save Variable' : 'Add Variable',
    bodyHtml: `
      <div class="field">
        <label for="m-var-name">Variable Name</label>
        <input id="m-var-name" class="input" value="${escapeHtml(existingName || '')}" placeholder="e.g. maxLoops" />
      </div>
      <div class="field">
        <label for="m-var-type">Type</label>
        <select id="m-var-type" class="input">
          <option value="string" ${(!existing || existing.type === 'string') ? 'selected' : ''}>string</option>
          <option value="int" ${(existing && existing.type === 'int') ? 'selected' : ''}>int</option>
          <option value="float" ${(existing && existing.type === 'float') ? 'selected' : ''}>float</option>
          <option value="bool" ${(existing && existing.type === 'bool') ? 'selected' : ''}>bool</option>
        </select>
      </div>
      <div class="field">
        <label for="m-var-default">Default Value</label>
        <input id="m-var-default" class="input" value="${escapeHtml(existing ? String(existing.default ?? '') : '')}" placeholder="Default value" />
      </div>
      <div class="field">
        <label for="m-var-label">HUD Label</label>
        <input id="m-var-label" class="input" value="${escapeHtml(existing ? (existing.label || existingName) : '')}" placeholder="Optional display label" />
      </div>
      <label class="var-exposed">
        <input id="m-var-exposed" type="checkbox" ${(!existing || existing.exposed) ? 'checked' : ''} />
        <span>Expose in Runner HUD</span>
      </label>
    `,
    onSubmit: (root) => {
      const name = root.querySelector('#m-var-name').value.trim();
      const type = root.querySelector('#m-var-type').value;
      const defaultVal = root.querySelector('#m-var-default').value;
      const label = root.querySelector('#m-var-label').value.trim();
      const exposed = root.querySelector('#m-var-exposed').checked;

      if (!name) {
        throw new Error('Variable name is required.');
      }

      if (isEdit) {
        if (name !== existingName) {
          if (!store.renameVariable(existingName, name)) {
            throw new Error(`A variable named "${name}" already exists.`);
          }
        }
        store.updateVariable(name, { type, default: defaultVal, exposed, label: label || name });
      } else {
        if (!store.addVariable(name, { type, default: defaultVal, exposed, label: label || name })) {
          throw new Error(`A variable named "${name}" already exists.`);
        }
      }
      renderVariables();
    }
  });
}

// ---------------------------------------------------------------------------
// Graph Canvas Rendering
// ---------------------------------------------------------------------------

function applyStageTransform() {
  els.canvasStage.style.transform = `translate(${state.pan.x}px, ${state.pan.y}px) scale(${state.zoom})`;
  els.zoomLabel.textContent = `${Math.round(state.zoom * 100)}%`;
}

function updateSelectedCardClasses() {
  const cards = els.nodeLayer.querySelectorAll('.node-card');
  for (const c of cards) {
    c.classList.toggle('selected', c.dataset.nodeId === state.selectedNodeId);
  }
}

function renderCanvas() {
  applyStageTransform();
  els.nodeLayer.innerHTML = '';
  const wf = store.workflow;
  if (!wf) {
    els.edgeLayer.innerHTML = '';
    return;
  }

  const bps = new Set((state.run && state.run.breakpoints) || []);
  const pins = (state.run && state.run.nodePins) || {};

  for (const node of wf.nodes) {
    const schema = state.schemaById.get(node.type);
    const isGhost = !schema;
    const pin = pins[node.id];
    const card = document.createElement('div');
    card.className = 'node-card';
    card.dataset.nodeId = node.id;
    if (isGhost) card.classList.add('ghost-card');
    if (state.selectedNodeId === node.id) card.classList.add('selected');
    if (pin && pin.status) card.classList.add(`state-${pin.status}`);
    card.style.left = `${node.position.x}px`;
    card.style.top = `${node.position.y}px`;

    const accent = schema ? schema.accentColor : '#f59e0b';
    const ports = schema
      ? { execInputs: schema.execInputs || [], execOutputs: schema.execOutputs || [] }
      : inferGhostPorts(node, wf.edges);

    const title = node.label || (schema ? schema.displayName : `Missing: ${node.type}`);
    const elapsedText = pin && Number.isFinite(pin.elapsedMs) ? ` · ${Math.round(pin.elapsedMs)}ms` : '';

    card.innerHTML = `
      <div class="node-head" style="border-top: 3px solid ${escapeHtml(accent)};">
        <div style="min-width:0;flex:1;">
          <div class="node-title">
            <span class="bp-dot${bps.has(node.id) ? '' : ' hidden'}"></span>
            <span class="node-title-text">${escapeHtml(title)}</span>
            ${isGhost ? '<span class="ghost-pill">Ghost</span>' : ''}
          </div>
          <div class="node-type"><span>${escapeHtml(node.type)}</span><span class="node-elapsed">${escapeHtml(elapsedText)}</span></div>
        </div>
      </div>
      <div class="node-body">
        <div class="port-col in">
          ${ports.execInputs.map(p => `<div class="port-row"><span class="port-dot" data-dir="in" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span><span>${escapeHtml(p.label)}</span></div>`).join('')}
        </div>
        <div class="port-col out">
          ${ports.execOutputs.map(p => `<div class="port-row"><span>${escapeHtml(p.label)}</span><span class="port-dot ${p.id === 'exec.error' ? 'err' : ''}" data-dir="out" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span></div>`).join('')}
        </div>
      </div>
    `;

    card.addEventListener('mousedown', (e) => {
      if (e.target.classList.contains('port-dot')) return;
      e.stopPropagation();
      const changedSelection = state.selectedNodeId !== node.id;
      state.selectedNodeId = node.id;
      updateSelectedCardClasses();
      if (changedSelection) renderInspector();
      state.draggingNode = {
        nodeId: node.id,
        startMouseX: e.clientX,
        startMouseY: e.clientY,
        origX: node.position.x,
        origY: node.position.y
      };
    });

    card.querySelectorAll('.port-dot').forEach(dot => {
      dot.addEventListener('mousedown', (e) => {
        e.stopPropagation();
        if (dot.dataset.dir === 'out') {
          state.connectingFrom = { nodeId: dot.dataset.node, port: dot.dataset.port };
        }
      });
      dot.addEventListener('mouseup', (e) => {
        e.stopPropagation();
        if (state.connectingFrom && dot.dataset.dir === 'in') {
          store.connect(
            state.connectingFrom.nodeId,
            state.connectingFrom.port,
            dot.dataset.node,
            dot.dataset.port
          );
          state.connectingFrom = null;
          renderEdges();
        }
      });
    });

    els.nodeLayer.appendChild(card);
  }

  renderEdges();
}

function getPortPosition(nodeId, portId, dir) {
  const selector = `.port-dot[data-node="${cssEscape(nodeId)}"][data-port="${cssEscape(portId)}"][data-dir="${cssEscape(dir)}"]`;
  const dot = els.nodeLayer.querySelector(selector);
  if (!dot) return null;
  const stageRect = els.canvasStage.getBoundingClientRect();
  const dotRect = dot.getBoundingClientRect();
  return {
    x: (dotRect.left + dotRect.width / 2 - stageRect.left) / state.zoom,
    y: (dotRect.top + dotRect.height / 2 - stageRect.top) / state.zoom
  };
}

function renderEdges() {
  els.edgeLayer.innerHTML = '';
  const wf = store.workflow;
  if (!wf) return;
  const activeEdgeId = state.run && state.run.lastEdgeId;

  for (const ed of wf.edges) {
    const a = getPortPosition(ed.fromNode, ed.fromPort, 'out');
    const b = getPortPosition(ed.toNode, ed.toPort, 'in');
    if (!a || !b) continue;

    const dx = Math.max(50, Math.abs(b.x - a.x) * 0.5);
    const d = `M ${a.x} ${a.y} C ${a.x + dx} ${a.y}, ${b.x - dx} ${b.y}, ${b.x} ${b.y}`;
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', d);
    path.dataset.edgeId = ed.id;
    path.setAttribute(
      'class',
      `edge-path${ed.fromPort === 'exec.error' ? ' error-edge' : ''}${ed.id === activeEdgeId ? ' active-edge' : ''}`
    );
    path.addEventListener('click', (e) => {
      e.stopPropagation();
      if (store.deleteEdge(ed.id)) {
        renderEdges();
      }
    });
    els.edgeLayer.appendChild(path);
  }

  if (state.connectingFrom) {
    const a = getPortPosition(state.connectingFrom.nodeId, state.connectingFrom.port, 'out');
    if (a) {
      const b = state.mouseCanvas;
      const dx = Math.max(40, Math.abs(b.x - a.x) * 0.5);
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', `M ${a.x} ${a.y} C ${a.x + dx} ${a.y}, ${b.x - dx} ${b.y}, ${b.x} ${b.y}`);
      path.setAttribute('class', 'edge-path active-edge');
      els.edgeLayer.appendChild(path);
    }
  }
}

// ---------------------------------------------------------------------------
// Inspector Panel (including Ghost Node raw JSON config editor)
// ---------------------------------------------------------------------------

function renderInspector() {
  const wf = store.workflow;
  if (!wf || !state.selectedNodeId) {
    els.inspHeading.textContent = 'Inspector';
    els.btnDeleteNode.classList.add('hidden');
    els.btnDuplicateNode.classList.add('hidden');
    els.inspBody.innerHTML = '<div class="empty-state">Select a node on the canvas to edit its parameters, resilience, breakpoints, and view live pin data.</div>';
    return;
  }

  const node = store.getNode(state.selectedNodeId);
  if (!node) {
    state.selectedNodeId = null;
    renderInspector();
    return;
  }

  const schema = state.schemaById.get(node.type);
  const isGhost = !schema;
  const bps = new Set((state.run && state.run.breakpoints) || []);
  const isStart = node.type === 'core.start';

  els.inspHeading.textContent = schema ? schema.displayName : `Ghost: ${node.type}`;
  els.btnDeleteNode.classList.toggle('hidden', isStart);
  els.btnDuplicateNode.classList.toggle('hidden', isStart);
  els.inspBody.innerHTML = '';

  // Label & Breakpoint
  const meta = document.createElement('div');
  meta.className = 'field';
  meta.innerHTML = `
    <label><span>Node Label</span><span class="hint">${escapeHtml(node.id)}</span></label>
    <input id="f-label" class="input" value="${escapeHtml(node.label || '')}" />
    <label style="margin-top:6px;justify-content:flex-start;gap:6px;cursor:pointer;">
      <input id="f-bp" type="checkbox" ${bps.has(node.id) ? 'checked' : ''} />
      <span>Pause on Breakpoint</span>
    </label>
  `;
  meta.querySelector('#f-label').addEventListener('input', (e) => {
    const val = e.target.value;
    store.updateNode(node.id, { label: val });
    const titleEl = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"] .node-title-text`);
    if (titleEl) {
      titleEl.textContent = val || (schema ? schema.displayName : `Missing: ${node.type}`);
    }
  });
  meta.querySelector('#f-bp').addEventListener('change', async (e) => {
    const currentBps = new Set((state.run && state.run.breakpoints) || []);
    if (e.target.checked) currentBps.add(node.id);
    else currentBps.delete(node.id);
    try {
      await rpc('debug.setBreakpoints', { nodeIds: Array.from(currentBps) });
    } catch (err) {
      appendLog({ level: 'ERROR', nodeId: node.id, message: `Breakpoint update failed: ${err.message}` });
    }
  });
  els.inspBody.appendChild(meta);

  if (isGhost) {
    const ghostBox = document.createElement('div');
    ghostBox.className = 'field';
    ghostBox.innerHTML = `
      <div class="ghost-notice">
        Unknown node type <strong>${escapeHtml(node.type)}</strong>. Its raw config, resilience settings, and inferred ports are preserved when saving.
      </div>
      <label style="margin-top:6px;"><span>Raw JSON Config</span><span class="hint">Preserved verbatim</span></label>
      <textarea id="f-ghost-json" class="input" rows="8">${escapeHtml(JSON.stringify(node.config || {}, null, 2))}</textarea>
      <div id="f-ghost-err" class="field-error hidden"></div>
    `;
    const textarea = ghostBox.querySelector('#f-ghost-json');
    const errEl = ghostBox.querySelector('#f-ghost-err');
    textarea.addEventListener('change', () => {
      try {
        const parsed = JSON.parse(textarea.value);
        if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
          throw new Error('Config must be a JSON object.');
        }
        errEl.classList.add('hidden');
        errEl.textContent = '';
        store.updateNode(node.id, { config: parsed, replaceConfig: true });
      } catch (err) {
        errEl.textContent = `Invalid JSON: ${err.message}`;
        errEl.classList.remove('hidden');
      }
    });
    els.inspBody.appendChild(ghostBox);
  } else {
    for (const p of (schema.parameters || [])) {
      const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
      const field = document.createElement('div');
      field.className = 'field';

      if (p.fieldType === 'bool') {
        field.innerHTML = `<label style="justify-content:flex-start;gap:6px;cursor:pointer;"><input type="checkbox" ${val ? 'checked' : ''} /><span>${escapeHtml(p.label)}</span></label>`;
        field.querySelector('input').addEventListener('change', (e) => {
          store.updateNode(node.id, { config: { [p.key]: e.target.checked } });
        });
      } else if (p.fieldType === 'select' && p.options) {
        field.innerHTML = `<label>${escapeHtml(p.label)}</label><select class="input">${p.options.map(o => `<option value="${escapeHtml(o.value)}" ${String(val) === o.value ? 'selected' : ''}>${escapeHtml(o.label)}</option>`).join('')}</select>`;
        field.querySelector('select').addEventListener('change', (e) => {
          store.updateNode(node.id, { config: { [p.key]: e.target.value } });
        });
      } else if (p.fieldType === 'npcPicker') {
        field.innerHTML = `
          <label>${escapeHtml(p.label)}</label>
          <div class="field-row">
            <input class="input" value="${escapeHtml(String(val ?? ''))}" />
            <button class="btn btn-xs" type="button">🎯 Pick</button>
          </div>`;
        const inp = field.querySelector('input');
        inp.addEventListener('input', (e) => {
          store.updateNode(node.id, { config: { [p.key]: parseConfigValue(e.target.value, 'int') } });
        });
        field.querySelector('button').addEventListener('click', async () => {
          try {
            const npc = await rpc('capture.targetNpc');
            if (npc && npc.dataId) {
              store.updateNode(node.id, { config: { [p.key]: npc.dataId } });
              inp.value = String(npc.dataId);
              appendLog({ level: 'INFO', nodeId: node.id, message: `Picked Target NPC: ${npc.name} (DataId=${npc.dataId})` });
            } else {
              appendLog({ level: 'WARN', nodeId: node.id, message: 'No NPC currently targeted in FFXIV.' });
            }
          } catch (err) {
            appendLog({ level: 'ERROR', nodeId: node.id, message: err.message });
          }
        });
      } else if (p.fieldType === 'addonPicker') {
        field.innerHTML = `
          <label>${escapeHtml(p.label)}</label>
          <div class="field-row">
            <input class="input" value="${escapeHtml(String(val ?? ''))}" />
            <button class="btn btn-xs" type="button">📋 Open</button>
          </div>`;
        const inp = field.querySelector('input');
        inp.addEventListener('input', (e) => {
          store.updateNode(node.id, { config: { [p.key]: e.target.value } });
        });
        field.querySelector('button').addEventListener('click', async () => {
          try {
            const addons = await rpc('capture.openAddons');
            if (addons && addons.length) {
              const joined = addons.join(',');
              store.updateNode(node.id, { config: { [p.key]: joined } });
              inp.value = joined;
            } else {
              appendLog({ level: 'WARN', nodeId: node.id, message: 'No tracked addons currently open in FFXIV.' });
            }
          } catch (err) {
            appendLog({ level: 'ERROR', nodeId: node.id, message: err.message });
          }
        });
      } else {
        field.innerHTML = `<label>${escapeHtml(p.label)}</label><input class="input" value="${escapeHtml(String(val ?? ''))}" />`;
        field.querySelector('input').addEventListener('input', (e) => {
          store.updateNode(node.id, { config: { [p.key]: parseConfigValue(e.target.value, p.fieldType) } });
        });
      }
      els.inspBody.appendChild(field);
    }
  }

  // Resilience settings
  const res = node.resilience || { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
  const resBox = document.createElement('div');
  resBox.className = 'field';
  resBox.innerHTML = `
    <div class="cat-label">Resilience &amp; Retries</div>
    <div class="field-row">
      <div style="flex:1"><label>Timeout (ms)</label><input id="r-to" class="input" value="${escapeHtml(String(res.timeoutMs))}" /></div>
      <div style="flex:1"><label>Retries</label><input id="r-re" class="input" value="${escapeHtml(String(res.maxRetries))}" /></div>
      <div style="flex:1"><label>Delay (ms)</label><input id="r-dl" class="input" value="${escapeHtml(String(res.retryDelayMs))}" /></div>
    </div>
  `;
  resBox.querySelector('#r-to').addEventListener('input', (e) => {
    store.updateNode(node.id, { resilience: { timeoutMs: parseInt(e.target.value, 10) || 0 } });
  });
  resBox.querySelector('#r-re').addEventListener('input', (e) => {
    store.updateNode(node.id, { resilience: { maxRetries: parseInt(e.target.value, 10) || 0 } });
  });
  resBox.querySelector('#r-dl').addEventListener('input', (e) => {
    store.updateNode(node.id, { resilience: { retryDelayMs: parseInt(e.target.value, 10) || 0 } });
  });
  els.inspBody.appendChild(resBox);

  // Live Pin Data (updated incrementally by #insp-pin-pre)
  const pin = state.run && state.run.nodePins && state.run.nodePins[node.id];
  const pinBox = document.createElement('div');
  pinBox.className = 'field';
  pinBox.innerHTML = `<div class="cat-label">Last-Run Pin Data</div><pre id="insp-pin-pre" class="pin-pre">${escapeHtml(pin ? JSON.stringify(pin, null, 2) : 'Not executed yet.')}</pre>`;
  els.inspBody.appendChild(pinBox);
}

// ---------------------------------------------------------------------------
// Actions (Save, Undo/Redo, Copy/Paste/Duplicate, Delete, Fit View)
// ---------------------------------------------------------------------------

function syncAfterStoreJump() {
  if (state.selectedNodeId && !store.getNode(state.selectedNodeId)) {
    state.selectedNodeId = null;
  }
  renderVariables();
  renderCanvas();
  renderInspector();
}

function handleUndo() {
  if (store.undo()) {
    syncAfterStoreJump();
  }
}

function handleRedo() {
  if (store.redo()) {
    syncAfterStoreJump();
  }
}

function handleDeleteSelectedNode() {
  if (!store.workflow || !state.selectedNodeId) return;
  if (store.deleteNode(state.selectedNodeId)) {
    state.selectedNodeId = null;
    renderCanvas();
    renderInspector();
  }
}

function handleCopySelectedNode() {
  if (!store.workflow || !state.selectedNodeId) return;
  const payload = store.copyNodes([state.selectedNodeId]);
  if (payload.nodes.length === 0) return;
  state.clipboard = payload;
  state.pasteCount = 0;
  appendLog({ level: 'INFO', message: `Copied ${payload.nodes.length} node(s).` });
}

function handlePasteNodes() {
  if (!store.workflow || !state.clipboard || state.clipboard.nodes.length === 0) return;
  state.pasteCount += 1;
  const step = 40 * state.pasteCount;
  const result = store.pasteNodes(state.clipboard, { x: step, y: step });
  if (result.nodes.length > 0) {
    state.selectedNodeId = result.nodes[result.nodes.length - 1].id;
    renderCanvas();
    renderInspector();
  }
}

function handleDuplicateSelectedNode() {
  if (!store.workflow || !state.selectedNodeId) return;
  const result = store.duplicateNodes([state.selectedNodeId], { x: 40, y: 40 });
  if (result.nodes.length > 0) {
    state.selectedNodeId = result.nodes[result.nodes.length - 1].id;
    renderCanvas();
    renderInspector();
  }
}

async function saveCurrentWorkflow() {
  if (!store.workflow) return false;
  try {
    await rpc('workflow.save', { workflow: store.workflow });
    store.markSaved();
    appendLog({ level: 'INFO', message: `Saved workflow '${store.workflow.name}'.` });
    await runValidation();
    return true;
  } catch (err) {
    appendLog({ level: 'ERROR', message: `Save failed: ${err.message}` });
    return false;
  }
}

function handleFitView() {
  const nodes = (store.workflow && store.workflow.nodes) || [];
  const fit = computeFitView(nodes, els.canvasWrap.clientWidth, els.canvasWrap.clientHeight, 60);
  state.pan = { x: fit.x, y: fit.y };
  state.zoom = fit.zoom;
  applyStageTransform();
  renderEdges();
}

// ---------------------------------------------------------------------------
// Canvas Pointer & Keyboard Shortcuts
// ---------------------------------------------------------------------------

els.canvasWrap.addEventListener('mousedown', (e) => {
  if (e.target === els.canvasWrap || e.target === els.canvasStage || e.target === els.edgeLayer || e.target === els.nodeLayer) {
    state.panning = { startX: e.clientX, startY: e.clientY, origX: state.pan.x, origY: state.pan.y };
    if (state.selectedNodeId !== null) {
      state.selectedNodeId = null;
      renderInspector();
      updateSelectedCardClasses();
    }
  }
});

window.addEventListener('mousemove', (e) => {
  const stageRect = els.canvasStage.getBoundingClientRect();
  state.mouseCanvas = {
    x: (e.clientX - stageRect.left) / state.zoom,
    y: (e.clientY - stageRect.top) / state.zoom
  };

  if (state.draggingNode) {
    const d = state.draggingNode;
    const nx = Math.round(d.origX + (e.clientX - d.startMouseX) / state.zoom);
    const ny = Math.round(d.origY + (e.clientY - d.startMouseY) / state.zoom);
    store.moveNode(d.nodeId, nx, ny, false);
    const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(d.nodeId)}"]`);
    if (card) {
      card.style.left = `${nx}px`;
      card.style.top = `${ny}px`;
    }
    renderEdges();
  } else if (state.panning) {
    state.pan.x = state.panning.origX + (e.clientX - state.panning.startX);
    state.pan.y = state.panning.origY + (e.clientY - state.panning.startY);
    applyStageTransform();
  } else if (state.connectingFrom) {
    renderEdges();
  }
});

window.addEventListener('mouseup', () => {
  if (state.draggingNode) {
    store.commitSnapshot();
    state.draggingNode = null;
  }
  state.panning = null;
  if (state.connectingFrom) {
    state.connectingFrom = null;
    renderEdges();
  }
});

els.canvasWrap.addEventListener('wheel', (e) => {
  e.preventDefault();
  const factor = e.deltaY < 0 ? 1.1 : 0.9;
  state.zoom = Math.min(2.0, Math.max(0.35, state.zoom * factor));
  applyStageTransform();
  renderEdges();
}, { passive: false });

window.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && isModalOpen()) {
    e.preventDefault();
    closeModal();
    return;
  }

  if (isModalOpen() || isEditableElement(e.target) || isEditableElement(document.activeElement)) {
    return;
  }

  const mod = e.ctrlKey || e.metaKey;
  const key = e.key.toLowerCase();

  if (mod && key === 'z' && !e.shiftKey) {
    e.preventDefault();
    handleUndo();
  } else if ((mod && key === 'y') || (mod && e.shiftKey && key === 'z')) {
    e.preventDefault();
    handleRedo();
  } else if (mod && key === 'c') {
    e.preventDefault();
    handleCopySelectedNode();
  } else if (mod && key === 'v') {
    e.preventDefault();
    handlePasteNodes();
  } else if (mod && key === 'd') {
    e.preventDefault();
    handleDuplicateSelectedNode();
  } else if (mod && key === 's') {
    e.preventDefault();
    saveCurrentWorkflow();
  } else if (e.key === 'Delete' || e.key === 'Backspace') {
    if (state.selectedNodeId) {
      e.preventDefault();
      handleDeleteSelectedNode();
    }
  }
});

// ---------------------------------------------------------------------------
// Toolbar Bindings & Modals
// ---------------------------------------------------------------------------

els.wfSelect.addEventListener('change', () => loadWorkflow(els.wfSelect.value));
els.paletteSearch.addEventListener('input', renderPalette);
els.btnFit.addEventListener('click', handleFitView);
els.btnUndo.addEventListener('click', handleUndo);
els.btnRedo.addEventListener('click', handleRedo);
els.btnSave.addEventListener('click', saveCurrentWorkflow);
els.btnDeleteNode.addEventListener('click', handleDeleteSelectedNode);
els.btnDuplicateNode.addEventListener('click', handleDuplicateSelectedNode);
els.btnAddVar.addEventListener('click', () => openVariableModal(null));

els.btnToggleValidation.addEventListener('click', () => {
  state.validationCollapsed = !state.validationCollapsed;
  renderValidationBanner();
});

els.btnNew.addEventListener('click', () => {
  openModal({
    title: 'New Workflow',
    confirmLabel: 'Create Workflow',
    bodyHtml: `
      <div class="field">
        <label for="m-new-name">Workflow Name</label>
        <input id="m-new-name" class="input" value="My Micro-Loop" />
      </div>
      <div class="field">
        <label for="m-new-id">Workflow ID <span class="hint">(letters, numbers, _ or -)</span></label>
        <input id="m-new-id" class="input" value="my-micro-loop" />
      </div>
    `,
    onInit: (root) => {
      const nameInput = root.querySelector('#m-new-name');
      const idInput = root.querySelector('#m-new-id');
      let idTouched = false;
      idInput.addEventListener('input', () => { idTouched = true; });
      nameInput.addEventListener('input', () => {
        if (!idTouched) idInput.value = slugifyWorkflowId(nameInput.value);
      });
    },
    onSubmit: async (root) => {
      const name = root.querySelector('#m-new-name').value.trim();
      const id = root.querySelector('#m-new-id').value.trim() || slugifyWorkflowId(name);
      if (!name) throw new Error('Workflow name is required.');
      if (!SAFE_ID_RE.test(id)) throw new Error('Workflow ID must be 1–64 characters using only a-z, A-Z, 0-9, _ or -.');

      const wf = {
        schemaVersion: 1,
        id,
        name,
        description: '',
        requiredPacks: ['core.builtin'],
        variables: {},
        nodes: [{
          id: 'n_start',
          type: 'core.start',
          label: 'Start',
          position: { x: 80, y: 140 },
          config: {},
          resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
        }],
        edges: []
      };
      await rpc('workflow.save', { workflow: wf });
      await refreshWorkflows(id);
      appendLog({ level: 'INFO', message: `Created workflow '${name}' (${id}).` });
    }
  });
});

els.btnRenameWf.addEventListener('click', () => {
  const wf = store.workflow;
  if (!wf) return;

  openModal({
    title: 'Rename Workflow',
    confirmLabel: 'Rename',
    bodyHtml: `
      <div class="field">
        <label for="m-ren-name">Display Name</label>
        <input id="m-ren-name" class="input" value="${escapeHtml(wf.name || '')}" />
      </div>
      <div class="field">
        <label for="m-ren-id">Workflow ID</label>
        <input id="m-ren-id" class="input" value="${escapeHtml(wf.id || '')}" />
      </div>
    `,
    onSubmit: async (root) => {
      const newName = root.querySelector('#m-ren-name').value.trim();
      const newId = root.querySelector('#m-ren-id').value.trim();
      if (!newName) throw new Error('Display name is required.');
      if (!SAFE_ID_RE.test(newId)) throw new Error('Workflow ID must be 1–64 characters using only a-z, A-Z, 0-9, _ or -.');

      if (store.isDirty) {
        await rpc('workflow.save', { workflow: wf });
      }
      const res = await rpc('workflow.rename', { oldId: wf.id, newId, newName });
      await refreshWorkflows(res.id || newId);
      appendLog({ level: 'INFO', message: `Renamed workflow to '${newName}' (${res.id || newId}).` });
    }
  });
});

els.btnDeleteWf.addEventListener('click', () => {
  const wf = store.workflow;
  if (!wf) return;

  openModal({
    title: 'Delete Workflow',
    confirmLabel: 'Delete Permanently',
    confirmClass: 'btn btn-danger',
    bodyHtml: `
      <p style="margin:0;line-height:1.5;">
        Delete workflow <strong>${escapeHtml(wf.name)}</strong> (<code>${escapeHtml(wf.id)}</code>)?
        This removes the JSON file from disk and cannot be undone.
      </p>
    `,
    onSubmit: async () => {
      await rpc('workflow.delete', { id: wf.id });
      appendLog({ level: 'WARN', message: `Deleted workflow '${wf.name}' (${wf.id}).` });
      store.load(null);
      await refreshWorkflows();
    }
  });
});

els.btnExport.addEventListener('click', () => {
  if (!store.workflow) return;
  const json = JSON.stringify(store.workflow, null, 2);
  const blob = new Blob([json], { type: 'application/json' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `${store.workflow.id || 'workflow'}.json`;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
  appendLog({ level: 'INFO', message: `Downloaded '${a.download}'.` });
});

els.btnCopyJson.addEventListener('click', async () => {
  if (!store.workflow) return;
  const json = JSON.stringify(store.workflow, null, 2);
  try {
    await navigator.clipboard.writeText(json);
    appendLog({ level: 'INFO', message: 'Copied workflow JSON to clipboard.' });
  } catch (err) {
    appendLog({ level: 'WARN', message: `Clipboard copy failed: ${err.message}` });
  }
});

els.btnImport.addEventListener('click', () => {
  openModal({
    title: 'Import Workflow JSON',
    confirmLabel: 'Import',
    bodyHtml: `
      <div class="field">
        <label for="m-imp-file">Choose a .json File</label>
        <input id="m-imp-file" class="input" type="file" accept=".json,application/json" />
      </div>
      <div class="field">
        <label for="m-imp-text">Or Paste Workflow JSON</label>
        <textarea id="m-imp-text" class="input" rows="8" placeholder="{ &quot;schemaVersion&quot;: 1, &quot;id&quot;: &quot;...&quot;, ... }"></textarea>
      </div>
    `,
    onInit: (root) => {
      const fileInput = root.querySelector('#m-imp-file');
      const textArea = root.querySelector('#m-imp-text');
      fileInput.addEventListener('change', async () => {
        const file = fileInput.files && fileInput.files[0];
        if (!file) return;
        textArea.value = await file.text();
      });
    },
    onSubmit: async (root) => {
      const raw = root.querySelector('#m-imp-text').value.trim();
      if (!raw) throw new Error('Select a .json file or paste workflow JSON.');

      let wf;
      try {
        wf = JSON.parse(raw);
      } catch (err) {
        throw new Error(`Invalid JSON: ${err.message}`);
      }

      if (!wf || typeof wf !== 'object' || !wf.id || !wf.name || !Array.isArray(wf.nodes)) {
        throw new Error('Workflow JSON must include id, name, and a nodes array.');
      }

      await rpc('workflow.save', { workflow: wf });
      await refreshWorkflows(wf.id);
      appendLog({ level: 'INFO', message: `Imported workflow '${wf.name}'.` });
    }
  });
});

els.btnRun.addEventListener('click', async () => {
  if (!store.workflow) return;
  const val = await runValidation();
  if (val && !val.canRun) {
    state.validationCollapsed = false;
    renderValidationBanner();
    appendLog({ level: 'ERROR', message: 'Cannot start workflow: fix validation errors first.' });
    return;
  }
  const saved = await saveCurrentWorkflow();
  if (!saved) return;
  try {
    await rpc('run.start', { workflow: store.workflow });
  } catch (err) {
    appendLog({ level: 'ERROR', message: `Run failed: ${err.message}` });
  }
});

els.btnPause.addEventListener('click', async () => {
  try {
    if (state.run && String(state.run.status || '').toLowerCase() === 'paused') {
      await rpc('run.resume');
    } else {
      await rpc('run.pause');
    }
  } catch (err) {
    appendLog({ level: 'ERROR', message: err.message });
  }
});

els.btnStep.addEventListener('click', async () => {
  try {
    await rpc('run.step');
  } catch (err) {
    appendLog({ level: 'ERROR', message: err.message });
  }
});

els.btnStop.addEventListener('click', async () => {
  try {
    await rpc('run.stop');
  } catch (err) {
    appendLog({ level: 'ERROR', message: err.message });
  }
});

updateToolbarState();
connect();
