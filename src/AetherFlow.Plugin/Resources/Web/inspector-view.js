import {
  COMPLETION_PRESETS,
  DEFAULT_COMPLETION_CONFIG,
  escapeRegexPattern,
  formatEvalPreview,
  getExpressionCompletions,
  getLowSettleHint,
  isParameterVisible,
  normalizeItemId,
  parseConfigValue,
  resolveCompletionPresetExpression,
  upsertLocalePattern
} from './graph-store.js';
import {
  GAME_STATE_GROUPS,
  matchesGameStateQuery
} from './node-catalog.js';
import {
  cssEscape,
  escapeHtml,
  formatExtensionValue,
  hexToRgba
} from './studio-helpers.js';

export function createInspectorView(ctx) {
  const {
    $,
    addLocalLog,
    copyText,
    els,
    flushCoalescedTextEdit,
    getEffectivePin,
    getSingleSelectedNodeId,
    hasNodeBreakpoint,
    insertIntoActiveInput,
    isEditableElement,
    openLivePickerModal,
    openSubWorkflowWithBreadcrumb,
    rpc,
    saveCollapsedGameStateGroups,
    setPinnedWatchedItem,
    showToast,
    startRun,
    state,
    store,
    t,
    testSingleNode,
    toggleBreakpoint,
    toggleMuteSelectedNodes,
    updateNodeCardInPlace,
    updateNodeTextCoalesced,
    wireWorkflowPickerControl
  } = ctx;

  let gameStateDom = null;

  function ensureGameStateDom(list) {
    if (gameStateDom && gameStateDom.list === list) return gameStateDom;

    list.innerHTML = '';

    const groups = new Map();
    const metricVals = new Map();
    const metricRows = new Map();
    const flagBtns = new Map();
    let addonHeading = null;
    let addonWrap = null;
    let addonEmpty = null;
    let condHeading = null;
    let condWrap = null;
    let condEmpty = null;
    let extWrap = null;
    let extEmpty = null;
    let watchedInvPinBar = null;
    let watchedInvSearchInput = null;
    let watchedInvSearchResults = null;
    let watchedInvHeading = null;
    let watchedInvWrap = null;
    let watchedInvEmpty = null;
    let watchedInvHelperHeading = null;

    for (const grpDef of GAME_STATE_GROUPS) {
      const section = document.createElement('section');
      section.className = 'gs-group';
      section.dataset.gsGroup = grpDef.id;

      const head = document.createElement('button');
      head.type = 'button';
      head.className = 'gs-group-head';
      head.setAttribute('aria-expanded', state.collapsedGameStateGroups.has(grpDef.id) ? 'false' : 'true');
      head.innerHTML = `
        <span class="gs-group-head-left">
          <span class="gs-group-chevron" aria-hidden="true">▾</span>
          <span>${escapeHtml(grpDef.title)}</span>
        </span>
        <span class="gs-group-count tabular">0</span>
      `;
      const countEl = head.querySelector('.gs-group-count');

      const body = document.createElement('div');
      body.className = 'gs-group-body';

      head.addEventListener('click', () => {
        if (state.collapsedGameStateGroups.has(grpDef.id)) {
          state.collapsedGameStateGroups.delete(grpDef.id);
        } else {
          state.collapsedGameStateGroups.add(grpDef.id);
        }
        saveCollapsedGameStateGroups(state.collapsedGameStateGroups);
        syncGameStateGroupCollapse(section, head, grpDef.id);
      });

      section.appendChild(head);
      section.appendChild(body);
      syncGameStateGroupCollapse(section, head, grpDef.id);

      if (grpDef.hasWatchedInventory) {
        watchedInvPinBar = document.createElement('div');
        watchedInvPinBar.className = 'gs-inv-pin-bar';

        watchedInvSearchInput = document.createElement('input');
        watchedInvSearchInput.type = 'text';
        watchedInvSearchInput.className = 'gs-inv-pin-input';
        watchedInvSearchInput.placeholder = '+ Pin item by name or ID...';
        watchedInvSearchInput.autocomplete = 'off';

        const pinBtn = document.createElement('button');
        pinBtn.type = 'button';
        pinBtn.className = 'gs-inv-pin-btn';
        pinBtn.textContent = '+ Pin';

        watchedInvSearchResults = document.createElement('div');
        watchedInvSearchResults.className = 'gs-inv-search-results hidden';

        let lastSearchEntries = [];

        const renderSearchResults = (entries) => {
          lastSearchEntries = Array.isArray(entries) ? entries : [];
          watchedInvSearchResults.innerHTML = '';
          if (lastSearchEntries.length === 0) {
            watchedInvSearchResults.classList.add('hidden');
            return;
          }
          const pinnedSet = new Set(state.settings.watchedItemIds || []);
          for (const entry of lastSearchEntries) {
            const rowBtn = document.createElement('button');
            rowBtn.type = 'button';
            rowBtn.className = 'gs-inv-search-row';
            const alreadyPinned = pinnedSet.has(entry.itemId);
            rowBtn.innerHTML = `
              <span class="gs-inv-search-name">${escapeHtml(entry.name || `Item #${entry.itemId}`)}</span>
              <span class="gs-inv-search-meta">#${entry.itemId}${entry.canBeHq ? ' · HQ' : ''}${alreadyPinned ? ' · Pinned' : ''}</span>
            `;
            rowBtn.addEventListener('click', async () => {
              const ok = await setPinnedWatchedItem(entry.itemId, true);
              if (ok) {
                watchedInvSearchInput.value = '';
                lastSearchEntries = [];
                watchedInvSearchResults.classList.add('hidden');
                watchedInvSearchResults.innerHTML = '';
              }
            });
            watchedInvSearchResults.appendChild(rowBtn);
          }
          watchedInvSearchResults.classList.remove('hidden');
        };

        const submitPinInput = async () => {
          const raw = watchedInvSearchInput.value.trim();
          if (!raw) return;
          const parsedId = normalizeItemId(raw);
          const targetId = parsedId > 0 ? parsedId : (lastSearchEntries[0] ? lastSearchEntries[0].itemId : 0);
          if (targetId === 0) {
            showToast('Pick a matching item or enter a numeric Item ID.');
            return;
          }
          const ok = await setPinnedWatchedItem(targetId, true);
          if (ok) {
            watchedInvSearchInput.value = '';
            lastSearchEntries = [];
            watchedInvSearchResults.classList.add('hidden');
            watchedInvSearchResults.innerHTML = '';
          }
        };

        watchedInvSearchInput.addEventListener('input', () => {
          const q = watchedInvSearchInput.value.trim();
          if (state.invSearchTimer) {
            clearTimeout(state.invSearchTimer);
            state.invSearchTimer = null;
          }
          if (!q || !state.connected) {
            renderSearchResults([]);
            return;
          }
          const reqSeq = ++state.invSearchSeq;
          state.invSearchTimer = setTimeout(async () => {
            state.invSearchTimer = null;
            try {
              const results = await rpc('game.searchItems', { query: q, limit: 10 });
              if (reqSeq !== state.invSearchSeq) return;
              renderSearchResults(results);
            } catch {
              if (reqSeq === state.invSearchSeq) renderSearchResults([]);
            }
          }, 150);
        });

        watchedInvSearchInput.addEventListener('keydown', (ev) => {
          if (ev.key === 'Enter') {
            ev.preventDefault();
            submitPinInput();
          } else if (ev.key === 'Escape') {
            watchedInvSearchInput.value = '';
            renderSearchResults([]);
          }
        });

        pinBtn.addEventListener('click', submitPinInput);

        watchedInvPinBar.appendChild(watchedInvSearchInput);
        watchedInvPinBar.appendChild(pinBtn);

        watchedInvHeading = document.createElement('div');
        watchedInvHeading.className = 'gs-sub-heading';
        watchedInvHeading.textContent = 'Watched Items (0)';

        watchedInvWrap = document.createElement('div');
        watchedInvWrap.className = 'gs-inv-list';

        watchedInvEmpty = document.createElement('div');
        watchedInvEmpty.className = 'empty-note';
        watchedInvEmpty.textContent = 'No watched items yet. Open or run a workflow, or pin an item above.';
        watchedInvWrap.appendChild(watchedInvEmpty);

        watchedInvHelperHeading = document.createElement('div');
        watchedInvHelperHeading.className = 'gs-sub-heading';
        watchedInvHelperHeading.textContent = 'Inventory Expression Helpers';

        body.appendChild(watchedInvPinBar);
        body.appendChild(watchedInvSearchResults);
        body.appendChild(watchedInvHeading);
        body.appendChild(watchedInvWrap);
        body.appendChild(watchedInvHelperHeading);
      }

      const groupMetricEntries = [];
      for (const m of grpDef.metrics) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'gs-row';
        const copyPayload = m.copyTemplate ? `{{ ${m.expr} }}` : m.expr;
        btn.title = m.alias
          ? `Click to copy ${copyPayload} (Legacy alias: ${m.alias})`
          : `Click to copy ${copyPayload}`;
        btn.innerHTML = `
          <span class="gs-row-left">
            <span class="gs-row-label">${escapeHtml(m.label)}</span>
            <span class="gs-row-expr">${escapeHtml(m.expr)}</span>
          </span>
          <span class="gs-row-val tabular">${m.staticVal ? escapeHtml(m.staticVal) : ''}</span>
        `;
        const valEl = btn.querySelector('.gs-row-val');
        btn.addEventListener('click', () => copyText(copyPayload));
        body.appendChild(btn);
        metricVals.set(m.key, valEl);
        metricRows.set(m.key, btn);
        groupMetricEntries.push({ def: m, el: btn });
      }

      let flagGrid = null;
      const groupFlagEntries = [];
      if (grpDef.flags.length > 0) {
        flagGrid = document.createElement('div');
        flagGrid.className = 'gs-flags-grid';
        for (const f of grpDef.flags) {
          const b = document.createElement('button');
          b.type = 'button';
          b.className = f.tone ? `gs-flag-btn ${f.tone}` : 'gs-flag-btn';
          b.title = f.alias
            ? `Click to copy ${f.expr} (Legacy alias: ${f.alias})`
            : `Click to copy ${f.expr}`;
          b.innerHTML = `<span>${escapeHtml(f.label)}</span><span class="gs-flag-dot"></span>`;
          b.addEventListener('click', () => copyText(f.expr));
          flagGrid.appendChild(b);
          flagBtns.set(f.key, b);
          groupFlagEntries.push({ def: f, el: b });
        }
        body.appendChild(flagGrid);
      }

      if (grpDef.hasConditions) {
        condHeading = document.createElement('div');
        condHeading.className = 'gs-sub-heading';
        condHeading.textContent = 'Active Conditions (0)';
        condWrap = document.createElement('div');
        condWrap.className = 'gs-chip-wrap';
        condEmpty = document.createElement('div');
        condEmpty.className = 'empty-note';
        condEmpty.textContent = 'None';
        condWrap.appendChild(condEmpty);
        body.appendChild(condHeading);
        body.appendChild(condWrap);
      }

      if (grpDef.hasAddons) {
        addonHeading = document.createElement('div');
        addonHeading.className = 'gs-sub-heading';
        addonHeading.textContent = 'Visible UI Addons (0)';
        addonWrap = document.createElement('div');
        addonWrap.className = 'gs-chip-wrap';
        addonEmpty = document.createElement('div');
        addonEmpty.className = 'empty-note';
        addonEmpty.textContent = 'No tracked UI addons open.';
        addonWrap.appendChild(addonEmpty);
        body.appendChild(addonHeading);
        body.appendChild(addonWrap);
      }

      if (grpDef.hasExtensions) {
        extWrap = document.createElement('div');
        extWrap.className = 'gs-chip-wrap';
        extEmpty = document.createElement('div');
        extEmpty.className = 'empty-note';
        extEmpty.textContent = 'No extension state providers registered yet.';
        extWrap.appendChild(extEmpty);
        body.appendChild(extWrap);
      }

      list.appendChild(section);
      groups.set(grpDef.id, {
        def: grpDef,
        section,
        head,
        countEl,
        flagGrid,
        metrics: groupMetricEntries,
        flags: groupFlagEntries
      });
    }

    const noMatchEl = document.createElement('div');
    noMatchEl.className = 'empty-note hidden';
    noMatchEl.style.textAlign = 'center';
    noMatchEl.textContent = 'No game state metrics match your filter.';
    list.appendChild(noMatchEl);

    gameStateDom = {
      list,
      groups,
      metricVals,
      metricRows,
      flagBtns,
      addonHeading,
      addonWrap,
      addonEmpty,
      addonChips: new Map(),
      condHeading,
      condWrap,
      condEmpty,
      condChips: new Map(),
      extWrap,
      extEmpty,
      extChips: new Map(),
      watchedInvPinBar,
      watchedInvSearchInput,
      watchedInvSearchResults,
      watchedInvHeading,
      watchedInvWrap,
      watchedInvEmpty,
      watchedInvHelperHeading,
      watchedInvRows: new Map(),
      noMatchEl
    };
    return gameStateDom;
  }

  function syncGameStateGroupCollapse(section, head, groupId) {
    const forceOpen = Boolean(String(state.gameStateSearch || '').trim());
    const collapsed = !forceOpen && state.collapsedGameStateGroups.has(groupId);
    section.classList.toggle('is-collapsed', collapsed);
    head.setAttribute('aria-expanded', collapsed ? 'false' : 'true');
  }

  function reconcileChipList(wrap, chipMap, emptyEl, items, makeTitle, makeCopyText, makeLabel = null) {
    const uniqueItems = [];
    const seen = new Set();
    for (const raw of items) {
      const key = String(raw);
      if (!seen.has(key)) {
        seen.add(key);
        uniqueItems.push(key);
      }
    }

    for (const [key, el] of chipMap.entries()) {
      if (!seen.has(key)) {
        el.remove();
        chipMap.delete(key);
      }
    }

    if (uniqueItems.length === 0) {
      if (emptyEl.parentNode !== wrap) wrap.appendChild(emptyEl);
      return;
    }

    if (emptyEl.parentNode === wrap) emptyEl.remove();

    for (let i = 0; i < uniqueItems.length; i++) {
      const key = uniqueItems[i];
      let chip = chipMap.get(key);
      if (!chip) {
        chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'var-name-chip';
        chip.title = makeTitle(key);
        chip.addEventListener('click', () => copyText(makeCopyText(key)));
        chipMap.set(key, chip);
      }
      const labelText = makeLabel ? makeLabel(key) : key;
      if (chip.textContent !== labelText) chip.textContent = labelText;
      // Only move the node if its position actually changed so hovered chips never lose :hover.
      if (wrap.children[i] !== chip) {
        wrap.insertBefore(chip, wrap.children[i] || null);
      }
    }
  }

  function reconcileWatchedInventory(dom, filteredItems) {
    const wrap = dom.watchedInvWrap;
    const rowMap = dom.watchedInvRows;
    const emptyEl = dom.watchedInvEmpty;
    if (!wrap || !rowMap || !emptyEl) return;

    const keepKeys = new Set();
    for (const item of filteredItems) keepKeys.add(String(item.itemId));

    for (const [key, entry] of rowMap.entries()) {
      if (!keepKeys.has(key)) {
        entry.el.remove();
        rowMap.delete(key);
      }
    }

    if (filteredItems.length === 0) {
      if (emptyEl.parentNode !== wrap) wrap.appendChild(emptyEl);
      return;
    }

    if (emptyEl.parentNode === wrap) emptyEl.remove();

    for (let i = 0; i < filteredItems.length; i++) {
      const item = filteredItems[i];
      const key = String(item.itemId);
      let row = rowMap.get(key);
      if (!row) {
        const el = document.createElement('div');
        el.className = 'gs-inv-row';
        el.dataset.itemId = key;
        el.innerHTML = `
          <div class="gs-inv-row-top">
            <div class="gs-inv-title-wrap">
              <span class="gs-inv-name"></span>
              <span class="gs-inv-id tabular"></span>
            </div>
            <div class="gs-inv-badges">
              <span class="gs-inv-badge is-pinned hidden">Pinned</span>
              <span class="gs-inv-badge is-auto hidden">Auto</span>
              <button type="button" class="gs-inv-unpin-btn" title="Unpin item">×</button>
            </div>
          </div>
          <div class="gs-inv-row-bottom">
            <div class="gs-inv-pills tabular">
              <span class="gs-inv-pill is-total"></span>
              <span class="gs-inv-pill is-hq"></span>
              <span class="gs-inv-pill is-nq"></span>
            </div>
            <div class="gs-inv-actions">
              <button type="button" class="gs-inv-copy-btn gs-inv-copy-all">All</button>
              <button type="button" class="gs-inv-copy-btn gs-inv-copy-hq">HQ</button>
            </div>
          </div>
        `;

        const nameEl = el.querySelector('.gs-inv-name');
        const idEl = el.querySelector('.gs-inv-id');
        const pinnedBadge = el.querySelector('.gs-inv-badge.is-pinned');
        const autoBadge = el.querySelector('.gs-inv-badge.is-auto');
        const pinBtn = el.querySelector('.gs-inv-unpin-btn');
        const totalPill = el.querySelector('.gs-inv-pill.is-total');
        const hqPill = el.querySelector('.gs-inv-pill.is-hq');
        const nqPill = el.querySelector('.gs-inv-pill.is-nq');
        const copyAllBtn = el.querySelector('.gs-inv-copy-all');
        const copyHqBtn = el.querySelector('.gs-inv-copy-hq');

        const allExpr = `inventory.count(${item.itemId})`;
        const hqExpr = `inventory.count(${item.itemId}, true)`;
        copyAllBtn.title = `Copy ${allExpr} (Legacy alias: itemCount(${item.itemId}))`;
        copyHqBtn.title = `Copy ${hqExpr} (Legacy alias: itemCount(${item.itemId}, true))`;
        copyAllBtn.addEventListener('click', () => copyText(allExpr));
        copyHqBtn.addEventListener('click', () => copyText(hqExpr));

        row = {
          el,
          nameEl,
          idEl,
          pinnedBadge,
          autoBadge,
          pinBtn,
          totalPill,
          hqPill,
          nqPill,
          isPinned: false
        };

        pinBtn.addEventListener('click', () => {
          setPinnedWatchedItem(item.itemId, !row.isPinned);
        });

        rowMap.set(key, row);
      }

      const displayName = item.name || `Item #${item.itemId}`;
      setTextIfChanged(row.nameEl, displayName);
      row.nameEl.title = displayName;
      setTextIfChanged(row.idEl, `#${item.itemId}`);
      row.isPinned = Boolean(item.isPinned);
      row.pinnedBadge.classList.toggle('hidden', !row.isPinned);
      row.autoBadge.classList.toggle('hidden', !item.isAutoDiscovered);
      setTextIfChanged(row.pinBtn, row.isPinned ? '×' : '+');
      row.pinBtn.title = row.isPinned ? 'Unpin item' : 'Pin item permanently';
      setTextIfChanged(row.totalPill, `Total ${Number(item.totalCount || 0).toLocaleString()}`);
      setTextIfChanged(row.hqPill, `HQ ${Number(item.hqCount || 0).toLocaleString()}`);
      setTextIfChanged(row.nqPill, `NQ ${Number(item.nqCount || 0).toLocaleString()}`);

      if (wrap.children[i] !== row.el) {
        wrap.insertBefore(row.el, wrap.children[i] || null);
      }
    }
  }

  function setTextIfChanged(el, nextText) {
    if (el.textContent !== nextText) el.textContent = nextText;
  }

  function renderGameStatePanel() {
    const gs = state.game;
    const list = els.gameStateList;

    const online = Boolean(gs && gs.isLoggedIn);
    els.gsStatusBanner.classList.toggle('is-offline', !online);
    setTextIfChanged(els.gsStatusLabel, online ? 'FFXIV Logged In (2 Hz)' : 'FFXIV Offline / Not Logged In');

    if (!gs) {
      if (gameStateDom !== null || list.childElementCount === 0) {
        gameStateDom = null;
        list.innerHTML = '<div class="empty-note">Waiting for live GameStateSnapshot from the Dalamud plugin...</div>';
      }
      return;
    }

    // Patch existing Game State controls in place so 2 Hz pushes never destroy hovered DOM nodes.
    const dom = ensureGameStateDom(list);
    const pos = gs.playerPosition || { x: 0, y: 0, z: 0 };
    const activeConditions = Array.isArray(gs.activeConditions) ? gs.activeConditions : [];
    const visibleAddons = Array.isArray(gs.visibleAddons) ? gs.visibleAddons : [];
    const watchedItems = Array.isArray(gs.watchedItems) ? gs.watchedItems : [];
    const isCrafting = activeConditions.some((c) => String(c).toLowerCase() === 'crafting');

    setTextIfChanged(dom.metricVals.get('gil'), Number(gs.gil || 0).toLocaleString());
    setTextIfChanged(dom.metricVals.get('posX'), Number(pos.x || 0).toFixed(2));
    setTextIfChanged(dom.metricVals.get('posY'), Number(pos.y || 0).toFixed(2));
    setTextIfChanged(dom.metricVals.get('posZ'), Number(pos.z || 0).toFixed(2));
    setTextIfChanged(dom.metricVals.get('territoryType'), String(gs.territoryType ?? 0));
    setTextIfChanged(
      dom.metricVals.get('playerPosition'),
      `${Number(pos.x || 0).toFixed(1)}, ${Number(pos.y || 0).toFixed(1)}, ${Number(pos.z || 0).toFixed(1)}`
    );
    setTextIfChanged(
      dom.metricVals.get('targetName'),
      gs.targetName ? String(gs.targetName) : 'None'
    );
    setTextIfChanged(dom.metricVals.get('targetDataId'), String(gs.targetDataId ?? 0));
    setTextIfChanged(dom.metricVals.get('targetDistance'), `${Number(gs.targetDistance || 0).toFixed(1)}y`);
    setTextIfChanged(dom.metricVals.get('leveAllowances'), String(gs.leveAllowances ?? 0));
    setTextIfChanged(dom.metricVals.get('acceptedLeves'), String(gs.acceptedLeveQuests ?? 0));

    for (const [key, btn] of dom.flagBtns.entries()) {
      const val = key === 'isCrafting' ? isCrafting : Boolean(gs[key]);
      btn.classList.toggle('is-true', val);
    }

    const query = String(state.gameStateSearch || '').trim();
    const filteredWatched = query
      ? watchedItems.filter((item) =>
          matchesGameStateQuery(
            query,
            'Inventory',
            'watched',
            item.name,
            String(item.itemId),
            `#${item.itemId}`,
            item.isPinned ? 'Pinned' : '',
            item.isAutoDiscovered ? 'Auto' : ''
          ))
      : watchedItems;
    if (dom.watchedInvHeading) {
      setTextIfChanged(dom.watchedInvHeading, `Watched Items (${watchedItems.length})`);
    }
    reconcileWatchedInventory(dom, filteredWatched);

    const filteredAddons = query
      ? visibleAddons.filter((a) => matchesGameStateQuery(query, 'UI & Addons', 'ui.addonVisible', 'addonVisible', a))
      : visibleAddons;
    setTextIfChanged(dom.addonHeading, `Visible UI Addons (${visibleAddons.length})`);
    reconcileChipList(
      dom.addonWrap,
      dom.addonChips,
      dom.addonEmpty,
      filteredAddons,
      (a) => `Copy ui.addonVisible("${a}") (Legacy alias: addonVisible("${a}"))`,
      (a) => `ui.addonVisible("${a}")`
    );

    const filteredConditions = query
      ? activeConditions.filter((c) => matchesGameStateQuery(query, 'Character', 'character.hasCondition', 'hasCondition', c))
      : activeConditions;
    setTextIfChanged(dom.condHeading, `Active Conditions (${activeConditions.length})`);
    reconcileChipList(
      dom.condWrap,
      dom.condChips,
      dom.condEmpty,
      filteredConditions,
      (c) => `Copy character.hasCondition("${c}") (Legacy alias: hasCondition("${c}"))`,
      (c) => `character.hasCondition("${c}")`
    );

    // Extension state symbols from live snapshot or catalog.
    const extEntries = new Map();
    if (gs.extensionValues && typeof gs.extensionValues === 'object') {
      for (const [extNs, fields] of Object.entries(gs.extensionValues)) {
        if (!fields || typeof fields !== 'object') continue;
        for (const [field, val] of Object.entries(fields)) {
          const expr = `ext.${extNs}.${field}`;
          extEntries.set(expr, formatExtensionValue(val));
        }
      }
    }
    for (const sym of state.expressionCatalog) {
      if (sym && sym.group === 'Extensions' && sym.id && !extEntries.has(sym.id)) {
        extEntries.set(sym.id, sym.kind === 'function' ? 'Fn' : '—');
      }
    }
    const extKeys = Array.from(extEntries.keys()).filter(
      (k) => !query || matchesGameStateQuery(query, 'Extensions', k, extEntries.get(k))
    );
    reconcileChipList(
      dom.extWrap,
      dom.extChips,
      dom.extEmpty,
      extKeys,
      (k) => `Copy ${k}`,
      (k) => k,
      (k) => `${k} = ${extEntries.get(k)}`
    );

    // Filter rows, flags, and sections in place without rebuilding DOM.
    let visibleGroupCount = 0;
    for (const [groupId, grp] of dom.groups.entries()) {
      const titleMatches = query ? matchesGameStateQuery(query, grp.def.title, groupId) : false;
      let shownItems = 0;
      let shownMetrics = 0;

      for (const m of grp.metrics) {
        const hit = !query || titleMatches || matchesGameStateQuery(query, grp.def.title, m.def.label, m.def.expr, m.def.alias);
        m.el.classList.toggle('hidden', !hit);
        if (hit) {
          shownMetrics++;
          shownItems++;
        }
      }

      if (grp.def.hasWatchedInventory) {
        const showWatched = !query || titleMatches || filteredWatched.length > 0 || matchesGameStateQuery(query, 'watched', 'inventory');
        if (dom.watchedInvPinBar) dom.watchedInvPinBar.classList.toggle('hidden', Boolean(query) && !showWatched);
        if (dom.watchedInvHeading) dom.watchedInvHeading.classList.toggle('hidden', !showWatched);
        if (dom.watchedInvWrap) dom.watchedInvWrap.classList.toggle('hidden', !showWatched);
        if (dom.watchedInvHelperHeading) dom.watchedInvHelperHeading.classList.toggle('hidden', shownMetrics === 0);
        if (showWatched) shownItems += filteredWatched.length;
      }

      let shownFlags = 0;
      for (const f of grp.flags) {
        const hit = !query || titleMatches || matchesGameStateQuery(query, grp.def.title, f.def.label, f.def.expr, f.def.alias);
        f.el.classList.toggle('hidden', !hit);
        if (hit) {
          shownFlags++;
          shownItems++;
        }
      }
      if (grp.flagGrid) {
        grp.flagGrid.classList.toggle('hidden', shownFlags === 0);
      }

      if (grp.def.hasConditions) {
        const showConds = !query || titleMatches || filteredConditions.length > 0 || matchesGameStateQuery(query, 'conditions', 'character.hasCondition', 'hasCondition');
        dom.condHeading.classList.toggle('hidden', !showConds);
        dom.condWrap.classList.toggle('hidden', !showConds);
        if (showConds) shownItems += Math.max(filteredConditions.length, titleMatches ? 1 : 0);
      }

      if (grp.def.hasAddons) {
        const showAddons = !query || titleMatches || filteredAddons.length > 0 || matchesGameStateQuery(query, 'addons', 'ui.addonVisible', 'addonVisible');
        dom.addonHeading.classList.toggle('hidden', !showAddons);
        dom.addonWrap.classList.toggle('hidden', !showAddons);
        if (showAddons) shownItems += filteredAddons.length;
      }

      if (grp.def.hasExtensions) {
        shownItems += extKeys.length;
      }

      const groupVisible = !query || titleMatches || shownItems > 0;
      grp.section.classList.toggle('hidden', !groupVisible);
      if (groupVisible) visibleGroupCount++;

      const badgeCount = grp.def.hasAddons
        ? visibleAddons.length
        : (grp.def.hasExtensions
            ? extEntries.size
            : (grp.metrics.length + grp.flags.length + (grp.def.hasConditions ? activeConditions.length : 0) + (grp.def.hasWatchedInventory ? watchedItems.length : 0)));
      setTextIfChanged(grp.countEl, String(badgeCount));
      syncGameStateGroupCollapse(grp.section, grp.head, groupId);
    }

    dom.noMatchEl.classList.toggle('hidden', visibleGroupCount > 0);
  }

  let exprAcState = null;
  let exprAcEl = null;

  function ensureExprAcPopover() {
    if (exprAcEl) return exprAcEl;
    const el = document.createElement('div');
    el.id = 'expr-ac-popover';
    el.className = 'expr-ac-popover hidden';
    el.setAttribute('role', 'listbox');
    document.body.appendChild(el);
    exprAcEl = el;
    return el;
  }

  function closeExprAutocomplete() {
    exprAcState = null;
    if (exprAcEl) {
      exprAcEl.classList.add('hidden');
      exprAcEl.innerHTML = '';
    }
  }

  function getPriorNodesForCompletion(currentNodeId) {
    const wf = store.workflow;
    if (!wf || !Array.isArray(wf.nodes)) return [];
    const pins = (state.run && state.run.nodePins) || {};
    const list = [];
    for (const n of wf.nodes) {
      if (!n || n.id === currentNodeId) continue;
      const pin = pins[n.id] || state.testPins[n.id];
      const outputs = pin && pin.outputs && typeof pin.outputs === 'object'
        ? Object.keys(pin.outputs)
        : [];
      list.push({ id: n.id, label: n.label || n.type, type: n.type, outputs });
    }
    return list;
  }

  function applyExprAutocompleteSelection(index) {
    if (!exprAcState || !exprAcState.items || index < 0 || index >= exprAcState.items.length) return;
    const { input, replaceStart, replaceEnd, items } = exprAcState;
    const chosen = items[index];
    const val = input.value;
    const nextVal = val.slice(0, replaceStart) + chosen.insertText + val.slice(replaceEnd);
    const nextPos = replaceStart + chosen.insertText.length;
    input.value = nextVal;
    input.setSelectionRange(nextPos, nextPos);
    closeExprAutocomplete();
    input.dispatchEvent(new Event('input'));
    input.focus();
  }

  function renderExprAutocompletePopover() {
    if (!exprAcState || !exprAcState.items.length) {
      closeExprAutocomplete();
      return;
    }
    const pop = ensureExprAcPopover();
    const { input, items, activeIndex } = exprAcState;
    pop.innerHTML = '';
    items.forEach((item, idx) => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `expr-ac-item${idx === activeIndex ? ' is-active' : ''}`;
      btn.setAttribute('role', 'option');
      btn.innerHTML = `<span class="expr-ac-label">${escapeHtml(item.label)}</span><span class="expr-ac-detail">${escapeHtml(item.detail || item.group || '')}</span>`;
      btn.addEventListener('mousedown', (e) => {
        e.preventDefault();
        applyExprAutocompleteSelection(idx);
      });
      pop.appendChild(btn);
    });

    const rect = input.getBoundingClientRect();
    pop.classList.remove('hidden');
    const popW = Math.min(380, Math.max(240, rect.width));
    const left = Math.max(8, Math.min(rect.left, window.innerWidth - popW - 8));
    const spaceBelow = window.innerHeight - rect.bottom - 12;
    const top = spaceBelow >= 160 ? rect.bottom + 4 : Math.max(8, rect.top - 244);
    pop.style.left = `${left}px`;
    pop.style.top = `${top}px`;
    pop.style.width = `${popW}px`;
  }

  function refreshExprAutocomplete(input, nodeId, isRawExpression, explicit = false) {
    const wf = store.workflow;
    const pos = input.selectionStart ?? input.value.length;
    const isTemplate = !isRawExpression;
    const comp = getExpressionCompletions(input.value, pos, {
      variables: (wf && wf.variables) || {},
      priorNodes: getPriorNodesForCompletion(nodeId),
      catalog: state.expressionCatalog || [],
      isTemplate,
      explicit
    });
    if (!comp.active) {
      closeExprAutocomplete();
      return;
    }
    exprAcState = {
      input,
      nodeId,
      isRawExpression,
      replaceStart: comp.replaceStart,
      replaceEnd: comp.replaceEnd,
      items: comp.items,
      activeIndex: 0
    };
    renderExprAutocompletePopover();
  }

  function attachExprAutocompleteAndPreview(input, { nodeId, isRawExpression, previewRow, previewPill, evalBtn }) {
    let evalSeq = 0;
    let blurTimer = null;

    const runLiveEval = async () => {
      if (!previewPill || !state.connected) return;
      const raw = input.value;
      const isTemplate = !isRawExpression;
      if (!isRawExpression && !raw.includes('{{')) return;
      const seq = ++evalSeq;
      previewPill.className = 'expr-preview-pill';
      previewPill.textContent = 'Evaluating...';
      try {
        const res = await rpc('expression.eval', {
          expression: raw,
          isTemplate,
          workflow: store.workflow || undefined
        });
        if (seq !== evalSeq) return;
        const formatted = formatEvalPreview(res);
        previewPill.className = `expr-preview-pill ${formatted.ok ? 'is-ok' : 'is-error'}`;
        previewPill.textContent = formatted.text;
        previewPill.title = formatted.text;
      } catch (err) {
        if (seq !== evalSeq) return;
        previewPill.className = 'expr-preview-pill is-error';
        previewPill.textContent = `Error: ${err.message}`;
        previewPill.title = err.message;
      }
    };

    if (evalBtn) {
      evalBtn.addEventListener('click', () => runLiveEval());
    }

    input.addEventListener('input', () => {
      refreshExprAutocomplete(input, nodeId, isRawExpression, false);
    });

    input.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
        e.preventDefault();
        closeExprAutocomplete();
        runLiveEval();
        return;
      }
      if (e.ctrlKey && e.code === 'Space') {
        e.preventDefault();
        refreshExprAutocomplete(input, nodeId, isRawExpression, true);
        return;
      }
      if (!exprAcState || exprAcState.input !== input) return;
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        exprAcState.activeIndex = (exprAcState.activeIndex + 1) % exprAcState.items.length;
        renderExprAutocompletePopover();
      } else if (e.key === 'ArrowUp') {
        e.preventDefault();
        exprAcState.activeIndex = (exprAcState.activeIndex - 1 + exprAcState.items.length) % exprAcState.items.length;
        renderExprAutocompletePopover();
      } else if (e.key === 'Tab' || e.key === 'Enter') {
        e.preventDefault();
        applyExprAutocompleteSelection(exprAcState.activeIndex);
      } else if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        closeExprAutocomplete();
      }
    });

    input.addEventListener('blur', () => {
      setTimeout(() => {
        if (exprAcState && exprAcState.input === input) closeExprAutocomplete();
      }, 120);
      if (blurTimer) clearTimeout(blurTimer);
      if (previewRow && !previewRow.classList.contains('hidden')) {
        blurTimer = setTimeout(() => {
          blurTimer = null;
          runLiveEval();
        }, 300);
      }
    });
  }

  function buildParameterFormControls(container, node, schema, { onAnyChange, showQuickVarChips = true, onRefreshForm = null, onOpenCompletion = null }) {
    const wfVars = Object.keys((store.workflow && store.workflow.variables) || {});
    const isGhost = !schema;
    const isStart = node.type === 'core.start';

    const metaSec = document.createElement('div');
    metaSec.className = 'form-section';
    metaSec.innerHTML = `
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Node Title</label><span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(node.type)}</span></div>
        <input class="input f-node-label" value="${escapeHtml(node.label || '')}" placeholder="${escapeHtml(schema ? schema.displayName : node.type)}" />
        <label class="switch-row" style="margin-top:4px;"><span>Pause on Breakpoint</span><span class="switch"><input type="checkbox" class="f-node-bp" ${hasNodeBreakpoint(node.id) ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        ${isStart ? '' : `<label class="switch-row" style="margin-top:2px;"><span>Disable (Bypass) <span class="kbd-hint">D</span></span><span class="switch"><input type="checkbox" class="f-node-disabled" ${node.disabled ? 'checked' : ''} /><span class="switch-track"></span></span></label>`}
        <div style="display:flex;gap:6px;margin-top:6px;">
          <button type="button" class="btn btn-ghost btn-xs f-run-from-here" title="Start live execution from this node using cached outputs">Run From Here</button>
          <button type="button" class="btn btn-dry-run btn-xs f-dry-run-from-here" title="Simulate execution from this node without clicking live UI">Dry Run Here</button>
        </div>
      </div>
    `;
    const nodeLabelInp = metaSec.querySelector('.f-node-label');
    nodeLabelInp.addEventListener('input', (e) => { updateNodeTextCoalesced(node.id, { label: e.target.value }, `${node.id}:label`); onAnyChange(); });
    nodeLabelInp.addEventListener('blur', flushCoalescedTextEdit);
    metaSec.querySelector('.f-node-bp').addEventListener('change', () => { toggleBreakpoint(node.id); });
    const disabledCb = metaSec.querySelector('.f-node-disabled');
    if (disabledCb) {
      disabledCb.addEventListener('change', (e) => {
        toggleMuteSelectedNodes([node.id], e.target.checked);
      });
    }
    metaSec.querySelector('.f-run-from-here').addEventListener('click', () => startRun({ startFromNodeId: node.id }));
    metaSec.querySelector('.f-dry-run-from-here').addEventListener('click', () => startRun({ dryRun: true, startFromNodeId: node.id }));
    container.appendChild(metaSec);

    if (isGhost) {
      const ghostSec = document.createElement('div');
      ghostSec.className = 'form-section';
      ghostSec.innerHTML = `
        <div class="ghost-banner"><strong>Ghost Node (${escapeHtml(node.type)})</strong><br />This node comes from an unloaded pack. Its raw JSON configuration and wires are preserved verbatim when saving.</div>
        <div class="field-group">
          <div class="field-label-row"><label class="field-label">Raw JSON Config</label><span class="mono" style="font-size:10px;color:var(--muted);">JSON</span></div>
          <textarea class="input f-ghost-json" rows="7">${escapeHtml(JSON.stringify(node.config || {}, null, 2))}</textarea>
          <div class="f-ghost-err hidden" style="color:var(--danger-text);font-size:11.5px;"></div>
        </div>
      `;
      const ta = ghostSec.querySelector('.f-ghost-json');
      const errEl = ghostSec.querySelector('.f-ghost-err');
      ta.addEventListener('change', () => {
        try {
          const parsed = JSON.parse(ta.value);
          if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('Must be a JSON object.');
          errEl.classList.add('hidden');
          store.updateNode(node.id, { config: parsed, replaceConfig: true });
          onAnyChange();
        } catch (err) {
          errEl.textContent = `Invalid JSON: ${err.message}`;
          errEl.classList.remove('hidden');
        }
      });
      container.appendChild(ghostSec);
      return;
    }

    if (!schema.parameters || schema.parameters.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'empty-note';
      empty.textContent = 'This node requires no extra parameters. Connect its output port to begin your workflow.';
      container.appendChild(empty);
      return;
    }

    const paramSec = document.createElement('div');
    paramSec.className = 'form-section';
    const secHead = document.createElement('div');
    secHead.className = 'section-label';
    secHead.textContent = 'Node Parameters';
    paramSec.appendChild(secHead);

    const lowSettleHint = getLowSettleHint(node, schema);
    if (lowSettleHint) {
      const hintEl = document.createElement('div');
      hintEl.className = 'low-settle-hint';
      hintEl.innerHTML = `
        <div><strong>Low settle delay (${lowSettleHint.currentSettleMs} ms)</strong> without a completion condition may finish before FFXIV UI/server state updates.</div>
        <div class="low-settle-hint-actions">
          <button type="button" class="btn btn-xs btn-apply-settle">Apply Recommended Settle (${lowSettleHint.recommendedSettleMs} ms)</button>
          <button type="button" class="btn btn-xs btn-add-comp">Add Completion Condition</button>
        </div>
      `;
      hintEl.querySelector('.btn-apply-settle').addEventListener('click', () => {
        store.updateNode(node.id, { config: { settleMs: lowSettleHint.recommendedSettleMs } });
        onAnyChange();
        if (onRefreshForm) onRefreshForm();
        showToast(`Updated settleMs to ${lowSettleHint.recommendedSettleMs} ms`);
      });
      hintEl.querySelector('.btn-add-comp').addEventListener('click', () => {
        store.updateNode(node.id, { completion: lowSettleHint.recommendedCompletion });
        onAnyChange();
        if (onOpenCompletion) onOpenCompletion();
        else if (onRefreshForm) onRefreshForm();
        showToast('Added recommended completion condition');
      });
      paramSec.appendChild(hintEl);
    }

    const paramGroups = [];
    const syncParamVisibility = () => {
      const latest = store.getNode(node.id);
      const cfg = (latest && latest.config) || node.config || {};
      for (const entry of paramGroups) {
        entry.group.classList.toggle('hidden', !isParameterVisible(entry.param, cfg, schema.parameters));
      }
    };

    for (const p of schema.parameters) {
      const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
      const group = document.createElement('div');
      group.className = 'field-group';
      group.dataset.paramKey = p.key;
      if (state.focusParamKey && state.focusParamKey === p.key) group.classList.add('highlighted');

      if (p.fieldType === 'bool') {
        group.innerHTML = `<label class="switch-row"><span class="field-label">${escapeHtml(p.label)}</span><span class="switch"><input type="checkbox" ${val ? 'checked' : ''} /><span class="switch-track"></span></span></label>${p.description ? `<div class="field-help">${escapeHtml(p.description)}</div>` : ''}`;
        group.querySelector('input').addEventListener('change', (e) => { store.updateNode(node.id, { config: { [p.key]: e.target.checked } }); syncParamVisibility(); onAnyChange(); });
      } else if (p.fieldType === 'select' && p.options) {
        group.innerHTML = `<div class="field-label-row"><label class="field-label">${escapeHtml(p.label)}</label></div><select class="input">${p.options.map((o) => `<option value="${escapeHtml(o.value)}" ${String(val) === o.value ? 'selected' : ''}>${escapeHtml(o.label)}</option>`).join('')}</select>${p.description ? `<div class="field-help">${escapeHtml(p.description)}</div>` : ''}`;
        group.querySelector('select').addEventListener('change', (e) => { store.updateNode(node.id, { config: { [p.key]: e.target.value } }); syncParamVisibility(); onAnyChange(); });
      } else {
        const isCodeField = p.fieldType === 'code';
        const isExprMode = !isCodeField && (p.fieldType === 'expression' || String(val ?? '').includes('{{'));
        const modeToggle = p.allowExpression && p.fieldType !== 'expression' && !isCodeField
          ? `<div class="mode-pill"><button type="button" class="mode-btn ${!isExprMode ? 'active' : ''}" data-mode="fixed">Fixed</button><button type="button" class="mode-btn ${isExprMode ? 'active' : ''}" data-mode="expr">Expr</button></div>`
          : (p.fieldType === 'expression'
              ? `<span class="mono" style="font-size:10px;color:var(--accent);font-weight:600;">Expression</span>`
              : (isCodeField ? `<span class="mono" style="font-size:10px;color:var(--accent);font-weight:600;">Code</span>` : ''));
        const actionBtnHtml = p.fieldType === 'npcPicker'
          ? `<button type="button" class="btn btn-xs picker-btn">${escapeHtml(t('insp.pickTarget', null, 'Pick Target'))}</button>`
          : (p.fieldType === 'addonPicker'
              ? `<button type="button" class="btn btn-xs picker-btn">${escapeHtml(t('insp.captureOpen', null, 'Capture Open'))}</button>`
              : (p.fieldType === 'itemPicker'
                  ? `<button type="button" class="btn btn-xs picker-btn">${escapeHtml(t('insp.pickItem', null, 'Pick Item'))}</button>`
                  : (p.fieldType === 'menuPicker'
                      ? `<button type="button" class="btn btn-xs picker-btn">${escapeHtml(t('insp.captureMenu', null, 'Capture Menu'))}</button>`
                      : (p.fieldType === 'levePicker'
                          ? `<button type="button" class="btn btn-xs picker-btn">${escapeHtml(t('insp.pickLeve', null, 'Pick Leve'))}</button>`
                          : (p.fieldType === 'workflowPicker'
                              ? `<button type="button" class="btn btn-xs picker-btn">Open Sub-Workflow</button>`
                              : '')))));
        const itemBadgeHtml = p.fieldType === 'itemPicker'
          ? `<div class="picker-value-badge hidden"></div>`
          : (p.fieldType === 'workflowPicker'
              ? `<div class="wf-picker-wrap" style="margin-top:6px;"><input type="search" class="input wf-picker-search" placeholder="${escapeHtml(t('subwf.searchPlaceholder', null, 'Search workflows by name or ID...'))}" /><select class="input wf-picker-select"><option value="">${escapeHtml(t('subwf.chooseTarget', null, '-- Choose saved sub-workflow --'))}</option></select><div class="wf-contract-panel hidden"></div></div>`
              : '');
        const supportsLiveExpr = !isCodeField && (p.fieldType === 'expression' || Boolean(p.allowExpression));
        const previewRowHtml = supportsLiveExpr
          ? `<div class="expr-preview-row${isExprMode ? '' : ' hidden'}"><button type="button" class="btn btn-xs btn-expr-eval" title="Evaluate against live game state (Ctrl+Enter)">${escapeHtml(t('insp.evaluate', null, 'Evaluate'))}</button><span class="expr-preview-pill">Ctrl+Enter to preview</span></div>`
          : '';
        const varChipsHtml = (showQuickVarChips && p.allowExpression && wfVars.length > 0)
          ? `<div class="quick-vars${isExprMode || isCodeField ? '' : ' hidden'}">${wfVars.map((v) => `<button type="button" class="quick-var-chip" data-var="${escapeHtml(v)}">vars.${escapeHtml(v)}</button>`).join('')}</div>`
          : '';
        const isMultilineField = p.key === 'localePatterns';
        const codePlaceholder = p.key === 'script' ? 'return { ok: true };' : '{"key": "expression"}';
        const inputHtml = isCodeField
          ? `<textarea class="input mono code-editor" rows="6" spellcheck="false" autocomplete="off" autocapitalize="off" placeholder="${escapeHtml(codePlaceholder)}">${escapeHtml(String(val ?? ''))}</textarea>`
          : (isMultilineField
              ? `<textarea class="input mono ${isExprMode ? 'is-expression' : ''}" rows="3" placeholder="en=Tradecraft Leves&#10;zh-TW=製作理符&#10;ja=製作稼業">${escapeHtml(String(val ?? ''))}</textarea>`
              : `<input class="input ${isExprMode ? 'is-expression' : ''}" value="${escapeHtml(String(val ?? ''))}" />`);

        group.innerHTML = `
          <div class="field-label-row"><label class="field-label">${escapeHtml(p.label)}</label>${modeToggle}</div>
          <div class="field-input-row">${inputHtml}${actionBtnHtml}</div>
          ${itemBadgeHtml}
          ${previewRowHtml}
          ${p.description ? `<div class="field-help">${escapeHtml(p.description)}</div>` : ''}
          ${varChipsHtml}
        `;
        const inp = group.querySelector('input, textarea');
        const itemBadgeEl = group.querySelector('.picker-value-badge');
        const syncItemBadge = (rawStr) => {
          if (!itemBadgeEl) return;
          const baseId = normalizeItemId(rawStr);
          if (baseId > 0 && state.itemNameCache.has(baseId)) {
            itemBadgeEl.textContent = `${state.itemNameCache.get(baseId)} (#${baseId})`;
            itemBadgeEl.classList.remove('hidden');
          } else {
            itemBadgeEl.textContent = '';
            itemBadgeEl.classList.add('hidden');
          }
        };
        syncItemBadge(val);
        const previewRowEl = group.querySelector('.expr-preview-row');
        const previewPillEl = group.querySelector('.expr-preview-pill');
        const evalBtnEl = group.querySelector('.btn-expr-eval');
        const syncExprUI = (rawStr) => {
          const exprNow = p.fieldType === 'expression' || String(rawStr).includes('{{');
          inp.classList.toggle('is-expression', exprNow);
          group.querySelectorAll('.mode-btn').forEach((b) => b.classList.toggle('active', b.dataset.mode === (exprNow ? 'expr' : 'fixed')));
          group.querySelector('.quick-vars')?.classList.toggle('hidden', !exprNow);
          if (previewRowEl) previewRowEl.classList.toggle('hidden', !exprNow);
        };
        if (supportsLiveExpr) {
          attachExprAutocompleteAndPreview(inp, {
            nodeId: node.id,
            isRawExpression: p.fieldType === 'expression',
            previewRow: previewRowEl,
            previewPill: previewPillEl,
            evalBtn: evalBtnEl
          });
        }
        inp.addEventListener('focus', () => { state.activeInputEl = { input: inp, nodeId: node.id, key: p.key, fieldType: p.fieldType }; });
        inp.addEventListener('input', (e) => {
          updateNodeTextCoalesced(node.id, { config: { [p.key]: parseConfigValue(e.target.value, p.fieldType) } }, `${node.id}:config.${p.key}`);
          syncExprUI(e.target.value);
          syncItemBadge(e.target.value);
          syncParamVisibility();
          onAnyChange();
        });
        inp.addEventListener('blur', flushCoalescedTextEdit);
        group.querySelectorAll('.mode-btn').forEach((btn) => {
          btn.addEventListener('click', () => {
            const trimmed = inp.value.trim();
            if (btn.dataset.mode === 'expr' && !trimmed.includes('{{')) inp.value = trimmed ? `{{ ${trimmed} }}` : '{{ vars. }}';
            else if (btn.dataset.mode === 'fixed' && trimmed.startsWith('{{') && trimmed.endsWith('}}')) inp.value = trimmed.slice(2, -2).trim();
            inp.dispatchEvent(new Event('input'));
            inp.focus();
          });
        });
        const pickerBtn = group.querySelector('.picker-btn');
        if (pickerBtn) {
          pickerBtn.addEventListener('click', async () => {
            try {
              if (p.fieldType === 'npcPicker') {
                const info = await rpc('capture.targetNpc');
                if (!info || !info.dataId) {
                  showToast('No target NPC selected in FFXIV');
                  return;
                }
                inp.value = String(info.dataId);
                inp.dispatchEvent(new Event('input'));
                addLocalLog('INFO', `Captured target NPC: ${info.name} (DataId=${info.dataId})`, node.id);
                showToast(`Captured NPC: ${info.name}`);
              } else if (p.fieldType === 'addonPicker') {
                const addons = await rpc('capture.openAddons');
                const joined = Array.isArray(addons) ? addons.join(',') : '';
                if (!joined) {
                  showToast('No tracked addons open in FFXIV');
                  return;
                }
                inp.value = joined;
                inp.dispatchEvent(new Event('input'));
                addLocalLog('INFO', `Captured open addons: ${joined}`, node.id);
                showToast('Captured open addons');
              } else if (p.fieldType === 'itemPicker') {
                openLivePickerModal({
                  mode: 'item',
                  nodeId: node.id,
                  paramKey: p.key,
                  onSelect: ({ itemId, name }) => {
                    const baseId = normalizeItemId(itemId);
                    if (baseId > 0 && name) state.itemNameCache.set(baseId, name);
                    inp.value = String(baseId);
                    inp.dispatchEvent(new Event('input'));
                    addLocalLog('INFO', `Selected item: ${name} (#${baseId})`, node.id);
                    showToast(`Selected item: ${name}`);
                  }
                });
              } else if (p.fieldType === 'menuPicker') {
                openLivePickerModal({
                  mode: 'menu',
                  nodeId: node.id,
                  paramKey: p.key,
                  onSelect: ({ index, text, alsoSetExtra }) => {
                    const escaped = escapeRegexPattern(text);
                    const latestNode = store.workflow?.nodes.find((n) => n.id === node.id) || node;
                    const existingLocalePatterns = (latestNode.config && latestNode.config.localePatterns) || '';
                    const activeLang = (state.game && state.game.clientLanguage)
                      || (state.i18n && state.i18n.resolvedLang)
                      || 'en';
                    const patch = {
                      [p.key]: escaped,
                      localePatterns: upsertLocalePattern(existingLocalePatterns, activeLang, escaped)
                    };
                    if (alsoSetExtra) patch.fallbackIndex = index;
                    store.updateNode(node.id, { config: patch });
                    inp.value = escaped;
                    syncExprUI(escaped);
                    renderInspector();
                    onAnyChange();
                    addLocalLog('INFO', `Captured menu option [${index}] (${activeLang}): ${text}`, node.id);
                    showToast(`Captured menu option [${index}] (${activeLang})`);
                  }
                });
              } else if (p.fieldType === 'levePicker') {
                openLivePickerModal({
                  mode: 'leve',
                  nodeId: node.id,
                  paramKey: p.key,
                  onSelect: ({ leveId, title, alsoSetExtra }) => {
                    const patch = { [p.key]: Number(leveId) || 0 };
                    if (alsoSetExtra && title) patch.titleContains = title;
                    store.updateNode(node.id, { config: patch });
                    inp.value = String(patch[p.key]);
                    syncExprUI(inp.value);
                    if (alsoSetExtra) renderInspector();
                    else onAnyChange();
                    addLocalLog('INFO', `Selected leve: ${title} (#${leveId})`, node.id);
                    showToast(`Selected leve: ${title}`);
                  }
                });
              } else if (p.fieldType === 'workflowPicker') {
                const targetId = inp.value.trim();
                if (!targetId) {
                  showToast('Select a target sub-workflow first.');
                } else {
                  await openSubWorkflowWithBreadcrumb(targetId);
                }
              }
            } catch (err) {
              showToast(`Capture failed: ${err.message}`);
            }
          });
        }
        if (p.fieldType === 'workflowPicker') {
          wireWorkflowPickerControl(container, group, node, p, inp, onAnyChange);
        }
        group.querySelectorAll('.quick-var-chip').forEach((chip) => {
          chip.addEventListener('click', () => {
            const tokenText = (p.fieldType === 'expression' || p.fieldType === 'code') ? `vars.${chip.dataset.var}` : `{{ vars.${chip.dataset.var} }}`;
            const s = inp.selectionStart ?? inp.value.length;
            const ePos = inp.selectionEnd ?? inp.value.length;
            inp.value = inp.value.slice(0, s) + tokenText + inp.value.slice(ePos);
            inp.dispatchEvent(new Event('input'));
            inp.focus();
          });
        });
      }
      paramGroups.push({ param: p, group });
      paramSec.appendChild(group);
    }
    syncParamVisibility();
    container.appendChild(paramSec);
  }

  function buildResilienceForm(container, node, { onAnyChange }) {
    const res = node.resilience || { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
    const sec = document.createElement('div');
    sec.className = 'form-section';
    sec.innerHTML = `
      <div class="section-label">Execution Guard &amp; Retries</div>
      <div class="field-group">
        <div class="resilience-grid">
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Timeout (ms)</label><input class="input tabular r-to" type="number" min="0" step="500" value="${escapeHtml(String(res.timeoutMs))}" /></div>
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Max Retries</label><input class="input tabular r-re" type="number" min="0" max="20" value="${escapeHtml(String(res.maxRetries))}" /></div>
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Retry Delay</label><input class="input tabular r-dl" type="number" min="0" step="100" value="${escapeHtml(String(res.retryDelayMs))}" /></div>
        </div>
        <div class="field-help">If a node exceeds Timeout or fails after Max Retries, execution routes to its <strong>OnError</strong> port if connected, otherwise faults safely.</div>
      </div>
    `;
    const rTo = sec.querySelector('.r-to');
    const rRe = sec.querySelector('.r-re');
    const rDl = sec.querySelector('.r-dl');
    rTo.addEventListener('input', (e) => { updateNodeTextCoalesced(node.id, { resilience: { timeoutMs: Math.max(0, parseInt(e.target.value, 10) || 0) } }, `${node.id}:resilience.timeoutMs`); onAnyChange(); });
    rRe.addEventListener('input', (e) => { updateNodeTextCoalesced(node.id, { resilience: { maxRetries: Math.max(0, parseInt(e.target.value, 10) || 0) } }, `${node.id}:resilience.maxRetries`); onAnyChange(); });
    rDl.addEventListener('input', (e) => { updateNodeTextCoalesced(node.id, { resilience: { retryDelayMs: Math.max(0, parseInt(e.target.value, 10) || 0) } }, `${node.id}:resilience.retryDelayMs`); onAnyChange(); });
    rTo.addEventListener('blur', flushCoalescedTextEdit);
    rRe.addEventListener('blur', flushCoalescedTextEdit);
    rDl.addEventListener('blur', flushCoalescedTextEdit);
    container.appendChild(sec);
  }

  function buildCompletionForm(container, node, schema, { onAnyChange, onRefresh = null }) {
    if (!(schema && schema.supportsCompletionCondition === true) && !node.completion) return;

    const comp = { ...DEFAULT_COMPLETION_CONFIG, ...(node.completion || {}) };
    const details = document.createElement('details');
    details.className = 'form-section completion-details';
    details.open = Boolean(comp.enabled);

    const presetOptions = COMPLETION_PRESETS
      .map((p) => `<option value="${escapeHtml(p.id)}" ${comp.preset === p.id ? 'selected' : ''}>${escapeHtml(p.label)}</option>`)
      .join('');

    details.innerHTML = `
      <summary class="completion-summary">
        <span class="completion-summary-left"><span>Wait for Completion</span></span>
        <span class="completion-badge ${comp.enabled ? 'is-on' : ''}">${comp.enabled ? 'ON' : 'OFF'}</span>
      </summary>
      <div class="completion-body">
        <label class="switch-row">
          <span class="field-label">Enable Post-Action Wait</span>
          <span class="switch"><input type="checkbox" class="c-enabled" ${comp.enabled ? 'checked' : ''} /><span class="switch-track"></span></span>
        </label>
        <div class="field-group">
          <label class="field-label">Preset</label>
          <select class="select c-preset">${presetOptions}</select>
        </div>
        <div class="field-group c-target-group">
          <div class="field-label-row"><label class="field-label">Addon Name</label></div>
          <div class="field-input-row">
            <input class="input c-target" type="text" value="${escapeHtml(comp.presetTarget || '')}" placeholder="e.g. Request, SelectString, JournalResult" />
            <button type="button" class="btn btn-xs c-capture-addon" title="Capture open FFXIV addons">Capture</button>
          </div>
        </div>
        <div class="field-group c-cond-group">
          <label class="field-label">Condition Expression</label>
          <input class="input is-expression c-cond" type="text" value="${escapeHtml(comp.condition || '')}" placeholder="e.g. leves.allowances < $before.leveAllowances" />
          <div class="quick-vars">
            <button type="button" class="quick-var-chip c-before-chip" data-expr="$before.leveAllowances">$before.leveAllowances</button>
            <button type="button" class="quick-var-chip c-before-chip" data-expr="$before.acceptedLeves">$before.acceptedLeves</button>
            <button type="button" class="quick-var-chip c-before-chip" data-expr="$before.gil">$before.gil</button>
            <button type="button" class="quick-var-chip c-before-chip" data-expr="$before.isOccupied">$before.isOccupied</button>
          </div>
        </div>
        <div class="field-group c-preview-group">
          <label class="field-label">Effective Expression</label>
          <div class="completion-preview c-preview"></div>
        </div>
        <div class="field-group">
          <div class="resilience-grid">
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Poll (ms)</label><input class="input tabular c-poll" type="number" min="20" max="5000" step="20" value="${escapeHtml(String(comp.pollIntervalMs))}" /></div>
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Timeout (ms)</label><input class="input tabular c-timeout" type="number" min="0" step="500" value="${escapeHtml(String(comp.timeoutMs))}" /></div>
            <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Stable For (ms)</label><input class="input tabular c-stable" type="number" min="0" step="50" value="${escapeHtml(String(comp.stableForMs))}" /></div>
          </div>
          <div class="field-help">Timeout <code>0</code> shares the remaining node timeout. Stable For requires the condition to stay true continuously (anti-flicker).</div>
        </div>
        <div class="field-group">
          <label class="field-label">On Timeout</label>
          <select class="select c-ontimeout">
            <option value="fault" ${comp.onTimeout !== 'continue' ? 'selected' : ''}>Fault (trigger retries / OnError)</option>
            <option value="continue" ${comp.onTimeout === 'continue' ? 'selected' : ''}>Continue with warning</option>
          </select>
        </div>
        ${node.completion && !comp.enabled ? '<div><button type="button" class="btn btn-xs c-clear">Reset &amp; Omit From JSON</button></div>' : ''}
      </div>
    `;

    const badgeEl = details.querySelector('.completion-badge');
    const enabledInp = details.querySelector('.c-enabled');
    const presetSel = details.querySelector('.c-preset');
    const targetGroup = details.querySelector('.c-target-group');
    const targetInp = details.querySelector('.c-target');
    const condGroup = details.querySelector('.c-cond-group');
    const condInp = details.querySelector('.c-cond');
    const previewGroup = details.querySelector('.c-preview-group');
    const previewEl = details.querySelector('.c-preview');
    const pollInp = details.querySelector('.c-poll');
    const timeoutInp = details.querySelector('.c-timeout');
    const stableInp = details.querySelector('.c-stable');
    const onTimeoutSel = details.querySelector('.c-ontimeout');
    const clearBtn = details.querySelector('.c-clear');

    const syncCompletionUi = () => {
      const latest = store.getNode(node.id);
      const cur = { ...DEFAULT_COMPLETION_CONFIG, ...((latest && latest.completion) || {}) };
      const presetDef = COMPLETION_PRESETS.find((p) => p.id === cur.preset) || COMPLETION_PRESETS[0];
      const isCustom = presetDef.id === 'custom';
      targetGroup.classList.toggle('hidden', !presetDef.needsTarget);
      condGroup.classList.toggle('hidden', !isCustom);
      previewGroup.classList.toggle('hidden', isCustom);
      previewEl.textContent = resolveCompletionPresetExpression(cur);
      badgeEl.textContent = cur.enabled ? 'ON' : 'OFF';
      badgeEl.classList.toggle('is-on', Boolean(cur.enabled));
    };

    enabledInp.addEventListener('change', (e) => {
      store.updateNode(node.id, { completion: { enabled: e.target.checked } });
      syncCompletionUi();
      onAnyChange();
      if (!e.target.checked && onRefresh) onRefresh();
    });

    presetSel.addEventListener('change', (e) => {
      const nextPreset = e.target.value;
      const presetDef = COMPLETION_PRESETS.find((p) => p.id === nextPreset);
      const patch = { preset: nextPreset };
      const latest = store.getNode(node.id);
      const curStable = (latest && latest.completion && latest.completion.stableForMs) || 0;
      if (presetDef && presetDef.suggestedStableForMs > 0 && curStable === 0) {
        patch.stableForMs = presetDef.suggestedStableForMs;
        stableInp.value = String(presetDef.suggestedStableForMs);
      }
      store.updateNode(node.id, { completion: patch });
      syncCompletionUi();
      onAnyChange();
    });

    targetInp.addEventListener('input', (e) => {
      updateNodeTextCoalesced(node.id, { completion: { presetTarget: e.target.value } }, `${node.id}:completion.presetTarget`);
      syncCompletionUi();
      onAnyChange();
    });
    targetInp.addEventListener('blur', flushCoalescedTextEdit);
    targetInp.addEventListener('focus', () => { state.activeInputEl = { input: targetInp, fieldType: 'string' }; });

    condInp.addEventListener('input', (e) => {
      updateNodeTextCoalesced(node.id, { completion: { condition: e.target.value } }, `${node.id}:completion.condition`);
      onAnyChange();
    });
    condInp.addEventListener('blur', flushCoalescedTextEdit);
    condInp.addEventListener('focus', () => { state.activeInputEl = { input: condInp, fieldType: 'expression' }; });

    details.querySelectorAll('.c-before-chip').forEach((chip) => {
      chip.addEventListener('click', () => {
        const tokenText = chip.dataset.expr || '';
        const s = condInp.selectionStart ?? condInp.value.length;
        const ePos = condInp.selectionEnd ?? condInp.value.length;
        condInp.value = condInp.value.slice(0, s) + tokenText + condInp.value.slice(ePos);
        condInp.dispatchEvent(new Event('input'));
        condInp.focus();
      });
    });

    details.querySelector('.c-capture-addon').addEventListener('click', async () => {
      try {
        const addons = await rpc('capture.openAddons');
        const first = Array.isArray(addons) && addons.length > 0 ? String(addons[0]) : '';
        if (!first) {
          showToast('No tracked addons open in FFXIV');
          return;
        }
        targetInp.value = first;
        targetInp.dispatchEvent(new Event('input'));
        showToast(`Captured addon: ${first}`);
      } catch (err) {
        showToast(`Capture failed: ${err.message}`);
      }
    });

    pollInp.addEventListener('input', (e) => {
      store.updateNode(node.id, { completion: { pollIntervalMs: Math.min(5000, Math.max(20, parseInt(e.target.value, 10) || 100)) } });
      onAnyChange();
    });
    timeoutInp.addEventListener('input', (e) => {
      store.updateNode(node.id, { completion: { timeoutMs: Math.max(0, parseInt(e.target.value, 10) || 0) } });
      onAnyChange();
    });
    stableInp.addEventListener('input', (e) => {
      store.updateNode(node.id, { completion: { stableForMs: Math.max(0, parseInt(e.target.value, 10) || 0) } });
      onAnyChange();
    });
    onTimeoutSel.addEventListener('change', (e) => {
      store.updateNode(node.id, { completion: { onTimeout: e.target.value } });
      onAnyChange();
    });

    if (clearBtn) {
      clearBtn.addEventListener('click', () => {
        store.updateNode(node.id, { completion: null });
        onAnyChange();
        if (onRefresh) onRefresh();
      });
    }

    syncCompletionUi();
    container.appendChild(details);
  }

  function renderInspector() {
    const node = store.getNode(getSingleSelectedNodeId());
    if (!node) { els.inspectorDrawer.classList.add('closed'); return; }
    const schema = state.schemaById.get(node.type);
    const isStart = node.type === 'core.start';
    const headingText = node.label || (schema ? schema.displayName : node.type);
    els.inspHeading.textContent = headingText;
    els.inspHeading.title = headingText;
    els.inspSubtitle.textContent = schema ? `${schema.category} · ${node.type}` : `Ghost Node · ${node.type}`;
    els.inspNodeId.textContent = node.id;
    els.btnDupNode.classList.toggle('hidden', isStart);
    els.btnDelNode.classList.toggle('hidden', isStart);
    document.querySelectorAll('[data-insp-tab]').forEach((t) => {
      const active = t.dataset.inspTab === state.inspectorTab;
      t.classList.toggle('active', active);
      t.setAttribute('aria-selected', active ? 'true' : 'false');
    });
    els.inspBody.innerHTML = '';

    const onAnyChange = () => {
      const updated = store.getNode(node.id);
      if (updated) els.inspHeading.textContent = updated.label || (schema ? schema.displayName : updated.type);
      updateNodeCardInPlace(node.id);
    };

    if (state.inspectorTab === 'params') {
      buildParameterFormControls(els.inspBody, node, schema, {
        onAnyChange,
        showQuickVarChips: true,
        onRefreshForm: () => renderInspector(),
        onOpenCompletion: () => { state.inspectorTab = 'resilience'; renderInspector(); }
      });
      if (state.focusParamKey) {
        const target = els.inspBody.querySelector(
          `.field-group[data-param-key="${cssEscape(state.focusParamKey)}"] input, ` +
          `.field-group[data-param-key="${cssEscape(state.focusParamKey)}"] select, ` +
          `.field-group[data-param-key="${cssEscape(state.focusParamKey)}"] textarea`
        );
        if (target) {
          target.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'auto' });
          target.focus({ preventScroll: true });
        }
        state.focusParamKey = null;
      }
    } else if (state.inspectorTab === 'resilience') {
      buildResilienceForm(els.inspBody, node, { onAnyChange });
      buildCompletionForm(els.inspBody, node, schema, { onAnyChange, onRefresh: () => renderInspector() });
    } else {
      const pin = getEffectivePin(node.id);
      const sec = document.createElement('div');
      sec.className = 'form-section';
      sec.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;"><span class="section-label" style="border:none;padding:0;">Last Execution Output</span><button type="button" class="btn btn-run btn-xs" id="btn-insp-test-node">Test Node</button></div>
        <pre id="insp-pin-pre" class="pin-pre">${escapeHtml(pin ? JSON.stringify(pin, null, 2) : 'Not executed yet. Click "Run" or "Test Node" to inspect live pin output.')}</pre>
      `;
      sec.querySelector('#btn-insp-test-node').addEventListener('click', () => testSingleNode(node));
      els.inspBody.appendChild(sec);
    }
  }

  function openStudioModal(nodeId) {
    const node = store.getNode(nodeId);
    if (!node) return;
    const schema = state.schemaById.get(node.type);
    const accent = schema ? (schema.accentColor || '#6366f1') : '#f59e0b';
    els.studioCatPill.textContent = schema ? schema.category : 'Ghost Node';
    els.studioCatPill.style.color = accent;
    els.studioCatPill.style.background = hexToRgba(accent, 0.14);
    els.studioCatPill.style.borderColor = hexToRgba(accent, 0.34);
    els.studioTitle.textContent = node.label || (schema ? schema.displayName : node.type);
    els.studioType.textContent = node.type;
    els.studioNodeId.textContent = node.id;

    els.studioContextList.innerHTML = '';
    const varSection = document.createElement('div');
    varSection.className = 'cat-heading';
    varSection.textContent = 'Workflow Variables';
    els.studioContextList.appendChild(varSection);
    const vars = Object.entries((store.workflow && store.workflow.variables) || {});
    if (vars.length === 0) {
      els.studioContextList.innerHTML += '<div class="empty-note">No variables defined.</div>';
    } else {
      for (const [k, def] of vars) {
        const chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'context-chip';
        chip.innerHTML = `<span class="context-chip-expr">{{ vars.${escapeHtml(k)} }}</span><span class="context-chip-meta">${escapeHtml(def.type)} · default: ${escapeHtml(String(def.default))}</span>`;
        chip.addEventListener('click', () => insertIntoActiveInput(`vars.${k}`));
        els.studioContextList.appendChild(chip);
      }
    }

    const fnSection = document.createElement('div');
    fnSection.className = 'cat-heading';
    fnSection.textContent = 'Live Game Helpers';
    els.studioContextList.appendChild(fnSection);
    const gs = state.game || {};
    for (const h of [
      { expr: 'leves.allowances', meta: `Leve Allowances -> ${gs.leveAllowances ?? 'live'}` },
      { expr: 'inventory.count(36116, true)', meta: 'Inventory count for Item ID' },
      { expr: '!character.isOccupied', meta: `Character free -> ${gs.isOccupied !== undefined ? !gs.isOccupied : 'live'}` },
      { expr: '!character.isInCombat', meta: `Out of combat -> ${gs.isInCombat !== undefined ? !gs.isInCombat : 'live'}` },
      { expr: 'ui.addonVisible("Request")', meta: 'Check if UI addon is open' },
      { expr: 'world.territoryId', meta: `Current zone ID -> ${gs.territoryType ?? 'live'}` },
      { expr: 'character.gil', meta: `Current Gil -> ${gs.gil !== undefined ? Number(gs.gil).toLocaleString() : 'live'}` }
    ]) {
      const chip = document.createElement('button');
      chip.type = 'button';
      chip.className = 'context-chip';
      chip.innerHTML = `<span class="context-chip-expr">${escapeHtml(h.expr)}</span><span class="context-chip-meta">${escapeHtml(h.meta)}</span>`;
      chip.addEventListener('click', () => insertIntoActiveInput(h.expr));
      els.studioContextList.appendChild(chip);
    }

    if (schema && schema.supportsCompletionCondition === true) {
      const beforeSection = document.createElement('div');
      beforeSection.className = 'cat-heading';
      beforeSection.textContent = 'Pre-Action Baseline ($before)';
      els.studioContextList.appendChild(beforeSection);
      for (const b of [
        { expr: '$before.leveAllowances', meta: 'Allowances captured before action' },
        { expr: '$before.acceptedLeves', meta: 'Accepted leves before action' },
        { expr: '$before.gil', meta: 'Gil balance before action' },
        { expr: '$before.isOccupied', meta: 'Occupied flag before action' },
        { expr: '$before.visibleAddons', meta: 'Visible addons list before action' }
      ]) {
        const chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'context-chip';
        chip.innerHTML = `<span class="context-chip-expr">${escapeHtml(b.expr)}</span><span class="context-chip-meta">${escapeHtml(b.meta)}</span>`;
        chip.addEventListener('click', () => insertIntoActiveInput(b.expr));
        els.studioContextList.appendChild(chip);
      }
    }

    els.studioParamsBody.innerHTML = '';
    const onAnyChange = () => {
      const updated = store.getNode(node.id);
      if (updated) els.studioTitle.textContent = updated.label || (schema ? schema.displayName : updated.type);
      updateNodeCardInPlace(node.id);
      if (getSingleSelectedNodeId() === node.id && !isEditableElement(document.activeElement)) renderInspector();
    };
    buildParameterFormControls(els.studioParamsBody, node, schema, {
      onAnyChange,
      showQuickVarChips: false,
      onRefreshForm: () => openStudioModal(node.id),
      onOpenCompletion: () => openStudioModal(node.id)
    });
    buildResilienceForm(els.studioParamsBody, node, { onAnyChange });
    buildCompletionForm(els.studioParamsBody, node, schema, { onAnyChange, onRefresh: () => openStudioModal(node.id) });
    renderStudioOutput(node.id);
    els.studioBackdrop.classList.remove('hidden');
  }

  function renderStudioOutput(nodeId) {
    const pin = getEffectivePin(nodeId);
    els.studioPinStatus.textContent = pin ? `${String(pin.status).toUpperCase()} · ${Math.round(pin.elapsedMs || 0)}ms` : 'IDLE';
    els.studioOutputBody.innerHTML = `<pre class="pin-pre" style="max-height:none;flex:1;">${escapeHtml(pin ? JSON.stringify(pin, null, 2) : 'Click "Test This Node" to execute this node live against FFXIV.')}</pre>`;
  }

  return {
    renderGameStatePanel,
    closeExprAutocomplete,
    renderInspector,
    openStudioModal,
    renderStudioOutput
  };
}
