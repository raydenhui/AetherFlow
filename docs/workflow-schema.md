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
- **`WorkflowEdge` visual options:** `routing` (`"bezier"` | `"step"` | `"straight"`), `loopSide` (`"top"` | `"bottom"`), `aboveNodes` (`bool`), `color` (hex CSS color), `label` (wire badge text), and `bend` (`{ x, y }` manual handle point). All visual fields are optional, ignored by `WorkflowRunner`, and omitted from JSON when `null` for full backward compatibility with schema v1 files.

### Validation Rules (`WorkflowValidator`)
- `schemaVersion` must be `1`.
- `id` must match `^[a-zA-Z0-9_-]{1,64}$` (enforced by `WorkflowValidator` and `WorkflowRepository` to prevent path traversal).
- Every workflow must have **exactly one** `core.start` node.
- Node IDs and edge IDs must be unique, every edge must connect valid ports on existing nodes, and each `(fromNode, fromPort)` may have at most one outgoing edge.
- Expression syntax, `{{ ... }}` templates, loop/delay bounds, regex patterns, and static sub-workflow cycles are checked before execution.
- `ValidateForSave` warns on unknown/Ghost node types and missing sub-workflows so graphs with unloaded packs stay saveable; `ValidateForRun` treats them as hard errors.
- Variables marked `"exposed": true` appear as quick-tweak fields in the in-game ImGui Runner HUD.

### Resilience & Error Routing
Every node inherits a `resilience` block handled uniformly by `WorkflowRunner`:
- `timeoutMs` (`0` disables timeout): cancels the node attempt via a linked `CancellationTokenSource` and yields error code `TIMEOUT`.
- `maxRetries` and `retryDelayMs`: retries faulted or timed-out attempts off-thread before failing the node.
- **`exec.error` port:** If a node faults after retries and has an outgoing `exec.error` edge, `WorkflowRunner` sets `vars.lastErrorCode` and `vars.lastErrorMessage` and transfers control to the recovery branch instead of aborting the workflow.

## Expression Language (`ExpressionEvaluator`)

Expressions run completely off-thread using a pure-C# Pratt parser with cached ASTs.

- **Field interpolation:** Any string parameter containing `{{ expr }}` is rendered as a template. If the entire parameter is a single `{{ expr }}` block (for example `"{{ vars.npcDataId }}"`), `ResolveValueAsync` preserves the typed `WorkflowValue` (`int`, `bool`, `double`, `string`).
- **Variable & output paths:** `vars.<name>` (or `$vars.<name>`), `nodes.<nodeId>.<outputKey>` (or `$nodes.<nodeId>.<outputKey>`).
- **Operators:** `+`, `-`, `*`, `/`, `%`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `!`, short-circuiting `&&` and `||`, and parentheses `(...)`.

### Built-In Functions

| Function | Threading | Returns |
| :--- | :--- | :--- |
| `itemCount(itemId[, hqOnly])` | Micro-dispatched via `IGameGateway` | Inventory count (`int`). |
| `leveAllowances()` | Lock-free `LatestSnapshot` | Remaining levequest allowances (`int`). |
| `acceptedLeves()` | Lock-free `LatestSnapshot` | Active accepted leve count (`int`). |
| `gil()` | Lock-free `LatestSnapshot` | Current Gil (`int`). |
| `territoryId()` | Lock-free `LatestSnapshot` | Current `TerritoryType` ID (`int`). |
| `isLoggedIn()` / `isBetweenAreas()` / `isDead()` / `isInCombat()` / `isMounted()` / `isOccupied()` | Lock-free `LatestSnapshot` | Player state flags (`bool`). |
| `targetDataId()` / `targetName()` | Lock-free `LatestSnapshot` | Current target's `BaseId` or name. |
| `addonVisible(name)` | Lock-free `LatestSnapshot` | Whether tracked addon `name` is currently visible (`bool`). |
| `hasCondition(flagName)` | Lock-free `LatestSnapshot` | Whether condition flag is active (`bool`). |
| `distanceTo(x, y, z)` | Lock-free `LatestSnapshot` | 3D distance from player to `(x, y, z)` (`double`). |
| `len(str)` / `contains(haystack, needle)` / `min(a, b)` / `max(a, b)` | Pure off-thread | String/math helpers. |

## Built-In MVP Node Catalog (17 Nodes)

All MVP nodes are standalone and require no external plugins. Parameters may include optional `visibleWhen` metadata (`{ "paramKey": "...", "values": [...] }`) so both the Web Studio and In-Game ImGui Editor hide irrelevant fields for the active mode.

| Category | Type ID | Exec Outputs | Summary |
| :--- | :--- | :--- | :--- |
| **Control Flow** | `core.start` | `exec.out` | Entry point; outputs `startedAtUtc`. |
| | `core.if` | `exec.true`, `exec.false`, `exec.error` | Branches on a boolean expression. |
| | `core.while` | `exec.body`, `exec.done`, `exec.error` | Condition loop with `maxIterations` safety cap. |
| | `core.for` | `exec.body`, `exec.done`, `exec.error` | Numeric range loop (`from`, `to`, `step`, `indexVar`). |
| | `core.delay` | `exec.out` | Off-thread async wait (`durationMs`). |
| | `core.waitUntil` | `exec.out`, `exec.error` | Polls an expression off-thread every `pollIntervalMs` until true. |
| | `core.subWorkflow` | `exec.out`, `exec.error` | Invokes another workflow by ID with isolated variables, optional input/output bindings, and call-depth protection. |
| **State & Data** | `core.setVariable` | `exec.out`, `exec.error` | Evaluates an expression and writes `vars.<name>`. |
| | `core.log` | `exec.out` | Writes a structured log entry (`INFO`/`WARN`/`ERROR`). |
| **NPC & UI** | `game.interactNpc` | `exec.out`, `exec.error` | Finds nearest targetable NPC by `BaseId` (`dataId`), interacts, optionally waits for `expectedAddon`, then settles. |
| | `game.talkAdvance` | `exec.out`, `exec.error` | Advances `Talk` until closed; tolerates `TextAdvance` auto-skip. |
| | `game.selectMenu` | `exec.out`, `exec.error` | Auto-detects `SelectString` or `SelectIconString` (or targets one explicitly) and clicks by regex match or `fallbackIndex`. |
| | `game.selectYesNo` | `exec.out`, `exec.error` | Clicks Yes/No on `SelectYesno` with optional prompt guard; tolerates `YesAlready`. |
| | `game.closeAddons` | `exec.out` | Closes all open NPC/UI windows (or specific comma-separated addons), catching nested parent menus like `GuildLeve` returning to `SelectString`. |
| **Quests & Turn-In** | `game.leveAction` | `exec.out`, `exec.error` | Waits for `GuildLeve` and accepts a levequest by ID or title. |
| | `game.handOverItem` | `exec.out`, `exec.error` | Hands over HQ/NQ items in `Request` addon via `AgentNpcTrade` and settles. |
| | `game.completeTurnIn` | `exec.out`, `exec.error` | Waits for `JournalResult` or `JournalAccept` and clicks Complete, Accept, or Decline. |
