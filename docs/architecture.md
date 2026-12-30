# Architecture

AetherFlow separates workflow logic, game actuation, and visual editing into three strict boundaries so workflow bugs cannot freeze FFXIV and core logic tests offline in milliseconds.

## File Map

| Path | Target | Role |
| :--- | :--- | :--- |
| `src/AetherFlow.Core/Model/` | `net10.0` | `WorkflowGraph` (with typed `WorkflowVariable` contract fields `Direction`/`Required`/`Description`, optional `NodeCompletionConfig`, `WorkflowTrigger` definitions, and wire visual metadata), `WorkflowValue` (with cached `JsonValuePayload`, `1 MiB` / depth `32` bounds), `NodeDefinition` (with `ParameterFieldType.WorkflowPicker`, `SupportsCompletionCondition`, and `NodeCompletionPresets`), `WorkflowDependencyIndex` (`WorkflowContractInfo`, `UsedBy`/`Calls`/`CycleCreatingIds`), `WorkflowSubWorkflowExtractor` (single-entry/single-exit subgraph refactoring with variable flow inference), `WorkflowValidator`, `ValidationIssue`, `WorkflowGraphEditor` (including `"json"` variables, `ExtractToSubWorkflow`, and sub-workflow reference rewriting), `WorkflowFlowSorter`, `WorkflowItemExtractor`, and JSON serialization. |
| `src/AetherFlow.Core/Abstractions/` | `net10.0` | `GameStateSnapshot` (including `WatchedItemSnapshot`, `CapturedMenuInfo`, `CapturedLeveEntry`, `CapturedInventoryItem`), `ItemSearchEntry`, `IWorkflowResolver`, `IPluginSettingsStore`, and the async `IGameGateway` contract. |
| `src/AetherFlow.Core/Expressions/` | `net10.0` | Pure-C# Pratt `ExpressionEvaluator` (`ParsePostfix()`, `??`, ternary `?:`, 3-tier root precedence with `$node`/`$json`/`$prev`/`$item`/`$index`/`$before`/`$trigger`, `ExtractReferencedVariables`, and cached ASTs), `ExpressionDataHelpers` (23 pure JSON/array/string/math/type helpers), `{{ ... }}` templating, and thread-safe `ExpressionCatalog`. |
| `src/AetherFlow.Core/Runtime/` | `net10.0` | `WorkflowRunner` (background async engine with sub-workflow call stacks, per-run child graph caching, `core.return` early-exit & auto-wired output/inout merging, `ExecutionFrame` / `CompiledGraphMetadata` loop state & `$json`/`$prev`/`$item`/`$index`/`$trigger` tracking, muted-node bypass, mid-graph Run From Here with `RunStartOptions`, safe `DryRunGameGateway` simulation, post-action completion polling, `$trigger.*` context, opt-in stuck-loop watchdog, live `LogLevel` filtering via `LogLevelFilter` that never suppresses `ERROR` or safety pauses/stops, single-node testing, and run history), `WorkflowTriggerEngine` (off-thread GameState/Interval/Chat/Hotkey trigger evaluator with coalesced instant wakeup, dynamic 50–200 ms poll delay, stale-key pruning, two-level arming, lock-free immediate kill-switch, and Skip/QueueOne/Preempt policies), `EmergencyStopCoordinator` (unified non-blocking Emergency Stop coordinating immediate trigger kill-switch, off-thread disarm completion, and runner stop), `DryRunGameGateway`, `MainThreadMicroDispatcher`, `SafetyPolicy` (edge-latched logout, death, zone-change, cutscene, duty-pop, Tell, and GM-chat rules), `SlashCommandParser`, `SlashCommandExecutor`, `INodeHandler`, `INodeValidator`, `NodeExecutionContext`, `RunSnapshot`. |
| `src/AetherFlow.Core/Nodes/` | `net10.0` | Thread-safe `BuiltInNodeRegistry` (`INodeProvider` + `CatalogChanged`, guarding both `core.*` and `game.*` against external shadowing), pure game-matching helpers (`TurnInSlotSelector`, `MenuOptionMatcher`, `GuildLeveEntryResolver` for off-thread `GuildLeve` title cross-verification), and the 21 standalone built-in nodes (including `core.transform`, `core.switch`, `core.forEach`, and `core.return`). |
| `src/AetherFlow.Core/Extensions/` | `net10.0` | Pure extension abstractions (`IIpcInvoker`, `IBatchIpcInvoker`, `IExternalStateStore`, `IExtensionHost`, `ITier3AddonTransport`), lock-free `ExternalStateStore` (with duplicate-namespace rejection, 64-field cap, and `ExpressionCatalog` `ext.<namespace>.*` sync), Tier 1 `PackManifest` / `PackManifestValidator` / `DeclarativePackNodeHandler` / `DeclarativePackManager` / `PackStatePollScheduler`, Tier 3 `Tier3AddonManifest` / `Tier3AddonNodeHandler` / `Tier3AddonManager`, and `CompositeExtensionHost`. |
| `src/AetherFlow.Core/Localization/` | `net10.0` | Pure zero-CDN `LocalizationCatalog` (`T`, `TranslateNodeLabel`, `GetBundle`) and embedded flat JSON dictionaries (`en.json`, `zh-TW.json`, `zh-CN.json`, `ja.json`) with strict fallback to `en` then key (never mixing `zh-CN` and `zh-TW`) and clean English schema fallback for untranslated third-party `pack.*` / `ext.*` nodes. |
| `src/AetherFlow.Core/Diagnostics/` | `net10.0` | Rate-limited fail-open `FrameGuard` (injectable `TimeProvider`, log callback, zero-alloc `Run<TState>`), `LogLevelFilter` (`LogSeverity`, shared `DEBUG`/`INFO`/`WARN` minimum-level parser/gate and log search/clipboard formatting helpers), and bounded async `SessionLogFile` writer for dev diagnostics. |
| `src/AetherFlow.Core/Storage/` | `net10.0` | Atomic `WorkflowRepository` (`IWorkflowResolver`, `Rename`, `RenameWithReferences`, `SaveAndRenameWithReferences`, `DeleteGuarded`, `Duplicate`, `ImportJson`, `ImportInput`, `InstantiateTemplate`, `ExportJson`, `ExportShareCode`, fail-open rolling 5-version backups under `.backups/<workflowId>/` with `ListBackups` / `RestoreBackup`, `Changed`), `ItemCatalogSearch` (pure 3-tier exact-ID / prefix / substring item ranking with zero-alloc numeric ID matching), `CoalescedAsyncSaver` (non-overlapping off-thread config persistence with error callback and unload flush), `WorkflowTemplates` (5 curated validator-verified starter blueprints), `WorkflowShareCodec` (`AF1:` deflate+Base64URL share codes with `256 KiB` compressed / `1 MiB` decompressed bomb guards and read-only `AnalyzePreflight`), and off-thread `ExecutionHistoryStore` (`ExecutionHistoryModels`, atomic `index.json` + `runs/<runId>.json`, retention/25 MiB cap pruning, corrupt-index recovery, zero-I/O `Volatile.Read` summaries). |
| `src/AetherFlow.Core/Web/` | `net10.0` | Wine-safe `LocalWebBridge` (`TcpListener` + `WebSocket.CreateFromStream`) and JSON-RPC DTOs. |
| `src/AetherFlow.Plugin/` | `net10.0-windows7.0` | `Plugin` (initializes native Dalamud API 15 `Axis14` CJK `IFontHandle` once at startup with zero bundled `.ttf` files, and owns unified startup + `OnSettingsChanged` runtime sync for `LogLevel`, `StuckWatchdogThreshold`, `MaxLogsPerRunRecord`, and `ExecutionHistoryStore`), `Configuration`, `ConfigurationMigration` (delegates persisted value normalization to `PluginSettingsSnapshot.Normalize`), and `PluginSettingsBridge` (lock-free `Volatile.Read` snapshots/selection + off-thread detached-clone persistence via `CoalescedAsyncSaver`). |
| `src/AetherFlow.Plugin/Diagnostics/` | `net10.0-windows7.0` | `AetherFlowLog` (`IPluginLog` + dev `SessionLogFile` with live `LogLevel` gating via `LogLevelFilter` on `Debug`/`Information` while always emitting `Warning`/`Error`) and thin `FrameGuard` adapter wiring `AetherFlow.Core.Diagnostics.FrameGuard` to `AetherFlowLog`. |
| `src/AetherFlow.Plugin/Extensions/` | `net10.0-windows7.0` | `DalamudDynamicIpcInvoker` (cached compiled `GetIpcSubscriber` delegates, 1 s TTL plugin-loaded cache, `MainThreadMicroDispatcher` routing, single-op batched field reads), background `ExtensionStatePoller` (`PeriodicTimer` driving `PackStatePollScheduler`), and `AddonIpcHost` (Tier 3 `AetherFlow.*` CallGate providers, `{ipcPrefix}.*` clients, and 2 s unload watchdog). |
| `src/AetherFlow.Plugin/Game/` | `net10.0-windows7.0` | `ECommonsGameGateway` (using `MainThreadMicroDispatcher`, zero-ID `GuildLeve` accept guard, event-driven `ContentsFinderConfirm` tracking, `ClientLanguage` snapshot publishing, 4 Hz single-pass watched inventory polling, zero-allocation `ExtensionValues` snapshot assignment, and off-thread `GuildLeveEntryResolver` delegation), `GuildLeveReader` (isolated unsafe `AddonGuildLeve` / `AtkComponentTreeList228` and `QuestManager` leve reader), `NpcTradeHandover` (isolated unsafe `Request` / `UIState.NpcTrade` / `AgentNpcTrade` handover adapter using `TurnInSlotSelector`), `ItemMetadataCache` (off-thread Lumina `Item` / `Leve` cache delegating search ranking to `ItemCatalogSearch`, plus cached `ResolveLuminaSheetRef` lookups), `TriggerEventPump` (zero-allocation `Volatile`-swapped hotkey scanner with chat/ImGui input suppression and `IChatGui` channel forwarder), and `GlobalSafetySupervisor` (thin adapter over `SafetyPolicy` with O(1) `IChatGui.ChatMessage` Tell/GM counters and side-effect-free delegation to `EmergencyStopCoordinator`). |
| `src/AetherFlow.Plugin/UI/` | `net10.0-windows7.0` | Sinophone-aligned ImGui `RunnerHudWindow` (`/af`), compact pinnable `MiniHudWindow` (`/af mini`, `AllowPinning = true`, `RespectCloseHotkey = false`), and `UiTheme` (`UiTheme.Scale` via `ImGuiHelpers.GlobalScale`, dismissible alert banners with 6 s monotonic auto-clear) with Runner HUD (live Run, safe Dry Run, and amber `DRY RUN` pill), flow-ordered standalone Workflow Editor (`[Flow]`/`[List]` view via cached `WorkflowFlowSorter` + `WorkflowHealthSummary` + `pin.Outputs` serialization with `CatalogChanged` invalidation, unsaved-edit `Save / Discard / Cancel` navigation prompt, node Disable/Bypass toggle, Run From Here / Dry Run From Here, 1-click `+ Add Next`, 50-step Undo/Redo, inline `ExpressionCatalog` helper, Starter Templates Gallery, one-click `AF1:` Share Code export, and 2-step Import Preflight without browser), Game State viewer (with live Watched Inventory and `Extensions`), clipped History & Logs tables (`ImGuiListClipper` with `DEBUG` filter, text search, and `Copy Logs`), localized labels with native `Axis14` CJK font push when active, and live-synced Settings (including UI Language, `LogLevel`, `Copy Session Log Path`, and async **Reload Packs**); zero synchronous disk I/O in `Draw()`. |
| `src/AetherFlow.Plugin/Resources/Web/` | Embedded | Zero-CDN visual studio (`index.html`, `styles.css`, `app.js`, `graph-store.js`, `node-catalog.js`, `ws-client.js`, `studio-helpers.js`, `icon.png`, `favicon.svg`) embedded inside `AetherFlow.dll`. See [docs/web-editor.md](web-editor.md). |
| `tests/AetherFlow.Tests/` | `net10.0` | Offline xUnit unit, property, contract, stress, and loopback WebSocket security tests. |
| `tests/web/` | Node 22 | Zero-npm `node --test` unit and seeded property suites for `graph-store.js`, `node-catalog.js`, `ws-client.js`, and `studio-helpers.js`. |

