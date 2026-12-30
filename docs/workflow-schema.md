# Workflow Schema, Expressions & Node Catalog

## Workflow JSON (`schemaVersion: 1`)

Workflows are stored as UTF-8 JSON files under `<PluginConfigDir>/workflows/<id>.json`. Every file follows `WorkflowGraph`:

```json
{
  "schemaVersion": 1,
  "id": "starter-leve-turnin",
  "name": "Starter: Levequest Turn-In Micro-Loop",
  "description": "Standalone example micro-loop.",
  "requiredPacks": ["core.builtin"],
  "variables": {
    "npcDataId": {
      "type": "int",
      "default": 1037282,
      "exposed": true,
      "label": "Levemete NPC DataId"
    }
  },
  "nodes": [
    {
      "id": "n_start",
      "type": "core.start",
      "label": "Start",
      "position": { "x": 40, "y": 140 },
      "config": {},
      "resilience": { "timeoutMs": 10000, "maxRetries": 0, "retryDelayMs": 500 }
    }
  ],
  "edges": [
    {
      "id": "e1",
      "fromNode": "n_start",
      "fromPort": "exec.out",
      "toNode": "n_while",
      "toPort": "exec.in",
      "routing": "step",
      "loopSide": "top",
      "aboveNodes": true,
      "color": "#8b5cf6",
      "label": "Next Iteration",
      "bend": { "x": 420, "y": 40 }
    }
  ]
}
```

### Optional Metadata Fields
- **`WorkflowGraph.updatedAtUtc`:** Optional UTC timestamp stamped automatically on save and rename for dashboard sorting.
- **`WorkflowVariable` contract fields:** Optional `direction` (`"local"` | `"input"` | `"output"` | `"inout"`, default `"local"`), `required` (`bool`, default `false`), and `description` (`string?`). Existing v1 workflows omit these fields and default to `"local"`. When a sub-workflow finishes (naturally or via `core.return`), `WorkflowRunner` auto-wires all `"output"` and `"inout"` variables plus `core.return` fields onto `nodes.<callNodeId>.*`.
- **Extract Selection to Sub-Workflow (`WorkflowGraphEditor.ExtractToSubWorkflow` / `WorkflowSubWorkflowExtractor`):** Refactors any single-entry, single-normal-exit, non-`core.start` selection into a new child `WorkflowGraph` (`core.start` at `(60, 160)` + shifted subgraph) using static variable flow analysis (`ExpressionEvaluator.ExtractReferencedVariables`) to infer `"input"`, `"output"`, and `"inout"` contracts and wire `inputBindings` / `outputBindings` onto a replacement `core.subWorkflow` call node at the selection centroid.
- **`WorkflowNode.disabled`:** Optional `bool` flag (default `false`, omitted from JSON when `false` for schema v1 compatibility). When `true`, `WorkflowRunner` bypasses the node's handler and completion wait, records a `"skipped"` pin snapshot, and advances along its primary normal output port (`exec.out`, or first non-`exec.error` port).
- **`WorkflowGraph.annotations`:** Optional array of pure-metadata canvas annotations (`WorkflowAnnotation`: `id`, `kind` = `"note"` | `"frame"`, `title`, `text`, `position`, `width`, `height`, `color` = `"amber"` | `"indigo"` | `"emerald"` | `"rose"` | `"slate"`). Omitted from JSON when null or empty for 100% `schemaVersion: 1` compatibility, and ignored completely by `WorkflowRunner`.
- **`WorkflowNode.completion`:** Optional `NodeCompletionConfig` block for post-action verification (`enabled`, `preset`, `presetTarget`, `condition`, `pollIntervalMs`, `timeoutMs`, `stableForMs`, `onTimeout`). Omitted from JSON when `null` for full backward compatibility with schema v1 files.
- **`WorkflowEdge` visual options:** `routing` (`"bezier"` | `"step"` | `"straight"`), `loopSide` (`"top"` | `"bottom"`), `aboveNodes` (`bool`), `color` (hex CSS color), `label` (wire badge text), and `bend` (`{ x, y }` manual handle point). All visual fields are optional, ignored by `WorkflowRunner`, and omitted from JSON when `null` for full backward compatibility with schema v1 files.

