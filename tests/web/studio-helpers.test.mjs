import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  cssEscape,
  escapeHtml,
  formatExtensionValue,
  formatLiveVarDisplay,
  formatTriggerSource,
  getEffectivePin,
  hexToRgba
} from '../../src/AetherFlow.Plugin/Resources/Web/studio-helpers.js';

describe('escaping and color helpers', () => {
  it('escapeHtml encodes HTML metacharacters safely', () => {
    assert.equal(escapeHtml(`<script>"'&`), '&lt;script&gt;&quot;&#39;&amp;');
    assert.equal(escapeHtml(42), '42');
  });

  it('cssEscape escapes CSS selector punctuation', () => {
    assert.equal(cssEscape('node:1.a[b]'), 'node\\:1\\.a\\[b\\]');
  });

  it('hexToRgba supports 3-digit, 6-digit, and fallback values', () => {
    assert.equal(hexToRgba('#0f8', 0.5), 'rgba(0, 255, 136, 0.5)');
    assert.equal(hexToRgba('10b981', 0.25), 'rgba(16, 185, 129, 0.25)');
    assert.equal(hexToRgba('not-a-color', 0.8), 'rgba(99, 102, 241, 0.8)');
  });
});

describe('formatters', () => {
  it('formatTriggerSource handles manual, command, trigger, and custom sources', () => {
    assert.equal(formatTriggerSource('', null), 'Manual');
    assert.equal(formatTriggerSource('manual', null), 'Manual');
    assert.equal(formatTriggerSource('COMMAND', null), 'Command');
    assert.equal(formatTriggerSource('trigger:hotkey', 'hk1'), 'hotkey (hk1)');
    assert.equal(formatTriggerSource('trigger:chat', ''), 'Trigger: chat');
    assert.equal(formatTriggerSource('CustomSource', null), 'CustomSource');
  });

  it('formatLiveVarDisplay formats null, primitives, objects, truncation, and circular refs', () => {
    assert.equal(formatLiveVarDisplay(null), 'null');
    assert.equal(formatLiveVarDisplay(undefined), 'null');
    assert.equal(formatLiveVarDisplay(123), '123');
    assert.equal(formatLiveVarDisplay({ a: 1 }), '{"a":1}');

    const longText = 'x'.repeat(60);
    assert.equal(formatLiveVarDisplay(longText), `${'x'.repeat(45)}...`);

    const circular = {};
    circular.self = circular;
    assert.equal(formatLiveVarDisplay(circular), '[object Object]');
  });

  it('formatExtensionValue unwraps tagged extension values and falls back cleanly', () => {
    assert.equal(formatExtensionValue(null), 'null');
    assert.equal(formatExtensionValue({ kind: 'Int', intValue: 7 }), '7');
    assert.equal(formatExtensionValue({ kind: 'Double', doubleValue: 3.14159 }), '3.14');
    assert.equal(formatExtensionValue({ kind: 'Bool', boolValue: true }), 'true');
    assert.equal(formatExtensionValue({ kind: 'Bool', boolValue: false }), 'false');
    assert.equal(formatExtensionValue({ kind: 'String', stringValue: 'Limsa' }), 'Limsa');
    assert.equal(formatExtensionValue({ other: 1 }), '{"other":1}');
    assert.equal(formatExtensionValue('raw'), 'raw');
  });
});

describe('getEffectivePin', () => {
  it('marks paused active node on the active frame as paused', () => {
    const run = {
      workflowId: 'wf-root',
      status: 'Paused',
      activeNodeId: 'n2',
      nodePins: {
        n2: { nodeId: 'n2', status: 'ok', elapsedMs: 12, outputs: { count: 3 } }
      }
    };
    assert.deepEqual(getEffectivePin(run, 'wf-root', 0, {}, 'n2'), {
      nodeId: 'n2',
      status: 'paused',
      elapsedMs: 12,
      outputs: { count: 3 }
    });
    assert.deepEqual(getEffectivePin({ ...run, nodePins: {} }, 'wf-root', 0, {}, 'n2'), {
      nodeId: 'n2',
      status: 'paused',
      elapsedMs: 0,
      outputs: {}
    });
  });

  it('falls back to testPins when no run pin exists', () => {
    const testPin = { nodeId: 'n1', status: 'ok', elapsedMs: 5, outputs: { ok: true } };
    assert.deepEqual(getEffectivePin(null, 'wf-root', 0, { n1: testPin }, 'n1'), testPin);
    assert.equal(getEffectivePin(null, 'wf-root', 0, {}, 'n1'), null);
  });

  it('uses call stack frame pins when inspecting parent frames', () => {
    const run = {
      workflowId: 'wf-root',
      status: 'Paused',
      activeNodeId: 'child-n1',
      callStack: [
        {
          workflowId: 'wf-root',
          nodeId: 'call-sub',
          nodePins: { 'call-sub': { nodeId: 'call-sub', status: 'running', elapsedMs: 40, outputs: {} } }
        },
        {
          workflowId: 'wf-child',
          nodeId: 'child-n1',
          nodePins: { 'child-n1': { nodeId: 'child-n1', status: 'running', elapsedMs: 5, outputs: {} } }
        }
      ]
    };
    assert.deepEqual(getEffectivePin(run, 'wf-root', 0, {}, 'call-sub'), {
      nodeId: 'call-sub',
      status: 'running',
      elapsedMs: 40,
      outputs: {}
    });
    assert.equal(getEffectivePin(run, 'wf-root', 0, {}, 'child-n1'), null);
  });
});
