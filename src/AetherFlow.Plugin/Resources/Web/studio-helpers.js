// Pure zero-DOM escaping, formatting, and pin-resolution helpers shared by app.js and node --test suites.

import { resolveDebugFrameState } from './graph-store.js';

export function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({
    '&': '&amp;',
    '<': '&lt;',
    '>': '&gt;',
    '"': '&quot;',
    "'": '&#39;'
  }[c]));
}

export function cssEscape(value) {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return CSS.escape(String(value));
  }
  return String(value).replace(/([^\w-])/g, '\\$1');
}

export function hexToRgba(hex, alpha) {
  const clean = String(hex || '#6366f1').trim().replace('#', '');
  const full = clean.length === 3 ? clean.split('').map((c) => c + c).join('') : clean;
  if (!/^[0-9a-f]{6}$/i.test(full)) return `rgba(99, 102, 241, ${alpha})`;
  const num = parseInt(full, 16);
  return `rgba(${(num >> 16) & 255}, ${(num >> 8) & 255}, ${num & 255}, ${alpha})`;
}

export function formatTriggerSource(source, triggerId) {
  const s = String(source || 'manual').trim().toLowerCase();
  if (!s || s === 'manual') return 'Manual';
  if (s === 'command') return 'Command';
  if (s.startsWith('trigger:')) return triggerId ? `${s.slice(8)} (${triggerId})` : `Trigger: ${s.slice(8)}`;
  return source;
}

export function formatLiveVarDisplay(val) {
  if (val === null || val === undefined) return 'null';
  if (typeof val === 'object') {
    try {
      const json = JSON.stringify(val);
      return json.length > 48 ? `${json.slice(0, 45)}...` : json;
    } catch {
      return String(val);
    }
  }
  const s = String(val);
  return s.length > 48 ? `${s.slice(0, 45)}...` : s;
}

export function formatExtensionValue(val) {
  if (val === null || val === undefined) return 'null';
  if (typeof val === 'object') {
    if ('intValue' in val && val.kind === 'Int') return String(val.intValue);
    if ('doubleValue' in val && val.kind === 'Double') return Number(val.doubleValue).toFixed(2);
    if ('boolValue' in val && val.kind === 'Bool') return val.boolValue ? 'true' : 'false';
    if ('stringValue' in val && val.stringValue !== null && val.stringValue !== undefined) return String(val.stringValue);
    try {
      return JSON.stringify(val);
    } catch {
      return String(val);
    }
  }
  return String(val);
}

export function getEffectivePin(run, wfId, selectedCallStackIndex, testPins, nodeId) {
  const frameState = resolveDebugFrameState(run, wfId || '', selectedCallStackIndex);
  const pin = (frameState.nodePins && frameState.nodePins[nodeId]) || null;
  const st = String((run && run.status) || '').toLowerCase();
  if (st === 'paused' && frameState.activeNodeId === nodeId && frameState.isViewingActive) {
    return pin ? { ...pin, status: 'paused' } : { nodeId, status: 'paused', elapsedMs: 0, outputs: {} };
  }
  return pin || (testPins && testPins[nodeId]) || null;
}

export function normalizeLogEntry(entry, fallbackDate = new Date()) {
  if (!entry || typeof entry !== 'object') return null;
  const date = entry.timestampUtc ? new Date(entry.timestampUtc) : fallbackDate;
  const time = Number.isNaN(date.getTime())
    ? fallbackDate.toTimeString().slice(0, 8)
    : date.toTimeString().slice(0, 8);
  return {
    time,
    level: String(entry.level || 'INFO').toUpperCase(),
    nodeId: entry.nodeId || null,
    message: String(entry.message || '')
  };
}

export function matchesLogFilter(entry, levelFilter = 'all', searchText = '') {
  if (!entry) return false;
  const lvl = String(entry.level || 'INFO').toUpperCase();
  const mode = String(levelFilter || 'all').toLowerCase();
  if (mode === 'error' && lvl !== 'ERROR') return false;
  if (mode === 'warn' && lvl !== 'WARN' && lvl !== 'ERROR') return false;

  const q = String(searchText || '').trim().toLowerCase();
  if (!q) return true;
  return (
    String(entry.message || '').toLowerCase().includes(q) ||
    String(entry.nodeId || '').toLowerCase().includes(q) ||
    lvl.toLowerCase().includes(q)
  );
}

export function filterLogEntries(logs, levelFilter = 'all', searchText = '') {
  if (!Array.isArray(logs) || logs.length === 0) return [];
  return logs.filter((entry) => matchesLogFilter(entry, levelFilter, searchText));
}

export function formatLogsForClipboard(logs) {
  if (!Array.isArray(logs) || logs.length === 0) return '';
  return logs
    .map((entry) => {
      const nodePart = entry.nodeId ? ` [${entry.nodeId}]` : '';
      return `[${entry.time || ''}] [${String(entry.level || 'INFO').toUpperCase()}]${nodePart} ${String(entry.message || '')}`;
    })
    .join('\n');
}