### Validation Rules (`WorkflowValidator`)
- `schemaVersion` must be `1`.
- `id` must match `^[a-zA-Z0-9_-]{1,64}$` (enforced by `WorkflowValidator` and `WorkflowRepository` to prevent path traversal).
- Every workflow must have **exactly one** `core.start` node, and `core.start` cannot be disabled (`START_NODE_DISABLED`).
- Node IDs, edge IDs, and optional annotation IDs (when `annotations[]` is present) must be non-empty and unique, every edge must connect valid ports on existing nodes, and each `(fromNode, fromPort)` may have at most one outgoing edge.
- Expression syntax, `{{ ... }}` templates, loop/delay bounds, completion condition syntax/bounds/presets, regex patterns, `core.return` `returnFields` JSON/expression syntax, `core.subWorkflow` `inputBindings`/`outputBindings` syntax, and static sub-workflow cycles are checked before execution. Dynamic `{{ ... }}` `workflowId` values bypass static contract/cycle checks and enforce `MaxCallDepth = 16` at runtime.
- `ValidateForSave` warns on unknown/Ghost node types, missing sub-workflows, unbound required sub-workflow inputs with empty defaults (`MISSING_REQUIRED_SUBWORKFLOW_INPUT`), undeclared sub-workflow `outputBindings` (`UNDECLARED_SUBWORKFLOW_OUTPUT`), disabled nodes with multiple normal outgoing branches (`DISABLED_BRANCH_NODE`), completion timeouts that meet or exceed node timeout (`COMPLETION_EXCEEDS_NODE_TIMEOUT`), and variables whose names shadow reserved Game State namespaces (`SHADOWS_RESERVED_NAMESPACE`) so graphs stay saveable; `ValidateForRun` treats unknown node types and missing sub-workflows as hard errors.
- **Variable types:** `"string"`, `"int"`, `"float"`, `"bool"`, and `"json"` (cached `JsonValuePayload` with `1 MiB` size cap and max nesting depth `32`). Variables marked `"exposed": true` appear as quick-tweak fields in the in-game ImGui Runner HUD.

### Resilience, Post-Action Completion & Error Routing
Every node inherits a `resilience` block handled uniformly by `WorkflowRunner`:
- `timeoutMs` (`0` disables timeout): cancels the node attempt via a linked `CancellationTokenSource` and yields error code `TIMEOUT`.
- `maxRetries` and `retryDelayMs`: retries faulted or timed-out attempts off-thread before failing the node.
- **`exec.error` port:** If a node faults after retries and has an outgoing `exec.error` edge, `WorkflowRunner` sets `vars.lastErrorCode` and `vars.lastErrorMessage` and transfers control to the recovery branch instead of aborting the workflow.

Nodes where `NodeDefinition.supportsCompletionCondition` is `true` (all 8 `game.*` nodes and Tier 1 `pack.*` / Tier 3 `ext.*` extension nodes) also support an optional `completion` block executed off-thread by `WorkflowRunner` (and `TestSingleNodeAsync`) right after the node action returns `Next`:
- **Pre-action baseline (`$before`):** Before each attempt starts, `WorkflowRunner` captures a lock-free `PreActionBaseline` from `IGameGateway.LatestSnapshot` exposing `$before.leveAllowances`, `$before.acceptedLeves`, `$before.gil`, `$before.territoryId`, `$before.isOccupied`, `$before.targetDataId`, and `$before.visibleAddons`. Retries capture a fresh baseline per attempt.
- **Presets & custom expressions:** `custom` evaluates `condition`; built-in presets resolve to `addonClosed` (`!ui.addonVisible("<target>")`), `addonOpened` (`ui.addonVisible("<target>")`), `notOccupied` (`!character.isOccupied`), `levesDecreased` (`leves.allowances < $before.leveAllowances`), `acceptedLevesChanged` (`leves.accepted != $before.acceptedLeves`), and `gilChanged` (`character.gil != $before.gil`).
- **Polling, stability, and timeout:** Polls off-thread every `pollIntervalMs` (clamped `20..5000` ms) under a linked timeout (`min(completion.timeoutMs, remainingNodeTimeout)`, where `timeoutMs: 0` shares the remaining outer timeout). `stableForMs > 0` requires the condition to stay true continuously and resets if it flickers false.
- **Timeout mode & telemetry:** `onTimeout: "fault"` returns `COMPLETION_TIMEOUT` (feeding retries and `exec.error`). `onTimeout: "continue"` logs a warning and continues on `exec.out` with `_completionTimedOut = true`. Completion runs record `_completionWaitMs` and `_completionPolls` in node outputs. Expression syntax/runtime errors fast-fail with `EXPRESSION_ERROR` without burning retries.

## Expression Language (`ExpressionEvaluator` & `ExpressionCatalog`)

Expressions run completely off-thread using a pure-C# Pratt parser with shared `ParsePostfix()` chains (`.prop`, `[expr]`, `(args...)`) and bounded cached ASTs (`MaxExpressionLength = 16384`, `MaxTokenCount = 2048`, `MaxAstNodes = 2048`, `MaxParseDepth = 128`, `MaxCacheEntries = 2048`).

