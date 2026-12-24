/**
 * Pure, zero-dependency ES module managing workflow graph state, bounded undo/redo
 * history, copy/paste/duplicate, typed variable CRUD, Ghost Node port inference,
 * config value coercion, and canvas fit-view math.
 *
 * Intentionally free of any DOM or browser globals so it runs identically in
 * browsers (<script type="module">) and offline `node --test` suites.
 */

const VALID_VAR_TYPES = new Set(['string', 'int', 'float', 'bool']);
const OUTPUT_ONLY_PORTS = new Set([
  'exec.out',
  'exec.true',
  'exec.false',
  'exec.body',
  'exec.done',
  'exec.error'
]);

const PORT_LABELS = {
  'exec.in': 'In',
  'exec.out': 'Out',
  'exec.true': 'True',
  'exec.false': 'False',
  'exec.body': 'Body',
  'exec.done': 'Done',
  'exec.error': 'OnError'
};

const DEFAULT_NODE_WIDTH = 215;
const DEFAULT_NODE_HEIGHT = 110;
const MIN_ZOOM = 0.35;
const MAX_FIT_ZOOM = 1.0;

function deepClone(value) {
  return JSON.parse(JSON.stringify(value));
}

function serializeWorkflow(workflow) {
  return JSON.stringify(workflow);
}

function formatPortLabel(portId) {
  if (Object.prototype.hasOwnProperty.call(PORT_LABELS, portId)) {
    return PORT_LABELS[portId];
  }
  return portId.startsWith('exec.') ? portId.slice(5) : portId;
}

function coerceVariableDefault(raw, type) {
  switch (type) {
    case 'int': {
      if (typeof raw === 'number' && Number.isFinite(raw)) return Math.trunc(raw);
      if (typeof raw === 'string' && raw.trim() !== '') {
        const n = Number(raw);
        if (Number.isFinite(n)) return Math.trunc(n);
      }
      return 0;
    }
    case 'float': {
      if (typeof raw === 'number' && Number.isFinite(raw)) return raw;
      if (typeof raw === 'string' && raw.trim() !== '') {
        const n = Number(raw);
        if (Number.isFinite(n)) return n;
      }
      return 0;
    }
    case 'bool': {
      if (typeof raw === 'boolean') return raw;
      if (typeof raw === 'number') return raw !== 0;
      return String(raw ?? '').trim().toLowerCase() === 'true';
    }
    case 'string':
    default:
      return raw === null || raw === undefined ? '' : String(raw);
  }
}

function normalizeVariableDef(name, def = {}) {
  const type = VALID_VAR_TYPES.has(def.type) ? def.type : 'string';
  const defaultVal = Object.prototype.hasOwnProperty.call(def, 'default')
    ? coerceVariableDefault(def.default, type)
    : coerceVariableDefault(undefined, type);

  return {
    type,
    default: defaultVal,
    exposed: Boolean(def.exposed),
    label: typeof def.label === 'string' && def.label.trim() !== '' ? def.label : name
  };
}

function normalizeOffset(offset) {
  if (typeof offset === 'number' && Number.isFinite(offset)) {
    return { x: Math.round(offset), y: Math.round(offset) };
  }
  const dx = offset && Number.isFinite(offset.x) ? Math.round(offset.x) : 40;
  const dy = offset && Number.isFinite(offset.y) ? Math.round(offset.y) : 40;
  return { x: dx, y: dy };
}

/**
 * Coerce a raw Inspector input value according to schema fieldType while
 * preserving `{{ ... }}` expression templates untouched.
 */
export function parseConfigValue(raw, fieldType) {
  if (typeof raw === 'string' && raw.includes('{{')) {
    return raw;
  }

  if (fieldType === 'bool') {
    if (typeof raw === 'boolean') return raw;
    if (typeof raw === 'string') {
      const lowered = raw.trim().toLowerCase();
      if (lowered === 'true') return true;
      if (lowered === 'false') return false;
    }
    return raw;
  }

  if (fieldType === 'int' || fieldType === 'itemPicker' || fieldType === 'npcPicker') {
    if (typeof raw === 'number' && Number.isFinite(raw)) {
      return Math.trunc(raw);
    }
    if (typeof raw === 'string' && raw.trim() !== '') {
      const n = Number(raw);
      return Number.isFinite(n) ? Math.trunc(n) : raw;
    }
    return raw;
  }

  if (fieldType === 'float') {
    if (typeof raw === 'number' && Number.isFinite(raw)) {
      return raw;
    }
    if (typeof raw === 'string' && raw.trim() !== '') {
      const n = Number(raw);
      return Number.isFinite(n) ? n : raw;
    }
    return raw;
  }

  return raw;
}