## Threading Contract

AetherFlow uses three distinct execution lanes. Crossing a lane is only allowed through the explicit mechanisms below.

```mermaid
flowchart LR
    subgraph Web["Browser Editor (External Process)"]
        UI["HTML/SVG Canvas + Schema Inspector"]
    end

    subgraph IO["Background IO Thread(s)"]
        Bridge["LocalWebBridge (TcpListener + WebSocket)"]
    end

    subgraph Worker["Background Workflow Thread (Task.Run)"]
        Runner["WorkflowRunner + ExpressionEvaluator + Nodes"]
    end

    subgraph Main["FFXIV Main Thread (IFramework.Update <= 0.5 ms)"]
        Super["GlobalSafetySupervisor"]
        Snap["GameStateSnapshot Publisher (Volatile.Write)"]
        Queue["MainThreadMicroDispatcher (<= 2 ops/frame)"]
    end

    UI <-->|127.0.0.1 HTTP + WS| Bridge
    Bridge <-->|RPC + RunSnapshot| Runner
    Runner -->|Lock-Free Volatile.Read| Snap
    Runner <-->|Async DispatchAsync| Queue
    Super -->|Cancels CTS| Runner
```

### 1. Background Workflow Worker (`WorkflowRunner`)
- Runs on `Task.Run` with a per-run `CancellationTokenSource`.
- Owns graph traversal, muted-node bypass (`WorkflowNode.Disabled` emits `"skipped"` pins and skips handlers/completion waits), mid-graph Run From Here (`RunStartOptions.StartFromNodeId` + `SeededNodeOutputs`), safe Dry-Run simulation (`DryRunGameGateway` passes read-only queries through to live game state while simulating all mutating UI/NPC calls and completion waits with zero `MainThreadMicroDispatcher` write ops), loop counters, sub-workflow call stacks (`MaxCallDepth = 16`), `ExpressionEvaluator`, retries, timeouts, optional post-action completion polling (capturing lock-free `PreActionBaseline` as `$before` per attempt), opt-in stuck-loop watchdog (`StuckWatchdogThreshold`, pausing with `WARN` when a `game.*` node repeats `N` consecutive times with unchanged Territory, Gil, Leves, and visible addons), breakpoints, pause/step gates, run history (`RecentRuns` / `TriggerSource`), and log capture.
- Never touches Dalamud services, ImGui, or `FFXIVClientStructs` directly.

