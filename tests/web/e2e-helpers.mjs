// Shared zero-DOM test doubles for flat tests/web/e2e-*.test.mjs suites.
// Deliberately does NOT end in .test.mjs so non-recursive globs ignore it as a test file.

import path from 'node:path';
import { fileURLToPath } from 'node:url';

const REPO_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');

export function resolveRepoPath(...segments) {
  return path.join(REPO_ROOT, ...segments);
}

export function createFakeTimers() {
  let nextId = 1;
  const tasks = new Map();

  function setTimeoutFn(fn, delayMs = 0) {
    const id = nextId++;
    tasks.set(id, { id, fn, delayMs });
    return id;
  }

  function clearTimeoutFn(id) {
    tasks.delete(id);
  }

  function runNext() {
    const first = tasks.values().next().value;
    if (!first) return false;
    tasks.delete(first.id);
    first.fn();
    return true;
  }

  function runByDelay(ms) {
    const matches = [];
    for (const task of tasks.values()) {
      if (task.delayMs === ms) matches.push(task);
    }
    for (const task of matches) {
      if (tasks.delete(task.id)) task.fn();
    }
    return matches.length;
  }

  function runAll(maxSteps = 100) {
    let steps = 0;
    while (tasks.size > 0 && steps < maxSteps) {
      runNext();
      steps += 1;
    }
    return steps;
  }

  return {
    setTimeoutFn,
    clearTimeoutFn,
    runNext,
    runByDelay,
    runAll,
    pendingCount: () => tasks.size,
    peekDelays: () => [...tasks.values()].map((t) => t.delayMs)
  };
}

export function createFakeStorage(initial = {}, { throwOnGet = false, throwOnSet = false } = {}) {
  const data = new Map(Object.entries(initial));
  return {
    getItem(key) {
      if (throwOnGet) throw new Error('Storage get failed');
      return data.has(key) ? data.get(key) : null;
    },
    setItem(key, value) {
      if (throwOnSet) throw new Error('Storage set failed');
      data.set(key, String(value));
    },
    dump: () => Object.fromEntries(data.entries())
  };
}

export function createFakeSocketHarness() {
  const sockets = [];

  function createSocket(url) {
    const ws = {
      url,
      readyState: 0,
      sent: [],
      closedCount: 0,
      onopen: null,
      onmessage: null,
      onclose: null,
      _throwOnSend: null,
      _throwOnClose: null,
      send(data) {
        if (this._throwOnSend) throw this._throwOnSend;
        this.sent.push(JSON.parse(data));
      },
      close() {
        this.closedCount += 1;
        if (this._throwOnClose) throw this._throwOnClose;
        this.readyState = 3;
        if (typeof this.onclose === 'function') this.onclose();
      },
      open() {
        this.readyState = 1;
        if (typeof this.onopen === 'function') this.onopen();
      },
      receive(objOrRawString) {
        const data = typeof objOrRawString === 'string'
          ? objOrRawString
          : JSON.stringify(objOrRawString);
        if (typeof this.onmessage === 'function') this.onmessage({ data });
      },
      drop() {
        this.readyState = 3;
        if (typeof this.onclose === 'function') this.onclose();
      },
      setThrowOnSend(err) {
        this._throwOnSend = err;
      },
      setThrowOnClose(err) {
        this._throwOnClose = err;
      }
    };
    sockets.push(ws);
    return ws;
  }

  return {
    sockets,
    createSocket,
    latest: () => sockets[sockets.length - 1] || null
  };
}

export function createMulberry32(seed) {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = Math.imul(state ^ (state >>> 15), 1 | state);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

export function createSeedWorkflow(overrides = {}) {
  return {
    schemaVersion: 1,
    id: 'e2e-seed',
    name: 'E2E Seed Workflow',
    description: 'Seed workflow for zero-DOM JS E2E tests',
    triggersEnabled: false,
    triggers: [],
    variables: {
      count: { type: 'int', default: 3, exposed: true, label: 'Count', direction: 'input' },
      note: { type: 'string', default: 'hello', exposed: false, label: 'Note', direction: 'local' }
    },
    nodes: [
      { id: 'n_start', type: 'core.start', label: 'Start', position: { x: 40, y: 120 }, config: {} },
      {
        id: 'n_log',
        type: 'core.log',
        label: 'Log Count',
        position: { x: 300, y: 120 },
        config: { level: 'INFO', message: 'Count={{ vars.count }}' }
      }
    ],
    edges: [
      { id: 'e_start_log', fromNode: 'n_start', fromPort: 'exec.out', toNode: 'n_log', toPort: 'exec.in' }
    ],
    annotations: [
      {
        id: 'ann_1',
        kind: 'note',
        title: 'Seed Note',
        text: 'Initial note',
        position: { x: 40, y: 20 },
        width: 240,
        height: 80,
        color: 'blue'
      }
    ],
    ...overrides
  };
}
