import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_STUDIO_SETTINGS,
  computeExecutionStats,
  filterAndSortExecutions,
  formatDurationMs,
  normalizeSettings
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

test('formatDurationMs formats milliseconds, seconds, minutes, and hours cleanly', () => {
  assert.equal(formatDurationMs(0), '0 ms');
  assert.equal(formatDurationMs(-5), '0 ms');
  assert.equal(formatDurationMs(NaN), '0 ms');
  assert.equal(formatDurationMs(420), '420 ms');
  assert.equal(formatDurationMs(1250), '1.25 s');
  assert.equal(formatDurationMs(15400), '15.4 s');
  assert.equal(formatDurationMs(95_000), '1m 35s');
  assert.equal(formatDurationMs(3_720_000), '1h 2m');
});

test('computeExecutionStats tallies total, completed, faulted, and aborted runs accurately', () => {
  const runs = [
    { runId: 'r1', status: 'Completed' },
    { runId: 'r2', status: 'completed' },
    { runId: 'r3', status: 'Faulted' },
    { runId: 'r4', status: 'Aborted' },
    null
  ];
  assert.deepEqual(computeExecutionStats(runs), {
    total: 4,
    completed: 2,
    faulted: 1,
    aborted: 1
  });
  assert.deepEqual(computeExecutionStats(null), { total: 0, completed: 0, faulted: 0, aborted: 0 });
});

test('filterAndSortExecutions filters by workflowId, status, and search query and sorts newest-first', () => {
  const runs = [
    { runId: 'r1', workflowId: 'wf-a', workflowName: 'Leve Turn-In', status: 'Completed', startedAtUtc: '2026-06-01T10:00:00Z' },
    { runId: 'r2', workflowId: 'wf-b', workflowName: 'Craft Loop', status: 'Faulted', errorCode: 'TIMEOUT', failedNodeId: 'n_handover', startedAtUtc: '2026-06-01T12:00:00Z' },
    { runId: 'r3', workflowId: 'wf-a', workflowName: 'Leve Turn-In', status: 'Aborted', statusReason: 'Emergency Stop', startedAtUtc: '2026-06-01T11:00:00Z' }
  ];

  // Default order: newest first (r2 -> r3 -> r1)
  assert.deepEqual(filterAndSortExecutions(runs).map((r) => r.runId), ['r2', 'r3', 'r1']);

  // Workflow filter
  assert.deepEqual(filterAndSortExecutions(runs, { workflowId: 'wf-a' }).map((r) => r.runId), ['r3', 'r1']);

  // Status filter
  assert.deepEqual(filterAndSortExecutions(runs, { status: 'faulted' }).map((r) => r.runId), ['r2']);

  // Search by errorCode / failedNodeId / statusReason
  assert.deepEqual(filterAndSortExecutions(runs, { search: 'timeout' }).map((r) => r.runId), ['r2']);
  assert.deepEqual(filterAndSortExecutions(runs, { search: 'n_handover' }).map((r) => r.runId), ['r2']);
  assert.deepEqual(filterAndSortExecutions(runs, { search: 'emergency' }).map((r) => r.runId), ['r3']);
});

test('normalizeSettings clamps maxExecutionHistoryRecords [10..1000] and maxLogsPerRunRecord [50..2000]', () => {
  assert.equal(DEFAULT_STUDIO_SETTINGS.persistExecutionHistory, true);
  assert.equal(DEFAULT_STUDIO_SETTINGS.maxExecutionHistoryRecords, 200);
  assert.equal(DEFAULT_STUDIO_SETTINGS.maxLogsPerRunRecord, 500);

  const low = normalizeSettings({ persistExecutionHistory: false, maxExecutionHistoryRecords: 3, maxLogsPerRunRecord: 10 });
  assert.equal(low.persistExecutionHistory, false);
  assert.equal(low.maxExecutionHistoryRecords, 10);
  assert.equal(low.maxLogsPerRunRecord, 50);

  const high = normalizeSettings({ maxExecutionHistoryRecords: 5000, maxLogsPerRunRecord: 99999 });
  assert.equal(high.maxExecutionHistoryRecords, 1000);
  assert.equal(high.maxLogsPerRunRecord, 2000);

  const zeroFallback = normalizeSettings({ maxExecutionHistoryRecords: 0, maxLogsPerRunRecord: 0 });
  assert.equal(zeroFallback.maxExecutionHistoryRecords, 200);
  assert.equal(zeroFallback.maxLogsPerRunRecord, 500);
});