### 2. FFXIV Main Thread (`IFramework.Update`)
- `Plugin.OnFrameworkUpdate` and `Plugin.DrawUi` run inside `FrameGuard`, which catches unhandled exceptions fail-open with rate-limited error logging so a bad frame never crashes the game or spams `/xllog`.
- `ECommonsGameGateway.TickMainThread()` publishes an immutable `GameStateSnapshot` at most every `50 ms` (20 Hz) via `Volatile.Write`, including lightweight `IsInCutscene`, `IsBoundByDuty`, event-driven `IsDutyPopped` (`ContentsFinderConfirm`) flags, and the reference-stable `ExtensionValues` map from `IExternalStateStore.LatestValueMap`. Background expressions read `LatestSnapshot` with zero locks.
- Watched inventory counts (up to 64 items, combining user-pinned IDs from `Configuration.WatchedItemIds` and workflow auto-discovered IDs from `WorkflowItemExtractor`) are polled at `250 ms` (4 Hz) or immediately after watch-spec updates and `HandOverItemAsync`. `ECommonsGameGateway` scans `Inventory1..4` and `Crystals` in single passes into reusable buffers and reuses the exact same `WatchedItems` instance when counts are unchanged (0 B steady-state allocation). Lumina item name resolution and catalog search run strictly off-thread inside `ItemMetadataCache`.
- `MainThreadMicroDispatcher` drains at most `2` queued micro-operations or `0.5 ms` per frame. It uses non-blocking `CancellationTokenRegistration.Unregister()` (never blocking `.Dispose()`), evicts cancelled operations without spending the op budget while checking `maxBudgetMs` every `16` evictions, and uses `TaskCreationOptions.RunContinuationsAsynchronously` on every `TaskCompletionSource<T>` so awaiting nodes resume on the thread pool and never hijack the game thread.
- `GlobalSafetySupervisor` maintains lock-free `Interlocked` Tell and GM chat counters from `IChatGui.ChatMessage` (strict O(1) enum switch with zero allocations), reads settings via lock-free `IPluginSettingsStore.GetSettings()`, delegates `Ctrl+Shift+Backspace`, logout, GM chat (immediate `Stop` with `ForceDisarmTriggers = true`, disarming armed triggers even when `DisarmTriggersOnEmergencyStop` is `false`), unconsciousness, cutscene, Duty Finder pop, incoming Tell (opt-in), and unexpected `TerritoryType` checks to pure `SafetyPolicy`, and routes stops through `EmergencyStopCoordinator` with zero main-thread logging, config saves, or JSON serialization.
- `RunnerHudWindow.Draw()` and `MiniHudWindow.Draw()` perform zero synchronous disk I/O; `MiniHudWindow` reads only `Volatile.Read` snapshots, stays pinnable (`AllowPinning = true`), ignores `Esc` (`RespectCloseHotkey = false`), and optionally auto-shows while running or paused (`ShowMiniHudWhenRunning`). `PluginSettingsBridge` serves `GetSettings()` and `SelectedWorkflowId` via lock-free `Volatile.Read` and saves detached `Configuration` clones off-thread through `CoalescedAsyncSaver` outside `_gate`. Workflow starts (`WorkflowRunner.StartAsync`), trigger arm/disarm, workflow list refreshes, edits, saves, deletes, template instantiations, share-code exports, `.json` file imports/exports, and extension pack reloads all run off the render thread via `Task.Run` / `RunBackgroundIo`.

