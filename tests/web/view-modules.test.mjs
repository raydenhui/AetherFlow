import test from 'node:test';
import assert from 'node:assert/strict';
import { createDashboardView } from '../../src/AetherFlow.Plugin/Resources/Web/dashboard-view.js';
import { createInspectorView } from '../../src/AetherFlow.Plugin/Resources/Web/inspector-view.js';
import { createModalsView, syncModalFocusStack } from '../../src/AetherFlow.Plugin/Resources/Web/modals-view.js';
import { createCanvasView } from '../../src/AetherFlow.Plugin/Resources/Web/canvas-view.js';

function makeFocusTarget(id) {
  return {
    id,
    isConnected: true,
    focusCalls: 0,
    focus() { this.focusCalls += 1; }
  };
}

test('split view modules import cleanly without DOM globals and return expected factory methods', () => {
  const dash = createDashboardView({});
  const insp = createInspectorView({});
  const modals = createModalsView({});
  const canvas = createCanvasView({});

  for (const name of ['renderDashboard', 'renderExecutionsView', 'renderNodesCatalog', 'openNodeDetailDrawer', 'closeNodeDetailDrawer', 'openExprRefDrawer', 'closeExprRefDrawer']) {
    assert.equal(typeof dash[name], 'function', `dashboard-view missing ${name}`);
  }
  for (const name of ['renderGameStatePanel', 'closeExprAutocomplete', 'renderInspector', 'openStudioModal', 'renderStudioOutput']) {
    assert.equal(typeof insp[name], 'function', `inspector-view missing ${name}`);
  }
  for (const name of ['openSettingsModal', 'renderSettingsModal', 'openDialog', 'closeDialog', 'openLivePickerModal', 'openTemplatesModal', 'openImportDialog', 'openTriggersModal', 'closeTriggersModal']) {
    assert.equal(typeof modals[name], 'function', `modals-view missing ${name}`);
  }
  for (const name of ['renderAnnotations', 'renderMinimap', 'renderCanvas', 'renderEdges', 'renderSelectionBar', 'renderEdgeCustomizer', 'selectEdge', 'toggleEdgeBendEdit']) {
    assert.equal(typeof canvas[name], 'function', `canvas-view missing ${name}`);
  }
});

test('syncModalFocusStack restores opener when closing a single modal (B4)', () => {
  const stack = [];
  const opener = makeFocusTarget('opener-btn');
  const modal = { id: 'modal-1' };
  const body = { id: 'body' };

  syncModalFocusStack(stack, modal, true, opener, body);
  assert.equal(stack.length, 1);

  syncModalFocusStack(stack, modal, false, null, body);
  assert.equal(stack.length, 0);
  assert.equal(opener.focusCalls, 1);
});

test('syncModalFocusStack restores opener inside parent modal when closing nested modal (B4)', () => {
  const stack = [];
  const outerOpener = makeFocusTarget('outer-opener');
  const innerOpener = makeFocusTarget('inner-opener');
  const outerModal = {
    id: 'outer',
    contains(el) { return el === innerOpener; },
    querySelector() { return null; }
  };
  const innerModal = { id: 'inner' };
  const body = { id: 'body' };

  syncModalFocusStack(stack, outerModal, true, outerOpener, body);
  syncModalFocusStack(stack, innerModal, true, innerOpener, body);
  assert.equal(stack.length, 2);

  syncModalFocusStack(stack, innerModal, false, null, body);
  assert.equal(stack.length, 1);
  assert.equal(innerOpener.focusCalls, 1);
  assert.equal(outerOpener.focusCalls, 0);

  syncModalFocusStack(stack, outerModal, false, null, body);
  assert.equal(stack.length, 0);
  assert.equal(outerOpener.focusCalls, 1);
});

test('syncModalFocusStack falls back to parent first focusable element when nested opener is detached or outside parent (B4)', () => {
  const stack = [];
  const outerOpener = makeFocusTarget('outer-opener');
  const detachedOpener = { ...makeFocusTarget('detached'), isConnected: false };
  const outsideOpener = makeFocusTarget('outside');
  const parentFirstBtn = makeFocusTarget('parent-first');
  const outerModal = {
    id: 'outer',
    contains() { return false; },
    querySelector() { return parentFirstBtn; }
  };
  const innerA = { id: 'inner-a' };
  const innerB = { id: 'inner-b' };

  syncModalFocusStack(stack, outerModal, true, outerOpener, null);
  syncModalFocusStack(stack, innerA, true, detachedOpener, null);
  syncModalFocusStack(stack, innerA, false, null, null);
  assert.equal(detachedOpener.focusCalls, 0);
  assert.equal(parentFirstBtn.focusCalls, 1);

  syncModalFocusStack(stack, innerB, true, outsideOpener, null);
  syncModalFocusStack(stack, innerB, false, null, null);
  assert.equal(outsideOpener.focusCalls, 0);
  assert.equal(parentFirstBtn.focusCalls, 2);
});

test('syncModalFocusStack ignores non-top modal removal without stealing focus (B4)', () => {
  const stack = [];
  const outerOpener = makeFocusTarget('outer-opener');
  const innerOpener = makeFocusTarget('inner-opener');
  const outerModal = { id: 'outer' };
  const innerModal = { id: 'inner' };

  syncModalFocusStack(stack, outerModal, true, outerOpener, null);
  syncModalFocusStack(stack, innerModal, true, innerOpener, null);

  // Removing outer while inner is still on top must not focus outerOpener.
  syncModalFocusStack(stack, outerModal, false, null, null);
  assert.equal(stack.length, 1);
  assert.equal(stack[0].el, innerModal);
  assert.equal(outerOpener.focusCalls, 0);
  assert.equal(innerOpener.focusCalls, 0);
});
