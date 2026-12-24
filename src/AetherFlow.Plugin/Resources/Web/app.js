(() => {
  const token = new URLSearchParams(window.location.search).get('token') || '';
  const wsUrl = `ws://${window.location.host}/ws?token=${encodeURIComponent(token)}`;

  const state = {
    ws: null,
    rpcSeq: 1,
    pending: new Map(),
    schemas: [],
    schemaById: new Map(),
    workflows: [],
    workflow: null,
    selectedNodeId: null,
    run: null,
    game: null,
    pan: { x: 40, y: 40 },
    zoom: 1,
    draggingNode: null,
    panning: null,
    connectingFrom: null,
    mouseCanvas: { x: 0, y: 0 }
  };

  const els = {
    wfSelect: document.getElementById('wf-select'),
    paletteSearch: document.getElementById('palette-search'),
    paletteList: document.getElementById('palette-list'),
    varList: document.getElementById('var-list'),
    canvasWrap: document.getElementById('canvas-wrap'),
    canvasStage: document.getElementById('canvas-stage'),
    edgeLayer: document.getElementById('edge-layer'),
    nodeLayer: document.getElementById('node-layer'),
    inspHeading: document.getElementById('insp-heading'),
    inspBody: document.getElementById('inspector-body'),
    btnDeleteNode: document.getElementById('btn-delete-node'),
    wsPill: document.getElementById('ws-pill'),
    runPill: document.getElementById('run-pill'),
    gamePill: document.getElementById('game-pill'),
    stepCounter: document.getElementById('step-counter'),
    logList: document.getElementById('log-list'),
    zoomLabel: document.getElementById('zoom-label')
  };

  function rpc(method, params = {}) {
    return new Promise((resolve, reject) => {
      if (!state.ws || state.ws.readyState !== WebSocket.OPEN) {
        reject(new Error('WebSocket disconnected.'));
        return;
      }
      const id = String(state.rpcSeq++);
      state.pending.set(id, { resolve, reject });
      state.ws.send(JSON.stringify({ id, method, params }));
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

  function connect() {
    els.wsPill.textContent = 'Connecting...';
    els.wsPill.className = 'pill pill-warn';
    const ws = new WebSocket(wsUrl);
    state.ws = ws;

    ws.onopen = async () => {
      els.wsPill.textContent = 'Connected';
      els.wsPill.className = 'pill pill-ok';
      try {
        const schemas = await rpc('registry.getNodeSchemas');
        state.schemas = schemas;
        state.schemaById = new Map(schemas.map(s => [s.typeId, s]));
        renderPalette();
        await refreshWorkflows();
        const logs = await rpc('run.logs');
        els.logList.innerHTML = '';
        logs.forEach(appendLog);
      } catch (err) {
        appendLog({ level: 'ERROR', message: err.message });
      }
    };

    ws.onmessage = (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && state.pending.has(msg.id)) {
        const { resolve, reject } = state.pending.get(msg.id);
        state.pending.delete(msg.id);
        if (msg.ok) resolve(msg.result);
        else reject(new Error(msg.error || 'RPC failed'));
        return;
      }
      if (msg.event === 'run.state') {
        state.run = msg.payload;
        updateRunBadges();
        renderCanvas();
        if (state.selectedNodeId) renderInspector();
      } else if (msg.event === 'run.log') {
        appendLog(msg.payload);
      } else if (msg.event === 'game.status') {
        state.game = msg.payload;
        updateGamePill();
      }
    };

    ws.onclose = () => {
      els.wsPill.textContent = 'Disconnected (retrying...)';
      els.wsPill.className = 'pill pill-err';
      setTimeout(connect, 2000);
    };
  }

  async function refreshWorkflows(selectId) {
    state.workflows = await rpc('workflow.list');
    els.wfSelect.innerHTML = '';
    state.workflows.forEach(w => {
      const opt = document.createElement('option');
      opt.value = w.id;
      opt.textContent = w.name;
      els.wfSelect.appendChild(opt);
    });
    const target = selectId || (state.workflow && state.workflow.id) || (state.workflows[0] && state.workflows[0].id);
    if (target) {
      els.wfSelect.value = target;
      await loadWorkflow(target);
    }
  }

  async function loadWorkflow(id) {
    state.workflow = await rpc('workflow.get', { id });
    state.selectedNodeId = null;
    renderVariables();
    renderCanvas();
    renderInspector();
  }

  function updateRunBadges() {
    if (!state.run) return;
    const st = String(state.run.status || 'idle').toUpperCase();
    els.runPill.textContent = st;
    els.runPill.className = 'pill ' + (st === 'RUNNING' || st === 'COMPLETED' ? 'pill-ok' : st === 'FAULTED' || st === 'ABORTED' ? 'pill-err' : 'pill-warn');
    els.stepCounter.textContent = `${state.run.stepsExecuted || 0} steps`;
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

  function renderPalette() {
    const q = els.paletteSearch.value.trim().toLowerCase();
    els.paletteList.innerHTML = '';
    const groups = new Map();
    for (const s of state.schemas) {
      if (s.typeId === 'core.start') continue;
      if (q && !s.displayName.toLowerCase().includes(q) && !s.typeId.toLowerCase().includes(q) && !s.category.toLowerCase().includes(q)) continue;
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
        btn.className = 'palette-item';
        btn.style.borderLeftColor = s.accentColor || '#3b82f6';
        btn.innerHTML = `<div class="title">${escapeHtml(s.displayName)}</div><div class="desc">${escapeHtml(s.description)}</div>`;
        btn.addEventListener('click', () => addNodeToCanvas(s));
        els.paletteList.appendChild(btn);
      }
    }
  }

  function addNodeToCanvas(schema) {
    if (!state.workflow) return;
    const id = `n_${Math.random().toString(36).slice(2, 8)}`;
    const config = {};
    for (const p of (schema.parameters || [])) config[p.key] = p.defaultValue;
    state.workflow.nodes.push({
      id,
      type: schema.typeId,
      label: schema.displayName,
      position: { x: Math.round((240 - state.pan.x) / state.zoom), y: Math.round((160 - state.pan.y) / state.zoom) },
      config,
      resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
    });
    state.selectedNodeId = id;
    renderCanvas();
    renderInspector();
  }

  function renderVariables() {
    els.varList.innerHTML = '';
    if (!state.workflow) return;
    const vars = state.workflow.variables || {};
    for (const [key, def] of Object.entries(vars)) {
      const row = document.createElement('div');
      row.className = 'var-row';
      row.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;">
          <strong>${escapeHtml(key)}</strong>
          <span class="hint">${escapeHtml(def.type)}${def.exposed ? ' · HUD' : ''}</span>
        </div>
        <input class="input" value="${escapeHtml(String(def.default ?? ''))}" />
      `;
      row.querySelector('input').addEventListener('change', (e) => {
        const raw = e.target.value;
        def.default = def.type === 'int' ? parseInt(raw, 10) || 0 : def.type === 'bool' ? raw === 'true' : raw;
      });
      els.varList.appendChild(row);
    }
  }

  function applyStageTransform() {
    els.canvasStage.style.transform = `translate(${state.pan.x}px, ${state.pan.y}px) scale(${state.zoom})`;
    els.zoomLabel.textContent = `${Math.round(state.zoom * 100)}%`;
  }

  function renderCanvas() {
    applyStageTransform();
    els.nodeLayer.innerHTML = '';
    if (!state.workflow) return;

    const bps = new Set((state.run && state.run.breakpoints) || []);
    const pins = (state.run && state.run.nodePins) || {};

    for (const node of state.workflow.nodes) {
      const schema = state.schemaById.get(node.type);
      const pin = pins[node.id];
      const card = document.createElement('div');
      card.className = 'node-card';
      card.dataset.nodeId = node.id;
      if (state.selectedNodeId === node.id) card.classList.add('selected');
      if (pin && pin.status) card.classList.add(`state-${pin.status}`);
      card.style.left = `${node.position.x}px`;
      card.style.top = `${node.position.y}px`;

      const accent = schema ? schema.accentColor : '#ef4444';
      const inPorts = schema ? schema.execInputs : [{ id: 'exec.in', label: 'In' }];
      const outPorts = schema ? schema.execOutputs : [{ id: 'exec.out', label: 'Out' }];
      const title = node.label || (schema ? schema.displayName : `Missing: ${node.type}`);

      card.innerHTML = `
        <div class="node-head" style="border-top: 3px solid ${accent};">
          <div style="min-width:0;">
            <div class="node-title">${bps.has(node.id) ? '<span class="bp-dot"></span>' : ''}${escapeHtml(title)}</div>
            <div class="node-type">${escapeHtml(node.type)}${pin ? ` · ${pin.elapsedMs}ms` : ''}</div>
          </div>
        </div>
        <div class="node-body">
          <div class="port-col in">
            ${inPorts.map(p => `<div class="port-row"><span class="port-dot" data-dir="in" data-node="${node.id}" data-port="${p.id}"></span><span>${escapeHtml(p.label)}</span></div>`).join('')}
          </div>
          <div class="port-col out">
            ${outPorts.map(p => `<div class="port-row"><span>${escapeHtml(p.label)}</span><span class="port-dot ${p.id === 'exec.error' ? 'err' : ''}" data-dir="out" data-node="${node.id}" data-port="${p.id}"></span></div>`).join('')}
          </div>
        </div>
      `;

      card.addEventListener('mousedown', (e) => {
        if (e.target.classList.contains('port-dot')) return;
        e.stopPropagation();
        state.selectedNodeId = node.id;
        renderInspector();
        document.querySelectorAll('.node-card').forEach(c => c.classList.toggle('selected', c.dataset.nodeId === node.id));
        state.draggingNode = {
          node,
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
          if (state.connectingFrom && dot.dataset.dir === 'in' && state.connectingFrom.nodeId !== dot.dataset.node) {
            state.workflow.edges = state.workflow.edges.filter(
              ed => !(ed.fromNode === state.connectingFrom.nodeId && ed.fromPort === state.connectingFrom.port)
            );
            state.workflow.edges.push({
              id: `e_${Math.random().toString(36).slice(2, 8)}`,
              fromNode: state.connectingFrom.nodeId,
              fromPort: state.connectingFrom.port,
              toNode: dot.dataset.node,
              toPort: dot.dataset.port
            });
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
    const dot = els.nodeLayer.querySelector(`.port-dot[data-node="${nodeId}"][data-port="${portId}"][data-dir="${dir}"]`);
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
    if (!state.workflow) return;
    const activeEdgeId = state.run && state.run.lastEdgeId;

    for (const ed of state.workflow.edges) {
      const a = getPortPosition(ed.fromNode, ed.fromPort, 'out');
      const b = getPortPosition(ed.toNode, ed.toPort, 'in');
      if (!a || !b) continue;

      const dx = Math.max(50, Math.abs(b.x - a.x) * 0.5);
      const d = `M ${a.x} ${a.y} C ${a.x + dx} ${a.y}, ${b.x - dx} ${b.y}, ${b.x} ${b.y}`;
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', d);
      path.setAttribute('class', `edge-path${ed.fromPort === 'exec.error' ? ' error-edge' : ''}${ed.id === activeEdgeId ? ' active-edge' : ''}`);
      path.addEventListener('click', () => {
        state.workflow.edges = state.workflow.edges.filter(x => x.id !== ed.id);
        renderEdges();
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

  function renderInspector() {
    if (!state.workflow || !state.selectedNodeId) {
      els.inspHeading.textContent = 'Inspector';
      els.btnDeleteNode.classList.add('hidden');
      els.inspBody.innerHTML = '<div class="empty-state">Select a node on the canvas to edit its parameters, resilience, breakpoints, and view live pin data.</div>';
      return;
    }

    const node = state.workflow.nodes.find(n => n.id === state.selectedNodeId);
    if (!node) return;
    const schema = state.schemaById.get(node.type);
    const bps = new Set((state.run && state.run.breakpoints) || []);

    els.inspHeading.textContent = schema ? schema.displayName : node.type;
    els.btnDeleteNode.classList.toggle('hidden', node.type === 'core.start');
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
    meta.querySelector('#f-label').addEventListener('input', (e) => { node.label = e.target.value; renderCanvas(); });
    meta.querySelector('#f-bp').addEventListener('change', async (e) => {
      if (e.target.checked) bps.add(node.id); else bps.delete(node.id);
      await rpc('debug.setBreakpoints', { nodeIds: Array.from(bps) });
    });
    els.inspBody.appendChild(meta);

    // Schema parameters
    if (schema) {
      for (const p of (schema.parameters || [])) {
        const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
        const field = document.createElement('div');
        field.className = 'field';

        if (p.fieldType === 'bool') {
          field.innerHTML = `<label style="justify-content:flex-start;gap:6px;cursor:pointer;"><input type="checkbox" ${val ? 'checked' : ''} /><span>${escapeHtml(p.label)}</span></label>`;
          field.querySelector('input').addEventListener('change', (e) => { node.config[p.key] = e.target.checked; });
        } else if (p.fieldType === 'select' && p.options) {
          field.innerHTML = `<label>${escapeHtml(p.label)}</label><select class="input">${p.options.map(o => `<option value="${escapeHtml(o.value)}" ${String(val) === o.value ? 'selected' : ''}>${escapeHtml(o.label)}</option>`).join('')}</select>`;
          field.querySelector('select').addEventListener('change', (e) => { node.config[p.key] = e.target.value; });
        } else if (p.fieldType === 'npcPicker') {
          field.innerHTML = `
            <label>${escapeHtml(p.label)}</label>
            <div class="field-row">
              <input class="input" value="${escapeHtml(String(val ?? ''))}" />
              <button class="btn btn-xs" type="button">🎯 Pick</button>
            </div>`;
          const inp = field.querySelector('input');
          inp.addEventListener('input', (e) => { node.config[p.key] = parseConfigValue(e.target.value, 'int'); });
          field.querySelector('button').addEventListener('click', async () => {
            const npc = await rpc('capture.targetNpc');
            if (npc && npc.dataId) {
              node.config[p.key] = npc.dataId;
              inp.value = String(npc.dataId);
              appendLog({ level: 'INFO', nodeId: node.id, message: `Picked Target NPC: ${npc.name} (DataId=${npc.dataId})` });
            } else {
              appendLog({ level: 'WARN', nodeId: node.id, message: 'No NPC currently targeted in FFXIV.' });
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
          inp.addEventListener('input', (e) => { node.config[p.key] = e.target.value; });
          field.querySelector('button').addEventListener('click', async () => {
            const addons = await rpc('capture.openAddons');
            if (addons && addons.length) {
              node.config[p.key] = addons.join(',');
              inp.value = node.config[p.key];
            } else {
              appendLog({ level: 'WARN', nodeId: node.id, message: 'No tracked addons currently open in FFXIV.' });
            }
          });
        } else {
          field.innerHTML = `<label>${escapeHtml(p.label)}</label><input class="input" value="${escapeHtml(String(val ?? ''))}" />`;
          field.querySelector('input').addEventListener('input', (e) => {
            node.config[p.key] = parseConfigValue(e.target.value, p.fieldType);
          });
        }
        els.inspBody.appendChild(field);
      }
    }

    // Resilience settings
    const res = node.resilience || (node.resilience = { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 });
    const resBox = document.createElement('div');
    resBox.className = 'field';
    resBox.innerHTML = `
      <div class="cat-label">Resilience &amp; Retries</div>
      <div class="field-row">
        <div style="flex:1"><label>Timeout (ms)</label><input id="r-to" class="input" value="${res.timeoutMs}" /></div>
        <div style="flex:1"><label>Retries</label><input id="r-re" class="input" value="${res.maxRetries}" /></div>
        <div style="flex:1"><label>Delay (ms)</label><input id="r-dl" class="input" value="${res.retryDelayMs}" /></div>
      </div>
    `;
    resBox.querySelector('#r-to').addEventListener('input', e => res.timeoutMs = parseInt(e.target.value, 10) || 0);
    resBox.querySelector('#r-re').addEventListener('input', e => res.maxRetries = parseInt(e.target.value, 10) || 0);
    resBox.querySelector('#r-dl').addEventListener('input', e => res.retryDelayMs = parseInt(e.target.value, 10) || 0);
    els.inspBody.appendChild(resBox);

    // Live Pin Data
    const pin = state.run && state.run.nodePins && state.run.nodePins[node.id];
    const pinBox = document.createElement('div');
    pinBox.className = 'field';
    pinBox.innerHTML = `<div class="cat-label">Last-Run Pin Data</div><pre class="pin-pre">${escapeHtml(pin ? JSON.stringify(pin, null, 2) : 'Not executed yet.')}</pre>`;
    els.inspBody.appendChild(pinBox);
  }

  function parseConfigValue(raw, fieldType) {
    if (typeof raw === 'string' && raw.includes('{{')) return raw;
    if (fieldType === 'int' || fieldType === 'itemPicker') {
      const n = Number(raw);
      return Number.isFinite(n) && raw.trim() !== '' ? Math.trunc(n) : raw;
    }
    if (fieldType === 'float') {
      const n = Number(raw);
      return Number.isFinite(n) && raw.trim() !== '' ? n : raw;
    }
    return raw;
  }

  function escapeHtml(s) {
    return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  }

  // Canvas mouse interactions
  els.canvasWrap.addEventListener('mousedown', (e) => {
    if (e.target === els.canvasWrap || e.target === els.canvasStage || e.target === els.edgeLayer || e.target === els.nodeLayer) {
      state.panning = { startX: e.clientX, startY: e.clientY, origX: state.pan.x, origY: state.pan.y };
      state.selectedNodeId = null;
      renderInspector();
      document.querySelectorAll('.node-card').forEach(c => c.classList.remove('selected'));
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
      d.node.position.x = Math.round(d.origX + (e.clientX - d.startMouseX) / state.zoom);
      d.node.position.y = Math.round(d.origY + (e.clientY - d.startMouseY) / state.zoom);
      const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${d.node.id}"]`);
      if (card) { card.style.left = `${d.node.position.x}px`; card.style.top = `${d.node.position.y}px`; }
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
    state.draggingNode = null;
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

  // Toolbar bindings
  els.wfSelect.addEventListener('change', () => loadWorkflow(els.wfSelect.value));
  els.paletteSearch.addEventListener('input', renderPalette);
  document.getElementById('btn-fit').addEventListener('click', () => { state.pan = { x: 40, y: 40 }; state.zoom = 1; applyStageTransform(); renderEdges(); });

  document.getElementById('btn-new').addEventListener('click', async () => {
    const name = prompt('New workflow name:', 'My Micro-Loop');
    if (!name) return;
    const id = name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || `wf-${Date.now()}`;
    const wf = {
      schemaVersion: 1, id, name, description: '', requiredPacks: ['core.builtin'],
      variables: {},
      nodes: [{ id: 'n_start', type: 'core.start', label: 'Start', position: { x: 80, y: 140 }, config: {}, resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 } }],
      edges: []
    };
    await rpc('workflow.save', { workflow: wf });
    await refreshWorkflows(id);
  });

  document.getElementById('btn-save').addEventListener('click', async () => {
    if (!state.workflow) return;
    await rpc('workflow.save', { workflow: state.workflow });
    appendLog({ level: 'INFO', message: `Saved workflow '${state.workflow.name}'.` });
  });

  document.getElementById('btn-export').addEventListener('click', async () => {
    if (!state.workflow) return;
    const json = JSON.stringify(state.workflow, null, 2);
    await navigator.clipboard.writeText(json);
    appendLog({ level: 'INFO', message: 'Copied workflow JSON to clipboard.' });
  });

  document.getElementById('btn-import').addEventListener('click', async () => {
    const raw = prompt('Paste workflow JSON:');
    if (!raw) return;
    const wf = JSON.parse(raw);
    await rpc('workflow.save', { workflow: wf });
    await refreshWorkflows(wf.id);
    appendLog({ level: 'INFO', message: `Imported workflow '${wf.name}'.` });
  });

  document.getElementById('btn-add-var').addEventListener('click', () => {
    if (!state.workflow) return;
    const key = prompt('Variable name (e.g. maxLoops):');
    if (!key) return;
    state.workflow.variables[key] = { type: 'int', default: 1, exposed: true, label: key };
    renderVariables();
  });

  els.btnDeleteNode.addEventListener('click', () => {
    if (!state.workflow || !state.selectedNodeId) return;
    const id = state.selectedNodeId;
    state.workflow.nodes = state.workflow.nodes.filter(n => n.id !== id);
    state.workflow.edges = state.workflow.edges.filter(e => e.fromNode !== id && e.toNode !== id);
    state.selectedNodeId = null;
    renderCanvas();
    renderInspector();
  });

  document.getElementById('btn-run').addEventListener('click', async () => {
    if (!state.workflow) return;
    await rpc('workflow.save', { workflow: state.workflow });
    await rpc('run.start', { workflow: state.workflow });
  });
  document.getElementById('btn-pause').addEventListener('click', async () => {
    if (state.run && state.run.status === 'paused') await rpc('run.resume');
    else await rpc('run.pause');
  });
  document.getElementById('btn-step').addEventListener('click', () => rpc('run.step'));
  document.getElementById('btn-stop').addEventListener('click', () => rpc('run.stop'));

  connect();
})();