- **Field interpolation:** Any string parameter containing `{{ expr }}` is rendered as a template. If the entire parameter is a single `{{ expr }}` block (for example `"{{ vars.npcDataId }}"`), `ResolveValueAsync` preserves the typed `WorkflowValue` (`int`, `bool`, `double`, `string`, `json`).
- **3-tier root precedence:**
  1. **Explicit workflow roots:** `vars` / `$vars`, `nodes.<id>` / `$nodes.<id>` (single step materializes the node's outputs as a JSON object; two+ steps read a specific output key), `$node["id"].json.<path>` / `$node("id").json.<path>`, `$json.<path>` / `$prev.<path>` (immediately preceding executed node's outputs), `$item` / `$index` (active `core.forEach` or `mapArray` element and index), `$before` (pre-action baseline during completion evaluation), and `$trigger` (active trigger payload when launched by `WorkflowTriggerEngine`).
  2. **Reserved Game State namespaces (case-insensitive):** `character`, `world`, `target`, `inventory`, `leves`, `ui`, `crafting`, `ext`. If a workflow variable shares a namespace name, `WorkflowValidator` emits `SHADOWS_RESERVED_NAMESPACE` and authors can reference it unambiguously via `vars.<name>`.
  3. **Bare variable fallback:** Any other single identifier resolves against `ctx.Variables`.
- **Zero-arg call tolerance:** Zero-arg namespaced properties (for example `character.gil` or `world.territoryId`) accept empty parentheses (`character.gil()`) as well as property access, while passing arguments (`character.gil(1)`) throws `ExpressionException`.
- **Operators:** `+`, `-`, `*`, `/`, `%`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `!`, short-circuiting `&&` and `||`, right-associative strict null-coalescing `??` (falls back to RHS only on `Null`, never on `0`, `false`, or `""`), short-circuiting ternary `cond ? thenExpr : elseExpr`, and parentheses `(...)`.

### Canonical Namespaced Symbols & Legacy Flat Aliases

All 20 legacy flat functions remain permanently supported as first-class aliases alongside the canonical namespaced syntax and global pure data helpers exposed by `ExpressionCatalog`:

| Namespace / Group | Canonical Syntax | Legacy Alias | Threading | Returns |
| :--- | :--- | :--- | :--- | :--- |
| **Character** | `character.gil` | `gil()` | Lock-free `LatestSnapshot` | Current Gil (`int`). |
| | `character.isLoggedIn` / `character.isDead` / `character.isInCombat` / `character.isMounted` / `character.isOccupied` | `isLoggedIn()` / `isDead()` / `isInCombat()` / `isMounted()` / `isOccupied()` | Lock-free `LatestSnapshot` | Character state flags (`bool`). |
| | `character.isInCutscene` | — | Lock-free `LatestSnapshot` | True while watching or occupied in a cutscene (`bool`). |
| | `character.pos.x` / `character.pos.y` / `character.pos.z` | — | Lock-free `LatestSnapshot` | Player world coordinates (`double`). |
| | `character.hasCondition(flagName)` | `hasCondition(flagName)` | Lock-free `LatestSnapshot` | Whether condition flag is active (`bool`). |
| **World** | `world.territoryId` | `territoryId()` | Lock-free `LatestSnapshot` | Current `TerritoryType` ID (`int`). |
| | `world.isBetweenAreas` | `isBetweenAreas()` | Lock-free `LatestSnapshot` | True during loading screens (`bool`). |
| | `world.isBoundByDuty` | — | Lock-free `LatestSnapshot` | True while inside an instanced duty (`bool`). |
| | `world.distanceTo(x, y, z)` | `distanceTo(x, y, z)` | Lock-free `LatestSnapshot` | 3D distance from player to `(x, y, z)` (`double`). |
| **Target** | `target.dataId` / `target.name` / `target.distance` | `targetDataId()` / `targetName()` | Lock-free `LatestSnapshot` | Current target `BaseId`, name, or 3D distance (`int`/`string`/`double`). |
| **Inventory** | `inventory.count(itemId[, hqOnly])` | `itemCount(itemId[, hqOnly])` | Micro-dispatched via `IGameGateway` | Total or HQ-only inventory count (`int`). |
| | `inventory.nq(itemId)` / `inventory.hq(itemId)` | — | Micro-dispatched via `IGameGateway` | NQ-only or HQ-only inventory count (`int`). |
| | `inventory.has(itemId[, minQty[, hqOnly]])` | — | Micro-dispatched via `IGameGateway` | True if inventory holds at least `minQty` (`bool`). |
| **Leves** | `leves.allowances` / `leves.accepted` | `leveAllowances()` / `acceptedLeves()` | Lock-free `LatestSnapshot` | Remaining allowances or accepted leve count (`int`). |
| **UI** | `ui.addonVisible(name)` | `addonVisible(name)` | Lock-free `LatestSnapshot` | Whether tracked addon `name` is currently visible (`bool`). |
| | `ui.isDutyPopped` | — | Lock-free `LatestSnapshot` | True while Duty Finder confirmation (`ContentsFinderConfirm`) is open (`bool`). |
| **Crafting** | `crafting.isCrafting` | — | Lock-free `LatestSnapshot` | True when the `Crafting` condition flag is active (`bool`). |
| **Character** | `character.clientLanguage` | — | Lock-free `LatestSnapshot` | Active FFXIV client language (`en`, `ja`, `de`, `fr`, `zh-CN`, `zh-TW`, `ko`, etc.). |
| **Extensions** | `ext.<plugin>.<field>` | — | Lock-free `LatestSnapshot` | Dynamic third-party addon state (`GameStateSnapshot.ExtensionValues`). |
| **Utilities** | `len(value)` / `contains(haystack, needle)` / `min(a, b)` / `max(a, b)` / `jsonParse(str)` / `jsonStringify(val[, pretty])` / `keys(obj)` / `values(obj)` / `hasKey(obj, key)` / `jsonMerge(objA, objB)` / `first(arr)` / `last(arr)` / `slice(arr, start[, end])` / `pluck(arr, fieldPath)` / `where(arr, fieldPath, op, value)` / `find(arr, fieldPath, value)` / `includes(arr, value)` / `sum(arr[, fieldPath])` / `split(str, sep)` / `join(arr, sep)` / `trim(s)` / `lower(s)` / `upper(s)` / `replace(s, old[, new])` / `startsWith(s, prefix)` / `endsWith(s, suffix)` / `round(n[, digits])` / `floor(n)` / `ceil(n)` / `abs(n)` / `now()` / `coalesce(a, b, ...)` / `typeOf(v)` / `isNull(v)` | — | Pure off-thread | Global JSON, object, array, string, math, clock, and type helpers (`ExpressionDataHelpers` + `now()`). |