/**
 * Infer input and output port lists for an unknown ("Ghost") node from incident
 * edges while keeping fallback `exec.in` / `exec.out` ports when none exist.
 */
export function inferGhostPorts(node, edges = []) {
  if (!node || typeof node.id !== 'string') {
    return {
      execInputs: [{ id: 'exec.in', label: 'In' }],
      execOutputs: [{ id: 'exec.out', label: 'Out' }]
    };
  }

  const inIds = [];
  const inSeen = new Set();
  const outIds = [];
  const outSeen = new Set();

  for (const edge of Array.isArray(edges) ? edges : []) {
    if (!edge) continue;
    if (edge.toNode === node.id && typeof edge.toPort === 'string' && edge.toPort.length > 0 && !inSeen.has(edge.toPort)) {
      inSeen.add(edge.toPort);
      inIds.push(edge.toPort);
    }
    if (edge.fromNode === node.id && typeof edge.fromPort === 'string' && edge.fromPort.length > 0 && !outSeen.has(edge.fromPort)) {
      outSeen.add(edge.fromPort);
      outIds.push(edge.fromPort);
    }
  }

  if (inIds.length === 0 && node.type !== 'core.start') {
    inIds.push('exec.in');
  }
  if (outIds.length === 0) {
    outIds.push('exec.out');
  }

  return {
    execInputs: inIds.map(id => ({ id, label: formatPortLabel(id) })),
    execOutputs: outIds.map(id => ({ id, label: formatPortLabel(id) }))
  };
}

/**
 * Compute pan `{ x, y }` and `zoom` to frame all workflow nodes comfortably
 * inside the given viewport dimensions.
 */
export function computeFitView(nodes, viewportWidth, viewportHeight, padding = 60) {
  const safePad = Number.isFinite(padding) && padding >= 0 ? padding : 60;
  if (
    !Array.isArray(nodes) ||
    nodes.length === 0 ||
    !Number.isFinite(viewportWidth) ||
    !Number.isFinite(viewportHeight) ||
    viewportWidth <= 0 ||
    viewportHeight <= 0
  ) {
    return { x: Math.round(safePad), y: Math.round(safePad), zoom: 1 };
  }

  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;

  for (const node of nodes) {
    const pos = node && node.position ? node.position : { x: 0, y: 0 };
    const nx = Number.isFinite(pos.x) ? pos.x : 0;
    const ny = Number.isFinite(pos.y) ? pos.y : 0;
    const nw = Number.isFinite(node && node.width) && node.width > 0 ? node.width : DEFAULT_NODE_WIDTH;
    const nh = Number.isFinite(node && node.height) && node.height > 0 ? node.height : DEFAULT_NODE_HEIGHT;

    if (nx < minX) minX = nx;
    if (ny < minY) minY = ny;
    if (nx + nw > maxX) maxX = nx + nw;
    if (ny + nh > maxY) maxY = ny + nh;
  }

  const graphW = Math.max(1, maxX - minX);
  const graphH = Math.max(1, maxY - minY);
  const availW = Math.max(1, viewportWidth - safePad * 2);
  const availH = Math.max(1, viewportHeight - safePad * 2);

  const rawZoom = Math.min(availW / graphW, availH / graphH, MAX_FIT_ZOOM);
  const clampedZoom = Math.max(MIN_ZOOM, Math.min(MAX_FIT_ZOOM, rawZoom));
  const zoom = Math.round(clampedZoom * 10000) / 10000;

  const x = Math.round((viewportWidth - graphW * zoom) / 2 - minX * zoom);
  const y = Math.round((viewportHeight - graphH * zoom) / 2 - minY * zoom);

  return { x, y, zoom };
}

