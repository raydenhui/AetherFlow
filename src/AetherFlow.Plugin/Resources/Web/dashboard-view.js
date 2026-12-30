import {
  computeExecutionStats,
  filterAndSortExecutions,
  filterAndSortWorkflows,
  formatDurationMs,
  formatRelativeTime
} from './graph-store.js';
import {
  buildNodeCatalogItem,
  buildNodeExampleSnippet,
  buildSampleNodeId,
  filterExpressionCatalog,
  groupNodeCatalog
} from './node-catalog.js';
import {
  escapeHtml,
  formatTriggerSource,
  hexToRgba
} from './studio-helpers.js';

export function createDashboardView(ctx) {
  const {
    $,
    addCtxHeader,
    addCtxItem,
    addCtxSep,
    addNodeCentered,
    copyText,
    copyWorkflowShareCode,
    deleteExecutionRecord,
    duplicateWorkflowById,
    els,
    exportExecutionJson,
    loadExecutionDetail,
    openWorkflowRowContextMenu,
    refreshWorkflowList,
    renderCanvas,
    requestDeleteWorkflow,
    selectNode,
    showContextMenuAt,
    showToast,
    showView,
    state,
    store,
    t,
    tNode,
    updateExecutionBadge
  } = ctx;

  function renderHistoryPane() {
    els.consoleHistoryPane.innerHTML = '';
    const head = document.createElement('div');
    head.className = 'console-history-head';
    head.innerHTML = `
      <span class="mono" style="font-size:11px;color:var(--muted);">${state.history.length} recent run(s)</span>
      <button type="button" class="btn btn-ghost btn-xs btn-view-full-history">View Full History &rarr;</button>
    `;
    head.querySelector('.btn-view-full-history').addEventListener('click', () => {
      state.execWorkflowFilter = (store.workflow && store.workflow.id) || '';
      state.execPageLimit = 50;
      showView('executions');
    });
    els.consoleHistoryPane.appendChild(head);

    if (!state.history || state.history.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'empty-note';
      empty.textContent = 'No completed runs recorded yet.';
      els.consoleHistoryPane.appendChild(empty);
      return;
    }

    const ordered = filterAndSortExecutions(state.history);
    for (const run of ordered.slice(0, 30)) {
      const st = String(run.status || '').toUpperCase();
      const tone = st === 'COMPLETED' ? 'INFO' : (st === 'ABORTED' ? 'WARN' : 'ERROR');
      const time = run.startedAtUtc ? new Date(run.startedAtUtc).toTimeString().slice(0, 8) : '--:--:--';
      const row = document.createElement('div');
      row.className = `log-row log-${tone}`;
      row.innerHTML = `
        <div class="log-row-meta">
          <span class="log-level">${escapeHtml(st)} · ${escapeHtml(run.workflowName || run.workflowId || '')}</span>
          <span class="log-time">${escapeHtml(time)}</span>
        </div>
        <div class="log-msg">Run ${escapeHtml(run.runId || '')} · ${run.stepsExecuted || 0} steps · ${escapeHtml(formatDurationMs(run.durationMs))}${run.statusReason ? ` — ${escapeHtml(run.statusReason)}` : ''}</div>
      `;
      els.consoleHistoryPane.appendChild(row);
    }
  }

  function renderExecutionsView() {
    const runs = Array.isArray(state.history) ? state.history : [];
    updateExecutionBadge();

    const stats = computeExecutionStats(runs);
    els.execStatTotal.textContent = String(stats.total);
    els.execStatCompleted.textContent = String(stats.completed);
    els.execStatFaulted.textContent = String(stats.faulted);
    els.execStatAborted.textContent = String(stats.aborted);

    document.querySelectorAll('[data-exec-stat]').forEach((b) => b.classList.toggle('active', b.dataset.execStat === state.execStatusFilter));
    document.querySelectorAll('[data-exec-filter]').forEach((b) => {
      const active = b.dataset.execFilter === state.execStatusFilter;
      b.classList.toggle('active', active);
      b.setAttribute('aria-selected', active ? 'true' : 'false');
    });

    const persistTag = state.historyPersistEnabled ? 'stored' : 'in-memory';
    els.execRetentionPill.textContent = `${state.historyTotalCount} / ${state.historyMaxRecords} ${persistTag}`;

    // Populate workflow dropdown including deleted workflow IDs found in history
    const knownWfIds = new Set((state.workflows || []).map((w) => w.id));
    const wfLabels = new Map();
    for (const w of state.workflows || []) wfLabels.set(w.id, w.name || w.id);
    for (const r of runs) {
      if (r && r.workflowId && !wfLabels.has(r.workflowId)) {
        wfLabels.set(r.workflowId, `${r.workflowName || r.workflowId} (deleted)`);
      }
    }
    const prevWf = state.execWorkflowFilter;
    els.execWfFilter.innerHTML = '<option value="">All Workflows</option>';
    for (const [id, label] of Array.from(wfLabels.entries()).sort((a, b) => a[1].localeCompare(b[1]))) {
      const opt = document.createElement('option');
      opt.value = id;
      opt.textContent = label;
      if (id === prevWf) opt.selected = true;
      els.execWfFilter.appendChild(opt);
    }
    if (prevWf && !wfLabels.has(prevWf)) {
      const opt = document.createElement('option');
      opt.value = prevWf;
      opt.textContent = `${prevWf} (deleted)`;
      opt.selected = true;
      els.execWfFilter.appendChild(opt);
    }

    const filtered = filterAndSortExecutions(runs, {
      search: state.execSearch,
      status: state.execStatusFilter,
      workflowId: state.execWorkflowFilter
    });

    els.execList.innerHTML = '';
    if (filtered.length === 0) {
      els.execList.innerHTML = `<div class="empty-note">${runs.length === 0 ? 'No workflow executions recorded yet. Run a workflow to inspect traces and logs here.' : 'No executions match the current filters.'}</div>`;
      els.execLoadMoreWrap.classList.add('hidden');
      return;
    }

    const visible = filtered.slice(0, state.execPageLimit);
    for (const run of visible) {
      const st = String(run.status || 'completed').toLowerCase();
      const isExpanded = state.expandedRunIds.has(run.runId);
      const wfExists = knownWfIds.has(run.workflowId);
      const triggerLabel = formatTriggerSource(run.triggerSource, run.triggerId);
      const startedTitle = run.startedAtUtc ? new Date(run.startedAtUtc).toLocaleString() : '';
      const relTime = run.startedAtUtc ? formatRelativeTime(run.startedAtUtc) : '';
      const errText = run.errorCode ? `${run.errorCode}${run.failedNodeId ? ` @ ${run.failedNodeId}` : ''}` : '';

      const card = document.createElement('div');
      card.className = `exec-card${isExpanded ? ' is-expanded' : ''}`;
      card.dataset.runId = run.runId;

      const row = document.createElement('div');
      row.className = 'exec-row';
      row.innerHTML = `
        <div class="exec-row-main">
          <span class="exec-status-pill is-${escapeHtml(st)}">${escapeHtml(st)}</span>
          <div class="exec-title-block">
            <div class="exec-title-line">
              <span class="exec-wf-name">${escapeHtml(run.workflowName || run.workflowId)}</span>
              <span class="exec-wf-id">${escapeHtml(run.workflowId)}${wfExists ? '' : ' (deleted)'}</span>
              <span class="exec-trigger-pill">${escapeHtml(triggerLabel)}</span>
              ${errText ? `<span class="exec-error-pill" title="${escapeHtml(run.statusReason || errText)}">${escapeHtml(errText)}</span>` : ''}
            </div>
            <div class="exec-meta-line">
              <span class="mono">Run ${escapeHtml(run.runId)}</span>
              <span class="tabular">${escapeHtml(formatDurationMs(run.durationMs))}</span>
              <span class="tabular">${run.stepsExecuted || 0} steps${run.nodeCount ? ` · ${run.nodeCount} nodes` : ''}</span>
              <span title="${escapeHtml(startedTitle)}">${escapeHtml(relTime)}${startedTitle ? ` (${escapeHtml(startedTitle)})` : ''}</span>
            </div>
          </div>
        </div>
        <div class="exec-row-actions">
          <button type="button" class="btn btn-xs btn-exec-open" ${wfExists ? '' : 'disabled title="Workflow was deleted"'}>Open Workflow</button>
          <button type="button" class="btn btn-ghost btn-xs btn-exec-del" title="Delete this execution record">Delete</button>
        </div>
      `;

      row.addEventListener('click', (e) => {
        if (e.target.closest('button')) return;
        if (state.expandedRunIds.has(run.runId)) {
          state.expandedRunIds.delete(run.runId);
          renderExecutionsView();
        } else {
          state.expandedRunIds.add(run.runId);
          renderExecutionsView();
          loadExecutionDetail(run.runId);
        }
      });

      row.querySelector('.btn-exec-open').addEventListener('click', (e) => {
        e.stopPropagation();
        if (wfExists) showView('editor', run.workflowId);
      });
      row.querySelector('.btn-exec-del').addEventListener('click', (e) => {
        e.stopPropagation();
        deleteExecutionRecord(run.runId);
      });

      card.appendChild(row);

      if (isExpanded) {
        card.appendChild(buildExecutionDetailPanel(run, wfExists));
      }

      els.execList.appendChild(card);
    }

    if (filtered.length > state.execPageLimit) {
      els.execLoadMoreWrap.classList.remove('hidden');
      els.execBtnLoadMore.textContent = `Load More (${filtered.length - state.execPageLimit} remaining)`;
    } else {
      els.execLoadMoreWrap.classList.add('hidden');
    }
  }

  function buildExecutionDetailPanel(run, wfExists) {
    const panel = document.createElement('div');
    panel.className = 'exec-detail';

    if (state.historyLoadingIds.has(run.runId)) {
      panel.innerHTML = '<div class="empty-note">Loading execution trace and logs...</div>';
      return panel;
    }

    const errMsg = state.historyErrorById.get(run.runId);
    if (errMsg) {
      panel.innerHTML = `<div class="low-settle-hint"><strong>Record expired or unavailable:</strong> ${escapeHtml(errMsg)}</div>`;
      return panel;
    }

    const detail = state.historyDetailsById.get(run.runId);
    if (!detail) {
      panel.innerHTML = '<div class="empty-note">Loading execution details...</div>';
      return panel;
    }

    const trace = Array.isArray(detail.trace) ? detail.trace : [];
    const logs = Array.isArray(detail.logs) ? detail.logs : [];
    const vars = detail.finalVariables && typeof detail.finalVariables === 'object' ? detail.finalVariables : {};
    const activeTab = state.execDetailTabByRun.get(run.runId) || 'trace';

    const tabBar = document.createElement('div');
    tabBar.className = 'exec-detail-tabs';
    tabBar.innerHTML = `
      <div class="seg-tabs">
        <button type="button" class="seg-tab ${activeTab === 'trace' ? 'active' : ''}" data-etab="trace">Node Trace (${trace.length})</button>
        <button type="button" class="seg-tab ${activeTab === 'logs' ? 'active' : ''}" data-etab="logs">Logs (${logs.length})</button>
        <button type="button" class="seg-tab ${activeTab === 'details' ? 'active' : ''}" data-etab="details">Details &amp; Variables</button>
      </div>
      <button type="button" class="btn btn-xs btn-exec-export">Export JSON</button>
    `;
    tabBar.querySelectorAll('[data-etab]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.execDetailTabByRun.set(run.runId, btn.dataset.etab);
        renderExecutionsView();
      });
    });
    tabBar.querySelector('.btn-exec-export').addEventListener('click', () => exportExecutionJson(run.runId));
    panel.appendChild(tabBar);

    if (activeTab === 'trace') {
      if (detail.traceTruncated) {
        const notice = document.createElement('div');
        notice.className = 'low-settle-hint';
        notice.textContent = 'Trace truncated to 500 steps (first 50 + latest 450 steps preserved).';
        panel.appendChild(notice);
      }
      const list = document.createElement('div');
      list.className = 'exec-trace-list';
      if (trace.length === 0) {
        list.innerHTML = '<div class="empty-note">No node steps recorded for this run.</div>';
      } else {
        const maxElapsed = Math.max(1, ...trace.map((s) => Number(s.elapsedMs) || 0));
        const knownWfIds = new Set((state.workflows || []).map((w) => w.id));
        for (const step of trace) {
          const pct = Math.max(4, Math.min(100, Math.round(((Number(step.elapsedMs) || 0) / maxElapsed) * 100)));
          const isFault = String(step.status || '').toLowerCase() === 'faulted';
          const depth = Math.min(6, Math.max(0, Number(step.depth) || 0));
          const indentPx = depth * 16;
          const targetWfId = step.workflowId || run.workflowId;
          const targetWfExists = knownWfIds.has(targetWfId);
          const stepEl = document.createElement('div');
          stepEl.className = `exec-trace-row${depth > 0 ? ' is-nested' : ''}`;
          if (indentPx > 0) stepEl.style.marginLeft = `${indentPx}px`;
          const hasOutputs = step.outputs && Object.keys(step.outputs).length > 0;
          const wfBadge = depth > 0 && step.workflowId
            ? `<span class="exec-trace-wf-pill" title="Sub-workflow depth ${depth}">${escapeHtml(step.workflowId)}</span>`
            : '';
          stepEl.innerHTML = `
            <div class="exec-trace-top">
              <div class="exec-trace-left">
                <span class="exec-trace-seq">#${step.seq}</span>
                <span class="exec-status-pill is-${isFault ? 'faulted' : 'completed'}">${escapeHtml(step.status)}</span>
                ${wfBadge}
                <strong>${escapeHtml(step.nodeLabel || step.nodeId)}</strong>
                <span class="exec-wf-id">${escapeHtml(step.nodeId)}${step.nodeType ? ` · ${escapeHtml(step.nodeType)}` : ''}</span>
              </div>
              <div class="exec-row-actions">
                <span class="mono tabular" style="font-size:11px;color:var(--muted);">${escapeHtml(formatDurationMs(step.elapsedMs))}</span>
                <button type="button" class="btn btn-ghost btn-xs btn-focus-node" ${targetWfExists ? '' : 'disabled title="Workflow was deleted"'}>Focus Node</button>
              </div>
            </div>
            <div class="exec-trace-bar-track"><div class="exec-trace-bar-fill ${isFault ? 'is-faulted' : ''}" style="width:${pct}%;"></div></div>
            ${step.errorMessage ? `<div class="exec-trace-err"><strong>[${escapeHtml(step.errorCode || 'FAULT')}]</strong> ${escapeHtml(step.errorMessage)}</div>` : ''}
            ${hasOutputs ? `<details><summary class="mono" style="font-size:11px;color:var(--muted);cursor:pointer;">Outputs (${Object.keys(step.outputs).length})</summary><pre class="exec-pre" style="margin-top:6px;">${escapeHtml(JSON.stringify(step.outputs, null, 2))}</pre></details>` : ''}
          `;
          stepEl.querySelector('.btn-focus-node').addEventListener('click', async () => {
            if (!targetWfExists) return;
            await showView('editor', targetWfId);
            if (store.getNode(step.nodeId)) {
              selectNode(step.nodeId, true);
              renderCanvas();
            }
          });
          list.appendChild(stepEl);
        }
      }
      panel.appendChild(list);
    } else if (activeTab === 'logs') {
      const logFilter = state.execLogFilterByRun.get(run.runId) || 'all';
      const filteredLogs = logFilter === 'warn'
        ? logs.filter((l) => ['WARN', 'ERROR'].includes(String(l.level || '').toUpperCase()))
        : logs;

      const bar = document.createElement('div');
      bar.className = 'exec-log-toolbar';
      bar.innerHTML = `
        <div class="filter-pills">
          <button type="button" class="filter-pill ${logFilter === 'all' ? 'active' : ''}" data-elog="all">All (${logs.length})</button>
          <button type="button" class="filter-pill ${logFilter === 'warn' ? 'active' : ''}" data-elog="warn">Warn &amp; Error</button>
        </div>
        <button type="button" class="btn btn-xs btn-copy-run-logs">Copy Logs</button>
      `;
      bar.querySelectorAll('[data-elog]').forEach((b) => {
        b.addEventListener('click', () => {
          state.execLogFilterByRun.set(run.runId, b.dataset.elog);
          renderExecutionsView();
        });
      });
      bar.querySelector('.btn-copy-run-logs').addEventListener('click', () => {
        const text = filteredLogs
          .map((l) => `${l.timestampUtc || ''} [${l.level || 'INFO'}]${l.nodeId ? ` [${l.nodeId}]` : ''} ${l.message || ''}`)
          .join('\n');
        copyText(text);
      });
      panel.appendChild(bar);

      if (detail.logsTruncated) {
        const notice = document.createElement('div');
        notice.className = 'low-settle-hint';
        notice.textContent = 'Run logs truncated to configured Max Logs Per Run limit.';
        panel.appendChild(notice);
      }

      const logBox = document.createElement('pre');
      logBox.className = 'exec-pre';
      logBox.textContent = filteredLogs.length === 0
        ? 'No matching log entries.'
        : filteredLogs.map((l) => {
            const ts = l.timestampUtc ? new Date(l.timestampUtc).toTimeString().slice(0, 8) : '--:--:--';
            return `${ts} [${String(l.level || 'INFO').toUpperCase()}]${l.nodeId ? ` [${l.nodeId}]` : ''} ${l.message || ''}`;
          }).join('\n');
      panel.appendChild(logBox);
    } else {
      const varEntries = Object.entries(vars);
      const metaBox = document.createElement('div');
      metaBox.innerHTML = `
        <div class="exec-meta-line" style="margin-bottom:8px;">
          <span><strong>Run ID:</strong> <span class="mono">${escapeHtml(run.runId)}</span></span>
          <span><strong>Trigger:</strong> ${escapeHtml(formatTriggerSource(run.triggerSource, run.triggerId))}</span>
          <span><strong>Started:</strong> ${escapeHtml(run.startedAtUtc ? new Date(run.startedAtUtc).toLocaleString() : '—')}</span>
          <span><strong>Finished:</strong> ${escapeHtml(run.finishedAtUtc ? new Date(run.finishedAtUtc).toLocaleString() : '—')}</span>
          <span><strong>Reason:</strong> ${escapeHtml(run.statusReason || '—')}</span>
        </div>
        ${varEntries.length === 0
          ? '<div class="empty-note">No workflow variables recorded.</div>'
          : `<table class="exec-vars-table"><thead><tr><th>Variable</th><th>Final Value</th></tr></thead><tbody>${varEntries.map(([k, v]) => `<tr><td class="mono">${escapeHtml(k)}</td><td class="mono">${escapeHtml(typeof v === 'object' && v !== null ? JSON.stringify(v) : String(v ?? ''))}</td></tr>`).join('')}</tbody></table>`}
      `;
      panel.appendChild(metaBox);
    }

    return panel;
  }

  function renderDashboard() {
    const list = state.workflows || [];
    els.navWfCount.textContent = String(list.length);

    const total = list.length;
    const validCount = list.filter((w) => w.healthStatus === 'valid').length;
    const warnCount = list.filter((w) => w.healthStatus === 'warnings').length;
    const invCount = list.filter((w) => w.healthStatus === 'invalid').length;

    els.statTotal.textContent = String(total);
    els.statValid.textContent = String(validCount);
    els.statWarn.textContent = String(warnCount);
    els.statInvalid.textContent = String(invCount);

    document.querySelectorAll('[data-stat-filter]').forEach((c) => c.classList.toggle('active', c.dataset.statFilter === state.dashFilter));
    document.querySelectorAll('[data-dash-filter]').forEach((p) => {
      const active = p.dataset.dashFilter === state.dashFilter;
      p.classList.toggle('active', active);
      p.setAttribute('aria-selected', active ? 'true' : 'false');
    });
    els.dashViewList.classList.toggle('active', state.dashView === 'list');
    els.dashViewGrid.classList.toggle('active', state.dashView === 'grid');
    els.dashWfList.className = `wf-collection mode-${state.dashView}`;

    const filtered = filterAndSortWorkflows(list, {
      filter: state.dashFilter,
      search: state.dashSearch,
      sort: state.dashSort
    });

    els.dashWfList.innerHTML = '';
    if (filtered.length === 0) {
      els.dashWfList.innerHTML = `<div class="empty-note" style="padding:24px;text-align:center;">${
        list.length === 0
          ? (state.connected ? 'No workflows yet. Create or import a workflow to get started.' : 'Connecting to AetherFlow plugin bridge...')
          : 'No workflows match the current filter.'
      }</div>`;
      return;
    }

    for (const wf of filtered) {
      const card = document.createElement('div');
      card.className = 'wf-card';

      let statusBadge = `<span class="chip chip-ok"><span class="chip-dot"></span>Valid</span>`;
      if (wf.healthStatus === 'invalid') {
        statusBadge = `<span class="chip chip-err"><span class="chip-dot"></span>Invalid · ${wf.errorCount} ${wf.errorCount === 1 ? 'Error' : 'Errors'}</span>`;
      } else if (wf.healthStatus === 'warnings') {
        statusBadge = `<span class="chip chip-warn"><span class="chip-dot"></span>Valid · ${wf.warningCount} ${wf.warningCount === 1 ? 'Warning' : 'Warnings'}</span>`;
      }

      const issueHintHtml = wf.firstIssueMessage
        ? `<div class="wf-card-issue ${wf.firstIssueSeverity === 'error' ? 'err' : 'warn'}">${escapeHtml(wf.firstIssueMessage)}</div>`
        : '';

      const packs = Array.isArray(wf.requiredPacks) && wf.requiredPacks.length > 0 ? wf.requiredPacks : ['core.builtin'];
      const updatedLabel = formatRelativeTime(wf.updatedAtUtc);

      card.innerHTML = `
        <div class="wf-card-main">
          <div class="wf-card-top">
            ${statusBadge}
            <span class="wf-card-name">${escapeHtml(wf.name)}</span>
            <span class="wf-card-id">${escapeHtml(wf.id)}</span>
          </div>
          <div class="wf-card-desc">${escapeHtml(wf.description || 'No description provided.')}</div>
          ${issueHintHtml}
          <div class="wf-card-meta">
            <span class="wf-meta-pill tabular">${wf.nodeCount || 0} nodes · ${wf.edgeCount || 0} wires</span>
            <span class="wf-meta-pill tabular">${wf.exposedVarCount || 0} HUD vars</span>
            <span class="wf-meta-pill mono" style="font-size:10.5px;">${escapeHtml(packs.join(', '))}</span>
            <span class="wf-meta-pill">Updated ${escapeHtml(updatedLabel)}</span>
          </div>
        </div>
        <div class="wf-card-actions">
          <button type="button" class="btn btn-primary btn-sm act-open">Open Editor</button>
          <button type="button" class="btn btn-run btn-sm act-run" ${!wf.canRun ? 'disabled title="Fix validation errors before running"' : ''}>Run</button>
          <button type="button" class="btn btn-ghost btn-sm act-share" title="${escapeHtml(t('share.copyShareCode', null, 'Copy Share Code (AF1)'))}">${escapeHtml(t('share.shareButton', null, 'Share'))}</button>
          <button type="button" class="btn btn-ghost btn-sm act-dup">Duplicate</button>
          <button type="button" class="btn btn-danger-soft btn-sm act-del" title="Hold Ctrl + Click to delete workflow">Delete</button>
        </div>
      `;

      card.addEventListener('click', (e) => {
        if (e.target.closest('button')) return;
        showView('editor', wf.id);
      });
      card.addEventListener('contextmenu', (e) => {
        e.preventDefault();
        e.stopPropagation();
        openWorkflowRowContextMenu(e.clientX, e.clientY, wf);
      });
      card.querySelector('.act-open').addEventListener('click', () => showView('editor', wf.id));
      card.querySelector('.act-run').addEventListener('click', () => showView('editor', wf.id, true));
      card.querySelector('.act-share').addEventListener('click', () => copyWorkflowShareCode(wf.id));
      card.querySelector('.act-dup').addEventListener('click', () => duplicateWorkflowById(wf.id));
      card.querySelector('.act-del').addEventListener('click', (e) => requestDeleteWorkflow(wf, e));

      els.dashWfList.appendChild(card);
    }
  }

  function getGroupIconSvg(iconKey) {
    if (iconKey === 'flow') {
      return '<svg class="ico" viewBox="0 0 24 24"><circle cx="6" cy="6" r="2.5"/><circle cx="18" cy="6" r="2.5"/><circle cx="12" cy="18" r="2.5"/><path d="M8.5 6h7M7.2 8.2l3.8 7.6M16.8 8.2L13 15.8"/></svg>';
    }
    if (iconKey === 'data') {
      return '<svg class="ico" viewBox="0 0 24 24"><ellipse cx="12" cy="5" rx="8" ry="3"/><path d="M4 5v6c0 1.66 3.58 3 8 3s8-1.34 8-3V5"/><path d="M4 11v6c0 1.66 3.58 3 8 3s8-1.34 8-3v-6"/></svg>';
    }
    if (iconKey === 'game') {
      return '<svg class="ico" viewBox="0 0 24 24"><rect x="3" y="4" width="18" height="14" rx="3"/><path d="M8 20h8M12 18v2M8 10h2M9 9v2M15 10h.01M17 12h.01"/></svg>';
    }
    if (iconKey === 'quest') {
      return '<svg class="ico" viewBox="0 0 24 24"><path d="M9 11l3 3L22 4"/><path d="M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11"/></svg>';
    }
    return '<svg class="ico" viewBox="0 0 24 24"><path d="M12 2L2 7l10 5 10-5-10-5z"/><path d="M2 17l10 5 10-5"/><path d="M2 12l10 5 10-5"/></svg>';
  }

  function miniPortToneClass(portId) {
    if (portId === 'exec.true') return 'is-true';
    if (portId === 'exec.false') return 'is-false';
    if (portId === 'exec.body') return 'is-body';
    if (portId === 'exec.done') return 'is-done';
    if (portId === 'exec.error') return 'is-error';
    return '';
  }

  function renderNodesCatalog() {
    const catalog = groupNodeCatalog(state.schemas, {
      search: state.nodesSearch,
      category: state.nodesCategory,
      includeStart: true
    });

    if (state.nodesCategory !== 'all' && !catalog.categories.some((c) => c.id === state.nodesCategory)) {
      state.nodesCategory = 'all';
      return renderNodesCatalog();
    }

    els.navNodesCount.textContent = String(catalog.totalCount);
    els.nodesTotalPill.textContent = `${catalog.filteredCount}${catalog.filteredCount !== catalog.totalCount ? ` / ${catalog.totalCount}` : ''} nodes`;

    // Category filter pills
    els.nodesCatPills.innerHTML = '';
    for (const cat of catalog.categories) {
      const pill = document.createElement('button');
      pill.type = 'button';
      pill.role = 'tab';
      const isActive = state.nodesCategory === cat.id;
      pill.className = `nodes-cat-pill${isActive ? ' active' : ''}`;
      pill.setAttribute('aria-selected', isActive ? 'true' : 'false');
      pill.innerHTML = `
        ${cat.accent ? `<span class="nodes-cat-dot" style="background:${escapeHtml(cat.accent)};"></span>` : ''}
        <span>${escapeHtml(cat.name)}</span>
        <span class="nodes-cat-count tabular">${cat.count}</span>
      `;
      pill.addEventListener('click', () => {
        state.nodesCategory = cat.id;
        renderNodesCatalog();
      });
      els.nodesCatPills.appendChild(pill);
    }

    const isSearching = state.nodesSearch.trim().length > 0;
    const activeCollapsed = isSearching ? state.searchCollapsedNodeGroups : state.collapsedNodeGroups;
    const allCollapsed = catalog.groups.length > 0 && catalog.groups.every((g) => activeCollapsed.has(g.id));
    els.btnNodesToggleAll.textContent = allCollapsed ? 'Expand All' : 'Collapse All';
    els.btnNodesToggleAll.disabled = catalog.groups.length === 0;

    els.nodesGroupList.innerHTML = '';
    if (catalog.groups.length === 0) {
      els.nodesGroupList.innerHTML = `<div class="empty-note" style="padding:28px;text-align:center;">${
        catalog.totalCount === 0
          ? (state.connected ? 'No node schemas registered yet.' : 'Connecting to AetherFlow plugin bridge...')
          : `No nodes match "${escapeHtml(state.nodesSearch)}".`
      }</div>`;
      return;
    }

    for (const group of catalog.groups) {
      const isCollapsed = activeCollapsed.has(group.id);
      const section = document.createElement('section');
      section.className = `node-group${isCollapsed ? ' collapsed' : ''}`;
      section.dataset.groupId = group.id;

      const head = document.createElement('button');
      head.type = 'button';
      head.className = 'node-group-head';
      head.setAttribute('aria-expanded', isCollapsed ? 'false' : 'true');
      head.innerHTML = `
        <span class="node-group-left">
          <span class="node-group-badge" style="color:${escapeHtml(group.accent)};background:${hexToRgba(group.accent, 0.14)};border-color:${hexToRgba(group.accent, 0.30)};">
            ${getGroupIconSvg(group.icon)}
          </span>
          <span class="node-group-title-wrap">
            <span class="node-group-name">${escapeHtml(group.name)}</span>
            <span class="node-group-tagline">${escapeHtml(group.tagline)}</span>
          </span>
        </span>
        <span class="node-group-right">
          <span class="node-group-count tabular">${group.count}</span>
          <svg class="ico node-group-chevron" viewBox="0 0 24 24"><polyline points="6 9 12 15 18 9"/></svg>
        </span>
      `;
      head.addEventListener('click', () => {
        if (activeCollapsed.has(group.id)) activeCollapsed.delete(group.id);
        else activeCollapsed.add(group.id);
        const nowCollapsed = activeCollapsed.has(group.id);
        section.classList.toggle('collapsed', nowCollapsed);
        head.setAttribute('aria-expanded', nowCollapsed ? 'false' : 'true');
        const everyCollapsed = catalog.groups.every((g) => activeCollapsed.has(g.id));
        els.btnNodesToggleAll.textContent = everyCollapsed ? 'Expand All' : 'Collapse All';
      });
      section.appendChild(head);

      const body = document.createElement('div');
      body.className = 'node-group-body';
      const inner = document.createElement('div');
      inner.className = 'node-group-inner';
      const grid = document.createElement('div');
      grid.className = 'node-card-grid';

      group.items.forEach((item, idx) => {
        const card = document.createElement('button');
        card.type = 'button';
        card.className = 'catalog-node-card';
        card.dataset.nodeType = item.typeId;
        card.style.setProperty('--card-accent', item.accentColor || group.accent);
        card.style.setProperty('--stagger-i', String(idx));

        const outPills = item.execOutputs.slice(0, 3).map((p) =>
          `<span class="mini-port-pill ${miniPortToneClass(p.id)}"><span class="mini-port-dot"></span>${escapeHtml(p.label)}</span>`
        ).join('');

        const localizedTitle = tNode(item.typeId, item.displayName);
        card.innerHTML = `
          <div class="catalog-node-head">
            <span class="catalog-node-name">${escapeHtml(localizedTitle)}</span>
            <span class="catalog-node-type">${escapeHtml(item.typeId)}</span>
          </div>
          <p class="catalog-node-desc">${escapeHtml(item.shortDesc)}</p>
          <div class="catalog-node-foot">
            <div class="catalog-port-pills">${outPills}</div>
            <span class="catalog-detail-cta">Details <span class="catalog-detail-arrow" aria-hidden="true">→</span></span>
          </div>
        `;
        card.addEventListener('click', () => openNodeDetailDrawer(item.typeId));
        card.addEventListener('contextmenu', (e) => {
          e.preventDefault();
          e.stopPropagation();
          showContextMenuAt(e.clientX, e.clientY, (menu) => {
            addCtxHeader(menu, localizedTitle, item.typeId);
            addCtxItem(menu, 'See Details', () => openNodeDetailDrawer(item.typeId, 'overview'));
            addCtxItem(menu, 'Outputs & Errors', () => openNodeDetailDrawer(item.typeId, 'outputs'));
            addCtxItem(menu, 'Copy Type ID', () => copyText(item.typeId));
            if (item.canAddToCanvas) {
              addCtxSep(menu);
              addCtxItem(menu, '+ Add to Canvas', () => {
                const schema = state.schemaById.get(item.typeId);
                if (schema) addSchemaToCanvasFromCatalog(schema);
              });
            }
          });
        });
        grid.appendChild(card);
      });

      inner.appendChild(grid);
      body.appendChild(inner);
      section.appendChild(body);
      els.nodesGroupList.appendChild(section);
    }
  }

  function renderMiniPreviewCardHtml(item) {
    const previewParams = item.parameters.slice(0, 3).map((p) => {
      const exVal = Object.prototype.hasOwnProperty.call(item.exampleConfig, p.key)
        ? item.exampleConfig[p.key]
        : p.defaultValue;
      const strVal = (exVal === '' || exVal === null || exVal === undefined) ? '""' : String(exVal);
      const isExpr = p.exprMode === 'raw' || strVal.includes('{{');
      return `
        <div class="nd-mini-param-row">
          <span style="color:var(--muted);">${escapeHtml(p.key)}</span>
          <span class="${isExpr ? 'nd-pill nd-pill-expr' : 'mono'}" style="max-width:168px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${escapeHtml(strVal)}</span>
        </div>`;
    }).join('');

    const inHtml = item.execInputs.length
      ? item.execInputs.map((p) => `<span class="nd-mini-port"><span class="nd-mini-dot"></span>${escapeHtml(p.label)}</span>`).join('')
      : '<span style="font-size:10px;color:var(--muted);">Entry</span>';
    const outHtml = item.execOutputs.map((p) =>
      `<span class="nd-mini-port ${miniPortToneClass(p.id)}">${escapeHtml(p.label)}<span class="nd-mini-dot"></span></span>`
    ).join('');

    return `
      <div class="nd-preview-stage">
        <div class="nd-mini-node">
          <div class="nd-mini-accent" style="background:${escapeHtml(item.accentColor)};"></div>
          <div class="nd-mini-head">
            <div>
              <div class="nd-mini-title">${escapeHtml(item.displayName)}</div>
              <div class="nd-mini-type">${escapeHtml(item.typeId)}</div>
            </div>
            <span class="nd-cat-badge">${escapeHtml(item.category)}</span>
          </div>
          ${previewParams ? `<div class="nd-mini-params">${previewParams}</div>` : ''}
          <div class="nd-mini-ports">
            <div class="nd-mini-port-col">${inHtml}</div>
            <div class="nd-mini-port-col right">${outHtml}</div>
          </div>
        </div>
      </div>
    `;
  }

  function renderExprModePillHtml(exprMode) {
    if (exprMode === 'raw') return '<span class="nd-pill nd-pill-raw" title="Raw expression (no {{ }})">Raw Expr</span>';
    if (exprMode === 'template') return '<span class="nd-pill nd-pill-expr" title="Literal or {{ expr }}">{{ }}</span>';
    return '<span class="nd-pill" title="Fixed literal">Fixed</span>';
  }

  function saveDrawerTriggerFocus() {
    const active = document.activeElement;
    if (active && active !== document.body && !els.nodeDetailBackdrop.contains(active) && !els.exprRefBackdrop.contains(active)) {
      state.lastDrawerTriggerEl = active;
    }
  }

  function restoreDrawerTriggerFocus() {
    const trigger = state.lastDrawerTriggerEl;
    state.lastDrawerTriggerEl = null;
    if (trigger && trigger.isConnected && typeof trigger.focus === 'function') {
      trigger.focus();
    }
  }

  function trapFocusInContainer(e, container) {
    if (e.key !== 'Tab' || !container) return;
    const focusables = [...container.querySelectorAll('button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])')]
      .filter((el) => !el.classList.contains('hidden') && el.offsetParent !== null);
    if (focusables.length === 0) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (e.shiftKey) {
      if (document.activeElement === first || !container.contains(document.activeElement)) {
        e.preventDefault();
        last.focus();
      }
    } else if (document.activeElement === last || !container.contains(document.activeElement)) {
      e.preventDefault();
      first.focus();
    }
  }

  async function addSchemaToCanvasFromCatalog(schema) {
    if (!schema || schema.typeId === 'core.start') return;
    if (state.activeView !== 'editor') {
      let targetId = state.activeWorkflowId || (store.workflow && store.workflow.id) || (state.workflows[0] && state.workflows[0].id);
      if (!targetId && state.connected) {
        await refreshWorkflowList();
        targetId = state.workflows[0] && state.workflows[0].id;
      }
      if (!targetId) {
        showToast('No workflows yet — create a workflow first to add nodes');
        return;
      }
      await showView('editor', targetId, false, { syncFit: true });
    }
    if (store.workflow) {
      addNodeCentered(schema);
    } else {
      showToast('No workflows yet — create a workflow first to add nodes');
    }
  }

  function openNodeDetailDrawer(typeId, tab = 'overview') {
    saveDrawerTriggerFocus();
    state.detailNodeTypeId = typeId;
    state.detailTab = tab;
    renderNodeDetailDrawer();
    const backdrop = els.nodeDetailBackdrop;
    backdrop.classList.remove('hidden');
    backdrop.classList.add('is-entering');
    requestAnimationFrame(() => {
      requestAnimationFrame(() => backdrop.classList.remove('is-entering'));
    });
    els.btnCloseNd.focus();
  }

  function closeNodeDetailDrawer({ restoreFocus = true } = {}) {
    els.nodeDetailBackdrop.classList.add('hidden');
    els.nodeDetailBackdrop.classList.remove('is-entering');
    if (restoreFocus) restoreDrawerTriggerFocus();
  }

  function renderNodeDetailDrawer() {
    const schema = state.schemaById.get(state.detailNodeTypeId);
    const item = schema ? buildNodeCatalogItem(schema) : null;
    if (!item) {
      closeNodeDetailDrawer();
      return;
    }

    els.ndCatBadge.innerHTML = `<span class="nd-cat-dot" style="background:${escapeHtml(item.accentColor)};"></span>${escapeHtml(item.category)}`;
    els.ndTypeCopy.textContent = item.typeId;
    els.ndTitle.textContent = tNode(item.typeId, item.displayName);
    els.btnNdAddCanvas.classList.toggle('hidden', !item.canAddToCanvas);

    document.querySelectorAll('[data-nd-tab]').forEach((btn) => {
      const active = btn.dataset.ndTab === state.detailTab;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', active ? 'true' : 'false');
    });

    const body = els.ndBody;
    body.innerHTML = '';

    if (state.detailTab === 'overview') {
      const portsHtml = [
        ...item.execInputs.map((p) => ({ dir: 'In', ...p })),
        ...item.execOutputs.map((p) => ({ dir: 'Out', ...p }))
      ].map((p) => `
        <div class="nd-item-card">
          <div class="nd-item-top">
            <span class="nd-mini-port ${miniPortToneClass(p.id)}"><span class="nd-mini-dot"></span>${escapeHtml(p.label)}</span>
            <span class="nd-item-badges">
              <span class="nd-pill">${escapeHtml(p.dir)}</span>
              <span class="nd-pill">${escapeHtml(p.id)}</span>
            </span>
          </div>
          <div class="nd-item-desc">${escapeHtml(p.desc)}</div>
        </div>
      `).join('');

      const paramsHtml = item.parameters.length
        ? item.parameters.map((p) => `
            <div class="nd-item-card">
              <div class="nd-item-top">
                <span class="nd-item-key">${escapeHtml(p.key)}</span>
                <span class="nd-item-badges">
                  ${renderExprModePillHtml(p.exprMode)}
                  <span class="nd-pill">${escapeHtml(p.typeLabel)}</span>
                </span>
              </div>
              ${p.desc ? `<div class="nd-item-desc">${escapeHtml(p.desc)}</div>` : ''}
              <div class="nd-item-default">Default: ${p.defaultValue === '' ? '""' : escapeHtml(String(p.defaultValue))}${p.visibleWhen && p.visibleWhen.paramKey && Array.isArray(p.visibleWhen.values) ? ` · Shown when ${escapeHtml(p.visibleWhen.paramKey)} = ${escapeHtml(p.visibleWhen.values.join(' | '))}` : ''}</div>
            </div>
          `).join('')
        : '<div class="empty-note">No configurable parameters.</div>';

      body.innerHTML = `
        ${renderMiniPreviewCardHtml(item)}
        <p class="nd-summary">${escapeHtml(item.description)}</p>
        ${item.tip ? `<div class="nd-tip"><strong>Tip:</strong> ${escapeHtml(item.tip)}</div>` : ''}
        <div class="nd-section">
          <h3 class="nd-section-title">Parameters (${item.parameters.length})</h3>
          <div class="nd-row-list">${paramsHtml}</div>
        </div>
        <div class="nd-section">
          <h3 class="nd-section-title">Execution Ports</h3>
          <div class="nd-row-list">${portsHtml}</div>
        </div>
      `;
    } else if (state.detailTab === 'outputs') {
      const sampleId = buildSampleNodeId(item.typeId);
      const outputsSec = document.createElement('div');
      outputsSec.className = 'nd-section';
      outputsSec.innerHTML = '<h3 class="nd-section-title">Runtime Outputs (Click to Copy)</h3>';
      if (item.outputs.length === 0) {
        outputsSec.innerHTML += '<div class="empty-note">Inspect live outputs in Pin Output after running or testing this node.</div>';
      } else {
        const list = document.createElement('div');
        list.className = 'nd-copy-list';
        for (const o of item.outputs) {
          const expr = `{{ nodes.${sampleId}.${o.copyKey || o.key} }}`;
          const btn = document.createElement('button');
          btn.type = 'button';
          btn.className = 'nd-copy-btn';
          btn.innerHTML = `
            <span class="nd-copy-expr">${escapeHtml(expr)}</span>
            <span class="nd-copy-meta">${escapeHtml(o.type)} · ${escapeHtml(o.desc)}</span>
          `;
          btn.addEventListener('click', () => copyText(expr, `Copied ${expr}`));
          list.appendChild(btn);
        }
        outputsSec.appendChild(list);
      }
      body.appendChild(outputsSec);

      const errSec = document.createElement('div');
      errSec.className = 'nd-section';
      const hasErrPort = item.execOutputs.some((p) => p.id === 'exec.error');
      const errChips = item.errors.length
        ? item.errors.map((e) => `<span class="nd-pill nd-pill-err">${escapeHtml(e)}</span>`).join('')
        : '<span class="nd-pill nd-pill-ok">No runtime faults</span>';
      errSec.innerHTML = `
        <h3 class="nd-section-title">Error Codes (vars.lastErrorCode)</h3>
        <div class="nd-chip-wrap">${errChips}</div>
        <div class="nd-item-desc">${
          hasErrPort
            ? 'Wire the OnError port to handle faults cleanly without stopping the workflow.'
            : 'Unhandled faults stop the active run or unwind to a parent sub-workflow.'
        }</div>
      `;
      body.appendChild(errSec);
    } else {
      const snippet = buildNodeExampleSnippet(item);
      const jsonSec = document.createElement('div');
      jsonSec.className = 'nd-section';
      jsonSec.innerHTML = `
        <h3 class="nd-section-title">Example Node JSON (schemaVersion: 1)</h3>
        <div class="nd-code-wrap">
          <pre class="nd-code">${escapeHtml(snippet)}</pre>
          <button type="button" class="btn btn-xs nd-code-copy">Copy</button>
        </div>
      `;
      jsonSec.querySelector('.nd-code-copy').addEventListener('click', () => copyText(snippet, 'Copied node JSON'));
      body.appendChild(jsonSec);
    }

    body.scrollTop = 0;
  }

  function openExprRefDrawer() {
    saveDrawerTriggerFocus();
    renderExprRefList();
    const backdrop = els.exprRefBackdrop;
    backdrop.classList.remove('hidden');
    backdrop.classList.add('is-entering');
    requestAnimationFrame(() => {
      requestAnimationFrame(() => backdrop.classList.remove('is-entering'));
    });
    els.exprRefSearch.focus();
  }

  function closeExprRefDrawer({ restoreFocus = true } = {}) {
    els.exprRefBackdrop.classList.add('hidden');
    els.exprRefBackdrop.classList.remove('is-entering');
    if (restoreFocus) restoreDrawerTriggerFocus();
  }

  function renderExprRefList() {
    const result = filterExpressionCatalog(state.expressionCatalog, {
      group: state.exprRefGroup,
      query: state.exprRefSearch
    });

    if (els.exprRefGroupPills) {
      els.exprRefGroupPills.innerHTML = '';
      for (const pill of result.groupPills) {
        const btn = document.createElement('button');
        btn.type = 'button';
        const active = pill.id.toLowerCase() === String(state.exprRefGroup || 'All').toLowerCase();
        btn.className = active ? 'cat-pill active' : 'cat-pill';
        btn.setAttribute('role', 'tab');
        btn.setAttribute('aria-selected', active ? 'true' : 'false');
        btn.textContent = `${pill.label} (${pill.count})`;
        btn.addEventListener('click', () => {
          state.exprRefGroup = pill.id;
          renderExprRefList();
        });
        els.exprRefGroupPills.appendChild(btn);
      }
    }

    const host = els.exprRefList;
    host.innerHTML = '';
    if (result.items.length === 0) {
      const emptyMsg = state.exprRefSearch
        ? `No expressions match "${escapeHtml(state.exprRefSearch)}" in ${escapeHtml(state.exprRefGroup)}.`
        : `No expressions registered in ${escapeHtml(state.exprRefGroup)} yet.`;
      host.innerHTML = `<div class="empty-note" style="text-align:center;padding:20px;">${emptyMsg}</div>`;
      return;
    }

    for (const sym of result.items) {
      const modeClass = sym.threadingMode === 'Micro-Dispatched'
        ? 'nd-pill-warn'
        : (sym.threadingMode === 'Pure' ? 'nd-pill-expr' : 'nd-pill-ok');
      const aliasHtml = sym.legacyAlias
        ? `<span class="nd-pill nd-pill-alias" title="Legacy alias still supported">Alias: ${escapeHtml(sym.legacyAlias)}()</span>`
        : '';
      const card = document.createElement('button');
      card.type = 'button';
      card.className = 'nd-copy-btn';
      card.title = sym.legacyAlias
        ? `Click to copy ${sym.example} (Legacy alias: ${sym.legacyAlias}())`
        : `Click to copy ${sym.example}`;
      card.innerHTML = `
        <div class="nd-item-top" style="width:100%;">
          <span class="nd-item-key">${escapeHtml(sym.signature)}</span>
          <span class="nd-item-badges">
            ${aliasHtml}
            <span class="nd-pill">${escapeHtml(sym.returnType)}</span>
            <span class="nd-pill ${modeClass}">${escapeHtml(sym.threadingMode)}</span>
          </span>
        </div>
        <div class="nd-item-desc">${escapeHtml(sym.description)}</div>
        <span class="nd-copy-expr" style="margin-top:2px;">${escapeHtml(sym.example)}</span>
      `;
      card.addEventListener('click', () => copyText(sym.example, `Copied ${sym.example}`));
      host.appendChild(card);
    }
  }

  return {
    renderHistoryPane,
    renderExecutionsView,
    renderDashboard,
    renderNodesCatalog,
    trapFocusInContainer,
    addSchemaToCanvasFromCatalog,
    openNodeDetailDrawer,
    closeNodeDetailDrawer,
    renderNodeDetailDrawer,
    openExprRefDrawer,
    closeExprRefDrawer,
    renderExprRefList
  };
}
