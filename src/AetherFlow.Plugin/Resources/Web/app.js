import {
  ANNOTATION_COLORS,
  COMPLETION_PRESETS,
  DEFAULT_COMPLETION_CONFIG,
  DEFAULT_STUDIO_SETTINGS,
  GraphStore,
  KEYBOARD_SHORTCUTS,
  MAX_WATCHED_ITEMS,
  buildCommandPaletteItems,
  canOfferExtractSubWorkflow,
  classifyContractBinding,
  computeBackEdgeIds,
  computeEdgeGeometry,
  computeExecutionStats,
  computeMarqueeRect,
  computeMinimapLayout,
  computeSelectionBounds,
  computeTidyLayout,
  computeTidySelectionLayout,
  computeToggleMuteTarget,
  escapeRegexPattern,
  filterAndSortExecutions,
  filterAndSortWorkflows,
  filterTemplates,
  filterWorkflowPickerCandidates,
  formatContractBinding,
  formatDurationMs,
  formatEvalPreview,
  formatI18n,
  formatLoopProgress,
  formatNodeLabel,
  formatRelativeTime,
  getConnectableTargets,
  getExpressionCompletions,
  getLowSettleHint,
  getNodesInsideFrame,
  hasScopedBreakpoint,
  hitTestMarquee,
  indexValidationIssuesByNode,
  inferGhostPorts,
  isBundleShareCode,
  isEdgePinnedAbove,
  isParameterVisible,
  isShareCode,
  isValidVariableName,
  mergeValidationIssues,
  minimapPointToPan,
  normalizeExtensionListPayload,
  normalizeItemId,
  normalizeLanguageSetting,
  normalizeSamplePacksPayload,
  normalizeSettings,
  normalizeTrigger,
  normalizeVarDirection,
  parseBindingsText,
  parseConfigValue,
  resolveCompletionPresetExpression,
  resolveDebugFrameState,
  serializeBindingsText,
  slugifyWorkflowId,
  summarizeExtensions,
  togglePinnedItemId,
  toggleScopedBreakpoint,
  upsertLocalePattern,
  validateTriggerHotkey
} from './graph-store.js';
import {
  EXPRESSION_CATALOG_DEFAULTS,
  GAME_STATE_GROUPS,
  buildNodeCatalogItem,
  buildNodeExampleSnippet,
  buildSampleNodeId,
  filterExpressionCatalog,
  groupNodeCatalog,
  matchesGameStateQuery
} from './node-catalog.js';
import {
  StudioWsClient,
  buildWebSocketUrl,
  extractAndSanitizeSessionToken
} from './ws-client.js';
import {
  cssEscape,
  escapeHtml,
  filterLogEntries,
  formatExtensionValue,
  formatLiveVarDisplay,
  formatLogsForClipboard,
  formatTriggerSource,
  getEffectivePin as resolveEffectivePin,
  hexToRgba,
  matchesLogFilter,
  normalizeLogEntry
} from './studio-helpers.js';

const token = extractAndSanitizeSessionToken({
  search: window.location.search,
  pathname: window.location.pathname,
  hash: window.location.hash,
  host: window.location.host,
  storage: window.sessionStorage,
  replaceUrl: (cleanUrl) => window.history.replaceState(null, '', cleanUrl)
});
const wsUrl = buildWebSocketUrl(window.location.protocol, window.location.host, token);
const SAFE_ID_RE = /^[a-zA-Z0-9_-]{1,64}$/;
const GS_COLLAPSED_STORAGE_KEY = 'aetherflow.gameStateCollapsedGroups';
const DRAG_THRESHOLD_PX = 4;
const EDGE_BEND_DRAG_THRESHOLD_PX = 6;

function loadCollapsedGameStateGroups() {
  try {
    const raw = window.localStorage.getItem(GS_COLLAPSED_STORAGE_KEY);
    if (!raw) return new Set(['extensions']);
    const parsed = JSON.parse(raw);
    if (Array.isArray(parsed)) return new Set(parsed.map((id) => String(id)));
  } catch {
    // Ignore storage quota or restricted context errors.
  }
  return new Set(['extensions']);
}

function saveCollapsedGameStateGroups(set) {
  try {
    window.localStorage.setItem(GS_COLLAPSED_STORAGE_KEY, JSON.stringify(Array.from(set)));
  } catch {
    // Ignore storage quota or restricted context errors.
  }
}

const EDGE_COLOR_PALETTE = [
  { id: '', label: 'Auto', swatch: '#64748b' },
  { id: '#6366f1', label: 'Indigo', swatch: '#6366f1' },
  { id: '#8b5cf6', label: 'Violet', swatch: '#8b5cf6' },
  { id: '#10b981', label: 'Emerald', swatch: '#10b981' },
  { id: '#06b6d4', label: 'Cyan', swatch: '#06b6d4' },
  { id: '#f59e0b', label: 'Amber', swatch: '#f59e0b' },
  { id: '#f43f5e', label: 'Rose', swatch: '#f43f5e' }
];

const store = new GraphStore({ maxHistory: 100 });

const state = {
  connected: false,

  activeView: 'dashboard', // 'dashboard' | 'executions' | 'nodes' | 'editor'
  activeWorkflowId: null,
  schemas: [],
  schemaById: new Map(),
  expressionCatalog: EXPRESSION_CATALOG_DEFAULTS.slice(),
  workflows: [],
  dashFilter: 'all',
  dashSort: 'updated',
  dashView: 'list',
  dashSearch: '',
  nodesSearch: '',
  nodesCategory: 'all',
  collapsedNodeGroups: new Set(),
  searchCollapsedNodeGroups: new Set(),
  collapsedPaletteGroups: new Set(),
  searchCollapsedPaletteGroups: new Set(),
  detailNodeTypeId: null,
  detailTab: 'overview',
  exprRefSearch: '',
  exprRefGroup: 'All',
  gameStateSearch: '',
  collapsedGameStateGroups: loadCollapsedGameStateGroups(),
  lastDrawerTriggerEl: null,

  settings: normalizeSettings(DEFAULT_STUDIO_SETTINGS),
  settingsDraft: null,
  settingsTab: 'safety',
  extensions: [],
  extensionsPacksDirectory: '',
  extensionsReloading: false,
  samplePacks: [],
  sampleInstallingId: null,
  i18n: { lang: 'auto', resolvedLang: 'en', strings: {} },
  i18nSeq: 0,
  lastClientLanguage: '',
  bridgeStatusMode: 'connecting',
  bridgeStatusDetail: '',

  run: null,
  triggersStatus: null,
  history: [],
  historyTotalCount: 0,
  historyMaxRecords: 200,
  historyPersistEnabled: true,
  historyDetailsById: new Map(),
  historyLoadingIds: new Set(),
  historyErrorById: new Map(),
  execSearch: '',
  execStatusFilter: 'all',
  execWorkflowFilter: '',
  execPageLimit: 50,
  expandedRunIds: new Set(),
  execDetailTabByRun: new Map(),
  execLogFilterByRun: new Map(),
  game: null,
  logs: [],
  validation: null,
  validationIssues: [],
  validationTimer: null,
  validationSeq: 0,
  watchWorkflowTimer: null,
  invSearchTimer: null,
  invSearchSeq: 0,
  itemNameCache: new Map(),
  livePicker: null,
  testPins: {},

  selectedNodeIds: new Set(),
  selectedEdgeId: null,
  inlineEditNodeId: null,
  inspectorTab: 'params',
  focusParamKey: null,
  activeInputEl: null,

  pan: { x: 80, y: 80 },
  zoom: 0.9,
  canvasTool: 'select', // 'select' | 'pan'
  spacePanHeld: false,
  draggingNodes: null,
  draggingEdgeBend: null,
  pendingEdgeHitDrag: null,
  bendEditEdgeId: null,
  quickPicker: null,
  activeCtxPort: null,
  draggingAnnotation: null,
  resizingAnnotation: null,
  editingAnnotationId: null,
  cmdPalette: null,
  minimapLayout: null,
  draggingMinimap: null,
  panning: null,
  marquee: null,
  connectingFrom: null,
  mouseCanvas: { x: 0, y: 0 },
  clipboard: null,
  pasteCount: 0,
  breakpoints: new Set(),
  selectedCallStackIndex: null,
  lastAutoNavPauseKey: null,

  consoleOpen: false,
  consoleTab: 'logs',
  logLevelFilter: 'all',
  logSearch: '',
  logsDirty: false,
  dialogSubmit: null,
  dialogRequireCtrl: false,
  dialogConfirmLabel: 'Confirm',
  ctrlHeld: false
};

let coalescedTextEditTimer = null;

function flushCoalescedTextEdit() {
  if (coalescedTextEditTimer !== null) {
    clearTimeout(coalescedTextEditTimer);
    coalescedTextEditTimer = null;
  }
  store.commitSnapshot();
}

function updateNodeTextCoalesced(nodeId, patch, coalesceKey) {
  store.updateNode(nodeId, patch, { recordHistory: false, coalesceKey });
  if (coalescedTextEditTimer !== null) {
    clearTimeout(coalescedTextEditTimer);
  }
  coalescedTextEditTimer = setTimeout(() => {
    coalescedTextEditTimer = null;
    store.commitSnapshot();
  }, 800);
}

function getSingleSelectedNodeId() {
  if (state.selectedNodeIds.size !== 1) return null;
  return state.selectedNodeIds.values().next().value || null;
}

function isHandModeActive() {
  return state.canvasTool === 'pan' || state.spacePanHeld;
}

const $ = (id) => document.getElementById(id);
const els = {
  viewDashboard: $('view-dashboard'),
  dashPaneWorkflows: $('dash-pane-workflows'),
  dashPaneExecutions: $('dash-pane-executions'),
  dashPaneNodes: $('dash-pane-nodes'),
  viewEditor: $('view-editor'),
  navDashWorkflows: $('nav-dash-workflows'),
  navDashExecutions: $('nav-dash-executions'),
  navDashNodes: $('nav-dash-nodes'),
  navDashEditor: $('nav-dash-editor'),
  navDashSettings: $('nav-dash-settings'),
  navWfCount: $('nav-wf-count'),
  navExecCount: $('nav-exec-count'),
  navNodesCount: $('nav-nodes-count'),
  execBtnRefresh: $('exec-btn-refresh'),
  execBtnClear: $('exec-btn-clear'),
  execStatStrip: $('exec-stat-strip'),
  execStatTotal: $('exec-stat-total'),
  execStatCompleted: $('exec-stat-completed'),
  execStatFaulted: $('exec-stat-faulted'),
  execStatAborted: $('exec-stat-aborted'),
  execSearch: $('exec-search'),
  execWfFilter: $('exec-wf-filter'),
  execRetentionPill: $('exec-retention-pill'),
  execList: $('exec-list'),
  execLoadMoreWrap: $('exec-load-more-wrap'),
  execBtnLoadMore: $('exec-btn-load-more'),
  nodesTotalPill: $('nodes-total-pill'),
  nodesSearch: $('nodes-search'),
  nodesCatPills: $('nodes-cat-pills'),
  nodesGroupList: $('nodes-group-list'),
  btnNodesToggleAll: $('btn-nodes-toggle-all'),
  btnOpenExprRef: $('btn-open-expr-ref'),
  btnPaletteOpenGuide: $('btn-palette-open-guide'),
  btnInspHelp: $('btn-insp-help'),
  nodeDetailBackdrop: $('node-detail-backdrop'),
  ndCatBadge: $('nd-cat-badge'),
  ndTypeCopy: $('nd-type-copy'),
  ndTitle: $('nd-title'),
  ndBody: $('nd-body'),
  btnCloseNd: $('btn-close-nd'),
  btnNdCopyType: $('btn-nd-copy-type'),
  btnNdAddCanvas: $('btn-nd-add-canvas'),
  exprRefBackdrop: $('expr-ref-backdrop'),
  exprRefSearch: $('expr-ref-search'),
  exprRefGroupPills: $('expr-ref-group-pills'),
  exprRefList: $('expr-ref-list'),
  btnCloseExprRef: $('btn-close-expr-ref'),
  dashBridgeStatus: $('dash-bridge-status'),
  dashBridgePort: $('dash-bridge-port'),
  dashTriggersArmed: $('dash-triggers-armed'),
  dashTriggersArmedLabel: $('dash-triggers-armed-label'),
  btnTriggersArmed: $('btn-triggers-armed'),
  btnTriggersArmedLabel: $('btn-triggers-armed-label'),
  btnOpenTriggers: $('btn-open-triggers'),
  btnTriggersCount: $('btn-triggers-count'),
  triggersBackdrop: $('triggers-backdrop'),
  btnCloseTriggers: $('btn-close-triggers'),
  btnTriggersDone: $('btn-triggers-done'),
  trigWfEnabled: $('trig-wf-enabled'),
  btnAddTrigger: $('btn-add-trigger'),
  triggersList: $('triggers-list'),
  btnThemeDash: $('btn-theme-dash'),
  dashBtnRefresh: $('dash-btn-refresh'),
  dashBtnTemplates: $('dash-btn-templates'),
  dashBtnImport: $('dash-btn-import'),
  dashBtnNew: $('dash-btn-new'),
  statTotal: $('stat-total'),
  statValid: $('stat-valid'),
  statWarn: $('stat-warn'),
  statInvalid: $('stat-invalid'),
  dashSearch: $('dash-search'),
  dashSort: $('dash-sort'),
  dashViewList: $('dash-view-list'),
  dashViewGrid: $('dash-view-grid'),
  dashWfList: $('dash-wf-list'),

  btnBackDashboard: $('btn-back-dashboard'),
  wfSelect: $('wf-select'),
  subwfBreadcrumb: $('subwf-breadcrumb'),
  dirtyPill: $('dirty-pill'),
  btnWfMenu: $('btn-wf-menu'),
  wfMenu: $('wf-menu'),
  btnSave: $('btn-save'),
  btnRun: $('btn-run'),
  btnDryRun: $('btn-dry-run'),
  btnPause: $('btn-pause'),
  btnPauseLabel: $('btn-pause-label'),
  btnStep: $('btn-step'),
  btnStepInto: $('btn-step-into'),
  btnStepOut: $('btn-step-out'),
  btnStop: $('btn-stop'),
  debugCallstackBar: $('debug-callstack-bar'),
  runStatusPill: $('run-status-pill'),
  runStatusText: $('run-status-text'),
  runDryPill: $('run-dry-pill'),
  wsPill: $('ws-pill'),
  wsPillText: $('ws-pill-text'),
  valChip: $('val-chip'),
  valChipText: $('val-chip-text'),
  btnSettings: $('btn-settings'),
  btnTheme: $('btn-theme'),

  stageContainer: $('stage-container'),
  canvasStage: $('canvas-stage'),
  annotationLayer: $('annotation-layer'),
  edgeLayer: $('edge-layer'),
  edgeOverlayLayer: $('edge-overlay-layer'),
  nodeLayer: $('node-layer'),
  selectionMarquee: $('selection-marquee'),
  canvasMinimap: $('canvas-minimap'),
  minimapSvg: $('minimap-svg'),
  leftDock: $('left-dock'),
  dockReopenBar: $('dock-reopen-bar'),
  btnDockOpen: $('btn-dock-open'),
  btnDockOpenVars: $('btn-dock-open-vars'),
  btnDockOpenGame: $('btn-dock-open-game'),
  btnDockClose: $('btn-dock-close'),
  tabNodes: $('tab-nodes'),
  tabVars: $('tab-vars'),
  tabGame: $('tab-game'),
  paneNodes: $('pane-nodes'),
  paneVars: $('pane-vars'),
  paneGame: $('pane-game'),
  paletteSearch: $('palette-search'),
  paletteList: $('palette-list'),
  varList: $('var-list'),
  btnAddVar: $('btn-add-var'),
  gsStatusBanner: $('gs-status-banner'),
  gsStatusLabel: $('gs-status-label'),
  gsSearch: $('gs-search'),
  gameStateList: $('game-state-list'),
  btnGsRefresh: $('btn-gs-refresh'),

  edgeCustomizer: $('edge-customizer'),
  edgeStyleTabs: $('edge-style-tabs'),
  edgeLoopSideTabs: $('edge-loop-side-tabs'),
  btnEdgeAbove: $('btn-edge-above'),
  edgeColorSwatches: $('edge-color-swatches'),
  btnEdgeLabel: $('btn-edge-label'),
  btnEdgeBend: $('btn-edge-bend'),
  btnEdgeReset: $('btn-edge-reset'),
  btnEdgeDelete: $('btn-edge-delete'),
  btnEdgeClose: $('btn-edge-close'),

  selectionBar: $('selection-bar'),
  selBarCount: $('sel-bar-count'),
  btnSelCopy: $('btn-sel-copy'),
  btnSelDup: $('btn-sel-dup'),
  btnSelAlign: $('btn-sel-align'),
  selAlignMenu: $('sel-align-menu'),
  btnSelTidy: $('btn-sel-tidy'),
  btnSelDisconnect: $('btn-sel-disconnect'),
  btnSelMute: $('btn-sel-mute'),
  btnSelExtract: $('btn-sel-extract'),
  btnSelDelete: $('btn-sel-delete'),

  inspectorDrawer: $('inspector-drawer'),
  inspHeading: $('insp-heading'),
  inspSubtitle: $('insp-subtitle'),
  inspNodeId: $('insp-node-id'),
  inspBody: $('insp-body'),
  btnExpandStudio: $('btn-expand-studio'),
  btnDupNode: $('btn-dup-node'),
  btnDelNode: $('btn-del-node'),
  btnCloseInsp: $('btn-close-insp'),

  canvasToolTabs: $('canvas-tool-tabs'),
  btnToolSelect: $('btn-tool-select'),
  btnToolPan: $('btn-tool-pan'),
  btnUndo: $('btn-undo'),
  btnRedo: $('btn-redo'),
  btnZoomOut: $('btn-zoom-out'),
  btnZoomIn: $('btn-zoom-in'),
  zoomLabel: $('zoom-label'),
  btnFit: $('btn-fit'),
  btnAutoLayout: $('btn-auto-layout'),
  btnShortcuts: $('btn-shortcuts'),
  btnMinimap: $('btn-minimap'),
  btnCmdPalette: $('btn-cmd-palette'),

  consolePill: $('console-pill'),
  consoleStepCount: $('console-step-count'),
  consoleLastMsg: $('console-last-msg'),
  consoleDrawer: $('console-drawer'),
  ctabLogs: $('ctab-logs'),
  ctabVal: $('ctab-val'),
  ctabHistory: $('ctab-history'),
  drawerStepCounter: $('drawer-step-counter'),
  btnClearLogs: $('btn-clear-logs'),
  btnCloseConsole: $('btn-close-console'),
  consoleLogsPane: $('console-logs-pane'),
  consoleLogsToolbar: $('console-logs-toolbar'),
  consoleLogsList: $('console-logs-list'),
  consoleLogSearch: $('console-log-search'),
  btnCopyLogs: $('btn-copy-logs'),
  consoleValPane: $('console-val-pane'),
  consoleHistoryPane: $('console-history-pane'),

  contextMenu: $('context-menu'),
  quickNodePicker: $('quick-node-picker'),
  quickPickerTitle: $('quick-picker-title'),
  quickPickerSearch: $('quick-picker-search'),
  quickPickerList: $('quick-picker-list'),
  quickPickerFooter: $('quick-picker-footer'),
  studioBackdrop: $('studio-backdrop'),
  studioCatPill: $('studio-cat-pill'),
  studioTitle: $('studio-title'),
  studioType: $('studio-type'),
  studioNodeId: $('studio-node-id'),
  studioContextList: $('studio-context-list'),
  studioParamsBody: $('studio-params-body'),
  studioOutputBody: $('studio-output-body'),
  studioPinStatus: $('studio-pin-status'),
  btnStudioTest: $('btn-studio-test'),
  btnStudioClose: $('btn-studio-close'),

  settingsBackdrop: $('settings-backdrop'),
  settingsContent: $('settings-content'),
  btnSettingsClose: $('btn-settings-close'),
  btnSettingsCancel: $('btn-settings-cancel'),
  btnSettingsSave: $('btn-settings-save'),
  btnSettingsReset: $('btn-settings-reset'),

  dialogBackdrop: $('dialog-backdrop'),
  dialogTitle: $('dialog-title'),
  dialogClose: $('dialog-close'),
  dialogForm: $('dialog-form'),
  dialogContent: $('dialog-content'),
  dialogError: $('dialog-error'),

  livePickerBackdrop: $('live-picker-backdrop'),
  livePickerTitle: $('live-picker-title'),
  livePickerRefresh: $('live-picker-refresh'),
  livePickerClose: $('live-picker-close'),
  livePickerTabs: $('live-picker-tabs'),
  livePickerTabInv: $('live-picker-tab-inv'),
  livePickerTabAll: $('live-picker-tab-all'),
  livePickerOptionRow: $('live-picker-option-row'),
  livePickerExtraCheck: $('live-picker-extra-check'),
  livePickerExtraLabel: $('live-picker-extra-label'),
  livePickerSearch: $('live-picker-search'),
  livePickerList: $('live-picker-list'),

  templatesBackdrop: $('templates-backdrop'),
  templatesClose: $('templates-close'),
  tplCatPills: $('tpl-cat-pills'),
  tplSearch: $('tpl-search'),
  tplGrid: $('tpl-grid'),

  importPreflightBackdrop: $('import-preflight-backdrop'),
  impPfClose: $('imp-pf-close'),
  impStepInput: $('imp-step-input'),
  impStepReview: $('imp-step-review'),
  impPfFile: $('imp-pf-file'),
  impPfText: $('imp-pf-text'),
  impPfFormatBadge: $('imp-pf-format-badge'),
  impPfError: $('imp-pf-error'),
  impPfCancel: $('imp-pf-cancel'),
  impPfInspect: $('imp-pf-inspect'),
  impPfSummary: $('imp-pf-summary'),
  impPfBundleResolutions: $('imp-pf-bundle-resolutions'),
  impPfTargetRow: $('imp-pf-target-row'),
  impPfTargetId: $('imp-pf-target-id'),
  impPfOverwriteRow: $('imp-pf-overwrite-row'),
  impPfOverwrite: $('imp-pf-overwrite'),
  impPfReviewError: $('imp-pf-review-error'),
  impPfBack: $('imp-pf-back'),
  impPfConfirm: $('imp-pf-confirm'),
  dialogCancel: $('dialog-cancel'),
  dialogSecondary: $('dialog-secondary'),
  dialogConfirm: $('dialog-confirm'),
  shortcutsBackdrop: $('shortcuts-backdrop'),
  shortcutsBody: $('shortcuts-body'),
  btnShortcutsClose: $('btn-shortcuts-close'),
  cmdPaletteBackdrop: $('cmd-palette-backdrop'),
  cmdPaletteInput: $('cmd-palette-input'),
  cmdPaletteList: $('cmd-palette-list'),
  extractSubwfBackdrop: $('extract-subwf-backdrop'),
  extSubClose: $('ext-sub-close'),
  extSubName: $('ext-sub-name'),
  extSubId: $('ext-sub-id'),
  extSubPreview: $('ext-sub-preview'),
  extSubError: $('ext-sub-error'),
  extSubCancel: $('ext-sub-cancel'),
  extSubConfirm: $('ext-sub-confirm'),
  toastStack: $('toast-stack')
};

// =============================================================================
// 1. Utilities & Toast
// =============================================================================

function isEditableElement(target) {
  if (!target || typeof target !== 'object') return false;
  const tag = (target.tagName || '').toUpperCase();
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || Boolean(target.isContentEditable);
}

function showToast(message) {
  const el = document.createElement('div');
  el.className = 'toast';
  el.textContent = message;
  els.toastStack.appendChild(el);
  setTimeout(() => el.remove(), 2400);
}

function copyText(text, label = null) {
  if (navigator.clipboard && navigator.clipboard.writeText) {
    navigator.clipboard.writeText(text).catch(() => {});
  }
  showToast(label || `Copied ${text}`);
}

function portClass(portId) {
  if (portId === 'exec.body') return 'port-body';
  if (portId === 'exec.done') return 'port-done';
  if (portId === 'exec.true') return 'port-true';
  if (portId === 'exec.false') return 'port-false';
  if (portId === 'exec.error') return 'port-error';
  return 'port-default';
}

function defaultPortColor(portId, isLoop = false, palette = null) {
  const p = palette || resolveEdgePalette();
  if (portId === 'exec.body') return p.body;
  if (portId === 'exec.done') return p.done;
  if (portId === 'exec.true') return p.true;
  if (portId === 'exec.false') return p.false;
  if (portId === 'exec.error') return p.error;
  if (isLoop) return p.loop;
  return p.default;
}

function t(key, params = null, fallback = null) {
  return formatI18n(state.i18n && state.i18n.strings, key, params, fallback);
}

function tNode(typeId, fallbackDisplayName) {
  return formatNodeLabel(state.i18n && state.i18n.strings, typeId, fallbackDisplayName);
}

function applyI18nDom() {
  const resolved = (state.i18n && state.i18n.resolvedLang) || 'en';
  document.documentElement.lang = resolved;

  document.querySelectorAll('[data-i18n]').forEach((el) => {
    const key = el.dataset.i18n;
    if (!key) return;
    if (el.dataset.i18nDefault === undefined) el.dataset.i18nDefault = el.textContent;
    el.textContent = t(key, null, el.dataset.i18nDefault);
  });

  document.querySelectorAll('[data-i18n-placeholder]').forEach((el) => {
    const key = el.dataset.i18nPlaceholder;
    if (!key) return;
    if (el.dataset.i18nPlaceholderDefault === undefined) el.dataset.i18nPlaceholderDefault = el.getAttribute('placeholder') || '';
    el.setAttribute('placeholder', t(key, null, el.dataset.i18nPlaceholderDefault));
  });

  document.querySelectorAll('[data-i18n-title]').forEach((el) => {
    const key = el.dataset.i18nTitle;
    if (!key) return;
    if (el.dataset.i18nTitleDefault === undefined) el.dataset.i18nTitleDefault = el.getAttribute('title') || '';
    el.setAttribute('title', t(key, null, el.dataset.i18nTitleDefault));
  });

  applyTheme(state.settings.theme);
  setBridgeStatus(state.bridgeStatusMode || (state.connected ? 'online' : 'offline'), state.bridgeStatusDetail || '');
  applyRunStateIncremental();
  if (state.logs.length === 0 && els.consoleLastMsg) {
    els.consoleLastMsg.textContent = t('console.hint', null, 'Right-click canvas, nodes, or wires for quick actions.');
  }
  if (state.triggersStatus) applyTriggersStatus(state.triggersStatus);
  if (state.schemas.length > 0) {
    renderPalette();
    renderNodesCatalog();
  }
  if (state.activeView === 'dashboard') {
    renderDashboard();
  }
  if (els.settingsBackdrop && !els.settingsBackdrop.classList.contains('hidden')) {
    renderSettingsModal();
  }
  if (state.activeView === 'editor' && getSingleSelectedNodeId() && !isEditableElement(document.activeElement)) {
    renderInspector();
  }
}

function applyI18nBundle(bundle) {
  if (!bundle || typeof bundle !== 'object') return;
  state.i18n = {
    lang: normalizeLanguageSetting(bundle.lang),
    resolvedLang: typeof bundle.resolvedLang === 'string' && bundle.resolvedLang ? bundle.resolvedLang : 'en',
    strings: bundle.strings && typeof bundle.strings === 'object' ? bundle.strings : {}
  };
  applyI18nDom();
}

async function refreshI18nBundle(langOverride = null) {
  if (!state.connected) return;
  const seq = ++state.i18nSeq;
  const requested = langOverride !== null ? langOverride : (state.settings.language || 'auto');
  try {
    const bundle = await rpc('i18n.getBundle', { lang: requested });
    if (seq !== state.i18nSeq) return;
    applyI18nBundle(bundle);
  } catch {
    // Keep last loaded localization bundle when bridge is briefly unavailable.
  }
}

function applyTheme(theme) {
  const next = theme === 'light' ? 'light' : 'dark';
  document.documentElement.setAttribute('data-theme', next);
  state.settings.theme = next;
  els.btnTheme.textContent = next === 'light' ? t('nav.themeDark', null, 'Dark') : t('nav.themeLight', null, 'Light');
  els.btnThemeDash.textContent = next === 'light'
    ? t('nav.switchDarkMode', null, 'Switch to Dark Mode')
    : t('nav.switchLightMode', null, 'Switch to Light Mode');
  if (state.activeView === 'editor') renderEdges();
}

function setBridgeStatus(mode, detail = '', meta = null) {
  state.connected = mode === 'online';
  state.bridgeStatusMode = mode;
  state.bridgeStatusDetail = detail;
  const likelyExpired = Boolean(mode === 'offline' && meta && meta.likelyExpired);
  const expiredHint = t('bridge.sessionExpiredHint', null, 'Session expired? Re-open from /af web');
  const label = mode === 'online'
    ? t('bridge.online', null, 'Online')
    : (mode === 'connecting'
      ? t('bridge.connecting', null, 'Connecting')
      : (likelyExpired ? expiredHint : (detail || t('bridge.offline', null, 'Offline'))));
  els.dashBridgeStatus.className = `bridge-status is-${mode}`;
  els.dashBridgeStatus.innerHTML = `<span class="chip-dot"></span><span>${escapeHtml(label)}</span>`;
  els.dashBridgePort.textContent = `${window.location.host} · Token Auth`;

  els.wsPillText.textContent = mode === 'online' ? t('bridge.connected', null, 'Connected') : label;
  els.wsPill.className = `chip ${mode === 'online' ? 'chip-ok' : (mode === 'connecting' ? 'chip-warn' : 'chip-err')}`;
  els.wsPill.title = mode === 'online'
    ? 'Loopback WebSocket bridge connected'
    : (likelyExpired ? expiredHint : `${label} — click to retry immediately`);
}

// =============================================================================
// 2. WebSocket JSON-RPC & Real-Time Push Bridge
// =============================================================================

function rpc(method, params = {}, options = {}) {
  return wsClient.rpc(method, params, options);
}

function addLocalLog(level, message, nodeId = null) {
  appendLogEntry({
    timestampUtc: new Date().toISOString(),
    level,
    nodeId,
    message
  });
}

function appendLogEntry(entry) {
  const normalized = normalizeLogEntry(entry);
  if (!normalized) return;
  state.logs.unshift(normalized);
  if (state.logs.length > 200) state.logs.pop();
  els.consoleLastMsg.textContent = (normalized.nodeId ? `[${normalized.nodeId}] ` : '') + normalized.message;
  if (!state.consoleOpen || state.consoleTab !== 'logs') {
    state.logsDirty = true;
    return;
  }
  if (!matchesLogFilter(normalized, state.logLevelFilter, state.logSearch)) return;
  const host = els.consoleLogsList || els.consoleLogsPane;
  if (!host) return;
  const emptyNote = host.querySelector('.empty-note');
  if (emptyNote) emptyNote.remove();
  host.prepend(buildLogRowElement(normalized));
  while (host.children.length > 200) {
    host.removeChild(host.lastElementChild);
  }
}

function applyNodeSchemas(schemas) {
  state.schemas = Array.isArray(schemas) ? schemas : [];
  state.schemaById = new Map(state.schemas.map((s) => [s.typeId, s]));
  els.navNodesCount.textContent = String(state.schemas.length);
  renderPalette();
  renderNodesCatalog();
  if (state.detailNodeTypeId && !els.nodeDetailBackdrop.classList.contains('hidden')) {
    renderNodeDetailDrawer();
  }
}

function applyServerSettings(raw, options = {}) {
  const prevLang = state.settings.language;
  state.settings = normalizeSettings(raw, DEFAULT_STUDIO_SETTINGS);
  applyTheme(state.settings.theme);
  syncMinimapVisibility();
  els.dashBridgePort.textContent = `${window.location.host} · Token Auth`;
  if (state.activeView === 'editor') {
    renderEdgeCustomizer();
    renderEdges();
  }
  if (!els.paneGame.classList.contains('hidden')) {
    renderGameStatePanel();
  }
  if (!options.skipI18nRefresh && state.connected && prevLang !== state.settings.language) {
    refreshI18nBundle(state.settings.language).catch(() => {});
  }
}

function scheduleWatchWorkflow(immediate = false) {
  if (state.watchWorkflowTimer) {
    clearTimeout(state.watchWorkflowTimer);
    state.watchWorkflowTimer = null;
  }
  if (!state.connected) return;

  const send = () => {
    state.watchWorkflowTimer = null;
    if (!state.connected) return;
    const wf = store.workflow || null;
    rpc('game.watchWorkflow', { workflow: wf }).catch(() => {});
  };

  if (immediate) send();
  else state.watchWorkflowTimer = setTimeout(send, 300);
}

async function setPinnedWatchedItem(rawItemId, shouldPin) {
  const id = normalizeItemId(rawItemId);
  if (id === 0) {
    showToast('Enter a valid FFXIV Item ID.');
    return false;
  }

  const current = Array.isArray(state.settings.watchedItemIds) ? state.settings.watchedItemIds : [];
  if (shouldPin && current.includes(id)) {
    showToast(`Item #${id} is already pinned.`);
    return false;
  }
  if (shouldPin && current.length >= MAX_WATCHED_ITEMS) {
    showToast(`Watch list cap (${MAX_WATCHED_ITEMS}) reached. Unpin an item first.`);
    return false;
  }

  const nextIds = togglePinnedItemId(current, id, shouldPin, MAX_WATCHED_ITEMS);
  if (!state.connected) {
    state.settings = normalizeSettings({ ...state.settings, watchedItemIds: nextIds }, DEFAULT_STUDIO_SETTINGS);
    renderGameStatePanel();
    return true;
  }

  try {
    const res = await rpc('game.setWatchedItems', { pinnedItemIds: nextIds });
    if (res && Array.isArray(res.pinnedItemIds)) {
      state.settings = normalizeSettings({ ...state.settings, watchedItemIds: res.pinnedItemIds }, DEFAULT_STUDIO_SETTINGS);
    }
    const fresh = await rpc('game.status').catch(() => null);
    if (fresh) state.game = fresh;
    renderGameStatePanel();
    showToast(shouldPin ? `Pinned Item #${id}` : `Unpinned Item #${id}`);
    return true;
  } catch (err) {
    showToast(`Inventory watch update failed: ${err.message}`);
    return false;
  }
}

function applyExpressionCatalog(symbols) {
  state.expressionCatalog = Array.isArray(symbols) && symbols.length > 0
    ? symbols
    : EXPRESSION_CATALOG_DEFAULTS.slice();
  if (!els.exprRefBackdrop.classList.contains('hidden')) {
    renderExprRefList();
  }
  if (!els.paneGame.classList.contains('hidden')) {
    renderGameStatePanel();
  }
}

function applyExtensionsPayload(payload) {
  const normalized = normalizeExtensionListPayload(payload);
  if (normalized.packsDirectory) state.extensionsPacksDirectory = normalized.packsDirectory;
  state.extensions = normalized.extensions;
  if (payload && Array.isArray(payload.samples)) {
    state.samplePacks = normalizeSamplePacksPayload(payload);
  }
  if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'extensions') {
    renderSettingsModal();
  }
}

async function refreshExtensions() {
  if (!state.connected) return;
  try {
    const [res, samplesRes] = await Promise.all([
      rpc('extensions.list'),
      rpc('extensions.listSamplePacks').catch(() => null)
    ]);
    if (samplesRes) state.samplePacks = normalizeSamplePacksPayload(samplesRes);
    applyExtensionsPayload(res);
  } catch {
    // Keep cached extension list if offline
  }
}

async function reloadExtensionPacks() {
  if (!state.connected) {
    showToast('Connect to the FFXIV plugin to reload declarative packs.');
    return;
  }
  if (state.extensionsReloading) return;
  state.extensionsReloading = true;
  if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'extensions') {
    renderSettingsModal();
  }
  try {
    const res = await rpc('extensions.reloadPacks');
    applyExtensionsPayload(res);
    const summary = summarizeExtensions(state.extensions);
    const faultNote = summary.faulted > 0 ? ` (${summary.faulted} faulted)` : '';
    showToast(`Reloaded ${summary.total} extension pack(s)${faultNote}.`);
  } catch (err) {
    showToast(`Pack reload failed: ${err.message}`);
  } finally {
    state.extensionsReloading = false;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'extensions') {
      renderSettingsModal();
    }
  }
}

async function installSamplePack(packId, overwrite = false) {
  if (!state.connected) {
    showToast('Connect to the FFXIV plugin to install sample packs.');
    return;
  }
  if (state.sampleInstallingId) return;
  state.sampleInstallingId = packId;
  if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'extensions') {
    renderSettingsModal();
  }
  try {
    const res = await rpc('extensions.installSamplePack', { packId, overwrite });
    applyExtensionsPayload(res);
    showToast(`Installed sample pack "${res.name}" (${res.fileName}).`);
  } catch (err) {
    showToast(`Sample pack install failed: ${err.message}`);
  } finally {
    state.sampleInstallingId = null;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'extensions') {
      renderSettingsModal();
    }
  }
}

function openImportPackDialog() {
  if (!state.connected) {
    showToast('Connect to the FFXIV plugin to import a .pack.json manifest.');
    return;
  }
  openDialog({
    title: t('ext.importPackTitle', null, 'Import Declarative Pack (.pack.json)'),
    confirmLabel: t('ext.importPackButton', null, 'Import .pack.json'),
    bodyHtml: `
      <div class="field-help" style="margin-bottom:8px;">${escapeHtml(t('ext.importPackHint', null, 'Paste a Tier 1 *.pack.json manifest or select a local file. The manifest is validated before writing to your packs folder.'))}</div>
      <div style="margin-bottom:8px;"><input id="d-pack-file" class="input" type="file" accept=".json,application/json" /></div>
      <div><textarea id="d-pack-json" class="input mono" rows="9" placeholder="{&quot;packSchemaVersion&quot;:1,&quot;packId&quot;:&quot;my-pack&quot;,...}"></textarea></div>
      <label class="switch-row" style="margin-top:8px;"><span>${escapeHtml(t('ext.overwriteExistingPack', null, 'Overwrite existing pack file'))}</span><span class="switch"><input id="d-pack-overwrite" type="checkbox" /><span class="switch-track"></span></span></label>
    `,
    onSubmit: async (root) => {
      const rawJson = root.querySelector('#d-pack-json').value.trim();
      const overwrite = root.querySelector('#d-pack-overwrite').checked;
      if (!rawJson) throw new Error('Pack JSON cannot be empty.');
      const res = await rpc('extensions.importPack', { json: rawJson, overwrite });
      applyExtensionsPayload(res);
      showToast(`Imported pack "${res.name}" (${res.fileName}).`);
    }
  });
  const fileEl = document.getElementById('d-pack-file');
  const textEl = document.getElementById('d-pack-json');
  if (fileEl && textEl) {
    fileEl.addEventListener('change', async () => {
      const f = fileEl.files && fileEl.files[0];
      if (!f) return;
      if (f.size > 1024 * 1024) {
        fileEl.value = '';
        showToast('Pack file exceeds the 1 MiB safety limit.');
        return;
      }
      textEl.value = await f.text();
    });
  }
}

async function handleBridgeOpen() {
  try {
    const [schemas, exprCatalog, settings, logs, trigStatus, extPayload, samplePayload, i18nBundle] = await Promise.all([
      rpc('registry.getNodeSchemas'),
      rpc('expression.getCatalog').catch(() => EXPRESSION_CATALOG_DEFAULTS),
      rpc('settings.get').catch(() => DEFAULT_STUDIO_SETTINGS),
      rpc('run.logs').catch(() => []),
      rpc('triggers.status').catch(() => null),
      rpc('extensions.list').catch(() => null),
      rpc('extensions.listSamplePacks').catch(() => null),
      rpc('i18n.getBundle').catch(() => null)
    ]);
    applyNodeSchemas(schemas);
    applyExpressionCatalog(exprCatalog);
    applyServerSettings(settings, { skipI18nRefresh: Boolean(i18nBundle) });
    if (i18nBundle) applyI18nBundle(i18nBundle);
    applyTriggersStatus(trigStatus);
    if (samplePayload) state.samplePacks = normalizeSamplePacksPayload(samplePayload);
    if (extPayload) applyExtensionsPayload(extPayload);

    const nextLogs = [];
    if (Array.isArray(logs)) {
      for (const entry of logs) {
        const norm = normalizeLogEntry(entry);
        if (norm) nextLogs.push(norm);
      }
      nextLogs.reverse();
      if (nextLogs.length > 200) nextLogs.length = 200;
    }
    state.logs = nextLogs;
    if (nextLogs.length > 0) {
      const top = nextLogs[0];
      els.consoleLastMsg.textContent = (top.nodeId ? `[${top.nodeId}] ` : '') + top.message;
    }
    if (state.consoleOpen && state.consoleTab === 'logs') {
      state.logsDirty = false;
      renderLogs();
    } else {
      state.logsDirty = true;
    }

    state.historyMaxRecords = state.settings.maxExecutionHistoryRecords || 200;
    state.historyPersistEnabled = Boolean(state.settings.persistExecutionHistory);
    refreshExecutionHistory().catch(() => {});

    await refreshWorkflowList();
    if (state.activeView === 'editor') {
      const target = state.activeWorkflowId || (state.workflows[0] && state.workflows[0].id);
      if (target && (!store.workflow || store.workflow.id !== target)) {
        await loadWorkflowById(target, { silent: true });
      } else if (store.workflow) {
        scheduleValidation();
        scheduleWatchWorkflow(true);
      }
    }
  } catch (err) {
    addLocalLog('ERROR', `Bridge initialization failed: ${err.message}`);
  }
}

function handleBridgeEvent(event, payload) {
  if (event === 'run.state') {
    state.run = payload;
    if (state.run && Array.isArray(state.run.breakpoints)) {
      state.breakpoints = new Set(state.run.breakpoints);
    }
    applyRunStateIncremental();
    const st = String((state.run && state.run.status) || '').toLowerCase();
    if (st === 'completed' || st === 'faulted' || st === 'aborted') {
      scheduleRefreshExecutionHistory(150);
    }
  } else if (event === 'run.log') {
    appendLogEntry(payload);
  } else if (event === 'game.status') {
    state.game = payload;
    const nextClientLang = String((state.game && state.game.clientLanguage) || '');
    if (nextClientLang && nextClientLang !== state.lastClientLanguage) {
      const hadPrev = Boolean(state.lastClientLanguage);
      state.lastClientLanguage = nextClientLang;
      if (hadPrev && state.settings.language === 'auto') {
        refreshI18nBundle('auto').catch(() => {});
      }
    }
    if (state.game && Array.isArray(state.game.watchedItems)) {
      for (const wi of state.game.watchedItems) {
        if (wi && wi.itemId && wi.name) state.itemNameCache.set(Number(wi.itemId), String(wi.name));
      }
    }
    if (!els.paneGame.classList.contains('hidden')) {
      renderGameStatePanel();
    }
  } else if (event === 'registry.changed') {
    applyNodeSchemas(payload);
    if (state.activeView === 'editor') {
      renderCanvas();
      if (getSingleSelectedNodeId() && !isEditableElement(document.activeElement)) {
        renderInspector();
      }
      scheduleValidation();
    }
    addLocalLog('INFO', `Node catalog updated (${state.schemas.length} nodes).`);
  } else if (event === 'expression.catalogChanged') {
    applyExpressionCatalog(payload);
    addLocalLog('INFO', `Expression catalog updated (${state.expressionCatalog.length} symbols).`);
  } else if (event === 'workflow.changed') {
    handleRemoteWorkflowChanged(payload);
  } else if (event === 'history.changed') {
    handleRemoteHistoryChanged(payload);
  } else if (event === 'triggers.state') {
    applyTriggersStatus(payload);
  } else if (event === 'triggers.fired') {
    handleRemoteTriggerFired(payload);
  } else if (event === 'extensions.changed') {
    applyExtensionsPayload(payload);
  } else if (event === 'settings.changed') {
    applyServerSettings(payload);
    state.historyMaxRecords = state.settings.maxExecutionHistoryRecords || 200;
    state.historyPersistEnabled = Boolean(state.settings.persistExecutionHistory);
    if (state.activeView === 'executions') renderExecutionsView();
  }
}

const wsClient = new StudioWsClient({
  url: wsUrl,
  createSocket: (url) => new WebSocket(url),
  onStatusChange: (mode, detail, meta) => setBridgeStatus(mode, detail, meta),
  onOpen: () => { handleBridgeOpen(); },
  onEvent: (event, payload) => handleBridgeEvent(event, payload)
});

function connect() {
  return wsClient.connect();
}

async function handleRemoteWorkflowChanged(evt) {
  await refreshWorkflowList();
  if (!evt || state.activeView !== 'editor' || !store.workflow) return;

  const curId = store.workflow.id;
  if (evt.kind === 'deleted' && evt.workflowId === curId) {
    showToast('Active workflow was deleted in plugin.');
    const next = state.workflows[0];
    if (next) await loadWorkflowById(next.id, { silent: true });
    else showView('dashboard');
    return;
  }

  if (evt.kind === 'renamed' && evt.previousWorkflowId === curId) {
    if (!store.isDirty) {
      await loadWorkflowById(evt.workflowId, { silent: true });
    } else {
      showToast(`Workflow renamed to "${evt.workflowId}" externally.`);
    }
    return;
  }

  if (evt.kind === 'saved' && evt.workflowId === curId) {
    if (!store.isDirty) {
      const latest = await rpc('workflow.get', { id: curId }).catch(() => null);
      if (latest) {
        const curJson = JSON.stringify(store.workflow);
        const nextJson = JSON.stringify(latest);
        if (curJson !== nextJson) {
          store.load(latest);
          pruneInvalidSelection();
          renderVariables();
          renderCanvas();
          renderSelectionBar();
          if (getSingleSelectedNodeId() && !isEditableElement(document.activeElement)) renderInspector();
          scheduleValidation();
          scheduleWatchWorkflow(true);
        }
      }
    } else {
      showToast('This workflow was also modified externally.');
    }
  }
}

// =============================================================================
// 3. Workflow List, Validation & Console Rendering
// =============================================================================

async function refreshWorkflowList() {
  if (!state.connected) return;
  try {
    const list = await rpc('workflow.list');
    state.workflows = Array.isArray(list) ? list : [];
    populateWorkflowSelectOptions(state.activeWorkflowId);
    if (state.activeView === 'dashboard') {
      renderDashboard();
    }
  } catch (err) {
    addLocalLog('WARN', `Failed to list workflows: ${err.message}`);
  }
}

function scheduleValidation() {
  if (state.validationTimer) clearTimeout(state.validationTimer);
  state.validationTimer = setTimeout(() => {
    state.validationTimer = null;
    runValidation();
  }, 220);
}

async function runValidation() {
  if (!store.workflow || !state.connected) {
    state.validation = null;
    state.validationIssues = [];
    updateValidationChip();
    return null;
  }
  const seq = ++state.validationSeq;
  try {
    const result = await rpc('workflow.validate', { workflow: store.workflow });
    if (seq !== state.validationSeq) return result;
    state.validation = result;
    state.validationIssues = mergeValidationIssues(result);
    updateValidationChip();
    return result;
  } catch (err) {
    if (seq === state.validationSeq) {
      addLocalLog('WARN', `Validation check failed: ${err.message}`);
    }
    return null;
  }
}

function patchCanvasValidationBadges() {
  if (!els.nodeLayer) return;
  const byNode = indexValidationIssuesByNode(state.validationIssues);
  const cards = els.nodeLayer.querySelectorAll('.node-card[data-node-id]');

  for (const card of cards) {
    const nodeId = card.dataset.nodeId;
    const entry = nodeId ? byNode.get(nodeId) : null;
    const isErr = Boolean(entry && entry.highestSeverity === 'error');
    const isWarn = Boolean(entry && entry.highestSeverity === 'warning');

    card.classList.toggle('has-val-error', isErr);
    card.classList.toggle('has-val-warn', isWarn);

    const metaRight = card.querySelector('.node-meta-right');
    if (!metaRight) continue;

    let badge = metaRight.querySelector('.node-val-badge');
    if (!entry) {
      if (badge) badge.remove();
      continue;
    }

    if (!badge) {
      badge = document.createElement('button');
      badge.type = 'button';
      badge.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      badge.addEventListener('click', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        const latestMap = indexValidationIssuesByNode(state.validationIssues);
        const cur = latestMap.get(nodeId);
        const firstIssue = cur ? (cur.errors[0] || cur.warnings[0]) : null;
        state.inspectorTab = 'params';
        state.focusParamKey = (firstIssue && firstIssue.paramKey) || null;
        selectNode(nodeId, true);
      });
      metaRight.prepend(badge);
    }

    const orderedIssues = [...entry.errors, ...entry.warnings];
    const count = isErr ? entry.errors.length : entry.warnings.length;
    const nextClass = `node-val-badge ${isErr ? 'is-error' : 'is-warn'}`;
    const nextText = isErr ? `! ${count}` : `⚠ ${count}`;
    const nextTitle = orderedIssues
      .map((iss) => `[${String(iss.severity || 'warning').toUpperCase()}] ${iss.message}`)
      .join('\n');

    if (badge.className !== nextClass) badge.className = nextClass;
    if (badge.textContent !== nextText) badge.textContent = nextText;
    if (badge.title !== nextTitle) badge.title = nextTitle;
  }
}

function updateValidationChip() {
  const issues = state.validationIssues || [];
  const errs = issues.filter((i) => i.severity === 'error').length;
  const warns = issues.filter((i) => i.severity === 'warning').length;

  if (errs > 0) {
    els.valChipText.textContent = `${errs} ${errs === 1 ? 'Error' : 'Errors'}${warns ? ` · ${warns} Warn` : ''}`;
    els.valChip.className = 'chip chip-err chip-btn';
  } else if (warns > 0) {
    els.valChipText.textContent = `${warns} ${warns === 1 ? 'Warning' : 'Warnings'}`;
    els.valChip.className = 'chip chip-warn chip-btn';
  } else {
    els.valChipText.textContent = 'Valid';
    els.valChip.className = 'chip chip-ok chip-btn';
  }
  renderValidationPane();
  patchCanvasValidationBadges();
}

function renderValidationPane() {
  els.consoleValPane.innerHTML = '';
  if (!state.validationIssues || state.validationIssues.length === 0) {
    els.consoleValPane.innerHTML = '<div class="empty-note">All validation checks passed. Workflow is ready to run.</div>';
    return;
  }
  for (const issue of state.validationIssues) {
    const btn = document.createElement('button');
    btn.type = 'button';
    const hasNode = Boolean(issue.nodeId && store.getNode(issue.nodeId));
    btn.className = `val-item ${issue.severity === 'error' ? 'err' : 'warn'}${hasNode ? ' clickable' : ''}`;
    btn.innerHTML = `
      <div style="font-weight:600;color:var(--text);">${escapeHtml(issue.message)}</div>
      <div class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(issue.code || '')}${issue.nodeId ? ` · Click to focus ${escapeHtml(issue.nodeId)}` : ''}${issue.paramKey ? `.${escapeHtml(issue.paramKey)}` : ''}</div>
    `;
    if (hasNode) {
      btn.addEventListener('click', () => {
        state.inspectorTab = 'params';
        state.focusParamKey = issue.paramKey || null;
        focusNode(issue.nodeId);
      });
    }
    els.consoleValPane.appendChild(btn);
  }
}

function buildLogRowElement(l) {
  const row = document.createElement('div');
  row.className = `log-row log-${l.level}`;
  row.innerHTML = `
    <div class="log-row-meta">
      <span class="log-level">${escapeHtml(l.level)}${l.nodeId ? ` · ${escapeHtml(l.nodeId)}` : ''}</span>
      <span class="log-time">${escapeHtml(l.time)}</span>
    </div>
    <div class="log-msg">${escapeHtml(l.message)}</div>
  `;
  return row;
}

function renderLogs() {
  const host = els.consoleLogsList || els.consoleLogsPane;
  if (!host) return;
  host.innerHTML = '';
  if (state.logs.length === 0) {
    host.innerHTML = '<div class="empty-note">No log entries yet. Press Run or Step to execute.</div>';
    return;
  }
  const filtered = filterLogEntries(state.logs, state.logLevelFilter, state.logSearch);
  if (filtered.length === 0) {
    host.innerHTML = '<div class="empty-note">No logs match the current filter.</div>';
    return;
  }
  const frag = document.createDocumentFragment();
  for (const l of filtered) {
    frag.appendChild(buildLogRowElement(l));
  }
  host.appendChild(frag);
}

function updateExecutionBadge() {
  if (els.navExecCount) {
    els.navExecCount.textContent = String(state.historyTotalCount || state.history.length || 0);
  }
}

let refreshHistoryTimer = null;

function scheduleRefreshExecutionHistory(delayMs = 150) {
  if (refreshHistoryTimer !== null) {
    clearTimeout(refreshHistoryTimer);
  }
  refreshHistoryTimer = setTimeout(() => {
    refreshHistoryTimer = null;
    refreshExecutionHistory().catch(() => {});
  }, delayMs);
}

async function refreshExecutionHistory() {
  if (refreshHistoryTimer !== null) {
    clearTimeout(refreshHistoryTimer);
    refreshHistoryTimer = null;
  }
  if (!state.connected) return;
  try {
    const res = await rpc('history.list', { limit: 1000, offset: 0 });
    if (res && Array.isArray(res.items)) {
      state.history = res.items;
      state.historyTotalCount = Number.isFinite(res.totalCount) ? res.totalCount : res.items.length;
      if (Number.isFinite(res.maxRecords)) state.historyMaxRecords = res.maxRecords;
      if (typeof res.persistEnabled === 'boolean') state.historyPersistEnabled = res.persistEnabled;
    } else if (Array.isArray(res)) {
      state.history = res;
      state.historyTotalCount = res.length;
    }
    updateExecutionBadge();
    renderHistoryPane();
    if (state.activeView === 'executions') renderExecutionsView();
  } catch (err) {
    addLocalLog('WARN', `Failed to load execution history: ${err.message}`);
  }
}

function handleRemoteHistoryChanged(evt) {
  if (evt && typeof evt.totalCount === 'number') {
    state.historyTotalCount = evt.totalCount;
    updateExecutionBadge();
  }
  if (evt && evt.kind === 'deleted' && evt.runId) {
    state.historyDetailsById.delete(evt.runId);
    state.expandedRunIds.delete(evt.runId);
  } else if (evt && (evt.kind === 'cleared' || evt.kind === 'pruned')) {
    state.historyDetailsById.clear();
    if (evt.kind === 'cleared') state.expandedRunIds.clear();
  }
  scheduleRefreshExecutionHistory(150);
}

async function loadExecutionDetail(runId) {
  if (!runId || state.historyDetailsById.has(runId) || state.historyLoadingIds.has(runId)) return;
  state.historyLoadingIds.add(runId);
  state.historyErrorById.delete(runId);
  if (state.activeView === 'executions') renderExecutionsView();
  try {
    const detail = await rpc('history.get', { runId });
    state.historyDetailsById.set(runId, detail);
  } catch (err) {
    state.historyErrorById.set(runId, err.message || 'Record expired');
    refreshExecutionHistory().catch(() => {});
  } finally {
    state.historyLoadingIds.delete(runId);
    if (state.activeView === 'executions') renderExecutionsView();
  }
}

async function deleteExecutionRecord(runId) {
  try {
    await rpc('history.delete', { runId });
    state.historyDetailsById.delete(runId);
    state.historyErrorById.delete(runId);
    state.expandedRunIds.delete(runId);
    await refreshExecutionHistory();
    showToast(`Deleted execution ${runId}`);
  } catch (err) {
    showToast(`Delete failed: ${err.message}`);
  }
}

async function exportExecutionJson(runId) {
  try {
    const res = await rpc('history.export', { runId });
    const json = (res && res.json) || '';
    if (!json) {
      showToast('Execution record expired or unavailable.');
      return;
    }
    const blob = new Blob([json], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `execution-${runId}.json`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    showToast(`Exported execution-${runId}.json`);
  } catch (err) {
    showToast(`Export failed: ${err.message}`);
  }
}

function requestClearHistory(workflowId = '') {
  const wfFilter = String(workflowId || '').trim();
  const scopeLabel = wfFilter ? `all stored runs for "${wfFilter}"` : 'all stored execution history records';
  openDialog({
    title: 'Clear Execution History',
    confirmLabel: 'Clear History',
    danger: true,
    requireCtrl: true,
    contentHtml: `<div class="field-group"><p style="margin:0;font-size:12.5px;line-height:1.5;color:var(--text-secondary);">Permanently delete <strong>${escapeHtml(scopeLabel)}</strong> from disk? Hold <strong>Ctrl</strong> and click Clear History to confirm.</p></div>`,
    onSubmit: async () => {
      const payload = wfFilter ? { workflowId: wfFilter } : {};
      const res = await rpc('history.clear', payload);
      state.historyDetailsById.clear();
      state.historyErrorById.clear();
      state.expandedRunIds.clear();
      await refreshExecutionHistory();
      showToast(`Cleared ${(res && res.deletedCount) || 0} execution record(s)`);
    }
  });
}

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

// =============================================================================
// 4. View Switcher & Workflows Main Dashboard
// =============================================================================

async function showView(viewName, workflowId = null, autoRun = false, { syncFit = false, skipDirtyGuard = false } = {}) {
  if (viewName === 'editor' && !skipDirtyGuard) {
    const requestedId = workflowId || state.activeWorkflowId || (state.workflows[0] && state.workflows[0].id);
    if (requestedId && store.workflow && store.workflow.id !== requestedId && store.isDirty) {
      openUnsavedChangesModal(requestedId, async () => {
        await showView('editor', requestedId, autoRun, { syncFit, skipDirtyGuard: true });
      });
      return;
    }
  }

  closeContextMenu();
  closeAlignMenu();
  closeQuickNodePicker();
  state.bendEditEdgeId = null;
  setSpacePanHeld(false);
  finishActivePointerInteraction(null, true);
  els.wfMenu.classList.add('hidden');
  if (viewName === 'dashboard') {
    clearSubWorkflowBreadcrumbs();
    state.activeView = 'dashboard';
    els.viewEditor.classList.add('hidden');
    els.viewDashboard.classList.remove('hidden');
    els.dashPaneWorkflows.classList.remove('hidden');
    els.dashPaneExecutions.classList.add('hidden');
    els.dashPaneNodes.classList.add('hidden');
    els.navDashWorkflows.classList.add('active');
    els.navDashExecutions.classList.remove('active');
    els.navDashNodes.classList.remove('active');
    await refreshWorkflowList();
    renderDashboard();
  } else if (viewName === 'executions') {
    state.activeView = 'executions';
    els.viewEditor.classList.add('hidden');
    els.viewDashboard.classList.remove('hidden');
    els.dashPaneWorkflows.classList.add('hidden');
    els.dashPaneExecutions.classList.remove('hidden');
    els.dashPaneNodes.classList.add('hidden');
    els.navDashWorkflows.classList.remove('active');
    els.navDashExecutions.classList.add('active');
    els.navDashNodes.classList.remove('active');
    await refreshExecutionHistory();
    renderExecutionsView();
  } else if (viewName === 'nodes') {
    state.activeView = 'nodes';
    els.viewEditor.classList.add('hidden');
    els.viewDashboard.classList.remove('hidden');
    els.dashPaneWorkflows.classList.add('hidden');
    els.dashPaneExecutions.classList.add('hidden');
    els.dashPaneNodes.classList.remove('hidden');
    els.navDashWorkflows.classList.remove('active');
    els.navDashExecutions.classList.remove('active');
    els.navDashNodes.classList.add('active');
    renderNodesCatalog();
  } else {
    state.activeView = 'editor';
    els.viewDashboard.classList.add('hidden');
    els.viewEditor.classList.remove('hidden');
    const targetId = workflowId || state.activeWorkflowId || (state.workflows[0] && state.workflows[0].id);
    if (targetId && (!store.workflow || store.workflow.id !== targetId)) {
      await loadWorkflowById(targetId, { syncFit });
    } else if (store.workflow) {
      populateWorkflowSelectOptions(store.workflow.id);
      renderCanvas();
      renderEdgeCustomizer();
      requestAnimationFrame(() => positionEdgeCustomizer());
    }
    if (autoRun && store.workflow) {
      await startRun(false);
    }
  }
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

async function duplicateWorkflowById(id) {
  try {
    const res = await rpc('workflow.duplicate', { id });
    showToast(`Duplicated as "${res.name}"`);
    await refreshWorkflowList();
    if (state.activeView === 'editor') {
      await loadWorkflowById(res.id);
    }
  } catch (err) {
    showToast(`Duplicate failed: ${err.message}`);
  }
}

async function copyWorkflowShareCode(id) {
  try {
    const sanitize = Boolean($('act-sanitize-share')?.checked);
    const res = await rpc('workflow.exportShareCode', { id, sanitize });
    if (!res || !res.code) throw new Error('Empty share code returned.');
    await copyText(res.code, `Copied AF1 Share Code (${res.byteLength || res.code.length} B)`);
  } catch (err) {
    showToast(`Share code export failed: ${err.message}`);
  }
}

async function copyWorkflowBundleCode(id) {
  try {
    const sanitize = Boolean($('act-sanitize-share')?.checked);
    const res = await rpc('workflow.exportShareCode', { id, sanitize, includeSubWorkflows: true });
    if (!res || !res.code) throw new Error('Empty bundle share code returned.');
    const countLabel = res.workflowCount ? `${res.workflowCount} wf, ` : '';
    await copyText(res.code, `Copied AF1B Bundle (${countLabel}${res.byteLength || res.code.length} B)`);
  } catch (err) {
    showToast(`Bundle share code export failed: ${err.message}`);
  }
}

function requestDeleteWorkflow(wf, ev) {
  if (!wf) return;
  if (!ev || !ev.ctrlKey) {
    showToast('Hold Ctrl while clicking Delete to remove a workflow');
    return;
  }
  state.ctrlHeld = true;
  confirmDeleteWorkflow(wf);
}

function confirmDeleteWorkflow(wf) {
  if (!wf) return;
  openDialog({
    title: 'Delete Workflow',
    confirmLabel: 'Delete',
    confirmClass: 'btn btn-danger',
    requireCtrl: true,
    bodyHtml: `<p style="margin:0;color:var(--text-secondary);">Delete <strong>${escapeHtml(wf.name)}</strong> (<span class="mono">${escapeHtml(wf.id)}</span>)? This permanently removes the workflow file.</p><p style="margin:8px 0 0;font-size:12px;color:var(--warning);">Hold <kbd class="mono">Ctrl</kbd> while clicking Delete to confirm.</p>`,
    onSubmit: async () => {
      const res = await rpc('workflow.delete', { id: wf.id, force: false });
      if (res && res.deleted === false && Array.isArray(res.blockedBy) && res.blockedBy.length > 0) {
        openForceDeleteBlockedDialog(wf, res.blockedBy);
        return;
      }
      await finalizeWorkflowDeletion(wf);
    }
  });
}

function openForceDeleteBlockedDialog(wf, blockedBy) {
  const callersHtml = blockedBy
    .map((ref) => `<li><strong>${escapeHtml(ref.workflowName || ref.workflowId)}</strong> (<span class="mono">${escapeHtml(ref.workflowId)}</span> · node <span class="mono">${escapeHtml(ref.nodeId)}</span>)</li>`)
    .join('');
  openDialog({
    title: t('subwf.referencedByTitle', null, 'Workflow Referenced by Callers'),
    confirmLabel: t('subwf.deleteAnyway', null, 'Delete Anyway'),
    confirmClass: 'btn btn-danger',
    requireCtrl: true,
    bodyHtml: `
      <p style="margin:0 0 8px;color:var(--text-secondary);"><strong>${escapeHtml(wf.name)}</strong> (<span class="mono">${escapeHtml(wf.id)}</span>) is still called by ${blockedBy.length} sub-workflow reference(s):</p>
      <ul style="margin:0 0 10px 18px;padding:0;font-size:12px;color:var(--text);">${callersHtml}</ul>
      <p style="margin:0;font-size:12px;color:var(--warning);">Deleting it will leave those callers broken. Hold <kbd class="mono">Ctrl</kbd> and click Delete Anyway to force deletion.</p>
    `,
    onSubmit: async () => {
      await rpc('workflow.delete', { id: wf.id, force: true });
      await finalizeWorkflowDeletion(wf);
    }
  });
}

async function finalizeWorkflowDeletion(wf) {
  showToast(`Deleted "${wf.name}"`);
  if (state.activeWorkflowId === wf.id) state.activeWorkflowId = null;
  await refreshWorkflowList();
  if (state.activeView === 'editor') {
    const next = state.workflows[0];
    if (next) await loadWorkflowById(next.id);
    else {
      store.load(null);
      showView('dashboard');
    }
  }
}

// =============================================================================
// 5. Left Dock: Palette, Variables & Live Game State
// =============================================================================

function openLeftDock(tab = 'nodes') {
  if (state.consoleOpen) {
    state.consoleOpen = false;
    syncConsoleDrawer();
  }
  els.leftDock.classList.remove('collapsed');
  els.dockReopenBar.classList.add('hidden');
  els.tabNodes.classList.toggle('active', tab === 'nodes');
  els.tabNodes.setAttribute('aria-selected', tab === 'nodes' ? 'true' : 'false');
  els.tabVars.classList.toggle('active', tab === 'vars');
  els.tabVars.setAttribute('aria-selected', tab === 'vars' ? 'true' : 'false');
  els.tabGame.classList.toggle('active', tab === 'game');
  els.tabGame.setAttribute('aria-selected', tab === 'game' ? 'true' : 'false');
  els.paneNodes.classList.toggle('hidden', tab !== 'nodes');
  els.paneVars.classList.toggle('hidden', tab !== 'vars');
  els.paneGame.classList.toggle('hidden', tab !== 'game');
  if (tab === 'game') renderGameStatePanel();
  positionEdgeCustomizer();
}

function closeLeftDock() {
  els.leftDock.classList.add('collapsed');
  if (!state.consoleOpen) els.dockReopenBar.classList.remove('hidden');
  positionEdgeCustomizer();
}

function renderPalette() {
  const q = els.paletteSearch.value.trim();
  const catalog = groupNodeCatalog(state.schemas, { search: q, includeStart: false });
  els.paletteSearch.placeholder = `Search ${catalog.totalCount} nodes...`;
  els.paletteList.innerHTML = '';

  if (catalog.groups.length === 0) {
    els.paletteList.innerHTML = '<div class="empty-note">No matching nodes found.</div>';
    return;
  }

  const activeCollapsed = q ? state.searchCollapsedPaletteGroups : state.collapsedPaletteGroups;
  for (const group of catalog.groups) {
    const isCollapsed = activeCollapsed.has(group.id);
    const grpEl = document.createElement('div');
    grpEl.className = `palette-group${isCollapsed ? ' collapsed' : ''}`;

    const headBtn = document.createElement('button');
    headBtn.type = 'button';
    headBtn.className = 'palette-group-head';
    headBtn.setAttribute('aria-expanded', isCollapsed ? 'false' : 'true');
    headBtn.innerHTML = `
      <span class="palette-group-left">
        <span class="palette-group-dot" style="background:${escapeHtml(group.accent)};"></span>
        <span>${escapeHtml(group.name)}</span>
      </span>
      <span class="palette-group-right">
        <span class="palette-group-count tabular">${group.count}</span>
        <svg class="ico palette-group-chev" viewBox="0 0 24 24"><polyline points="6 9 12 15 18 9"/></svg>
      </span>
    `;
    headBtn.addEventListener('click', () => {
      if (activeCollapsed.has(group.id)) activeCollapsed.delete(group.id);
      else activeCollapsed.add(group.id);
      const nowCollapsed = activeCollapsed.has(group.id);
      grpEl.classList.toggle('collapsed', nowCollapsed);
      headBtn.setAttribute('aria-expanded', nowCollapsed ? 'false' : 'true');
    });
    grpEl.appendChild(headBtn);

    const bodyEl = document.createElement('div');
    bodyEl.className = 'palette-group-body';
    const innerEl = document.createElement('div');
    innerEl.className = 'palette-group-inner';

    for (const item of group.items) {
      const schema = state.schemaById.get(item.typeId);
      if (!schema) continue;
      const btn = document.createElement('div');
      btn.setAttribute('role', 'button');
      btn.tabIndex = 0;
      btn.className = 'palette-card';
      btn.draggable = true;
      btn.style.setProperty('--item-accent', item.accentColor || '#6366f1');
      const nodeDisplayTitle = tNode(item.typeId, item.displayName);
      btn.innerHTML = `
        <div class="palette-card-head">
          <span class="palette-card-title">${escapeHtml(nodeDisplayTitle)}</span>
          <span class="palette-card-actions">
            <span class="palette-card-add">+ Add</span>
            <button type="button" class="palette-info-btn" title="View node details" aria-label="View details for ${escapeHtml(nodeDisplayTitle)}">?</button>
          </span>
        </div>
        <div class="palette-card-desc">${escapeHtml(item.shortDesc)}</div>
      `;
      btn.addEventListener('click', (e) => {
        if (e.target.closest('.palette-info-btn')) return;
        addNodeCentered(schema);
      });
      btn.addEventListener('keydown', (e) => {
        if (e.target.closest('.palette-info-btn')) return;
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          addNodeCentered(schema);
        }
      });
      btn.querySelector('.palette-info-btn').addEventListener('click', (e) => {
        e.stopPropagation();
        openNodeDetailDrawer(item.typeId);
      });
      btn.addEventListener('dragstart', (e) => {
        e.dataTransfer.setData('application/x-aetherflow-node', schema.typeId);
        e.dataTransfer.effectAllowed = 'copy';
      });
      innerEl.appendChild(btn);
    }

    bodyEl.appendChild(innerEl);
    grpEl.appendChild(bodyEl);
    els.paletteList.appendChild(grpEl);
  }
}

// =============================================================================
// 5B. Grouped Nodes Catalog & Progressive Slide-Over Drawers
// =============================================================================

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

function addNodeCentered(schema, customPos = null) {
  if (!store.workflow) return;
  const rect = els.stageContainer.getBoundingClientRect();
  let pos = customPos || {
    x: (rect.width / 2 - state.pan.x) / state.zoom - 142,
    y: (rect.height / 2 - state.pan.y) / state.zoom - 80
  };
  if (state.settings.snapToGrid) {
    pos = { x: Math.round(pos.x / 24) * 24, y: Math.round(pos.y / 24) * 24 };
  }
  const node = store.addNode(schema, pos, {
    timeoutMs: state.settings.defaultNodeTimeoutMs,
    maxRetries: state.settings.defaultMaxRetries
  });
  if (!node) return;
  selectNode(node.id, true);
  renderCanvas();
  showToast(`Added "${schema.displayName}"`);
}

function refreshAfterVariableChange() {
  renderVariables();
  if (getSingleSelectedNodeId() && !els.inspectorDrawer.classList.contains('closed')) {
    const activeInInsp = document.activeElement && els.inspBody.contains(document.activeElement);
    if (!activeInInsp) renderInspector();
  }
}

function renderVariables() {
  els.varList.innerHTML = '';
  const wf = store.workflow;
  if (!wf) return;
  const entries = Object.entries(wf.variables || {});
  if (entries.length === 0) {
    els.varList.innerHTML = '<div class="empty-note">No workflow variables yet. Add one to parameterize nodes or expose controls in the Runner HUD.</div>';
    patchVariablesLiveWatch();
    return;
  }
  for (const [key, def] of entries) {
    const card = document.createElement('div');
    card.className = 'var-card';
    card.dataset.varKey = key;
    const t = def.type || 'string';
    const dir = normalizeVarDirection(def.direction);
    const dirBadge = dir !== 'local'
      ? `<span class="var-dir-badge is-${escapeHtml(dir)}" title="${escapeHtml(def.description || `Contract ${dir}`)}">${escapeHtml(dir === 'inout' ? 'IN/OUT' : dir.toUpperCase())}${def.required ? ' *' : ''}</span>`
      : '';
    const formattedDef = (t === 'json' && def.default && typeof def.default === 'object')
      ? JSON.stringify(def.default)
      : String(def.default ?? '');
    card.innerHTML = `
      <div class="var-card-head">
        <div style="display:flex;align-items:center;gap:5px;min-width:0;">
          <button type="button" class="var-name-chip" title="Copy {{ vars.${escapeHtml(key)} }}">${escapeHtml(key)}</button>
          ${dirBadge}
        </div>
        <div style="display:flex;gap:4px;">
          <button type="button" class="btn btn-ghost btn-xs var-edit">Edit</button>
          <button type="button" class="btn btn-danger-soft btn-xs var-del">Del</button>
        </div>
      </div>
      <div class="var-live-badge hidden"></div>
      <div class="var-grid">
        <select class="input var-type" style="height:28px;font-size:11.5px;">
          <option value="string" ${t === 'string' ? 'selected' : ''}>string</option>
          <option value="int" ${t === 'int' ? 'selected' : ''}>int</option>
          <option value="float" ${t === 'float' ? 'selected' : ''}>float</option>
          <option value="bool" ${t === 'bool' ? 'selected' : ''}>bool</option>
          <option value="json" ${t === 'json' ? 'selected' : ''}>json</option>
        </select>
        ${t === 'bool'
          ? `<label class="switch-row" style="justify-content:flex-start;">
               <span class="switch"><input type="checkbox" class="var-def-bool" ${def.default ? 'checked' : ''} /><span class="switch-track"></span></span>
               <span class="mono" style="font-size:11px;">${def.default ? 'true' : 'false'}</span>
             </label>`
          : `<input class="input var-def-val" style="height:28px;font-size:11.5px;" value="${escapeHtml(formattedDef)}" />`
        }
      </div>
      <label class="switch-row" style="font-size:11.5px;">
        <span>Expose in Runner HUD</span>
        <span class="switch"><input type="checkbox" class="var-exp" ${def.exposed ? 'checked' : ''} /><span class="switch-track"></span></span>
      </label>
    `;
    card.querySelector('.var-name-chip').addEventListener('click', () => copyText(`{{ vars.${key} }}`));
    card.querySelector('.var-type').addEventListener('change', (e) => { store.updateVariable(key, { type: e.target.value }); renderVariables(); });
    const boolEl = card.querySelector('.var-def-bool');
    if (boolEl) boolEl.addEventListener('change', (e) => { store.updateVariable(key, { default: e.target.checked }); renderVariables(); });
    else card.querySelector('.var-def-val').addEventListener('change', (e) => { store.updateVariable(key, { default: e.target.value }); renderVariables(); });
    card.querySelector('.var-exp').addEventListener('change', (e) => { store.updateVariable(key, { exposed: e.target.checked }); });
    card.querySelector('.var-edit').addEventListener('click', () => openVariableDialog(key));
    card.querySelector('.var-del').addEventListener('click', () => { store.deleteVariable(key); refreshAfterVariableChange(); showToast(`Deleted variable "${key}"`); });
    els.varList.appendChild(card);
  }
  patchVariablesLiveWatch();
}

function patchVariablesLiveWatch() {
  if (!els.varList) return;
  const wf = store.workflow;
  const run = state.run;
  const frameState = resolveDebugFrameState(run, wf && wf.id, state.selectedCallStackIndex);
  const isLive = Boolean(
    wf &&
    frameState.isLiveFrame &&
    frameState.variables &&
    typeof frameState.variables === 'object'
  );

  const declaredVars = (wf && wf.variables) || {};
  const liveVars = isLive ? frameState.variables : {};

  // Patch declared variable cards in place without touching focused inputs
  const cards = els.varList.querySelectorAll('.var-card[data-var-key]');
  for (const card of cards) {
    const key = card.dataset.varKey;
    const badge = card.querySelector('.var-live-badge');
    if (!badge) continue;

    if (!isLive || !Object.prototype.hasOwnProperty.call(liveVars, key)) {
      badge.classList.add('hidden');
      badge.classList.remove('is-changed');
      badge.textContent = '';
      continue;
    }

    const liveVal = liveVars[key];
    const defVal = declaredVars[key] ? declaredVars[key].default : undefined;
    const liveStr = formatLiveVarDisplay(liveVal);
    const defStr = formatLiveVarDisplay(defVal);
    const changed = liveStr !== defStr;

    badge.classList.remove('hidden');
    badge.classList.toggle('is-changed', changed);
    const nextText = `Live: ${liveStr}`;
    if (badge.textContent !== nextText) badge.textContent = nextText;
    badge.title = changed
      ? `Live runtime value differs from default (${defStr})`
      : 'Live runtime value matches default';
  }

  // Render/patch dynamic runtime variables (not declared in wf.variables)
  const dynamicEntries = isLive
    ? Object.entries(liveVars).filter(([k]) => !Object.prototype.hasOwnProperty.call(declaredVars, k))
    : [];

  let rtSec = els.varList.querySelector('#runtime-vars-section');
  if (dynamicEntries.length === 0) {
    if (rtSec) rtSec.remove();
    return;
  }

  if (!rtSec) {
    rtSec = document.createElement('div');
    rtSec.id = 'runtime-vars-section';
    rtSec.className = 'runtime-vars-section';
    rtSec.innerHTML = '<div class="runtime-vars-title">Runtime Variables</div><div class="runtime-vars-rows"></div>';
    els.varList.appendChild(rtSec);
  }

  const rowsWrap = rtSec.querySelector('.runtime-vars-rows');
  if (!rowsWrap) return;
  const keepKeys = new Set();
  for (const [k, v] of dynamicEntries) {
    keepKeys.add(k);
    let row = rowsWrap.querySelector(`.runtime-var-row[data-rt-key="${cssEscape(k)}"]`);
    const valStr = formatLiveVarDisplay(v);
    if (!row) {
      row = document.createElement('div');
      row.className = 'runtime-var-row';
      row.dataset.rtKey = k;
      row.innerHTML = `<span class="runtime-var-key">${escapeHtml(k)}</span><span class="runtime-var-val"></span>`;
      rowsWrap.appendChild(row);
    }
    const valEl = row.querySelector('.runtime-var-val');
    if (valEl && valEl.textContent !== valStr) {
      valEl.textContent = valStr;
      valEl.title = `${k} = ${valStr}`;
    }
  }
  for (const existing of rowsWrap.querySelectorAll('.runtime-var-row[data-rt-key]')) {
    if (!keepKeys.has(existing.dataset.rtKey)) existing.remove();
  }
}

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

// =============================================================================
// 6. Canvas Rendering (Nodes + Two-Layer Customizable Edges)
// =============================================================================

function applyStageTransform() {
  if (els.stageContainer.scrollLeft !== 0) els.stageContainer.scrollLeft = 0;
  if (els.stageContainer.scrollTop !== 0) els.stageContainer.scrollTop = 0;
  els.canvasStage.style.transform = `translate(${state.pan.x}px, ${state.pan.y}px) scale(${state.zoom})`;
  els.zoomLabel.textContent = `${Math.round(state.zoom * 100)}%`;
  scheduleRenderMinimap();
}

const ANNOTATION_SWATCH_HEX = {
  amber: '#f59e0b',
  indigo: '#6366f1',
  emerald: '#10b981',
  rose: '#f43f5e',
  slate: '#94a3b8'
};

function addAnnotationAt(kind = 'note', customPos = null) {
  if (!store.workflow) return null;
  const rect = els.stageContainer.getBoundingClientRect();
  const defaultW = kind === 'frame' ? 460 : 240;
  const defaultH = kind === 'frame' ? 280 : 140;
  let pos = customPos || {
    x: (rect.width / 2 - state.pan.x) / state.zoom - defaultW / 2,
    y: (rect.height / 2 - state.pan.y) / state.zoom - defaultH / 2
  };
  if (state.settings.snapToGrid) {
    pos = { x: Math.round(pos.x / 24) * 24, y: Math.round(pos.y / 24) * 24 };
  }
  const created = store.addAnnotation({
    kind,
    title: kind === 'frame' ? 'Group Frame' : 'Sticky Note',
    text: kind === 'frame' ? '' : 'Double-click to edit note…',
    position: pos,
    width: defaultW,
    height: defaultH,
    color: kind === 'frame' ? 'indigo' : 'amber'
  });
  if (created) {
    state.editingAnnotationId = created.id;
    renderCanvas();
    showToast(kind === 'frame' ? 'Added Group Frame' : 'Added Sticky Note');
  }
  return created;
}

function renderAnnotations() {
  if (!els.annotationLayer) return;
  els.annotationLayer.innerHTML = '';
  const wf = store.workflow;
  if (!wf || !Array.isArray(wf.annotations) || wf.annotations.length === 0) return;

  // Render frames first, sticky notes on top
  const sorted = [...wf.annotations].sort((a, b) => {
    const ka = a.kind === 'frame' ? 0 : 1;
    const kb = b.kind === 'frame' ? 0 : 1;
    return ka - kb;
  });

  for (const ann of sorted) {
    if (!ann || typeof ann.id !== 'string') continue;
    const kind = ann.kind === 'frame' ? 'frame' : 'note';
    const color = ANNOTATION_COLORS.includes(ann.color) ? ann.color : (kind === 'frame' ? 'indigo' : 'amber');
    const isEditing = state.editingAnnotationId === ann.id;

    const el = document.createElement('div');
    el.className = `annotation-card kind-${kind} color-${color}${isEditing ? ' is-editing' : ''}`;
    el.dataset.annotationId = ann.id;
    el.style.left = `${ann.position ? ann.position.x : 0}px`;
    el.style.top = `${ann.position ? ann.position.y : 0}px`;
    el.style.width = `${ann.width || (kind === 'frame' ? 460 : 240)}px`;
    el.style.height = `${ann.height || (kind === 'frame' ? 280 : 140)}px`;

    const colorDotsHtml = ANNOTATION_COLORS.map((c) => `
      <button type="button" class="ann-color-dot${c === color ? ' is-active' : ''}" data-ann-color="${c}" title="Color: ${c}" style="background:${ANNOTATION_SWATCH_HEX[c]};"></button>
    `).join('');

    el.innerHTML = `
      <div class="annotation-head">
        ${isEditing
          ? `<input type="text" class="input annotation-title-input" value="${escapeHtml(ann.title || '')}" placeholder="Title" />`
          : `<span class="annotation-title">${escapeHtml(ann.title || (kind === 'frame' ? 'Group Frame' : 'Note'))}</span>`
        }
        <div class="annotation-controls">
          ${colorDotsHtml}
          <button type="button" class="ann-del-btn" title="Delete ${kind}">×</button>
        </div>
      </div>
      <div class="annotation-body">
        ${isEditing
          ? `<textarea class="input annotation-text-input" placeholder="Notes…">${escapeHtml(ann.text || '')}</textarea>`
          : escapeHtml(ann.text || '')
        }
      </div>
      <div class="annotation-resize-handle" title="Drag to resize"></div>
    `;

    const head = el.querySelector('.annotation-head');
    const body = el.querySelector('.annotation-body');
    const resizeHandle = el.querySelector('.annotation-resize-handle');

    el.querySelectorAll('[data-ann-color]').forEach((btn) => {
      btn.addEventListener('pointerdown', (e) => e.stopPropagation());
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        store.updateAnnotation(ann.id, { color: btn.dataset.annColor });
        renderAnnotations();
        renderMinimap();
      });
    });

    const delBtn = el.querySelector('.ann-del-btn');
    delBtn.addEventListener('pointerdown', (e) => e.stopPropagation());
    delBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      if (state.editingAnnotationId === ann.id) state.editingAnnotationId = null;
      if (store.deleteAnnotation(ann.id)) {
        renderAnnotations();
        renderMinimap();
        showToast(kind === 'frame' ? 'Deleted Group Frame' : 'Deleted Sticky Note');
      }
    });

    if (isEditing) {
      const titleInput = el.querySelector('.annotation-title-input');
      const textInput = el.querySelector('.annotation-text-input');
      const commitEdit = () => {
        if (state.editingAnnotationId !== ann.id) return;
        const nextTitle = titleInput ? titleInput.value : ann.title;
        const nextText = textInput ? textInput.value : ann.text;
        state.editingAnnotationId = null;
        store.updateAnnotation(ann.id, { title: nextTitle, text: nextText });
        renderAnnotations();
      };
      [titleInput, textInput].forEach((inp) => {
        if (!inp) return;
        inp.addEventListener('pointerdown', (e) => e.stopPropagation());
        inp.addEventListener('keydown', (e) => {
          e.stopPropagation();
          if (e.key === 'Escape' || (e.key === 'Enter' && inp === titleInput)) {
            e.preventDefault();
            commitEdit();
          }
        });
        inp.addEventListener('blur', () => {
          setTimeout(() => {
            if (!el.contains(document.activeElement)) commitEdit();
          }, 0);
        });
      });
      requestAnimationFrame(() => {
        if (titleInput) titleInput.focus();
      });
    } else {
      const enterEdit = (e) => {
        e.stopPropagation();
        state.editingAnnotationId = ann.id;
        renderAnnotations();
      };
      head.addEventListener('dblclick', enterEdit);
      if (kind === 'note') body.addEventListener('dblclick', enterEdit);
    }

    head.addEventListener('pointerdown', (e) => {
      if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
      if (e.button !== 0 || isEditing) return;
      const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
      if (targetEl && targetEl.closest('button, input, textarea')) return;
      e.stopPropagation();
      closeContextMenu();
      closeAlignMenu();
      closeQuickNodePicker();

      const memberItems = [];
      if (kind === 'frame' && store.workflow) {
        const insideIds = getNodesInsideFrame(ann, store.workflow.nodes, getNodeDimensions);
        for (const nid of insideIds) {
          const n = store.getNode(nid);
          const cardEl = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(nid)}"]`);
          if (n && cardEl) {
            memberItems.push({ nodeId: nid, origX: n.position.x, origY: n.position.y, cardEl });
          }
        }
      }

      state.draggingAnnotation = {
        pointerId: e.pointerId,
        id: ann.id,
        kind,
        el,
        startClientX: e.clientX,
        startClientY: e.clientY,
        origX: ann.position ? ann.position.x : 0,
        origY: ann.position ? ann.position.y : 0,
        memberItems
      };
      captureStagePointer(e.pointerId);
    });

    resizeHandle.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || isHandModeActive()) return;
      e.stopPropagation();
      closeContextMenu();
      closeAlignMenu();
      closeQuickNodePicker();
      state.resizingAnnotation = {
        pointerId: e.pointerId,
        id: ann.id,
        el,
        startClientX: e.clientX,
        startClientY: e.clientY,
        origW: ann.width || (kind === 'frame' ? 460 : 240),
        origH: ann.height || (kind === 'frame' ? 280 : 140)
      };
      captureStagePointer(e.pointerId);
    });

    els.annotationLayer.appendChild(el);
  }
}

function syncMinimapVisibility() {
  const show = state.settings.showMinimap !== false;
  if (els.canvasMinimap) els.canvasMinimap.classList.toggle('hidden', !show);
  if (els.btnMinimap) els.btnMinimap.classList.toggle('active', show);
  if (show && state.activeView === 'editor') renderMinimap();
}

async function toggleMinimap() {
  const next = state.settings.showMinimap === false;
  state.settings.showMinimap = next;
  syncMinimapVisibility();
  showToast(next ? 'Minimap shown' : 'Minimap hidden');
  if (state.connected) {
    try {
      await rpc('settings.update', { showMinimap: next });
    } catch {
      // Non-fatal if bridge is reconnecting.
    }
  }
}

function renderMinimap() {
  if (!els.minimapSvg || !els.canvasMinimap || state.settings.showMinimap === false) return;
  if (state.activeView !== 'editor') return;

  const rect = els.stageContainer.getBoundingClientRect();
  const vp = { width: Math.max(1, rect.width || 800), height: Math.max(1, rect.height || 600) };
  const wf = store.workflow;
  const nodes = wf ? wf.nodes : [];
  const annotations = wf && Array.isArray(wf.annotations) ? wf.annotations : [];

  const layout = computeMinimapLayout(nodes, annotations, vp, state.pan, state.zoom, { width: 196, height: 128 });
  state.minimapLayout = layout;

  const ns = 'http://www.w3.org/2000/svg';
  els.minimapSvg.innerHTML = '';

  for (const f of layout.frameRects) {
    const r = document.createElementNS(ns, 'rect');
    r.setAttribute('class', 'minimap-frame');
    r.setAttribute('x', String(f.x));
    r.setAttribute('y', String(f.y));
    r.setAttribute('width', String(f.width));
    r.setAttribute('height', String(f.height));
    const col = ANNOTATION_SWATCH_HEX[f.color] || '#6366f1';
    r.style.stroke = col;
    els.minimapSvg.appendChild(r);
  }

  const activeNodeId = state.run && state.run.activeNodeId;
  for (const n of layout.nodeRects) {
    const r = document.createElementNS(ns, 'rect');
    const pin = getEffectivePin(n.id);
    let cls = 'minimap-node';
    if (activeNodeId === n.id || (pin && pin.status === 'running')) cls += ' is-running';
    else if (pin && pin.status === 'faulted') cls += ' is-faulted';
    r.setAttribute('class', cls);
    r.setAttribute('x', String(n.x));
    r.setAttribute('y', String(n.y));
    r.setAttribute('width', String(n.width));
    r.setAttribute('height', String(n.height));
    if (cls === 'minimap-node') {
      const schema = state.schemaById.get(n.type);
      r.style.fill = schema ? (schema.accentColor || '#6366f1') : '#f59e0b';
    }
    els.minimapSvg.appendChild(r);
  }

  const vpR = document.createElementNS(ns, 'rect');
  vpR.setAttribute('class', 'minimap-viewport');
  vpR.setAttribute('x', String(layout.viewportRect.x));
  vpR.setAttribute('y', String(layout.viewportRect.y));
  vpR.setAttribute('width', String(layout.viewportRect.width));
  vpR.setAttribute('height', String(layout.viewportRect.height));
  els.minimapSvg.appendChild(vpR);
}

function panFromMinimapClientPoint(clientX, clientY) {
  if (!state.minimapLayout || !els.minimapSvg) return;
  const svgRect = els.minimapSvg.getBoundingClientRect();
  const stageRect = els.stageContainer.getBoundingClientRect();
  const mx = clientX - svgRect.left;
  const my = clientY - svgRect.top;
  const nextPan = minimapPointToPan(
    mx,
    my,
    state.minimapLayout,
    { width: stageRect.width || 800, height: stageRect.height || 600 },
    state.zoom
  );
  state.pan.x = nextPan.x;
  state.pan.y = nextPan.y;
  applyStageTransform();
}

function openCommandPalette() {
  closeContextMenu();
  closeAlignMenu();
  closeQuickNodePicker();
  els.wfMenu.classList.add('hidden');
  state.cmdPalette = { activeIndex: 0, flatItems: [] };
  els.cmdPaletteInput.value = '';
  renderCommandPaletteList();
  els.cmdPaletteBackdrop.classList.remove('hidden');
  els.cmdPaletteInput.focus();
}

function closeCommandPalette() {
  state.cmdPalette = null;
  els.cmdPaletteBackdrop.classList.add('hidden');
  els.cmdPaletteList.innerHTML = '';
}

function setCommandPaletteActiveIndex(nextIndex) {
  const cp = state.cmdPalette;
  if (!cp || cp.flatItems.length === 0) return;
  const len = cp.flatItems.length;
  cp.activeIndex = ((nextIndex % len) + len) % len;
  const rows = els.cmdPaletteList.querySelectorAll('.cmd-palette-row');
  rows.forEach((row, i) => {
    const active = i === cp.activeIndex;
    row.classList.toggle('is-active', active);
    row.setAttribute('aria-selected', String(active));
    if (active) row.scrollIntoView({ block: 'nearest' });
  });
}

async function executeCommandPaletteItem(item) {
  if (!item) return;
  closeCommandPalette();

  if (item.kind === 'jump-node') {
    if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
    focusNode(item.nodeId);
    return;
  }

  if (item.kind === 'add-node') {
    const schema = state.schemaById.get(item.typeId);
    if (!schema) return;
    if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
    addNodeCentered(schema);
    return;
  }

  if (item.kind === 'switch-workflow') {
    await showView('editor', item.workflowId);
    return;
  }

  if (item.kind === 'action') {
    switch (item.actionId) {
      case 'run':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        await startRun(false);
        break;
      case 'pause-resume':
        if (state.run && state.run.status === 'paused') await rpc('run.resume');
        else await rpc('run.pause');
        break;
      case 'step':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        await startRun(true);
        break;
      case 'stop':
        await rpc('run.stop');
        break;
      case 'save':
        await saveWorkflow();
        break;
      case 'tidy':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        autoLayout();
        break;
      case 'fit':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        fitView();
        break;
      case 'add-note':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        addAnnotationAt('note');
        break;
      case 'add-frame':
        if (state.activeView !== 'editor') await showView('editor', state.activeWorkflowId);
        addAnnotationAt('frame');
        break;
      case 'toggle-minimap':
        await toggleMinimap();
        break;
      case 'settings':
        openSettingsModal();
        break;
      default:
        break;
    }
  }
}

function renderCommandPaletteList() {
  const cp = state.cmdPalette;
  if (!cp) return;
  const res = buildCommandPaletteItems({
    view: state.activeView,
    workflow: store.workflow,
    workflows: state.workflows,
    schemas: state.schemas,
    query: els.cmdPaletteInput.value
  });

  els.cmdPaletteList.innerHTML = '';
  cp.flatItems = [];

  if (res.groups.length === 0) {
    els.cmdPaletteList.innerHTML = '<div class="quick-picker-empty">No matching nodes, actions, or workflows.</div>';
    cp.activeIndex = 0;
    return;
  }

  let rowIdx = 0;
  for (const grp of res.groups) {
    const gEl = document.createElement('div');
    gEl.className = 'cmd-palette-group';
    gEl.textContent = grp.title;
    els.cmdPaletteList.appendChild(gEl);

    for (const item of grp.items) {
      const myIdx = rowIdx++;
      cp.flatItems.push(item);

      const row = document.createElement('button');
      row.type = 'button';
      row.className = `cmd-palette-row${myIdx === 0 ? ' is-active' : ''}`;
      row.setAttribute('role', 'option');
      row.setAttribute('aria-selected', String(myIdx === 0));
      row.innerHTML = `
        <span class="cmd-palette-main">
          <span class="cmd-palette-title">${escapeHtml(item.title)}</span>
          <span class="cmd-palette-sub">${escapeHtml(item.subtitle || '')}</span>
        </span>
        ${item.shortcut ? `<span class="kbd-chip">${escapeHtml(item.shortcut)}</span>` : ''}
      `;
      row.addEventListener('mouseenter', () => setCommandPaletteActiveIndex(myIdx));
      row.addEventListener('click', (e) => {
        e.stopPropagation();
        executeCommandPaletteItem(item);
      });
      els.cmdPaletteList.appendChild(row);
    }
  }

  cp.activeIndex = 0;
}

function hasNodeBreakpoint(nodeId, wfId = null) {
  const effectiveWfId = wfId || (store.workflow && store.workflow.id) || '';
  const isRoot = !state.run || !state.run.workflowId || state.run.workflowId === effectiveWfId;
  return hasScopedBreakpoint(state.breakpoints, effectiveWfId, nodeId, isRoot);
}

function getEffectivePin(nodeId) {
  const wfId = (store.workflow && store.workflow.id) || '';
  return resolveEffectivePin(state.run, wfId, state.selectedCallStackIndex, state.testPins, nodeId);
}

function formatPreviewValue(val, param) {
  if (param && param.fieldType === 'bool') return { text: val ? 'Yes' : 'No', cls: val ? 'is-bool-true' : 'is-bool-false' };
  if (param && param.fieldType === 'select' && param.options) {
    const opt = param.options.find((o) => o.value === String(val));
    return { text: opt ? opt.label : String(val ?? ''), cls: '' };
  }
  const str = String(val ?? '');
  const isExpr = str.includes('{{') || (param && param.fieldType === 'expression');
  return { text: str, cls: isExpr ? 'is-expr' : '' };
}

function buildInlineParamsHtml(node, schema, isGhost) {
  if (isGhost) {
    const entries = Object.entries(node.config || {}).slice(0, 3);
    if (!entries.length) return '';
    return `<div class="node-params">${entries.map(([k, v]) => `
      <div class="node-param-row" data-param-key="${escapeHtml(k)}">
        <span class="node-param-key">${escapeHtml(k)}</span>
        <span class="node-param-val mono">${escapeHtml(String(v))}</span>
      </div>`).join('')}</div>`;
  }
  if (!schema || !schema.parameters || schema.parameters.length === 0) return '';
  const rows = [];
  for (const p of schema.parameters) {
    if (!isParameterVisible(p, node.config || {}, schema.parameters)) continue;
    const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
    if ((val === '' || val === null || val === undefined) && schema.parameters.length > 2) continue;
    if (p.key === 'settleMs' && schema.parameters.length > 3) continue;
    rows.push({ param: p, val });
    if (rows.length >= 4) break;
  }
  if (rows.length === 0) {
    return `<div class="node-params"><div class="node-param-row" data-param-key=""><span class="node-param-key">Configuration</span><span class="node-param-val">Click to configure</span></div></div>`;
  }
  return `<div class="node-params">${rows.map(({ param, val }) => {
    const fmt = formatPreviewValue(val, param);
    return `
      <div class="node-param-row" data-param-key="${escapeHtml(param.key)}" title="${escapeHtml(param.label)}: ${escapeHtml(fmt.text)} (click to edit)">
        <span class="node-param-key">${escapeHtml(param.label)}</span>
        <span class="node-param-val ${fmt.cls}">${escapeHtml(fmt.text)}</span>
      </div>`;
  }).join('')}</div>`;
}

function buildInlineQuickEditor(node, schema) {
  const wrap = document.createElement('div');
  wrap.className = 'node-inline-editor';
  wrap.addEventListener('pointerdown', (e) => {
    if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
    e.stopPropagation();
  });

  const titleField = document.createElement('div');
  titleField.className = 'inline-field';
  titleField.innerHTML = `
    <label><span>Node Title</span><span class="mono" style="color:var(--muted);font-size:9.5px;">${escapeHtml(node.id)}</span></label>
    <input class="inline-field-input inline-title-input" value="${escapeHtml(node.label || '')}" placeholder="${escapeHtml(schema ? schema.displayName : node.type)}" />
  `;
  const inlineTitleInp = titleField.querySelector('input');
  inlineTitleInp.addEventListener('input', (e) => {
    updateNodeTextCoalesced(node.id, { label: e.target.value }, `${node.id}:label`);
    const nextTitle = e.target.value || (schema ? schema.displayName : node.type);
    const cardTitle = wrap.closest('.node-card')?.querySelector('.node-title');
    if (cardTitle) { cardTitle.textContent = nextTitle; cardTitle.title = nextTitle; }
    if (getSingleSelectedNodeId() === node.id) {
      els.inspHeading.textContent = nextTitle;
      const inspLabel = els.inspBody.querySelector('.f-node-label');
      if (inspLabel && document.activeElement !== inspLabel) inspLabel.value = e.target.value;
    }
  });
  inlineTitleInp.addEventListener('blur', flushCoalescedTextEdit);
  wrap.appendChild(titleField);

  if (!schema) {
    const note = document.createElement('div');
    note.style.cssText = 'font-size:11.5px;color:var(--warning-text);';
    note.textContent = 'Ghost node — edit raw JSON config in the Settings drawer.';
    wrap.appendChild(note);
  } else {
    const inlineFields = [];
    const syncInlineVisibility = (rerenderEdgesOnResize = false) => {
      const card = wrap.closest('.node-card');
      const prevH = card ? card.offsetHeight : 0;
      const latest = store.getNode(node.id);
      const cfg = (latest && latest.config) || node.config || {};
      let visibilityChanged = false;
      for (const entry of inlineFields) {
        const shouldHide = !isParameterVisible(entry.param, cfg, schema.parameters || []);
        if (entry.el.classList.contains('hidden') !== shouldHide) visibilityChanged = true;
        entry.el.classList.toggle('hidden', shouldHide);
      }
      if (rerenderEdgesOnResize && card && card.offsetHeight !== prevH) renderEdges();
      return visibilityChanged;
    };
    const syncInspectorInlineParam = (param, rawValue) => {
      if (getSingleSelectedNodeId() !== node.id) return;
      const group = els.inspBody.querySelector(`.field-group[data-param-key="${cssEscape(param.key)}"]`);
      if (!group) return;
      const ctrl = group.querySelector('input, textarea');
      if (ctrl && document.activeElement !== ctrl) {
        ctrl.value = String(rawValue ?? '');
      }
      const exprNow = param.fieldType === 'expression' || String(rawValue ?? '').includes('{{');
      if (ctrl) ctrl.classList.toggle('is-expression', exprNow);
      group.querySelectorAll('.mode-btn').forEach((b) => b.classList.toggle('active', b.dataset.mode === (exprNow ? 'expr' : 'fixed')));
      group.querySelector('.quick-vars')?.classList.toggle('hidden', !exprNow);
    };
    for (const p of (schema.parameters || []).slice(0, 4)) {
      const val = node.config[p.key] !== undefined ? node.config[p.key] : p.defaultValue;
      const field = document.createElement('div');
      field.className = 'inline-field';
      field.dataset.inlineParamField = p.key;
      if (p.fieldType === 'bool') {
        field.innerHTML = `<label class="switch-row" style="font-size:11.5px;color:var(--text-secondary);"><span>${escapeHtml(p.label)}</span><span class="switch"><input type="checkbox" data-inline-param="${escapeHtml(p.key)}" ${val ? 'checked' : ''} /><span class="switch-track"></span></span></label>`;
        field.querySelector('input').addEventListener('change', (e) => {
          store.updateNode(node.id, { config: { [p.key]: e.target.checked } });
          syncInlineVisibility(true);
          if (getSingleSelectedNodeId() === node.id) renderInspector();
        });
      } else if (p.fieldType === 'select' && p.options) {
        field.innerHTML = `<label>${escapeHtml(p.label)}</label><select class="inline-field-input" data-inline-param="${escapeHtml(p.key)}">${p.options.map((o) => `<option value="${escapeHtml(o.value)}" ${String(val) === o.value ? 'selected' : ''}>${escapeHtml(o.label)}</option>`).join('')}</select>`;
        field.querySelector('select').addEventListener('change', (e) => {
          store.updateNode(node.id, { config: { [p.key]: e.target.value } });
          syncInlineVisibility(true);
          if (getSingleSelectedNodeId() === node.id) renderInspector();
        });
      } else {
        const isCode = p.fieldType === 'code';
        const isExpr = String(val ?? '').includes('{{') || p.fieldType === 'expression';
        field.innerHTML = isCode
          ? `<label><span>${escapeHtml(p.label)}</span><span class="mono inline-fx-tag" style="color:var(--accent);font-size:9.5px;">code</span></label><textarea class="inline-field-input mono code-editor-inline" rows="3" spellcheck="false" autocomplete="off" autocapitalize="off" data-inline-param="${escapeHtml(p.key)}">${escapeHtml(String(val ?? ''))}</textarea>`
          : `<label><span>${escapeHtml(p.label)}</span><span class="mono inline-fx-tag ${isExpr ? '' : 'hidden'}" style="color:var(--accent);font-size:9.5px;">fx</span></label><input class="inline-field-input ${isExpr ? 'is-expr' : ''}" data-inline-param="${escapeHtml(p.key)}" value="${escapeHtml(String(val ?? ''))}" />`;
        const inlineInp = field.querySelector('input, textarea');
        inlineInp.addEventListener('input', (e) => {
          const prevCfg = (store.getNode(node.id)?.config) || {};
          const prevVis = (schema.parameters || [])
            .map((sp) => (isParameterVisible(sp, prevCfg, schema.parameters || []) ? '1' : '0'))
            .join('');
          updateNodeTextCoalesced(node.id, { config: { [p.key]: parseConfigValue(e.target.value, p.fieldType) } }, `${node.id}:config.${p.key}`);
          const nextCfg = (store.getNode(node.id)?.config) || {};
          const nextVis = (schema.parameters || [])
            .map((sp) => (isParameterVisible(sp, nextCfg, schema.parameters || []) ? '1' : '0'))
            .join('');
          const exprNow = !isCode && (String(e.target.value).includes('{{') || p.fieldType === 'expression');
          if (!isCode) {
            e.target.classList.toggle('is-expr', exprNow);
            field.querySelector('.inline-fx-tag')?.classList.toggle('hidden', !exprNow);
          }
          syncInlineVisibility(true);
          if (prevVis !== nextVis) {
            if (getSingleSelectedNodeId() === node.id) renderInspector();
          } else {
            syncInspectorInlineParam(p, e.target.value);
          }
        });
        inlineInp.addEventListener('blur', flushCoalescedTextEdit);
      }
      inlineFields.push({ param: p, el: field });
      wrap.appendChild(field);
    }
    syncInlineVisibility(false);
  }

  const foot = document.createElement('div');
  foot.className = 'inline-editor-actions';
  foot.innerHTML = `<button type="button" class="btn btn-ghost btn-xs inline-full-btn">All Settings</button><button type="button" class="btn btn-primary btn-xs inline-done-btn">Done</button>`;
  foot.querySelector('.inline-full-btn').addEventListener('click', () => { state.inlineEditNodeId = null; selectNode(node.id, true); renderCanvas(); openStudioModal(node.id); });
  foot.querySelector('.inline-done-btn').addEventListener('click', () => { state.inlineEditNodeId = null; renderCanvas(); });
  wrap.appendChild(foot);
  return wrap;
}

function updateNodeCardInPlace(nodeId) {
  const node = store.getNode(nodeId);
  const card = node && els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(nodeId)}"]`);
  if (!node || !card) { renderCanvas(); return; }
  const schema = state.schemaById.get(node.type);
  const isGhost = !schema;
  const title = node.label || (schema ? schema.displayName : node.type);
  const titleEl = card.querySelector('.node-title');
  if (titleEl) { titleEl.textContent = title; titleEl.title = title; }
  card.classList.toggle('is-muted', Boolean(node.disabled));

  const metaRight = card.querySelector('.node-meta-right');
  if (metaRight) {
    let mutedEl = metaRight.querySelector('.node-muted-pill');
    const isMuted = Boolean(node.disabled);
    if (isMuted && !mutedEl) {
      mutedEl = document.createElement('span');
      mutedEl.className = 'node-muted-pill';
      mutedEl.title = 'Muted (bypassed during execution)';
      mutedEl.textContent = 'MUTED';
      metaRight.prepend(mutedEl);
    } else if (!isMuted && mutedEl) {
      mutedEl.remove();
    }

    let bpEl = metaRight.querySelector('.bp-indicator');
    const hasBp = hasNodeBreakpoint(node.id);
    if (hasBp && !bpEl) {
      bpEl = document.createElement('span');
      bpEl.className = 'bp-indicator';
      bpEl.title = 'Breakpoint enabled';
      bpEl.textContent = 'BP';
      metaRight.prepend(bpEl);
    } else if (!hasBp && bpEl) {
      bpEl.remove();
    }
  }

  if (state.inlineEditNodeId === node.id) {
    const prevH = card.offsetHeight;
    const inlineTitle = card.querySelector('.inline-title-input');
    if (inlineTitle && document.activeElement !== inlineTitle) inlineTitle.value = node.label || '';
    card.querySelectorAll('[data-inline-param]').forEach((ctrl) => {
      if (document.activeElement === ctrl) return;
      const key = ctrl.dataset.inlineParam;
      const param = schema && schema.parameters ? schema.parameters.find((p) => p.key === key) : null;
      const val = node.config[key] !== undefined ? node.config[key] : (param ? param.defaultValue : '');
      if (ctrl.type === 'checkbox') {
        ctrl.checked = Boolean(val);
      } else {
        ctrl.value = String(val ?? '');
        if (ctrl.tagName === 'INPUT') {
          const exprNow = String(val ?? '').includes('{{') || (param && param.fieldType === 'expression');
          ctrl.classList.toggle('is-expr', exprNow);
          ctrl.closest('.inline-field')?.querySelector('.inline-fx-tag')?.classList.toggle('hidden', !exprNow);
        }
      }
    });
    if (schema && Array.isArray(schema.parameters)) {
      card.querySelectorAll('[data-inline-param-field]').forEach((fieldEl) => {
        const key = fieldEl.dataset.inlineParamField;
        const param = schema.parameters.find((p) => p.key === key);
        if (param) {
          fieldEl.classList.toggle('hidden', !isParameterVisible(param, node.config || {}, schema.parameters));
        }
      });
    }
    if (card.offsetHeight !== prevH) renderEdges();
  } else {
    const prevH = card.offsetHeight;
    const oldParams = card.querySelector('.node-params');
    const newHtml = buildInlineParamsHtml(node, schema, isGhost);
    if (oldParams) oldParams.remove();
    if (newHtml) {
      const temp = document.createElement('div');
      temp.innerHTML = newHtml;
      const nextParams = temp.firstElementChild;
      card.insertBefore(nextParams, card.querySelector('.node-ports'));
      nextParams.querySelectorAll('.node-param-row').forEach((row) => {
        row.addEventListener('pointerdown', (e) => {
          if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
          e.stopPropagation();
        });
        row.addEventListener('click', (e) => {
          if (isHandModeActive()) return;
          e.stopPropagation();
          state.inspectorTab = 'params';
          state.focusParamKey = row.dataset.paramKey || null;
          selectNode(node.id, true);
        });
      });
    }
    if (card.offsetHeight !== prevH) renderEdges();
  }
}

function renderCanvas() {
  applyStageTransform();
  els.nodeLayer.innerHTML = '';
  const wf = store.workflow;
  if (!wf) {
    if (els.annotationLayer) els.annotationLayer.innerHTML = '';
    els.edgeLayer.innerHTML = '';
    els.edgeOverlayLayer.innerHTML = '';
    renderSelectionBar();
    renderMinimap();
    return;
  }
  renderAnnotations();

  const connectedIn = new Set(wf.edges.map((e) => `${e.toNode}::${e.toPort}`));
  const connectedOut = new Set(wf.edges.map((e) => `${e.fromNode}::${e.fromPort}`));

  for (const node of wf.nodes) {
    const schema = state.schemaById.get(node.type);
    const isGhost = !schema;
    const accent = isGhost ? '#f59e0b' : (schema.accentColor || '#6366f1');
    const pin = getEffectivePin(node.id);
    const isInlineEditing = state.inlineEditNodeId === node.id;

    const card = document.createElement('div');
    card.className = 'node-card';
    card.dataset.nodeId = node.id;
    if (node.type === 'core.start') card.classList.add('is-start-card');
    if (isGhost) card.classList.add('ghost-card');
    if (node.disabled) card.classList.add('is-muted');
    if (isInlineEditing) card.classList.add('is-inline-editing');
    if (state.selectedNodeIds.has(node.id)) card.classList.add('selected');
    if (pin && pin.status) card.classList.add(`state-${pin.status}`);
    card.style.left = `${node.position.x}px`;
    card.style.top = `${node.position.y}px`;

    const ports = schema
      ? { execInputs: schema.execInputs || [], execOutputs: schema.execOutputs || [] }
      : inferGhostPorts(node, wf.edges);

    const catText = isGhost ? 'Ghost Node' : schema.category;
    const title = node.label || (schema ? schema.displayName : node.type);
    let badgeHtml = '';
    if (pin && pin.status) {
      const txt = pin.status === 'running' ? 'Running'
        : (pin.status === 'paused' ? 'Paused'
          : (pin.status === 'faulted' ? 'Faulted'
            : (pin.status === 'skipped' ? 'Skipped' : `${Math.round(pin.elapsedMs || 0)}ms`)));
      badgeHtml = `<span class="node-run-badge ${escapeHtml(pin.status)}">${escapeHtml(txt)}</span>`;
    }

    const startTriggerBadgeHtml = node.type === 'core.start' ? buildStartTriggerBadgeHtml(wf) : '';

    card.innerHTML = `
      <div class="node-accent-bar" style="background:${escapeHtml(accent)};"></div>
      <div class="node-head">
        <div class="node-head-top">
          <span class="node-cat-pill" style="color:${escapeHtml(accent)};background:${hexToRgba(accent, 0.14)};border-color:${hexToRgba(accent, 0.34)};">${escapeHtml(catText)}</span>
          <div class="node-meta-right">
            ${hasNodeBreakpoint(node.id) ? '<span class="bp-indicator" title="Breakpoint enabled">BP</span>' : ''}
            ${node.disabled ? '<span class="node-muted-pill" title="Muted (bypassed during execution)">MUTED</span>' : ''}
            ${badgeHtml}
          </div>
        </div>
        <div class="node-title-row">
          <div class="node-title" title="${escapeHtml(title)}">${escapeHtml(title)}</div>
          <div class="node-head-btns">
            <button type="button" class="node-settings-trigger" title="${isInlineEditing ? 'Collapse quick edit' : 'Quick edit settings inline'}">${isInlineEditing ? 'Close' : 'Edit'}</button>
            <button type="button" class="node-more-trigger" title="Node menu (or right-click)">⋯</button>
          </div>
        </div>
        ${startTriggerBadgeHtml}
      </div>
      ${isInlineEditing ? '' : buildInlineParamsHtml(node, schema, isGhost)}
      <div class="node-ports">
        <div class="port-col in">
          ${ports.execInputs.map((p) => {
            const conn = connectedIn.has(`${node.id}::${p.id}`) ? ' is-connected' : '';
            const ctxCls = isActiveCtxPort(node.id, p.id, 'in') ? ' is-ctx-target' : '';
            return `<div class="port-row" data-dir="in" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"><span class="port-dot${conn}${ctxCls}" data-dir="in" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span><span class="port-label">${escapeHtml(p.label)}</span></div>`;
          }).join('')}
        </div>
        <div class="port-col out">
          ${ports.execOutputs.map((p) => {
            const conn = connectedOut.has(`${node.id}::${p.id}`) ? ' is-connected' : '';
            const ctxCls = isActiveCtxPort(node.id, p.id, 'out') ? ' is-ctx-target' : '';
            return `<div class="port-row ${portClass(p.id)}" data-dir="out" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"><span class="port-label">${escapeHtml(p.label)}</span><span class="port-dot${conn}${ctxCls}" data-dir="out" data-node="${escapeHtml(node.id)}" data-port="${escapeHtml(p.id)}"></span></div>`;
          }).join('')}
        </div>
      </div>
    `;

    if (isInlineEditing) {
      card.insertBefore(buildInlineQuickEditor(node, schema), card.querySelector('.node-ports'));
    }

    const editBtn = card.querySelector('.node-settings-trigger');
    editBtn.addEventListener('pointerdown', (e) => {
      if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
      e.stopPropagation();
    });
    editBtn.addEventListener('click', (e) => {
      if (isHandModeActive()) return;
      e.stopPropagation();
      state.inlineEditNodeId = isInlineEditing ? null : node.id;
      selectNode(node.id, true);
      renderCanvas();
    });

    const moreBtn = card.querySelector('.node-more-trigger');
    moreBtn.addEventListener('pointerdown', (e) => {
      if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
      e.stopPropagation();
    });
    moreBtn.addEventListener('click', (e) => {
      if (isHandModeActive()) return;
      e.stopPropagation();
      const r = moreBtn.getBoundingClientRect();
      if (state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1) {
        openMultiSelectionContextMenu(r.right, r.bottom + 4);
      } else {
        selectNode(node.id, !els.inspectorDrawer.classList.contains('closed'));
        openNodeContextMenu(r.right, r.bottom + 4, node.id);
      }
    });

    card.addEventListener('contextmenu', (e) => {
      const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
      const tag = (targetEl && targetEl.tagName) || '';
      if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
        e.stopPropagation();
        return;
      }
      e.preventDefault();
      e.stopPropagation();

      const portEl = targetEl && targetEl.closest ? targetEl.closest('.port-dot, .port-row') : null;
      if (portEl && portEl.dataset.dir && portEl.dataset.node && portEl.dataset.port) {
        openPortContextMenu(e.clientX, e.clientY, {
          nodeId: portEl.dataset.node,
          portId: portEl.dataset.port,
          dir: portEl.dataset.dir
        });
        return;
      }

      if (state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1) {
        openMultiSelectionContextMenu(e.clientX, e.clientY);
      } else {
        selectNode(node.id, !els.inspectorDrawer.classList.contains('closed'));
        openNodeContextMenu(e.clientX, e.clientY, node.id);
      }
    });

    card.querySelectorAll('.node-param-row').forEach((row) => {
      row.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      row.addEventListener('click', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        state.inspectorTab = 'params';
        state.focusParamKey = row.dataset.paramKey || null;
        selectNode(node.id, true);
      });
    });

    card.querySelector('.node-head').addEventListener('dblclick', (e) => {
      if (isHandModeActive()) return;
      e.stopPropagation();
      selectNode(node.id, true);
      openStudioModal(node.id);
    });

    card.addEventListener('pointerdown', (e) => {
      if (e.button === 1) return; // Bubble to stageContainer for middle-mouse pan
      if (e.button !== 0) return;
      if (isHandModeActive()) return; // Bubble to stageContainer for Space/Hand pan
      if (e.target.closest('.port-dot') || e.target.closest('.node-settings-trigger') || e.target.closest('.node-more-trigger') || e.target.closest('.node-inline-editor')) return;
      e.stopPropagation();
      closeContextMenu();
      closeAlignMenu();
      closeQuickNodePicker();
      selectEdge(null);

      if (e.shiftKey || e.ctrlKey || e.metaKey) {
        toggleNodeSelection(node.id);
        return;
      }

      const inMulti = state.selectedNodeIds.has(node.id) && state.selectedNodeIds.size > 1;
      if (!inMulti) {
        selectNode(node.id, true);
      }

      const dragIds = inMulti ? Array.from(state.selectedNodeIds) : [node.id];
      const items = [];
      for (const id of dragIds) {
        const targetNode = store.getNode(id);
        const cardEl = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(id)}"]`);
        if (targetNode && cardEl) {
          items.push({
            nodeId: id,
            cardEl,
            origX: targetNode.position.x,
            origY: targetNode.position.y
          });
        }
      }

      state.draggingNodes = {
        pointerId: e.pointerId,
        leaderId: node.id,
        leaderOrigX: node.position.x,
        leaderOrigY: node.position.y,
        startClientX: e.clientX,
        startClientY: e.clientY,
        moved: false,
        collapseTargetId: inMulti ? node.id : null,
        items
      };
      captureStagePointer(e.pointerId);
    });

    card.querySelectorAll('.port-dot').forEach((dot) => {
      dot.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        if (e.button !== 0) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        state.connectingFrom = {
          pointerId: e.pointerId,
          dir: dot.dataset.dir,
          nodeId: dot.dataset.node,
          port: dot.dataset.port
        };
        captureStagePointer(e.pointerId);
      });
    });

    els.nodeLayer.appendChild(card);
  }
  invalidateDragGeometryCache();
  renderEdges();
  renderSelectionBar();
  patchCanvasValidationBadges();
}

let edgeRenderRaf = 0;
let minimapRenderRaf = 0;
let draftWireRaf = 0;
let dragGeometryCache = null;

function cancelPendingEdgeUpdates() {
  if (edgeRenderRaf) {
    cancelAnimationFrame(edgeRenderRaf);
    edgeRenderRaf = 0;
  }
  if (draftWireRaf) {
    cancelAnimationFrame(draftWireRaf);
    draftWireRaf = 0;
  }
}

function scheduleRenderEdges() {
  if (edgeRenderRaf) return;
  edgeRenderRaf = requestAnimationFrame(() => {
    edgeRenderRaf = 0;
    renderEdges();
  });
}

function scheduleRenderMinimap() {
  if (minimapRenderRaf) return;
  minimapRenderRaf = requestAnimationFrame(() => {
    minimapRenderRaf = 0;
    renderMinimap();
  });
}

function scheduleDraftWireUpdate() {
  if (draftWireRaf) return;
  draftWireRaf = requestAnimationFrame(() => {
    draftWireRaf = 0;
    updateDraftWireOnly();
  });
}

function invalidateDragGeometryCache() {
  dragGeometryCache = null;
}

function captureDragGeometryCache() {
  const wf = store.workflow;
  if (!wf) {
    dragGeometryCache = null;
    return;
  }
  const stageRect = els.canvasStage.getBoundingClientRect();
  const zoom = state.zoom || 1;
  const nodes = new Map();
  for (const node of wf.nodes) {
    const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
    const w = card && card.offsetWidth > 0 ? card.offsetWidth : (node.type === 'core.start' ? 210 : 284);
    const h = card && card.offsetHeight > 0 ? card.offsetHeight : (node.type === 'core.start' ? 128 : 225);
    const ports = new Map();
    if (card) {
      card.querySelectorAll('.port-dot').forEach((dot) => {
        const dotRect = dot.getBoundingClientRect();
        const key = `${dot.dataset.dir}:${dot.dataset.port}`;
        ports.set(key, {
          dx: (dotRect.left + dotRect.width / 2 - stageRect.left) / zoom - node.position.x,
          dy: (dotRect.top + dotRect.height / 2 - stageRect.top) / zoom - node.position.y
        });
      });
    }
    nodes.set(node.id, { w, h, ports });
  }
  dragGeometryCache = nodes;
}

function resolveEdgePalette() {
  const style = getComputedStyle(document.documentElement);
  return {
    body: style.getPropertyValue('--edge-body').trim() || '#8b5cf6',
    done: style.getPropertyValue('--edge-done').trim() || '#14b8a6',
    true: style.getPropertyValue('--edge-true').trim() || '#10b981',
    false: style.getPropertyValue('--edge-false').trim() || '#f59e0b',
    error: style.getPropertyValue('--edge-error').trim() || '#f43f5e',
    loop: style.getPropertyValue('--edge-loop').trim() || '#a78bfa',
    default: style.getPropertyValue('--edge-default').trim() || '#526285'
  };
}

function getPortCenter(nodeId, portId, dir, cachedStageRect = null) {
  if (dragGeometryCache) {
    const cachedNode = dragGeometryCache.get(nodeId);
    const node = store.getNode(nodeId);
    const off = cachedNode && cachedNode.ports.get(`${dir}:${portId}`);
    if (node && off) {
      return { x: node.position.x + off.dx, y: node.position.y + off.dy };
    }
  }
  const dot = els.nodeLayer.querySelector(`.port-dot[data-node="${cssEscape(nodeId)}"][data-port="${cssEscape(portId)}"][data-dir="${cssEscape(dir)}"]`);
  if (!dot) return null;
  const stageRect = cachedStageRect || els.canvasStage.getBoundingClientRect();
  const dotRect = dot.getBoundingClientRect();
  return {
    x: (dotRect.left + dotRect.width / 2 - stageRect.left) / state.zoom,
    y: (dotRect.top + dotRect.height / 2 - stageRect.top) / state.zoom
  };
}

function getNodeDimensions(node) {
  if (dragGeometryCache) {
    const cached = dragGeometryCache.get(node.id);
    if (cached) return { w: cached.w, h: cached.h };
  }
  const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
  return {
    w: card && card.offsetWidth > 0 ? card.offsetWidth : (node.type === 'core.start' ? 210 : 284),
    h: card && card.offsetHeight > 0 ? card.offsetHeight : (node.type === 'core.start' ? 128 : 225)
  };
}

function ensureArrowDefs(svgEl, ns) {
  const defs = document.createElementNS(ns, 'defs');
  svgEl.appendChild(defs);
  return defs;
}

function getOrCreateArrowMarker(defs, ns, color, layerKey) {
  const safeId = `arr-${layerKey}-${color.replace(/[^a-zA-Z0-9]/g, '')}`;
  if (!defs.querySelector(`#${safeId}`)) {
    const m = document.createElementNS(ns, 'marker');
    m.setAttribute('id', safeId);
    m.setAttribute('viewBox', '0 0 10 10');
    m.setAttribute('refX', '8.6');
    m.setAttribute('refY', '5');
    m.setAttribute('markerWidth', '6.8');
    m.setAttribute('markerHeight', '6.8');
    m.setAttribute('orient', 'auto-start-reverse');
    const p = document.createElementNS(ns, 'path');
    p.setAttribute('d', 'M 1 1.4 L 9.2 5 L 1 8.6 z');
    p.setAttribute('fill', color);
    m.appendChild(p);
    defs.appendChild(m);
  }
  return `url(#${safeId})`;
}

function shouldRenderEdgeInOverlay(ed, isLoopBack) {
  if (ed.aboveNodes === false) return false;
  if (isEdgePinnedAbove(ed, isLoopBack, state.settings.floatLoopEdgesAboveNodes)) return true;
  const activeEdgeId = state.run && state.run.lastEdgeId;
  return state.selectedEdgeId === ed.id || (Boolean(activeEdgeId) && activeEdgeId === ed.id);
}

function clearDraftWire() {
  const existing = els.edgeOverlayLayer.querySelector('.edge-draft');
  if (existing) existing.remove();
}

function updateDraftWireOnly() {
  const wf = store.workflow;
  const c = state.connectingFrom;
  if (!wf || !c) {
    clearDraftWire();
    return;
  }
  const stageRect = els.canvasStage.getBoundingClientRect();
  const start = getPortCenter(c.nodeId, c.port, c.dir, stageRect);
  if (!start) {
    clearDraftWire();
    return;
  }
  const backEdgeIds = computeBackEdgeIds(wf);
  const a = c.dir === 'out' ? start : state.mouseCanvas;
  const b = c.dir === 'out' ? state.mouseCanvas : start;
  const { d } = computeEdgeGeometry(a, b, null, wf, {
    backEdgeIds,
    defaultEdgeStyle: state.settings.defaultEdgeStyle,
    measureFn: getNodeDimensions
  });
  let draft = els.edgeOverlayLayer.querySelector('.edge-draft');
  if (!draft) {
    draft = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    draft.setAttribute('class', 'edge-draft');
    els.edgeOverlayLayer.appendChild(draft);
  }
  draft.setAttribute('d', d);
}

function renderEdges() {
  els.edgeLayer.innerHTML = '';
  els.edgeOverlayLayer.innerHTML = '';
  const wf = store.workflow;
  if (!wf) return;

  const ns = 'http://www.w3.org/2000/svg';
  const baseDefs = ensureArrowDefs(els.edgeLayer, ns);
  const overDefs = ensureArrowDefs(els.edgeOverlayLayer, ns);
  const backEdgeIds = computeBackEdgeIds(wf);
  const activeEdgeId = state.run && state.run.lastEdgeId;
  const multiSelected = state.selectedNodeIds.size > 1;
  const stageRect = dragGeometryCache ? null : els.canvasStage.getBoundingClientRect();
  const edgePalette = resolveEdgePalette();

  for (const ed of wf.edges) {
    const a = getPortCenter(ed.fromNode, ed.fromPort, 'out', stageRect);
    const b = getPortCenter(ed.toNode, ed.toPort, 'in', stageRect);
    if (!a || !b) continue;

    const geom = computeEdgeGeometry(a, b, ed, wf, {
      backEdgeIds,
      defaultEdgeStyle: state.settings.defaultEdgeStyle,
      measureFn: getNodeDimensions
    });
    const floating = shouldRenderEdgeInOverlay(ed, geom.isLoopBack);
    const targetLayer = floating ? els.edgeOverlayLayer : els.edgeLayer;
    const targetDefs = floating ? overDefs : baseDefs;
    const layerKey = floating ? 'over' : 'base';

    const color = ed.color || defaultPortColor(ed.fromPort, geom.isLoopBack, edgePalette);
    const isSelected = state.selectedEdgeId === ed.id;
    const isBendEdit = state.bendEditEdgeId === ed.id;
    const isPickerTarget = Boolean(state.quickPicker && state.quickPicker.edgeId === ed.id);
    const isActive = Boolean(activeEdgeId) && activeEdgeId === ed.id;
    const isInSelection = multiSelected && state.selectedNodeIds.has(ed.fromNode) && state.selectedNodeIds.has(ed.toNode);

    const g = document.createElementNS(ns, 'g');
    g.setAttribute(
      'class',
      `edge-group ${portClass(ed.fromPort)}${geom.isLoopBack ? ' is-loop' : ''}${isSelected ? ' is-selected' : ''}${isBendEdit ? ' is-bend-edit' : ''}${isPickerTarget ? ' is-picker-target' : ''}${isInSelection ? ' is-in-selection' : ''}${isActive ? ' active-edge' : ''}`
    );
    g.style.setProperty('--edge-color', color);
    g.dataset.edgeId = ed.id;
    g.dataset.fromNode = ed.fromNode;
    g.dataset.toNode = ed.toNode;

    const openCtxForEdge = (e) => {
      e.preventDefault();
      e.stopPropagation();
      selectEdge(ed.id);
      const rect = els.canvasStage.getBoundingClientRect();
      openEdgeContextMenu(e.clientX, e.clientY, ed.id, {
        x: (e.clientX - rect.left) / state.zoom,
        y: (e.clientY - rect.top) / state.zoom
      });
    };

    if (floating) {
      const casing = document.createElementNS(ns, 'path');
      casing.setAttribute('d', geom.d);
      casing.setAttribute('class', 'edge-casing');
      g.appendChild(casing);
    }

    const hit = document.createElementNS(ns, 'path');
    hit.setAttribute('d', geom.d);
    hit.setAttribute('class', 'edge-hit');

    const path = document.createElementNS(ns, 'path');
    path.setAttribute('d', geom.d);
    path.setAttribute('class', 'edge-path');
    path.dataset.edgeId = ed.id;
    if (state.settings.showEdgeArrows) {
      path.setAttribute('marker-end', getOrCreateArrowMarker(targetDefs, ns, isActive ? '#818cf8' : color, layerKey));
    }

    g.appendChild(hit);
    g.appendChild(path);

    const labelText = ed.label || (geom.isLoopBack ? '↺ Loop' : '');
    if (labelText) {
      const lg = document.createElementNS(ns, 'g');
      lg.setAttribute('class', 'edge-label-g');
      lg.setAttribute('transform', `translate(${geom.hx}, ${geom.hy - 16})`);
      const inner = document.createElementNS(ns, 'g');
      inner.setAttribute('class', 'edge-label-inner');
      const w = Math.max(54, labelText.length * 6.8 + 18);
      const rect = document.createElementNS(ns, 'rect');
      rect.setAttribute('class', 'edge-label-bg');
      rect.setAttribute('x', String(-w / 2));
      rect.setAttribute('y', '-10');
      rect.setAttribute('width', String(w));
      rect.setAttribute('height', '20');
      const txt = document.createElementNS(ns, 'text');
      txt.setAttribute('class', 'edge-label-text');
      txt.textContent = labelText;
      inner.appendChild(rect);
      inner.appendChild(txt);
      lg.appendChild(inner);
      lg.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      lg.addEventListener('click', (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        selectEdge(ed.id);
      });
      lg.addEventListener('contextmenu', openCtxForEdge);
      g.appendChild(lg);
    }

    if (isBendEdit) {
      const bendG = document.createElementNS(ns, 'g');
      bendG.setAttribute('class', 'edge-bend-handle');
      bendG.setAttribute('transform', `translate(${geom.hx}, ${geom.hy})`);
      const diamond = document.createElementNS(ns, 'rect');
      diamond.setAttribute('x', '-6.5');
      diamond.setAttribute('y', '-6.5');
      diamond.setAttribute('width', '13');
      diamond.setAttribute('height', '13');
      diamond.setAttribute('rx', '2.5');
      diamond.setAttribute('transform', 'rotate(45)');
      diamond.setAttribute('class', 'edge-bend-diamond');
      const innerC = document.createElementNS(ns, 'circle');
      innerC.setAttribute('r', '2.4');
      innerC.setAttribute('class', 'edge-bend-inner');
      bendG.appendChild(diamond);
      bendG.appendChild(innerC);
      bendG.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        if (e.button !== 0) return;
        e.stopPropagation();
        closeContextMenu();
        closeAlignMenu();
        closeQuickNodePicker();
        selectEdge(ed.id);
        state.draggingEdgeBend = { pointerId: e.pointerId, edgeId: ed.id };
        captureStagePointer(e.pointerId);
      });
      bendG.addEventListener('contextmenu', openCtxForEdge);
      g.appendChild(bendG);
    } else {
      const pillG = document.createElementNS(ns, 'g');
      pillG.setAttribute('class', 'edge-action-pill');
      pillG.setAttribute('transform', `translate(${geom.hx}, ${geom.hy})`);

      // Transparent hover bridge keeps :hover stable between wire, '+', and 'x'
      const bridge = document.createElementNS(ns, 'rect');
      bridge.setAttribute('x', '-28');
      bridge.setAttribute('y', '-16');
      bridge.setAttribute('width', '56');
      bridge.setAttribute('height', '32');
      bridge.setAttribute('rx', '14');
      bridge.setAttribute('class', 'edge-pill-bridge');
      bridge.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      bridge.addEventListener('contextmenu', openCtxForEdge);
      pillG.appendChild(bridge);

      const insertG = document.createElementNS(ns, 'g');
      insertG.setAttribute('class', 'edge-insert-g');
      insertG.setAttribute('transform', 'translate(-12, 0)');
      insertG.setAttribute('role', 'button');
      insertG.setAttribute('tabindex', '0');
      insertG.setAttribute('aria-label', 'Insert node on wire');
      const insCirc = document.createElementNS(ns, 'circle');
      insCirc.setAttribute('r', '10');
      insCirc.setAttribute('class', 'edge-insert-circle');
      const insPlus = document.createElementNS(ns, 'path');
      insPlus.setAttribute('class', 'edge-insert-plus');
      insPlus.setAttribute('d', 'M 0 -4.2 L 0 4.2 M -4.2 0 L 4.2 0');
      insertG.appendChild(insCirc);
      insertG.appendChild(insPlus);
      insertG.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      const activateInsert = (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        const r = insertG.getBoundingClientRect();
        openWireInsertPicker(ed.id, r.left + r.width / 2, r.bottom + 8, { x: geom.hx, y: geom.hy });
      };
      insertG.addEventListener('click', activateInsert);
      insertG.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          activateInsert(e);
        }
      });
      insertG.addEventListener('contextmenu', openCtxForEdge);
      pillG.appendChild(insertG);

      const delG = document.createElementNS(ns, 'g');
      delG.setAttribute('class', 'edge-del-g');
      delG.setAttribute('transform', 'translate(12, 0)');
      delG.setAttribute('role', 'button');
      delG.setAttribute('tabindex', '0');
      delG.setAttribute('aria-label', 'Disconnect wire');
      const circ = document.createElementNS(ns, 'circle');
      circ.setAttribute('r', '10');
      circ.setAttribute('class', 'edge-del-circle');
      const cross = document.createElementNS(ns, 'path');
      cross.setAttribute('class', 'edge-del-cross');
      cross.setAttribute('d', 'M -3.4 -3.4 L 3.4 3.4 M 3.4 -3.4 L -3.4 3.4');
      delG.appendChild(circ);
      delG.appendChild(cross);
      delG.addEventListener('pointerdown', (e) => {
        if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
        e.stopPropagation();
      });
      const activateDelete = (e) => {
        if (isHandModeActive()) return;
        e.stopPropagation();
        closeQuickNodePicker();
        if (store.deleteEdge(ed.id)) {
          if (state.selectedEdgeId === ed.id) selectEdge(null);
          renderCanvas();
          showToast('Disconnected wire');
        }
      };
      delG.addEventListener('click', activateDelete);
      delG.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          activateDelete(e);
        }
      });
      delG.addEventListener('contextmenu', openCtxForEdge);
      pillG.appendChild(delG);

      g.appendChild(pillG);
    }

    hit.addEventListener('pointerdown', (e) => {
      if (e.button === 1 || (e.button === 0 && isHandModeActive())) return;
      if (e.button !== 0) return;
      e.stopPropagation();
      closeContextMenu();
      closeAlignMenu();
      closeQuickNodePicker();
      state.pendingEdgeHitDrag = {
        pointerId: e.pointerId,
        edgeId: ed.id,
        startClientX: e.clientX,
        startClientY: e.clientY
      };
      captureStagePointer(e.pointerId);
    });
    hit.addEventListener('contextmenu', openCtxForEdge);

    targetLayer.appendChild(g);
  }

  if (state.connectingFrom) {
    updateDraftWireOnly();
  }
}

// =============================================================================
// 7. Edge Customizer Bar
// =============================================================================

function positionFloatingTopBar(bar) {
  if (!bar || bar.classList.contains('hidden')) return;
  const stageRect = els.stageContainer.getBoundingClientRect();
  if (stageRect.width <= 0) return;

  const barRect = bar.getBoundingClientRect();
  const leftPanelEdge = state.consoleOpen
    ? 386
    : (!els.leftDock.classList.contains('collapsed') ? 326 : 14);
  const reopenRight = (!state.consoleOpen && els.leftDock.classList.contains('collapsed'))
    ? (els.dockReopenBar.getBoundingClientRect().width + 26)
    : leftPanelEdge;
  const rightPanelEdge = els.inspectorDrawer.classList.contains('closed') ? 14 : 402;

  const availWithTopRow = stageRect.width - Math.max(leftPanelEdge, reopenRight) - rightPanelEdge;
  const availWithoutReopen = stageRect.width - leftPanelEdge - rightPanelEdge;

  let leftMin = leftPanelEdge;
  let topPx = 14;
  if (barRect.width <= availWithTopRow) {
    leftMin = Math.max(leftPanelEdge, reopenRight);
    topPx = 14;
  } else if (!state.consoleOpen && els.leftDock.classList.contains('collapsed') && barRect.width <= availWithoutReopen) {
    leftMin = 14;
    topPx = 58;
  }

  const rightMax = stageRect.width - rightPanelEdge;
  const availW = Math.max(120, rightMax - leftMin);
  const centerX = leftMin + availW / 2;
  const clampedCenter = Math.max(leftMin + barRect.width / 2, Math.min(rightMax - barRect.width / 2, centerX));
  bar.style.left = `${Math.round(clampedCenter)}px`;
  bar.style.top = `${topPx}px`;
}

function positionEdgeCustomizer() {
  positionFloatingTopBar(els.edgeCustomizer);
  positionFloatingTopBar(els.selectionBar);
}

function closeAlignMenu() {
  if (els.selAlignMenu) els.selAlignMenu.classList.add('hidden');
  if (els.btnSelAlign) els.btnSelAlign.setAttribute('aria-expanded', 'false');
}

function renderSelectionBar() {
  const wf = store.workflow;
  const count = state.selectedNodeIds.size;
  if (!wf || count <= 1 || state.selectedEdgeId) {
    els.selectionBar.classList.add('hidden');
    closeAlignMenu();
    return;
  }

  els.selBarCount.textContent = `${count} selected`;
  const hasNonStart = Array.from(state.selectedNodeIds).some((id) => {
    const n = store.getNode(id);
    return n && n.type !== 'core.start';
  });
  const hasIncidentEdges = wf.edges.some((e) => state.selectedNodeIds.has(e.fromNode) || state.selectedNodeIds.has(e.toNode));
  const muteTarget = computeToggleMuteTarget(wf, state.selectedNodeIds);
  els.btnSelCopy.disabled = !hasNonStart;
  els.btnSelDup.disabled = !hasNonStart;
  els.btnSelDelete.disabled = !hasNonStart;
  els.btnSelDisconnect.disabled = !hasIncidentEdges;
  if (els.btnSelMute) {
    els.btnSelMute.disabled = muteTarget.eligibleIds.length === 0;
    els.btnSelMute.textContent = muteTarget.nextDisabled ? 'Mute' : 'Unmute';
  }
  if (els.btnSelExtract) {
    const extractCheck = canOfferExtractSubWorkflow(wf, state.selectedNodeIds);
    els.btnSelExtract.disabled = !extractCheck.ok;
    els.btnSelExtract.title = extractCheck.ok
      ? 'Extract selected nodes into a reusable sub-workflow'
      : extractCheck.reason;
  }

  els.selAlignMenu.querySelectorAll('[data-align-mode]').forEach((btn) => {
    const mode = btn.dataset.alignMode;
    btn.disabled = (mode === 'distributeH' || mode === 'distributeV') ? count < 3 : count < 2;
  });

  els.selectionBar.classList.remove('hidden');
  positionFloatingTopBar(els.selectionBar);
}

function selectEdge(edgeId) {
  state.selectedEdgeId = edgeId;
  if (!edgeId || state.bendEditEdgeId !== edgeId) {
    state.bendEditEdgeId = null;
  }
  if (edgeId) setSelectedNodes([], { openDrawer: false });
  renderEdgeCustomizer();
  renderSelectionBar();
  renderEdges();
}

function toggleEdgeBendEdit(edgeId) {
  const ed = edgeId && store.getEdge(edgeId);
  if (!ed) return;
  closeQuickNodePicker();
  if (state.selectedEdgeId !== edgeId) {
    state.selectedEdgeId = edgeId;
    setSelectedNodes([], { openDrawer: false });
  }
  state.bendEditEdgeId = state.bendEditEdgeId === edgeId ? null : edgeId;
  renderEdgeCustomizer();
  renderEdges();
}

function renderEdgeCustomizer() {
  const ed = state.selectedEdgeId && store.getEdge(state.selectedEdgeId);
  if (!ed) {
    state.bendEditEdgeId = null;
    els.edgeCustomizer.classList.add('hidden');
    return;
  }
  els.selectionBar.classList.add('hidden');
  closeAlignMenu();
  els.edgeCustomizer.classList.remove('hidden');

  const backEdgeIds = computeBackEdgeIds(store.workflow);
  const isLoop = backEdgeIds.has(ed.id);
  const effectiveStyle = (ed.routing && ed.routing !== 'auto') ? ed.routing : state.settings.defaultEdgeStyle;
  const effectiveLoopSide = ed.loopSide === 'bottom' ? 'bottom' : 'top';
  const pinnedAbove = isEdgePinnedAbove(ed, isLoop, state.settings.floatLoopEdgesAboveNodes);
  const isBendEditing = state.bendEditEdgeId === ed.id;
  const hasBend = Boolean(ed.bend);

  els.edgeStyleTabs.querySelectorAll('[data-edge-style]').forEach((btn) => {
    btn.classList.toggle('active', btn.dataset.edgeStyle === effectiveStyle);
  });
  els.edgeLoopSideTabs.classList.toggle('hidden', !isLoop);
  els.edgeLoopSideTabs.querySelectorAll('[data-loop-side]').forEach((btn) => {
    btn.classList.toggle('active', btn.dataset.loopSide === effectiveLoopSide);
  });

  els.btnEdgeAbove.className = pinnedAbove ? 'btn btn-primary btn-xs' : 'btn btn-ghost btn-xs';
  els.btnEdgeBend.className = `${isBendEditing ? 'btn btn-primary btn-xs' : 'btn btn-ghost btn-xs'}${hasBend ? ' has-bend' : ''}`;
  els.btnEdgeBend.setAttribute('aria-pressed', String(isBendEditing));
  els.btnEdgeReset.disabled = !hasBend;

  els.edgeColorSwatches.innerHTML = '';
  for (const sw of EDGE_COLOR_PALETTE) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `color-swatch${(ed.color || '') === sw.id ? ' active' : ''}`;
    btn.style.background = sw.swatch;
    btn.title = sw.label;
    btn.addEventListener('click', () => {
      store.updateEdge(ed.id, { color: sw.id || null });
      renderEdgeCustomizer();
      renderEdges();
    });
    els.edgeColorSwatches.appendChild(btn);
  }
  positionEdgeCustomizer();
}

function openEdgeLabelDialog(edgeId) {
  const ed = store.getEdge(edgeId);
  if (!ed) return;
  openDialog({
    title: 'Customize Wire Label',
    confirmLabel: 'Save Label',
    bodyHtml: `<div><label class="field-label" style="display:block;margin-bottom:5px;">Label Text (leave blank to clear)</label><input id="d-elabel" class="input" value="${escapeHtml(ed.label || '')}" placeholder="e.g. Next Iteration, Retry Path" /></div>`,
    onSubmit: (root) => {
      const val = root.querySelector('#d-elabel').value.trim();
      store.updateEdge(edgeId, { label: val || null });
      renderEdges();
      showToast(val ? `Wire labeled "${val}"` : 'Cleared wire label');
    }
  });
}

// =============================================================================
// 7b. Shared Quick Node Picker Popover (Wire '+' Insert & Port Actions)
// =============================================================================

function insertSchemaOnEdgeWithNudge(edgeId, schema, anchorPoint) {
  if (!schema || !store.workflow) return null;
  const inserted = store.insertNodeOnEdge(
    edgeId,
    schema,
    anchorPoint,
    {
      timeoutMs: state.settings.defaultNodeTimeoutMs,
      maxRetries: state.settings.defaultMaxRetries
    },
    {
      anchorPoint,
      measureFn: getNodeDimensions,
      autoNudge: true,
      snapToGrid: state.settings.snapToGrid
    }
  );
  if (inserted) {
    state.bendEditEdgeId = null;
    selectEdge(null);
    selectNode(inserted.id, true);
    renderCanvas();
    showToast(`Inserted "${schema.displayName}" onto wire`);
  }
  return inserted;
}

function isActiveCtxPort(nodeId, portId, dir) {
  const p = state.activeCtxPort;
  return Boolean(p && p.nodeId === nodeId && p.portId === portId && p.dir === dir);
}

function syncActiveCtxPortHighlight() {
  els.nodeLayer.querySelectorAll('.port-dot.is-ctx-target').forEach((d) => d.classList.remove('is-ctx-target'));
  const p = state.activeCtxPort;
  if (!p) return;
  const dot = els.nodeLayer.querySelector(
    `.port-dot[data-node="${cssEscape(p.nodeId)}"][data-port="${cssEscape(p.portId)}"][data-dir="${cssEscape(p.dir)}"]`
  );
  if (dot) dot.classList.add('is-ctx-target');
}

function setActiveCtxPort(source) {
  state.activeCtxPort = source ? { nodeId: source.nodeId, portId: source.portId, dir: source.dir } : null;
  syncActiveCtxPortHighlight();
}

function clearActiveCtxPortIfIdle() {
  const menuOpen = !els.contextMenu.classList.contains('hidden');
  const pickerOpen = Boolean(state.quickPicker) && !els.quickNodePicker.classList.contains('hidden');
  if (!menuOpen && !pickerOpen && state.activeCtxPort) {
    setActiveCtxPort(null);
  }
}

function formatPortLabelForUi(node, portId, dir) {
  const schema = node && state.schemaById.get(node.type);
  if (schema) {
    const list = dir === 'in' ? (schema.execInputs || []) : (schema.execOutputs || []);
    const found = list.find((p) => p && p.id === portId);
    if (found && found.label) return found.label;
  }
  const map = {
    'exec.in': 'In',
    'exec.out': 'Out',
    'exec.true': 'True',
    'exec.false': 'False',
    'exec.body': 'Body',
    'exec.done': 'Done',
    'exec.error': 'OnError'
  };
  return map[portId] || (portId.startsWith('exec.') ? portId.slice(5) : portId);
}

function closeQuickNodePicker({ preserveCtxPort = false } = {}) {
  if (!state.quickPicker && els.quickNodePicker.classList.contains('hidden')) {
    if (!preserveCtxPort) clearActiveCtxPortIfIdle();
    return;
  }
  const hadEdge = Boolean(state.quickPicker && state.quickPicker.edgeId);
  state.quickPicker = null;
  els.quickNodePicker.classList.add('hidden');
  els.quickPickerList.innerHTML = '';
  els.quickPickerFooter.textContent = '';
  els.quickPickerFooter.classList.add('hidden');
  if (!preserveCtxPort) clearActiveCtxPortIfIdle();
  if (hadEdge && state.activeView === 'editor') renderEdges();
}

function setQuickPickerActiveIndex(nextIndex) {
  const qp = state.quickPicker;
  if (!qp || qp.flatItems.length === 0) return;
  const len = qp.flatItems.length;
  qp.activeIndex = ((nextIndex % len) + len) % len;
  const rows = els.quickPickerList.querySelectorAll('.quick-picker-row');
  rows.forEach((row, i) => {
    const active = i === qp.activeIndex;
    row.classList.toggle('is-active', active);
    row.setAttribute('aria-selected', String(active));
    if (active) row.scrollIntoView({ block: 'nearest' });
  });
}

function selectQuickPickerEntry(entry) {
  const cb = state.quickPicker && state.quickPicker.onSelect;
  closeQuickNodePicker();
  if (!entry || !cb) return;
  if (entry.kind === 'target') cb(entry.target);
  else cb(entry.schema, entry.item);
}

function renderQuickNodePickerList() {
  const qp = state.quickPicker;
  if (!qp) return;
  const search = els.quickPickerSearch.value;
  els.quickPickerList.innerHTML = '';
  qp.flatItems = [];

  if (qp.mode === 'targets') {
    const q = String(search || '').trim().toLowerCase();
    const groups = (qp.targetResult && qp.targetResult.groups) || [];
    let rowIdx = 0;

    for (const grp of groups) {
      const matched = grp.items.filter((t) => {
        if (!q) return true;
        const hay = `${t.nodeLabel} ${t.nodeId} ${t.nodeType} ${t.portLabel} ${t.portId} ${grp.title}`.toLowerCase();
        return hay.includes(q);
      });
      if (matched.length === 0) continue;

      const catEl = document.createElement('div');
      catEl.className = 'quick-picker-cat';
      catEl.textContent = grp.title;
      els.quickPickerList.appendChild(catEl);

      for (const target of matched) {
        const myIndex = rowIdx++;
        const entry = { kind: 'target', target };
        qp.flatItems.push(entry);

        const schema = state.schemaById.get(target.nodeType);
        const dotColor = schema ? (schema.accentColor || '#6366f1') : '#f59e0b';
        const badges = [];
        if (qp.portSource && qp.portSource.dir === 'in') {
          badges.push(`<span class="quick-picker-port-pill">${escapeHtml(target.portLabel)}</span>`);
        }
        if (target.wouldCreateCycle) {
          badges.push('<span class="quick-picker-badge is-loop">Loop back</span>');
        }
        if (target.isCurrentTarget) {
          badges.push('<span class="quick-picker-badge is-current">Connected</span>');
        } else if (qp.portSource && qp.portSource.dir === 'in' && target.existingTargetLabel) {
          badges.push(`<span class="quick-picker-badge is-rewire">Rewires from ${escapeHtml(target.existingTargetLabel)}</span>`);
        }

        const row = document.createElement('button');
        row.type = 'button';
        row.className = `quick-picker-row${myIndex === 0 ? ' is-active' : ''}`;
        row.setAttribute('role', 'option');
        row.setAttribute('aria-selected', String(myIndex === 0));
        row.dataset.pickerIdx = String(myIndex);
        row.innerHTML = `
          <span class="quick-picker-dot" style="background:${escapeHtml(dotColor)};"></span>
          <span class="quick-picker-main">
            <span class="quick-picker-top">
              <span class="quick-picker-name">${escapeHtml(target.nodeLabel)}</span>
              ${badges.length > 0 ? `<span class="quick-picker-badges">${badges.join('')}</span>` : ''}
            </span>
            <span class="quick-picker-desc mono">${escapeHtml(target.nodeId)} · ${escapeHtml(target.nodeType)}</span>
          </span>
        `;
        row.addEventListener('mouseenter', () => {
          if (state.quickPicker) setQuickPickerActiveIndex(myIndex);
        });
        row.addEventListener('click', (e) => {
          e.stopPropagation();
          selectQuickPickerEntry(entry);
        });
        els.quickPickerList.appendChild(row);
      }
    }

    if (rowIdx === 0) {
      els.quickPickerList.innerHTML = '<div class="quick-picker-empty">No connectable target nodes found.</div>';
    }
    qp.activeIndex = 0;
    return;
  }

  const catalog = groupNodeCatalog(state.schemas, {
    search,
    includeStart: false,
    inlineInsertOnly: Boolean(qp.inlineInsertOnly),
    filter: qp.filter || null
  });

  if (catalog.groups.length === 0) {
    els.quickPickerList.innerHTML = '<div class="quick-picker-empty">No matching nodes available.</div>';
    qp.activeIndex = 0;
    return;
  }

  let rowIdx = 0;
  for (const grp of catalog.groups) {
    const catEl = document.createElement('div');
    catEl.className = 'quick-picker-cat';
    catEl.textContent = grp.name;
    els.quickPickerList.appendChild(catEl);

    for (const item of grp.items) {
      const schema = state.schemaById.get(item.typeId);
      if (!schema) continue;
      const myIndex = rowIdx++;
      const entry = { kind: 'catalog', item, schema };
      qp.flatItems.push(entry);

      const normalOutputs = (item.execOutputs || []).filter((p) => p && p.id !== 'exec.error');
      const portsHtml = normalOutputs.length > 1
        ? `<span class="quick-picker-ports">${normalOutputs.map((p) => `<span class="quick-picker-port-pill">${escapeHtml(p.label)}</span>`).join('')}</span>`
        : '';

      const row = document.createElement('button');
      row.type = 'button';
      row.className = `quick-picker-row${myIndex === 0 ? ' is-active' : ''}`;
      row.setAttribute('role', 'option');
      row.setAttribute('aria-selected', String(myIndex === 0));
      row.dataset.pickerIdx = String(myIndex);
      row.innerHTML = `
        <span class="quick-picker-dot" style="background:${escapeHtml(item.accentColor || grp.accent || '#6366f1')};"></span>
        <span class="quick-picker-main">
          <span class="quick-picker-top">
            <span class="quick-picker-name">${escapeHtml(tNode(item.typeId, item.displayName))}</span>
            ${portsHtml}
          </span>
          <span class="quick-picker-desc">${escapeHtml(item.shortDesc || item.typeId)}</span>
        </span>
      `;
      row.addEventListener('mouseenter', () => {
        if (state.quickPicker) setQuickPickerActiveIndex(myIndex);
      });
      row.addEventListener('click', (e) => {
        e.stopPropagation();
        selectQuickPickerEntry(entry);
      });
      els.quickPickerList.appendChild(row);
    }
  }

  qp.activeIndex = 0;
}

function openQuickNodePicker({
  clientX,
  clientY,
  title = 'Insert Node',
  placeholder = 'Search nodes...',
  mode = 'catalog',
  inlineInsertOnly = false,
  filter = null,
  edgeId = null,
  portSource = null,
  targetResult = null,
  footerText = '',
  onSelect
}) {
  closeContextMenu({ preserveCtxPort: Boolean(portSource) });
  closeAlignMenu();
  els.wfMenu.classList.add('hidden');

  if (portSource) setActiveCtxPort(portSource);
  else setActiveCtxPort(null);

  state.quickPicker = {
    mode,
    title,
    inlineInsertOnly,
    filter,
    edgeId,
    portSource,
    targetResult,
    onSelect,
    activeIndex: 0,
    flatItems: []
  };

  els.quickPickerTitle.textContent = title;
  els.quickPickerSearch.placeholder = placeholder;
  els.quickPickerSearch.value = '';
  if (footerText) {
    els.quickPickerFooter.textContent = footerText;
    els.quickPickerFooter.classList.remove('hidden');
  } else {
    els.quickPickerFooter.textContent = '';
    els.quickPickerFooter.classList.add('hidden');
  }

  renderQuickNodePickerList();
  els.quickNodePicker.classList.remove('hidden');

  const rect = els.quickNodePicker.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const left = Math.max(10, Math.min(clientX - rect.width / 2, vw - rect.width - 10));
  const top = Math.max(10, Math.min(clientY, vh - rect.height - 10));
  els.quickNodePicker.style.left = `${Math.round(left)}px`;
  els.quickNodePicker.style.top = `${Math.round(top)}px`;

  if (edgeId) renderEdges();
  els.quickPickerSearch.focus();
}

function openWireInsertPicker(edgeId, clientX, clientY, anchorPoint) {
  openQuickNodePicker({
    clientX,
    clientY,
    title: 'Insert on wire',
    inlineInsertOnly: true,
    edgeId,
    onSelect: (schema) => {
      insertSchemaOnEdgeWithNudge(edgeId, schema, anchorPoint);
    }
  });
}

function openPortConnectTargetPicker(source, clientX, clientY) {
  if (!store.workflow) return;
  const srcNode = store.getNode(source.nodeId);
  if (!srcNode) return;
  const srcSchema = state.schemaById.get(srcNode.type);
  const srcLabel = srcNode.label || (srcSchema ? srcSchema.displayName : srcNode.type);
  const portLabel = formatPortLabelForUi(srcNode, source.portId, source.dir);
  const targetResult = getConnectableTargets(store.workflow, source, state.schemaById);
  const footerText = source.dir === 'out' && targetResult.existingOutEdge
    ? `Replaces existing wire to ${targetResult.existingOutTargetLabel || targetResult.existingOutEdge.toNode}`
    : '';

  openQuickNodePicker({
    clientX,
    clientY,
    mode: 'targets',
    title: source.dir === 'out'
      ? `Connect ${srcLabel} · ${portLabel} →`
      : `Connect → ${srcLabel} · ${portLabel}`,
    placeholder: 'Search target nodes or ports...',
    portSource: source,
    targetResult,
    footerText,
    onSelect: (target) => {
      if (!target) return;
      if (target.isCurrentTarget) {
        showToast(`Already connected to "${target.nodeLabel}"`);
        return;
      }
      const connected = source.dir === 'out'
        ? store.connect(source.nodeId, source.portId, target.nodeId, target.portId)
        : store.connect(target.nodeId, target.portId, source.nodeId, source.portId);
      if (connected) {
        renderCanvas();
        showToast(
          source.dir === 'out'
            ? `Connected ${srcLabel} → ${target.nodeLabel}`
            : `Connected ${target.nodeLabel} (${target.portLabel}) → ${srcLabel}`
        );
      }
    }
  });
}

function openPortAddNodePicker(source, clientX, clientY) {
  if (!store.workflow) return;
  const srcNode = store.getNode(source.nodeId);
  if (!srcNode) return;
  const srcSchema = state.schemaById.get(srcNode.type);
  const srcLabel = srcNode.label || (srcSchema ? srcSchema.displayName : srcNode.type);
  const portLabel = formatPortLabelForUi(srcNode, source.portId, source.dir);
  const existingOutEdge = source.dir === 'out'
    ? store.workflow.edges.find((e) => e.fromNode === source.nodeId && e.fromPort === source.portId)
    : null;
  const oldTargetNode = existingOutEdge && store.getNode(existingOutEdge.toNode);
  const oldTargetLabel = oldTargetNode
    ? (oldTargetNode.label || (state.schemaById.get(oldTargetNode.type)?.displayName) || oldTargetNode.type)
    : (existingOutEdge ? existingOutEdge.toNode : '');

  const filterFn = source.dir === 'out'
    ? (item) => item.typeId !== 'core.start' && Array.isArray(item.execInputs) && item.execInputs.length > 0
    : (item) => item.typeId !== 'core.start' && Array.isArray(item.execOutputs) && item.execOutputs.some((p) => p && p.id !== 'exec.error');

  openQuickNodePicker({
    clientX,
    clientY,
    mode: 'catalog',
    title: source.dir === 'out'
      ? `Add & connect from ${srcLabel} · ${portLabel}`
      : `Add & connect into ${srcLabel} · ${portLabel}`,
    placeholder: 'Search nodes to add...',
    filter: filterFn,
    portSource: source,
    footerText: existingOutEdge ? `Replaces existing wire to ${oldTargetLabel}` : '',
    onSelect: (schema) => {
      const created = store.addAndConnectNode(source, schema, {
        measureFn: getNodeDimensions,
        snapToGrid: state.settings.snapToGrid,
        timeoutMs: state.settings.defaultNodeTimeoutMs,
        maxRetries: state.settings.defaultMaxRetries
      });
      if (created) {
        selectEdge(null);
        selectNode(created.node.id, true);
        renderCanvas();
        showToast(`Added & connected "${schema.displayName}"`);
      }
    }
  });
}

// =============================================================================
// 8. Custom Right-Click Context Menus
// =============================================================================

function closeContextMenu({ preserveCtxPort = false } = {}) {
  els.contextMenu.classList.add('hidden');
  els.contextMenu.innerHTML = '';
  if (!preserveCtxPort) clearActiveCtxPortIfIdle();
}

function showContextMenuAt(clientX, clientY, buildFn, { preserveCtxPort = false } = {}) {
  els.wfMenu.classList.add('hidden');
  closeAlignMenu();
  closeQuickNodePicker({ preserveCtxPort });
  if (!preserveCtxPort) setActiveCtxPort(null);
  els.contextMenu.innerHTML = '';
  buildFn(els.contextMenu);
  els.contextMenu.classList.remove('hidden');

  const rect = els.contextMenu.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const left = Math.max(8, Math.min(clientX, vw - rect.width - 10));
  const top = Math.max(8, Math.min(clientY, vh - rect.height - 10));
  els.contextMenu.style.left = `${left}px`;
  els.contextMenu.style.top = `${top}px`;
}

function openPortContextMenu(clientX, clientY, source) {
  const wf = store.workflow;
  if (!wf || !source) return;
  const node = store.getNode(source.nodeId);
  if (!node) return;

  const schema = state.schemaById.get(node.type);
  const nodeLabel = node.label || (schema ? schema.displayName : node.type);
  const portLabel = formatPortLabelForUi(node, source.portId, source.dir);
  const badgeClass = source.dir === 'out' ? portClass(source.portId) : '';

  setActiveCtxPort(source);

  const getLabelForNode = (id) => {
    const n = store.getNode(id);
    if (!n) return id;
    const s = state.schemaById.get(n.type);
    return n.label || (s ? s.displayName : n.type);
  };

  showContextMenuAt(clientX, clientY, (menu) => {
    const h = document.createElement('div');
    h.className = 'ctx-header';
    h.innerHTML = `<span>${escapeHtml(nodeLabel)}</span><span class="ctx-port-badge ${escapeHtml(badgeClass)}">${escapeHtml(portLabel)}</span>`;
    menu.appendChild(h);

    addCtxItem(menu, 'Connect to existing node…', () => {
      openPortConnectTargetPicker(source, clientX, clientY);
    });
    addCtxItem(menu, 'Add & connect new node…', () => {
      openPortAddNodePicker(source, clientX, clientY);
    });

    addCtxSep(menu);
    if (source.dir === 'out') {
      const outEdge = wf.edges.find((e) => e.fromNode === source.nodeId && e.fromPort === source.portId);
      if (outEdge) {
        const toLabel = getLabelForNode(outEdge.toNode);
        addCtxItem(menu, `Jump to "${toLabel}"`, () => focusNode(outEdge.toNode));
        addCtxItem(menu, `Disconnect wire to "${toLabel}"`, () => {
          if (store.disconnectPort(source.nodeId, source.portId, 'out') > 0) {
            if (state.selectedEdgeId === outEdge.id) selectEdge(null);
            renderCanvas();
            showToast(`Disconnected wire to "${toLabel}"`);
          }
        }, { danger: true });
      } else {
        addCtxItem(menu, 'No wires connected', null, { disabled: true });
      }
    } else {
      const inEdges = wf.edges.filter((e) => e.toNode === source.nodeId && e.toPort === source.portId);
      if (inEdges.length === 0) {
        addCtxItem(menu, 'No wires connected', null, { disabled: true });
      } else {
        if (inEdges.length === 1) {
          const fromLabel = getLabelForNode(inEdges[0].fromNode);
          addCtxItem(menu, `Jump to "${fromLabel}"`, () => focusNode(inEdges[0].fromNode));
        }
        if (inEdges.length <= 4) {
          for (const ed of inEdges) {
            const fromNode = store.getNode(ed.fromNode);
            const fromLabel = getLabelForNode(ed.fromNode);
            const fromPortLabel = formatPortLabelForUi(fromNode, ed.fromPort, 'out');
            addCtxItem(menu, `Disconnect from "${fromLabel}" (${fromPortLabel})`, () => {
              if (store.deleteEdge(ed.id)) {
                if (state.selectedEdgeId === ed.id) selectEdge(null);
                renderCanvas();
                showToast(`Disconnected wire from "${fromLabel}"`);
              }
            }, { danger: true });
          }
        }
        if (inEdges.length > 1) {
          addCtxItem(menu, `Disconnect all incoming (${inEdges.length})`, () => {
            const removed = store.disconnectPort(source.nodeId, source.portId, 'in');
            if (removed > 0) {
              if (state.selectedEdgeId && !store.getEdge(state.selectedEdgeId)) selectEdge(null);
              renderCanvas();
              showToast(`Disconnected ${removed} incoming wires`);
            }
          }, { danger: true });
        }
      }
    }
  }, { preserveCtxPort: true });
}

function addCtxHeader(menu, text, sub = '') {
  const h = document.createElement('div');
  h.className = 'ctx-header';
  h.innerHTML = `<span>${escapeHtml(text)}</span>${sub ? `<span class="mono">${escapeHtml(sub)}</span>` : ''}`;
  menu.appendChild(h);
}

function addCtxSep(menu) {
  const s = document.createElement('div');
  s.className = 'dropdown-sep';
  menu.appendChild(s);
}

function addCtxItem(menu, label, onClick, { shortcut = '', checked = null, danger = false, disabled = false } = {}) {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = `ctx-item${danger ? ' danger' : ''}`;
  btn.disabled = disabled;
  const checkHtml = checked !== null ? `<span class="ctx-check">${checked ? '✓' : ''}</span>` : '';
  btn.innerHTML = `<span class="ctx-item-left">${checkHtml}<span>${escapeHtml(label)}</span></span>${shortcut ? `<span class="kbd-hint">${escapeHtml(shortcut)}</span>` : ''}`;
  btn.addEventListener('click', (e) => {
    e.stopPropagation();
    closeContextMenu();
    if (!disabled && onClick) onClick(e);
  });
  menu.appendChild(btn);
}

function openCanvasContextMenu(clientX, clientY, canvasPos) {
  const clipCount = state.clipboard && Array.isArray(state.clipboard.nodes) ? state.clipboard.nodes.length : 0;
  const pasteLabel = clipCount > 1 ? `Paste ${clipCount} Nodes Here` : 'Paste Node Here';

  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, 'Add Node Here');
    const quickGrid = document.createElement('div');
    quickGrid.className = 'ctx-sub-grid';
    const quickIds = ['game.interactNpc', 'game.selectMenu', 'game.handOverItem', 'game.completeTurnIn', 'game.closeAddons', 'core.while', 'core.if', 'core.delay'];
    for (const tid of quickIds) {
      const schema = state.schemaById.get(tid);
      if (!schema) continue;
      const b = document.createElement('button');
      b.type = 'button';
      b.className = 'ctx-chip-btn';
      b.textContent = `+ ${schema.displayName}`;
      b.addEventListener('click', (e) => {
        e.stopPropagation();
        closeContextMenu();
        addNodeCentered(schema, { x: canvasPos.x - 142, y: canvasPos.y - 40 });
      });
      quickGrid.appendChild(b);
    }
    menu.appendChild(quickGrid);
    addCtxItem(menu, 'Browse All Nodes…', () => openLeftDock('nodes'));
    addCtxItem(menu, 'Add Sticky Note Here', () => addAnnotationAt('note', { x: canvasPos.x - 120, y: canvasPos.y - 70 }));
    addCtxItem(menu, 'Add Group Frame Here', () => addAnnotationAt('frame', { x: canvasPos.x - 230, y: canvasPos.y - 140 }));

    addCtxSep(menu);
    addCtxItem(menu, pasteLabel, () => pasteClipboardNodes(canvasPos), { shortcut: 'Ctrl+V', disabled: clipCount === 0 });
    addCtxItem(menu, 'Select All Nodes', () => selectAllNodes(), { shortcut: 'Ctrl+A', disabled: !store.workflow || store.workflow.nodes.length === 0 });
    addCtxItem(menu, 'Undo', () => els.btnUndo.click(), { shortcut: 'Ctrl+Z', disabled: !store.canUndo });
    addCtxItem(menu, 'Redo', () => els.btnRedo.click(), { shortcut: 'Ctrl+Y', disabled: !store.canRedo });

    addCtxSep(menu);
    addCtxItem(menu, 'Tidy Layout (No Overlap)', () => autoLayout());
    addCtxItem(menu, 'Fit Graph to View', () => fitView());
    addCtxItem(menu, 'Reset Zoom (100%)', () => { state.zoom = 1; applyStageTransform(); });

    addCtxSep(menu);
    addCtxItem(menu, 'Inspect Game State', () => openLeftDock('game'));
    addCtxItem(menu, 'Toggle Left Console', () => toggleConsoleDrawer());
  });
}

function openMultiSelectionContextMenu(clientX, clientY) {
  const wf = store.workflow;
  if (!wf || state.selectedNodeIds.size < 2) return;
  const count = state.selectedNodeIds.size;
  const hasNonStart = Array.from(state.selectedNodeIds).some((id) => {
    const n = store.getNode(id);
    return n && n.type !== 'core.start';
  });
  const hasExternalEdges = wf.edges.some((e) => state.selectedNodeIds.has(e.fromNode) !== state.selectedNodeIds.has(e.toNode));
  const hasAnyEdges = wf.edges.some((e) => state.selectedNodeIds.has(e.fromNode) || state.selectedNodeIds.has(e.toNode));
  const muteTarget = computeToggleMuteTarget(wf, state.selectedNodeIds);
  const extractCheck = canOfferExtractSubWorkflow(wf, state.selectedNodeIds);

  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, `${count} Nodes Selected`);
    addCtxItem(menu, `Copy ${count} Nodes`, () => copySelectedNodes(), { shortcut: 'Ctrl+C', disabled: !hasNonStart });
    addCtxItem(menu, `Duplicate ${count} Nodes`, () => duplicateSelectedNodes(), { shortcut: 'Ctrl+D', disabled: !hasNonStart });
    addCtxItem(menu, `${muteTarget.nextDisabled ? 'Mute' : 'Unmute'} ${muteTarget.eligibleIds.length} Node${muteTarget.eligibleIds.length === 1 ? '' : 's'}`, () => toggleMuteSelectedNodes(state.selectedNodeIds), { shortcut: 'D', disabled: muteTarget.eligibleIds.length === 0 });
    addCtxItem(menu, 'Extract Sub-workflow…', () => openExtractSubWorkflowModal(extractCheck.nodeIds), { disabled: !extractCheck.ok });

    addCtxSep(menu);
    addCtxItem(menu, 'Align Left', () => alignSelectedNodes('left'));
    addCtxItem(menu, 'Align Center X', () => alignSelectedNodes('centerX'));
    addCtxItem(menu, 'Align Top', () => alignSelectedNodes('top'));
    addCtxItem(menu, 'Align Middle Y', () => alignSelectedNodes('centerY'));
    if (count >= 3) {
      addCtxItem(menu, 'Distribute Horizontally', () => alignSelectedNodes('distributeH'));
      addCtxItem(menu, 'Distribute Vertically', () => alignSelectedNodes('distributeV'));
    }
    addCtxItem(menu, 'Tidy Selection', () => tidySelectedNodes());

    addCtxSep(menu);
    addCtxItem(menu, 'Disconnect External Wires', () => disconnectSelectedNodes(state.selectedNodeIds, { externalOnly: true }), { disabled: !hasExternalEdges });
    addCtxItem(menu, 'Disconnect All Wires', () => disconnectSelectedNodes(state.selectedNodeIds, { externalOnly: false }), { disabled: !hasAnyEdges });
    addCtxItem(menu, 'Clear Selection', () => setSelectedNodes([], { openDrawer: false }), { shortcut: 'Esc' });

    addCtxSep(menu);
    addCtxItem(menu, `Delete ${count} Nodes`, () => deleteSelectedNodes(), { shortcut: 'Del', danger: true, disabled: !hasNonStart });
  });
}

function openNodeContextMenu(clientX, clientY, nodeId) {
  const node = store.getNode(nodeId);
  if (!node) return;
  const schema = state.schemaById.get(node.type);
  const isStart = node.type === 'core.start';
  const hasEdges = store.workflow.edges.some((e) => e.fromNode === nodeId || e.toNode === nodeId);

  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, node.label || (schema ? schema.displayName : node.type), node.id);
    addCtxItem(menu, 'Edit Settings (Right Panel)', () => selectNode(nodeId, true));
    addCtxItem(menu, state.inlineEditNodeId === nodeId ? 'Close Inline Quick Edit' : 'Quick Edit Inline', () => {
      state.inlineEditNodeId = state.inlineEditNodeId === nodeId ? null : nodeId;
      selectNode(nodeId, true);
      renderCanvas();
    });
    addCtxItem(menu, 'Open 3-Column Studio', () => { selectNode(nodeId, true); openStudioModal(nodeId); }, { shortcut: 'DblClick' });
    addCtxItem(menu, 'Node Details & Reference', () => openNodeDetailDrawer(node.type), { disabled: !schema });

    addCtxSep(menu);
    addCtxItem(menu, 'Test This Node', () => testSingleNode(node));
    addCtxItem(menu, 'Run From Here', () => startRun({ startFromNodeId: nodeId }));
    addCtxItem(menu, 'Dry Run From Here', () => startRun({ dryRun: true, startFromNodeId: nodeId }));
    addCtxItem(menu, node.disabled ? 'Unmute Node' : 'Mute Node', () => toggleMuteSelectedNodes([nodeId], !node.disabled), { shortcut: 'D', checked: Boolean(node.disabled), disabled: isStart });
    addCtxItem(menu, 'Breakpoint', () => toggleBreakpoint(nodeId), { checked: hasNodeBreakpoint(nodeId) });

    addCtxSep(menu);
    addCtxItem(menu, 'Copy Node', () => copySelectedNodes([nodeId]), { shortcut: 'Ctrl+C', disabled: isStart });
    addCtxItem(menu, 'Duplicate Node', () => duplicateSelectedNodes([nodeId]), { shortcut: 'Ctrl+D', disabled: isStart });
    addCtxItem(menu, 'Disconnect All Wires', () => disconnectSelectedNodes([nodeId]), { disabled: !hasEdges });

    addCtxSep(menu);
    addCtxItem(menu, 'Delete Node', () => deleteSelectedNodes([nodeId]), { shortcut: 'Del', danger: true, disabled: isStart });
  });
}

function openEdgeContextMenu(clientX, clientY, edgeId, canvasPos) {
  const ed = store.getEdge(edgeId);
  if (!ed) return;
  const backEdgeIds = computeBackEdgeIds(store.workflow);
  const isLoop = backEdgeIds.has(ed.id);
  const effectiveStyle = (ed.routing && ed.routing !== 'auto') ? ed.routing : state.settings.defaultEdgeStyle;
  const pinnedAbove = isEdgePinnedAbove(ed, isLoop, state.settings.floatLoopEdgesAboveNodes);

  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, isLoop ? 'Loop Wire Options' : 'Wire Options', ed.id);
    addCtxItem(menu, 'Customize Wire Bar', () => selectEdge(edgeId));
    addCtxItem(menu, 'Set Wire Label…', () => openEdgeLabelDialog(edgeId));

    addCtxSep(menu);
    addCtxHeader(menu, 'Insert Node on Wire');
    const insGrid = document.createElement('div');
    insGrid.className = 'ctx-sub-grid';
    for (const tid of ['core.delay', 'core.log', 'core.waitUntil', 'core.if']) {
      const schema = state.schemaById.get(tid);
      if (!schema) continue;
      const bBtn = document.createElement('button');
      bBtn.type = 'button';
      bBtn.className = 'ctx-chip-btn';
      bBtn.textContent = `+ ${schema.displayName}`;
      bBtn.addEventListener('click', (e) => {
        e.stopPropagation();
        closeContextMenu();
        insertSchemaOnEdgeWithNudge(edgeId, schema, canvasPos);
      });
      insGrid.appendChild(bBtn);
    }
    menu.appendChild(insGrid);
    addCtxItem(menu, 'Insert Any Node…', () => openWireInsertPicker(edgeId, clientX, clientY, canvasPos));

    addCtxSep(menu);
    addCtxItem(menu, 'Style: Smooth Bezier', () => { store.updateEdge(edgeId, { routing: 'bezier' }); renderEdgeCustomizer(); renderEdges(); }, { checked: effectiveStyle === 'bezier' });
    addCtxItem(menu, 'Style: Rounded Step', () => { store.updateEdge(edgeId, { routing: 'step' }); renderEdgeCustomizer(); renderEdges(); }, { checked: effectiveStyle === 'step' });
    addCtxItem(menu, 'Style: Straight', () => { store.updateEdge(edgeId, { routing: 'straight' }); renderEdgeCustomizer(); renderEdges(); }, { checked: effectiveStyle === 'straight' });

    addCtxSep(menu);
    addCtxItem(menu, 'Render Wire Above Nodes', () => {
      store.updateEdge(edgeId, { aboveNodes: !pinnedAbove });
      renderEdgeCustomizer();
      renderEdges();
    }, { checked: pinnedAbove });
    if (isLoop) {
      addCtxItem(menu, 'Route Loop Over Top', () => { store.updateEdge(edgeId, { loopSide: 'top', bend: null }); renderEdgeCustomizer(); renderEdges(); }, { checked: ed.loopSide !== 'bottom' });
      addCtxItem(menu, 'Route Loop Under Bottom', () => { store.updateEdge(edgeId, { loopSide: 'bottom', bend: null }); renderEdgeCustomizer(); renderEdges(); }, { checked: ed.loopSide === 'bottom' });
    }
    addCtxItem(menu, 'Adjust Wire Bend', () => toggleEdgeBendEdit(edgeId), { checked: state.bendEditEdgeId === edgeId });
    addCtxItem(menu, 'Reset Custom Bend', () => { store.updateEdge(edgeId, { bend: null }); renderEdgeCustomizer(); renderEdges(); }, { disabled: !ed.bend });

    addCtxSep(menu);
    addCtxItem(menu, 'Disconnect Wire', () => {
      if (store.deleteEdge(edgeId)) { selectEdge(null); renderCanvas(); showToast('Disconnected wire'); }
    }, { shortcut: 'Del', danger: true });
  });
}

function openDashboardContextMenu(clientX, clientY) {
  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, 'Workflows Workspace');
    addCtxItem(menu, '+ New Workflow', () => openNewWorkflowDialog());
    addCtxItem(menu, 'Import Workflow JSON…', () => openImportDialog());
    addCtxSep(menu);
    addCtxItem(menu, 'Browse Nodes Catalog', () => showView('nodes'));
    addCtxItem(menu, 'Open Canvas Editor', () => showView('editor', state.activeWorkflowId));
    addCtxItem(menu, 'Plugin & Studio Settings', () => openSettingsModal());
    addCtxItem(menu, state.settings.theme === 'light' ? 'Switch to Dark Mode' : 'Switch to Light Mode', () => toggleThemeAndSync());
  });
}

function openNodesCatalogContextMenu(clientX, clientY) {
  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, 'Nodes Catalog');
    addCtxItem(menu, 'Expressions Reference', () => openExprRefDrawer());
    addCtxItem(menu, els.btnNodesToggleAll.textContent || 'Collapse All', () => els.btnNodesToggleAll.click(), { disabled: els.btnNodesToggleAll.disabled });
    addCtxSep(menu);
    addCtxItem(menu, 'Workflows Dashboard', () => showView('dashboard'));
    addCtxItem(menu, 'Open Canvas Editor', () => showView('editor', state.activeWorkflowId));
    addCtxItem(menu, 'Plugin & Studio Settings', () => openSettingsModal());
    addCtxItem(menu, state.settings.theme === 'light' ? 'Switch to Dark Mode' : 'Switch to Light Mode', () => toggleThemeAndSync());
  });
}

function openWorkflowRowContextMenu(clientX, clientY, wf) {
  showContextMenuAt(clientX, clientY, (menu) => {
    addCtxHeader(menu, wf.name, String(wf.healthStatus || 'valid').toUpperCase());
    addCtxItem(menu, 'Open in Editor', () => showView('editor', wf.id));
    addCtxItem(menu, 'Run Workflow', () => showView('editor', wf.id, true), { disabled: !wf.canRun });
    addCtxSep(menu);
    addCtxItem(menu, t('share.copyShareCode', null, 'Copy Share Code (AF1)'), () => copyWorkflowShareCode(wf.id));
    addCtxItem(menu, t('share.copyBundleCode', null, 'Copy Bundle (AF1B)'), () => copyWorkflowBundleCode(wf.id));
    addCtxItem(menu, 'Duplicate', () => duplicateWorkflowById(wf.id));
    addCtxItem(menu, 'Export JSON', () => exportWorkflowById(wf.id));
    addCtxItem(menu, 'Copy JSON', () => copyWorkflowJsonById(wf.id));
    addCtxSep(menu);
    addCtxItem(menu, 'Delete Workflow', (e) => requestDeleteWorkflow(wf, e), { shortcut: 'Ctrl+Click', danger: true });
  });
}

// =============================================================================
// 9. Right Inspector Drawer & 3-Column Node Studio Modal
// =============================================================================

function syncSelectionVisuals() {
  els.nodeLayer.querySelectorAll('.node-card').forEach((c) => {
    c.classList.toggle('selected', state.selectedNodeIds.has(c.dataset.nodeId));
  });
  const multi = state.selectedNodeIds.size > 1;
  document.querySelectorAll('.edge-group[data-edge-id]').forEach((g) => {
    const inSel = multi && state.selectedNodeIds.has(g.dataset.fromNode) && state.selectedNodeIds.has(g.dataset.toNode);
    g.classList.toggle('is-in-selection', inSel);
  });
}

function pruneInvalidSelection() {
  for (const id of Array.from(state.selectedNodeIds)) {
    if (!store.getNode(id)) state.selectedNodeIds.delete(id);
  }
}

function setSelectedNodes(nodeIds, { openDrawer = false } = {}) {
  const next = new Set();
  if (store.workflow && nodeIds) {
    for (const id of nodeIds) {
      if (typeof id === 'string' && store.getNode(id)) next.add(id);
    }
  }
  state.selectedNodeIds = next;
  if (next.size > 0 && state.selectedEdgeId) {
    state.selectedEdgeId = null;
    els.edgeCustomizer.classList.add('hidden');
  }
  syncSelectionVisuals();

  if (next.size === 1 && openDrawer) {
    els.inspectorDrawer.classList.remove('closed');
    renderInspector();
  } else {
    els.inspectorDrawer.classList.add('closed');
  }

  renderSelectionBar();
  positionEdgeCustomizer();
}

function selectNode(nodeId, openDrawer = true) {
  setSelectedNodes(nodeId ? [nodeId] : [], { openDrawer });
}

function toggleNodeSelection(nodeId) {
  const next = new Set(state.selectedNodeIds);
  if (next.has(nodeId)) next.delete(nodeId);
  else next.add(nodeId);
  setSelectedNodes(next, { openDrawer: next.size === 1 });
}

function selectAllNodes() {
  if (!store.workflow || store.workflow.nodes.length === 0) return;
  const ids = store.workflow.nodes.map((n) => n.id);
  setSelectedNodes(ids, { openDrawer: ids.length === 1 });
}

async function toggleBreakpoint(nodeId) {
  const wfId = (store.workflow && store.workflow.id) || '';
  const isRoot = !state.run || !state.run.workflowId || state.run.workflowId === wfId;
  const toggled = toggleScopedBreakpoint(state.breakpoints, wfId, nodeId, isRoot);
  state.breakpoints = new Set(toggled.breakpoints);
  updateNodeCardInPlace(nodeId);
  if (getSingleSelectedNodeId() === nodeId) {
    const bpInput = els.inspBody.querySelector('.f-node-bp');
    if (bpInput) bpInput.checked = toggled.enabled;
  }
  try {
    await rpc('debug.setBreakpoints', { nodeIds: toggled.breakpoints });
    showToast(toggled.enabled ? 'Breakpoint enabled' : 'Breakpoint removed');
  } catch (err) {
    addLocalLog('WARN', `Could not sync breakpoints: ${err.message}`);
  }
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

function insertIntoActiveInput(rawExpr) {
  if (state.activeInputEl && document.body.contains(state.activeInputEl.input)) {
    const { input, fieldType } = state.activeInputEl;
    const text = (fieldType === 'expression' || fieldType === 'code') ? rawExpr : `{{ ${rawExpr} }}`;
    const s = input.selectionStart ?? input.value.length;
    const ePos = input.selectionEnd ?? input.value.length;
    input.value = input.value.slice(0, s) + text + input.value.slice(ePos);
    input.dispatchEvent(new Event('input'));
    input.focus();
    showToast(`Inserted ${text}`);
  } else {
    showToast(`Focus any parameter field first to insert ${rawExpr}`);
  }
}

// =============================================================================
// 10. Plugin & Studio Settings Modal (Live-Synced via settings.* RPC)
// =============================================================================

async function openSettingsModal(tab = null) {
  if (state.connected) {
    const [liveSettings, extPayload] = await Promise.all([
      rpc('settings.get').catch(() => null),
      rpc('extensions.list').catch(() => null)
    ]);
    if (liveSettings) applyServerSettings(liveSettings);
    if (extPayload) applyExtensionsPayload(extPayload);
  }
  state.settingsDraft = { ...state.settings };
  if (tab) state.settingsTab = tab;
  renderSettingsModal();
  els.settingsBackdrop.classList.remove('hidden');
}

function renderSettingsModal() {
  const d = state.settingsDraft;
  document.querySelectorAll('[data-settings-tab]').forEach((btn) => {
    btn.classList.toggle('active', btn.dataset.settingsTab === state.settingsTab);
  });
  const c = els.settingsContent;
  c.innerHTML = '';

  if (state.settingsTab === 'safety') {
    c.innerHTML = `
      <div class="section-label">Global Safety Supervisor (Plugin Configuration)</div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Abort Workflow on Logout</span><span class="switch"><input id="set-logout" type="checkbox" ${d.abortOnLogout ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Immediately cancels active execution if the character logs out of FFXIV (<code>AbortOnLogout</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Pause Workflow on Death</span><span class="switch"><input id="set-death" type="checkbox" ${d.pauseOnDeath ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Pauses active execution if the player becomes unconscious (<code>PauseOnDeath</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Pause Workflow on Unexpected Zone Change</span><span class="switch"><input id="set-zone" type="checkbox" ${d.pauseOnZoneChange ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Halts execution when TerritoryType changes unexpectedly (<code>PauseOnZoneChange</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Pause Workflow on Cutscene</span><span class="switch"><input id="set-cutscene" type="checkbox" ${d.pauseOnCutscene ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Pauses execution when entering an FFXIV cutscene (<code>PauseOnCutscene</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Pause Workflow on Duty Finder Pop</span><span class="switch"><input id="set-dutypop" type="checkbox" ${d.pauseOnDutyPop ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Pauses execution when <code>ContentsFinderConfirm</code> opens (<code>PauseOnDutyPop</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Pause Workflow on Incoming Tell (Opt-In)</span><span class="switch"><input id="set-tell" type="checkbox" ${d.pauseOnTell ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Pauses execution when a new incoming Tell arrives after run start (<code>PauseOnTell</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Abort Workflow Immediately on GM Chat</span><span class="switch"><input id="set-gmchat" type="checkbox" ${d.pauseOnGmChat ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Immediately stops execution if any GM chat message arrives (<code>PauseOnGmChat</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Auto-Disarm Triggers on Emergency Stop</span><span class="switch"><input id="set-disarm-triggers" type="checkbox" ${d.disarmTriggersOnEmergencyStop ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Automatically disarms all workflow triggers when Emergency Stop or <code>/af stop</code> fires (<code>DisarmTriggersOnEmergencyStop</code>).</div>
      </div>
      <div class="section-label">Stuck Loop Watchdog &amp; Compact Mini-HUD</div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Stuck Loop Watchdog Threshold</label><span class="mono" style="font-size:10.5px;color:var(--muted);">0 = off, or 5 – 100</span></div>
        <input id="set-watchdog" class="input tabular" type="number" min="0" max="100" step="1" value="${d.stuckWatchdogThreshold}" />
        <div class="field-help">Pauses if the same <code>game.*</code> action node repeats N consecutive times without changing Territory, Gil, Leves, or visible UI addons (<code>StuckWatchdogThreshold</code>).</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Auto-Show Compact Pinned Mini-HUD While Running</span><span class="switch"><input id="set-minihud" type="checkbox" ${d.showMiniHudWhenRunning ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Automatically shows the compact in-game Mini-HUD overlay (<code>/af mini</code>) while a workflow is running or paused (<code>ShowMiniHudWhenRunning</code>).</div>
      </div>
      <div class="section-label">Execution Defaults</div>
      <div class="field-group">
        <div class="resilience-grid" style="grid-template-columns:1fr 1fr 1fr;">
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Emergency Stop Hotkey</label><input id="set-hotkey" class="input mono" readonly value="${escapeHtml(d.emergencyStopHotkey)}" /></div>
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Default Timeout (ms)</label><input id="set-timeout" class="input tabular" type="number" min="0" step="500" value="${d.defaultNodeTimeoutMs}" /></div>
          <div><label class="field-label" style="display:block;margin-bottom:5px;font-size:11px;">Default Max Retries</label><input id="set-retries" class="input tabular" type="number" min="0" max="20" value="${d.defaultMaxRetries}" /></div>
        </div>
      </div>
    `;
    c.querySelector('#set-logout').addEventListener('change', (e) => { d.abortOnLogout = e.target.checked; });
    c.querySelector('#set-death').addEventListener('change', (e) => { d.pauseOnDeath = e.target.checked; });
    c.querySelector('#set-zone').addEventListener('change', (e) => { d.pauseOnZoneChange = e.target.checked; });
    c.querySelector('#set-cutscene').addEventListener('change', (e) => { d.pauseOnCutscene = e.target.checked; });
    c.querySelector('#set-dutypop').addEventListener('change', (e) => { d.pauseOnDutyPop = e.target.checked; });
    c.querySelector('#set-tell').addEventListener('change', (e) => { d.pauseOnTell = e.target.checked; });
    c.querySelector('#set-gmchat').addEventListener('change', (e) => { d.pauseOnGmChat = e.target.checked; });
    c.querySelector('#set-disarm-triggers').addEventListener('change', (e) => { d.disarmTriggersOnEmergencyStop = e.target.checked; });
    c.querySelector('#set-watchdog').addEventListener('input', (e) => {
      const parsed = parseInt(e.target.value, 10);
      d.stuckWatchdogThreshold = Number.isFinite(parsed) && parsed > 0 ? Math.min(100, Math.max(5, parsed)) : 0;
    });
    c.querySelector('#set-minihud').addEventListener('change', (e) => { d.showMiniHudWhenRunning = e.target.checked; });
    c.querySelector('#set-timeout').addEventListener('input', (e) => { d.defaultNodeTimeoutMs = Math.max(0, parseInt(e.target.value, 10) || 0); });
    c.querySelector('#set-retries').addEventListener('input', (e) => { d.defaultMaxRetries = Math.max(0, parseInt(e.target.value, 10) || 0); });
  } else if (state.settingsTab === 'server') {
    c.innerHTML = `
      <div class="section-label">Embedded Loopback Web Server</div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Auto-Start Web Server on Plugin Load</span><span class="switch"><input id="set-autostart" type="checkbox" ${d.autoStartWebServer ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Starts the pure .NET TcpListener + WebSocket server automatically when AetherFlow loads (Wine / Linux compatible).</div>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Preferred Localhost Port</label><span class="mono" style="font-size:10.5px;color:var(--muted);">1024 – 65535</span></div>
        <input id="set-port" class="input mono tabular" type="number" min="1024" max="65535" value="${d.webServerPort}" />
        <div class="field-help">Bound strictly to <code>127.0.0.1</code> (never exposed on LAN). Restart the server from the in-game UI to rebind.</div>
      </div>
      <div class="field-group" style="border-color:var(--success-border);background:var(--success-soft);">
        <div class="field-label" style="color:var(--success);">Loopback Security Active</div>
        <div class="field-help" style="color:var(--text-secondary);">256-bit per-session token required on every WebSocket upgrade. Strict <code>Host</code> and <code>Origin</code> matching enforced.</div>
      </div>
    `;
    c.querySelector('#set-autostart').addEventListener('change', (e) => { d.autoStartWebServer = e.target.checked; });
    c.querySelector('#set-port').addEventListener('input', (e) => {
      const n = parseInt(e.target.value, 10);
      if (Number.isFinite(n)) d.webServerPort = Math.min(65535, Math.max(1024, n));
    });
  } else if (state.settingsTab === 'canvas') {
    const curLang = normalizeLanguageSetting(d.language);
    c.innerHTML = `
      <div class="section-label">${escapeHtml(t('settings.canvas', null, 'Visual Studio & Wire Rendering'))}</div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label" for="set-language">${escapeHtml(t('settings.language', null, 'UI Language'))}</label><span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t('settings.liveSynced', null, 'Live Synced'))}</span></div>
        <select id="set-language" class="input">
          <option value="auto" ${curLang === 'auto' ? 'selected' : ''}>${escapeHtml(t('settings.languageAuto', null, 'Auto (Match Client / OS)'))}</option>
          <option value="en" ${curLang === 'en' ? 'selected' : ''}>${escapeHtml(t('settings.languageEn', null, 'English (en)'))}</option>
          <option value="zh-TW" ${curLang === 'zh-TW' ? 'selected' : ''}>${escapeHtml(t('settings.languageZhTw', null, '繁體中文 (zh-TW)'))}</option>
          <option value="zh-CN" ${curLang === 'zh-CN' ? 'selected' : ''}>${escapeHtml(t('settings.languageZhCn', null, '简体中文 (zh-CN)'))}</option>
          <option value="ja" ${curLang === 'ja' ? 'selected' : ''}>${escapeHtml(t('settings.languageJa', null, '日本語 (ja)'))}</option>
        </select>
        <div class="field-help">${escapeHtml(t('settings.cjkFontNote', null, "In-game CJK text uses FFXIV's native Axis font when available on your game client (zero bundled TTFs)."))}</div>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.studioTheme', null, 'Studio Color Theme'))}</label></div>
        <select id="set-theme" class="input"><option value="dark" ${d.theme === 'dark' ? 'selected' : ''}>${escapeHtml(t('settings.themeDarkStudio', null, 'Dark Studio'))}</option><option value="light" ${d.theme === 'light' ? 'selected' : ''}>${escapeHtml(t('settings.themeLightStudio', null, 'Light Studio'))}</option></select>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.defaultWireStyle', null, 'Default Wire Style'))}</label></div>
        <select id="set-edge-style" class="input">
          <option value="bezier" ${d.defaultEdgeStyle === 'bezier' ? 'selected' : ''}>Smooth Bezier Curve</option>
          <option value="step" ${d.defaultEdgeStyle === 'step' ? 'selected' : ''}>Rounded Step (Orthogonal)</option>
          <option value="straight" ${d.defaultEdgeStyle === 'straight' ? 'selected' : ''}>Straight Line</option>
        </select>
        <div class="field-help">Individual wires can still be customized anytime by clicking or right-clicking them on the canvas.</div>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">${escapeHtml(t('settings.wheelBehavior', null, 'Canvas Scroll Wheel Behavior'))}</label></div>
        <select id="set-wheel-mode" class="input">
          <option value="zoom" ${d.canvasWheelMode === 'zoom' ? 'selected' : ''}>Zoom Toward Cursor (Default)</option>
          <option value="auto" ${d.canvasWheelMode === 'auto' ? 'selected' : ''}>Auto (Trackpad Pan, Mouse Wheel Zoom)</option>
          <option value="pan" ${d.canvasWheelMode === 'pan' ? 'selected' : ''}>Pan Canvas (Ctrl/Cmd + Wheel to Zoom)</option>
        </select>
        <div class="field-help">Pinch-to-zoom (<code>Ctrl/Cmd + Wheel</code>) always zooms toward the cursor in every mode.</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Always Float Loop Wires Above Nodes</span><span class="switch"><input id="set-loop-float" type="checkbox" ${d.floatLoopEdgesAboveNodes ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Prevents backward loop connections from hiding behind node cards when nodes are moved close together.</div>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Show Directional Arrows on Wires</span><span class="switch"><input id="set-arrows" type="checkbox" ${d.showEdgeArrows ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Snap Nodes to 24px Grid</span><span class="switch"><input id="set-snap" type="checkbox" ${d.snapToGrid ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Auto-Fit View on Workflow Open</span><span class="switch"><input id="set-autofit" type="checkbox" ${d.autoFitOnOpen ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      </div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Show Canvas Minimap (M)</span><span class="switch"><input id="set-minimap" type="checkbox" ${d.showMinimap !== false ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      </div>
    `;
    c.querySelector('#set-language').addEventListener('change', (e) => { d.language = normalizeLanguageSetting(e.target.value); });
    c.querySelector('#set-theme').addEventListener('change', (e) => { d.theme = e.target.value; });
    c.querySelector('#set-edge-style').addEventListener('change', (e) => { d.defaultEdgeStyle = e.target.value; });
    c.querySelector('#set-wheel-mode').addEventListener('change', (e) => { d.canvasWheelMode = e.target.value; });
    c.querySelector('#set-loop-float').addEventListener('change', (e) => { d.floatLoopEdgesAboveNodes = e.target.checked; });
    c.querySelector('#set-arrows').addEventListener('change', (e) => { d.showEdgeArrows = e.target.checked; });
    c.querySelector('#set-snap').addEventListener('change', (e) => { d.snapToGrid = e.target.checked; });
    c.querySelector('#set-autofit').addEventListener('change', (e) => { d.autoFitOnOpen = e.target.checked; });
    c.querySelector('#set-minimap').addEventListener('change', (e) => { d.showMinimap = e.target.checked; });
  } else if (state.settingsTab === 'extensions') {
    const extList = Array.isArray(state.extensions) ? state.extensions : [];
    const summary = summarizeExtensions(extList);
    const packsDir = state.extensionsPacksDirectory || '<PluginConfigDir>/packs';
    const reloadLabel = state.extensionsReloading
      ? t('ext.reloading', null, 'Reloading…')
      : t('ext.reloadPacks', null, 'Reload Packs');

    const statusLabelFor = (st) => {
      if (st === 'Active') return t('ext.active', null, 'Active');
      if (st === 'PluginMissing') return t('ext.pluginMissing', null, 'Plugin Missing');
      if (st === 'Faulted') return t('ext.faulted', null, 'Faulted');
      return String(st || '');
    };

    const cardsHtml = extList.length === 0
      ? `<div class="empty-note">${escapeHtml(t('ext.emptyHint', null, 'No *.pack.json packs or Tier 3 IPC addons loaded yet. Copy a pack into your packs folder and click Reload Packs, or load a standalone Dalamud addon targeting AetherFlow.RegisterAddon.'))}</div>`
      : extList.map((ext) => {
          const statusClass = ext.status === 'Active'
            ? 'is-active'
            : (ext.status === 'PluginMissing' ? 'is-missing' : 'is-faulted');
          const tierLabel = ext.tier === 'tier3-addon'
            ? t('ext.tier3Addon', null, 'Tier 3 Addon')
            : t('ext.tier1Pack', null, 'Tier 1 Pack');
          const nsChips = ext.stateNamespaces.length > 0
            ? ext.stateNamespaces.map((ns) => `<span class="ext-ns-chip">ext.${escapeHtml(ns)}.*</span>`).join('')
            : '';
          const reqNote = ext.requiredPlugin
            ? `<span>Plugin: <code class="mono">${escapeHtml(ext.requiredPlugin)}</code></span>`
            : '<span>Plugin: <code class="mono">none</code></span>';
          const sourceLabel = ext.tier === 'tier3-addon' ? 'IPC' : 'File';
          const fileNote = ext.sourceFile
            ? `<span>${sourceLabel}: <code class="mono">${escapeHtml(ext.sourceFile)}</code></span>`
            : '';
          const errBlock = ext.error
            ? `<div class="ext-error-box">${escapeHtml(ext.error)}</div>`
            : '';
          return `
            <div class="ext-card">
              <div class="ext-card-head">
                <div class="ext-card-title">
                  <span class="ext-card-name">${escapeHtml(ext.name)}</span>
                  <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(ext.id)} v${escapeHtml(ext.version)}</span>
                  <span class="ext-tier-badge">${escapeHtml(tierLabel)}</span>
                </div>
                <span class="ext-status-pill ${statusClass}">${escapeHtml(statusLabelFor(ext.status))}</span>
              </div>
              <div class="ext-meta-row">
                <span><strong>${ext.nodeCount}</strong> node(s)</span>
                <span><strong>${ext.stateFieldCount}</strong> state field(s)</span>
                ${reqNote}
                ${fileNote}
                ${nsChips}
              </div>
              ${errBlock}
            </div>
          `;
        }).join('');

    const sampleList = Array.isArray(state.samplePacks) ? state.samplePacks : [];
    const sampleCardsHtml = sampleList.length > 0
      ? `
        <div class="section-label" style="margin-top:4px;">${escapeHtml(t('ext.samplePacksTitle', null, 'Curated Sample Packs'))}</div>
        <div class="ext-sample-grid">
          ${sampleList.map((s) => {
            const busy = state.sampleInstallingId === s.packId;
            const btnLabel = busy
              ? '…'
              : (s.installed ? t('ext.reinstallSample', null, 'Reinstall') : t('ext.installSample', null, 'Install'));
            const badge = s.installed
              ? `<span class="ext-status-pill is-active">${escapeHtml(t('ext.installedBadge', null, 'Installed'))}</span>`
              : '';
            return `
              <div class="ext-sample-card">
                <div class="ext-sample-card-head">
                  <span class="ext-card-name">${escapeHtml(s.name)}</span>
                  ${badge}
                </div>
                <div class="ext-sample-desc">${escapeHtml(s.description || s.fileName)}</div>
                <div class="ext-meta-row" style="justify-content:space-between;align-items:center;">
                  <span class="mono" style="font-size:10px;color:var(--muted);">${s.nodeCount} node(s) · ${s.stateFieldCount} state</span>
                  <button type="button" class="btn btn-xs ${s.installed ? '' : 'btn-primary'} btn-install-sample" data-sample-id="${escapeHtml(s.packId)}" data-sample-overwrite="${s.installed ? '1' : '0'}" ${busy || !state.connected ? 'disabled' : ''}>${escapeHtml(btnLabel)}</button>
                </div>
              </div>
            `;
          }).join('')}
        </div>
      `
      : '';

    c.innerHTML = `
      <div class="section-label">${escapeHtml(t('ext.sectionTitle', null, 'Extensions: Declarative Packs (Tier 1) & IPC Addons (Tier 3)'))}</div>
      <div class="field-group">
        <div class="field-label-row">
          <label class="field-label">${escapeHtml(t('ext.packsFolder', null, 'Packs Folder'))}</label>
          <div class="ext-toolbar">
            <button id="btn-copy-packsdir" type="button" class="btn btn-xs">${escapeHtml(t('ext.copyPath', null, 'Copy Path'))}</button>
            <button id="btn-import-pack" type="button" class="btn btn-xs" ${!state.connected ? 'disabled' : ''}>${escapeHtml(t('ext.importPackButton', null, 'Import .pack.json'))}</button>
            <button id="btn-reload-packs" type="button" class="btn btn-primary btn-xs" ${state.extensionsReloading || !state.connected ? 'disabled' : ''}>${escapeHtml(reloadLabel)}</button>
          </div>
        </div>
        <input class="input mono" readonly value="${escapeHtml(packsDir)}" />
        <div class="field-help">Drop <code>*.pack.json</code> manifests into this folder and click <strong>${escapeHtml(t('ext.reloadPacks', null, 'Reload Packs'))}</strong> to register <code>pack.&lt;id&gt;.*</code> nodes. Standalone Dalamud Tier 3 addons register <code>ext.&lt;addon&gt;.*</code> nodes and <code>ext.&lt;namespace&gt;.*</code> state automatically over <code>AetherFlow.*</code> IPC.</div>
      </div>
      ${sampleCardsHtml}
      <div class="ext-summary-strip">
        <div class="ext-stat-pill"><span class="ext-stat-val">${summary.total}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.loaded', null, 'Loaded'))}</span></div>
        <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--success);">${summary.active}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.active', null, 'Active'))}</span></div>
        <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--warning-text);">${summary.pluginMissing}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.pluginMissing', null, 'Plugin Missing'))}</span></div>
        <div class="ext-stat-pill"><span class="ext-stat-val" style="color:var(--danger-text);">${summary.faulted}</span><span class="ext-stat-lbl">${escapeHtml(t('ext.faulted', null, 'Faulted'))}</span></div>
      </div>
      <div class="ext-list">${cardsHtml}</div>
    `;
    c.querySelector('#btn-copy-packsdir').addEventListener('click', () => copyText(state.extensionsPacksDirectory || ''));
    c.querySelector('#btn-import-pack').addEventListener('click', () => openImportPackDialog());
    c.querySelector('#btn-reload-packs').addEventListener('click', () => reloadExtensionPacks());
    c.querySelectorAll('.btn-install-sample').forEach((btn) => {
      btn.addEventListener('click', () => {
        const packId = btn.dataset.sampleId;
        const overwrite = btn.dataset.sampleOverwrite === '1';
        if (packId) installSamplePack(packId, overwrite);
      });
    });
  } else {
    const presetValues = [50, 100, 250, 500, 1000];
    const presetChipsHtml = presetValues
      .map((n) => `<button type="button" class="preset-chip ${d.maxExecutionHistoryRecords === n ? 'active' : ''}" data-hist-preset="${n}">${n}</button>`)
      .join('');
    c.innerHTML = `
      <div class="section-label">Execution History Retention</div>
      <div class="field-group">
        <label class="switch-row"><span class="field-label">Persist Execution History Across Restarts</span><span class="switch"><input id="set-persist-history" type="checkbox" ${d.persistExecutionHistory ? 'checked' : ''} /><span class="switch-track"></span></span></label>
        <div class="field-help">Writes structured execution summaries, step traces, and scoped logs off-thread under the plugin config <code>history/</code> directory.</div>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Max Stored Execution Records</label><span class="mono" style="font-size:10.5px;color:var(--muted);">10 – 1000</span></div>
        <input id="set-max-history" class="input tabular" type="number" min="10" max="1000" step="10" value="${d.maxExecutionHistoryRecords}" />
        <div class="preset-chips-row">${presetChipsHtml}</div>
        <div class="field-help">Lowering this limit immediately prunes oldest records and run trace files on save.</div>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Max Logs Per Run Record</label><span class="mono" style="font-size:10.5px;color:var(--muted);">50 – 2000</span></div>
        <input id="set-max-logs-run" class="input tabular" type="number" min="50" max="2000" step="50" value="${d.maxLogsPerRunRecord}" />
      </div>
      <div class="field-group">
        <button id="btn-settings-clear-history" type="button" class="btn btn-danger btn-sm">Clear Stored History…</button>
      </div>
      <div class="section-label">Logging &amp; Session Diagnostics</div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Engine Log Verbosity</label></div>
        <select id="set-loglevel" class="input">
          <option value="INFO" ${d.logLevel === 'INFO' ? 'selected' : ''}>Info (Default)</option>
          <option value="DEBUG" ${d.logLevel === 'DEBUG' ? 'selected' : ''}>Debug (Verbose transitions)</option>
          <option value="WARN" ${d.logLevel === 'WARN' ? 'selected' : ''}>Warnings &amp; Errors Only</option>
        </select>
      </div>
      <div class="field-group">
        <div class="field-label-row"><label class="field-label">Dev Session Log Path</label><button id="btn-copy-logpath" type="button" class="btn btn-xs">Copy</button></div>
        <input class="input mono" readonly value="${escapeHtml(d.sessionLogPath || '(Enabled in Dev Plugin builds)')}" />
        <div class="field-help">FrameGuard protects <code>IFramework.Update</code> and <code>DrawUi</code>; per-frame logging is never emitted.</div>
      </div>
    `;
    const maxHistInp = c.querySelector('#set-max-history');
    c.querySelector('#set-persist-history').addEventListener('change', (e) => { d.persistExecutionHistory = e.target.checked; });
    maxHistInp.addEventListener('input', (e) => {
      const n = parseInt(e.target.value, 10);
      if (Number.isFinite(n)) {
        d.maxExecutionHistoryRecords = Math.min(1000, Math.max(10, n));
        c.querySelectorAll('[data-hist-preset]').forEach((b) => b.classList.toggle('active', Number(b.dataset.histPreset) === d.maxExecutionHistoryRecords));
      }
    });
    c.querySelectorAll('[data-hist-preset]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const val = Number(btn.dataset.histPreset);
        d.maxExecutionHistoryRecords = val;
        maxHistInp.value = String(val);
        c.querySelectorAll('[data-hist-preset]').forEach((b) => b.classList.toggle('active', Number(b.dataset.histPreset) === val));
      });
    });
    c.querySelector('#set-max-logs-run').addEventListener('input', (e) => {
      const n = parseInt(e.target.value, 10);
      if (Number.isFinite(n)) d.maxLogsPerRunRecord = Math.min(2000, Math.max(50, n));
    });
    c.querySelector('#btn-settings-clear-history').addEventListener('click', () => requestClearHistory(''));
    c.querySelector('#set-loglevel').addEventListener('change', (e) => { d.logLevel = e.target.value; });
    c.querySelector('#btn-copy-logpath').addEventListener('click', () => copyText(d.sessionLogPath || ''));
  }
}

async function toggleThemeAndSync() {
  const next = state.settings.theme === 'light' ? 'dark' : 'light';
  applyTheme(next);
  if (state.connected) {
    try {
      await rpc('settings.update', { settings: { theme: next } });
    } catch {
      // Theme still applies locally even if temporarily disconnected
    }
  }
}

// =============================================================================
// 11. Live Execution Control & Incremental Run State Updates
// =============================================================================

function renderDebugCallStackBar(st, frameState) {
  if (!els.debugCallstackBar) return;
  const stack = frameState.callStack || [];
  const showBar = (st === 'running' || st === 'paused' || st === 'faulted') && stack.length > 1;
  if (!showBar) {
    els.debugCallstackBar.classList.add('hidden');
    els.debugCallstackBar.innerHTML = '';
    return;
  }

  els.debugCallstackBar.classList.remove('hidden');
  const viewedWfId = store.workflow ? store.workflow.id : '';
  const crumbsHtml = stack.map((frame, idx) => {
    const isTop = idx === stack.length - 1;
    const isSelected = frameState.frameIndex === idx || (frameState.frameIndex < 0 && frame.workflowId === viewedWfId && isTop);
    const label = frame.workflowName || frame.workflowId;
    const nodeSuffix = frame.activeNodeId ? ` · ${frame.activeNodeId}` : '';
    const sep = idx > 0 ? '<span class="callstack-sep">›</span>' : '';
    return `${sep}<button type="button" class="callstack-crumb${isTop ? ' is-active' : ''}${isSelected ? ' is-selected' : ''}" data-frame-idx="${idx}" title="Inspect frame [${frame.depth}] ${escapeHtml(label)} (${escapeHtml(frame.workflowId)})">[${frame.depth}] ${escapeHtml(label)}${escapeHtml(nodeSuffix)}</button>`;
  }).join('');

  els.debugCallstackBar.innerHTML = `<span class="callstack-label">${escapeHtml(t('subwf.callStack', null, 'Call Stack'))}</span>${crumbsHtml}`;
  els.debugCallstackBar.querySelectorAll('.callstack-crumb').forEach((btn) => {
    btn.addEventListener('click', () => {
      const idx = Number.parseInt(btn.dataset.frameIdx || '-1', 10);
      if (idx < 0 || idx >= stack.length) return;
      const targetFrame = stack[idx];
      if (!targetFrame || !targetFrame.workflowId) return;
      const openFrame = async () => {
        state.selectedCallStackIndex = idx === stack.length - 1 ? null : idx;
        if (!store.workflow || store.workflow.id !== targetFrame.workflowId) {
          await loadWorkflowById(targetFrame.workflowId, { silent: true });
        }
        applyRunStateIncremental();
      };
      if (store.workflow && store.workflow.id !== targetFrame.workflowId && store.isDirty) {
        openUnsavedChangesModal(targetFrame.workflowId, openFrame);
        return;
      }
      openFrame();
    });
  });
}

function applyRunStateIncremental() {
  const st = String((state.run && state.run.status) || 'idle').toLowerCase();
  const steps = (state.run && state.run.stepsExecuted) || 0;
  const isDryRun = Boolean(state.run && state.run.isDryRun);
  const wf = store.workflow;
  const frameState = resolveDebugFrameState(state.run, wf && wf.id, state.selectedCallStackIndex);
  const stackLen = frameState.callStack.length;

  if (st !== 'running' && st !== 'paused') {
    state.selectedCallStackIndex = null;
    state.lastAutoNavPauseKey = null;
  } else if (state.selectedCallStackIndex !== null && state.selectedCallStackIndex >= stackLen) {
    state.selectedCallStackIndex = null;
  }

  const runStatusKeyMap = {
    idle: 'run.idle',
    running: 'run.running',
    paused: 'run.paused',
    completed: 'run.completed',
    stopped: 'run.stopped',
    faulted: 'run.faulted',
    aborted: 'run.aborted'
  };
  const statusKey = runStatusKeyMap[st];
  els.runStatusText.textContent = statusKey ? t(statusKey, null, st.toUpperCase()) : st.toUpperCase();
  els.runStatusPill.className = `run-status-pill is-${st}`;
  if (els.runDryPill) els.runDryPill.classList.toggle('hidden', !isDryRun);
  els.btnRun.disabled = st === 'running';
  if (els.btnDryRun) els.btnDryRun.disabled = st === 'running';
  els.btnPause.disabled = st !== 'running' && st !== 'paused';
  els.btnPauseLabel.textContent = st === 'paused' ? t('run.resume', null, 'Resume') : t('run.pause', null, 'Pause');
  if (els.btnStepInto) els.btnStepInto.disabled = false;
  if (els.btnStepOut) els.btnStepOut.disabled = (st !== 'running' && st !== 'paused') || stackLen <= 1;
  els.btnStop.disabled = st !== 'running' && st !== 'paused';
  els.consoleStepCount.textContent = `${steps} steps`;
  els.drawerStepCounter.textContent = `${steps} steps`;

  renderDebugCallStackBar(st, frameState);

  // Auto-navigate to the active paused nested sub-workflow when safe (editor clean & in editor view).
  if (
    st === 'paused' &&
    state.activeView === 'editor' &&
    state.selectedCallStackIndex === null &&
    frameState.activeFrame &&
    frameState.activeFrame.workflowId
  ) {
    const pauseKey = `${state.run.runId || ''}:${steps}:${frameState.activeFrame.depth}:${frameState.activeFrame.workflowId}:${frameState.activeFrame.activeNodeId || ''}`;
    if (
      state.lastAutoNavPauseKey !== pauseKey &&
      (!wf || wf.id !== frameState.activeFrame.workflowId) &&
      !store.isDirty
    ) {
      state.lastAutoNavPauseKey = pauseKey;
      const targetWfId = frameState.activeFrame.workflowId;
      if (state.workflows.some((w) => w.id === targetWfId)) {
        loadWorkflowById(targetWfId, { silent: true }).catch(() => {});
        return;
      }
    }
  }

  if (!wf) return;

  const activeEdgeId = frameState.lastEdgeId;
  for (const node of wf.nodes) {
    const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(node.id)}"]`);
    if (!card) continue;
    card.classList.remove('state-running', 'state-completed', 'state-faulted', 'state-paused', 'state-skipped');
    const pin = getEffectivePin(node.id);
    if (pin && pin.status) card.classList.add(`state-${pin.status}`);

    const metaRight = card.querySelector('.node-meta-right');
    if (metaRight) {
      let bpEl = metaRight.querySelector('.bp-indicator');
      const hasBp = hasNodeBreakpoint(node.id);
      if (hasBp && !bpEl) {
        bpEl = document.createElement('span');
        bpEl.className = 'bp-indicator';
        bpEl.title = 'Breakpoint enabled';
        bpEl.textContent = 'BP';
        metaRight.prepend(bpEl);
      } else if (!hasBp && bpEl) {
        bpEl.remove();
      }

      let badge = metaRight.querySelector('.node-run-badge');
      if (pin && pin.status) {
        const txt = pin.status === 'running' ? 'Running'
          : (pin.status === 'paused' ? 'Paused'
            : (pin.status === 'faulted' ? 'Faulted'
              : (pin.status === 'skipped' ? 'Skipped' : `${Math.round(pin.elapsedMs || 0)}ms`)));
        if (!badge) { badge = document.createElement('span'); metaRight.appendChild(badge); }
        badge.className = `node-run-badge ${pin.status}`;
        badge.textContent = txt;
      } else if (badge) {
        badge.remove();
      }

      const loopProg = formatLoopProgress(node, pin);
      let loopBadge = metaRight.querySelector('.node-loop-badge');
      if (loopProg) {
        if (!loopBadge) {
          loopBadge = document.createElement('span');
          loopBadge.className = 'node-loop-badge';
          metaRight.appendChild(loopBadge);
        }
        if (loopBadge.textContent !== loopProg.label) loopBadge.textContent = loopProg.label;
        const loopTip = loopProg.total > 0
          ? `${loopProg.label} (${loopProg.pct}%)`
          : loopProg.label;
        if (loopBadge.title !== loopTip) loopBadge.title = loopTip;
      } else if (loopBadge) {
        loopBadge.remove();
      }

      let progWrap = card.querySelector('.node-loop-progress');
      if (loopProg && loopProg.total > 0) {
        if (!progWrap) {
          progWrap = document.createElement('div');
          progWrap.className = 'node-loop-progress';
          const bar = document.createElement('div');
          bar.className = 'node-loop-progress-bar';
          progWrap.appendChild(bar);
          const headEl = card.querySelector('.node-head');
          if (headEl && headEl.nextSibling) card.insertBefore(progWrap, headEl.nextSibling);
          else card.appendChild(progWrap);
        }
        const bar = progWrap.querySelector('.node-loop-progress-bar');
        const nextWidth = `${loopProg.pct}%`;
        if (bar && bar.style.width !== nextWidth) bar.style.width = nextWidth;
      } else if (progWrap) {
        progWrap.remove();
      }
    }
  }

  // Update active-edge class cleanly without disturbing inspector inputs
  const edgeGroups = document.querySelectorAll('.edge-group[data-edge-id]');
  for (const g of edgeGroups) {
    g.classList.toggle('active-edge', Boolean(activeEdgeId) && g.dataset.edgeId === activeEdgeId);
  }

  const singleId = getSingleSelectedNodeId();
  if (singleId) {
    const pin = getEffectivePin(singleId);
    const pinPre = document.getElementById('insp-pin-pre');
    if (pinPre) {
      pinPre.textContent = pin ? JSON.stringify(pin, null, 2) : 'Not executed yet. Click "Run" or "Test Node" to inspect live pin output.';
    }
    const bpCheckbox = els.inspBody.querySelector('.f-node-bp');
    if (bpCheckbox && document.activeElement !== bpCheckbox) {
      bpCheckbox.checked = hasNodeBreakpoint(singleId);
    }
    if (!els.studioBackdrop.classList.contains('hidden')) renderStudioOutput(singleId);
  }
  patchVariablesLiveWatch();
  renderMinimap();
}

function buildSeededNodeOutputs() {
  const wf = store.workflow;
  if (!wf) return null;
  const seeded = {};
  if (state.run && state.run.workflowId === wf.id && state.run.nodePins && typeof state.run.nodePins === 'object') {
    for (const [nid, pin] of Object.entries(state.run.nodePins)) {
      if (pin && pin.outputs && typeof pin.outputs === 'object' && Object.keys(pin.outputs).length > 0) {
        seeded[nid] = pin.outputs;
      }
    }
  }
  if (state.testPins && typeof state.testPins === 'object') {
    for (const [nid, pin] of Object.entries(state.testPins)) {
      if (pin && pin.outputs && typeof pin.outputs === 'object' && Object.keys(pin.outputs).length > 0) {
        seeded[nid] = pin.outputs;
      }
    }
  }
  return Object.keys(seeded).length > 0 ? seeded : null;
}

function toggleMuteSelectedNodes(explicitIds = null, explicitDisabled = null) {
  const wf = store.workflow;
  if (!wf) return;
  const ids = explicitIds !== null ? explicitIds : state.selectedNodeIds;
  const target = computeToggleMuteTarget(wf, ids);
  if (target.eligibleIds.length === 0) {
    showToast('core.start cannot be muted');
    return;
  }

  const nextDisabled = explicitDisabled !== null ? Boolean(explicitDisabled) : target.nextDisabled;
  const res = store.setNodesDisabled(target.eligibleIds, nextDisabled);
  if (res.updatedIds.length === 0) return;

  for (const id of res.updatedIds) {
    updateNodeCardInPlace(id);
  }
  renderSelectionBar();
  const singleId = getSingleSelectedNodeId();
  if (singleId && res.updatedIds.includes(singleId)) {
    const disabledCb = els.inspBody.querySelector('.f-node-disabled');
    if (disabledCb && document.activeElement !== disabledCb) {
      disabledCb.checked = nextDisabled;
    }
  }
  const verb = nextDisabled ? 'Muted' : 'Unmuted';
  const countLabel = res.updatedIds.length === 1 ? '1 node' : `${res.updatedIds.length} nodes`;
  showToast(`${verb} ${countLabel}`);
}

async function startRun(arg = false) {
  const opts = typeof arg === 'object' && arg !== null
    ? arg
    : { singleStep: Boolean(arg) };
  const singleStep = Boolean(opts.singleStep);
  const dryRun = Boolean(opts.dryRun);
  const startFromNodeId = typeof opts.startFromNodeId === 'string' && opts.startFromNodeId.trim() !== ''
    ? opts.startFromNodeId.trim()
    : null;

  const wf = store.workflow;
  if (!wf) return;
  const st = String((state.run && state.run.status) || 'idle').toLowerCase();

  if (singleStep && !dryRun && !startFromNodeId && (st === 'paused' || st === 'running')) {
    try {
      await rpc('run.step');
    } catch (err) {
      showToast(`Step failed: ${err.message}`);
    }
    return;
  }

  const val = await runValidation();
  if (val && !val.canRun) {
    openConsoleDrawer('val');
    showToast('Fix validation errors before running');
    return;
  }

  const seededNodeOutputs = startFromNodeId
    ? (opts.seededNodeOutputs !== undefined ? opts.seededNodeOutputs : buildSeededNodeOutputs())
    : null;

  try {
    state.testPins = {};
    const rpcPayload = { workflow: wf, startPaused: singleStep, dryRun };
    if (startFromNodeId) rpcPayload.startFromNodeId = startFromNodeId;
    if (seededNodeOutputs) rpcPayload.seededNodeOutputs = seededNodeOutputs;
    await rpc('run.start', rpcPayload);
  } catch (err) {
    addLocalLog('ERROR', `Failed to start workflow: ${err.message}`);
    showToast(err.message);
  }
}

async function testSingleNode(node) {
  if (!store.workflow || !node) return;
  try {
    showToast(`Testing "${node.label || node.type}"...`);
    const pin = await rpc('run.testNode', { workflow: store.workflow, nodeId: node.id });
    state.testPins[node.id] = pin;
    applyRunStateIncremental();
    if (pin.status === 'faulted') {
      showToast(`Node faulted: ${pin.errorMessage || pin.errorCode}`);
    } else {
      showToast(`Node passed in ${Math.round(pin.elapsedMs || 0)}ms`);
    }
  } catch (err) {
    showToast(`Test failed: ${err.message}`);
  }
}

// =============================================================================
// 12. Viewport Fit, Focus & Collision-Free Tidy Layout
// =============================================================================

function getLeftPanelInset() {
  if (state.consoleOpen) return 388;
  if (!els.leftDock.classList.contains('collapsed')) return 328;
  return 24;
}

function fitView() {
  const wf = store.workflow;
  if (!wf || wf.nodes.length === 0) return;
  const rect = els.stageContainer.getBoundingClientRect();
  if (rect.width <= 0 || rect.height <= 0) return;

  const leftInset = getLeftPanelInset();
  const rightInset = els.inspectorDrawer.classList.contains('closed') ? 24 : 404;
  const topInset = (!state.consoleOpen && els.leftDock.classList.contains('collapsed')) ? 62 : 24;
  const bottomInset = 78;
  const freeW = Math.max(220, rect.width - leftInset - rightInset);
  const freeH = Math.max(180, rect.height - topInset - bottomInset);

  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  const nodeBounds = new Map();
  for (const n of wf.nodes) {
    const { w, h } = getNodeDimensions(n);
    nodeBounds.set(n.id, { x: n.position.x, y: n.position.y, w, h });
    minX = Math.min(minX, n.position.x);
    minY = Math.min(minY, n.position.y);
    maxX = Math.max(maxX, n.position.x + w);
    maxY = Math.max(maxY, n.position.y + h);
  }

  const baseMinY = minY;
  const baseMaxY = maxY;
  const backEdgeIds = computeBackEdgeIds(wf);
  for (const e of wf.edges) {
    if (e.bend) {
      minX = Math.min(minX, e.bend.x - 44);
      maxX = Math.max(maxX, e.bend.x + 44);
      minY = Math.min(minY, e.bend.y - 40);
      maxY = Math.max(maxY, e.bend.y + 40);
    } else if (backEdgeIds.has(e.id)) {
      const fromB = nodeBounds.get(e.fromNode);
      const toB = nodeBounds.get(e.toNode);
      if (fromB) maxX = Math.max(maxX, fromB.x + fromB.w + 46);
      if (toB) minX = Math.min(minX, toB.x - 46);
      if (e.loopSide === 'bottom') maxY = Math.max(maxY, baseMaxY + 96);
      else minY = Math.min(minY, baseMinY - 96);
    }
  }

  const gw = Math.max(1, maxX - minX);
  const gh = Math.max(1, maxY - minY);
  const rawZoom = Math.max(0.35, Math.min(1.0, Math.min(freeW / gw, freeH / gh)));
  state.zoom = Math.max(0.35, Math.floor(rawZoom * 100) / 100);
  const scaledW = gw * state.zoom;
  const scaledH = gh * state.zoom;
  state.pan.x = scaledW <= freeW
    ? Math.round(leftInset + (freeW - scaledW) / 2 - minX * state.zoom)
    : Math.round(leftInset - minX * state.zoom);
  state.pan.y = scaledH <= freeH
    ? Math.round(topInset + (freeH - scaledH) / 2 - minY * state.zoom)
    : Math.round(topInset - minY * state.zoom);
  applyStageTransform();
  renderEdges();
}

function focusNode(nodeId) {
  const node = store.getNode(nodeId);
  if (!node) return;
  selectNode(nodeId, true);
  const rect = els.stageContainer.getBoundingClientRect();
  const { w, h } = getNodeDimensions(node);
  const leftInset = getLeftPanelInset();
  const rightInset = els.inspectorDrawer.classList.contains('closed') ? 24 : 404;
  const centerX = leftInset + Math.max(120, rect.width - leftInset - rightInset) / 2;
  const centerY = 30 + Math.max(120, rect.height - 106) / 2;
  state.pan.x = Math.round(centerX - (node.position.x + w / 2) * state.zoom);
  state.pan.y = Math.round(centerY - (node.position.y + h / 2) * state.zoom);
  applyStageTransform();
  renderEdges();
  const card = els.nodeLayer.querySelector(`.node-card[data-node-id="${cssEscape(nodeId)}"]`);
  if (card) { card.classList.remove('focus-pulse'); void card.offsetWidth; card.classList.add('focus-pulse'); }
}

function autoLayout() {
  const wf = store.workflow;
  if (!wf || wf.nodes.length === 0) return;
  if (state.inlineEditNodeId) {
    state.inlineEditNodeId = null;
    renderCanvas();
  }
  const positions = computeTidyLayout(wf, getNodeDimensions, { snapToGrid: state.settings.snapToGrid });
  store.applyAutoLayout(positions, true);
  renderCanvas();
  fitView();
  showToast('Tidied layout with zero overlaps');
}

// =============================================================================
// 13. Left-Side Console Drawer Control
// =============================================================================

function openConsoleDrawer(tab = null) {
  if (tab) state.consoleTab = tab;
  state.consoleOpen = true;
  els.leftDock.classList.add('collapsed');
  els.dockReopenBar.classList.add('hidden');
  syncConsoleDrawer();
  positionEdgeCustomizer();
}

function closeConsoleDrawer() {
  state.consoleOpen = false;
  if (els.leftDock.classList.contains('collapsed')) {
    els.dockReopenBar.classList.remove('hidden');
  }
  syncConsoleDrawer();
  positionEdgeCustomizer();
}

function toggleConsoleDrawer() {
  if (state.consoleOpen) closeConsoleDrawer();
  else openConsoleDrawer();
}

function syncConsoleDrawer() {
  els.consoleDrawer.classList.toggle('closed', !state.consoleOpen);
  els.consolePill.classList.toggle('is-open', state.consoleOpen);
  els.ctabLogs.classList.toggle('active', state.consoleTab === 'logs');
  els.ctabLogs.setAttribute('aria-selected', state.consoleTab === 'logs' ? 'true' : 'false');
  els.ctabVal.classList.toggle('active', state.consoleTab === 'val');
  els.ctabVal.setAttribute('aria-selected', state.consoleTab === 'val' ? 'true' : 'false');
  els.ctabHistory.classList.toggle('active', state.consoleTab === 'history');
  els.ctabHistory.setAttribute('aria-selected', state.consoleTab === 'history' ? 'true' : 'false');
  els.consoleLogsPane.classList.toggle('hidden', state.consoleTab !== 'logs');
  els.consoleValPane.classList.toggle('hidden', state.consoleTab !== 'val');
  els.consoleHistoryPane.classList.toggle('hidden', state.consoleTab !== 'history');
  if (state.consoleOpen && state.consoleTab === 'logs' && state.logsDirty) {
    state.logsDirty = false;
    renderLogs();
  }
}

// =============================================================================
// 14. Generic Inline Dialog Modal & Workflow CRUD
// =============================================================================

function syncDialogCtrlGuard() {
  if (!state.dialogRequireCtrl) {
    els.dialogConfirm.disabled = false;
    return;
  }
  const unlocked = Boolean(state.ctrlHeld);
  els.dialogConfirm.disabled = !unlocked;
  els.dialogConfirm.textContent = unlocked ? state.dialogConfirmLabel : `Hold Ctrl to ${state.dialogConfirmLabel}`;
}

function openDialog({
  title,
  confirmLabel = 'Confirm',
  confirmClass = 'btn btn-primary',
  cancelLabel = 'Cancel',
  hideConfirm = false,
  secondaryAction = null,
  requireCtrl = false,
  bodyHtml,
  onInit,
  onSubmit
}) {
  els.dialogTitle.textContent = title;
  els.dialogCancel.textContent = cancelLabel;
  els.dialogConfirm.textContent = confirmLabel;
  els.dialogConfirm.className = confirmClass;
  els.dialogConfirm.classList.toggle('hidden', Boolean(hideConfirm));
  if (secondaryAction && secondaryAction.label) {
    els.dialogSecondary.textContent = secondaryAction.label;
    els.dialogSecondary.className = secondaryAction.className || 'btn btn-danger-soft';
    els.dialogSecondary.classList.remove('hidden');
    state.dialogSecondaryAction = secondaryAction.onClick || null;
  } else {
    els.dialogSecondary.classList.add('hidden');
    state.dialogSecondaryAction = null;
  }
  els.dialogContent.innerHTML = bodyHtml;
  els.dialogError.classList.add('hidden');
  state.dialogSubmit = onSubmit || null;
  state.dialogRequireCtrl = Boolean(requireCtrl);
  state.dialogConfirmLabel = confirmLabel;
  syncDialogCtrlGuard();
  els.dialogBackdrop.classList.remove('hidden');
  if (onInit) onInit(els.dialogContent);
  const first = els.dialogContent.querySelector('input, textarea, select');
  if (first) first.focus();
}

function closeDialog() {
  els.dialogBackdrop.classList.add('hidden');
  els.dialogContent.innerHTML = '';
  state.dialogSubmit = null;
  state.dialogSecondaryAction = null;
  state.dialogRequireCtrl = false;
  els.dialogConfirm.disabled = false;
  els.dialogConfirm.classList.remove('hidden');
  els.dialogSecondary.classList.add('hidden');
}

function openUnsavedChangesModal(targetWorkflowId, onProceed) {
  const currentName = (store.workflow && store.workflow.name) || 'Current workflow';
  const targetMeta = (state.workflows || []).find((w) => w.id === targetWorkflowId);
  const targetName = (targetMeta && targetMeta.name) || targetWorkflowId || 'another workflow';

  openDialog({
    title: 'Unsaved Changes',
    confirmLabel: 'Save & Switch',
    confirmClass: 'btn btn-primary',
    cancelLabel: 'Cancel',
    secondaryAction: {
      label: 'Discard & Switch',
      className: 'btn btn-danger-soft',
      onClick: async () => {
        closeDialog();
        await onProceed();
      }
    },
    bodyHtml: `
      <div style="font-size:13px;line-height:1.5;color:var(--text);">
        <strong>${escapeHtml(currentName)}</strong> has unsaved edits.
      </div>
      <div class="field-help" style="font-size:12px;">
        Choose whether to save your edits before switching to <strong>${escapeHtml(targetName)}</strong>, discard them, or stay on this workflow.
      </div>
    `,
    onSubmit: async () => {
      const saved = await saveWorkflow();
      if (!saved) {
        throw new Error('Could not save current workflow. Fix validation errors or choose Discard & Switch.');
      }
      await onProceed();
    }
  });
}

function renderShortcutsModalBody() {
  els.shortcutsBody.innerHTML = '';
  for (const group of KEYBOARD_SHORTCUTS) {
    const sec = document.createElement('section');
    sec.className = 'shortcut-group';

    const heading = document.createElement('div');
    heading.className = 'shortcut-group-title';
    heading.textContent = group.title;
    sec.appendChild(heading);

    const grid = document.createElement('div');
    grid.className = 'shortcut-grid';
    for (const item of group.items) {
      const row = document.createElement('div');
      row.className = 'shortcut-row';
      const keysHtml = item.keys
        .map((k) => `<kbd class="shortcut-kbd">${escapeHtml(k)}</kbd>`)
        .join('<span class="shortcut-plus">+</span>');
      row.innerHTML = `
        <div class="shortcut-meta">
          <div class="shortcut-label">${escapeHtml(item.label)}</div>
          <div class="shortcut-desc">${escapeHtml(item.description)}</div>
        </div>
        <div class="shortcut-keys">${keysHtml}</div>
      `;
      grid.appendChild(row);
    }
    sec.appendChild(grid);
    els.shortcutsBody.appendChild(sec);
  }
}

function openShortcutsModal() {
  closeContextMenu();
  closeAlignMenu();
  closeQuickNodePicker();
  els.wfMenu.classList.add('hidden');
  renderShortcutsModalBody();
  els.shortcutsBackdrop.classList.remove('hidden');
}

function closeShortcutsModal() {
  els.shortcutsBackdrop.classList.add('hidden');
}

function toggleShortcutsModal() {
  if (els.shortcutsBackdrop.classList.contains('hidden')) openShortcutsModal();
  else closeShortcutsModal();
}

function formatBytesCompact(bytes) {
  const n = Number(bytes) || 0;
  if (n < 1024) return `${n} B`;
  return `${(n / 1024).toFixed(1)} KB`;
}

async function openVersionBackupsModal() {
  if (!store.workflow) return;
  const wfId = store.workflow.id;
  const wfName = store.workflow.name;
  let backups = [];
  try {
    const res = await rpc('workflow.listBackups', { id: wfId });
    backups = (res && Array.isArray(res.backups)) ? res.backups : [];
  } catch (err) {
    showToast(`Could not load backups: ${err.message}`);
    return;
  }

  const listHtml = backups.length === 0
    ? '<div class="empty-note">No prior save backups yet. Up to 5 rolling versions are kept automatically each time you save.</div>'
    : `<div class="backup-list">${backups.map((b) => `
        <div class="backup-row">
          <div class="backup-info">
            <div class="backup-title">${escapeHtml(formatRelativeTime(b.timestampUtc))}</div>
            <div class="backup-meta">${escapeHtml(new Date(b.timestampUtc).toLocaleString())} · ${b.nodeCount} nodes · ${b.edgeCount} wires · ${escapeHtml(formatBytesCompact(b.sizeBytes))}</div>
          </div>
          <button type="button" class="btn btn-primary btn-xs btn-restore-backup" data-backup-id="${escapeHtml(b.backupId)}">Restore</button>
        </div>
      `).join('')}</div>`;

  openDialog({
    title: `Version Backups — ${wfName}`,
    cancelLabel: 'Close',
    hideConfirm: true,
    bodyHtml: `
      <div class="field-help" style="font-size:12px;">
        AetherFlow keeps up to 5 rolling save backups per workflow. Restoring a backup saves your current version into backups first so restore is always undoable.
      </div>
      ${listHtml}
    `,
    onInit: (root) => {
      root.querySelectorAll('.btn-restore-backup').forEach((btn) => {
        btn.addEventListener('click', async () => {
          const backupId = btn.dataset.backupId;
          if (!backupId) return;
          btn.disabled = true;
          btn.textContent = 'Restoring…';
          try {
            const res = await rpc('workflow.restoreBackup', { id: wfId, backupId });
            if (res && res.workflow) {
              store.load(res.workflow);
              state.selectedNodeIds = new Set();
              state.selectedEdgeId = null;
              state.bendEditEdgeId = null;
              state.inlineEditNodeId = null;
              els.inspectorDrawer.classList.add('closed');
              els.edgeCustomizer.classList.add('hidden');
              els.selectionBar.classList.add('hidden');
              renderVariables();
              renderCanvas();
              await refreshWorkflowList();
              await runValidation();
              closeDialog();
              showToast(`Restored backup for "${res.workflow.name}"`);
            }
          } catch (err) {
            btn.disabled = false;
            btn.textContent = 'Restore';
            els.dialogError.textContent = (err && err.message) ? err.message : String(err);
            els.dialogError.classList.remove('hidden');
          }
        });
      });
    }
  });
}

function closeLivePickerModal() {
  if (state.livePicker && state.livePicker.searchTimer) {
    clearTimeout(state.livePicker.searchTimer);
  }
  state.livePicker = null;
  els.livePickerBackdrop.classList.add('hidden');
  els.livePickerList.innerHTML = '';
}

function renderLivePickerList() {
  const ctx = state.livePicker;
  if (!ctx) return;

  const list = els.livePickerList;
  list.innerHTML = '';

  if (ctx.loading) {
    list.innerHTML = `<div class="empty-note">${escapeHtml(ctx.loadingText || 'Loading from FFXIV...')}</div>`;
    return;
  }

  if (ctx.error) {
    list.innerHTML = `<div class="empty-note" style="color:var(--danger-text);">${escapeHtml(ctx.error)}</div>`;
    return;
  }

  const q = els.livePickerSearch.value.trim().toLowerCase();

  if (ctx.mode === 'item') {
    const isAllTab = ctx.tab === 'all';
    if (isAllTab && !q) {
      list.innerHTML = '<div class="empty-note">Type an item name or ID to search all FFXIV items.</div>';
      return;
    }

    const source = isAllTab ? ctx.allItems : ctx.inventoryItems;
    const filtered = !q || isAllTab
      ? source
      : source.filter((it) =>
          String(it.name || '').toLowerCase().includes(q) ||
          String(it.itemId || '').includes(q));

    if (filtered.length === 0) {
      list.innerHTML = isAllTab
        ? `<div class="empty-note">No items matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`
        : '<div class="empty-note">No matching items in player inventory (or not logged in). Switch to "All Items" to search the full catalog.</div>';
      return;
    }

    for (const item of filtered) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'live-picker-row';
      const pillsHtml = isAllTab
        ? (item.canBeHq ? '<span class="gs-inv-pill is-hq">HQ</span>' : '')
        : `<span class="gs-inv-pill is-hq">HQ ${Number(item.hqCount || 0).toLocaleString()}</span><span class="gs-inv-pill is-nq">NQ ${Number(item.nqCount || 0).toLocaleString()}</span>`;
      btn.innerHTML = `
        <span class="live-picker-main">
          <span class="live-picker-row-title">${escapeHtml(item.name || `Item #${item.itemId}`)}</span>
          <span class="live-picker-row-sub">#${escapeHtml(String(item.itemId))}</span>
        </span>
        <span class="live-picker-pills">${pillsHtml}</span>
      `;
      btn.addEventListener('click', () => {
        const cb = ctx.onSelect;
        closeLivePickerModal();
        cb({ itemId: item.itemId, name: item.name || `Item #${item.itemId}` });
      });
      list.appendChild(btn);
    }
    return;
  }

  if (ctx.mode === 'menu') {
    const menu = ctx.menuInfo;
    const entries = menu && Array.isArray(menu.entries) ? menu.entries : [];
    const filtered = q
      ? entries.filter((e) => String(e.text || '').toLowerCase().includes(q) || String(e.index).includes(q))
      : entries;

    if (entries.length === 0) {
      list.innerHTML = '<div class="empty-note">No SelectString or SelectIconString window is currently open in FFXIV. Open a dialogue menu and click Refresh.</div>';
      return;
    }

    if (filtered.length === 0) {
      list.innerHTML = `<div class="empty-note">No menu options matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`;
      return;
    }

    for (const entry of filtered) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'live-picker-row';
      btn.innerHTML = `
        <span class="live-picker-main">
          <span class="live-picker-row-title">${escapeHtml(entry.text || '(empty)')}</span>
          <span class="live-picker-row-sub">Index [${escapeHtml(String(entry.index))}] · ${escapeHtml(menu.addonName || 'SelectString')}</span>
        </span>
        <span class="live-picker-pills"><span class="gs-inv-pill">[${escapeHtml(String(entry.index))}]</span></span>
      `;
      btn.addEventListener('click', () => {
        const alsoSetExtra = els.livePickerExtraCheck.checked;
        const cb = ctx.onSelect;
        closeLivePickerModal();
        cb({ index: entry.index, text: entry.text || '', addonName: menu.addonName, alsoSetExtra });
      });
      list.appendChild(btn);
    }
    return;
  }

  if (ctx.mode === 'leve') {
    const leves = Array.isArray(ctx.leves) ? ctx.leves : [];
    const filtered = q
      ? leves.filter((l) => String(l.title || '').toLowerCase().includes(q) || String(l.leveId || '').includes(q))
      : leves;

    if (leves.length === 0) {
      list.innerHTML = '<div class="empty-note">No open GuildLeve entries or accepted leves found. Open a Levemete window in FFXIV and click Refresh.</div>';
      return;
    }

    if (filtered.length === 0) {
      list.innerHTML = `<div class="empty-note">No leves matched "${escapeHtml(els.livePickerSearch.value.trim())}".</div>`;
      return;
    }

    for (const leve of filtered) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'live-picker-row';
      const lvText = leve.classJobLevel > 0 ? `Lv.${leve.classJobLevel} · ` : '';
      const pills = leve.isAccepted
        ? '<span class="gs-inv-badge is-auto">Accepted</span>'
        : '<span class="gs-inv-badge is-pinned">Open</span>';
      btn.innerHTML = `
        <span class="live-picker-main">
          <span class="live-picker-row-title">${escapeHtml(leve.title || `Leve #${leve.leveId}`)}</span>
          <span class="live-picker-row-sub">${escapeHtml(lvText)}#${escapeHtml(String(leve.leveId))}</span>
        </span>
        <span class="live-picker-pills">${pills}</span>
      `;
      btn.addEventListener('click', () => {
        const alsoSetExtra = els.livePickerExtraCheck.checked;
        const cb = ctx.onSelect;
        closeLivePickerModal();
        cb({ leveId: leve.leveId, title: leve.title || '', alsoSetExtra });
      });
      list.appendChild(btn);
    }
  }
}

async function fetchLivePickerData() {
  const ctx = state.livePicker;
  if (!ctx) return;

  const seq = ++ctx.reqSeq;
  ctx.error = null;

  if (ctx.mode === 'item') {
    if (ctx.tab === 'inventory') {
      ctx.loading = true;
      ctx.loadingText = 'Scanning player bags...';
      renderLivePickerList();
      try {
        const items = await rpc('capture.inventoryItems');
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.inventoryItems = Array.isArray(items) ? items : [];
        for (const it of ctx.inventoryItems) {
          if (it && it.itemId && it.name) state.itemNameCache.set(Number(it.itemId), String(it.name));
        }
        ctx.loading = false;
      } catch (err) {
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.loading = false;
        ctx.error = err.message;
      }
      renderLivePickerList();
    } else {
      const q = els.livePickerSearch.value.trim();
      if (!q) {
        ctx.allItems = [];
        ctx.loading = false;
        renderLivePickerList();
        return;
      }
      ctx.loading = true;
      ctx.loadingText = 'Searching Lumina item catalog...';
      renderLivePickerList();
      try {
        const items = await rpc('game.searchItems', { query: q, limit: 25 });
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.allItems = Array.isArray(items) ? items : [];
        for (const it of ctx.allItems) {
          if (it && it.itemId && it.name) state.itemNameCache.set(Number(it.itemId), String(it.name));
        }
        ctx.loading = false;
      } catch (err) {
        if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
        ctx.loading = false;
        ctx.error = err.message;
      }
      renderLivePickerList();
    }
    return;
  }

  if (ctx.mode === 'menu') {
    ctx.loading = true;
    ctx.loadingText = 'Reading open SelectString / SelectIconString menu...';
    renderLivePickerList();
    try {
      const info = await rpc('capture.openMenu');
      if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
      ctx.menuInfo = info || null;
      els.livePickerTitle.textContent = info && info.addonName
        ? `${t('picker.captureMenu', null, 'Capture Menu')} (${info.addonName})`
        : t('picker.captureMenu', null, 'Capture Menu');
      ctx.loading = false;
    } catch (err) {
      if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
      ctx.loading = false;
      ctx.error = err.message;
    }
    renderLivePickerList();
    return;
  }

  if (ctx.mode === 'leve') {
    ctx.loading = true;
    ctx.loadingText = 'Capturing open GuildLeve & accepted leves...';
    renderLivePickerList();
    try {
      const leves = await rpc('capture.openLeves');
      if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
      ctx.leves = Array.isArray(leves) ? leves : [];
      ctx.loading = false;
    } catch (err) {
      if (state.livePicker !== ctx || ctx.reqSeq !== seq) return;
      ctx.loading = false;
      ctx.error = err.message;
    }
    renderLivePickerList();
  }
}

function syncLivePickerTabUI() {
  const ctx = state.livePicker;
  if (!ctx || ctx.mode !== 'item') return;
  const isInv = ctx.tab === 'inventory';
  els.livePickerTabInv.classList.toggle('active', isInv);
  els.livePickerTabInv.setAttribute('aria-selected', isInv ? 'true' : 'false');
  els.livePickerTabAll.classList.toggle('active', !isInv);
  els.livePickerTabAll.setAttribute('aria-selected', !isInv ? 'true' : 'false');
  els.livePickerSearch.placeholder = isInv
    ? 'Filter inventory items by name or ID...'
    : 'Search all FFXIV items by name or ID...';
}

function openLivePickerModal({ mode, nodeId, paramKey, onSelect }) {
  state.livePicker = {
    mode,
    nodeId,
    paramKey,
    onSelect,
    tab: 'inventory',
    loading: false,
    loadingText: '',
    error: null,
    reqSeq: 0,
    searchTimer: null,
    inventoryItems: [],
    allItems: [],
    menuInfo: null,
    leves: []
  };

  els.livePickerSearch.value = '';
  els.livePickerTabs.classList.toggle('hidden', mode !== 'item');
  els.livePickerOptionRow.classList.toggle('hidden', mode === 'item');

  if (mode === 'item') {
    els.livePickerTitle.textContent = t('picker.pickItem', null, 'Pick Item');
    syncLivePickerTabUI();
  } else if (mode === 'menu') {
    els.livePickerTitle.textContent = t('picker.captureMenu', null, 'Capture Menu');
    els.livePickerExtraCheck.checked = true;
    els.livePickerExtraLabel.textContent = t('picker.alsoSetFallback', null, 'Also set Fallback Index');
    els.livePickerSearch.placeholder = t('picker.searchPlaceholder', null, 'Search...');
  } else {
    els.livePickerTitle.textContent = t('picker.pickLeve', null, 'Pick Levequest');
    els.livePickerExtraCheck.checked = false;
    els.livePickerExtraLabel.textContent = t('picker.alsoSetTitle', null, 'Also fill Title Substring');
    els.livePickerSearch.placeholder = t('picker.searchPlaceholder', null, 'Search...');
  }

  els.livePickerBackdrop.classList.remove('hidden');
  els.livePickerSearch.focus();
  fetchLivePickerData();
}

els.livePickerClose.addEventListener('click', closeLivePickerModal);
els.livePickerBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.livePickerBackdrop) closeLivePickerModal();
});
els.livePickerRefresh.addEventListener('click', () => fetchLivePickerData());
els.livePickerTabInv.addEventListener('click', () => {
  if (!state.livePicker || state.livePicker.mode !== 'item') return;
  state.livePicker.tab = 'inventory';
  syncLivePickerTabUI();
  fetchLivePickerData();
});
els.livePickerTabAll.addEventListener('click', () => {
  if (!state.livePicker || state.livePicker.mode !== 'item') return;
  state.livePicker.tab = 'all';
  syncLivePickerTabUI();
  fetchLivePickerData();
});
els.livePickerSearch.addEventListener('input', () => {
  const ctx = state.livePicker;
  if (!ctx) return;
  if (ctx.mode === 'item' && ctx.tab === 'all') {
    if (ctx.searchTimer) clearTimeout(ctx.searchTimer);
    ctx.searchTimer = setTimeout(() => {
      ctx.searchTimer = null;
      fetchLivePickerData();
    }, 150);
  } else {
    renderLivePickerList();
  }
});

function openNewWorkflowDialog() {
  openDialog({
    title: 'New Workflow',
    confirmLabel: 'Create Workflow',
    bodyHtml: `
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Workflow Name</label><input id="d-wname" class="input" value="My Automation Loop" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Workflow ID</label><input id="d-wid" class="input mono" value="my-automation-loop" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Description (optional)</label><input id="d-wdesc" class="input" placeholder="Short summary of what this graph automates" /></div>
      <div style="display:flex;justify-content:space-between;align-items:center;padding-top:4px;">
        <span class="field-help">Or start from a curated blueprint:</span>
        <button id="d-open-templates" class="btn btn-xs" type="button">Browse Templates…</button>
      </div>
    `,
    onInit: (root) => {
      const n = root.querySelector('#d-wname');
      const i = root.querySelector('#d-wid');
      let touched = false;
      i.addEventListener('input', () => { touched = true; });
      n.addEventListener('input', () => { if (!touched) i.value = slugifyWorkflowId(n.value); });
      const tplBtn = root.querySelector('#d-open-templates');
      if (tplBtn) {
        tplBtn.addEventListener('click', () => {
          closeDialog();
          openTemplatesModal();
        });
      }
    },
    onSubmit: async (root) => {
      const name = root.querySelector('#d-wname').value.trim();
      const id = root.querySelector('#d-wid').value.trim() || slugifyWorkflowId(name);
      const description = root.querySelector('#d-wdesc').value.trim();
      if (!name) throw new Error('Workflow name is required.');
      if (!SAFE_ID_RE.test(id)) throw new Error('Workflow ID must be 1-64 chars: letters, digits, "-" or "_".');
      if (state.workflows.some((w) => w.id === id)) throw new Error(`Workflow ID "${id}" already exists.`);

      const wf = {
        schemaVersion: 1,
        id,
        name,
        description,
        requiredPacks: ['core.builtin'],
        variables: {},
        nodes: [{
          id: 'n_start',
          type: 'core.start',
          label: 'Start',
          position: { x: 80, y: 180 },
          config: {},
          resilience: { timeoutMs: state.settings.defaultNodeTimeoutMs, maxRetries: state.settings.defaultMaxRetries, retryDelayMs: 500 }
        }],
        edges: []
      };
      await rpc('workflow.save', { workflow: wf });
      await refreshWorkflowList();
      await showView('editor', id);
      showToast(`Created "${name}"`);
    }
  });
}

function openRenameWorkflowDialog() {
  const wf = store.workflow;
  if (!wf) return;
  openDialog({
    title: 'Rename Workflow',
    confirmLabel: 'Rename',
    bodyHtml: `
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Display Name</label><input id="d-rname" class="input" value="${escapeHtml(wf.name)}" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Workflow ID</label><input id="d-rid" class="input mono" value="${escapeHtml(wf.id)}" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Description</label><input id="d-rdesc" class="input" value="${escapeHtml(wf.description || '')}" /></div>
      <label class="switch-row"><span>Update references in caller workflows</span><span class="switch"><input id="d-rupdrefs" type="checkbox" checked /><span class="switch-track"></span></span></label>
    `,
    onSubmit: async (root) => {
      const name = root.querySelector('#d-rname').value.trim();
      const newId = root.querySelector('#d-rid').value.trim();
      const description = root.querySelector('#d-rdesc').value;
      const updateReferences = root.querySelector('#d-rupdrefs').checked;
      if (!name) throw new Error('Name cannot be empty.');
      if (!SAFE_ID_RE.test(newId)) throw new Error('Workflow ID must be 1-64 chars: letters, digits, "-" or "_".');
      if (newId !== wf.id && state.workflows.some((w) => w.id.toLowerCase() === newId.toLowerCase() && w.id !== wf.id)) {
        throw new Error(`Workflow ID "${newId}" already exists.`);
      }

      store.updateWorkflowMeta({ name, description });
      let updatedCount = 0;
      if (newId !== wf.id) {
        await rpc('workflow.save', { workflow: store.workflow });
        const res = await rpc('workflow.rename', { oldId: wf.id, newId, newName: name, updateReferences });
        store.load(res.workflow);
        state.activeWorkflowId = res.id;
        updatedCount = Array.isArray(res.updatedCallers) ? res.updatedCallers.length : 0;
      } else {
        await rpc('workflow.save', { workflow: store.workflow });
        store.markSaved();
      }
      await refreshWorkflowList();
      showToast(updatedCount > 0 ? `Renamed to "${name}" (updated ${updatedCount} caller(s))` : `Renamed to "${name}"`);
    }
  });
}

// =============================================================================
// Starter Templates Gallery Modal & Two-Step Import Preflight Modal
// =============================================================================

let templatesCache = [];
let templatesCategory = 'all';

function closeTemplatesModal() {
  els.templatesBackdrop.classList.add('hidden');
}

function renderTemplatesGallery() {
  const categories = ['all', ...Array.from(new Set(templatesCache.map((tpl) => tpl.category).filter(Boolean)))];
  els.tplCatPills.innerHTML = '';
  for (const cat of categories) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `nodes-cat-pill${templatesCategory === cat ? ' active' : ''}`;
    btn.setAttribute('role', 'tab');
    btn.setAttribute('aria-selected', templatesCategory === cat ? 'true' : 'false');
    btn.textContent = cat === 'all' ? t('wf.all', null, 'All') : cat;
    btn.addEventListener('click', () => {
      templatesCategory = cat;
      renderTemplatesGallery();
    });
    els.tplCatPills.appendChild(btn);
  }

  const filtered = filterTemplates(templatesCache, {
    category: templatesCategory,
    search: els.tplSearch.value
  });

  els.tplGrid.innerHTML = '';
  if (filtered.length === 0) {
    els.tplGrid.innerHTML = `<div class="empty-note">${escapeHtml(t('tpl.empty', null, 'No starter templates match the current filter.'))}</div>`;
    return;
  }

  for (const tpl of filtered) {
    const card = document.createElement('div');
    card.className = 'tpl-card';
    const tagsHtml = (tpl.tags || [])
      .map((tag) => `<span class="preflight-chip">#${escapeHtml(tag)}</span>`)
      .join('');
    card.innerHTML = `
      <div style="display:flex;flex-direction:column;gap:7px;">
        <div class="tpl-card-head">
          <div class="tpl-card-title">${escapeHtml(tpl.name)}</div>
          <span class="preflight-chip">${escapeHtml(tpl.category)}</span>
        </div>
        <div class="tpl-card-desc">${escapeHtml(tpl.description)}</div>
        <div class="tpl-card-tags">${tagsHtml}</div>
      </div>
      <div class="tpl-card-foot">
        <span class="mono" style="font-size:11px;color:var(--muted);">${tpl.nodeCount} nodes · ${tpl.edgeCount} wires</span>
        <button type="button" class="btn btn-primary btn-xs tpl-use-btn">${escapeHtml(t('tpl.useTemplate', null, 'Use Template'))}</button>
      </div>
    `;
    card.querySelector('.tpl-use-btn').addEventListener('click', async (e) => {
      const btn = e.currentTarget;
      btn.disabled = true;
      btn.textContent = t('tpl.creating', null, 'Creating…');
      try {
        const created = await rpc('template.instantiate', { templateId: tpl.id });
        closeTemplatesModal();
        await refreshWorkflowList();
        await showView('editor', created.id);
        showToast(`Created from template: "${created.name}"`);
      } catch (err) {
        btn.disabled = false;
        btn.textContent = t('tpl.useTemplate', null, 'Use Template');
        showToast(`Template failed: ${err.message}`);
      }
    });
    els.tplGrid.appendChild(card);
  }
}

async function openTemplatesModal() {
  templatesCategory = 'all';
  els.tplSearch.value = '';
  els.tplGrid.innerHTML = `<div class="empty-note">${escapeHtml(t('tpl.loading', null, 'Loading starter templates…'))}</div>`;
  els.templatesBackdrop.classList.remove('hidden');
  try {
    const list = await rpc('template.list');
    templatesCache = Array.isArray(list) ? list : [];
    renderTemplatesGallery();
    els.tplSearch.focus();
  } catch (err) {
    els.tplGrid.innerHTML = `<div class="empty-note" style="color:var(--danger-text);">Failed to load templates: ${escapeHtml(err.message)}</div>`;
  }
}

els.templatesClose.addEventListener('click', closeTemplatesModal);
els.templatesBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.templatesBackdrop) closeTemplatesModal();
});
els.tplSearch.addEventListener('input', () => renderTemplatesGallery());

let importPreflightState = null;

function closeImportPreflightModal() {
  importPreflightState = null;
  els.importPreflightBackdrop.classList.add('hidden');
  els.impPfError.classList.add('hidden');
  els.impPfReviewError.classList.add('hidden');
}

function updateImportFormatBadge() {
  const raw = els.impPfText.value.trim();
  if (!raw) {
    els.impPfFormatBadge.classList.add('hidden');
    return;
  }
  els.impPfFormatBadge.classList.remove('hidden');
  if (isBundleShareCode(raw)) {
    els.impPfFormatBadge.className = 'preflight-chip is-ok';
    els.impPfFormatBadge.textContent = t('preflight.formatBundleCode', null, 'AF1B Bundle');
  } else if (isShareCode(raw)) {
    els.impPfFormatBadge.className = 'preflight-chip is-ok';
    els.impPfFormatBadge.textContent = t('preflight.formatShareCode', null, 'AF1 Share Code');
  } else if (raw.startsWith('{')) {
    els.impPfFormatBadge.className = 'preflight-chip';
    els.impPfFormatBadge.textContent = t('preflight.formatWorkflowJson', null, 'Workflow JSON');
  } else {
    els.impPfFormatBadge.className = 'preflight-chip is-warn';
    els.impPfFormatBadge.textContent = t('preflight.formatUnrecognized', null, 'Unrecognized format');
  }
}

function renderImportPreflightReview(pf) {
  const sections = [];
  const formatText = pf.format === 'bundle'
    ? t('preflight.formatBundleCode', null, 'AF1B Bundle')
    : (pf.format === 'shareCode'
      ? t('preflight.formatShareCode', null, 'AF1 Share Code')
      : t('preflight.formatRawJson', null, 'Raw JSON'));

  sections.push(`
    <div class="preflight-summary-grid">
      <div class="preflight-stat">
        <div class="preflight-stat-label">${escapeHtml(t('hud.workflow', null, 'Workflow'))}</div>
        <div class="preflight-stat-val" title="${escapeHtml(pf.name)}">${escapeHtml(pf.name)}</div>
      </div>
      <div class="preflight-stat">
        <div class="preflight-stat-label">${escapeHtml(t('preflight.format', null, 'Format'))}</div>
        <div class="preflight-stat-val">${escapeHtml(formatText)}</div>
      </div>
      <div class="preflight-stat">
        <div class="preflight-stat-label">${escapeHtml(t('preflight.graph', null, 'Graph'))}</div>
        <div class="preflight-stat-val">${pf.nodeCount} nodes · ${pf.edgeCount} wires</div>
      </div>
      <div class="preflight-stat">
        <div class="preflight-stat-label">${escapeHtml(t('preflight.runReady', null, 'Run Ready'))}</div>
        <div class="preflight-stat-val" style="color:${pf.canRun ? 'var(--success, #4ade80)' : 'var(--danger-text)'};">${escapeHtml(pf.canRun ? t('preflight.yes', null, 'Yes') : t('preflight.hasErrors', null, 'Has Errors'))}</div>
      </div>
    </div>
  `);

  if (pf.description) {
    sections.push(`<div class="field-help">${escapeHtml(pf.description)}</div>`);
  }

  if (pf.idConflict && !pf.isBundle) {
    sections.push(`
      <div class="preflight-section" style="border-color:var(--warning-border);">
        <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.idCollision', null, 'ID Collision Detected'))}</div>
        <div style="font-size:12px;color:var(--text-secondary);">A workflow with ID <span class="mono">${escapeHtml(pf.suggestedId)}</span> already exists. Rename the Target Workflow ID below or enable Overwrite.</div>
      </div>
    `);
  }

  const reqPacks = Array.isArray(pf.requiredPacks) ? pf.requiredPacks : [];
  const missPacks = new Set((pf.missingPacks || []).map((p) => String(p).toLowerCase()));
  if (reqPacks.length > 0 || (pf.ghostNodeTypes && pf.ghostNodeTypes.length > 0)) {
    const packChips = reqPacks.map((p) => {
      const miss = missPacks.has(String(p).toLowerCase());
      return `<span class="preflight-chip ${miss ? 'is-err' : 'is-ok'}">${escapeHtml(p)}${miss ? ' (missing)' : ''}</span>`;
    }).join('');
    const ghostChips = (pf.ghostNodeTypes || [])
      .map((g) => `<span class="preflight-chip is-warn">Ghost: ${escapeHtml(g)}</span>`)
      .join('');
    sections.push(`
      <div class="preflight-section">
        <div class="preflight-section-title">${escapeHtml(t('preflight.packsAndNodes', null, 'Packs & Node Types'))}</div>
        <div class="preflight-chips">${packChips}${ghostChips}</div>
      </div>
    `);
  }

  const npcIds = pf.referencedNpcIds || [];
  const itemRefs = pf.referencedItems || [];
  if (npcIds.length > 0 || itemRefs.length > 0) {
    const npcChips = npcIds.map((id) => `<span class="preflight-chip">NPC #${escapeHtml(String(id))}</span>`).join('');
    const itemChips = itemRefs.map((it) => {
      const label = it.name ? `${it.name} (#${it.itemId})` : `Item #${it.itemId}`;
      return `<span class="preflight-chip">${escapeHtml(label)}</span>`;
    }).join('');
    sections.push(`
      <div class="preflight-section">
        <div class="preflight-section-title">${escapeHtml(t('preflight.referencedIds', null, 'Referenced FFXIV IDs to Verify'))}</div>
        <div class="preflight-chips">${npcChips}${itemChips}</div>
      </div>
    `);
  }

  const refSubs = Array.isArray(pf.referencedSubWorkflowIds) ? pf.referencedSubWorkflowIds : [];
  const missSubs = new Set((pf.missingSubWorkflowIds || []).map((s) => String(s)));
  if (refSubs.length > 0 || missSubs.size > 0) {
    const allSubs = refSubs.length > 0 ? refSubs : Array.from(missSubs);
    const subChips = allSubs
      .map((s) => {
        const isMissing = missSubs.has(String(s));
        return `<span class="preflight-chip ${isMissing ? 'is-warn' : 'is-ok'}">${isMissing ? 'Missing child: ' : 'Child: '}${escapeHtml(s)}</span>`;
      })
      .join('');
    sections.push(`
      <div class="preflight-section">
        <div class="preflight-section-title">${escapeHtml(t('preflight.subWorkflowDeps', null, 'Sub-Workflow Dependencies'))}</div>
        <div class="preflight-chips">${subChips}</div>
      </div>
    `);
  }

  if (pf.exposedVariables && pf.exposedVariables.length > 0) {
    const varChips = pf.exposedVariables
      .map((v) => {
        const formattedDefault = typeof v.default === 'object' && v.default !== null
          ? JSON.stringify(v.default)
          : String(v.default ?? '');
        return `<span class="preflight-chip">${escapeHtml(v.label || v.name)} (${escapeHtml(v.type)}) = ${escapeHtml(formattedDefault)}</span>`;
      })
      .join('');
    sections.push(`
      <div class="preflight-section">
        <div class="preflight-section-title">Exposed HUD Variables (${pf.exposedVariables.length})</div>
        <div class="preflight-chips">${varChips}</div>
      </div>
    `);
  }

  const triggerCount = Number(pf.triggerCount || 0);
  if (triggerCount > 0 || pf.hadTriggersEnabled) {
    const kindChips = (Array.isArray(pf.triggerKinds) ? pf.triggerKinds : [])
      .map((k) => `<span class="preflight-chip">${escapeHtml(String(k))}</span>`)
      .join('');
    const hotkeyChips = (Array.isArray(pf.hotkeyChords) ? pf.hotkeyChords : [])
      .map((h) => `<span class="preflight-chip is-warn">Hotkey: ${escapeHtml(String(h))}</span>`)
      .join('');
    const enabledChip = pf.hadTriggersEnabled
      ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.hadTriggersEnabled', null, 'Source had triggers enabled'))}</span>`
      : '';
    const senderChip = pf.hasChatSenderFilter
      ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.hasChatSenderFilter', null, 'Contains chat sender filter'))}</span>`
      : '';
    sections.push(`
      <div class="preflight-section" style="border-color:var(--warning-border);">
        <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.triggers', null, 'Triggers'))} (${triggerCount})</div>
        <div class="preflight-chips">${kindChips}${hotkeyChips}${enabledChip}${senderChip}</div>
        <div style="margin-top:6px;font-size:11.5px;color:var(--text-secondary);">${escapeHtml(t('preflight.triggersDisarmedNote', null, 'Imported workflows always save with triggers disabled until you explicitly enable them.'))}</div>
      </div>
    `);
  }

  const codeNodeCount = Number(pf.codeNodeCount || 0);
  if (codeNodeCount > 0) {
    const codeNodes = Array.isArray(pf.codeNodes) ? pf.codeNodes.slice(0, 6) : [];
    const codeItemsHtml = codeNodes.map((cn) => {
      const wfPrefix = cn.workflowId ? `[${cn.workflowId}] ` : '';
      const heading = `${wfPrefix}${cn.label || cn.nodeId} (${cn.nodeId}) · ${cn.scriptLength || 0} chars`;
      return `<div class="preflight-code-item"><div class="preflight-code-meta">${escapeHtml(heading)}</div><pre class="preflight-code-preview">${escapeHtml(cn.scriptPreview || '')}</pre></div>`;
    }).join('');
    sections.push(`
      <div class="preflight-section" style="border-color:var(--warning-border);">
        <div class="preflight-section-title" style="color:var(--warning-text);">${escapeHtml(t('preflight.codeNodes', null, 'Embedded JavaScript Nodes'))} (${codeNodeCount})</div>
        <div style="font-size:11.5px;color:var(--text-secondary);">${escapeHtml(t('preflight.codeAuditWarning', null, 'Review embedded code below before importing. Scripts run in a zero-CLR sandbox with read-only state and strict time/memory limits.'))}</div>
        ${codeItemsHtml}
      </div>
    `);
  }

  const issues = pf.validationIssues || [];
  if (issues.length > 0) {
    const issueHtml = issues.slice(0, 6).map((iss) => {
      const cls = iss.severity === 'error' ? 'is-err' : 'is-warn';
      return `<div class="preflight-chip ${cls}" style="border-radius:6px;white-space:normal;">[${escapeHtml(String(iss.severity || 'warn').toUpperCase())}] ${escapeHtml(iss.message)}</div>`;
    }).join('');
    sections.push(`
      <div class="preflight-section">
        <div class="preflight-section-title">Validation Notes (${issues.length})</div>
        <div style="display:flex;flex-direction:column;gap:4px;">${issueHtml}</div>
      </div>
    `);
  }

  els.impPfSummary.innerHTML = `<div style="display:flex;flex-direction:column;gap:9px;">${sections.join('')}</div>`;

  if (pf.isBundle && Array.isArray(pf.bundleWorkflows) && els.impPfBundleResolutions) {
    els.impPfTargetRow?.classList.add('hidden');
    els.impPfOverwriteRow.classList.add('hidden');
    els.impPfBundleResolutions.classList.remove('hidden');
    const rowsHtml = pf.bundleWorkflows.map((entry, idx) => {
      const roleLabel = entry.isRoot ? t('preflight.rootBadge', null, 'Root') : t('preflight.childBadge', null, 'Child');
      const roleCls = entry.isRoot ? 'is-ok' : '';
      const conflictHtml = entry.idConflict
        ? `<span class="preflight-chip is-warn">${escapeHtml(t('preflight.idCollision', null, 'ID Collision Detected'))}</span>`
        : '';
      const skipHtml = entry.isRoot
        ? ''
        : `<label class="checkbox-inline" style="font-size:11.5px;display:inline-flex;align-items:center;gap:5px;"><input type="checkbox" class="bundle-res-skip" data-idx="${idx}" /><span>${escapeHtml(t('preflight.skipExisting', null, 'Skip'))}</span></label>`;
      return `
        <div class="bundle-res-row ${entry.idConflict ? 'is-conflict' : ''}" data-orig-id="${escapeHtml(entry.originalId)}" data-is-root="${entry.isRoot ? '1' : '0'}">
          <div class="bundle-res-row-head">
            <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
              <span class="preflight-chip ${roleCls}">${escapeHtml(roleLabel)}</span>
              <strong>${escapeHtml(entry.name)}</strong>
              <span class="mono" style="font-size:11px;color:var(--muted);">${escapeHtml(entry.originalId)}</span>
              ${conflictHtml}
            </div>
            <span class="mono" style="font-size:10.5px;color:var(--muted);">${entry.nodeCount}n · ${entry.edgeCount}w</span>
          </div>
          <div class="bundle-res-controls">
            <input type="text" class="input mono bundle-res-target" data-idx="${idx}" value="${escapeHtml(entry.suggestedId || entry.originalId)}" />
            <label class="checkbox-inline bundle-res-overwrite-wrap ${entry.idConflict ? '' : 'hidden'}" style="font-size:11.5px;display:inline-flex;align-items:center;gap:5px;">
              <input type="checkbox" class="bundle-res-overwrite" data-idx="${idx}" />
              <span>${escapeHtml(t('preflight.overwriteExisting', null, 'Overwrite'))}</span>
            </label>
            ${skipHtml}
          </div>
        </div>
      `;
    }).join('');
    els.impPfBundleResolutions.innerHTML = `
      <div class="preflight-section">
        <div class="preflight-section-title">${escapeHtml(t('preflight.bundleWorkflows', null, 'Bundle Workflows'))} (${pf.bundleWorkflows.length})</div>
        <div class="bundle-res-list">${rowsHtml}</div>
      </div>
    `;
    els.impPfBundleResolutions.querySelectorAll('.bundle-res-row').forEach((row) => {
      const targetInput = row.querySelector('.bundle-res-target');
      const overwriteWrap = row.querySelector('.bundle-res-overwrite-wrap');
      const overwriteChk = row.querySelector('.bundle-res-overwrite');
      const skipChk = row.querySelector('.bundle-res-skip');
      const syncRow = () => {
        const skipped = Boolean(skipChk && skipChk.checked);
        targetInput.disabled = skipped;
        const target = targetInput.value.trim();
        const conflict = !skipped && Boolean(target && state.workflows.some((w) => w.id.toLowerCase() === target.toLowerCase()));
        row.classList.toggle('is-conflict', conflict);
        if (!conflict && overwriteChk) overwriteChk.checked = false;
        overwriteWrap.classList.toggle('hidden', !conflict);
      };
      targetInput.addEventListener('input', syncRow);
      if (skipChk) skipChk.addEventListener('change', syncRow);
      syncRow();
    });
  } else {
    els.impPfBundleResolutions?.classList.add('hidden');
    if (els.impPfBundleResolutions) els.impPfBundleResolutions.innerHTML = '';
    els.impPfTargetRow?.classList.remove('hidden');
    els.impPfTargetId.value = pf.suggestedId || '';
    els.impPfOverwrite.checked = false;
    els.impPfOverwriteRow.classList.toggle('hidden', !pf.idConflict);
  }
}

function openImportDialog() {
  importPreflightState = { rawInput: '', preflight: null };
  els.impPfFile.value = '';
  els.impPfText.value = '';
  els.impPfFormatBadge.classList.add('hidden');
  els.impPfError.classList.add('hidden');
  els.impPfReviewError.classList.add('hidden');
  els.impStepInput.classList.remove('hidden');
  els.impStepReview.classList.add('hidden');
  els.importPreflightBackdrop.classList.remove('hidden');
  els.impPfText.focus();
}

els.impPfClose.addEventListener('click', closeImportPreflightModal);
els.impPfCancel.addEventListener('click', closeImportPreflightModal);
els.importPreflightBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.importPreflightBackdrop) closeImportPreflightModal();
});
els.impPfText.addEventListener('input', updateImportFormatBadge);
const MAX_IMPORT_BYTES = 1024 * 1024;

els.impPfFile.addEventListener('change', async () => {
  const f = els.impPfFile.files && els.impPfFile.files[0];
  if (!f) return;
  els.impPfError.classList.add('hidden');
  if (f.size > MAX_IMPORT_BYTES) {
    els.impPfFile.value = '';
    els.impPfError.textContent = 'Selected file exceeds the 1024 KiB import safety limit.';
    els.impPfError.classList.remove('hidden');
    return;
  }
  els.impPfText.value = await f.text();
  updateImportFormatBadge();
});
els.impPfInspect.addEventListener('click', async () => {
  const rawInput = els.impPfText.value.trim();
  els.impPfError.classList.add('hidden');
  if (!rawInput) {
    els.impPfError.textContent = 'Paste an AF1: share code, workflow JSON, or select a .json file first.';
    els.impPfError.classList.remove('hidden');
    return;
  }
  if (new TextEncoder().encode(rawInput).length > MAX_IMPORT_BYTES) {
    els.impPfError.textContent = 'Import input exceeds the 1024 KiB safety limit.';
    els.impPfError.classList.remove('hidden');
    return;
  }
  els.impPfInspect.disabled = true;
  els.impPfInspect.textContent = 'Inspecting…';
  try {
    const res = await rpc('workflow.preflightImport', { input: rawInput });
    if (!res || !res.ok || !res.preflight) {
      throw new Error((res && res.error) || 'Failed to inspect import input.');
    }
    importPreflightState = { rawInput, preflight: res.preflight };
    renderImportPreflightReview(res.preflight);
    els.impStepInput.classList.add('hidden');
    els.impStepReview.classList.remove('hidden');
    els.impPfTargetId.focus();
  } catch (err) {
    els.impPfError.textContent = err.message;
    els.impPfError.classList.remove('hidden');
  } finally {
    els.impPfInspect.disabled = false;
    els.impPfInspect.textContent = 'Inspect & Preflight ->';
  }
});
els.impPfBack.addEventListener('click', () => {
  els.impPfReviewError.classList.add('hidden');
  els.impStepReview.classList.add('hidden');
  els.impStepInput.classList.remove('hidden');
  els.impPfText.focus();
});
els.impPfTargetId.addEventListener('input', () => {
  const target = els.impPfTargetId.value.trim();
  const conflict = Boolean(target && state.workflows.some((w) => w.id.toLowerCase() === target.toLowerCase()));
  if (!conflict) els.impPfOverwrite.checked = false;
  els.impPfOverwriteRow.classList.toggle('hidden', !conflict);
});
els.impPfConfirm.addEventListener('click', async () => {
  if (!importPreflightState || !importPreflightState.rawInput) return;
  els.impPfReviewError.classList.add('hidden');
  const pf = importPreflightState.preflight;

  if (pf && pf.isBundle && els.impPfBundleResolutions) {
    const resolutions = [];
    const seenTargets = new Set();
    const rows = Array.from(els.impPfBundleResolutions.querySelectorAll('.bundle-res-row'));
    for (const row of rows) {
      const originalId = row.dataset.origId || '';
      const isRoot = row.dataset.isRoot === '1';
      const targetInput = row.querySelector('.bundle-res-target');
      const overwriteChk = row.querySelector('.bundle-res-overwrite');
      const skipChk = row.querySelector('.bundle-res-skip');
      const skip = !isRoot && Boolean(skipChk && skipChk.checked);
      const targetId = targetInput ? targetInput.value.trim() : originalId;
      const overwrite = Boolean(overwriteChk && overwriteChk.checked);
      if (!skip) {
        if (!SAFE_ID_RE.test(targetId)) {
          els.impPfReviewError.textContent = `Target Workflow ID "${targetId}" must be 1-64 chars: letters, digits, "-" or "_".`;
          els.impPfReviewError.classList.remove('hidden');
          return;
        }
        const key = targetId.toLowerCase();
        if (seenTargets.has(key)) {
          els.impPfReviewError.textContent = `Duplicate target Workflow ID "${targetId}" in bundle.`;
          els.impPfReviewError.classList.remove('hidden');
          return;
        }
        seenTargets.add(key);
        const exists = state.workflows.some((w) => w.id.toLowerCase() === key);
        if (exists && !overwrite) {
          els.impPfReviewError.textContent = `Workflow "${targetId}" already exists. Rename it, skip it, or enable Overwrite.`;
          els.impPfReviewError.classList.remove('hidden');
          return;
        }
      }
      resolutions.push({ originalId, targetId, overwrite, skip });
    }

    els.impPfConfirm.disabled = true;
    els.impPfConfirm.textContent = 'Importing…';
    try {
      const res = await rpc('workflow.import', {
        input: importPreflightState.rawInput,
        resolutions
      });
      closeImportPreflightModal();
      await refreshWorkflowList();
      await showView('editor', res.id);
      const count = Array.isArray(res.importedIds) ? res.importedIds.length : 1;
      showToast(`Imported bundle "${res.name}" (${count} workflow(s))`);
    } catch (err) {
      els.impPfReviewError.textContent = err.message;
      els.impPfReviewError.classList.remove('hidden');
    } finally {
      els.impPfConfirm.disabled = false;
      els.impPfConfirm.textContent = 'Confirm Import';
    }
    return;
  }

  const targetId = els.impPfTargetId.value.trim();
  const overwrite = els.impPfOverwrite.checked;
  if (!SAFE_ID_RE.test(targetId)) {
    els.impPfReviewError.textContent = 'Target Workflow ID must be 1-64 chars: letters, digits, "-" or "_".';
    els.impPfReviewError.classList.remove('hidden');
    return;
  }
  els.impPfConfirm.disabled = true;
  els.impPfConfirm.textContent = 'Importing…';
  try {
    const res = await rpc('workflow.import', {
      input: importPreflightState.rawInput,
      targetId,
      overwrite
    });
    closeImportPreflightModal();
    await refreshWorkflowList();
    await showView('editor', res.id);
    showToast(`Imported "${res.name}"`);
  } catch (err) {
    els.impPfReviewError.textContent = err.message;
    els.impPfReviewError.classList.remove('hidden');
  } finally {
    els.impPfConfirm.disabled = false;
    els.impPfConfirm.textContent = 'Confirm Import';
  }
});

function openVariableDialog(existingKey = null) {
  const existing = existingKey && store.workflow ? store.workflow.variables[existingKey] : null;
  const formattedDefault = existing
    ? (existing.type === 'json' && typeof existing.default === 'object' && existing.default !== null
      ? JSON.stringify(existing.default)
      : String(existing.default ?? ''))
    : '';
  const curDir = existing && existing.direction ? existing.direction : 'local';
  openDialog({
    title: existing ? `Edit Variable "${existingKey}"` : 'Add Workflow Variable',
    confirmLabel: existing ? 'Save Variable' : 'Add Variable',
    bodyHtml: `
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Variable Name</label><input id="d-vname" class="input mono" value="${escapeHtml(existingKey || '')}" placeholder="e.g. maxLoops" /><div id="d-vname-err" class="field-hint hidden" style="color:var(--danger);margin-top:4px;"></div></div>
      <div class="resilience-grid">
        <div><label class="field-label" style="display:block;margin-bottom:5px;">Type</label>
          <select id="d-vtype" class="input">
            <option value="string" ${(!existing || existing.type === 'string') ? 'selected' : ''}>string</option>
            <option value="int" ${(existing && existing.type === 'int') ? 'selected' : ''}>int</option>
            <option value="float" ${(existing && existing.type === 'float') ? 'selected' : ''}>float</option>
            <option value="bool" ${(existing && existing.type === 'bool') ? 'selected' : ''}>bool</option>
            <option value="json" ${(existing && existing.type === 'json') ? 'selected' : ''}>json (object / array)</option>
          </select></div>
        <div><label class="field-label" style="display:block;margin-bottom:5px;">Contract Direction</label>
          <select id="d-vdir" class="input">
            <option value="local" ${curDir === 'local' ? 'selected' : ''}>local (internal)</option>
            <option value="input" ${curDir === 'input' ? 'selected' : ''}>input (caller passes)</option>
            <option value="output" ${curDir === 'output' ? 'selected' : ''}>output (returned)</option>
            <option value="inout" ${curDir === 'inout' ? 'selected' : ''}>inout (input + output)</option>
          </select></div>
      </div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Default Value</label><input id="d-vdef" class="input mono" value="${escapeHtml(formattedDefault)}" placeholder="e.g. {} or [] for json" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">HUD Label</label><input id="d-vlabel" class="input" value="${escapeHtml(existing ? (existing.label || existingKey) : '')}" placeholder="Optional display label" /></div>
      <div><label class="field-label" style="display:block;margin-bottom:5px;">Description (Optional)</label><input id="d-vdesc" class="input" value="${escapeHtml(existing ? (existing.description || '') : '')}" placeholder="Helpful hint for sub-workflow callers" /></div>
      <label class="switch-row"><span>Required Input (warn if unbound)</span><span class="switch"><input id="d-vreq" type="checkbox" ${(existing && existing.required) ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      <label class="switch-row"><span>Expose in Runner HUD</span><span class="switch"><input id="d-vexp" type="checkbox" ${(!existing || existing.exposed) ? 'checked' : ''} /><span class="switch-track"></span></span></label>
    `,
    onSubmit: (root) => {
      const name = root.querySelector('#d-vname').value.trim();
      const type = root.querySelector('#d-vtype').value;
      const direction = root.querySelector('#d-vdir').value;
      let defVal = root.querySelector('#d-vdef').value;
      const label = root.querySelector('#d-vlabel').value.trim();
      const description = root.querySelector('#d-vdesc').value.trim();
      const required = root.querySelector('#d-vreq').checked;
      const exposed = root.querySelector('#d-vexp').checked;
      if (!name) throw new Error('Variable name is required.');
      if (!isValidVariableName(name)) {
        throw new Error('Use letters, digits, and underscores only (cannot start with a digit or use reserved names like __proto__).');
      }
      if (type === 'json') {
        const trimmed = defVal.trim();
        if (trimmed === '') {
          defVal = {};
        } else {
          try {
            defVal = JSON.parse(trimmed);
          } catch (err) {
            throw new Error(`Invalid JSON default: ${err.message}`);
          }
        }
      }
      const varDef = { type, direction, default: defVal, exposed, required, label: label || name, description };
      if (existing) {
        if (!store.saveVariable(existingKey, name, varDef)) throw new Error(`Variable "${name}" already exists or is invalid.`);
      } else {
        if (!store.addVariable(name, varDef)) throw new Error(`Variable "${name}" already exists or is invalid.`);
      }
      refreshAfterVariableChange();
      showToast(existing ? `Updated "${name}"` : `Added variable "${name}"`);
    }
  });
  const nameInput = document.getElementById('d-vname');
  const nameErr = document.getElementById('d-vname-err');
  if (nameInput && nameErr) {
    const syncNameValidity = () => {
      const raw = nameInput.value.trim();
      const invalid = raw.length > 0 && !isValidVariableName(raw);
      nameErr.textContent = invalid
        ? 'Use letters, digits, and underscores only (cannot start with a digit or use __proto__/constructor/prototype).'
        : '';
      nameErr.classList.toggle('hidden', !invalid);
      nameInput.setAttribute('aria-invalid', invalid ? 'true' : 'false');
    };
    nameInput.addEventListener('input', syncNameValidity);
    syncNameValidity();
  }
}

function downloadJsonFile(id, jsonText) {
  const blob = new Blob([jsonText], { type: 'application/json' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `${id}.json`;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
  showToast(`Exported ${a.download}`);
}

function sanitizeWorkflowForExport(workflow, sanitize) {
  if (!workflow || typeof workflow !== 'object') return workflow;
  const copy = { ...workflow, triggersEnabled: false };
  delete copy.updatedAtUtc;
  if (sanitize && Array.isArray(workflow.triggers)) {
    copy.triggers = workflow.triggers.map((t) => {
      if (!t || typeof t !== 'object') return t;
      const next = { ...t };
      delete next.senderFilter;
      return next;
    });
  }
  return copy;
}

async function exportWorkflowById(id) {
  try {
    const sanitize = Boolean($('act-sanitize-share')?.checked);
    const res = await rpc('workflow.export', { id, sanitize });
    downloadJsonFile(res.id, res.json);
  } catch (err) {
    showToast(`Export failed: ${err.message}`);
  }
}

async function copyWorkflowJsonById(id) {
  try {
    const sanitize = Boolean($('act-sanitize-share')?.checked);
    const res = await rpc('workflow.export', { id, sanitize });
    copyText(res.json, `Copied JSON for "${id}"`);
  } catch (err) {
    showToast(`Copy failed: ${err.message}`);
  }
}

function copySelectedNodes(nodeIds = state.selectedNodeIds) {
  const ids = nodeIds ? Array.from(nodeIds) : [];
  if (ids.length === 0) return;
  const clip = store.copyNodes(ids);
  if (clip.nodes.length === 0) {
    showToast('Start node cannot be copied');
    return;
  }
  state.clipboard = clip;
  state.pasteCount = 0;
  showToast(
    clip.nodes.length === 1
      ? `Copied "${clip.nodes[0].label || clip.nodes[0].type}"`
      : `Copied ${clip.nodes.length} nodes`
  );
}

function duplicateSelectedNodes(nodeIds = state.selectedNodeIds) {
  const ids = nodeIds ? Array.from(nodeIds) : [];
  if (ids.length === 0) return;
  const res = store.duplicateNodes(ids, { x: 48, y: 48 });
  if (res.nodes.length === 0) {
    showToast('Start node cannot be duplicated');
    return;
  }
  const newIds = res.nodes.map((n) => n.id);
  setSelectedNodes(newIds, { openDrawer: newIds.length === 1 });
  renderCanvas();
  showToast(newIds.length === 1 ? 'Duplicated node' : `Duplicated ${newIds.length} nodes`);
}

function pasteClipboardNodes(canvasPos = null) {
  if (!state.clipboard || !Array.isArray(state.clipboard.nodes) || state.clipboard.nodes.length === 0 || !store.workflow) return;
  state.pasteCount += 1;
  let offset = { x: 48 * state.pasteCount, y: 48 * state.pasteCount };
  if (canvasPos) {
    const bounds = computeSelectionBounds(
      state.clipboard.nodes,
      state.clipboard.nodes.map((n) => n.id)
    );
    if (bounds) {
      offset = {
        x: Math.round(canvasPos.x - bounds.minX - Math.min(142, bounds.width / 2)),
        y: Math.round(canvasPos.y - bounds.minY - 40)
      };
    }
  }
  if (state.settings.snapToGrid) {
    offset = {
      x: Math.round(offset.x / 24) * 24,
      y: Math.round(offset.y / 24) * 24
    };
  }
  const res = store.pasteNodes(state.clipboard, offset);
  if (res.nodes.length > 0) {
    const newIds = res.nodes.map((n) => n.id);
    setSelectedNodes(newIds, { openDrawer: newIds.length === 1 });
    renderCanvas();
    showToast(
      newIds.length === 1
        ? `Pasted "${res.nodes[0].label || res.nodes[0].type}"`
        : `Pasted ${newIds.length} nodes`
    );
  }
}

function deleteSelectedNodes(nodeIds = state.selectedNodeIds) {
  const ids = nodeIds ? Array.from(nodeIds) : [];
  if (ids.length === 0) return;
  const res = store.deleteNodes(ids);
  if (res.deletedIds.length === 0) {
    if (res.skippedStart) showToast('Start node cannot be deleted');
    return;
  }
  if (state.inlineEditNodeId && res.deletedIds.includes(state.inlineEditNodeId)) {
    state.inlineEditNodeId = null;
  }
  setSelectedNodes([], { openDrawer: false });
  renderCanvas();
  const n = res.deletedIds.length;
  if (res.skippedStart) {
    showToast(`Deleted ${n} ${n === 1 ? 'node' : 'nodes'} (Start node kept)`);
  } else {
    showToast(n === 1 ? 'Deleted node' : `Deleted ${n} nodes`);
  }
}

function disconnectSelectedNodes(nodeIds = state.selectedNodeIds, { externalOnly = false } = {}) {
  const ids = nodeIds ? Array.from(nodeIds) : [];
  if (ids.length === 0) return;
  const removed = store.disconnectNodes(ids, { externalOnly });
  if (removed > 0) {
    if (state.selectedEdgeId && !store.getEdge(state.selectedEdgeId)) selectEdge(null);
    renderCanvas();
    showToast(`Disconnected ${removed} ${removed === 1 ? 'wire' : 'wires'}`);
  }
}

function alignSelectedNodes(mode) {
  closeAlignMenu();
  if (state.selectedNodeIds.size < 2) return;
  const changed = store.alignNodes(state.selectedNodeIds, mode, getNodeDimensions, {
    snapToGrid: state.settings.snapToGrid
  });
  if (changed) {
    renderCanvas();
    showToast('Aligned selected nodes');
  }
}

function tidySelectedNodes() {
  if (!store.workflow || state.selectedNodeIds.size < 2) return;
  if (state.inlineEditNodeId && state.selectedNodeIds.has(state.inlineEditNodeId)) {
    state.inlineEditNodeId = null;
    renderCanvas();
  }
  const positions = computeTidySelectionLayout(store.workflow, state.selectedNodeIds, getNodeDimensions, {
    snapToGrid: state.settings.snapToGrid
  });
  if (store.applyAutoLayout(positions, true)) {
    renderCanvas();
    showToast(`Tidied ${state.selectedNodeIds.size} selected nodes`);
  }
}

function populateWorkflowSelectOptions(targetId) {
  els.wfSelect.innerHTML = '';
  for (const w of state.workflows) {
    const opt = document.createElement('option');
    opt.value = w.id;
    opt.textContent = w.name;
    els.wfSelect.appendChild(opt);
  }
  const id = targetId || (state.workflows[0] && state.workflows[0].id);
  if (id) els.wfSelect.value = id;
  return id;
}

async function loadWorkflowById(id, { silent = false, syncFit = false } = {}) {
  try {
    const wf = await rpc('workflow.get', { id });
    state.activeWorkflowId = wf.id;
    populateWorkflowSelectOptions(wf.id);
    els.wfSelect.title = wf.name;
    store.load(wf);
    state.selectedNodeIds = new Set();
    state.selectedEdgeId = null;
    state.bendEditEdgeId = null;
    state.inlineEditNodeId = null;
    state.testPins = {};
    els.inspectorDrawer.classList.add('closed');
    els.edgeCustomizer.classList.add('hidden');
    els.selectionBar.classList.add('hidden');
    closeAlignMenu();
    closeQuickNodePicker();
    renderVariables();
    renderCanvas();
    applyRunStateIncremental();
    scheduleWatchWorkflow(true);
    await runValidation();
    if (state.settings.autoFitOnOpen) {
      if (syncFit) fitView();
      else requestAnimationFrame(() => fitView());
    }
    if (!silent) addLocalLog('INFO', `Loaded workflow "${wf.name}".`);
  } catch (err) {
    showToast(`Load failed: ${err.message}`);
  }
}

async function saveWorkflow() {
  if (!store.workflow) return false;
  try {
    await rpc('workflow.save', { workflow: store.workflow });
    store.markSaved();
    await refreshWorkflowList();
    await runValidation();
    addLocalLog('INFO', `Saved "${store.workflow.name}".`);
    showToast(`Saved "${store.workflow.name}"`);
    return true;
  } catch (err) {
    addLocalLog('ERROR', `Save failed: ${err.message}`);
    showToast(`Save failed: ${err.message}`);
    return false;
  }
}

function syncToolbar(_wf = null, changeKind = 'graph') {
  els.dirtyPill.classList.toggle('hidden', !store.isDirty);
  els.btnUndo.disabled = !store.canUndo;
  els.btnRedo.disabled = !store.canRedo;
  els.btnSave.disabled = !store.workflow;
  if (store.workflow) {
    const opt = els.wfSelect.querySelector(`option[value="${cssEscape(store.workflow.id)}"]`);
    if (opt && opt.textContent !== store.workflow.name) opt.textContent = store.workflow.name;
    els.wfSelect.title = store.workflow.name;
    if (state.connected && changeKind !== 'layout') {
      scheduleValidation();
      scheduleWatchWorkflow(false);
    }
  }
}
store.subscribe(syncToolbar);

// =============================================================================
// 15. Event Wiring
// =============================================================================

els.navDashWorkflows.addEventListener('click', () => showView('dashboard'));
els.navDashExecutions.addEventListener('click', () => showView('executions'));
els.navDashNodes.addEventListener('click', () => showView('nodes'));
els.execBtnRefresh.addEventListener('click', async () => { await refreshExecutionHistory(); showToast('Execution history refreshed'); });
els.execBtnClear.addEventListener('click', () => requestClearHistory(state.execWorkflowFilter));
els.execSearch.addEventListener('input', (e) => { state.execSearch = e.target.value; state.execPageLimit = 50; renderExecutionsView(); });
els.execWfFilter.addEventListener('change', (e) => { state.execWorkflowFilter = e.target.value; state.execPageLimit = 50; renderExecutionsView(); });
els.execRetentionPill.addEventListener('click', () => openSettingsModal('diagnostics'));
els.execBtnLoadMore.addEventListener('click', () => { state.execPageLimit += 50; renderExecutionsView(); });
document.querySelectorAll('[data-exec-stat]').forEach((btn) => {
  btn.addEventListener('click', () => { state.execStatusFilter = btn.dataset.execStat; state.execPageLimit = 50; renderExecutionsView(); });
});
document.querySelectorAll('[data-exec-filter]').forEach((btn) => {
  btn.addEventListener('click', () => { state.execStatusFilter = btn.dataset.execFilter; state.execPageLimit = 50; renderExecutionsView(); });
});
els.navDashEditor.addEventListener('click', () => showView('editor', state.activeWorkflowId));
els.navDashSettings.addEventListener('click', () => openSettingsModal());
els.nodesSearch.addEventListener('input', (e) => {
  state.nodesSearch = e.target.value;
  state.searchCollapsedNodeGroups.clear();
  renderNodesCatalog();
});
els.btnNodesToggleAll.addEventListener('click', () => {
  const isSearching = state.nodesSearch.trim().length > 0;
  const activeCollapsed = isSearching ? state.searchCollapsedNodeGroups : state.collapsedNodeGroups;
  const catalog = groupNodeCatalog(state.schemas, { search: state.nodesSearch, category: state.nodesCategory, includeStart: true });
  const allCollapsed = catalog.groups.length > 0 && catalog.groups.every((g) => activeCollapsed.has(g.id));
  if (allCollapsed) catalog.groups.forEach((g) => activeCollapsed.delete(g.id));
  else catalog.groups.forEach((g) => activeCollapsed.add(g.id));
  renderNodesCatalog();
});
els.btnOpenExprRef.addEventListener('click', () => openExprRefDrawer());
els.btnPaletteOpenGuide.addEventListener('click', () => showView('nodes'));
els.btnInspHelp.addEventListener('click', () => {
  const node = store.getNode(getSingleSelectedNodeId());
  if (node && state.schemaById.has(node.type)) openNodeDetailDrawer(node.type);
  else showToast('No reference metadata for Ghost Node');
});

// Node Detail Drawer
document.querySelectorAll('[data-nd-tab]').forEach((btn) => {
  btn.addEventListener('click', () => {
    state.detailTab = btn.dataset.ndTab || 'overview';
    renderNodeDetailDrawer();
  });
});
els.btnCloseNd.addEventListener('click', closeNodeDetailDrawer);
els.nodeDetailBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.nodeDetailBackdrop) closeNodeDetailDrawer(); });
els.ndTypeCopy.addEventListener('click', () => { if (state.detailNodeTypeId) copyText(state.detailNodeTypeId); });
els.btnNdCopyType.addEventListener('click', () => { if (state.detailNodeTypeId) copyText(state.detailNodeTypeId); });
els.btnNdAddCanvas.addEventListener('click', async () => {
  const schema = state.schemaById.get(state.detailNodeTypeId);
  if (!schema || schema.typeId === 'core.start') return;
  closeNodeDetailDrawer({ restoreFocus: false });
  await addSchemaToCanvasFromCatalog(schema);
});

// Expressions Reference Drawer
els.btnCloseExprRef.addEventListener('click', closeExprRefDrawer);
els.exprRefBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.exprRefBackdrop) closeExprRefDrawer(); });
els.exprRefSearch.addEventListener('input', (e) => { state.exprRefSearch = e.target.value; renderExprRefList(); });
els.btnBackDashboard.addEventListener('click', () => showView('dashboard'));
els.dashBtnRefresh.addEventListener('click', () => refreshWorkflowList().then(() => showToast('Refreshed workflows')));
if (els.dashBtnTemplates) els.dashBtnTemplates.addEventListener('click', openTemplatesModal);
els.dashBtnNew.addEventListener('click', openNewWorkflowDialog);
els.dashBtnImport.addEventListener('click', openImportDialog);
els.dashSearch.addEventListener('input', (e) => { state.dashSearch = e.target.value; renderDashboard(); });
els.dashSort.addEventListener('change', (e) => { state.dashSort = e.target.value; renderDashboard(); });
els.dashViewList.addEventListener('click', () => { state.dashView = 'list'; renderDashboard(); });
els.dashViewGrid.addEventListener('click', () => { state.dashView = 'grid'; renderDashboard(); });
document.querySelectorAll('[data-stat-filter], [data-dash-filter]').forEach((btn) => {
  btn.addEventListener('click', () => {
    state.dashFilter = btn.dataset.statFilter || btn.dataset.dashFilter || 'all';
    renderDashboard();
  });
});

els.wfSelect.addEventListener('change', () => {
  const nextId = els.wfSelect.value;
  if (!nextId) return;
  if (store.workflow && store.workflow.id !== nextId && store.isDirty) {
    els.wfSelect.value = store.workflow.id;
    openUnsavedChangesModal(nextId, () => {
      clearSubWorkflowBreadcrumbs();
      return loadWorkflowById(nextId);
    });
    return;
  }
  clearSubWorkflowBreadcrumbs();
  loadWorkflowById(nextId);
});
els.btnSave.addEventListener('click', saveWorkflow);
els.btnWfMenu.addEventListener('click', (e) => { e.stopPropagation(); els.wfMenu.classList.toggle('hidden'); });
window.addEventListener('click', (e) => {
  els.wfMenu.classList.add('hidden');
  closeContextMenu();
  closeAlignMenu();
  const target = e.target instanceof Element ? e.target : e.target?.parentElement;
  if (state.quickPicker && (!target || !target.closest('#quick-node-picker'))) {
    closeQuickNodePicker();
  }
});
const actSanitizeWrap = $('act-sanitize-share-wrap');
if (actSanitizeWrap) actSanitizeWrap.addEventListener('click', (e) => e.stopPropagation());
$('act-new').addEventListener('click', openNewWorkflowDialog);
$('act-rename').addEventListener('click', openRenameWorkflowDialog);
$('act-duplicate-wf').addEventListener('click', () => { if (store.workflow) duplicateWorkflowById(store.workflow.id); });
$('act-import').addEventListener('click', openImportDialog);
$('act-export').addEventListener('click', () => {
  if (!store.workflow) return;
  const sanitize = Boolean($('act-sanitize-share')?.checked);
  downloadJsonFile(store.workflow.id, JSON.stringify(sanitizeWorkflowForExport(store.workflow, sanitize), null, 2));
});
$('act-copy-json').addEventListener('click', () => {
  if (!store.workflow) return;
  const sanitize = Boolean($('act-sanitize-share')?.checked);
  copyText(JSON.stringify(sanitizeWorkflowForExport(store.workflow, sanitize), null, 2), 'Copied workflow JSON');
});
$('act-copy-share-code').addEventListener('click', () => { if (store.workflow) copyWorkflowShareCode(store.workflow.id); });
$('act-copy-bundle-code')?.addEventListener('click', () => { if (store.workflow) copyWorkflowBundleCode(store.workflow.id); });
$('act-backups').addEventListener('click', () => openVersionBackupsModal());
$('act-delete').addEventListener('click', (e) => { if (store.workflow) requestDeleteWorkflow(store.workflow, e); });

// Run Controls
els.btnRun.addEventListener('click', () => startRun({ singleStep: false, dryRun: false }));
if (els.btnDryRun) els.btnDryRun.addEventListener('click', () => startRun({ singleStep: false, dryRun: true }));
els.btnStep.addEventListener('click', () => {
  state.selectedCallStackIndex = null;
  startRun({ singleStep: true, dryRun: false });
});
if (els.btnStepInto) {
  els.btnStepInto.addEventListener('click', async () => {
    state.selectedCallStackIndex = null;
    const st = String((state.run && state.run.status) || 'idle').toLowerCase();
    if (st === 'paused' || st === 'running') {
      try {
        await rpc('run.stepInto');
      } catch (err) {
        showToast(`Step Into failed: ${err.message}`);
      }
      return;
    }
    startRun({ singleStep: true, dryRun: false });
  });
}
if (els.btnStepOut) {
  els.btnStepOut.addEventListener('click', async () => {
    state.selectedCallStackIndex = null;
    try {
      await rpc('run.stepOut');
    } catch (err) {
      showToast(`Step Out failed: ${err.message}`);
    }
  });
}
els.btnPause.addEventListener('click', async () => {
  const st = String((state.run && state.run.status) || 'idle').toLowerCase();
  try {
    if (st === 'running') await rpc('run.pause');
    else if (st === 'paused') await rpc('run.resume');
  } catch (err) {
    showToast(err.message);
  }
});
els.btnStop.addEventListener('click', async () => {
  try {
    await rpc('run.stop');
  } catch (err) {
    showToast(err.message);
  }
});

// Theme & Settings
els.btnTheme.addEventListener('click', toggleThemeAndSync);
els.btnThemeDash.addEventListener('click', toggleThemeAndSync);
els.btnSettings.addEventListener('click', () => openSettingsModal());
document.querySelectorAll('[data-settings-tab]').forEach((btn) => {
  btn.addEventListener('click', () => {
    state.settingsTab = btn.dataset.settingsTab;
    renderSettingsModal();
    if (state.settingsTab === 'extensions') refreshExtensions();
  });
});
const closeSettingsModal = () => els.settingsBackdrop.classList.add('hidden');
els.btnSettingsClose.addEventListener('click', closeSettingsModal);
els.btnSettingsCancel.addEventListener('click', closeSettingsModal);
els.settingsBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.settingsBackdrop) closeSettingsModal(); });
els.btnSettingsReset.addEventListener('click', async () => {
  if (state.connected) {
    try {
      const reset = await rpc('settings.reset');
      state.settingsDraft = normalizeSettings(reset, DEFAULT_STUDIO_SETTINGS);
      applyServerSettings(reset);
      renderSettingsModal();
      showToast('Settings reset to defaults');
      return;
    } catch (err) {
      showToast(`Reset failed: ${err.message}`);
      return;
    }
  }
  state.settingsDraft = { ...DEFAULT_STUDIO_SETTINGS };
  renderSettingsModal();
});
els.btnSettingsSave.addEventListener('click', async () => {
  try {
    const { watchedItemIds: _omitWatched, ...settingsPatch } = state.settingsDraft || {};
    const saved = state.connected
      ? await rpc('settings.update', { settings: settingsPatch })
      : normalizeSettings({ ...state.settings, ...settingsPatch }, DEFAULT_STUDIO_SETTINGS);
    applyServerSettings(saved);
    closeSettingsModal();
    showToast('Plugin settings saved');
  } catch (err) {
    showToast(`Save failed: ${err.message}`);
  }
});

// Left Dock
els.tabNodes.addEventListener('click', () => openLeftDock('nodes'));
els.tabVars.addEventListener('click', () => openLeftDock('vars'));
els.tabGame.addEventListener('click', () => openLeftDock('game'));
els.btnDockClose.addEventListener('click', closeLeftDock);
els.btnDockOpen.addEventListener('click', () => openLeftDock('nodes'));
els.btnDockOpenVars.addEventListener('click', () => openLeftDock('vars'));
els.btnDockOpenGame.addEventListener('click', () => openLeftDock('game'));
els.paletteSearch.addEventListener('input', () => {
  state.searchCollapsedPaletteGroups.clear();
  renderPalette();
});
els.btnAddVar.addEventListener('click', () => openVariableDialog(null));
els.btnGsRefresh.addEventListener('click', async () => {
  try {
    state.game = await rpc('game.status');
    renderGameStatePanel();
    showToast('Refreshed GameStateSnapshot');
  } catch (err) {
    showToast(err.message);
  }
});
if (els.gsSearch) {
  els.gsSearch.addEventListener('input', (e) => {
    state.gameStateSearch = e.target.value;
    renderGameStatePanel();
  });
}

// Clickable Bridge Status Pill Reconnect
if (els.wsPill) {
  const triggerBridgeReconnect = () => {
    if (!state.connected) {
      wsClient.reconnectNow();
    }
  };
  els.wsPill.addEventListener('click', triggerBridgeReconnect);
  els.wsPill.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      triggerBridgeReconnect();
    }
  });
}

// Console Drawer
els.consolePill.addEventListener('click', toggleConsoleDrawer);
els.btnCloseConsole.addEventListener('click', closeConsoleDrawer);
els.valChip.addEventListener('click', () => openConsoleDrawer('val'));
els.ctabLogs.addEventListener('click', () => { state.consoleTab = 'logs'; syncConsoleDrawer(); });
els.ctabVal.addEventListener('click', () => { state.consoleTab = 'val'; syncConsoleDrawer(); });
els.ctabHistory.addEventListener('click', () => {
  state.consoleTab = 'history';
  syncConsoleDrawer();
  if (state.connected) {
    refreshExecutionHistory().catch(() => {});
  }
});
els.btnClearLogs.addEventListener('click', async () => {
  state.logs = [];
  state.logsDirty = false;
  els.consoleLastMsg.textContent = 'Logs cleared.';
  renderLogs();
  if (state.connected) {
    rpc('logs.clear').catch(() => {});
  }
});
if (els.consoleLogsToolbar) {
  els.consoleLogsToolbar.querySelectorAll('[data-log-level]').forEach((btn) => {
    btn.addEventListener('click', () => {
      state.logLevelFilter = btn.dataset.logLevel || 'all';
      els.consoleLogsToolbar.querySelectorAll('[data-log-level]').forEach((b) => {
        b.classList.toggle('active', (b.dataset.logLevel || 'all') === state.logLevelFilter);
      });
      renderLogs();
    });
  });
}
if (els.consoleLogSearch) {
  els.consoleLogSearch.addEventListener('input', (e) => {
    state.logSearch = e.target.value || '';
    renderLogs();
  });
}
if (els.btnCopyLogs) {
  els.btnCopyLogs.addEventListener('click', async () => {
    const filtered = filterLogEntries(state.logs, state.logLevelFilter, state.logSearch);
    const text = formatLogsForClipboard(filtered);
    if (!text) {
      showToast('No matching logs to copy.');
      return;
    }
    try {
      await navigator.clipboard.writeText(text);
      showToast(`Copied ${filtered.length} log line(s).`);
    } catch {
      showToast('Clipboard copy failed.');
    }
  });
}

// Edge Customizer
els.edgeStyleTabs.querySelectorAll('[data-edge-style]').forEach((btn) => {
  btn.addEventListener('click', () => {
    if (!state.selectedEdgeId) return;
    store.updateEdge(state.selectedEdgeId, { routing: btn.dataset.edgeStyle });
    renderEdgeCustomizer();
    renderEdges();
  });
});
els.edgeLoopSideTabs.querySelectorAll('[data-loop-side]').forEach((btn) => {
  btn.addEventListener('click', () => {
    if (!state.selectedEdgeId) return;
    store.updateEdge(state.selectedEdgeId, { loopSide: btn.dataset.loopSide, bend: null });
    renderEdgeCustomizer();
    renderEdges();
  });
});
els.btnEdgeAbove.addEventListener('click', () => {
  const ed = state.selectedEdgeId && store.getEdge(state.selectedEdgeId);
  if (!ed) return;
  const isLoop = computeBackEdgeIds(store.workflow).has(ed.id);
  const pinned = isEdgePinnedAbove(ed, isLoop, state.settings.floatLoopEdgesAboveNodes);
  store.updateEdge(ed.id, { aboveNodes: !pinned });
  renderEdgeCustomizer();
  renderEdges();
});
els.btnEdgeLabel.addEventListener('click', () => { if (state.selectedEdgeId) openEdgeLabelDialog(state.selectedEdgeId); });
els.btnEdgeBend.addEventListener('click', () => { if (state.selectedEdgeId) toggleEdgeBendEdit(state.selectedEdgeId); });
els.btnEdgeReset.addEventListener('click', () => {
  if (!state.selectedEdgeId) return;
  store.updateEdge(state.selectedEdgeId, { bend: null });
  renderEdgeCustomizer();
  renderEdges();
  showToast('Reset wire bend');
});
els.btnEdgeDelete.addEventListener('click', () => {
  if (!state.selectedEdgeId) return;
  if (store.deleteEdge(state.selectedEdgeId)) { selectEdge(null); renderCanvas(); showToast('Disconnected wire'); }
});
els.btnEdgeClose.addEventListener('click', () => selectEdge(null));

// Shared Quick Node Picker Popover
els.quickNodePicker.addEventListener('pointerdown', (e) => e.stopPropagation());
els.quickNodePicker.addEventListener('click', (e) => e.stopPropagation());
els.quickPickerSearch.addEventListener('input', () => renderQuickNodePickerList());
els.quickPickerSearch.addEventListener('keydown', (e) => {
  if (!state.quickPicker) return;
  if (e.key === 'ArrowDown') {
    e.preventDefault();
    setQuickPickerActiveIndex(state.quickPicker.activeIndex + 1);
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    setQuickPickerActiveIndex(state.quickPicker.activeIndex - 1);
  } else if (e.key === 'Enter') {
    e.preventDefault();
    const active = state.quickPicker.flatItems[state.quickPicker.activeIndex];
    selectQuickPickerEntry(active);
  } else if (e.key === 'Escape') {
    e.preventDefault();
    closeQuickNodePicker();
  }
});

// Inspector & Studio Modal
document.querySelectorAll('[data-insp-tab]').forEach((tab) => {
  tab.addEventListener('click', () => { state.inspectorTab = tab.dataset.inspTab; renderInspector(); });
});
els.btnCloseInsp.addEventListener('click', () => selectNode(null, false));
els.btnExpandStudio.addEventListener('click', () => {
  const singleId = getSingleSelectedNodeId();
  if (singleId) openStudioModal(singleId);
});
els.btnDupNode.addEventListener('click', () => duplicateSelectedNodes());
els.btnDelNode.addEventListener('click', () => deleteSelectedNodes());
els.btnStudioClose.addEventListener('click', () => els.studioBackdrop.classList.add('hidden'));
els.studioBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.studioBackdrop) els.studioBackdrop.classList.add('hidden'); });
els.btnStudioTest.addEventListener('click', () => { const n = store.getNode(getSingleSelectedNodeId()); if (n) testSingleNode(n); });

// Multi-Selection Floating Action Bar
els.btnSelCopy.addEventListener('click', () => copySelectedNodes());
els.btnSelDup.addEventListener('click', () => duplicateSelectedNodes());
els.btnSelAlign.addEventListener('click', (e) => {
  e.stopPropagation();
  closeContextMenu();
  const isHidden = els.selAlignMenu.classList.toggle('hidden');
  els.btnSelAlign.setAttribute('aria-expanded', String(!isHidden));
});
els.selAlignMenu.querySelectorAll('[data-align-mode]').forEach((btn) => {
  btn.addEventListener('click', (e) => {
    e.stopPropagation();
    alignSelectedNodes(btn.dataset.alignMode);
  });
});
els.btnSelTidy.addEventListener('click', () => tidySelectedNodes());
els.btnSelDisconnect.addEventListener('click', () => disconnectSelectedNodes());
if (els.btnSelMute) els.btnSelMute.addEventListener('click', () => toggleMuteSelectedNodes());
if (els.btnSelExtract) {
  els.btnSelExtract.addEventListener('click', () => {
    const check = canOfferExtractSubWorkflow(store.workflow, state.selectedNodeIds);
    if (!check.ok) {
      showToast(check.reason || 'Select a single-entry, single-exit subgraph to extract.');
      return;
    }
    openExtractSubWorkflowModal(check.nodeIds);
  });
}
els.btnSelDelete.addEventListener('click', () => deleteSelectedNodes());

// Inline Extract Selection to Sub-Workflow Modal
let extractSubwfState = null;

function closeExtractSubWorkflowModal() {
  extractSubwfState = null;
  if (els.extractSubwfBackdrop) els.extractSubwfBackdrop.classList.add('hidden');
  if (els.extSubError) els.extSubError.classList.add('hidden');
}

function renderExtractSubWorkflowPreview(previewRes, nodeCount) {
  if (!els.extSubPreview) return;
  if (!previewRes || !previewRes.ok) {
    const msg = (previewRes && previewRes.error) || 'Unable to preview extracted contract.';
    els.extSubPreview.innerHTML = `<div class="extract-subwf-note" style="color:var(--danger-text);">${escapeHtml(msg)}</div>`;
    return;
  }

  const inputs = Array.isArray(previewRes.inferredInputs) ? previewRes.inferredInputs : [];
  const outputs = Array.isArray(previewRes.inferredOutputs) ? previewRes.inferredOutputs : [];
  const inouts = Array.isArray(previewRes.inferredInOuts) ? previewRes.inferredInOuts : [];

  const renderChips = (items, badgeClass, emptyText) => {
    if (items.length === 0) return `<span class="extract-subwf-note">${escapeHtml(emptyText)}</span>`;
    return items.map((v) => `<span class="var-dir-badge ${badgeClass}">${escapeHtml(v)}</span>`).join('');
  };

  const noneText = t('subwf.none', null, 'None');
  els.extSubPreview.innerHTML = `
    <div class="extract-subwf-row">
      <span class="extract-subwf-label">${escapeHtml(t('subwf.selectedNodes', null, 'Selected Nodes:'))}</span>
      <span class="wf-contract-chip">${nodeCount} node${nodeCount === 1 ? '' : 's'}</span>
    </div>
    <div class="extract-subwf-row">
      <span class="extract-subwf-label">${escapeHtml(t('subwf.inferredInputs', null, 'Inferred Inputs:'))}</span>
      ${renderChips(inputs, '', noneText)}
    </div>
    <div class="extract-subwf-row">
      <span class="extract-subwf-label">${escapeHtml(t('subwf.inferredOutputs', null, 'Inferred Outputs:'))}</span>
      ${renderChips(outputs, 'is-output', noneText)}
    </div>
    ${inouts.length > 0 ? `
      <div class="extract-subwf-row">
        <span class="extract-subwf-label">${escapeHtml(t('subwf.inferredInOuts', null, 'Inferred In/Out:'))}</span>
        ${renderChips(inouts, 'is-inout', noneText)}
      </div>` : ''}
  `;
}

async function openExtractSubWorkflowModal(nodeIds) {
  const wf = store.workflow;
  if (!wf || !Array.isArray(nodeIds) || nodeIds.length === 0) return;

  closeContextMenu();
  closeAlignMenu();

  const defaultName = `${wf.name} Sub-Step`;
  const defaultId = slugifyWorkflowId(`${wf.id}-sub`);
  extractSubwfState = { nodeIds: [...nodeIds], idTouched: false, previewOk: false };

  els.extSubName.value = defaultName;
  els.extSubId.value = defaultId;
  els.extSubError.classList.add('hidden');
  els.extSubConfirm.disabled = true;
  els.extSubPreview.innerHTML = `<div class="extract-subwf-note">${escapeHtml(t('subwf.analyzing', null, 'Analyzing variable flow & boundaries…'))}</div>`;
  els.extractSubwfBackdrop.classList.remove('hidden');
  els.extSubName.focus();
  els.extSubName.select();

  try {
    const preview = await rpc('workflow.extractSubWorkflow', {
      workflow: wf,
      nodeIds,
      newName: defaultName,
      preview: true
    });
    if (!extractSubwfState) return;
    if (preview && preview.suggestedId && !extractSubwfState.idTouched) {
      els.extSubId.value = preview.suggestedId;
    }
    renderExtractSubWorkflowPreview(preview, nodeIds.length);
    extractSubwfState.previewOk = Boolean(preview && preview.ok);
    els.extSubConfirm.disabled = !extractSubwfState.previewOk;
    if (!extractSubwfState.previewOk && preview && preview.error) {
      els.extSubError.textContent = preview.error;
      els.extSubError.classList.remove('hidden');
    }
  } catch (err) {
    if (!extractSubwfState) return;
    els.extSubError.textContent = (err && err.message) ? err.message : String(err);
    els.extSubError.classList.remove('hidden');
    els.extSubConfirm.disabled = true;
  }
}

if (els.extSubClose) els.extSubClose.addEventListener('click', closeExtractSubWorkflowModal);
if (els.extSubCancel) els.extSubCancel.addEventListener('click', closeExtractSubWorkflowModal);
if (els.extractSubwfBackdrop) {
  els.extractSubwfBackdrop.addEventListener('mousedown', (e) => {
    if (e.target === els.extractSubwfBackdrop) closeExtractSubWorkflowModal();
  });
}
if (els.extSubName) {
  els.extSubName.addEventListener('input', () => {
    if (extractSubwfState && !extractSubwfState.idTouched) {
      els.extSubId.value = slugifyWorkflowId(els.extSubName.value);
    }
  });
}
if (els.extSubId) {
  els.extSubId.addEventListener('input', () => {
    if (extractSubwfState) extractSubwfState.idTouched = true;
  });
}
if (els.extSubConfirm) {
  els.extSubConfirm.addEventListener('click', async () => {
    if (!extractSubwfState || !store.workflow) return;
    const newName = els.extSubName.value.trim();
    const newId = els.extSubId.value.trim();
    els.extSubError.classList.add('hidden');

    if (!newName) {
      els.extSubError.textContent = 'Sub-workflow name cannot be empty.';
      els.extSubError.classList.remove('hidden');
      return;
    }
    if (!SAFE_ID_RE.test(newId)) {
      els.extSubError.textContent = 'Sub-workflow ID must be 1-64 chars: letters, digits, "-" or "_".';
      els.extSubError.classList.remove('hidden');
      return;
    }

    els.extSubConfirm.disabled = true;
    els.extSubConfirm.textContent = t('subwf.extracting', null, 'Extracting…');
    try {
      const res = await rpc('workflow.extractSubWorkflow', {
        workflow: store.workflow,
        nodeIds: extractSubwfState.nodeIds,
        newId,
        newName,
        preview: false
      });

      if (!res || !res.parentWorkflow || !res.childWorkflow) {
        throw new Error('Extraction did not return updated parent and child workflows.');
      }

      // Apply parent replacement as 1 atomic undo step (Ctrl+Z restores the pre-extraction parent).
      store.replaceWorkflowGraph(res.parentWorkflow, true);
      closeExtractSubWorkflowModal();
      setSelectedNodes(res.createdCallNodeId ? [res.createdCallNodeId] : [], { openDrawer: Boolean(res.createdCallNodeId) });
      renderCanvas();
      renderVariables();
      await refreshWorkflowList();
      if (res.createdCallNodeId) {
        renderInspector();
      }
      scheduleValidate();
      showToast(`Extracted "${res.childWorkflow.name}" (${res.childWorkflow.id}). Ctrl+Z restores parent (child stays saved).`);
    } catch (err) {
      els.extSubError.textContent = (err && err.message) ? err.message : String(err);
      els.extSubError.classList.remove('hidden');
    } finally {
      els.extSubConfirm.disabled = false;
      els.extSubConfirm.textContent = t('subwf.extractButton', null, 'Extract Sub-workflow');
    }
  });
}

// Dialog
els.dialogClose.addEventListener('click', closeDialog);
els.dialogCancel.addEventListener('click', closeDialog);
els.dialogSecondary.addEventListener('click', async () => {
  if (!state.dialogSecondaryAction) return;
  try {
    await state.dialogSecondaryAction();
  } catch (err) {
    els.dialogError.textContent = (err && err.message) ? err.message : String(err);
    els.dialogError.classList.remove('hidden');
  }
});
els.dialogBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.dialogBackdrop) closeDialog(); });

// Keyboard Shortcut Reference Sheet Modal ('?')
els.btnShortcuts.addEventListener('click', () => openShortcutsModal());
els.btnShortcutsClose.addEventListener('click', closeShortcutsModal);
els.shortcutsBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.shortcutsBackdrop) closeShortcutsModal(); });

// Unsaved-Changes Browser Close / Refresh Guardrail
window.addEventListener('beforeunload', (e) => {
  if (store.isDirty) {
    e.preventDefault();
    e.returnValue = '';
  }
});
els.dialogConfirm.addEventListener('click', (e) => { if (state.dialogRequireCtrl) setCtrlHeld(e.ctrlKey); });
els.dialogForm.addEventListener('submit', async (e) => {
  e.preventDefault();
  const submittedFn = state.dialogSubmit;
  if (!submittedFn) { closeDialog(); return; }
  if (state.dialogRequireCtrl && !state.ctrlHeld) {
    els.dialogError.textContent = 'Hold Ctrl while clicking Delete to confirm.';
    els.dialogError.classList.remove('hidden');
    return;
  }
  els.dialogError.classList.add('hidden');
  try {
    await submittedFn(els.dialogContent);
    if (state.dialogSubmit === submittedFn) closeDialog();
  } catch (err) {
    els.dialogError.textContent = (err && err.message) ? err.message : String(err);
    els.dialogError.classList.remove('hidden');
  }
});

// Canvas Tool Mode (Select [V] | Pan [H]) & Pointer Capture Helpers
function syncCanvasToolMode() {
  const handActive = isHandModeActive();
  if (els.stageContainer) {
    els.stageContainer.classList.toggle('is-hand-mode', handActive);
  }
  if (els.btnToolSelect && els.btnToolPan) {
    els.btnToolSelect.classList.toggle('active', !handActive);
    els.btnToolSelect.setAttribute('aria-selected', !handActive ? 'true' : 'false');
    els.btnToolPan.classList.toggle('active', handActive);
    els.btnToolPan.setAttribute('aria-selected', handActive ? 'true' : 'false');
  }
}

function setCanvasTool(tool) {
  state.canvasTool = tool === 'pan' ? 'pan' : 'select';
  syncCanvasToolMode();
}

function clientToCanvas(clientX, clientY) {
  const stageRect = els.canvasStage.getBoundingClientRect();
  return {
    x: (clientX - stageRect.left) / state.zoom,
    y: (clientY - stageRect.top) / state.zoom
  };
}

function captureStagePointer(pointerId) {
  if (typeof pointerId !== 'number') return;
  try {
    els.stageContainer.setPointerCapture(pointerId);
  } catch {
    // Ignore synthetic or detached pointer capture errors.
  }
}

function releaseStagePointer(pointerId) {
  if (typeof pointerId !== 'number') return;
  try {
    if (els.stageContainer.hasPointerCapture(pointerId)) {
      els.stageContainer.releasePointerCapture(pointerId);
    }
  } catch {
    // Ignore pointer capture release errors.
  }
}

function startCanvasPan(e) {
  closeContextMenu();
  closeAlignMenu();
  state.panning = {
    pointerId: e.pointerId,
    startX: e.clientX,
    startY: e.clientY,
    origX: state.pan.x,
    origY: state.pan.y
  };
  els.stageContainer.classList.add('is-panning');
  captureStagePointer(e.pointerId);
}

function zoomAtClientPoint(clientX, clientY, factor) {
  const rect = els.stageContainer.getBoundingClientRect();
  const mx = clientX - rect.left;
  const my = clientY - rect.top;
  const oldZoom = state.zoom;
  const nextZoom = Math.min(1.8, Math.max(0.35, Math.round(oldZoom * factor * 100) / 100));
  if (nextZoom === oldZoom) return;
  state.pan.x = Math.round(mx - (mx - state.pan.x) * (nextZoom / oldZoom));
  state.pan.y = Math.round(my - (my - state.pan.y) * (nextZoom / oldZoom));
  state.zoom = nextZoom;
  applyStageTransform();
}

function finishActivePointerInteraction(e = null, canceled = false) {
  if (state.draggingNodes) {
    const d = state.draggingNodes;
    state.draggingNodes = null;
    for (const item of d.items) item.cardEl.classList.remove('is-dragging');
    releaseStagePointer(d.pointerId);
    cancelPendingEdgeUpdates();
    invalidateDragGeometryCache();
    if (d.moved) {
      store.commitSnapshot();
      renderEdges();
      scheduleRenderMinimap();
    } else if (!canceled && d.collapseTargetId) {
      selectNode(d.collapseTargetId, true);
    }
  }

  if (state.marquee) {
    const m = state.marquee;
    state.marquee = null;
    els.selectionMarquee.classList.add('hidden');
    els.stageContainer.classList.remove('is-marquee');
    releaseStagePointer(m.pointerId);
    if (canceled) {
      setSelectedNodes(m.baseSelection, { openDrawer: m.baseSelection.size === 1 });
    } else if (m.active) {
      const finalIds = Array.from(state.selectedNodeIds);
      setSelectedNodes(finalIds, { openDrawer: finalIds.length === 1 });
    } else if (!m.additive) {
      const hadInline = Boolean(state.inlineEditNodeId);
      if (hadInline) state.inlineEditNodeId = null;
      selectEdge(null);
      setSelectedNodes([], { openDrawer: false });
      if (hadInline) renderCanvas();
    }
  }

  if (state.pendingEdgeHitDrag) {
    const ph = state.pendingEdgeHitDrag;
    state.pendingEdgeHitDrag = null;
    releaseStagePointer(ph.pointerId);
    if (!canceled) {
      selectEdge(ph.edgeId);
    }
  }

  if (state.draggingEdgeBend) {
    const b = state.draggingEdgeBend;
    state.draggingEdgeBend = null;
    releaseStagePointer(b.pointerId);
    cancelPendingEdgeUpdates();
    store.commitSnapshot();
    renderEdges();
    renderEdgeCustomizer();
  }

  if (state.panning) {
    const p = state.panning;
    state.panning = null;
    els.stageContainer.classList.remove('is-panning');
    releaseStagePointer(p.pointerId);
  }

  if (state.draggingAnnotation) {
    const a = state.draggingAnnotation;
    state.draggingAnnotation = null;
    releaseStagePointer(a.pointerId);
    cancelPendingEdgeUpdates();
    invalidateDragGeometryCache();
    store.commitSnapshot();
    renderAnnotations();
    renderEdges();
    renderMinimap();
  }

  if (state.resizingAnnotation) {
    const r = state.resizingAnnotation;
    state.resizingAnnotation = null;
    releaseStagePointer(r.pointerId);
    store.commitSnapshot();
    renderAnnotations();
    renderMinimap();
  }

  if (state.draggingMinimap) {
    const dm = state.draggingMinimap;
    state.draggingMinimap = null;
    if (els.minimapSvg && els.minimapSvg.hasPointerCapture && els.minimapSvg.hasPointerCapture(dm.pointerId)) {
      els.minimapSvg.releasePointerCapture(dm.pointerId);
    }
  }

  if (state.connectingFrom) {
    const src = state.connectingFrom;
    state.connectingFrom = null;
    releaseStagePointer(src.pointerId);
    cancelPendingEdgeUpdates();
    clearDraftWire();
    if (!canceled && e && Number.isFinite(e.clientX) && Number.isFinite(e.clientY)) {
      const hitEl = document.elementFromPoint(e.clientX, e.clientY);
      const dot = hitEl && hitEl.closest ? hitEl.closest('.port-dot') : null;
      if (dot) {
        if (src.dir === 'out' && dot.dataset.dir === 'in') {
          if (store.connect(src.nodeId, src.port, dot.dataset.node, dot.dataset.port)) {
            renderCanvas();
            return;
          }
        } else if (src.dir === 'in' && dot.dataset.dir === 'out') {
          if (store.connect(dot.dataset.node, dot.dataset.port, src.nodeId, src.port)) {
            renderCanvas();
            return;
          }
        }
      }
    }
    renderEdges();
  }
}

// Bottom Canvas Toolbar
function syncAfterHistoryJump() {
  closeQuickNodePicker();
  pruneInvalidSelection();
  if (state.selectedEdgeId && !store.getEdge(state.selectedEdgeId)) state.selectedEdgeId = null;
  if (state.bendEditEdgeId && !store.getEdge(state.bendEditEdgeId)) state.bendEditEdgeId = null;
  if (state.inlineEditNodeId && !store.getNode(state.inlineEditNodeId)) state.inlineEditNodeId = null;
  if (state.editingAnnotationId && !store.getAnnotation(state.editingAnnotationId)) state.editingAnnotationId = null;
  renderVariables();
  renderCanvas();
  if (state.selectedNodeIds.size === 1 && !els.inspectorDrawer.classList.contains('closed')) {
    renderInspector();
  } else if (state.selectedNodeIds.size !== 1) {
    els.inspectorDrawer.classList.add('closed');
  }
  renderEdgeCustomizer();
  renderSelectionBar();
}
els.btnToolSelect.addEventListener('click', () => setCanvasTool('select'));
els.btnToolPan.addEventListener('click', () => setCanvasTool('pan'));
els.btnUndo.addEventListener('click', () => { if (store.undo()) syncAfterHistoryJump(); });
els.btnRedo.addEventListener('click', () => { if (store.redo()) syncAfterHistoryJump(); });
els.btnZoomIn.addEventListener('click', () => { state.zoom = Math.min(1.8, Math.round((state.zoom + 0.1) * 100) / 100); applyStageTransform(); });
els.btnZoomOut.addEventListener('click', () => { state.zoom = Math.max(0.35, Math.round((state.zoom - 0.1) * 100) / 100); applyStageTransform(); });
els.btnFit.addEventListener('click', fitView);
els.btnAutoLayout.addEventListener('click', autoLayout);
els.btnMinimap.addEventListener('click', () => toggleMinimap());
els.btnCmdPalette.addEventListener('click', () => openCommandPalette());

// SVG Minimap Pointer Navigation
els.minimapSvg.addEventListener('pointerdown', (e) => {
  if (e.button !== 0) return;
  e.preventDefault();
  e.stopPropagation();
  closeContextMenu();
  closeAlignMenu();
  closeQuickNodePicker();
  state.draggingMinimap = { pointerId: e.pointerId };
  if (els.minimapSvg.setPointerCapture) {
    try { els.minimapSvg.setPointerCapture(e.pointerId); } catch {}
  }
  panFromMinimapClientPoint(e.clientX, e.clientY);
});

// Ctrl+K Command Palette Modal Listeners
els.cmdPaletteBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.cmdPaletteBackdrop) closeCommandPalette();
});
els.cmdPaletteInput.addEventListener('input', () => renderCommandPaletteList());
els.cmdPaletteInput.addEventListener('keydown', (e) => {
  if (!state.cmdPalette) return;
  if (e.key === 'ArrowDown') {
    e.preventDefault();
    setCommandPaletteActiveIndex(state.cmdPalette.activeIndex + 1);
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    setCommandPaletteActiveIndex(state.cmdPalette.activeIndex - 1);
  } else if (e.key === 'Enter') {
    e.preventDefault();
    const active = state.cmdPalette.flatItems[state.cmdPalette.activeIndex];
    if (active) executeCommandPaletteItem(active);
  } else if (e.key === 'Escape') {
    e.preventDefault();
    closeCommandPalette();
  }
});

// Canvas Interactions
els.stageContainer.addEventListener('scroll', () => {
  if (els.stageContainer.scrollLeft !== 0) els.stageContainer.scrollLeft = 0;
  if (els.stageContainer.scrollTop !== 0) els.stageContainer.scrollTop = 0;
});

els.stageContainer.addEventListener('dragover', (e) => {
  if (e.dataTransfer.types.includes('application/x-aetherflow-node')) {
    e.preventDefault();
    e.dataTransfer.dropEffect = 'copy';
  }
});

els.stageContainer.addEventListener('drop', (e) => {
  const typeId = e.dataTransfer.getData('application/x-aetherflow-node');
  if (!typeId) return;
  e.preventDefault();
  const schema = state.schemaById.get(typeId);
  if (!schema) return;
  const pt = clientToCanvas(e.clientX, e.clientY);
  addNodeCentered(schema, {
    x: pt.x - 142,
    y: pt.y - 40
  });
});

const STAGE_OVERLAY_SELECTOR = '.floating-dock, .inspector-drawer, .console-drawer-left, .canvas-dock-bottom, .console-pill, .dock-reopen-bar, .debug-callstack-bar, .edge-customizer, .selection-bar, .canvas-minimap, .context-menu, .quick-picker, .modal-backdrop, .dropdown-menu';

els.stageContainer.addEventListener('contextmenu', (e) => {
  const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
  const tag = (targetEl && targetEl.tagName) || '';
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
  if (targetEl && targetEl.closest(STAGE_OVERLAY_SELECTOR)) return;
  e.preventDefault();
  openCanvasContextMenu(e.clientX, e.clientY, clientToCanvas(e.clientX, e.clientY));
});

els.viewDashboard.addEventListener('contextmenu', (e) => {
  const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
  const tag = (targetEl && targetEl.tagName) || '';
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
  if (targetEl && (targetEl.closest('.wf-card') || targetEl.closest('.catalog-node-card'))) return;
  e.preventDefault();
  if (state.activeView === 'nodes') openNodesCatalogContextMenu(e.clientX, e.clientY);
  else openDashboardContextMenu(e.clientX, e.clientY);
});

els.stageContainer.addEventListener('auxclick', (e) => {
  if (e.button === 1 && !e.target.closest(STAGE_OVERLAY_SELECTOR)) {
    e.preventDefault();
  }
});

els.stageContainer.addEventListener('pointerdown', (e) => {
  const targetEl = e.target instanceof Element ? e.target : e.target?.parentElement;
  if (targetEl && targetEl.closest(STAGE_OVERLAY_SELECTOR)) return;
  closeQuickNodePicker();

  // Middle-mouse drag pans from anywhere on the canvas (including over nodes or wires)
  if (e.button === 1) {
    e.preventDefault();
    startCanvasPan(e);
    return;
  }

  if (e.button !== 0) return;

  // Hand mode (Space held or Pan tool active) turns left-drag anywhere on the stage into panning
  if (isHandModeActive()) {
    e.preventDefault();
    startCanvasPan(e);
    return;
  }

  const isEmptyCanvas = (
    e.target === els.stageContainer ||
    e.target === els.canvasStage ||
    e.target === els.edgeLayer ||
    e.target === els.edgeOverlayLayer ||
    e.target === els.nodeLayer
  );
  if (!isEmptyCanvas) return;

  // Ctrl/Cmd + Left-drag on empty canvas pans smoothly
  if (e.ctrlKey || e.metaKey) {
    e.preventDefault();
    startCanvasPan(e);
    return;
  }

  // Default Select mode: left-drag draws a marquee selection box; short click clears selection
  closeContextMenu();
  closeAlignMenu();
  state.marquee = {
    pointerId: e.pointerId,
    startClientX: e.clientX,
    startClientY: e.clientY,
    startCanvas: clientToCanvas(e.clientX, e.clientY),
    active: false,
    additive: e.shiftKey,
    baseSelection: new Set(state.selectedNodeIds)
  };
  captureStagePointer(e.pointerId);
});

els.stageContainer.addEventListener('wheel', (e) => {
  if (e.target.closest(STAGE_OVERLAY_SELECTOR)) return;
  e.preventDefault();

  // Pinch-to-zoom (Ctrl/Cmd + Wheel) always zooms toward cursor
  if (e.ctrlKey || e.metaKey) {
    const zoomFactor = e.deltaMode === 0 && Math.abs(e.deltaY) < 40
      ? Math.exp(-e.deltaY * 0.01)
      : (e.deltaY < 0 ? 1.09 : 0.92);
    zoomAtClientPoint(e.clientX, e.clientY, zoomFactor);
    return;
  }

  const mode = state.settings.canvasWheelMode || 'zoom';
  const isTrackpadPan = mode === 'auto' && e.deltaMode === 0 && (
    Math.abs(e.deltaX) > 0 || !Number.isInteger(e.deltaY) || Math.abs(e.deltaY) < 40
  );

  if (mode === 'pan' || isTrackpadPan) {
    const scale = e.deltaMode === 1 ? 24 : 1;
    state.pan.x = Math.round(state.pan.x - e.deltaX * scale);
    state.pan.y = Math.round(state.pan.y - e.deltaY * scale);
    applyStageTransform();
    return;
  }

  const factor = e.deltaY < 0 ? 1.09 : 0.92;
  zoomAtClientPoint(e.clientX, e.clientY, factor);
}, { passive: false });

window.addEventListener('pointermove', (e) => {
  if (state.activeView !== 'editor') return;
  if (state.marquee || state.draggingEdgeBend || state.connectingFrom) {
    state.mouseCanvas = clientToCanvas(e.clientX, e.clientY);
  }

  if (state.pendingEdgeHitDrag) {
    const ph = state.pendingEdgeHitDrag;
    const dist = Math.hypot(e.clientX - ph.startClientX, e.clientY - ph.startClientY);
    if (dist < EDGE_BEND_DRAG_THRESHOLD_PX) return;
    state.pendingEdgeHitDrag = null;
    state.draggingEdgeBend = { pointerId: ph.pointerId, edgeId: ph.edgeId };
    state.mouseCanvas = clientToCanvas(e.clientX, e.clientY);
    selectEdge(ph.edgeId);
  }

  if (state.draggingNodes) {
    const d = state.draggingNodes;
    if (!d.moved) {
      const dist = Math.hypot(e.clientX - d.startClientX, e.clientY - d.startClientY);
      if (dist < DRAG_THRESHOLD_PX) return;
      d.moved = true;
      for (const item of d.items) item.cardEl.classList.add('is-dragging');
      captureDragGeometryCache();
    }

    const rawDx = (e.clientX - d.startClientX) / state.zoom;
    const rawDy = (e.clientY - d.startClientY) / state.zoom;
    let leaderX = Math.round(d.leaderOrigX + rawDx);
    let leaderY = Math.round(d.leaderOrigY + rawDy);
    if (state.settings.snapToGrid) {
      leaderX = Math.round(leaderX / 24) * 24;
      leaderY = Math.round(leaderY / 24) * 24;
    }
    const dx = leaderX - d.leaderOrigX;
    const dy = leaderY - d.leaderOrigY;

    const positions = {};
    for (const item of d.items) {
      const nx = item.origX + dx;
      const ny = item.origY + dy;
      positions[item.nodeId] = { x: nx, y: ny };
      item.cardEl.style.left = `${nx}px`;
      item.cardEl.style.top = `${ny}px`;
    }
    store.moveNodes(positions, false);
    scheduleRenderEdges();
    scheduleRenderMinimap();
  } else if (state.marquee) {
    const m = state.marquee;
    if (!m.active) {
      const dist = Math.hypot(e.clientX - m.startClientX, e.clientY - m.startClientY);
      if (dist < DRAG_THRESHOLD_PX) return;
      m.active = true;
      els.stageContainer.classList.add('is-marquee');
      if (state.selectedEdgeId) selectEdge(null);
      if (state.inlineEditNodeId) {
        state.inlineEditNodeId = null;
        renderCanvas();
      }
      els.inspectorDrawer.classList.add('closed');
    }

    const rect = computeMarqueeRect(m.startCanvas, state.mouseCanvas);
    els.selectionMarquee.style.left = `${rect.x}px`;
    els.selectionMarquee.style.top = `${rect.y}px`;
    els.selectionMarquee.style.width = `${rect.width}px`;
    els.selectionMarquee.style.height = `${rect.height}px`;
    els.selectionMarquee.classList.remove('hidden');

    if (store.workflow) {
      const hits = hitTestMarquee(store.workflow.nodes, rect, getNodeDimensions, 'intersect');
      state.selectedNodeIds = m.additive ? new Set([...m.baseSelection, ...hits]) : new Set(hits);
      syncSelectionVisuals();
      renderSelectionBar();
    }
  } else if (state.draggingAnnotation) {
    const a = state.draggingAnnotation;
    const rawDx = (e.clientX - a.startClientX) / state.zoom;
    const rawDy = (e.clientY - a.startClientY) / state.zoom;
    let nx = Math.round(a.origX + rawDx);
    let ny = Math.round(a.origY + rawDy);
    if (state.settings.snapToGrid) {
      nx = Math.round(nx / 24) * 24;
      ny = Math.round(ny / 24) * 24;
    }
    const dx = nx - a.origX;
    const dy = ny - a.origY;
    a.el.style.left = `${nx}px`;
    a.el.style.top = `${ny}px`;
    if (a.kind === 'frame' && a.memberItems.length > 0) {
      if (!dragGeometryCache) captureDragGeometryCache();
      const positions = {};
      for (const m of a.memberItems) {
        const mx = m.origX + dx;
        const my = m.origY + dy;
        positions[m.nodeId] = { x: mx, y: my };
        m.cardEl.style.left = `${mx}px`;
        m.cardEl.style.top = `${my}px`;
      }
      store.moveAnnotationWithNodes(a.id, nx, ny, positions, false);
      scheduleRenderEdges();
    } else {
      store.moveAnnotation(a.id, nx, ny, false);
    }
    scheduleRenderMinimap();
  } else if (state.resizingAnnotation) {
    const r = state.resizingAnnotation;
    let nw = Math.max(140, Math.round(r.origW + (e.clientX - r.startClientX) / state.zoom));
    let nh = Math.max(80, Math.round(r.origH + (e.clientY - r.startClientY) / state.zoom));
    if (state.settings.snapToGrid) {
      nw = Math.max(140, Math.round(nw / 24) * 24);
      nh = Math.max(80, Math.round(nh / 24) * 24);
    }
    r.el.style.width = `${nw}px`;
    r.el.style.height = `${nh}px`;
    store.resizeAnnotation(r.id, nw, nh, false);
    scheduleRenderMinimap();
  } else if (state.draggingMinimap) {
    panFromMinimapClientPoint(e.clientX, e.clientY);
  } else if (state.draggingEdgeBend) {
    const bx = Math.round(state.mouseCanvas.x);
    const by = Math.round(state.mouseCanvas.y);
    store.updateEdge(state.draggingEdgeBend.edgeId, { bend: { x: bx, y: by } }, false);
    renderEdgeCustomizer();
    scheduleRenderEdges();
  } else if (state.panning) {
    state.pan.x = state.panning.origX + (e.clientX - state.panning.startX);
    state.pan.y = state.panning.origY + (e.clientY - state.panning.startY);
    applyStageTransform();
  } else if (state.connectingFrom) {
    scheduleDraftWireUpdate();
  }
});

window.addEventListener('pointerup', (e) => {
  finishActivePointerInteraction(e, false);
});

window.addEventListener('pointercancel', (e) => {
  finishActivePointerInteraction(e, true);
});

window.addEventListener('resize', () => {
  if (state.activeView === 'editor') {
    positionEdgeCustomizer();
    renderMinimap();
  }
});

function setCtrlHeld(held) {
  const next = Boolean(held);
  if (state.ctrlHeld === next) return;
  state.ctrlHeld = next;
  syncDialogCtrlGuard();
}

function setSpacePanHeld(held) {
  const next = Boolean(held);
  if (state.spacePanHeld === next) return;
  state.spacePanHeld = next;
  syncCanvasToolMode();
}

function hasOpenModalOrMenu() {
  return (
    !els.dialogBackdrop.classList.contains('hidden') ||
    !els.cmdPaletteBackdrop.classList.contains('hidden') ||
    !els.livePickerBackdrop.classList.contains('hidden') ||
    !els.templatesBackdrop.classList.contains('hidden') ||
    !els.importPreflightBackdrop.classList.contains('hidden') ||
    !els.extractSubwfBackdrop.classList.contains('hidden') ||
    !els.shortcutsBackdrop.classList.contains('hidden') ||
    !els.exprRefBackdrop.classList.contains('hidden') ||
    !els.nodeDetailBackdrop.classList.contains('hidden') ||
    !els.settingsBackdrop.classList.contains('hidden') ||
    !els.studioBackdrop.classList.contains('hidden') ||
    (els.triggersBackdrop && !els.triggersBackdrop.classList.contains('hidden')) ||
    !els.contextMenu.classList.contains('hidden') ||
    !els.quickNodePicker.classList.contains('hidden') ||
    !els.wfMenu.classList.contains('hidden') ||
    !els.selAlignMenu.classList.contains('hidden')
  );
}

window.addEventListener('keyup', (e) => {
  setCtrlHeld(e.ctrlKey);
  if (e.code === 'Space' || e.key === ' ') {
    setSpacePanHeld(false);
  }
});

window.addEventListener('blur', () => {
  setCtrlHeld(false);
  setSpacePanHeld(false);
  finishActivePointerInteraction(null, true);
});

const openModalStack = [];
const allModalDialogs = Array.from(document.querySelectorAll('[role="dialog"][aria-modal="true"]'));

function syncModalDialogState(el) {
  if (!el) return;
  const isOpen = !el.classList.contains('hidden');
  const idx = openModalStack.findIndex((entry) => entry.el === el);
  if (isOpen) {
    if (idx === -1) {
      const opener = document.activeElement && document.activeElement !== document.body
        ? document.activeElement
        : null;
      openModalStack.push({ el, opener });
    }
  } else if (idx !== -1) {
    const [removed] = openModalStack.splice(idx, 1);
    if (
      openModalStack.length === 0 &&
      removed &&
      removed.opener &&
      removed.opener.isConnected &&
      typeof removed.opener.focus === 'function'
    ) {
      removed.opener.focus();
    }
  }
}

const modalFocusObserver = typeof MutationObserver === 'function'
  ? new MutationObserver((mutations) => {
    for (const m of mutations) {
      if (m.type === 'attributes' && m.attributeName === 'class') {
        syncModalDialogState(m.target);
      }
    }
  })
  : null;

if (modalFocusObserver) {
  for (const dlg of allModalDialogs) {
    modalFocusObserver.observe(dlg, { attributes: true, attributeFilter: ['class'] });
  }
}

document.addEventListener('visibilitychange', () => {
  if (document.hidden) {
    setCtrlHeld(false);
    setSpacePanHeld(false);
    finishActivePointerInteraction(null, true);
  } else if (!state.connected) {
    wsClient.reconnectNow();
  }
});

window.addEventListener('online', () => {
  if (!state.connected) {
    wsClient.reconnectNow();
  }
});

window.addEventListener('keydown', (e) => {
  setCtrlHeld(e.ctrlKey);
  if (e.key === 'Tab' && openModalStack.length > 0) {
    const top = openModalStack[openModalStack.length - 1];
    if (top && top.el && !top.el.classList.contains('hidden')) {
      trapFocusInContainer(e, top.el);
      return;
    }
  }

  if (e.key === 'Escape') {
    closeExprAutocomplete();
    closeContextMenu();
    closeAlignMenu();
    els.wfMenu.classList.add('hidden');
    if (!els.cmdPaletteBackdrop.classList.contains('hidden')) { closeCommandPalette(); return; }
    if (!els.quickNodePicker.classList.contains('hidden')) { closeQuickNodePicker(); return; }
    if (!els.templatesBackdrop.classList.contains('hidden')) { closeTemplatesModal(); return; }
    if (!els.importPreflightBackdrop.classList.contains('hidden')) { closeImportPreflightModal(); return; }
    if (!els.extractSubwfBackdrop.classList.contains('hidden')) { closeExtractSubWorkflowModal(); return; }
    if (!els.livePickerBackdrop.classList.contains('hidden')) { closeLivePickerModal(); return; }
    if (!els.shortcutsBackdrop.classList.contains('hidden')) { closeShortcutsModal(); return; }
    if (!els.dialogBackdrop.classList.contains('hidden')) { closeDialog(); return; }
    if (els.triggersBackdrop && !els.triggersBackdrop.classList.contains('hidden')) { closeTriggersModal(); return; }
    if (!els.exprRefBackdrop.classList.contains('hidden')) { closeExprRefDrawer(); return; }
    if (!els.nodeDetailBackdrop.classList.contains('hidden')) { closeNodeDetailDrawer(); return; }
    if (!els.settingsBackdrop.classList.contains('hidden')) { closeSettingsModal(); return; }
    if (!els.studioBackdrop.classList.contains('hidden')) { els.studioBackdrop.classList.add('hidden'); return; }
    if (state.marquee || state.connectingFrom || state.pendingEdgeHitDrag) { finishActivePointerInteraction(null, true); return; }
    if (state.selectedEdgeId) { selectEdge(null); return; }
    if (state.inlineEditNodeId) { state.inlineEditNodeId = null; renderCanvas(); return; }
    if (state.selectedNodeIds.size > 0) { setSelectedNodes([], { openDrawer: false }); return; }
    return;
  }

  const mod = e.ctrlKey || e.metaKey;
  if (mod && e.key.toLowerCase() === 'k') {
    const otherModalOpen = (
      !els.dialogBackdrop.classList.contains('hidden') ||
      !els.livePickerBackdrop.classList.contains('hidden') ||
      !els.extractSubwfBackdrop.classList.contains('hidden') ||
      !els.shortcutsBackdrop.classList.contains('hidden') ||
      (els.triggersBackdrop && !els.triggersBackdrop.classList.contains('hidden')) ||
      !els.templatesBackdrop.classList.contains('hidden') ||
      !els.importPreflightBackdrop.classList.contains('hidden') ||
      !els.exprRefBackdrop.classList.contains('hidden') ||
      !els.nodeDetailBackdrop.classList.contains('hidden') ||
      !els.settingsBackdrop.classList.contains('hidden') ||
      !els.studioBackdrop.classList.contains('hidden')
    );
    if (!otherModalOpen) {
      e.preventDefault();
      if (els.cmdPaletteBackdrop.classList.contains('hidden')) openCommandPalette();
      else closeCommandPalette();
    }
    return;
  }

  if (mod && e.key.toLowerCase() === 's' && state.activeView === 'editor') {
    e.preventDefault();
    saveWorkflow();
    return;
  }

  if (
    isEditableElement(e.target) ||
    isEditableElement(document.activeElement) ||
    !els.cmdPaletteBackdrop.classList.contains('hidden') ||
    !els.dialogBackdrop.classList.contains('hidden') ||
    !els.extractSubwfBackdrop.classList.contains('hidden') ||
    !els.livePickerBackdrop.classList.contains('hidden') ||
    (els.triggersBackdrop && !els.triggersBackdrop.classList.contains('hidden')) ||
    !els.templatesBackdrop.classList.contains('hidden') ||
    !els.importPreflightBackdrop.classList.contains('hidden') ||
    !els.exprRefBackdrop.classList.contains('hidden') ||
    !els.nodeDetailBackdrop.classList.contains('hidden') ||
    !els.settingsBackdrop.classList.contains('hidden') ||
    !els.studioBackdrop.classList.contains('hidden')
  ) {
    return;
  }

  if (e.key === '?' && !mod && !e.altKey) {
    e.preventDefault();
    toggleShortcutsModal();
    return;
  }

  if (!els.shortcutsBackdrop.classList.contains('hidden')) return;

  if (state.activeView !== 'editor') return;

  // Space-to-pan (temporary Hand mode while Space is held)
  if ((e.code === 'Space' || e.key === ' ') && !mod && !e.altKey) {
    if (!hasOpenModalOrMenu()) {
      e.preventDefault();
      setSpacePanHeld(true);
    }
    return;
  }

  const keyLower = e.key.toLowerCase();

  if (!mod && !e.altKey && !e.shiftKey && keyLower === 'm') {
    e.preventDefault();
    toggleMinimap();
    return;
  }

  if (!mod && !e.altKey && !e.shiftKey && keyLower === 'v') {
    e.preventDefault();
    setCanvasTool('select');
    return;
  }
  if (!mod && !e.altKey && !e.shiftKey && keyLower === 'h') {
    e.preventDefault();
    setCanvasTool('pan');
    return;
  }
  if (!mod && !e.altKey && !e.shiftKey && keyLower === 'd' && state.selectedNodeIds.size > 0) {
    e.preventDefault();
    toggleMuteSelectedNodes();
    return;
  }

  if (mod && keyLower === 'a') {
    e.preventDefault();
    selectAllNodes();
  } else if (mod && keyLower === 'z') {
    e.preventDefault();
    if (e.shiftKey) els.btnRedo.click();
    else els.btnUndo.click();
  } else if (mod && keyLower === 'y') {
    e.preventDefault();
    els.btnRedo.click();
  } else if (mod && keyLower === 'c' && state.selectedNodeIds.size > 0) {
    e.preventDefault();
    copySelectedNodes();
  } else if (mod && keyLower === 'v' && state.clipboard) {
    e.preventDefault();
    pasteClipboardNodes();
  } else if (mod && keyLower === 'd' && state.selectedNodeIds.size > 0) {
    e.preventDefault();
    duplicateSelectedNodes();
  } else if (e.key === 'Delete' || e.key === 'Backspace') {
    if (state.selectedEdgeId) {
      e.preventDefault();
      if (store.deleteEdge(state.selectedEdgeId)) { selectEdge(null); renderCanvas(); showToast('Disconnected wire'); }
    } else if (state.selectedNodeIds.size > 0) {
      e.preventDefault();
      deleteSelectedNodes();
    }
  }
});

// =============================================================================
// 15B. Workflow Triggers (Global Arming, Start Badge & Editor Modal)
// =============================================================================

function buildStartTriggerBadgeHtml(wf) {
  const triggers = Array.isArray(wf && wf.triggers) ? wf.triggers : [];
  const enabledCount = triggers.filter((t) => t && t.enabled !== false).length;
  const globalArmed = Boolean(state.triggersStatus && state.triggersStatus.armed);
  const wfArmed = Boolean(wf && wf.triggersEnabled) && enabledCount > 0;
  const isLive = globalArmed && wfArmed;
  if (els.btnTriggersCount) els.btnTriggersCount.textContent = String(triggers.length);
  const label = triggers.length === 0
    ? '+ Triggers'
    : (isLive ? `${enabledCount} trigger${enabledCount === 1 ? '' : 's'} · Armed` : `${triggers.length} trigger${triggers.length === 1 ? '' : 's'}${wf && wf.triggersEnabled ? ' (Standby)' : ' (Off)'}`);
  return `<button type="button" class="start-trigger-badge${isLive ? ' is-armed' : ''}" data-open-triggers="1" title="Configure automatic triggers for this workflow">${escapeHtml(label)}</button>`;
}

function applyTriggersStatus(status) {
  if (!status || typeof status !== 'object') return;
  state.triggersStatus = status;
  const armed = Boolean(status.armed);
  const wfCount = Number(status.armedWorkflowCount) || 0;
  const trigCount = Number(status.activeTriggerCount) || 0;

  if (els.dashTriggersArmed) {
    els.dashTriggersArmed.classList.toggle('is-armed', armed);
    els.dashTriggersArmedLabel.textContent = armed
      ? `${t('triggers.armed', null, 'Triggers: Armed')} (${wfCount})`
      : t('triggers.disarmed', null, 'Triggers: Disarmed');
  }
  if (els.btnTriggersArmed) {
    els.btnTriggersArmed.classList.toggle('is-armed', armed);
    els.btnTriggersArmedLabel.textContent = armed
      ? `${t('triggers.armed', null, 'Triggers: Armed')} (${trigCount})`
      : t('triggers.off', null, 'Triggers: Off');
  }
  if (state.activeView === 'editor' && store.workflow) {
    renderCanvas();
  }
}

function handleRemoteTriggerFired(evt) {
  if (!evt || typeof evt !== 'object') return;
  const msg = `Trigger "${evt.triggerId}" (${evt.kind}) on "${evt.workflowName || evt.workflowId}": ${evt.outcome}${evt.detail ? ` — ${evt.detail}` : ''}`;
  addLocalLog(evt.outcome === 'started' ? 'INFO' : 'WARN', msg);
  if (evt.outcome === 'started') {
    showToast(`Triggered "${evt.workflowName || evt.workflowId}"`);
  }
}

async function toggleGlobalTriggersArmed() {
  const currentlyArmed = Boolean(state.triggersStatus && state.triggersStatus.armed);
  const nextArmed = !currentlyArmed;
  if (!state.connected) {
    applyTriggersStatus({ armed: nextArmed, armedWorkflowCount: 0, activeTriggerCount: 0, workflows: [] });
    return;
  }
  try {
    const res = await rpc('triggers.setArmed', { armed: nextArmed, reason: nextArmed ? null : 'Disarmed from Web Studio' });
    applyTriggersStatus(res);
    showToast(nextArmed ? 'Automatic triggers ARMED' : 'Automatic triggers DISARMED');
  } catch (err) {
    showToast(`Failed to toggle triggers: ${err.message}`);
  }
}

function openTriggersModal() {
  if (!store.workflow) {
    showToast('Open a workflow first to configure triggers.');
    return;
  }
  renderTriggersModal();
  els.triggersBackdrop.classList.remove('hidden');
}

function closeTriggersModal() {
  els.triggersBackdrop.classList.add('hidden');
}

function describeTriggerSummary(t) {
  if (t.kind === 'gameState') return `When: ${t.condition || '(empty)'} · hold ${t.holdMs ?? 250}ms`;
  if (t.kind === 'interval') return `Every ${Math.round((t.intervalMs || 60000) / 1000)}s${t.onlyWhenIdle !== false ? ' (idle only)' : ''}`;
  if (t.kind === 'chat') return `Chat /${t.chatPattern || ''}/${t.senderFilter ? ` from "${t.senderFilter}"` : ''}`;
  if (t.kind === 'hotkey') return `Hotkey: ${t.hotkey || '(unbound)'}`;
  return t.kind;
}

function renderTriggersModal() {
  const wf = store.workflow;
  if (!wf) return;
  els.trigWfEnabled.checked = Boolean(wf.triggersEnabled);
  const triggers = Array.isArray(wf.triggers) ? wf.triggers : [];
  if (els.btnTriggersCount) els.btnTriggersCount.textContent = String(triggers.length);

  els.triggersList.innerHTML = '';
  if (triggers.length === 0) {
    els.triggersList.innerHTML = '<div class="empty-note">No triggers configured yet. Click "+ Add Trigger" to automate this workflow.</div>';
    return;
  }

  for (const t of triggers) {
    const card = document.createElement('div');
    card.className = 'trigger-item-card';
    card.innerHTML = `
      <div class="trigger-item-meta">
        <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
          <span class="trigger-kind-pill">${escapeHtml(t.kind)}</span>
          <strong>${escapeHtml(t.label || t.id)}</strong>
          <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t.id)}</span>
          <span class="mono" style="font-size:10.5px;color:var(--muted);">${escapeHtml(t.conflictPolicy || 'skip')} · cd ${t.cooldownMs ?? 5000}ms</span>
        </div>
        <div class="mono" style="font-size:11px;color:var(--text-secondary);">${escapeHtml(describeTriggerSummary(t))}</div>
      </div>
      <div style="display:flex;align-items:center;gap:6px;flex-shrink:0;">
        <label class="switch" title="Enable or disable this trigger"><input type="checkbox" class="trig-toggle" ${t.enabled !== false ? 'checked' : ''} /><span class="switch-track"></span></label>
        <button type="button" class="btn btn-xs btn-trig-edit">Edit</button>
        <button type="button" class="btn btn-ghost btn-xs btn-trig-del">Delete</button>
      </div>
    `;
    card.querySelector('.trig-toggle').addEventListener('change', (e) => {
      store.updateTrigger(t.id, { enabled: e.target.checked });
      renderTriggersModal();
      renderCanvas();
      scheduleValidation();
    });
    card.querySelector('.btn-trig-edit').addEventListener('click', () => openTriggerEditDialog(t));
    card.querySelector('.btn-trig-del').addEventListener('click', () => {
      store.removeTrigger(t.id);
      renderTriggersModal();
      renderCanvas();
      scheduleValidation();
    });
    els.triggersList.appendChild(card);
  }
}

function openTriggerEditDialog(existing = null) {
  const cur = existing ? normalizeTrigger(existing) : normalizeTrigger({ kind: 'gameState', condition: 'world.territoryId == 962 && !character.isInCombat' });
  openDialog({
    title: existing ? `Edit Trigger "${cur.id}"` : 'Add Workflow Trigger',
    confirmLabel: existing ? 'Save Trigger' : 'Add Trigger',
    bodyHtml: `
      <div><label class="field-label" style="display:block;margin-bottom:4px;">Trigger Kind</label>
        <select id="d-tkind" class="input">
          <option value="gameState" ${cur.kind === 'gameState' ? 'selected' : ''}>GameState (Expression Rising Edge)</option>
          <option value="interval" ${cur.kind === 'interval' ? 'selected' : ''}>Interval (Schedule)</option>
          <option value="chat" ${cur.kind === 'chat' ? 'selected' : ''}>Chat (Regex / Sender)</option>
          <option value="hotkey" ${cur.kind === 'hotkey' ? 'selected' : ''}>Hotkey (Custom Chord)</option>
        </select>
      </div>
      <div><label class="field-label" style="display:block;margin-bottom:4px;">Label (Optional)</label><input id="d-tlabel" class="input" value="${escapeHtml(cur.label || '')}" placeholder="e.g. Enter Old Sharlayan" /></div>
      <div id="d-t-gamestate">
        <label class="field-label" style="display:block;margin-bottom:4px;">Condition Expression</label>
        <input id="d-tcond" class="input mono" value="${escapeHtml(cur.condition || '')}" placeholder="world.territoryId == 962 && !character.isInCombat" />
        <div class="resilience-grid" style="margin-top:6px;">
          <div><label class="field-label" style="font-size:11px;">Poll (ms)</label><input id="d-tpoll" class="input tabular" type="number" min="50" value="${cur.pollIntervalMs ?? 250}" /></div>
          <div><label class="field-label" style="font-size:11px;">Hold Debounce (ms)</label><input id="d-thold" class="input tabular" type="number" min="0" value="${cur.holdMs ?? 250}" /></div>
        </div>
      </div>
      <div id="d-t-interval" class="hidden">
        <label class="field-label" style="display:block;margin-bottom:4px;">Interval (ms, min 1000)</label>
        <input id="d-tint" class="input tabular" type="number" min="1000" step="1000" value="${cur.intervalMs ?? 60000}" />
        <label class="switch-row" style="margin-top:6px;"><span>Only When Idle</span><span class="switch"><input id="d-tidle" type="checkbox" ${cur.onlyWhenIdle !== false ? 'checked' : ''} /><span class="switch-track"></span></span></label>
      </div>
      <div id="d-t-chat" class="hidden">
        <label class="field-label" style="display:block;margin-bottom:4px;">Chat Pattern (Regex)</label>
        <input id="d-tpat" class="input mono" value="${escapeHtml(cur.chatPattern || '')}" placeholder="Levequest completed" />
        <div class="resilience-grid" style="margin-top:6px;">
          <div><label class="field-label" style="font-size:11px;">Chat Types (comma)</label><input id="d-ttypes" class="input mono" value="${escapeHtml((cur.chatTypes || []).join(', '))}" placeholder="Echo, System, TellIncoming" /></div>
          <div><label class="field-label" style="font-size:11px;">Sender Filter</label><input id="d-tsender" class="input" value="${escapeHtml(cur.senderFilter || '')}" placeholder="Optional sender" /></div>
        </div>
      </div>
      <div id="d-t-hotkey" class="hidden">
        <label class="field-label" style="display:block;margin-bottom:4px;">Hotkey Chord (e.g. Ctrl+Alt+1 or F9)</label>
        <input id="d-thk" class="input mono" value="${escapeHtml(cur.hotkey || '')}" placeholder="Ctrl+Alt+1" />
      </div>
      <div class="resilience-grid">
        <div><label class="field-label" style="font-size:11px;">Cooldown (ms, min 500)</label><input id="d-tcd" class="input tabular" type="number" min="500" step="500" value="${cur.cooldownMs ?? 5000}" /></div>
        <div><label class="field-label" style="font-size:11px;">Conflict Policy</label>
          <select id="d-tpol" class="input">
            <option value="skip" ${cur.conflictPolicy === 'skip' ? 'selected' : ''}>Skip if busy</option>
            <option value="queueOne" ${cur.conflictPolicy === 'queueOne' ? 'selected' : ''}>Queue One</option>
            <option value="preempt" ${cur.conflictPolicy === 'preempt' ? 'selected' : ''}>Preempt (Stop current)</option>
          </select>
        </div>
      </div>
    `,
    onOpen: (root) => {
      const kindSel = root.querySelector('#d-tkind');
      const syncFields = () => {
        const k = kindSel.value;
        root.querySelector('#d-t-gamestate').classList.toggle('hidden', k !== 'gameState' && k !== 'interval');
        root.querySelector('#d-t-interval').classList.toggle('hidden', k !== 'interval');
        root.querySelector('#d-t-chat').classList.toggle('hidden', k !== 'chat');
        root.querySelector('#d-t-hotkey').classList.toggle('hidden', k !== 'hotkey');
      };
      kindSel.addEventListener('change', syncFields);
      syncFields();
    },
    onSubmit: (root) => {
      const kind = root.querySelector('#d-tkind').value;
      const patch = {
        kind,
        label: root.querySelector('#d-tlabel').value.trim(),
        cooldownMs: parseInt(root.querySelector('#d-tcd').value, 10) || 5000,
        conflictPolicy: root.querySelector('#d-tpol').value
      };
      if (kind === 'gameState') {
        const cond = root.querySelector('#d-tcond').value.trim();
        if (!cond) throw new Error('Condition expression is required.');
        patch.condition = cond;
        patch.pollIntervalMs = parseInt(root.querySelector('#d-tpoll').value, 10) || 250;
        patch.holdMs = parseInt(root.querySelector('#d-thold').value, 10) || 0;
      } else if (kind === 'interval') {
        patch.intervalMs = parseInt(root.querySelector('#d-tint').value, 10) || 60000;
        patch.onlyWhenIdle = root.querySelector('#d-tidle').checked;
        patch.condition = root.querySelector('#d-tcond').value.trim();
      } else if (kind === 'chat') {
        const pat = root.querySelector('#d-tpat').value.trim();
        if (!pat) throw new Error('Chat pattern is required.');
        patch.chatPattern = pat;
        patch.chatTypes = root.querySelector('#d-ttypes').value.split(',').map((s) => s.trim()).filter(Boolean);
        patch.senderFilter = root.querySelector('#d-tsender').value.trim();
      } else if (kind === 'hotkey') {
        const hk = root.querySelector('#d-thk').value.trim();
        const check = validateTriggerHotkey(hk);
        if (!check.ok) throw new Error(check.error);
        patch.hotkey = hk;
      }

      if (existing) store.updateTrigger(existing.id, patch);
      else store.addTrigger(patch);

      renderTriggersModal();
      renderCanvas();
      scheduleValidation();
      showToast(existing ? `Updated trigger "${existing.id}"` : 'Added trigger');
    }
  });
}

if (els.dashTriggersArmed) els.dashTriggersArmed.addEventListener('click', toggleGlobalTriggersArmed);
if (els.btnTriggersArmed) els.btnTriggersArmed.addEventListener('click', toggleGlobalTriggersArmed);
if (els.btnOpenTriggers) els.btnOpenTriggers.addEventListener('click', openTriggersModal);
if (els.btnCloseTriggers) els.btnCloseTriggers.addEventListener('click', closeTriggersModal);
if (els.btnTriggersDone) els.btnTriggersDone.addEventListener('click', closeTriggersModal);
if (els.triggersBackdrop) {
  els.triggersBackdrop.addEventListener('click', (e) => {
    if (e.target === els.triggersBackdrop) closeTriggersModal();
  });
}
if (els.trigWfEnabled) {
  els.trigWfEnabled.addEventListener('change', async (e) => {
    const enabled = e.target.checked;
    store.setTriggersEnabled(enabled);
    renderCanvas();
    if (state.connected && store.workflow && !store.isDirty) {
      rpc('triggers.setWorkflowEnabled', { workflowId: store.workflow.id, enabled }).catch(() => {});
    }
  });
}
if (els.btnAddTrigger) els.btnAddTrigger.addEventListener('click', () => openTriggerEditDialog(null));
els.nodeLayer.addEventListener('click', (e) => {
  const badge = e.target.closest('.start-trigger-badge[data-open-triggers]');
  if (badge) {
    e.stopPropagation();
    openTriggersModal();
  }
});

// =============================================================================
// 15C. Sub-Workflow Picker, Contract Binding Panel & Caller Breadcrumb
// =============================================================================

const subWorkflowBreadcrumbs = [];

function clearSubWorkflowBreadcrumbs() {
  if (subWorkflowBreadcrumbs.length === 0) return;
  subWorkflowBreadcrumbs.length = 0;
  renderSubWorkflowBreadcrumbs();
}

function navigateToBreadcrumbIndex(idx) {
  if (idx < 0 || idx >= subWorkflowBreadcrumbs.length) return;
  const target = subWorkflowBreadcrumbs[idx];
  const proceed = async () => {
    subWorkflowBreadcrumbs.length = idx;
    renderSubWorkflowBreadcrumbs();
    if (target && target.id) {
      await loadWorkflowById(target.id);
    }
  };
  if (store.workflow && store.workflow.id !== target.id && store.isDirty) {
    openUnsavedChangesModal(target.id, proceed);
    return;
  }
  proceed();
}

function renderSubWorkflowBreadcrumbs() {
  if (!els.subwfBreadcrumb) return;
  if (subWorkflowBreadcrumbs.length === 0) {
    els.subwfBreadcrumb.classList.add('hidden');
    els.subwfBreadcrumb.innerHTML = '';
    return;
  }
  els.subwfBreadcrumb.classList.remove('hidden');
  els.subwfBreadcrumb.innerHTML = subWorkflowBreadcrumbs.map((crumb, idx) => {
    const prefix = idx === 0 ? '← ' : '';
    const sep = idx > 0 ? '<span class="subwf-crumb-sep">›</span>' : '';
    return `${sep}<button type="button" class="subwf-crumb-btn" data-crumb-idx="${idx}" title="Jump back to ${escapeHtml(crumb.name || crumb.id)}">${prefix}${escapeHtml(crumb.name || crumb.id)}</button>`;
  }).join('');
  els.subwfBreadcrumb.querySelectorAll('.subwf-crumb-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      const idx = Number.parseInt(btn.dataset.crumbIdx || '-1', 10);
      navigateToBreadcrumbIndex(idx);
    });
  });
}

async function openSubWorkflowWithBreadcrumb(targetId) {
  if (!targetId || (store.workflow && store.workflow.id === targetId)) return;
  const caller = store.workflow ? { id: store.workflow.id, name: store.workflow.name } : null;
  const proceed = async () => {
    if (caller) {
      subWorkflowBreadcrumbs.push(caller);
    }
    renderSubWorkflowBreadcrumbs();
    await loadWorkflowById(targetId);
  };
  if (store.workflow && store.isDirty) {
    openUnsavedChangesModal(targetId, proceed);
    return;
  }
  await proceed();
}

function wireWorkflowPickerControl(container, group, node, p, inp, onAnyChange) {
  const searchInp = group.querySelector('.wf-picker-search');
  const select = group.querySelector('.wf-picker-select');
  const panel = group.querySelector('.wf-contract-panel');
  if (!select || !panel) return;

  const curWfId = store.workflow ? store.workflow.id : '';
  let cycleCreatingIds = curWfId ? [curWfId] : [];
  let contractReqSeq = 0;

  function renderSelectOptions() {
    const query = searchInp ? searchInp.value : '';
    const currentVal = inp.value.trim();
    const candidates = filterWorkflowPickerCandidates(state.workflows || [], curWfId, cycleCreatingIds, query);
    const hasSelectedInCandidates = candidates.some((w) => w.id === currentVal);
    let html = '<option value="">-- Choose saved sub-workflow --</option>';
    if (currentVal && !currentVal.includes('{{') && !hasSelectedInCandidates) {
      const isCyclic = cycleCreatingIds.includes(currentVal);
      const label = isCyclic ? `${currentVal} (cycle!)` : currentVal;
      html += `<option value="${escapeHtml(currentVal)}" selected>${escapeHtml(label)}</option>`;
    }
    html += candidates
      .map((w) => `<option value="${escapeHtml(w.id)}" ${w.id === currentVal ? 'selected' : ''}>${escapeHtml(w.name)} (${escapeHtml(w.id)})</option>`)
      .join('');
    select.innerHTML = html;
  }

  function syncSiblingInputBindingsField(serialized) {
    if (!container) return;
    const sibling = container.querySelector('.field-group[data-param-key="inputBindings"] .field-input-row input');
    if (sibling && sibling.value !== serialized) {
      sibling.value = serialized;
    }
  }

  renderSelectOptions();

  if (curWfId && state.connected) {
    rpc('workflow.references', { id: curWfId })
      .then((report) => {
        if (report && Array.isArray(report.cycleCreatingIds)) {
          cycleCreatingIds = report.cycleCreatingIds;
          renderSelectOptions();
        }
      })
      .catch(() => { /* fail-open for unsaved workflows */ });
  }

  if (searchInp) {
    searchInp.addEventListener('input', () => renderSelectOptions());
  }

  async function refreshContractPanel(targetId) {
    const seq = ++contractReqSeq;
    const cleanId = String(targetId || '').trim();
    if (!cleanId || cleanId.includes('{{') || !state.connected) {
      panel.classList.add('hidden');
      panel.innerHTML = '';
      return;
    }
    try {
      const contract = await rpc('workflow.getContract', { id: cleanId });
      if (seq !== contractReqSeq) return;
      if (!contract || !Array.isArray(contract.inputs)) {
        panel.classList.add('hidden');
        return;
      }
      const latestNode = store.getNode(node.id) || node;
      const bindingMap = parseBindingsText(latestNode.config && latestNode.config.inputBindings);
      const inputsHtml = contract.inputs.length > 0
        ? `<div class="section-label" style="margin:0 0 4px;">${escapeHtml(t('subwf.contractInputs', null, 'Contract Inputs'))} (${contract.inputs.length})</div>`
          + contract.inputs.map((v) => {
            const vType = v.type || 'string';
            const classified = classifyContractBinding(bindingMap[v.name] || '', vType);
            const isExpr = classified.mode === 'expression';
            const inputControl = (vType === 'bool' && !isExpr)
              ? `<select class="input wf-contract-input" data-ckey="${escapeHtml(v.name)}" data-vtype="${escapeHtml(vType)}" data-mode="fixed">
                   <option value="" ${classified.value === '' ? 'selected' : ''}>(default: ${escapeHtml(String(v.default ?? false))})</option>
                   <option value="true" ${classified.value === 'true' ? 'selected' : ''}>true</option>
                   <option value="false" ${classified.value === 'false' ? 'selected' : ''}>false</option>
                 </select>`
              : `<input class="input ${isExpr ? 'mono is-expression' : ''} wf-contract-input" data-ckey="${escapeHtml(v.name)}" data-vtype="${escapeHtml(vType)}" data-mode="${escapeHtml(classified.mode)}" value="${escapeHtml(classified.value)}" placeholder="${escapeHtml(isExpr ? `Expression (e.g. vars.${v.name})` : (v.description || `Fixed ${vType} (default: ${v.default ?? 'null'})`))}" />`;
            return `
              <div class="wf-contract-row" data-row-key="${escapeHtml(v.name)}" data-vtype="${escapeHtml(vType)}">
                <div class="field-label-row">
                  <span class="wf-contract-meta">
                    <label class="field-label mono" style="font-size:11px;" title="${escapeHtml(v.description || '')}">${escapeHtml(v.name)}${v.required ? ' *' : ''}</label>
                    <span class="mono" style="font-size:10px;color:var(--muted);">${escapeHtml(vType)}</span>
                  </span>
                  <div class="mode-pill">
                    <button type="button" class="mode-btn wf-contract-mode-btn ${!isExpr ? 'active' : ''}" data-mode="fixed">Fixed</button>
                    <button type="button" class="mode-btn wf-contract-mode-btn ${isExpr ? 'active' : ''}" data-mode="expression">Expr</button>
                  </div>
                </div>
                ${inputControl}
              </div>`;
          }).join('')
        : `<div class="field-help" style="margin:0;">${escapeHtml(t('subwf.noDeclaredInputs', null, 'No declared input variables on target workflow.'))}</div>`;

      const returnNote = contract.hasReturnNode ? ' · Return' : '';
      const outputsHtml = Array.isArray(contract.outputs) && contract.outputs.length > 0
        ? `<div class="section-label" style="margin:6px 0 4px;">${escapeHtml(t('subwf.autoWiredOutputs', null, 'Auto-Wired Outputs'))} (${contract.outputs.length}${returnNote})</div>
           <div class="wf-contract-chips">${contract.outputs.map((o) => {
             const expr = `nodes.${node.id}.${o.name}`;
             return `<button type="button" class="wf-contract-chip" data-copy="${escapeHtml(expr)}" title="Click to copy ${escapeHtml(expr)}">${escapeHtml(expr)}</button>`;
           }).join('')}</div>`
        : (contract.hasReturnNode
            ? '<div class="field-help" style="margin:6px 0 0;">Uses <code>core.return</code> early exit.</div>'
            : '');

      panel.innerHTML = inputsHtml + outputsHtml;
      panel.classList.remove('hidden');

      const commitContractInput = (el) => {
        const curNode = store.getNode(node.id);
        const nextMap = parseBindingsText(curNode && curNode.config && curNode.config.inputBindings);
        const k = el.dataset.ckey;
        const mode = el.dataset.mode || 'expression';
        const vType = el.dataset.vtype || 'string';
        const formatted = formatContractBinding(el.value, mode, vType);
        if (formatted) nextMap[k] = formatted;
        else delete nextMap[k];
        const serialized = serializeBindingsText(nextMap);
        store.updateNode(node.id, { config: { inputBindings: serialized } });
        syncSiblingInputBindingsField(serialized);
        onAnyChange();
      };

      const bindContractControl = (el) => {
        const evtName = el.tagName === 'SELECT' ? 'change' : 'input';
        el.addEventListener(evtName, () => commitContractInput(el));
      };

      panel.querySelectorAll('.wf-contract-input').forEach(bindContractControl);

      panel.querySelectorAll('.wf-contract-row').forEach((row) => {
        const vType = row.dataset.vtype || 'string';
        const cKey = row.dataset.rowKey;
        const buttons = row.querySelectorAll('.wf-contract-mode-btn');
        buttons.forEach((btn) => {
          btn.addEventListener('click', () => {
            const nextMode = btn.dataset.mode === 'fixed' ? 'fixed' : 'expression';
            const oldCtrl = row.querySelector('.wf-contract-input');
            if (!oldCtrl || oldCtrl.dataset.mode === nextMode) return;
            buttons.forEach((b) => b.classList.toggle('active', b === btn));

            const curVal = oldCtrl.value;
            let nextCtrl;
            if (vType === 'bool' && nextMode === 'fixed') {
              nextCtrl = document.createElement('select');
              nextCtrl.className = 'input wf-contract-input';
              const normBool = curVal.trim().toLowerCase();
              nextCtrl.innerHTML = `<option value="">(default)</option><option value="true" ${normBool === 'true' ? 'selected' : ''}>true</option><option value="false" ${normBool === 'false' ? 'selected' : ''}>false</option>`;
            } else {
              nextCtrl = document.createElement('input');
              nextCtrl.className = `input ${nextMode === 'expression' ? 'mono is-expression' : ''} wf-contract-input`;
              nextCtrl.value = curVal;
              nextCtrl.placeholder = nextMode === 'expression' ? `Expression (e.g. vars.${cKey})` : `Fixed ${vType}`;
            }
            nextCtrl.dataset.ckey = cKey;
            nextCtrl.dataset.vtype = vType;
            nextCtrl.dataset.mode = nextMode;
            oldCtrl.replaceWith(nextCtrl);
            bindContractControl(nextCtrl);
            commitContractInput(nextCtrl);
          });
        });
      });

      panel.querySelectorAll('.wf-contract-chip').forEach((chip) => {
        chip.addEventListener('click', () => {
          const expr = chip.dataset.copy;
          if (navigator.clipboard) navigator.clipboard.writeText(expr).catch(() => {});
          showToast(`Copied ${expr}`);
        });
      });
    } catch {
      if (seq !== contractReqSeq) return;
      panel.classList.add('hidden');
      panel.innerHTML = '';
    }
  }

  select.addEventListener('change', () => {
    const val = select.value;
    if (!val) return;
    inp.value = val;
    store.updateNode(node.id, { config: { [p.key]: val } });
    onAnyChange();
    refreshContractPanel(val);
  });

  inp.addEventListener('change', () => {
    renderSelectOptions();
    refreshContractPanel(inp.value.trim());
  });

  if (inp.value.trim()) {
    refreshContractPanel(inp.value.trim());
  }
}

// =============================================================================
// 16. Boot
// =============================================================================

applyTheme(state.settings.theme);
syncCanvasToolMode();
renderDashboard();
renderLogs();
connect();