### Watched Inventory Auto-Discovery (`WorkflowItemExtractor`)

Live `GameStateSnapshot.WatchedItems` tracks up to 64 items across player bags (`Inventory1..4`) and `Crystals` for inspection in Web Studio and the ImGui Game State tab:
- **Auto-discovery:** `WorkflowItemExtractor` scans the active or edited `WorkflowGraph` for `ParameterFieldType.ItemPicker` parameters (for example `game.handOverItem.itemId`) and expression AST calls to `itemCount(...)`, `inventory.count(...)`, `inventory.nq(...)`, `inventory.hq(...)`, and `inventory.has(...)` whose first argument is an integer literal or `vars.<name>` with an integer default.
- **Normalization & priority:** FFXIV HQ ID offsets (`>= 1_000_000`) normalize to `itemId % 1_000_000`, item `0` is ignored, duplicates are merged, and user-pinned IDs (`Configuration.WatchedItemIds`) take strict priority within the 64-item cap.
- **Authoritative runtime reads:** Workflow execution still evaluates `itemCount(...)` and `inventory.*(...)` via micro-dispatched `IGameGateway.GetItemCountAsync` so branch conditions always read exact authoritative counts.

## Built-In MVP Node Catalog (22 Nodes)

All MVP nodes are standalone and require no external plugins. Parameters may include optional `visibleWhen` metadata (`{ "paramKey": "...", "values": [...] }`) so both the Web Studio and In-Game ImGui Editor hide irrelevant fields for the active mode. All 8 `game.*` nodes set `supportsCompletionCondition: true`, clamp `settleMs` up to `10000 ms`, and ship safer real-game settle defaults (`400–600 ms`) while honoring explicit `settleMs` values saved in existing v1 workflows.

