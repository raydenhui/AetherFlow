import test from 'node:test';
import assert from 'node:assert/strict';
import {
  formatLoopProgress,
  indexValidationIssuesByNode
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function createRng(seed) {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(1664525, state) + 1013904223) >>> 0;
    return state / 0x100000000;
  };
}

test('indexValidationIssuesByNode groups errors and warnings per node with error severity priority', () => {
  const issues = [
    { severity: 'warning', code: 'UNREACHABLE_NODE', message: 'Unreachable', nodeId: 'n1' },
    { severity: 'error', code: 'INVALID_EXPRESSION', message: 'Bad expr', nodeId: 'n1', paramKey: 'condition' },
    { severity: 'warning', code: 'DEPRECATED_LEVE_ACTION_MODE', message: 'Deprecated', nodeId: 'n2', paramKey: 'mode' },
    { severity: 'error', code: 'MISSING_START', message: 'Workflow has no start' } // workflow-level, no nodeId
  ];

  const byNode = indexValidationIssuesByNode(issues);
  assert.equal(byNode.size, 2);

  const n1 = byNode.get('n1');
  assert.equal(n1.highestSeverity, 'error');
  assert.equal(n1.errors.length, 1);
  assert.equal(n1.warnings.length, 1);
  assert.equal(n1.errors[0].paramKey, 'condition');

  const n2 = byNode.get('n2');
  assert.equal(n2.highestSeverity, 'warning');
  assert.equal(n2.errors.length, 0);
  assert.equal(n2.warnings.length, 1);
  assert.equal(n2.warnings[0].paramKey, 'mode');

  assert.equal(indexValidationIssuesByNode(null).size, 0);
});

test('formatLoopProgress formats core.while, core.for, and core.forEach outputs and guards zero total', () => {
  const whileProg = formatLoopProgress(
    { id: 'w1', type: 'core.while' },
    { status: 'running', outputs: { iteration: 14, maxIterations: 50 } }
  );
  assert.deepEqual(whileProg, { current: 14, total: 50, label: 'Iter 14 / 50', pct: 28 });

  const forProg = formatLoopProgress(
    { id: 'f1', type: 'core.for' },
    { status: 'running', outputs: { index: 6, iteration: 3, totalIterations: 4 } }
  );
  assert.deepEqual(forProg, { current: 3, total: 4, label: 'Iter 3 / 4', pct: 75 });

  const forEachProg = formatLoopProgress(
    { id: 'fe1', type: 'core.forEach' },
    { status: 'running', outputs: { iteration: 5, totalIterations: 10 } }
  );
  assert.deepEqual(forEachProg, { current: 5, total: 10, label: 'Iter 5 / 10', pct: 50 });

  // Completed loop reads `iterations`
  const doneProg = formatLoopProgress(
    { id: 'w1', type: 'core.while' },
    { status: 'completed', outputs: { iterations: 12, maxIterations: 50 } }
  );
  assert.deepEqual(doneProg, { current: 12, total: 50, label: 'Iter 12 / 50', pct: 24 });

  // Zero/negative total never divides by zero and renders `Iter N`
  const zeroTotal = formatLoopProgress(
    { id: 'w2', type: 'core.while' },
    { status: 'running', outputs: { iteration: 7, maxIterations: 0 } }
  );
  assert.deepEqual(zeroTotal, { current: 7, total: 0, label: 'Iter 7', pct: 0 });

  // Non-loop node without loop outputs returns null
  assert.equal(formatLoopProgress({ id: 'l1', type: 'core.log' }, { status: 'completed', outputs: { logged: true } }), null);
  assert.equal(formatLoopProgress({ id: 'w1', type: 'core.while' }, null), null);
});

test('seeded property: formatLoopProgress always produces clamped finite percentage and valid label', () => {
  const rng = createRng(20260437);
  const loopTypes = ['core.while', 'core.for', 'core.forEach'];

  for (let trial = 0; trial < 100; trial++) {
    const type = loopTypes[Math.floor(rng() * loopTypes.length)];
    const current = Math.floor(rng() * 200);
    const total = rng() < 0.2 ? 0 : Math.floor(rng() * 150) - 10;
    const key = type === 'core.while' ? 'maxIterations' : 'totalIterations';
    const prog = formatLoopProgress({ id: `n${trial}`, type }, { status: 'running', outputs: { iteration: current, [key]: total } });

    assert.ok(prog !== null);
    assert.ok(Number.isFinite(prog.pct) && prog.pct >= 0 && prog.pct <= 100);
    if (total > 0) {
      assert.equal(prog.label, `Iter ${current} / ${total}`);
    } else {
      assert.equal(prog.total, 0);
      assert.equal(prog.pct, 0);
      assert.equal(prog.label, `Iter ${current}`);
    }
  }
});
