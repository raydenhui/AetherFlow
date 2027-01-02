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
import { createDashboardView } from './dashboard-view.js';
import { createInspectorView } from './inspector-view.js';
import { createModalsView, syncModalFocusStack } from './modals-view.js';
import { createCanvasView } from './canvas-view.js';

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

const LAN_REMOTE_DEFAULTS = Object.freeze({
  lanRemoteEnabled: false,
  lanRemoteBindAddress: '',
  lanRemotePort: 38413,
  lanRemoteAllowTriggerArming: true,
  lanRemoteAllowDebugStep: true,
  lanRemotePersistPairedDevices: true
});

function mergeLanRemoteSettings(normalized, raw, fallback = LAN_REMOTE_DEFAULTS) {
  const src = raw && typeof raw === 'object' ? raw : {};
  const fb = fallback && typeof fallback === 'object' ? fallback : LAN_REMOTE_DEFAULTS;
  const rawPort = src.lanRemotePort !== undefined ? Number(src.lanRemotePort) : Number(fb.lanRemotePort);
  const lanRemotePort = Number.isFinite(rawPort) && rawPort > 0
    ? Math.min(65535, Math.max(1024, Math.trunc(rawPort)))
    : LAN_REMOTE_DEFAULTS.lanRemotePort;
  return {
    ...normalized,
    lanRemoteEnabled: src.lanRemoteEnabled !== undefined ? Boolean(src.lanRemoteEnabled) : Boolean(fb.lanRemoteEnabled),
    lanRemoteBindAddress: typeof src.lanRemoteBindAddress === 'string' ? src.lanRemoteBindAddress : String(fb.lanRemoteBindAddress || ''),
    lanRemotePort,
    lanRemoteAllowTriggerArming: src.lanRemoteAllowTriggerArming !== undefined ? Boolean(src.lanRemoteAllowTriggerArming) : Boolean(fb.lanRemoteAllowTriggerArming),
    lanRemoteAllowDebugStep: src.lanRemoteAllowDebugStep !== undefined ? Boolean(src.lanRemoteAllowDebugStep) : Boolean(fb.lanRemoteAllowDebugStep),
    lanRemotePersistPairedDevices: src.lanRemotePersistPairedDevices !== undefined ? Boolean(src.lanRemotePersistPairedDevices) : Boolean(fb.lanRemotePersistPairedDevices)
  };
}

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

  settings: mergeLanRemoteSettings(normalizeSettings(DEFAULT_STUDIO_SETTINGS), LAN_REMOTE_DEFAULTS),
  settingsDraft: null,
  settingsTab: 'safety',
  lanRemoteStatus: null,
  lanRemoteInterfaces: [],
  lanRemotePairing: null,
  lanRemoteEditingDeviceId: null,
  lanRemoteRenameDraft: '',
  lanRemoteBusy: false,
  lanRemoteQrTimer: null,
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
  bridgeStatusMeta: null,
  dragGeometryCache: null,
  importPreflightState: null,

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
// View Module Wiring (dashboard-view, inspector-view, modals-view, canvas-view)
// =============================================================================
const viewCtx = {
  $,
  EDGE_COLOR_PALETTE,
  addCtxHeader,
  addCtxItem,
  addCtxSep,
  addLocalLog,
  addNodeCentered,
  applyExtensionsPayload,
  applyServerSettings,
  applyStageTransform,
  buildStartTriggerBadgeHtml,
  captureStagePointer,
  closeAlignMenu: (...args) => canvasView.closeAlignMenu(...args),
  closeContextMenu,
  closeQuickNodePicker,
  copyText,
  copyWorkflowShareCode,
  createLanPairingCode,
  defaultPortColor,
  deleteExecutionRecord,
  duplicateWorkflowById,
  els,
  exportExecutionJson,
  flushCoalescedTextEdit,
  getEffectivePin: (...args) => canvasView.getEffectivePin(...args),
  getSingleSelectedNodeId,
  hasNodeBreakpoint: (...args) => canvasView.hasNodeBreakpoint(...args),
  insertIntoActiveInput,
  installSamplePack,
  isActiveCtxPort,
  isEditableElement,
  isHandModeActive,
  loadExecutionDetail,
  openDialog: (...args) => modalsView.openDialog(...args),
  openEdgeContextMenu,
  openImportPackDialog,
  openLivePickerModal: (...args) => modalsView.openLivePickerModal(...args),
  openMultiSelectionContextMenu,
  openNodeContextMenu,
  openPortContextMenu,
  openStudioModal: (...args) => inspectorView.openStudioModal(...args),
  openSubWorkflowWithBreadcrumb,
  openWireInsertPicker,
  openWorkflowRowContextMenu,
  patchCanvasValidationBadges,
  portClass,
  refreshLanRemoteState,
  refreshWorkflowList,
  reloadExtensionPacks,
  renameLanDevice,
  renderCanvas: (...args) => canvasView.renderCanvas(...args),
  renderInspector: (...args) => inspectorView.renderInspector(...args),
  requestClearHistory,
  requestDeleteWorkflow,
  revokeAllLanDevices,
  revokeLanDevice,
  rpc,
  saveCollapsedGameStateGroups,
  saveWorkflow,
  scheduleValidation,
  selectNode,
  setPinnedWatchedItem,
  setSelectedNodes,
  showContextMenuAt,
  showToast,
  showView,
  startRun,
  state,
  stopLanQrTimer,
  store,
  t,
  tNode,
  testSingleNode,
  toggleBreakpoint,
  toggleMuteSelectedNodes,
  toggleNodeSelection,
  token,
  updateExecutionBadge,
  updateNodeCardInPlace: (...args) => canvasView.updateNodeCardInPlace(...args),
  updateNodeTextCoalesced,
  wireWorkflowPickerControl
};
const dashboardView = createDashboardView(viewCtx);
const inspectorView = createInspectorView(viewCtx);
const modalsView = createModalsView(viewCtx);
const canvasView = createCanvasView(viewCtx);
const { renderHistoryPane, renderExecutionsView, renderDashboard, renderNodesCatalog, trapFocusInContainer, addSchemaToCanvasFromCatalog, openNodeDetailDrawer, closeNodeDetailDrawer, renderNodeDetailDrawer, openExprRefDrawer, closeExprRefDrawer, renderExprRefList } = dashboardView;
const { renderGameStatePanel, closeExprAutocomplete, renderInspector, openStudioModal, renderStudioOutput } = inspectorView;
const { openSettingsModal, renderSettingsModal, syncDialogCtrlGuard, openDialog, closeDialog, openUnsavedChangesModal, openShortcutsModal, closeShortcutsModal, toggleShortcutsModal, closeLivePickerModal, renderLivePickerList, fetchLivePickerData, syncLivePickerTabUI, openLivePickerModal, closeTemplatesModal, renderTemplatesGallery, openTemplatesModal, closeImportPreflightModal, updateImportFormatBadge, renderImportPreflightReview, openImportDialog, openTriggersModal, closeTriggersModal, openTriggerEditDialog } = modalsView;
const { addAnnotationAt, renderAnnotations, syncMinimapVisibility, toggleMinimap, renderMinimap, panFromMinimapClientPoint, hasNodeBreakpoint, getEffectivePin, updateNodeCardInPlace, renderCanvas, cancelPendingEdgeUpdates, scheduleRenderEdges, scheduleRenderMinimap, scheduleDraftWireUpdate, invalidateDragGeometryCache, captureDragGeometryCache, resolveEdgePalette, getNodeDimensions, clearDraftWire, renderEdges, positionEdgeCustomizer, closeAlignMenu, renderSelectionBar, selectEdge, toggleEdgeBendEdit, renderEdgeCustomizer, openEdgeLabelDialog } = canvasView;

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
  setBridgeStatus(state.bridgeStatusMode || (state.connected ? 'online' : 'offline'), state.bridgeStatusDetail || '', state.bridgeStatusMeta);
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
  state.bridgeStatusMeta = meta || null;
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
  state.settings = mergeLanRemoteSettings(
    normalizeSettings(raw, DEFAULT_STUDIO_SETTINGS),
    raw,
    options.fallbackLan || state.settings
  );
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
    state.settings = mergeLanRemoteSettings(
      normalizeSettings({ ...state.settings, watchedItemIds: nextIds }, DEFAULT_STUDIO_SETTINGS),
      state.settings,
      state.settings
    );
    renderGameStatePanel();
    return true;
  }

  try {
    const res = await rpc('game.setWatchedItems', { pinnedItemIds: nextIds });
    if (res && Array.isArray(res.pinnedItemIds)) {
      state.settings = mergeLanRemoteSettings(
        normalizeSettings({ ...state.settings, watchedItemIds: res.pinnedItemIds }, DEFAULT_STUDIO_SETTINGS),
        state.settings,
        state.settings
      );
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

function stopLanQrTimer() {
  if (state.lanRemoteQrTimer !== null) {
    clearInterval(state.lanRemoteQrTimer);
    state.lanRemoteQrTimer = null;
  }
}

function updateLanQrCountdownDom() {
  const pairing = state.lanRemotePairing;
  if (!pairing || !pairing.expiresAtUtc) {
    stopLanQrTimer();
    return;
  }
  const remainingSec = Math.max(0, Math.ceil((Date.parse(pairing.expiresAtUtc) - Date.now()) / 1000));
  if (remainingSec <= 0) {
    state.lanRemotePairing = null;
    stopLanQrTimer();
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server' && !isLanRemoteSettingsInputFocused()) {
      renderSettingsModal();
    }
    return;
  }
  const countdownEl = document.getElementById('remote-qr-countdown');
  if (countdownEl) {
    countdownEl.textContent = t('remote.qrExpiresIn', { 0: remainingSec }, `QR expires in ${remainingSec}s`);
    countdownEl.style.color = remainingSec <= 20 ? 'var(--warning-text)' : 'var(--success)';
  }
}

function syncLanQrTimer() {
  stopLanQrTimer();
  if (!state.lanRemotePairing || !state.lanRemotePairing.expiresAtUtc) return;
  if (els.settingsBackdrop.classList.contains('hidden') || state.settingsTab !== 'server') return;
  state.lanRemoteQrTimer = setInterval(updateLanQrCountdownDom, 1000);
}

function isLanRemoteSettingsInputFocused() {
  const active = document.activeElement;
  if (!active || !els.settingsContent || !els.settingsContent.contains(active)) return false;
  return active.id === 'remote-rename-input' || active.id === 'set-lan-port';
}

function applyLanRemoteStatus(payload) {
  if (!payload || typeof payload !== 'object') return;
  state.lanRemoteStatus = payload;
  if (!payload.isRunning || payload.activePairing === null) {
    state.lanRemotePairing = null;
    stopLanQrTimer();
  }
  if (state.lanRemoteEditingDeviceId) {
    const stillExists = Array.isArray(payload.devices) && payload.devices.some((d) => d && d.deviceId === state.lanRemoteEditingDeviceId);
    if (!stillExists) {
      state.lanRemoteEditingDeviceId = null;
      state.lanRemoteRenameDraft = '';
    }
  }
  if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server' && !isLanRemoteSettingsInputFocused()) {
    renderSettingsModal();
    syncLanQrTimer();
  }
}