| Category | Type ID | Exec Outputs | Summary |
| :--- | :--- | :--- | :--- |
| **Control Flow** | `core.start` | `exec.out` | Entry point; outputs `startedAtUtc`. |
| | `core.if` | `exec.true`, `exec.false`, `exec.error` | Branches on a boolean expression. |
| | `core.switch` | `exec.case1`, `exec.case2`, `exec.case3`, `exec.case4`, `exec.default`, `exec.error` | Multi-branch router supporting `value` matching and ordered boolean `rules` (`caseCount` 2–4). |
| | `core.while` | `exec.body`, `exec.done`, `exec.error` | Condition loop with `maxIterations` safety cap; emits `iteration`/`iterations` and `maxIterations` for live loop progress. |
| | `core.for` | `exec.body`, `exec.done`, `exec.error` | Numeric range loop (`from`, `to`, `step`, `indexVar`); emits `index`, `iteration`/`iterations`, and `totalIterations` for live loop progress. |
| | `core.forEach` | `exec.body`, `exec.done`, `exec.error` | Iterates a snapshotted JSON array item-by-item or in batches (`batchSize` 1–1000), exposing `itemVar`/`indexVar` and `$item`/`$index`. |
| | `core.delay` | `exec.out` | Off-thread async wait (`durationMs`). |
| | `core.waitUntil` | `exec.out`, `exec.error` | Polls an expression off-thread every `pollIntervalMs` until true. |
| | `core.subWorkflow` | `exec.out`, `exec.error` | Invokes another workflow by `WorkflowPicker` ID with isolated variables, auto-wired `output`/`inout`/`core.return` fields onto `nodes.<callNodeId>.*`, optional input/output bindings, and static contract validation (`MISSING_REQUIRED_SUBWORKFLOW_INPUT`, `UNDECLARED_SUBWORKFLOW_OUTPUT`). |
| | `core.return` | `exec.error` | Terminal early-return node ending the current workflow or sub-workflow frame cleanly and merging evaluated `returnFields` JSON expressions with `output`/`inout` variables onto `nodes.<callNodeId>.*`. |
| **State & Data** | `core.setVariable` | `exec.out`, `exec.error` | Evaluates an expression and writes `vars.<name>`. |
| | `core.transform` | `exec.out`, `exec.error` | Reshapes JSON payloads off-thread (`setFields`, `parseJson`, `filterArray`, `mapArray`) and optionally stores into `targetVar`. |
| | `core.code` | `exec.out`, `exec.error` | Runs sandboxed JavaScript (Jint 4.x, `Interop.Enabled = false`, `4 MiB`, `10,000` statements, depth `64`, timeout `<= 10 s`, read-only `$state`/`$vars`/`$json`/`$prev`/`$nodes`/`$item`/`$index`/`$trigger`) and optionally stores the returned value into `targetVar`. |
| | `core.log` | `exec.out` | Writes a structured log entry (`INFO`/`WARN`/`ERROR`). |
| **NPC & UI** | `game.interactNpc` | `exec.out`, `exec.error` | Finds nearest targetable NPC by `BaseId` (`dataId`), interacts, optionally waits for `expectedAddon`, then settles (default `450 ms`). |
| | `game.talkAdvance` | `exec.out`, `exec.error` | Advances `Talk` until closed (capped at `200` advances with `TALK_LIMIT_EXCEEDED`); tolerates `TextAdvance` auto-skip (default `400 ms`). |
| | `game.selectMenu` | `exec.out`, `exec.error` | Auto-detects `SelectString` or `SelectIconString` (or targets one explicitly) and clicks by locale-safe `localePatterns` (per-locale newline `lang=pattern` or JSON map, auto-filled by `MenuPicker`), optional `luminaSheetRef` (`Sheet:RowId[:ColumnIndex]`, e.g. `Addon:1234`, regex-escaped from read-only Lumina data), `textPattern` fallback, or `fallbackIndex` (default `450 ms`, `schemaVersion: 1` backwards compatible). |
| | `game.selectYesNo` | `exec.out`, `exec.error` | Clicks Yes/No on `SelectYesno` with optional prompt guard and `waitForOpenMs` poll; tolerates `YesAlready` (default `450 ms`). |
| | `game.closeAddons` | `exec.out`, `exec.error` | Closes all open NPC/UI windows (or specific comma-separated addons), catching nested parent menus like `GuildLeve` returning to `SelectString` (default `550 ms`). |
| **Quests & Turn-In** | `game.leveAction` | `exec.out`, `exec.error` | Waits for `GuildLeve` and accepts a levequest by `LevePicker` ID or case-insensitive `titleContains` match (faults cleanly if unmatched; default `550 ms`). |
| | `game.handOverItem` | `exec.out`, `exec.error` | Hands over HQ/NQ items (`ItemPicker`) in `Request` addon via `AgentNpcTrade` and settles (default `600 ms`). |
| | `game.completeTurnIn` | `exec.out`, `exec.error` | Waits for `JournalResult` or `JournalAccept` and clicks Complete, Accept, or Decline (default `600 ms`). |

## Persisted Execution History (`ExecutionHistoryStore`)

Completed, faulted, and aborted runs persist off-thread under `<PluginConfigDir>/history/`:
- `history/index.json` stores a newest-first JSON array of `RunSummary` records (`runId`, `workflowId`, `workflowName`, `status`, `statusReason`, `stepsExecuted`, `startedAtUtc`, `finishedAtUtc`, `durationMs`, plus optional `triggerSource`, `triggerId`, `failedNodeId`, `errorCode`, `nodeCount`, `logCount`, `logsTruncated`, and `traceTruncated`).
- `history/runs/<runId>.json` stores the full `RunHistoryDetail` (`summary`, chronological `trace` of `ExecutionStepTrace` with nesting `depth` and optional `workflowId`, run-scoped `logs`, `nodePins`, `finalVariables`, and `callStack` carrying per-frame sanitized `callingNodeId`, `lastEdgeId`, `variables`, and `nodePins`).
- **Bounds & retention:** Per-run traces cap at `500` steps (first 50 + rolling tail 450), per-run logs cap at `MaxLogsPerRunRecord` (`50–2000`, default `500`), individual string/JSON values truncate at `4096` chars, and disk storage enforces both `MaxExecutionHistoryRecords` (`10–1000`, default `200`) and a `25 MiB` total safety cap on `runs/`.
- **Crash recovery:** Every write uses atomic temp-file replacement. Corrupt `index.json` files are quarantined as `index.corrupt.<utc>.json` and rebuilt from valid `runs/*.json` files. Unwritable directories fail open to an in-memory ring buffer.

