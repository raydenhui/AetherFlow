import {
  ANNOTATION_COLORS,
  canOfferExtractSubWorkflow,
  computeBackEdgeIds,
  computeEdgeGeometry,
  computeMinimapLayout,
  computeToggleMuteTarget,
  getNodesInsideFrame,
  hasScopedBreakpoint,
  inferGhostPorts,
  isEdgePinnedAbove,
  isParameterVisible,
  minimapPointToPan,
  parseConfigValue
} from './graph-store.js';
import {
  cssEscape,
  escapeHtml,
  getEffectivePin as resolveEffectivePin,
  hexToRgba
} from './studio-helpers.js';

export function createCanvasView(ctx) {
  const {
    $,
    EDGE_COLOR_PALETTE,
    applyStageTransform,
    buildStartTriggerBadgeHtml,
    captureStagePointer,
    closeContextMenu,
    closeQuickNodePicker,
    defaultPortColor,
    els,
    flushCoalescedTextEdit,
    getSingleSelectedNodeId,
    isActiveCtxPort,
    isHandModeActive,
    openDialog,
    openEdgeContextMenu,
    openMultiSelectionContextMenu,
    openNodeContextMenu,
    openPortContextMenu,
    openStudioModal,
    openWireInsertPicker,
    patchCanvasValidationBadges,
    portClass,
    renderInspector,
    rpc,
    selectNode,
    setSelectedNodes,
    showToast,
    state,
    store,
    toggleNodeSelection,
    updateNodeTextCoalesced
  } = ctx;

  const ANNOTATION_SWATCH_HEX = {
    amber: '#f59e0b',
    indigo: '#6366f1',
    emerald: '#10b981',
    rose: '#f43f5e',
    slate: '#94a3b8'
  };

  function addAnnotationAt(kind = 'note', customPos = null) {
    if (!store.workflow) return null;
    const rect = els.stageContainer.getBoundingClientRect();
    const defaultW = kind === 'frame' ? 460 : 240;
    const defaultH = kind === 'frame' ? 280 : 140;
    let pos = customPos || {
      x: (rect.width / 2 - state.pan.x) / state.zoom - defaultW / 2,
      y: (rect.height / 2 - state.pan.y) / state.zoom - defaultH / 2
    };
    if (state.settings.snapToGrid) {
      pos = { x: Math.round(pos.x / 24) * 24, y: Math.round(pos.y / 24) * 24 };
    }
    const created = store.addAnnotation({
      kind,
      title: kind === 'frame' ? 'Group Frame' : 'Sticky Note',
      text: kind === 'frame' ? '' : 'Double-click to edit note…',
      position: pos,
      width: defaultW,
      height: defaultH,
      color: kind === 'frame' ? 'indigo' : 'amber'
    });
    if (created) {
      state.editingAnnotationId = created.id;
      renderCanvas();
      showToast(kind === 'frame' ? 'Added Group Frame' : 'Added Sticky Note');
    }
    return created;
  }

  function renderAnnotations() {
    if (!els.annotationLayer) return;
    els.annotationLayer.innerHTML = '';
    const wf = store.workflow;
    if (!wf || !Array.isArray(wf.annotations) || wf.annotations.length === 0) return;

    // Render frames first, sticky notes on top
    const sorted = [...wf.annotations].sort((a, b) => {
      const ka = a.kind === 'frame' ? 0 : 1;
      const kb = b.kind === 'frame' ? 0 : 1;
      return ka - kb;
    });

    for (const ann of sorted) {
      if (!ann || typeof ann.id !== 'string') continue;
      const kind = ann.kind === 'frame' ? 'frame' : 'note';
      const color = ANNOTATION_COLORS.includes(ann.color) ? ann.color : (kind === 'frame' ? 'indigo' : 'amber');
      const isEditing = state.editingAnnotationId === ann.id;

      const el = document.createElement('div');
      el.className = `annotation-card kind-${kind} color-${color}${isEditing ? ' is-editing' : ''}`;
      el.dataset.annotationId = ann.id;
      el.style.left = `${ann.position ? ann.position.x : 0}px`;
      el.style.top = `${ann.position ? ann.position.y : 0}px`;
      el.style.width = `${ann.width || (kind === 'frame' ? 460 : 240)}px`;
      el.style.height = `${ann.height || (kind === 'frame' ? 280 : 140)}px`;

      const colorDotsHtml = ANNOTATION_COLORS.map((c) => `
        <button type="button" class="ann-color-dot${c === color ? ' is-active' : ''}" data-ann-color="${c}" title="Color: ${c}" style="background:${ANNOTATION_SWATCH_HEX[c]};"></button>
      `).join('');

      el.innerHTML = `
        <div class="annotation-head">
          ${isEditing
            ? `<input type="text" class="input annotation-title-input" value="${escapeHtml(ann.title || '')}" placeholder="Title" />`
            : `<span class="annotation-title">${escapeHtml(ann.title || (kind === 'frame' ? 'Group Frame' : 'Note'))}</span>`
          }
          <div class="annotation-controls">
            ${colorDotsHtml}
            <button type="button" class="ann-del-btn" title="Delete ${kind}">×</button>
          </div>
        </div>
        <div class="annotation-body">
          ${isEditing
            ? `<textarea class="input annotation-text-input" placeholder="Notes…">${escapeHtml(ann.text || '')}</textarea>`
            : escapeHtml(ann.text || '')
          }
        </div>
        <div class="annotation-resize-handle" title="Drag to resize"></div>
      `;

      const head = el.querySelector('.annotation-head');
      const body = el.querySelector('.annotation-body');
      const resizeHandle = el.querySelector('.annotation-resize-handle');

      el.querySelectorAll('[data-ann-color]').forEach((btn) => {
        btn.addEventListener('pointerdown', (e) => e.stopPropagation());
        btn.addEventListener('click', (e) => {
          e.stopPropagation();
          store.updateAnnotation(ann.id, { color: btn.dataset.annColor });
          renderAnnotations();
          renderMinimap();
        });
      });

      const delBtn = el.querySelector('.ann-del-btn');
      delBtn.addEventListener('pointerdown', (e) => e.stopPropagation());
      delBtn.addEventListener('click', (e) => {
        e.stopPropagation();
        if (state.editingAnnotationId === ann.id) state.editingAnnotationId = null;
        if (store.deleteAnnotation(ann.id)) {
          renderAnnotations();
          renderMinimap();
          showToast(kind === 'frame' ? 'Deleted Group Frame' : 'Deleted Sticky Note');
        }
      });

      if (isEditing) {
        const titleInput = el.querySelector('.annotation-title-input');
        const textInput = el.querySelector('.annotation-text-input');
        const commitEdit = () => {
          if (state.editingAnnotationId !== ann.id) return;
          const nextTitle = titleInput ? titleInput.value : ann.title;
          const nextText = textInput ? textInput.value : ann.text;
          state.editingAnnotationId = null;
          store.updateAnnotation(ann.id, { title: nextTitle, text: nextText });
          renderAnnotations();
        };
        [titleInput, textInput].forEach((inp) => {
          if (!inp) return;
          inp.addEventListener('pointerdown', (e) => e.stopPropagation());
          inp.addEventListener('keydown', (e) => {
            e.stopPropagation();
            if (e.key === 'Escape' || (e.key === 'Enter' && inp === titleInput)) {
              e.preventDefault();
              commitEdit();
            }
          });
          inp.addEventListener('blur', () => {
            setTimeout(() => {
              if (!el.contains(document.activeElement)) commitEdit();
            }, 0);
          });
        });
        requestAnimationFrame(() => {
          if (titleInput) titleInput.focus();
        });
      } else {
        const enterEdit = (e) => {
          e.stopPropagation();
          state.editingAnnotationId = ann.id;
          renderAnnotations();
        };
        head.addEventListener('dblclick', enterEdit);
        if (kind === 'note') body.addEventListener('dblclick', enterEdit);
      }

      head.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        if (e.button !== 0 || isEditing) return;
        const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
        if (targetEl && targetEl.closest('button, input, textarea')) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        closeQuickNodePicker();

        const memberItems = [];
        if (kind === 'frame' && store.workflow) {
          const insideIds = getNodesInsideFrame(ann, store.workflow.nodes, getNodeDimensions);
          for (const nid of insideIds) {
            const n = store.getNode(nid);
            const cardEl = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(nid)}"]`);
            if (n && cardEl) {
              memberItems.push({ nodeId: nid, origX: n.position.x, origY: n.position.y, cardEl });
            }
          }
        }

        flushCoalescedTextEdit();
        state.draggingAnnotation = {
          pointerId: e.pointerId,
          id: ann.id,
          kind,
          el,
          startClientX: e.clientX,
          startClientY: e.clientY,
          origX: ann.position ? ann.position.x : 0,
          origY: ann.position ? ann.position.y : 0,
          memberItems
        };
        captureStagePointer(e.pointerId);
      });

      resizeHandle.addEventListener('pointerdown', (e) => {
        if (e.button !== 0 || isHandModeActive()) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        closeQuickNodePicker();
        flushCoalescedTextEdit();
        state.resizingAnnotation = {
          pointerId: e.pointerId,
          id: ann.id,
          el,
          startClientX: e.clientX,
          startClientY: e.clientY,
          origW: ann.width || (kind === 'frame' ? 460 : 240),
          origH: ann.height || (kind === 'frame' ? 280 : 140)
        };
        captureStagePointer(e.pointerId);
      });

      els.annotationLayer.appendChild(el);
    }
  }

  function syncMinimapVisibility() {
    const show = state.settings.showMinimap !== false;
    if (els.canvasMinimap) els.canvasMinimap.classList.toggle('hidden', !show);
    if (els.btnMinimap) els.btnMinimap.classList.toggle('active', show);
    if (show && state.activeView === 'editor') renderMinimap();
  }

  async function toggleMinimap() {
    const next = state.settings.showMinimap === false;
    state.settings.showMinimap = next;
    syncMinimapVisibility();
    showToast(next ? 'Minimap shown' : 'Minimap hidden');
    if (state.connected) {
      try {
        await rpc('settings.update', { showMinimap: next });
      } catch {
        // Non-fatal if bridge is reconnecting.
      }
    }
  }

  function renderMinimap() {
    if (!els.minimapSvg || !els.canvasMinimap || state.settings.showMinimap === false) return;
    if (state.activeView !== 'editor') return;

    const rect = els.stageContainer.getBoundingClientRect();
    const vp = { width: Math.max(1, rect.width || 800), height: Math.max(1, rect.height || 600) };
    const wf = store.workflow;
    const nodes = wf ? wf.nodes : [];
    const annotations = wf && Array.isArray(wf.annotations) ? wf.annotations : [];

    const layout = computeMinimapLayout(nodes, annotations, vp, state.pan, state.zoom, { width: 196, height: 128 });
    state.minimapLayout = layout;

    const ns = 'http://www.w3.org/2000/svg';
    els.minimapSvg.innerHTML = '';

    for (const f of layout.frameRects) {
      const r = document.createElementNS(ns, 'rect');
      r.setAttribute('class', 'minimap-frame');
      r.setAttribute('x', String(f.x));
      r.setAttribute('y', String(f.y));
      r.setAttribute('width', String(f.width));
      r.setAttribute('height', String(f.height));
      const col = ANNOTATION_SWATCH_HEX[f.color] || '#6366f1';
      r.style.stroke = col;
      els.minimapSvg.appendChild(r);
    }

    const activeNodeId = state.run && state.run.activeNodeId;
    for (const n of layout.nodeRects) {
      const r = document.createElementNS(ns, 'rect');
      const pin = getEffectivePin(n.id);
      let cls = 'minimap-node';
      if (activeNodeId === n.id || (pin && pin.status === 'running')) cls += ' is-running';
      else if (pin && pin.status === 'faulted') cls += ' is-faulted';
      r.setAttribute('class', cls);
      r.setAttribute('x', String(n.x));
      r.setAttribute('y', String(n.y));
      r.setAttribute('width', String(n.width));
      r.setAttribute('height', String(n.height));
      if (cls === 'minimap-node') {
        const schema = state.schemaById.get(n.type);
        r.style.fill = schema ? (schema.accentColor || '#6366f1') : '#f59e0b';
      }
      els.minimapSvg.appendChild(r);
    }

    const vpR = document.createElementNS(ns, 'rect');
    vpR.setAttribute('class', 'minimap-viewport');
    vpR.setAttribute('x', String(layout.viewportRect.x));
    vpR.setAttribute('y', String(layout.viewportRect.y));
    vpR.setAttribute('width', String(layout.viewportRect.width));
    vpR.setAttribute('height', String(layout.viewportRect.height));
    els.minimapSvg.appendChild(vpR);
  }

  function panFromMinimapClientPoint(clientX, clientY) {
    if (!state.minimapLayout || !els.minimapSvg) return;
    const svgRect = els.minimapSvg.getBoundingClientRect();
    const stageRect = els.stageContainer.getBoundingClientRect();
    const mx = clientX - svgRect.left;
    const my = clientY - svgRect.top;
    const nextPan = minimapPointToPan(
      mx,
      my,
      state.minimapLayout,
      { width: stageRect.width || 800, height: stageRect.height || 600 },
      state.zoom
    );
    state.pan.x = nextPan.x;
    state.pan.y = nextPan.y;
    applyStageTransform();
  }

  function hasNodeBreakpoint(nodeId, wfId = null) {
    const effectiveWfId = wfId || (store.workflow && store.workflow.id) || '';
    const isRoot = !state.run || !state.run.workflowId || state.run.workflowId === effectiveWfId;
    return hasScopedBreakpoint(state.breakpoints, effectiveWfId, nodeId, isRoot);
  }

  function getEffectivePin(nodeId) {
    const wfId = (store.workflow && store.workflow.id) || '';
    return resolveEffectivePin(state.run, wfId, state.selectedCallStackIndex, state.testPins, nodeId);
  }

  function formatPreviewValue(val, param) {
    if (param && param.fieldType === 'bool') return { text: val ? 'Yes' : 'No', cls: val ? 'is-bool-true' : 'is-bool-false' };
    if (param && param.fieldType === 'select' && param.options) {
      const opt = param.options.find((o) => o.value === String(val));
      return { text: opt ? opt.label : String(val ?? ''), cls: '' };
    }
    const str = String(val ?? '');
    const isExpr = str.includes('{{') || (param && param.fieldType === 'expression');
    return { text: str, cls: isExpr ? 'is-expr' : '' };
  }

  function buildInlineParamsHtml(node, schema, isGhost) {
    if (isGhost) {
      const entries = Object.entries(node.config || {}).slice(0, 3);
      if (!entries.length) return '';
      return `<div class="node-params">${entries.map(([k, v]) => `
        <div class="node-param-row" data-param-key="${escapeHtml(k)}">
          <span class="node-param-key">${escapeHtml(k)}</span>
          <span class="node-param-val mono">${escapeHtml(String(v))}</span>
        </div>`).join('')}</div>`;
    }
    if (!schema || !schema.parameters || schema.parameters.length === 0) return '';
    const rows = [];
    for (const p of schema.parameters) {
      if (!isParameterVisible(p, node.config || {}, schema.parameters)) continue;
      const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
      if ((val === '' || val === null || val === undefined) && schema.parameters.length > 2) continue;
      if (p.key === 'settleMs' && schema.parameters.length > 3) continue;
      rows.push({ param: p, val });
      if (rows.length >= 4) break;
    }
    if (rows.length === 0) {
      return `<div class="node-params"><div class="node-param-row" data-param-key=""><span class="node-param-key">Configuration</span><span class="node-param-val">Click to configure</span></div></div>`;
    }
    return `<div class="node-params">${rows.map(({ param, val }) => {
      const fmt = formatPreviewValue(val, param);
      return `
        <div class="node-param-row" data-param-key="${escapeHtml(param.key)}" title="${escapeHtml(param.label)}: ${escapeHtml(fmt.text)} (click to edit)">
          <span class="node-param-key">${escapeHtml(param.label)}</span>
          <span class="node-param-val ${fmt.cls}">${escapeHtml(fmt.text)}</span>
        </div>`;
    }).join('')}</div>`;
  }

  function buildInlineQuickEditor(node, schema) {
    const wrap = document.createElement('div');
    wrap.className = 'node-inline-editor';
    wrap.addEventListener('pointerdown', (e) => {
      if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
      e.stopPropagation();
    });

    const titleField = document.createElement('div');
    titleField.className = 'inline-field';
    titleField.innerHTML = `
      <label><span>Node Title</span><span class="mono" style="color:var(--muted);font-size:9.5px;">${escapeHtml(node.id)}</span></label>
      <input class="inline-field-input inline-title-input" value="${escapeHtml(node.label || '')}" placeholder="${escapeHtml(schema ? schema.displayName : node.type)}" />
    `;
    const inlineTitleInp = titleField.querySelector('input');
    inlineTitleInp.addEventListener('input', (e) => {
      updateNodeTextCoalesced(node.id, { label: e.target.value }, `${node.id}:label`);
      const nextTitle = e.target.value || (schema ? schema.displayName : node.type);
      const cardTitle = wrap.closest('.node-card')?.querySelector('.node-title');
      if (cardTitle) { cardTitle.textContent = nextTitle; cardTitle.title = nextTitle; }
      if (getSingleSelectedNodeId() === node.id) {
        els.inspHeading.textContent = nextTitle;
        const inspLabel = els.inspBody.querySelector('.f-node-label');
        if (inspLabel && document.activeElement !== inspLabel) inspLabel.value = e.target.value;
      }
    });
    inlineTitleInp.addEventListener('blur', flushCoalescedTextEdit);
    wrap.appendChild(titleField);

    if (!schema) {
      const note = document.createElement('div');
      note.style.cssText = 'font-size:11.5px;color:var(--warning-text);';
      note.textContent = 'Ghost node — edit raw JSON config in the Settings drawer.';
      wrap.appendChild(note);
    } else {
      const inlineFields = [];
      const syncInlineVisibility = (rerenderEdgesOnResize = false) => {
        const card = wrap.closest('.node-card');
        const prevH = card ? card.offsetHeight : 0;
        const latest = store.getNode(node.id);
        const cfg = (latest && latest.config) || node.config || {};
        let visibilityChanged = false;
        for (const entry of inlineFields) {
          const shouldHide = !isParameterVisible(entry.param, cfg, schema.parameters || []);
          if (entry.el.classList.contains('hidden') !== shouldHide) visibilityChanged = true;
          entry.el.classList.toggle('hidden', shouldHide);
        }
        if (rerenderEdgesOnResize && card && card.offsetHeight !== prevH) renderEdges();
        return visibilityChanged;
      };
      const syncInspectorInlineParam = (param, rawValue) => {
        if (getSingleSelectedNodeId() !== node.id) return;
        const group = els.inspBody.querySelector(`.field-group[data-param-key="${cssEscape(param.key)}"]`);
        if (!group) return;
        const ctrl = group.querySelector('input, textarea');
        if (ctrl && document.activeElement !== ctrl) {
          ctrl.value = String(rawValue ?? '');
        }
        const exprNow = param.fieldType === 'expression' || String(rawValue ?? '').includes('{{');
        if (ctrl) ctrl.classList.toggle('is-expression', exprNow);
        group.querySelectorAll('.mode-btn').forEach((b) => b.classList.toggle('active', b.dataset.mode === (exprNow ? 'expr' : 'fixed')));
        group.querySelector('.quick-vars')?.classList.toggle('hidden', !exprNow);
      };
      for (const p of (schema.parameters || []).slice(0, 4)) {
        const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
        const field = document.createElement('div');
        field.className = 'inline-field';
        field.dataset.inlineParamField = p.key;
        if (p.fieldType === 'bool') {
          field.innerHTML = `<label class="switch-row" style="font-size:11.5px;color:var(--text-secondary);"><span>${escapeHtml(p.label)}</span><span class="switch"><input type="checkbox" data-inline-param="${escapeHtml(p.key)}" ${val ? 'checked' : ''} /><span class="switch-track"></span></span></label>`;
          field.querySelector('input').addEventListener('change', (e) => {
            store.updateNode(node.id, { config: { [p.key]: e.target.checked } });
            syncInlineVisibility(true);
            if (getSingleSelectedNodeId() === node.id) renderInspector();
          });
        } else if (p.fieldType === 'select' && p.options) {
          field.innerHTML = `<label>${escapeHtml(p.label)}</label><select class="inline-field-input" data-inline-param="${escapeHtml(p.key)}">${p.options.map((o) => `<option value="${escapeHtml(o.value)}" ${String(val) === o.value ? 'selected' : ''}>${escapeHtml(o.label)}</option>`).join('')}</select>`;
          field.querySelector('select').addEventListener('change', (e) => {
            store.updateNode(node.id, { config: { [p.key]: e.target.value } });
            syncInlineVisibility(true);
            if (getSingleSelectedNodeId() === node.id) renderInspector();
          });
        } else {
          const isCode = p.fieldType === 'code';
          const isExpr = String(val ?? '').includes('{{') || p.fieldType === 'expression';
          field.innerHTML = isCode
            ? `<label><span>${escapeHtml(p.label)}</span><span class="mono inline-fx-tag" style="color:var(--accent);font-size:9.5px;">code</span></label><textarea class="inline-field-input mono code-editor-inline" rows="3" spellcheck="false" autocomplete="off" autocapitalize="off" data-inline-param="${escapeHtml(p.key)}">${escapeHtml(String(val ?? ''))}</textarea>`
            : `<label><span>${escapeHtml(p.label)}</span><span class="mono inline-fx-tag ${isExpr ? '' : 'hidden'}" style="color:var(--accent);font-size:9.5px;">fx</span></label><input class="inline-field-input ${isExpr ? 'is-expr' : ''}" data-inline-param="${escapeHtml(p.key)}" value="${escapeHtml(String(val ?? ''))}" />`;
          const inlineInp = field.querySelector('input, textarea');
          inlineInp.addEventListener('input', (e) => {
            const prevCfg = (store.getNode(node.id)?.config) || {};
            const prevVis = (schema.parameters || [])
              .map((sp) => (isParameterVisible(sp, prevCfg, schema.parameters || []) ? '1' : '0'))
              .join('');
            updateNodeTextCoalesced(node.id, { config: { [p.key]: parseConfigValue(e.target.value, p.fieldType) } }, `${node.id}:config.${p.key}`);
            const nextCfg = (store.getNode(node.id)?.config) || {};
            const nextVis = (schema.parameters || [])
              .map((sp) => (isParameterVisible(sp, nextCfg, schema.parameters || []) ? '1' : '0'))
              .join('');
            const exprNow = !isCode && (String(e.target.value).includes('{{') || p.fieldType === 'expression');
            if (!isCode) {
              e.target.classList.toggle('is-expr', exprNow);
              field.querySelector('.inline-fx-tag')?.classList.toggle('hidden', !exprNow);
            }
            syncInlineVisibility(true);
            if (prevVis !== nextVis) {
              if (getSingleSelectedNodeId() === node.id) renderInspector();
            } else {
              syncInspectorInlineParam(p, e.target.value);
            }
          });
          inlineInp.addEventListener('blur', flushCoalescedTextEdit);
        }
        inlineFields.push({ param: p, el: field });
        wrap.appendChild(field);
      }
      syncInlineVisibility(false);
    }

    const foot = document.createElement('div');
    foot.className = 'inline-editor-actions';
    foot.innerHTML = `<button type="button" class="btn btn-ghost btn-xs inline-full-btn">All Settings</button><button type="button" class="btn btn-primary btn-xs inline-done-btn">Done</button>`;
    foot.querySelector('.inline-full-btn').addEventListener('click', () => { state.inlineEditNodeId = null; selectNode(node.id, true); renderCanvas(); openStudioModal(node.id); });
    foot.querySelector('.inline-done-btn').addEventListener('click', () => { state.inlineEditNodeId = null; renderCanvas(); });
    wrap.appendChild(foot);
    return wrap;
  }

  function updateNodeCardInPlace(nodeId) {
    const node = store.getNode(nodeId);
    const card = node && els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(nodeId)}"]`);
    if (!node || !card) { renderCanvas(); return; }
    const schema = state.schemaById.get(node.type);
    const isGhost = !schema;
    const title = node.label || (schema ? schema.displayName : node.type);
    const titleEl = card.querySelector('.node-title');
    if (titleEl) { titleEl.textContent = title; titleEl.title = title; }
    card.classList.toggle('is-muted', Boolean(node.disabled));

    const metaRight = card.querySelector('.node-meta-right');
    if (metaRight) {
      let mutedEl = metaRight.querySelector('.node-muted-pill');
      const isMuted = Boolean(node.disabled);
      if (isMuted && !mutedEl) {
        mutedEl = document.createElement('span');
        mutedEl.className = 'node-muted-pill';
        mutedEl.title = 'Muted (bypassed during execution)';
        mutedEl.textContent = 'MUTED';
        metaRight.prepend(mutedEl);
      } else if (!isMuted && mutedEl) {
        mutedEl.remove();
      }

      let bpEl = metaRight.querySelector('.bp-indicator');
      const hasBp = hasNodeBreakpoint(node.id);
      if (hasBp && !bpEl) {
        bpEl = document.createElement('span');
        bpEl.className = 'bp-indicator';
        bpEl.title = 'Breakpoint enabled';
        bpEl.textContent = 'BP';
        metaRight.prepend(bpEl);
      } else if (!hasBp && bpEl) {
        bpEl.remove();
      }
    }

    if (state.inlineEditNodeId === node.id) {
      const prevH = card.offsetHeight;
      const inlineTitle = card.querySelector('.inline-title-input');
      if (inlineTitle && document.activeElement !== inlineTitle) inlineTitle.value = node.label || '';
      card.querySelectorAll('[data-inline-param]').forEach((ctrl) => {
        if (document.activeElement === ctrl) return;
        const key = ctrl.dataset.inlineParam;
        const param = schema && schema.parameters ? schema.parameters.find((p) => p.key === key) : null;
        const val = node.config[key] !== undefined ? node.config[key] : (param ? param.defaultValue : '');
        if (ctrl.type === 'checkbox') {
          ctrl.checked = Boolean(val);
        } else {
          ctrl.value = String(val ?? '');
          if (ctrl.tagName === 'INPUT') {
            const exprNow = String(val ?? '').includes('{{') || (param && param.fieldType === 'expression');
            ctrl.classList.toggle('is-expr', exprNow);
            ctrl.closest('.inline-field')?.querySelector('.inline-fx-tag')?.classList.toggle('hidden', !exprNow);
          }
        }
      });
      if (schema && Array.isArray(schema.parameters)) {
        card.querySelectorAll('[data-inline-param-field]').forEach((fieldEl) => {
          const key = fieldEl.dataset.inlineParamField;
          const param = schema.parameters.find((p) => p.key === key);
          if (param) {
            fieldEl.classList.toggle('hidden', !isParameterVisible(param, node.config || {}, schema.parameters));
          }
        });
      }
      if (card.offsetHeight !== prevH) renderEdges();
    } else {
      const prevH = card.offsetHeight;
      const oldParams = card.querySelector('.node-params');
      const newHtml = buildInlineParamsHtml(node, schema, isGhost);
      if (oldParams) oldParams.remove();
      if (newHtml) {
        const temp = document.createElement('div');
        temp.innerHTML = newHtml;
        const nextParams = temp.firstElementChild;
        card.insertBefore(nextParams, card.querySelector('.node-ports'));
        nextParams.querySelectorAll('.node-param-row').forEach((row) => {
          row.addEventListener('pointerdown', (e) => {
            if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
            e.stopPropagation();
          });
          row.addEventListener('click', (e) => {
            if (isHandModeActive()) return;
            e.stopPropagation();
            state.inspectorTab = 'params';
            state.focusParamKey = row.dataset.paramKey || null;
            selectNode(node.id, true);
          });
        });
      }
      if (card.offsetHeight !== prevH) renderEdges();
    }
  }

  function renderCanvas() {
    applyStageTransform();
    els.nodeLayer.innerHTML = '';
    const wf = store.workflow;
    if (!wf) {
      if (els.annotationLayer) els.annotationLayer.innerHTML = '';
      els.edgeLayer.innerHTML = '';
      els.edgeOverlayLayer.innerHTML = '';
      renderSelectionBar();
      renderMinimap();
      return;
    }
    renderAnnotations();

    const connectedIn = new Set(wf.edges.map((e) => `${e.toNode}::${e.toPort}`));
    const connectedOut = new Set(wf.edges.map((e) => `${e.fromNode}::${e.fromPort}`));

    for (const node of wf.nodes) {
      const schema = state.schemaById.get(node.type);
      const isGhost = !schema;
      const accent = isGhost ? '#f59e0b' : (schema.accentColor || '#6366f1');
      const pin = getEffectivePin(node.id);
      const isInlineEditing = state.inlineEditNodeId === node.id;

      const card = document.createElement('div');
      card.className = 'node-card';
      card.dataset.nodeId = node.id;
      if (node.type === 'core.start') card.classList.add('is-start-card');
      if (isGhost) card.classList.add('ghost-card');
      if (node.disabled) card.classList.add('is-muted');
      if (isInlineEditing) card.classList.add('is-inline-editing');
      if (state.selectedNodeIds.has(node.id)) card.classList.add('selected');
      if (pin && pin.status) card.classList.add(`state-${pin.status}`);
      card.style.left = `${node.position.x}px`;
      card.style.top = `${node.position.y}px`;

      const ports = schema
        ? { execInputs: schema.execInputs || [], execOutputs: schema.execOutputs || [] }
        : inferGhostPorts(node, wf.edges);

      const catText = isGhost ? 'Ghost Node' : schema.category;
      const title = node.label || (schema ? schema.displayName : node.type);
      let badgeHtml = '';
      if (pin && pin.status) {
        const txt = pin.status === 'running' ? 'Running'
          : (pin.status === 'paused' ? 'Paused'
            : (pin.status === 'faulted' ? 'Faulted'
              : (pin.status === 'skipped' ? 'Skipped' : `${Math.round(pin.elapsedMs || 0)}ms`)));
        badgeHtml = `<span class="node-run-badge ${escapeHtml(pin.status)}">${escapeHtml(txt)}</span>`;
      }

      const startTriggerBadgeHtml = node.type === 'core.start' ? buildStartTriggerBadgeHtml(wf) : '';

      card.innerHTML = `
        <div class="node-accent-bar" style="background:${escapeHtml(accent)};"></div>
        <div class="node-head">
          <div class="node-head-top">
            <span class="node-cat-pill" style="color:${escapeHtml(accent)};background:${hexToRgba(accent, 0.14)};border-color:${hexToRgba(accent, 0.34)};">${escapeHtml(catText)}</span>
            <div class="node-meta-right">
              ${hasNodeBreakpoint(node.id) ? '<span class="bp-indicator" title="Breakpoint enabled">BP</span>' : ''}
              ${node.disabled ? '<span class="node-muted-pill" title="Muted (bypassed during execution)">MUTED</span>' : ''}
              ${badgeHtml}
            </div>
          </div>
          <div class="node-title-row">
            <div class="node-title" title="${escapeHtml(title)}">${escapeHtml(title)}</div>
            <div class="node-head-btns">
              <button type="button" class="node-settings-trigger" title="${isInlineEditing ? 'Collapse quick edit' : 'Quick edit settings inline'}">${isInlineEditing ? 'Close' : 'Edit'}</button>
              <button type="button" class="node-more-trigger" title="Node menu (or right-click)">⋯</button>
            </div>
          </div>
          ${startTriggerBadgeHtml}
        </div>
        ${isInlineEditing ? '' : buildInlineParamsHtml(node, schema, isGhost)}
        <div class="node-ports">
          <div class="port-col in">
            ${ports.execInputs.map((p) => {
              const conn = connectedIn.has(`${node.id}::${p.id}`) ? ' is-connected' : '';
              const ctxCls = isActiveCtxPort(node.id, p.id, 'in') ? ' is-ctx-target' : '';
              return `<div class="port-row" data-dir="in" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"><span class="port-dot${conn}${ctxCls}" data-dir="in" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span><span class="port-label">${escapeHtml(p.label)}</span></div>`;
            }).join('')}
          </div>
          <div class="port-col out">
            ${ports.execOutputs.map((p) => {
              const conn = connectedOut.has(`${node.id}::${p.id}`) ? ' is-connected' : '';
              const ctxCls = isActiveCtxPort(node.id, p.id, 'out') ? ' is-ctx-target' : '';
              return `<div class="port-row ${portClass(p.id)}" data-dir="out" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"><span class="port-label">${escapeHtml(p.label)}</span><span class="port-dot${conn}${ctxCls}" data-dir="out" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span></div>`;
            }).join('')}
          </div>
        </div>
      `;

      if (isInlineEditing) {
        card.insertBefore(buildInlineQuickEditor(node, schema), card.querySelector('.node-ports'));
      }

      const editBtn = card.querySelector('.node-settings-trigger');
      editBtn.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      editBtn.addEventListener('click', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        state.inlineEditNodeId = isInlineEditing ? null : node.id;
        selectNode(node.id, true);
        renderCanvas();
      });

      const moreBtn = card.querySelector('.node-more-trigger');
      moreBtn.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      moreBtn.addEventListener('click', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        const r = moreBtn.getBoundingClientRect();
        if (state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1) {
          openMultiSelectionContextMenu(r.right, r.bottom + 4);
        } else {
          selectNode(node.id, !els.inspectorDrawer.classList.contains('closed'));
          openNodeContextMenu(r.right, r.bottom + 4, node.id);
        }
      });

      card.addEventListener('contextmenu', (e) => {
        const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
        const tag = (targetEl && targetEl.tagName) || '';
        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
          e.stopPropagation();
          return;
        }
        e.preventDefault();
        e.stopPropagation();

        const portEl = targetEl && targetEl.closest ? targetEl.closest('.port-dot, .port-row') : null;
        if (portEl && portEl.dataset.dir && portEl.dataset.node && portEl.dataset.port) {
          openPortContextMenu(e.clientX, e.clientY, {
            nodeId: portEl.dataset.node,
            portId: portEl.dataset.port,
            dir: portEl.dataset.dir
          });
          return;
        }

        if (state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1) {
          openMultiSelectionContextMenu(e.clientX, e.clientY);
        } else {
          selectNode(node.id, !els.inspectorDrawer.classList.contains('closed'));
          openNodeContextMenu(e.clientX, e.clientY, node.id);
        }
      });

      card.querySelectorAll('.node-param-row').forEach((row) => {
        row.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        row.addEventListener('click', (e) => {
          if (isHandModeActive()) return;
          e.stopPropagation();
          state.inspectorTab = 'params';
          state.focusParamKey = row.dataset.paramKey || null;
          selectNode(node.id, true);
        });
      });

      card.querySelector('.node-head').addEventListener('dblclick', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        selectNode(node.id, true);
        openStudioModal(node.id);
      });

      card.addEventListener('pointerdown', (e) => {
        if (e.button === 1) return; // Bubble to stageContainer for middle-mouse pan
        if (e.button !== 0) return;
        if (isHandModeActive()) return; // Bubble to stageContainer for Space/Hand pan
        if (e.target.closest('.port-dot') || e.target.closest('.node-settings-trigger') || e.target.closest('.node-more-trigger') || e.target.closest('.node-inline-editor')) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        closeQuickNodePicker();
        selectEdge(null);

        if (e.shiftKey || e.ctrlKey || e.metaKey) {
          toggleNodeSelection(node.id);
          return;
        }

        const inMulti = state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1;
        if (!inMulti) {
          selectNode(node.id, true);
        }

        const dragIds = inMulti ? Array.from(state.selectedNodeIds) : [node.id];
        const items = [];
        for (const id of dragIds) {
          const targetNode = store.getNode(id);
          const cardEl = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(id)}"]`);
          if (targetNode && cardEl) {
            items.push({
              nodeId: id,
              cardEl,
              origX: targetNode.position.x,
              origY: targetNode.position.y
            });
          }
        }

        flushCoalescedTextEdit();
        state.draggingNodes = {
          pointerId: e.pointerId,
          leaderId: node.id,
          leaderOrigX: node.position.x,
          leaderOrigY: node.position.y,
          startClientX: e.clientX,
          startClientY: e.clientY,
          moved: false,
          collapseTargetId: inMulti ? node.id : null,
          items
        };
        captureStagePointer(e.pointerId);
      });

      card.querySelectorAll('.port-dot').forEach((dot) => {
        dot.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          if (e.button !== 0) return;
          e.stopPropagation();
          closeContextMenu();
          closeAlignMenu();
          state.connectingFrom = {
            pointerId: e.pointerId,
            dir: dot.dataset.dir,
            nodeId: dot.dataset.node,
            port: dot.dataset.port
          };
          captureStagePointer(e.pointerId);
        });
      });

      els.nodeLayer.appendChild(card);
    }
    invalidateDragGeometryCache();
    renderEdges();
    renderSelectionBar();
    patchCanvasValidationBadges();
  }

  let edgeRenderRaf = 0;
  let minimapRenderRaf = 0;
  let draftWireRaf = 0;

  function cancelPendingEdgeUpdates() {
    if (edgeRenderRaf) {
      cancelAnimationFrame(edgeRenderRaf);
      edgeRenderRaf = 0;
    }
    if (draftWireRaf) {
      cancelAnimationFrame(draftWireRaf);
      draftWireRaf = 0;
    }
  }

  function scheduleRenderEdges() {
    if (edgeRenderRaf) return;
    edgeRenderRaf = requestAnimationFrame(() => {
      edgeRenderRaf = 0;
      renderEdges();
    });
  }

  function scheduleRenderMinimap() {
    if (minimapRenderRaf) return;
    minimapRenderRaf = requestAnimationFrame(() => {
      minimapRenderRaf = 0;
      renderMinimap();
    });
  }

  function scheduleDraftWireUpdate() {
    if (draftWireRaf) return;
    draftWireRaf = requestAnimationFrame(() => {
      draftWireRaf = 0;
      updateDraftWireOnly();
    });
  }

  function invalidateDragGeometryCache() {
    state.dragGeometryCache = null;
  }

  function captureDragGeometryCache() {
    const wf = store.workflow;
    if (!wf) {
      state.dragGeometryCache = null;
      return;
    }
    const stageRect = els.canvasStage.getBoundingClientRect();
    const zoom = state.zoom || 1;
    const nodes = new Map();
    for (const node of wf.nodes) {
      const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
      const w = card && card.offsetWidth > 0 ? card.offsetWidth : (node.type === 'core.start' ? 210 : 284);
      const h = card && card.offsetHeight > 0 ? card.offsetHeight : (node.type === 'core.start' ? 128 : 225);
      const ports = new Map();
      if (card) {
        card.querySelectorAll('.port-dot').forEach((dot) => {
          const dotRect = dot.getBoundingClientRect();
          const key = `${dot.dataset.dir}:${dot.dataset.port}`;
          ports.set(key, {
            dx: (dotRect.left + dotRect.width / 2 - stageRect.left) / zoom - node.position.x,
            dy: (dotRect.top + dotRect.height / 2 - stageRect.top) / zoom - node.position.y
          });
        });
      }
      nodes.set(node.id, { w, h, ports });
    }
    state.dragGeometryCache = nodes;
  }

  function resolveEdgePalette() {
    const style = getComputedStyle(document.documentElement);
    return {
      body: style.getPropertyValue('--edge-body').trim() || '#8b5cf6',
      done: style.getPropertyValue('--edge-done').trim() || '#14b8a6',
      true: style.getPropertyValue('--edge-true').trim() || '#10b981',
      false: style.getPropertyValue('--edge-false').trim() || '#f59e0b',
      error: style.getPropertyValue('--edge-error').trim() || '#f43f5e',
      loop: style.getPropertyValue('--edge-loop').trim() || '#a78bfa',
      default: style.getPropertyValue('--edge-default').trim() || '#526285'
    };
  }

  function getPortCenter(nodeId, portId, dir, cachedStageRect = null) {
    if (state.dragGeometryCache) {
      const cachedNode = state.dragGeometryCache.get(nodeId);
      const node = store.getNode(nodeId);
      const off = cachedNode && cachedNode.ports.get(`${dir}:${portId}`);
      if (node && off) {
        return { x: node.position.x + off.dx, y: node.position.y + off.dy };
      }
    }
    const dot = els.nodeLayer.querySelector(`.port-dot[data-node="${cssEscape(nodeId)}"][data-port="${cssEscape(portId)}"][data-dir="${cssEscape(dir)}"]`);
    if (!dot) return null;
    const stageRect = cachedStageRect || els.canvasStage.getBoundingClientRect();
    const dotRect = dot.getBoundingClientRect();
    return {
      x: (dotRect.left + dotRect.width / 2 - stageRect.left) / state.zoom,
      y: (dotRect.top + dotRect.height / 2 - stageRect.top) / state.zoom
    };
  }

  function getNodeDimensions(node) {
    if (state.dragGeometryCache) {
      const cached = state.dragGeometryCache.get(node.id);
      if (cached) return { w: cached.w, h: cached.h };
    }
    const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
    return {
      w: card && card.offsetWidth > 0 ? card.offsetWidth : (node.type === 'core.start' ? 210 : 284),
      h: card && card.offsetHeight > 0 ? card.offsetHeight : (node.type === 'core.start' ? 128 : 225)
    };
  }

  function ensureArrowDefs(svgEl, ns) {
    const defs = document.createElementNS(ns, 'defs');
    svgEl.appendChild(defs);
    return defs;
  }

  function getOrCreateArrowMarker(defs, ns, color, layerKey) {
    const safeId = `arr-${layerKey}-${color.replace(/[^a-zA-Z0-9]/g, '')}`;
    if (!defs.querySelector(`#${safeId}`)) {
      const m = document.createElementNS(ns, 'marker');
      m.setAttribute('id', safeId);
      m.setAttribute('viewBox', '0 0 10 10');
      m.setAttribute('refX', '8.6');
      m.setAttribute('refY', '5');
      m.setAttribute('markerWidth', '6.8');
      m.setAttribute('markerHeight', '6.8');
      m.setAttribute('orient', 'auto-start-reverse');
      const p = document.createElementNS(ns, 'path');
      p.setAttribute('d', 'M 1 1.4 L 9.2 5 L 1 8.6 z');
      p.setAttribute('fill', color);
      m.appendChild(p);
      defs.appendChild(m);
    }
    return `url(#${safeId})`;
  }

  function shouldRenderEdgeInOverlay(ed, isLoopBack) {
    if (ed.aboveNodes === false) return false;
    if (isEdgePinnedAbove(ed, isLoopBack, state.settings.floatLoopEdgesAboveNodes)) return true;
    const activeEdgeId = state.run && state.run.lastEdgeId;
    return state.selectedEdgeId === ed.id || (Boolean(activeEdgeId) && activeEdgeId === ed.id);
  }

  function clearDraftWire() {
    const existing = els.edgeOverlayLayer.querySelector('.edge-draft');
    if (existing) existing.remove();
  }

  function updateDraftWireOnly() {
    const wf = store.workflow;
    const c = state.connectingFrom;
    if (!wf || !c) {
      clearDraftWire();
      return;
    }
    const stageRect = els.canvasStage.getBoundingClientRect();
    const start = getPortCenter(c.nodeId, c.port, c.dir, stageRect);
    if (!start) {
      clearDraftWire();
      return;
    }
    const backEdgeIds = computeBackEdgeIds(wf);
    const a = c.dir === 'out' ? start : state.mouseCanvas;
    const b = c.dir === 'out' ? state.mouseCanvas : start;
    const { d } = computeEdgeGeometry(a, b, null, wf, {
      backEdgeIds,
      defaultEdgeStyle: state.settings.defaultEdgeStyle,
      measureFn: getNodeDimensions
    });
    let draft = els.edgeOverlayLayer.querySelector('.edge-draft');
    if (!draft) {
      draft = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      draft.setAttribute('class', 'edge-draft');
      els.edgeOverlayLayer.appendChild(draft);
    }
    draft.setAttribute('d', d);
  }

  function renderEdges() {
    els.edgeLayer.innerHTML = '';
    els.edgeOverlayLayer.innerHTML = '';
    const wf = store.workflow;
    if (!wf) return;

    const ns = 'http://www.w3.org/2000/svg';
    const baseDefs = ensureArrowDefs(els.edgeLayer, ns);
    const overDefs = ensureArrowDefs(els.edgeOverlayLayer, ns);
    const backEdgeIds = computeBackEdgeIds(wf);
    const activeEdgeId = state.run && state.run.lastEdgeId;
    const multiSelected = state.selectedNodeIds.size > 1;
    const stageRect = state.dragGeometryCache ? null : els.canvasStage.getBoundingClientRect();
    const edgePalette = resolveEdgePalette();

    for (const ed of wf.edges) {
      const a = getPortCenter(ed.fromNode, ed.fromPort, 'out', stageRect);
      const b = getPortCenter(ed.toNode, ed.toPort, 'in', stageRect);
      if (!a || !b) continue;

      const geom = computeEdgeGeometry(a, b, ed, wf, {
        backEdgeIds,
        defaultEdgeStyle: state.settings.defaultEdgeStyle,
        measureFn: getNodeDimensions
      });
      const floating = shouldRenderEdgeInOverlay(ed, geom.isLoopBack);
      const targetLayer = floating ? els.edgeOverlayLayer : els.edgeLayer;
      const targetDefs = floating ? overDefs : baseDefs;
      const layerKey = floating ? 'over' : 'base';

      const color = ed.color || defaultPortColor(ed.fromPort, geom.isLoopBack, edgePalette);
      const isSelected = state.selectedEdgeId === ed.id;
      const isBendEdit = state.bendEditEdgeId === ed.id;
      const isPickerTarget = Boolean(state.quickPicker && state.quickPicker.edgeId === ed.id);
      const isActive = Boolean(activeEdgeId) && activeEdgeId === ed.id;
      const isInSelection = multiSelected && state.selectedNodeIds.has(ed.fromNode) && state.selectedNodeIds.has(ed.toNode);

      const g = document.createElementNS(ns, 'g');
      g.setAttribute(
        'class',
        `edge-group ${portClass(ed.fromPort)}${geom.isLoopBack ? ' is-loop' : ''}${isSelected ? ' is-selected' : ''}${isBendEdit ? ' is-bend-edit' : ''}${isPickerTarget ? ' is-picker-target' : ''}${isInSelection ? ' is-in-selection' : ''}${isActive ? ' active-edge' : ''}`
      );
      g.style.setProperty('--edge-color', color);
      g.dataset.edgeId = ed.id;
      g.dataset.fromNode = ed.fromNode;
      g.dataset.toNode = ed.toNode;

      const openCtxForEdge = (e) => {
        e.preventDefault();
        e.stopPropagation();
        selectEdge(ed.id);
        const rect = els.canvasStage.getBoundingClientRect();
        openEdgeContextMenu(e.clientX, e.clientY, ed.id, {
          x: (e.clientX - rect.left) / state.zoom,
          y: (e.clientY - rect.top) / state.zoom
        });
      };

      if (floating) {
        const casing = document.createElementNS(ns, 'path');
        casing.setAttribute('d', geom.d);
        casing.setAttribute('class', 'edge-casing');
        g.appendChild(casing);
      }

      const hit = document.createElementNS(ns, 'path');
      hit.setAttribute('d', geom.d);
      hit.setAttribute('class', 'edge-hit');

      const path = document.createElementNS(ns, 'path');
      path.setAttribute('d', geom.d);
      path.setAttribute('class', 'edge-path');
      path.dataset.edgeId = ed.id;
      if (state.settings.showEdgeArrows) {
        path.setAttribute('marker-end', getOrCreateArrowMarker(targetDefs, ns, isActive ? '#818cf8' : color, layerKey));
      }

      g.appendChild(hit);
      g.appendChild(path);

      const labelText = ed.label || (geom.isLoopBack ? '↺ Loop' : '');
      if (labelText) {
        const lg = document.createElementNS(ns, 'g');
        lg.setAttribute('class', 'edge-label-g');
        lg.setAttribute('transform', `translate(${geom.hx}, ${geom.hy - 16})`);
        const inner = document.createElementNS(ns, 'g');
        inner.setAttribute('class', 'edge-label-inner');
        const w = Math.max(54, labelText.length * 6.8 + 18);
        const rect = document.createElementNS(ns, 'rect');
        rect.setAttribute('class', 'edge-label-bg');
        rect.setAttribute('x', String(-w / 2));
        rect.setAttribute('y', '-10');
        rect.setAttribute('width', String(w));
        rect.setAttribute('height', '20');
        const txt = document.createElementNS(ns, 'text');
        txt.setAttribute('class', 'edge-label-text');
        txt.textContent = labelText;
        inner.appendChild(rect);
        inner.appendChild(txt);
        lg.appendChild(inner);
        lg.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        lg.addEventListener('click', (e) => {
          if (isHandModeActive()) return;
          e.stopPropagation();
          selectEdge(ed.id);
        });
        lg.addEventListener('contextmenu', openCtxForEdge);
        g.appendChild(lg);
      }

      if (isBendEdit) {
        const bendG = document.createElementNS(ns, 'g');
        bendG.setAttribute('class', 'edge-bend-handle');
        bendG.setAttribute('transform', `translate(${geom.hx}, ${geom.hy})`);
        const diamond = document.createElementNS(ns, 'rect');
        diamond.setAttribute('x', '-6.5');
        diamond.setAttribute('y', '-6.5');
        diamond.setAttribute('width', '13');
        diamond.setAttribute('height', '13');
        diamond.setAttribute('rx', '2.5');
        diamond.setAttribute('transform', 'rotate(45)');
        diamond.setAttribute('class', 'edge-bend-diamond');
        const innerC = document.createElementNS(ns, 'circle');
        innerC.setAttribute('r', '2.4');
        innerC.setAttribute('class', 'edge-bend-inner');
        bendG.appendChild(diamond);
        bendG.appendChild(innerC);
        bendG.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          if (e.button !== 0) return;
          e.stopPropagation();
          closeContextMenu();
          closeAlignMenu();
          closeQuickNodePicker();
          selectEdge(ed.id);
          flushCoalescedTextEdit();
          state.draggingEdgeBend = { pointerId: e.pointerId, edgeId: ed.id };
          captureStagePointer(e.pointerId);
        });
        bendG.addEventListener('contextmenu', openCtxForEdge);
        g.appendChild(bendG);
      } else {
        const pillG = document.createElementNS(ns, 'g');
        pillG.setAttribute('class', 'edge-action-pill');
        pillG.setAttribute('transform', `translate(${geom.hx}, ${geom.hy})`);

        // Transparent hover bridge keeps :hover stable between wire, '+', and 'x'
        const bridge = document.createElementNS(ns, 'rect');
        bridge.setAttribute('x', '-28');
        bridge.setAttribute('y', '-16');
        bridge.setAttribute('width', '56');
        bridge.setAttribute('height', '32');
        bridge.setAttribute('rx', '14');
        bridge.setAttribute('class', 'edge-pill-bridge');
        bridge.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        bridge.addEventListener('contextmenu', openCtxForEdge);
        pillG.appendChild(bridge);

        const insertG = document.createElementNS(ns, 'g');
        insertG.setAttribute('class', 'edge-insert-g');
        insertG.setAttribute('transform', 'translate(-12, 0)');
        insertG.setAttribute('role', 'button');
        insertG.setAttribute('tabindex', '0');
        insertG.setAttribute('aria-label', 'Insert node on wire');
        const insCirc = document.createElementNS(ns, 'circle');
        insCirc.setAttribute('r', '10');
        insCirc.setAttribute('class', 'edge-insert-circle');
        const insPlus = document.createElementNS(ns, 'path');
        insPlus.setAttribute('class', 'edge-insert-plus');
        insPlus.setAttribute('d', 'M 0 -4.2 L 0 4.2 M -4.2 0 L 4.2 0');
        insertG.appendChild(insCirc);
        insertG.appendChild(insPlus);
        insertG.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        const activateInsert = (e) => {
          if (isHandModeActive()) return;
          e.stopPropagation();
          const r = insertG.getBoundingClientRect();
          openWireInsertPicker(ed.id, r.left + r.width / 2, r.bottom + 8, { x: geom.hx, y: geom.hy });
        };
        insertG.addEventListener('click', activateInsert);
        insertG.addEventListener('keydown', (e) => {
          if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            activateInsert(e);
          }
        });
        insertG.addEventListener('contextmenu', openCtxForEdge);
        pillG.appendChild(insertG);

        const delG = document.createElementNS(ns, 'g');
        delG.setAttribute('class', 'edge-del-g');
        delG.setAttribute('transform', 'translate(12, 0)');
        delG.setAttribute('role', 'button');
        delG.setAttribute('tabindex', '0');
        delG.setAttribute('aria-label', 'Disconnect wire');
        const circ = document.createElementNS(ns, 'circle');
        circ.setAttribute('r', '10');
        circ.setAttribute('class', 'edge-del-circle');
        const cross = document.createElementNS(ns, 'path');
        cross.setAttribute('class', 'edge-del-cross');
        cross.setAttribute('d', 'M -3.4 -3.4 L 3.4 3.4 M 3.4 -3.4 L -3.4 3.4');
        delG.appendChild(circ);
        delG.appendChild(cross);
        delG.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        const activateDelete = (e) => {
          if (isHandModeActive()) return;
          e.stopPropagation();
          closeQuickNodePicker();
          if (store.deleteEdge(ed.id)) {
            if (state.selectedEdgeId === ed.id) selectEdge(null);
            renderCanvas();
            showToast('Disconnected wire');
          }
        };
        delG.addEventListener('click', activateDelete);
        delG.addEventListener('keydown', (e) => {
          if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            activateDelete(e);
          }
        });
        delG.addEventListener('contextmenu', openCtxForEdge);
        pillG.appendChild(delG);

        g.appendChild(pillG);
      }

      hit.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        if (e.button !== 0) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        closeQuickNodePicker();
        state.pendingEdgeHitDrag = {
          pointerId: e.pointerId,
          edgeId: ed.id,
          startClientX: e.clientX,
          startClientY: e.clientY
        };
        captureStagePointer(e.pointerId);
      });
      hit.addEventListener('contextmenu', openCtxForEdge);

      targetLayer.appendChild(g);
    }

    if (state.connectingFrom) {
      updateDraftWireOnly();
    }
  }

  // =============================================================================
  // 7. Edge Customizer Bar
  // =============================================================================

  function positionFloatingTopBar(bar) {
    if (!bar || bar.classList.contains('hidden')) return;
    const stageRect = els.stageContainer.getBoundingClientRect();
    if (stageRect.width <= 0) return;

    const barRect = bar.getBoundingClientRect();
    const leftPanelEdge = state.consoleOpen
      ? 386
      : (!els.leftDock.classList.contains('collapsed') ? 326 : 14);
    const reopenRight = (!state.consoleOpen && els.leftDock.classList.contains('collapsed'))
      ? (els.dockReopenBar.getBoundingClientRect().width + 26)
      : leftPanelEdge;
    const rightPanelEdge = els.inspectorDrawer.classList.contains('closed') ? 14 : 402;

    const availWithTopRow = stageRect.width - Math.max(leftPanelEdge, reopenRight) - rightPanelEdge;
    const availWithoutReopen = stageRect.width - leftPanelEdge - rightPanelEdge;

    let leftMin = leftPanelEdge;
    let topPx = 14;
    if (barRect.width <= availWithTopRow) {
      leftMin = Math.max(leftPanelEdge, reopenRight);
      topPx = 14;
    } else if (!state.consoleOpen && els.leftDock.classList.contains('collapsed') && barRect.width <= availWithoutReopen) {
      leftMin = 14;
      topPx = 58;
    }

    const rightMax = stageRect.width - rightPanelEdge;
    const availW = Math.max(120, rightMax - leftMin);
    const centerX = leftMin + availW / 2;
    const clampedCenter = Math.max(leftMin + barRect.width / 2, Math.min(rightMax - barRect.width / 2, centerX));
    bar.style.left = `${Math.round(clampedCenter)}px`;
    bar.style.top = `${topPx}px`;
  }

  function positionEdgeCustomizer() {
    positionFloatingTopBar(els.edgeCustomizer);
    positionFloatingTopBar(els.selectionBar);
  }

  function closeAlignMenu() {
    if (els.selAlignMenu) els.selAlignMenu.classList.add('hidden');
    if (els.btnSelAlign) els.btnSelAlign.setAttribute('aria-expanded', 'false');
  }

  function renderSelectionBar() {
    const wf = store.workflow;
    const count = state.selectedNodeIds.size;
    if (!wf || count <= 1 || state.selectedEdgeId) {
      els.selectionBar.classList.add('hidden');
      closeAlignMenu();
      return;
    }

    els.selBarCount.textContent = `${count} selected`;
    const hasNonStart = Array.from(state.selectedNodeIds).some((id) => {
      const n = store.getNode(id);
      return n && n.type !== 'core.start';
    });
    const hasIncidentEdges = wf.edges.some((e) => state.selectedNodeIds.has(e.fromNode) || state.selectedNodeIds.has(e.toNode));
    const muteTarget = computeToggleMuteTarget(wf, state.selectedNodeIds);
    els.btnSelCopy.disabled = !hasNonStart;
    els.btnSelDup.disabled = !hasNonStart;
    els.btnSelDelete.disabled = !hasNonStart;
    els.btnSelDisconnect.disabled = !hasIncidentEdges;
    if (els.btnSelMute) {
      els.btnSelMute.disabled = muteTarget.eligibleIds.length === 0;
      els.btnSelMute.textContent = muteTarget.nextDisabled ? 'Mute' : 'Unmute';
    }
    if (els.btnSelExtract) {
      const extractCheck = canOfferExtractSubWorkflow(wf, state.selectedNodeIds);
      els.btnSelExtract.disabled = !extractCheck.ok;
      els.btnSelExtract.title = extractCheck.ok
        ? 'Extract selected nodes into a reusable sub-workflow'
        : extractCheck.reason;
    }

    els.selAlignMenu.querySelectorAll('[data-align-mode]').forEach((btn) => {
      const mode = btn.dataset.alignMode;
      btn.disabled = (mode === 'distributeH' || mode === 'distributeV') ? count < 3 : count < 2;
    });

    els.selectionBar.classList.remove('hidden');
    positionFloatingTopBar(els.selectionBar);
  }

  function selectEdge(edgeId) {
    state.selectedEdgeId = edgeId;
    if (!edgeId || state.bendEditEdgeId !== edgeId) {
      state.bendEditEdgeId = null;
    }
    if (edgeId) setSelectedNodes([], { openDrawer: false });
    renderEdgeCustomizer();
    renderSelectionBar();
    renderEdges();
  }

  function toggleEdgeBendEdit(edgeId) {
    const ed = edgeId && store.getEdge(edgeId);
    if (!ed) return;
    closeQuickNodePicker();
    if (state.selectedEdgeId !== edgeId) {
      state.selectedEdgeId = edgeId;
      setSelectedNodes([], { openDrawer: false });
    }
    state.bendEditEdgeId = state.bendEditEdgeId === edgeId ? null : edgeId;
    renderEdgeCustomizer();
    renderEdges();
  }

  function renderEdgeCustomizer() {
    const ed = state.selectedEdgeId && store.getEdge(state.selectedEdgeId);
    if (!ed) {
      state.bendEditEdgeId = null;
      els.edgeCustomizer.classList.add('hidden');
      return;
    }
    els.selectionBar.classList.add('hidden');
    closeAlignMenu();
    els.edgeCustomizer.classList.remove('hidden');

    const backEdgeIds = computeBackEdgeIds(store.workflow);
    const isLoop = backEdgeIds.has(ed.id);
    const effectiveStyle = (ed.routing && ed.routing !== 'auto') ? ed.routing : state.settings.defaultEdgeStyle;
    const effectiveLoopSide = ed.loopSide === 'bottom' ? 'bottom' : 'top';
    const pinnedAbove = isEdgePinnedAbove(ed, isLoop, state.settings.floatLoopEdgesAboveNodes);
    const isBendEditing = state.bendEditEdgeId === ed.id;
    const hasBend = Boolean(ed.bend);

    els.edgeStyleTabs.querySelectorAll('[data-edge-style]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.edgeStyle === effectiveStyle);
    });
    els.edgeLoopSideTabs.classList.toggle('hidden', !isLoop);
    els.edgeLoopSideTabs.querySelectorAll('[data-loop-side]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.loopSide === effectiveLoopSide);
    });

    els.btnEdgeAbove.className = pinnedAbove ? 'btn btn-primary btn-xs' : 'btn btn-ghost btn-xs';
    els.btnEdgeBend.className = `${isBendEditing ? 'btn btn-primary btn-xs' : 'btn btn-ghost btn-xs'}${hasBend ? ' has-bend' : ''}`;
    els.btnEdgeBend.setAttribute('aria-pressed', String(isBendEditing));
    els.btnEdgeReset.disabled = !hasBend;

    els.edgeColorSwatches.innerHTML = '';
    for (const sw of EDGE_COLOR_PALETTE) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `color-swatch${(ed.color || '') === sw.id ? ' active' : ''}`;
      btn.style.background = sw.swatch;
      btn.title = sw.label;
      btn.addEventListener('click', () => {
        store.updateEdge(ed.id, { color: sw.id || null });
        renderEdgeCustomizer();
        renderEdges();
      });
      els.edgeColorSwatches.appendChild(btn);
    }
    positionEdgeCustomizer();
  }

  function openEdgeLabelDialog(edgeId) {
    const ed = store.getEdge(edgeId);
    if (!ed) return;
    openDialog({
      title: 'Customize Wire Label',
      confirmLabel: 'Save Label',
      bodyHtml: `<div><label class="field-label" style="display:block;margin-bottom:5px;">Label Text (leave blank to clear)</label><input id="d-elabel" class="input" value="${escapeHtml(ed.label || '')}" placeholder="e.g. Next Iteration, Retry Path" /></div>`,
      onSubmit: (root) => {
        const val = root.querySelector('#d-elabel').value.trim();
        store.updateEdge(edgeId, { label: val || null });
        renderEdges();
        showToast(val ? `Wire labeled "${val}"` : 'Cleared wire label');
      }
    });
  }

  // =============================================================================
  // 7b. Shared Quick Node Picker Popover (Wire '+' Insert & Port Actions)
  // =============================================================================

  return {
    addAnnotationAt,
    renderAnnotations,
    syncMinimapVisibility,
    toggleMinimap,
    renderMinimap,
    panFromMinimapClientPoint,
    hasNodeBreakpoint,
    getEffectivePin,
    updateNodeCardInPlace,
    renderCanvas,
    cancelPendingEdgeUpdates,
    scheduleRenderEdges,
    scheduleRenderMinimap,
    scheduleDraftWireUpdate,
    invalidateDragGeometryCache,
    captureDragGeometryCache,
    resolveEdgePalette,
    getNodeDimensions,
    clearDraftWire,
    renderEdges,
    positionEdgeCustomizer,
    closeAlignMenu,
    renderSelectionBar,
    selectEdge,
    toggleEdgeBendEdit,
    renderEdgeCustomizer,
    openEdgeLabelDialog
  };
}