async function refreshLanRemoteState() {
  if (!state.connected) return;
  try {
    const [status, interfaces] = await Promise.all([
      rpc('remote.status').catch(() => null),
      rpc('remote.listInterfaces').catch(() => null)
    ]);
    if (Array.isArray(interfaces)) state.lanRemoteInterfaces = interfaces;
    if (status) applyLanRemoteStatus(status);
    else if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server' && !isLanRemoteSettingsInputFocused()) {
      renderSettingsModal();
    }
  } catch {
    // Keep last known LAN status snapshot when bridge is briefly unavailable.
  }
}

async function createLanPairingCode() {
  if (!state.connected) {
    showToast('Connect to the FFXIV plugin to generate a pairing QR code.');
    return;
  }
  if (state.lanRemoteBusy) return;
  state.lanRemoteBusy = true;
  if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server') {
    renderSettingsModal();
  }
  try {
    const created = await rpc('remote.createPairingCode');
    state.lanRemotePairing = created;
    const status = await rpc('remote.status').catch(() => null);
    if (status) state.lanRemoteStatus = status;
    showToast('Pairing QR code generated.');
  } catch (err) {
    showToast(`Failed to generate QR code: ${err.message}`);
  } finally {
    state.lanRemoteBusy = false;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server') {
      renderSettingsModal();
      syncLanQrTimer();
    }
  }
}