## Automatic Workflow Triggers (`WorkflowTriggerEngine`)

Workflows may define optional top-level `triggersEnabled` (`bool`, default `false`) and `triggers` (`WorkflowTrigger[]`, omitted when empty) fields without changing `schemaVersion: 1` or the single `core.start` node invariant:
- **Two-level arming & kill-switch:** Automatic execution requires both global `TriggersArmed` (default `false`) and per-workflow `triggersEnabled`. Every Emergency Stop surface (HUD sidebar, Runner tab, Mini-HUD, Web Studio `run.stop`, `/af stop`, and `Ctrl+Shift+Backspace`) routes through `EmergencyStopCoordinator`, which flips a lock-free trigger kill-switch immediately before stopping the runner and completes disarm persistence/logging off-thread when `DisarmTriggersOnEmergencyStop` (default `true`) is enabled. GM-chat safety stops (`SafetyActionKind.Stop` with `ForceDisarmTriggers = true`) always disarm armed triggers even when `DisarmTriggersOnEmergencyStop` is `false`. Triggers suppress while `!IsLoggedIn || IsBetweenAreas || IsDead` and seed rising-edge state on arm/login.
- **Trigger kinds:**
  - `gameState`: Rising-edge expression check with `holdMs` debounce, `pollIntervalMs` (clamped `>= 1000 ms` when invoking unwatched micro-dispatched `IGameGateway` calls; watched items read zero-dispatch from `LatestSnapshot.WatchedItems`), and `cooldownMs` (`>= 500 ms`).
  - `interval`: Periodic schedule (`intervalMs >= 1000`), `onlyWhenIdle` guard, and optional `condition`.
  - `chat`: Matches `chatTypes` allowlist, `senderFilter`, and regex `chatPattern` (100 ms timeout) off-thread via a bounded channel fed by `IChatGui.ChatMessage`.
  - `hotkey`: Custom chord (e.g. `Ctrl+Alt+1` or `F9`) scanned via a `Volatile`-swapped struct array with zero per-frame allocations, suppressed during FFXIV chat or ImGui `WantTextInput`. Non-function keys require at least one modifier, and `Ctrl+Shift+Backspace` is rejected with `RESERVED_HOTKEY`.
- **Conflict policies:** `skip` (default), `queueOne` (bounded 4-entry deduplicated FIFO re-validated before launch), and `preempt` (stops active run and awaits termination with a 2 s timeout).
- **Runtime payload:** Firing populates `core.start` output `trigger` (accessible via `nodes.<startId>.trigger.*` and `$trigger.*`) and records `TriggerSource` (`trigger:gamestate` / `trigger:interval` / `trigger:chat` / `trigger:hotkey`) and `TriggerId` in `RunSummary`.

## Starter Templates (`WorkflowTemplates`) & Share Codes (`AF1:`)

