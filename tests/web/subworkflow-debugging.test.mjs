import test from 'node:test';
import assert from 'node:assert/strict';
import {
  formatScopedBreakpoint,
  hasScopedBreakpoint,
  resolveDebugFrameState,
  toggleScopedBreakpoint
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

test('formatScopedBreakpoint and hasScopedBreakpoint isolate identical nodeIds across root and child workflows', () => {
  assert.equal(formatScopedBreakpoint('wf-child', 'n_work'), 'wf-child:n_work');
  assert.equal(formatScopedBreakpoint('', 'n_work'), 'n_work');

  const bps = new Set(['n_work', 'wf-child:n_step']);
  // Bare "n_work" matches root (isRootWorkflow = true) ONLY — never child.
  assert.equal(hasScopedBreakpoint(bps, 'wf-root', 'n_work', true), true);
  assert.equal(hasScopedBreakpoint(bps, 'wf-child', 'n_work', false), false);

  // Scoped "wf-child:n_step" matches wf-child regardless of root flag, never wf-root.
  assert.equal(hasScopedBreakpoint(bps, 'wf-child', 'n_step', false), true);
  assert.equal(hasScopedBreakpoint(bps, 'wf-root', 'n_step', true), false);
});

test('toggleScopedBreakpoint migrates legacy bare root breakpoints cleanly and keeps sorted unique keys', () => {
  const initial = ['n_work', 'wf-child:c1'];
  // Toggling off root's n_work removes bare n_work too.
  const off = toggleScopedBreakpoint(initial, 'wf-root', 'n_work', true);
  assert.equal(off.enabled, false);
  assert.deepEqual(off.breakpoints, ['wf-child:c1']);

  // Toggling on root's n_work adds scoped wf-root:n_work.
  const on = toggleScopedBreakpoint(off.breakpoints, 'wf-root', 'n_work', true);
  assert.equal(on.enabled, true);
  assert.deepEqual(on.breakpoints, ['wf-child:c1', 'wf-root:n_work']);

  // Toggling on child's n_work adds wf-child:n_work without colliding with wf-root:n_work.
  const onChild = toggleScopedBreakpoint(on.breakpoints, 'wf-child', 'n_work', false);
  assert.equal(onChild.enabled, true);
  assert.deepEqual(onChild.breakpoints, ['wf-child:c1', 'wf-child:n_work', 'wf-root:n_work']);
});

test('resolveDebugFrameState selects active child frame, supports explicit frame selection, and falls back to root', () => {
  const snapshot = {
    status: 'Paused',
    workflowId: 'wf-root',
    activeNodeId: 'l_step2',
    lastEdgeId: 're1',
    variables: { rootVar: 1 },
    nodePins: { r_call: { nodeId: 'r_call', status: 'running', elapsedMs: 0, outputs: {} } },
    callStack: [
      {
        workflowId: 'wf-root',
        workflowName: 'Root',
        activeNodeId: 'r_call',
        depth: 0,
        callingNodeId: null,
        lastEdgeId: 're1',
        variables: { rootVar: 1 },
        nodePins: { rs: { nodeId: 'rs', status: 'completed', elapsedMs: 1, outputs: {} } }
      },
      {
        workflowId: 'wf-mid',
        workflowName: 'Mid',
        activeNodeId: 'm_call',
        depth: 1,
        callingNodeId: 'r_call',
        lastEdgeId: 'me1',
        variables: { midVar: 42 },
        nodePins: { ms: { nodeId: 'ms', status: 'completed', elapsedMs: 2, outputs: {} } }
      },
      {
        workflowId: 'wf-leaf',
        workflowName: 'Leaf',
        activeNodeId: 'l_step2',
        depth: 2,
        callingNodeId: 'm_call',
        lastEdgeId: 'le2',
        variables: { leafVar: 99 },
        nodePins: { l_step1: { nodeId: 'l_step1', status: 'completed', elapsedMs: 3, outputs: {} } }
      }
    ]
  };

  // Viewing active leaf frame -> resolves depth 2 pins, edge, and variables.
  const leafView = resolveDebugFrameState(snapshot, 'wf-leaf', null);
  assert.equal(leafView.frameIndex, 2);
  assert.equal(leafView.isLiveFrame, true);
  assert.equal(leafView.isViewingActive, true);
  assert.equal(leafView.lastEdgeId, 'le2');
  assert.equal(leafView.activeNodeId, 'l_step2');
  assert.deepEqual(leafView.variables, { leafVar: 99 });
  assert.equal(leafView.nodePins.l_step1.status, 'completed');

  // Inspecting caller frame (wf-mid) explicitly -> resolves depth 1 pins/vars and marks isViewingActive=false.
  const midView = resolveDebugFrameState(snapshot, 'wf-mid', 1);
  assert.equal(midView.frameIndex, 1);
  assert.equal(midView.isLiveFrame, true);
  assert.equal(midView.isViewingActive, false);
  assert.equal(midView.lastEdgeId, 'me1');
  assert.deepEqual(midView.variables, { midVar: 42 });

  // Viewing an unrelated workflow -> returns empty pins/vars, isLiveFrame=false.
  const otherView = resolveDebugFrameState(snapshot, 'wf-unrelated', null);
  assert.equal(otherView.frameIndex, -1);
  assert.equal(otherView.isLiveFrame, false);
  assert.deepEqual(otherView.variables, {});
  assert.deepEqual(otherView.nodePins, {});
});