async function renameLanDevice(deviceId, rawLabel) {
  const label = String(rawLabel || '').trim();
  if (!label) {
    showToast('Device label cannot be empty.');
    return;
  }
  if (!state.connected || state.lanRemoteBusy) return;
  state.lanRemoteBusy = true;
  try {
    const updated = await rpc('remote.renameDevice', { deviceId, label });
    state.lanRemoteEditingDeviceId = null;
    state.lanRemoteRenameDraft = '';
    const status = await rpc('remote.status').catch(() => null);
    if (status) state.lanRemoteStatus = status;
    showToast(updated && updated.label ? `Renamed device to "${updated.label}".` : 'Device renamed.');
  } catch (err) {
    showToast(`Rename failed: ${err.message}`);
  } finally {
    state.lanRemoteBusy = false;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server') {
      renderSettingsModal();
      syncLanQrTimer();
    }
  }
}

async function revokeLanDevice(deviceId) {
  if (!state.connected || state.lanRemoteBusy) return;
  state.lanRemoteBusy = true;
  try {
    await rpc('remote.revokeDevice', { deviceId });
    const status = await rpc('remote.status').catch(() => null);
    if (status) state.lanRemoteStatus = status;
    showToast('Paired device revoked.');
  } catch (err) {
    showToast(`Revoke failed: ${err.message}`);
  } finally {
    state.lanRemoteBusy = false;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server') {
      renderSettingsModal();
      syncLanQrTimer();
    }
  }
}