- **Curated starter templates:** `WorkflowTemplates` ships 7 validator-verified blueprints (`leve-turnin`, `repeat-npc-menu`, `dialog-yesno-guard`, `resilient-retry-pattern`, `subworkflow-caller`, `json-batch-pipeline`, and `typed-subworkflow-worker`) using canonical namespaced expressions and safe FFXIV settle defaults. Instantiating a template creates a unique workflow ID via `WorkflowRepository.CreateNew`.
- **Automatic `requiredPacks` inference (`WorkflowDependencyIndex`):** `InferRequiredPacks` scans node `type` prefixes (`pack.<id>`, `ext.<id>`, and `core.builtin` for `core.*`/`game.*`), parameter expressions/templates (including JSON object fields on `core.transform`, `core.return`, and `core.subWorkflow`), completion expressions, and trigger conditions for `ext.<ns>.*` references. `WorkflowRepository.Save`/`CreateNew`/`SaveAndRename`, `WorkflowRepository.ExportJson`, and `WorkflowShareCodec.Encode` merge declared and inferred packs deterministically (`core.builtin` first). `WorkflowSubWorkflowExtractor` recomputes child and parent `requiredPacks` independently.
- **AF1 share code format (`WorkflowShareCodec`):** `AF1:<base64url>` encodes raw RFC 1951 `DeflateStream` bytes over minified canonical `WorkflowGraph` JSON with transient `updatedAtUtc` stripped (`+` -> `-`, `/` -> `_`, unpadded), `triggersEnabled` forced to `false`, and `requiredPacks` merged. Passing `sanitize: true` to `Encode`, `ExportShareCode`, `ExportJson`, or `WorkflowGraphEditor.ExportToJson` calls `SanitizeForSharing` to strip chat `senderFilter` values as well.
- **AF1B sub-workflow bundle format (`WorkflowShareCodec`):** `AF1B:<base64url>` encodes a `WorkflowShareBundle` (`bundleVersion: 1`, `rootWorkflowId`, `workflows[]` collecting the transitive static `core.subWorkflow` closure, cycle-safe, max `16` workflows). Every bundled workflow has `triggersEnabled: false`, merged `requiredPacks`, and optional `senderFilter` sanitization. `WorkflowRepository.ImportBundle` resolves per-workflow target IDs/overwrites/skips, rewrites remapped static `core.subWorkflow` references, validates every entry before writing, and rolls back atomically on error.
- **Schema migration seam & forward compatibility (`WorkflowSchemaMigration`):** JSON deserialization in `WorkflowRepository`, `WorkflowGraphEditor.ImportFromJson`, and `WorkflowShareCodec` passes through `WorkflowSchemaMigration.DeserializeAndMigrate` (currently a v1 pass-through seam for future v2+ transforms). Both `WorkflowGraph` and `WorkflowNode` carry `[JsonExtensionData]` so unknown additive fields survive round-trips.
- **Disarmed-on-import invariant:** Every import path (`WorkflowRepository.ImportInput`, `WorkflowRepository.ImportBundle`, `WorkflowRepository.ImportJson`, and `WorkflowGraphEditor.ImportFromJson`) forces `triggersEnabled: false` so shared workflows never auto-arm until the user explicitly enables them.
- **Decompression bomb & input guards:** Compressed payloads larger than `256 KiB` are rejected before decompression. Decompression reads incrementally into an 8 KiB buffer and aborts cleanly if decoded UTF-8 output exceeds `1 MiB` (raw JSON imports share the same `1 MiB` cap). Malformed Base64URL, truncated deflate streams, invalid UTF-8, or unsupported `schemaVersion` values return structured errors without throwing or writing disk files.
- **Read-only Import Preflight (`WorkflowImportPreflight`):** Before writing to disk, `WorkflowShareCodec.AnalyzePreflight` / `AnalyzeBundlePreflight` reports format (`shareCode` | `bundle` | `json`), name, `suggestedId`, `idConflict`, node/edge counts, `requiredPacks` (union of declared and inferred packs, evaluated against loaded providers and optional `loadedExtensionNamespaces`), `missingPacks`, `ghostNodeTypes`, `referencedNpcIds`, `referencedItemIds` / `referencedItems` (with best-effort Lumina item names), `referencedSubWorkflowIds`, `missingSubWorkflowIds` (overlaying bundled children so internal bundle refs are not flagged missing), `exposedVariables`, `triggerCount`, `triggerKinds`, `hotkeyChords`, `hadTriggersEnabled`, `hasChatSenderFilter`, `codeNodeCount`, `codeNodes` (truncated script previews for security review), `validationIssues`, `canRun`, `isBundle`, and `bundleWorkflows`.

## Declarative JSON / IPC Packs (`packSchemaVersion: 1`)

Tier 1 packs let players wrap third-party Dalamud plugin IPCs without writing C# code. Place `*.pack.json` files inside `<PluginConfigDir>/packs/`, install curated embedded samples in 1 click, or import a `.pack.json` manifest in Settings.

- **Reserved namespaces & limits:** `BuiltInNodeRegistry` blocks external registration under both `core.*` and `game.*`. Tier 1 nodes must use `pack.<packId>.<node>` (up to `100` nodes per pack, up to `8` IPC arguments per call). All pack nodes set `supportsCompletionCondition: true`.
- **Supported CLR wire types (14):** `void`, `bool`, `byte`, `ushort`, `int`, `uint`, `long`, `float`, `double`, `string`, `vec3` (`System.Numerics.Vector3`), `vec3?` (`Nullable<Vector3>`), `vec3[]` (`List<Vector3>`), and `json` (`string`).
- **Strict argument & poll validation:** `PackManifestValidator` rejects empty arg bindings (non-`vec3` requires `param` or `const`; `vec3`/`vec3?` requires `param`, `const`, or axis fields), unknown `ipc.args[].param` / `ipc.poll.args[].param`, unknown `vec3` `$param` axis references, and unknown `ipc.poll.whenParamTrue` references. Reloading packs clears `DalamudDynamicIpcInvoker`'s compiled delegate cache.
- **IPC execution modes:**
  - `mode: "call"` invokes `ipc.gate` once and stores the return value under `ipc.outputKey` (default `"result"`).
  - `mode: "startAndPoll"` invokes `ipc.gate`, then polls `ipc.poll.gate` every `intervalMs` (clamped `50..5000 ms`, optionally gated by `whenParamTrue`) until the result matches `untilEquals`. On cancellation, timeout, or Emergency Stop, `ipc.cancelGate` runs best-effort.
  - Missing `requiredPlugin` yields `IPC_NOT_READY` faults (`PluginMissing` status). Dry-Run mode resolves expressions and arguments, then simulates IPC without live actuation.