### 3. Background IO Thread (`LocalWebBridge`)
- Listens on `IPAddress.Loopback` (`127.0.0.1`) using `System.Net.Sockets.TcpListener`.
- Serves static embedded web files over HTTP/1.1 and upgrades `/ws` via `WebSocket.CreateFromStream`.
- Runs a `TimeProvider`-backed `PeriodicTimer` loop pushing `game.status` at 2 Hz when at least one client is connected (doing zero work when `_clients.IsEmpty`), keeping `Plugin.OnFrameworkUpdate` free of WebSocket and JSON work.
- Routes server broadcasts through a bounded `Channel<ServerPushEvent>` background serialization pump (`BroadcastLoopAsync`), coalescing `run.state` and `game.status` into latest-value slots so bursts never evict terminal run state or trigger JSON serialization on caller, UI, or game threads.
- Dispatches per-client RPC calls concurrently (up to `8` in-flight, `32` pending) with immediate bypass for priority control methods (`run.stop`, `run.pause`, `run.resume`, `run.step`, `run.stepInto`, `run.stepOver`, `run.stepOut`) so a blocked `run.testNode` never delays Emergency Stop.
- Gives each connected `WebSocketClient` three outbound priority lanes drained by one dedicated async writer pump: Priority 1 unbounded `_rpcReplyOutbound` (RPC replies and initial connect frames), Priority 2 coalesced `_latestRunStateJson` / `_latestGameStatusJson` slots, and Priority 3 bounded `_broadcastOutbound` (capacity 128, `DropOldest` for logs/info events).
- Parallelizes `workflow.preflightImport` item name lookups (up to `4` concurrent, `1.5 s` budget) so slow metadata lookups cannot stall the RPC.
- Never uses `System.Net.HttpListener` because Windows `http.sys` fails or deadlocks on WebSocket upgrades under Wine / XIVLauncher.Core.