export class GraphStore {
  constructor(initialOrOptions = {}, maybeOptions = {}) {
    const hasInitialWorkflow =
      initialOrOptions &&
      typeof initialOrOptions === 'object' &&
      Array.isArray(initialOrOptions.nodes);

    const options = hasInitialWorkflow ? maybeOptions : initialOrOptions;
    const maxHistory = Number.isInteger(options && options.maxHistory) && options.maxHistory >= 1
      ? options.maxHistory
      : 100;

    this._maxHistory = maxHistory;
    this._workflow = null;
    this._undoStack = [];
    this._redoStack = [];
    this._savedSnapshot = null;
    this._pendingDragBefore = null;
    this._idCounter = 1;
    this._listeners = new Set();

    if (hasInitialWorkflow) {
      this.load(initialOrOptions);
    }
  }

  get workflow() {
    return this._workflow;
  }

  get canUndo() {
    return this._undoStack.length > 0;
  }

  get canRedo() {
    return this._redoStack.length > 0;
  }

  get undoCount() {
    return this._undoStack.length;
  }

  get redoCount() {
    return this._redoStack.length;
  }

  get isDirty() {
    if (!this._workflow) return false;
    return serializeWorkflow(this._workflow) !== this._savedSnapshot;
  }

  getSnapshot() {
    return this._workflow ? deepClone(this._workflow) : null;
  }

  subscribe(listener) {
    if (typeof listener !== 'function') return () => {};
    this._listeners.add(listener);
    return () => this._listeners.delete(listener);
  }

  _notify() {
    for (const listener of this._listeners) {
      listener(this._workflow);
    }
  }