- **Polled state providers (`stateProviders[]`):** Each provider declares a unique `namespace` (`<= 64` fields) registered into `IExternalStateStore` as `ext.<namespace>.<field>`. Duplicate namespace collisions are rejected cleanly. All fields of a provider batch into 1 `MainThreadMicroDispatcher` op per `pollIntervalMs` (clamped `>= 250 ms`), skip unloaded plugins, and trip a 5 s backoff circuit breaker after 3 consecutive errors.
- **Ghost Node preservation:** Removing a pack turns existing workflow nodes into Ghost Nodes (`ValidateForSave` warns while preserving raw config; `ValidateForRun` blocks until the pack returns).
- **Reference samples & guide:** Ready-to-copy manifests for `vnavmesh` and `Lifestream` are embedded via `SamplePackCatalog` and mirrored under `docs/examples/packs/` (`vnavmesh.pack.json`, `lifestream.pack.json`). See [docs/extensions-guide.md](extensions-guide.md) for full schemas and error codes.

## Standalone Dalamud Plugin Addons (Tier 3 JSON-over-IPC)

Third-party C# authors can ship normal Dalamud plugins with zero binary reference to `AetherFlow.dll`:

- **Host CallGates:** `AetherFlow.ApiVersion` (`int` -> `1`), `AetherFlow.RegisterAddon` (`string` manifest JSON -> `{ "ok": true|false, "error"?: "..." }`), `AetherFlow.UnregisterAddon` (`string` addonId -> `bool`), `AetherFlow.PushState` (`(addonId, stateJson)` -> `bool`, capped at `64 KiB` UTF-8), and `AetherFlow.OnHostReady` (`SendMessage(1)` on AetherFlow startup after initial Tier 1 pack scan completes so already-loaded addons re-register deterministically).
- **Manifest versioning & ownership:** Manifests accept optional `apiVersion` (default `1`, rejected outside `1..CurrentApiVersion`). Re-registering an existing `addonId` is rejected while a different loaded `pluginInternalName` actively owns it.
- **Namespaces & limits:** Addon nodes must use `ext.<addonId>.<node>` (`<= 100` nodes, `SupportsCompletionCondition = true`). Both `core.*` and `game.*` are rejected. Optional `stateNamespace` declares up to `64` fields under `ext.<namespace>.<field>` with strict duplicate-namespace rejection across packs and addons.
- **Execution CallGates (`{ipcPrefix}.*`):**
  - `{ipcPrefix}.Start(execId, requestJson)` sends `variables` as `{}` by default unless the node opts into `includeVariables: true` (copied with `StringComparer.Ordinal` to preserve case-distinct variable names).
  - `{ipcPrefix}.Start` and `{ipcPrefix}.Poll(execId)` return `{ "status": "running"|"completed"|"faulted", "nextPort"?: "...", "outputs"?: { ... }, "errorCode"?: "...", "errorMessage"?: "..." }`. Responses are capped at `256 KiB` UTF-8 and `64` output keys; breaches trigger best-effort `.Cancel` and fault with `ADDON_PROTOCOL_ERROR`.
  - `{ipcPrefix}.Cancel(execId)` runs best-effort on timeout, Emergency Stop, or user abort.
  - Optional `{ipcPrefix}.QueryState()` provides a `>= 500 ms` pull fallback (circuit-breaker protected) when an addon does not push state; set manifest `queryStateMainThread: true` to route it through `MainThreadMicroDispatcher` (defaults to `false`).
  - Execution runs **off-thread by default** (`mainThread: false`). Nodes may opt into `mainThread: true` to route through `MainThreadMicroDispatcher` with `RunContinuationsAsynchronously`. Dry-Run mode resolves parameters and simulates execution without calling `{ipcPrefix}.Start`.
- **Unload watchdog & Ghost Nodes:** A 2 s background watchdog and `IPC_NOT_READY` error handling automatically unregister crashed or unloaded addons (`registry.changed`, `expression.catalogChanged`, `extensions.changed`). Saved workflows preserve addon node configs as Ghost Nodes until the addon returns.
- **Developer guide & reference sample:** See [docs/extensions-guide.md](extensions-guide.md) and the CI-validated sample under [docs/examples/addon/](examples/addon/README.md).