async function revokeAllLanDevices() {
  if (!state.connected || state.lanRemoteBusy) return;
  state.lanRemoteBusy = true;
  try {
    const res = await rpc('remote.revokeAll');
    const count = Number(res && typeof res === 'object' ? res.revokedCount : res) || 0;
    state.lanRemotePairing = null;
    state.lanRemoteEditingDeviceId = null;
    state.lanRemoteRenameDraft = '';
    stopLanQrTimer();
    const status = await rpc('remote.status').catch(() => null);
    if (status) state.lanRemoteStatus = status;
    showToast(`Disconnected ${count} paired device(s).`);
  } catch (err) {
    showToast(`Disconnect all failed: ${err.message}`);
  } finally {
    state.lanRemoteBusy = false;
    if (!els.settingsBackdrop.classList.contains('hidden') && state.settingsTab === 'server') {
      renderSettingsModal();
    }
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
  } else if (event === 'remote.devicesChanged') {
    applyLanRemoteStatus(payload);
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

els.templatesClose.addEventListener('click', closeTemplatesModal);
els.templatesBackdrop.addEventListener('mousedown', (e) => {
  if (e.target === els.templatesBackdrop) closeTemplatesModal();
});
els.tplSearch.addEventListener('input', () => renderTemplatesGallery());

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
    state.importPreflightState = { rawInput, preflight: res.preflight };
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
  if (!state.importPreflightState || !state.importPreflightState.rawInput) return;
  els.impPfReviewError.classList.add('hidden');
  const pf = state.importPreflightState.preflight;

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
        input: state.importPreflightState.rawInput,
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
      input: state.importPreflightState.rawInput,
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
  flushCoalescedTextEdit();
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
    if (state.settingsTab === 'server') {
      refreshLanRemoteState();
      syncLanQrTimer();
    } else {
      stopLanQrTimer();
    }
  });
});
const closeSettingsModal = () => {
  stopLanQrTimer();
  els.settingsBackdrop.classList.add('hidden');
};
els.btnSettingsClose.addEventListener('click', closeSettingsModal);
els.btnSettingsCancel.addEventListener('click', closeSettingsModal);
els.settingsBackdrop.addEventListener('mousedown', (e) => { if (e.target === els.settingsBackdrop) closeSettingsModal(); });
els.btnSettingsReset.addEventListener('click', async () => {
  if (state.connected) {
    try {
      const reset = await rpc('settings.reset');
      state.settingsDraft = mergeLanRemoteSettings(
        normalizeSettings(reset, DEFAULT_STUDIO_SETTINGS),
        reset,
        LAN_REMOTE_DEFAULTS
      );
      applyServerSettings(reset, { fallbackLan: LAN_REMOTE_DEFAULTS });
      renderSettingsModal();
      showToast('Settings reset to defaults');
      return;
    } catch (err) {
      showToast(`Reset failed: ${err.message}`);
      return;
    }
  }
  state.settingsDraft = { ...DEFAULT_STUDIO_SETTINGS, ...LAN_REMOTE_DEFAULTS };
  renderSettingsModal();
});
els.btnSettingsSave.addEventListener('click', async () => {
  try {
    const { watchedItemIds: _omitWatched, ...settingsPatch } = state.settingsDraft || {};
    const saved = state.connected
      ? await rpc('settings.update', { settings: settingsPatch })
      : mergeLanRemoteSettings(
          normalizeSettings({ ...state.settings, ...settingsPatch }, DEFAULT_STUDIO_SETTINGS),
          settingsPatch,
          state.settings
        );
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
      scheduleValidation();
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
els.btnUndo.addEventListener('click', () => { flushCoalescedTextEdit(); if (store.undo()) syncAfterHistoryJump(); });
els.btnRedo.addEventListener('click', () => { flushCoalescedTextEdit(); if (store.redo()) syncAfterHistoryJump(); });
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
    flushCoalescedTextEdit();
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
      if (!state.dragGeometryCache) captureDragGeometryCache();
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
  syncModalFocusStack(openModalStack, el, !el.classList.contains('hidden'), document.activeElement, document.body);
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