## Loopback Web Editor Security

Because WebSocket commands can start workflows and actuate FFXIV UI, `LocalWebBridge` enforces multiple layers of defense:

1. **Loopback bind only:** `TcpListener(IPAddress.Loopback, port)` refuses LAN/external traffic.
2. **Connection & request limits:** Enforces `MaxConcurrentHttpConnections = 32` and `MaxWebSocketClients = 16` (`503 Service Unavailable` when saturated), a 5-second header read timeout, 16 KiB max header size (`431 Request Header Fields Too Large`), rejects non-`GET` methods (`405 Method Not Allowed`), and rejects malformed request lines, invalid percent-encoding, or missing WebSocket upgrade headers (`400 Bad Request`).
3. **DNS rebinding guard:** Every HTTP and WebSocket request must carry a single `Host` header equal to `127.0.0.1:<port>` or `localhost:<port>` (`403 Forbidden` otherwise).
4. **256-bit per-session token & Origin guard:** Generated via `RandomNumberGenerator.GetBytes(32)` on plugin load. `/ws?token=<secret>` is checked with `CryptographicOperations.FixedTimeEquals`, and any `Origin` header must match `http://127.0.0.1:<port>` or `http://localhost:<port>` (`401 Unauthorized` otherwise). The browser editor extracts `?token=` into `sessionStorage` and strips it from the address bar via `history.replaceState`.
5. **WebSocket frame cap & browser headers:** Incoming WebSocket messages larger than 2 MiB are closed with RFC 6455 status `1009` (`MessageTooBig`). All HTTP responses emit a port-pinned `Content-Security-Policy` (`connect-src 'self' ws://127.0.0.1:<port> ws://localhost:<port>; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'`), `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, and `X-Content-Type-Options: nosniff`.

## WebSocket JSON-RPC Protocol

Client requests follow `{ "id": "<reqId>", "method": "<name>", "params": { ... } }` and receive `{ "id": "<reqId>", "ok": true|false, "result": ..., "error": ... }`.

| Method | Purpose |
| :--- | :--- |
| `registry.getNodeSchemas` | Returns all `NodeDefinition` schemas used to build the palette and Inspector. |
| `expression.getCatalog` | Returns all canonical `ExpressionSymbolDescriptor` entries (built-in and extension namespaces) from `ExpressionCatalog`. |
| `template.list` / `template.instantiate` | Lists the 5 curated starter templates (`WorkflowTemplateSummary[]`) and creates a new workflow from a template via `WorkflowRepository.CreateNew` with automatic unique ID generation. |
| `workflow.list` / `workflow.get` / `workflow.save` / `workflow.rename` / `workflow.duplicate` / `workflow.delete` | Lists (with validation health summaries), reads, saves, renames (with optional `updateReferences` caller rewrite), duplicates, and deletes (guarded via `WorkflowDependencyIndex` unless `force: true`) workflow JSON files in `<PluginConfigDir>/workflows/`. |
| `workflow.import` / `workflow.export` / `workflow.exportShareCode` / `workflow.preflightImport` | Validates and imports `AF1:` share codes, `AF1B:` sub-workflow bundles (with per-workflow `resolutions`, atomic write/rollback, and static reference remapping), or raw workflow JSON (always forcing `triggersEnabled: false`), exports formatted JSON or compact `AF1:` / `AF1B:` share codes (`{ id, code, byteLength }`, optional `sanitize: true` and `includeSubWorkflows: true`), and runs strictly read-only import preflight inspection (single or bundle, merged declared + inferred packs against active extension namespaces, ghost nodes, NPC/Item IDs with off-thread name lookup, sub-workflows, exposed variables, trigger audit summary, ID conflicts, and validation issues). |
| `workflow.listBackups` / `workflow.restoreBackup` | Lists up to 5 rolling save backups under `.backups/<workflowId>/` (newest first, with node/edge counts and sizes) and restores a validated backup atomically while backing up the current live file first. |
| `workflow.validate` | Runs `WorkflowValidator.ValidateForSave` and `ValidateForRun` on `{ workflow }` or `{ id }` and returns `{ saveIssues, runIssues, canSave, canRun }`. |
| `workflow.getContract` / `workflow.references` / `workflow.extractSubWorkflow` | Returns a workflow's typed `WorkflowContractInfo` (`inputs`, `outputs`, `hasReturnNode`), returns `WorkflowDependencyReport` (`usedBy`, `calls`, `dynamicCallSites`, `cycleCreatingIds`), or extracts a selected subgraph into a new child workflow via `WorkflowGraphEditor.ExtractToSubWorkflow` (read-only `preview: true` or atomic child-only `WorkflowRepository.CreateNew` preserving single-step parent undo). |
| `run.start` / `run.pause` / `run.resume` / `run.step` / `run.stepInto` / `run.stepOut` / `run.stop` / `run.logs` / `run.history` / `run.testNode` | Controls `WorkflowRunner` execution (including `startPaused`, depth-aware `StepOver` / `StepInto` / `StepOut` across nested sub-workflows, unified `EmergencyStopCoordinator` on `run.stop`, and per-frame `ExecutionFrameSnapshot` `Variables`/`NodePins`/`LastEdgeId`), reads recent logs and completed run summaries (`run.history` backed by `IExecutionHistoryStore` with depth/`WorkflowId` traces), and dry-runs individual nodes live via `TestSingleNodeAsync`. |
| `history.list` / `history.get` / `history.delete` / `history.clear` / `history.export` | Queries paginated persisted execution summaries, loads full `RunHistoryDetail` traces/logs off-thread (with `WorkflowGraph.IsValidId` path-traversal checks), deletes/clears records, and exports run detail JSON. |
| `logs.clear` | Clears `WorkflowRunner`'s structured log ring buffer. |
| `debug.setBreakpoints` | Updates active breakpoints, accepting workflow-scoped `"workflowId:nodeId"` entries (matched at any call-stack depth) and backward-compatible bare `"nodeId"` entries (matched on the root frame `Depth == 0` only). |
| `capture.targetNpc` / `capture.openAddons` / `capture.openMenu` / `capture.openLeves` / `capture.inventoryItems` / `game.status` | Live game pickers (NPC, addons, open menu options, open/accepted leves, player inventory) and `GameStateSnapshot` reads dispatched via `IGameGateway`. |
| `game.searchItems` / `game.setWatchedItems` / `game.watchWorkflow` | Searches cached Lumina items off-thread, persists pinned watched item IDs (`Configuration.WatchedItemIds`), and updates workflow auto-discovered watched items via `WorkflowItemExtractor`. |
| `expression.eval` | Evaluates raw expressions or `{{ ... }}` templates off-thread (1500 ms timeout, side-effect-free) against live `GameStateSnapshot` and active/default variables. |
| `settings.get` / `settings.update` / `settings.reset` | Reads, persists, and resets plugin & studio settings (including `language`: `auto\|en\|zh-TW\|zh-CN\|ja`) via `IPluginSettingsStore` (`PluginSettingsBridge`). |
| `i18n.getBundle` | Resolves the active or requested locale (`{ lang? }`) against `ClientLanguage` / OS culture via `LocalizationCatalog` and returns `{ lang, resolvedLang, strings }` with strict English fallback. |
| `triggers.status` / `triggers.setArmed` / `triggers.setWorkflowEnabled` | Queries `TriggerStatusSnapshot`, arms/disarms automatic triggers globally, and toggles per-workflow `TriggersEnabled`. |
| `extensions.list` / `extensions.reloadPacks` | Lists loaded packs and addons with status (`Active` / `PluginMissing` / `Faulted`) and reloads `<PluginConfigDir>/packs/*.pack.json` off-thread without restarting FFXIV (clearing IPC delegate caches). |
| `extensions.listSamplePacks` / `extensions.installSamplePack` / `extensions.importPack` | Lists embedded curated sample packs (`vnavmesh`, `lifestream`) from `SamplePackCatalog` with installed state, installs a sample pack atomically into `<PluginConfigDir>/packs/`, and validates/imports custom `.pack.json` manifests (1 MiB cap, optional `overwrite`) before reloading. |

Server push events follow `{ "event": "<name>", "payload": ... }`:
- `run.state` — Published on every node transition, pause, fault, or completion.
- `run.log` — Published for each structured `RunLogEntry`.
- `game.status` — Published at 2 Hz from `LocalWebBridge`'s background `PeriodicTimer` loop with the latest `GameStateSnapshot` while clients are connected.
- `registry.changed` — Published whenever `INodeRegistry.CatalogChanged` fires, carrying the updated `NodeDefinition` list.
- `expression.catalogChanged` — Published whenever `ExpressionCatalog.CatalogChanged` fires (for example when third-party extension namespaces register or unload).
- `workflow.changed` — Published whenever `WorkflowRepository.Changed` fires (`saved`, `renamed`, `deleted`) so connected editors stay live-synced with in-game edits.
- `history.changed` — Published whenever `IExecutionHistoryStore.HistoryChanged` fires (`added`, `deleted`, `cleared`, `pruned`) with `{ kind, runId, totalCount }`.
- `triggers.state` — Published whenever global arming, workflow trigger enablement, or queue depth changes (`TriggerStatusSnapshot`).
- `triggers.fired` — Published whenever a trigger launches, queues, skips, or fails (`TriggerFiredEvent`).
- `extensions.changed` — Published whenever extension packs reload or a state provider transitions status (`Active` / `PluginMissing` / `Faulted`).
- `settings.changed` — Published whenever `IPluginSettingsStore.SettingsChanged` fires so plugin and browser settings stay live-synced.

For details on the browser studio layout, wire rendering, and pure ES module split, see [docs/web-editor.md](web-editor.md).

## In-Game Slash Command CLI (`/af` / `/aetherflow`)

`/af` and `/aetherflow` commands parse deterministically through pure `SlashCommandParser` and dispatch off-thread via `SlashCommandExecutor` so neither workflow file I/O nor loopback socket binding ever blocks `ICommandManager` on the FFXIV main thread. Local feedback is queued to a lock-free `ConcurrentQueue` drained inside `FrameGuard` (`IChatGui.Print` / `IChatGui.PrintError`).

| Command | Behavior |
| :--- | :--- |
| `/af` / `/af open` | Toggle or explicitly open the in-game Runner HUD. |
| `/af run <id\|"name"> [k=v ...]` | Resolve workflow (exact ID, then exact Name), validate, coerce overrides, and start off-thread (`TriggerSource = "command"`). |
| `/af toggle <id\|"name"> [k=v ...]` | Stop the workflow if it is currently active; start it if idle; refuse with active workflow name if a different workflow is running. |
| `/af dryrun <id\|"name"> [k=v ...]` | Start workflow in safe Dry-Run simulation mode (`DryRun = true`, zero live UI clicks). |
| `/af pause` / `/af resume` / `/af step` / `/af stop` | Direct non-blocking execution controls on `WorkflowRunner`. |
| `/af mini` | Toggle the compact pinned Mini-HUD overlay. |
| `/af list` | List saved workflow IDs, names, and node counts to local chat. |
| `/af web` | Start `LocalWebBridge` off-thread (if stopped) and open Web Studio in the system browser. |
| `/af help` | Print concise command summary to local chat. |

## Extensibility Architecture

AetherFlow never loads raw third-party C# `.dll` files via nested `AssemblyLoadContext`. That avoids unload leaks, type-identity bugs, and Wine instability. Instead, extensibility uses pure managed IPC and JSON in three tiers:

1. **Tier 1 (Shipped — Declarative JSON / IPC Packs):** Drop `*.pack.json` manifests into `<PluginConfigDir>/packs/` and click **Reload Packs** in Settings. `DeclarativePackManager` validates each file in isolation, registers `pack.<packId>.*` nodes (`SupportsCompletionCondition = true`) into `BuiltInNodeRegistry`, and registers `ext.<namespace>.*` state into `ExternalStateStore` and `ExpressionCatalog`. `DalamudDynamicIpcInvoker` compiles and caches `GetIpcSubscriber` delegates once per signature, caches loaded plugins on a 1 s TTL, and routes `mainThread: true` calls through `MainThreadMicroDispatcher`. `ExtensionStatePoller` runs on a background `PeriodicTimer`, batches all fields of a provider into 1 micro-dispatch op per interval (`>= 250 ms`), skips unloaded plugins, and backs off for 5 s after 3 consecutive errors. Reference packs for `vnavmesh` and `Lifestream` ship under `docs/examples/packs/`.
2. **Tier 2 (Planned — Sandboxed Code Node):** Optional pure-managed **Jint 4.x** JavaScript node with `Engine.PrepareScript()` caching and strict `MaxStatements`, `TimeoutInterval`, `LimitMemory`, and `LimitRecursion` limits.
3. **Tier 3 (Shipped — Standalone Dalamud Addon Plugins over JSON-over-IPC):** Third-party C# addons ship as normal Dalamud plugins with zero binary reference to `AetherFlow.dll`. `AddonIpcHost` exposes five host CallGates (`AetherFlow.ApiVersion`, `AetherFlow.RegisterAddon`, `AetherFlow.UnregisterAddon`, `AetherFlow.PushState`, and `AetherFlow.OnHostReady`) and calls addon execution CallGates (`{ipcPrefix}.Start`, `{ipcPrefix}.Poll`, `{ipcPrefix}.Cancel`, and optional `{ipcPrefix}.QueryState`). Startup runs `DeclarativePackManager.ReloadPacks()` before calling `AddonIpcHost.BroadcastHostReady()` inside one background task so namespace ownership is deterministic. Manifests enforce `apiVersion` (`1..CurrentApiVersion`), reject `addonId` collisions owned by another active plugin, opt into `includeVariables: true` (`StringComparer.Ordinal`, default `false`), and honor `queryStateMainThread` routing. `.Start`/`.Poll` responses cap at `256 KiB` UTF-8 and `64` output keys (`ADDON_PROTOCOL_ERROR`). Execution runs off-thread by default (`mainThread: false`) and routes opt-in `mainThread: true` nodes through `MainThreadMicroDispatcher` with `RunContinuationsAsynchronously`. `PushState` caps payloads at `64 KiB` and swaps `ExternalStateStore` lock-free via `Volatile.Write`. A 2 s background watchdog and `IpcNotReadyError` handling clean up crashed or unloaded addons automatically, preserving saved workflow nodes as Ghost Nodes. `CompositeExtensionHost` surfaces both Tier 1 packs and Tier 3 addons together in `extensions.list`, Web Studio Settings, and ImGui Settings.