  load(workflow) {
    if (!workflow || typeof workflow !== 'object') {
      this._workflow = null;
      this._undoStack = [];
      this._redoStack = [];
      this._savedSnapshot = null;
      this._pendingDragBefore = null;
      this._notify();
      return null;
    }

    const cloned = deepClone(workflow);
    if (!Number.isInteger(cloned.schemaVersion)) cloned.schemaVersion = 1;
    if (typeof cloned.description !== 'string') cloned.description = '';
    if (!Array.isArray(cloned.requiredPacks)) cloned.requiredPacks = ['core.builtin'];
    if (!cloned.variables || typeof cloned.variables !== 'object' || Array.isArray(cloned.variables)) {
      cloned.variables = {};
    }
    if (!Array.isArray(cloned.nodes)) cloned.nodes = [];
    if (!Array.isArray(cloned.edges)) cloned.edges = [];

    for (const node of cloned.nodes) {
      if (!node.position || typeof node.position !== 'object') {
        node.position = { x: 0, y: 0 };
      }
      if (!node.config || typeof node.config !== 'object' || Array.isArray(node.config)) {
        node.config = {};
      }
      if (!node.resilience || typeof node.resilience !== 'object' || Array.isArray(node.resilience)) {
        node.resilience = { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
      }
    }

    this._workflow = cloned;
    this._undoStack = [];
    this._redoStack = [];
    this._pendingDragBefore = null;
    this._savedSnapshot = serializeWorkflow(this._workflow);
    this._notify();
    return this._workflow;
  }

  markSaved() {
    if (!this._workflow) return;
    this.commitSnapshot();
    this._savedSnapshot = serializeWorkflow(this._workflow);
    this._notify();
  }

  _pushUndo(beforeJson) {
    this._undoStack.push(beforeJson);
    while (this._undoStack.length > this._maxHistory) {
      this._undoStack.shift();
    }
    this._redoStack.length = 0;
  }

  _flushPendingDrag() {
    if (this._pendingDragBefore === null || !this._workflow) return false;
    const before = this._pendingDragBefore;
    this._pendingDragBefore = null;
    if (before !== serializeWorkflow(this._workflow)) {
      this._pushUndo(before);
      return true;
    }
    return false;
  }

  /**
   * Commit a batched drag sequence (created via `moveNode(..., false)`) as a
   * single undo entry if the position actually changed.
   */
  commitSnapshot() {
    const pushed = this._flushPendingDrag();
    if (pushed) {
      this._notify();
    }
    return pushed;
  }

  undo() {
    if (!this._workflow) return false;
    this._flushPendingDrag();
    if (this._undoStack.length === 0) return false;

    const current = serializeWorkflow(this._workflow);
    const prev = this._undoStack.pop();
    this._redoStack.push(current);
    this._workflow = JSON.parse(prev);
    this._notify();
    return true;
  }

  redo() {
    if (!this._workflow) return false;
    this._flushPendingDrag();
    if (this._redoStack.length === 0) return false;

    const current = serializeWorkflow(this._workflow);
    const next = this._redoStack.pop();
    this._undoStack.push(current);
    while (this._undoStack.length > this._maxHistory) {
      this._undoStack.shift();
    }
    this._workflow = JSON.parse(next);
    this._notify();
    return true;
  }

  _nextUniqueId(prefix, existingIds) {
    while (true) {
      const candidate = `${prefix}_${this._idCounter++}`;
      if (!existingIds.has(candidate)) {
        existingIds.add(candidate);
        return candidate;
      }
    }
  }

  getNode(id) {
    if (!this._workflow || typeof id !== 'string') return null;
    return this._workflow.nodes.find(n => n.id === id) || null;
  }

  addNode(schema, position = { x: 200, y: 160 }) {
    if (!this._workflow || !schema || typeof schema !== 'object') return null;
    const typeId = typeof schema.typeId === 'string' && schema.typeId.trim() !== ''
      ? schema.typeId.trim()
      : (typeof schema.type === 'string' && schema.type.trim() !== '' ? schema.type.trim() : '');
    if (!typeId) return null;

    if (typeId === 'core.start' && this._workflow.nodes.some(n => n.type === 'core.start')) {
      return null;
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const id = this._nextUniqueId('n', existingNodeIds);
    const config = {};
    for (const param of Array.isArray(schema.parameters) ? schema.parameters : []) {
      if (param && typeof param.key === 'string') {
        config[param.key] = param.defaultValue !== undefined ? deepClone(param.defaultValue) : '';
      }
    }

    const x = position && Number.isFinite(position.x) ? Math.round(position.x) : 200;
    const y = position && Number.isFinite(position.y) ? Math.round(position.y) : 160;

    const node = {
      id,
      type: typeId,
      label: typeof schema.displayName === 'string' && schema.displayName.length > 0 ? schema.displayName : typeId,
      position: { x, y },
      config,
      resilience: { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }
    };

    this._workflow.nodes.push(node);
    this._pushUndo(before);
    this._notify();
    return node;
  }

  moveNode(id, x, y, recordHistory = true) {
    if (!this._workflow || !Number.isFinite(x) || !Number.isFinite(y)) return false;
    const node = this.getNode(id);
    if (!node) return false;

    const nextX = Math.round(x);
    const nextY = Math.round(y);
    if (node.position.x === nextX && node.position.y === nextY) {
      return false;
    }

    if (recordHistory) {
      this._flushPendingDrag();
      const before = serializeWorkflow(this._workflow);
      node.position = { x: nextX, y: nextY };
      this._pushUndo(before);
      this._notify();
      return true;
    }

    if (this._pendingDragBefore === null) {
      this._pendingDragBefore = serializeWorkflow(this._workflow);
    }
    node.position = { x: nextX, y: nextY };
    this._notify();
    return true;
  }

  updateNode(id, patch) {
    if (!this._workflow || !patch || typeof patch !== 'object') return null;
    const node = this.getNode(id);
    if (!node) return null;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    if (typeof patch.label === 'string') {
      node.label = patch.label;
    }

    if (patch.position && typeof patch.position === 'object') {
      const nextX = Number.isFinite(patch.position.x) ? Math.round(patch.position.x) : node.position.x;
      const nextY = Number.isFinite(patch.position.y) ? Math.round(patch.position.y) : node.position.y;
      node.position = { x: nextX, y: nextY };
    }

    if (patch.config && typeof patch.config === 'object' && !Array.isArray(patch.config)) {
      if (patch.replaceConfig) {
        node.config = deepClone(patch.config);
      } else {
        const nextConfig = { ...(node.config || {}) };
        for (const [k, v] of Object.entries(patch.config)) {
          if (v === undefined) delete nextConfig[k];
          else nextConfig[k] = deepClone(v);
        }
        node.config = nextConfig;
      }
    }

    if (patch.resilience && typeof patch.resilience === 'object' && !Array.isArray(patch.resilience)) {
      node.resilience = {
        ...(node.resilience || { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 }),
        ...deepClone(patch.resilience)
      };
    }

    if (serializeWorkflow(this._workflow) !== before) {
      this._pushUndo(before);
      this._notify();
    }

    return node;
  }

  deleteNode(id) {
    if (!this._workflow || typeof id !== 'string') return false;
    const node = this.getNode(id);
    if (!node || node.type === 'core.start') {
      return false;
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    this._workflow.nodes = this._workflow.nodes.filter(n => n.id !== id);
    this._workflow.edges = this._workflow.edges.filter(e => e.fromNode !== id && e.toNode !== id);

    this._pushUndo(before);
    this._notify();
    return true;
  }

  connect(fromNode, fromPort, toNode, toPort) {
    if (!this._workflow) return null;
    if (
      typeof fromNode !== 'string' || fromNode.length === 0 ||
      typeof fromPort !== 'string' || fromPort.length === 0 ||
      typeof toNode !== 'string' || toNode.length === 0 ||
      typeof toPort !== 'string' || toPort.length === 0
    ) {
      return null;
    }

    // Reject self-loops and reversed/mismatched port directions
    if (fromNode === toNode) return null;
    if (fromPort === 'exec.in' || OUTPUT_ONLY_PORTS.has(toPort)) return null;

    // Both endpoints must exist
    if (!this.getNode(fromNode) || !this.getNode(toNode)) return null;

    // Reject exact duplicates
    const isDuplicate = this._workflow.edges.some(
      e => e.fromNode === fromNode && e.fromPort === fromPort && e.toNode === toNode && e.toPort === toPort
    );
    if (isDuplicate) return null;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    // Replace any existing outgoing edge on the same (fromNode, fromPort)
    this._workflow.edges = this._workflow.edges.filter(
      e => !(e.fromNode === fromNode && e.fromPort === fromPort)
    );

    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const edge = {
      id: this._nextUniqueId('e', existingEdgeIds),
      fromNode,
      fromPort,
      toNode,
      toPort
    };

    this._workflow.edges.push(edge);
    this._pushUndo(before);
    this._notify();
    return edge;
  }

  deleteEdge(edgeId) {
    if (!this._workflow || typeof edgeId !== 'string') return false;
    const exists = this._workflow.edges.some(e => e.id === edgeId);
    if (!exists) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.edges = this._workflow.edges.filter(e => e.id !== edgeId);
    this._pushUndo(before);
    this._notify();
    return true;
  }

  copyNodes(nodeIds) {
    const empty = { format: 'aetherflow.nodes.v1', nodes: [], edges: [] };
    if (!this._workflow) return empty;

    const rawList = typeof nodeIds === 'string'
      ? [nodeIds]
      : (nodeIds && typeof nodeIds[Symbol.iterator] === 'function' ? Array.from(nodeIds) : []);
    const selectedSet = new Set(rawList);

    const copiedNodes = this._workflow.nodes
      .filter(n => selectedSet.has(n.id) && n.type !== 'core.start')
      .map(n => deepClone(n));

    const copiedIds = new Set(copiedNodes.map(n => n.id));
    const copiedEdges = this._workflow.edges
      .filter(e => copiedIds.has(e.fromNode) && copiedIds.has(e.toNode))
      .map(e => deepClone(e));

    return {
      format: 'aetherflow.nodes.v1',
      nodes: copiedNodes,
      edges: copiedEdges
    };
  }

  pasteNodes(clipboard, offset = { x: 40, y: 40 }) {
    if (!this._workflow || !clipboard || !Array.isArray(clipboard.nodes)) {
      return { nodes: [], edges: [] };
    }

    const sourceNodes = clipboard.nodes.filter(n => n && typeof n === 'object' && n.type !== 'core.start');
    if (sourceNodes.length === 0) {
      return { nodes: [], edges: [] };
    }

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const { x: dx, y: dy } = normalizeOffset(offset);

    const existingNodeIds = new Set(this._workflow.nodes.map(n => n.id));
    const existingEdgeIds = new Set(this._workflow.edges.map(e => e.id));
    const idMap = new Map();
    const addedNodes = [];
    const addedEdges = [];

    for (const src of sourceNodes) {
      const cloned = deepClone(src);
      const newId = this._nextUniqueId('n', existingNodeIds);
      if (typeof src.id === 'string') {
        idMap.set(src.id, newId);
      }
      cloned.id = newId;
      const basePos = cloned.position && typeof cloned.position === 'object' ? cloned.position : { x: 0, y: 0 };
      cloned.position = {
        x: Math.round((Number.isFinite(basePos.x) ? basePos.x : 0) + dx),
        y: Math.round((Number.isFinite(basePos.y) ? basePos.y : 0) + dy)
      };
      if (!cloned.config || typeof cloned.config !== 'object') cloned.config = {};
      if (!cloned.resilience || typeof cloned.resilience !== 'object') {
        cloned.resilience = { timeoutMs: 10000, maxRetries: 0, retryDelayMs: 500 };
      }

      this._workflow.nodes.push(cloned);
      addedNodes.push(cloned);
    }

    const usedOutPorts = new Set();
    for (const srcEdge of Array.isArray(clipboard.edges) ? clipboard.edges : []) {
      if (!srcEdge) continue;
      const newFrom = idMap.get(srcEdge.fromNode);
      const newTo = idMap.get(srcEdge.toNode);
      if (!newFrom || !newTo || newFrom === newTo) continue;
      if (typeof srcEdge.fromPort !== 'string' || typeof srcEdge.toPort !== 'string') continue;

      const outKey = `${newFrom}::${srcEdge.fromPort}`;
      if (usedOutPorts.has(outKey)) continue;
      usedOutPorts.add(outKey);

      const newEdge = {
        id: this._nextUniqueId('e', existingEdgeIds),
        fromNode: newFrom,
        fromPort: srcEdge.fromPort,
        toNode: newTo,
        toPort: srcEdge.toPort
      };
      this._workflow.edges.push(newEdge);
      addedEdges.push(newEdge);
    }

    this._pushUndo(before);
    this._notify();
    return { nodes: addedNodes, edges: addedEdges };
  }

  duplicateNodes(nodeIds, offset = { x: 40, y: 40 }) {
    const clip = this.copyNodes(nodeIds);
    return this.pasteNodes(clip, offset);
  }

  addVariable(name, def = {}) {
    if (!this._workflow || typeof name !== 'string') return false;
    const key = name.trim();
    if (key.length === 0) return false;
    if (Object.prototype.hasOwnProperty.call(this._workflow.variables, key)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    this._workflow.variables[key] = normalizeVariableDef(key, def);
    this._pushUndo(before);
    this._notify();
    return true;
  }

  renameVariable(oldName, newName) {
    if (!this._workflow || typeof oldName !== 'string' || typeof newName !== 'string') return false;
    const trimmedNew = newName.trim();
    if (trimmedNew.length === 0 || trimmedNew === oldName) return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, oldName)) return false;
    if (Object.prototype.hasOwnProperty.call(this._workflow.variables, trimmedNew)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);

    const rebuilt = {};
    for (const [k, v] of Object.entries(this._workflow.variables)) {
      if (k === oldName) {
        const updated = deepClone(v);
        if (!updated.label || updated.label === oldName) {
          updated.label = trimmedNew;
        }
        rebuilt[trimmedNew] = updated;
      } else {
        rebuilt[k] = v;
      }
    }
    this._workflow.variables = rebuilt;

    this._pushUndo(before);
    this._notify();
    return true;
  }

  updateVariable(name, patch) {
    if (!this._workflow || typeof name !== 'string' || !patch || typeof patch !== 'object') return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, name)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    const current = this._workflow.variables[name];

    const nextType = patch.type !== undefined && VALID_VAR_TYPES.has(patch.type)
      ? patch.type
      : (VALID_VAR_TYPES.has(current.type) ? current.type : 'string');

    const rawDefault = Object.prototype.hasOwnProperty.call(patch, 'default')
      ? patch.default
      : current.default;

    const nextDef = {
      type: nextType,
      default: coerceVariableDefault(rawDefault, nextType),
      exposed: patch.exposed !== undefined ? Boolean(patch.exposed) : Boolean(current.exposed),
      label: typeof patch.label === 'string' && patch.label.trim() !== '' ? patch.label : (current.label || name)
    };

    this._workflow.variables[name] = nextDef;

    if (serializeWorkflow(this._workflow) !== before) {
      this._pushUndo(before);
      this._notify();
    }
    return true;
  }

  deleteVariable(name) {
    if (!this._workflow || typeof name !== 'string') return false;
    if (!Object.prototype.hasOwnProperty.call(this._workflow.variables, name)) return false;

    this._flushPendingDrag();
    const before = serializeWorkflow(this._workflow);
    delete this._workflow.variables[name];
    this._pushUndo(before);
    this._notify();
    return true;
  }
}
