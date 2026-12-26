# Web Studio Design Philosophy & Website Architecture

AetherFlow ships an embedded browser studio served directly from the plugin binary over `127.0.0.1`. This document explains the visual design philosophy and technical architecture of the web editor.

## Design Philosophy

### 1. Dual-View Workspace: Dashboard First, Canvas Second
Players manage many automation loops, drafts, and helpers. Borrowing from n8n's workflow studio, the web UI separates workspace management from graph editing:
- **Workflows Dashboard (`#view-dashboard` / `#dash-pane-workflows`)** gives an immediate overview of every saved workflow. Summary cards show total, valid, warning, and invalid counts. Players can filter, sort, switch between List and Grid layouts, duplicate, import, export, delete, or jump straight into Run or Canvas Edit.
- **Executions History (`#nav-dash-executions` / `#dash-pane-executions`)** promotes persisted run history to the main sidebar with a live count badge (`#nav-exec-count`), clickable status stat strip (`Total Runs`, `Completed`, `Faulted`, `Aborted`), workflow/status/text filters, a clickable retention pill (`stored / max` linking to Settings -> Diagnostics), and expandable run cards (paginated 50 at a time) that lazy-load chronological `Node Trace` (proportional duration bars + `Focus Node`), scoped `Logs`, and `Details & Variables` (with JSON export) over `history.*` RPCs. Settings -> Diagnostics configures `Persist Execution History`, `Max Stored Execution Records` (`10–1000`, presets `50 | 100 | 250 | 500 | 1000`), `Max Logs Per Run`, and Ctrl-guarded history clearing.
- **Nodes Catalog (`#dash-pane-nodes`)** keeps node browsing minimal and grouped by category with collapsible animated accordions, search, and category pills built dynamically from `registry.getNodeSchemas` (covering all 20 built-in nodes including `core.transform`, `core.switch`, and `core.forEach`, plus future Node Packs). Deeper parameters, runtime outputs, error codes, JSON snippets, and the canonical expression symbols (including the 23 pure JSON/array/string/math/type helpers and `"json"` variables) stay tucked inside slide-over detail drawers (`#node-detail-drawer`, `#expr-ref-drawer`) until actively requested, and are also reachable via `?` buttons inside the Canvas palette and Inspector.
- **Canvas Editor (`#view-editor`)** clears away management chrome so the node graph owns the viewport. A slim top bar carries workflow switching, save state, run controls, global **Triggers Armed** toggle (`#btn-triggers-armed` / `#dash-triggers-armed`), workflow **Triggers** editor modal (`#triggers-backdrop`, also opened via the active trigger count badge on `core.start`), connection health, validation status, settings (including `Auto-Disarm Triggers on Emergency Stop`), and theme toggle.

### 2. Progressive Disclosure for Node Editing
Complex nodes have many parameters, expressions, and resilience guards, yet dense forms clutter a canvas. The editor exposes settings in three progressive layers:
1. **Inline Card Preview & Quick Edit:** Each node card previews up to four key parameters. Clicking `Edit` expands a compact inline form directly on the card.
2. **Right Inspector Drawer:** Clicking a node or parameter row opens a slide-in drawer with `Parameters`, `Resilience`, and `Pin Output` tabs. Inputs switch cleanly between `Fixed` literals and `Expr` (`{{ ... }}`) templates with clickable variable chips and live FFXIV target/addon capture buttons. On nodes with `supportsCompletionCondition`, the `Resilience` tab also renders a collapsible **Wait for Completion** section (presets, target capture, poll/timeout/stable-for bounds, and timeout mode), and `game.*` nodes with low `settleMs (< 350 ms)` and no completion condition display a non-destructive upgrade hint.
3. **3-Column Node Studio Modal:** Double-clicking a node header (or clicking `Expand`) opens a full studio view with `Available Context` (including `$before.*` baseline chips for completion-capable nodes) on the left, `Parameters & Resilience` (including collapsible **Wait for Completion**) in the center, and live `Pin Output` plus `Test This Node` on the right.

### 3. Wire Clarity & User Control
Automation loops frequently route back to `core.while` or `core.for` nodes. Traditional single-layer edges hide behind cards and tangle.
- **Two-Layer SVG Rendering:** Forward edges draw on `#edge-layer` beneath node cards. Cycle back-edges, selected wires, active edges, and user-pinned wires promote to `#edge-overlay-layer` above node cards with a subtle background halo casing.
- **Unified `[ + | x ]` Wire Action Pill & Quick Node Picker (`#quick-node-picker`):** Hovering or selecting a wire renders a single flicker-free `[ + | x ]` action pill at `(geom.hx, geom.hy)` with a transparent hover bridge and label clearance (`-24px`). Clicking `+` opens the shared searchable `#quick-node-picker` popover (`ArrowUp`/`ArrowDown`/`Enter`/`Escape`), grouped via `groupNodeCatalog(state.schemas, { inlineInsertOnly: true })` so built-in and extension nodes appear automatically while excluding `core.start`, zero-input, and terminal zero-normal-output schemas. Inserting a node selects the primary non-error output (`exec.true` / `exec.body` / `exec.out`), inherits incoming wire `routing`/`aboveNodes` without kinking bends, nudges overlapping downstream DAG nodes via `computeInsertNodePlacement`, and rolls back atomically in 1 `Ctrl+Z`.
- **Port Right-Click Context Menu (`openPortContextMenu`):** Every `.port-dot` expands its clickable hit target to 25x25px via `::before`, and right-clicking any `.port-dot` or `.port-row` (including named branches and Ghost Node ports) highlights `.port-dot.is-ctx-target` and opens a port-scoped menu. Players can pick **Connect to existing node…** (reusing `#quick-node-picker` with `getConnectableTargets`, `canReachNode` violet `Loop back` cycle badges, named branch pills, and rewire notices), **Add & connect new node…** (direction-aware filtering that allows terminal nodes on output ports and places nodes collision-free via `computeConnectedNodePosition` + atomic `addAndConnectNode`), **Jump to** connected nodes, or **Disconnect** single/all wires on the port (`disconnectPort`) in 1 undo step.
- **Per-Wire Customization & Bend Control:** Players can drag any wire directly (`>= 6px` on `.edge-hit`) to adjust its custom bend, or click/right-click a wire to open the floating Wire Customizer bar or context menu for routing (`Bezier`, `Step`, `Straight`), loop side (`Top` or `Bottom`), `Above Nodes` pinning, color swatches, custom labels, explicit `Bend` diamond handle toggle, `Reset Bend`, or `Insert Any Node…`.
- **Schema Persistence:** All wire preferences serialize into optional fields on `WorkflowEdge` (`routing`, `loopSide`, `aboveNodes`, `color`, `label`, `bend`) while omitting null defaults for clean JSON.

### 4. Collision-Free Visual Hygiene
- **Coordinated Floating Panels:** The left dock (`Nodes` / `Variables` / `Game State`) and the left-side `Console & Diagnostics` drawer (`Logs` / `Validation` / `History`) occupy the same slot and automatically yield to one another so panels never overlap.
- **Zero-Overlap Tidy Layout:** `computeTidyLayout` runs DFS cycle back-edge detection, longest-path DAG layering, barycenter port-priority row ordering, real measured card dimensions, and a strict 2D AABB collision-verification pass. Even with 24px grid snap enabled, no two nodes can overlap. `computeTidySelectionLayout` applies the same layout to a selected subgraph anchored at its `(minX, minY)` without disturbing unselected nodes or unrelated wire bends.
- **Custom Right-Click Menus:** Canvas, node cards, ports, multi-node selections, wires, and dashboard rows replace generic browser menus with viewport-clamped context menus tailored to the clicked element (native menus stay intact inside text inputs).

### 5. n8n-Style Box Selection, Pan Ergonomics & Multi-Node Group Actions
- **Default Select (Marquee) Mode:** Left-dragging empty canvas (`>= 4px`) draws `#selection-marquee` in canvas space and selects all intersecting nodes (including `core.start` so players can reposition Start with a cluster). `Shift + Left-drag` adds to the active selection; plain left-click (`< 4px`) clears selection and closes inline editing. `Shift+Click` (or `Ctrl/Cmd+Click`) toggles card membership, `Ctrl/Cmd+A` selects all nodes, and `Escape` cancels an active marquee or clears selection.
- **Four Pan Paths & Wheel Control:** Players can pan via `Space + Left-drag` (temporary Hand mode, guarded when typing in inputs or modals and cleared on `blur`/`visibilitychange`), middle-mouse drag (`button === 1`, with `auxclick` autoscroll suppressed), `Ctrl/Cmd + Left-drag` on empty canvas, or the bottom dock `Select [V] | Pan [H]` mode toggle. All drag, marquee, pan, bend, and wire-draft interactions use `PointerEvent` capture on `#stage-container`. Pinch-to-zoom (`Ctrl/Cmd + Wheel`) always zooms toward the cursor, while `canvasWheelMode` (`zoom` default, `auto`, or `pan`) configures plain scroll-wheel and trackpad behavior in Canvas Settings.
- **Multi-Node Group Actions (`#selection-bar`):** Selecting 2 or more nodes closes `#inspector-drawer`, highlights internal edges (`.edge-group.is-in-selection`), and opens the top-center `#selection-bar` (mutually exclusive with `#edge-customizer`). Dragging any selected card moves the entire cluster in **1** undo snapshot (with uniform leader-delta 24px grid snapping), while clicking (`< 4px`) collapses selection to that node and opens the Inspector. Bulk `Copy`, `Paste`, `Duplicate`, `Align` (left/center/right/top/middle/bottom/distribute), `Tidy Selection`, `Disconnect`, and `Delete` each record 1 atomic undo step, preserve internal wire styles and translated custom bends, and keep `core.start` protected from copy/duplicate/delete.
- **Canvas Wayfinding (`Ctrl+K`, Sticky Notes / Group Frames, SVG Minimap):**
  - **`Ctrl/Cmd+K` Command Palette (`#cmd-palette-backdrop`):** Opens across Dashboard, Executions, Nodes, and Editor views using pure `buildCommandPaletteItems` for fuzzy-ranked **Jump to Node** (including parameter values), **Add Node**, **Actions**, and **Switch Workflow** with full keyboard navigation.
  - **Sticky Notes & Group Frames (`#annotation-layer`):** Pure-metadata `annotations[]` cards (`z-index: 2` beneath wires and nodes) support create, inline double-click edit, 5 semantic colors (`amber`/`indigo`/`emerald`/`rose`/`slate`), resize handle, and dragging a Group Frame header to move all enclosed nodes (`getNodesInsideFrame` + `moveAnnotationWithNodes`) in 1 atomic undo snapshot.
  - **SVG Minimap (`#canvas-minimap`):** Floating bottom-right `196x128px` overview projected by pure `computeMinimapLayout` / `minimapPointToPan`, highlighting running/faulted nodes and supporting click/drag `PointerEvent` panning. Toggled via `M` or Settings (`showMinimap`, default `true`).

### 6. Local-First, Zero-CDN, Zero-Browser-Dialog UX & Guardrails
- **Zero External Requests:** Production assets under `src/AetherFlow.Plugin/Resources/Web/` load zero external scripts, fonts, or stylesheets. System font stacks render crisp typography offline and obey `LocalWebBridge`'s strict `default-src 'self'` Content Security Policy.
- **Starter Templates Gallery, AF1 Share Codes & Two-Step Import Preflight:** Clicking `Templates` in the Dashboard header (or `Browse Templates…` inside the New Workflow dialog) opens `#templates-backdrop`, filtering the 5 built-in templates via `template.list` and pure `filterTemplates` with 1-click creation through `template.instantiate`. Players can copy compact `AF1:` share codes (`workflow.exportShareCode`) from Dashboard cards, the row context menu, or the Editor `Actions ▾` menu. Clicking `Import` opens `#import-preflight-backdrop`, which accepts `AF1:` share codes (detected live by `isShareCode`), raw JSON, or `.json` files, runs read-only `workflow.preflightImport` to preview required/missing packs, ghost nodes, NPC/Item IDs (with resolved item names), sub-workflow dependencies, exposed HUD variables, validation issues, and ID conflict resolution (rename or Overwrite) before saving through `workflow.import`.
- **Inline HTML Modals & Unsaved-Changes Guardrails:** Every confirmation, create, rename, template gallery, import preflight, variable edit, wire label, and version-backup restore flow uses inline accessible HTML modals. Native `prompt()` and `confirm()` are forbidden and blocked by contract tests. `beforeunload` activates only when `store.isDirty` is true, while switching to a *different* workflow ID opens an inline `Save & Switch` / `Discard & Switch` / `Cancel` dialog (switching between Dashboard, Nodes, Executions, and Editor tabs stays lossless with no prompt).
- **`?` Keyboard Shortcut Sheet (`#shortcuts-backdrop`) & Version Backups:** Pressing `?` (outside text inputs/modals) or clicking `?` in `.canvas-dock-bottom` opens the grouped Keyboard Shortcut Sheet rendered from pure declarative `KEYBOARD_SHORTCUTS` in `graph-store.js`. The Editor `Actions ▾` menu includes **Version Backups…**, listing up to 5 rolling save snapshots via `workflow.listBackups` with 1-click undoable restore via `workflow.restoreBackup`.
- **Dark & Light Theme Parity:** All surfaces, borders, edges, and status badges derive from semantic CSS custom properties under `:root` (Dark) and `[data-theme="light"]` (Light), synced live with plugin settings.

## Website Architecture

### Embedded Asset Delivery
All web assets live under `src/AetherFlow.Plugin/Resources/Web/` and compile into `AetherFlow.dll` as `EmbeddedResource` files:

| File | Role |
| :--- | :--- |
| `index.html` | Dual-view markup shell (`#view-dashboard`, `#view-editor`), `#annotation-layer`, floating docks, console drawer, edge customizer, `#selection-bar`, `#selection-marquee`, `#canvas-minimap`, `Select [V] \| Pan [H]` toolbar toggle, `?` `#shortcuts-backdrop` modal, `#templates-backdrop` gallery, `#import-preflight-backdrop` 2-step modal, `#quick-node-picker` popover, `#cmd-palette-backdrop`, context menu host, and modals. Zero external URLs. |
| `styles.css` | Semantic dark/light design tokens, layout geometry, node cards, sticky notes/frames, expanded 25x25px port hit targets, marquee/selection-bar visuals, unified `[ + \| x ]` edge action pill, `#quick-node-picker` popover, `#cmd-palette-backdrop`, `#canvas-minimap`, templates gallery cards, import preflight badges, shortcut sheet keycaps, backup list, SVG wire styles, drawers, and modals. |
| `graph-store.js` | Pure, zero-DOM ES module owning `GraphStore` state, bounded undo/redo, declarative `KEYBOARD_SHORTCUTS`, `isShareCode` and `filterTemplates` sharing helpers, marquee AABB hit-testing (`computeMarqueeRect`, `hitTestMarquee`, `computeSelectionBounds`), multi-node bulk commands (`moveNodes`, `deleteNodes`, `disconnectNodes`, `alignNodes`), inline wire insertion guards and downstream auto-nudge (`isInlineInsertableSchema`, `getInlineInsertPorts`, `computeInsertNodePlacement`, `insertNodeOnEdge`), port target discovery and collision-free auto-placement (`canReachNode`, `getConnectableTargets`, `computeConnectedNodePosition`, `addAndConnectNode`, `disconnectPort`), wayfinding (`addAnnotation`, `moveAnnotationWithNodes`, `getNodesInsideFrame`, `buildCommandPaletteItems`, `computeMinimapLayout`, `minimapPointToPan`), edge-style-preserving copy/paste/duplicate, typed variable CRUD, wire updates, DFS back-edge detection, edge routing geometry, collision-free `computeTidyLayout` / `computeTidySelectionLayout`, settings normalization (`canvasWheelMode`, `showMinimap`), and dashboard filtering/sorting. |
| `node-catalog.js` | Pure, zero-DOM ES module owning dynamic node grouping (`groupNodeCatalog` with `inlineInsertOnly` and custom filters), category filtering, search, supplemental guide metadata, expression function reference, and JSON snippet generation for both built-in and future extension pack nodes. |
| `app.js` | Browser controller importing `./graph-store.js` and `./node-catalog.js`. Manages WebSocket JSON-RPC, exponential backoff reconnect, live DOM rendering, incremental run-state patching, starter templates gallery, AF1 share-code export, 2-step import preflight review, unsaved-changes guardrails, `?` shortcut sheet, version-backup restore modal, `PointerEvent` canvas marquee/pan/group-drag/wire-bend/minimap/annotation interactions, `Ctrl+K` command palette, port context menus, shared `#quick-node-picker` popover (catalog + target modes), grouped Nodes UI, slide-over detail drawers, and user interactions. |
| `icon.png` | Embedded transparent AetherFlow crystal-node PNG icon used as the browser favicon and sidebar/topbar brand mark under strict CSP. |
| `favicon.svg` | Legacy fallback SVG icon embedded locally alongside `icon.png`. |

`Plugin.LoadEmbeddedWebAssets()` reads these embedded streams once at startup into an in-memory dictionary served by `LocalWebBridge` with `Cache-Control: no-store`, `Content-Security-Policy`, `Referrer-Policy: no-referrer`, and `X-Content-Type-Options: nosniff`.

### Pure Module Boundary (`graph-store.js` vs `app.js`)
Every piece of graph math, layout, history, coercion, and filtering lives in `graph-store.js` with zero `window` or `document` references. This separation lets the exact production module run in both:
- The browser via `<script type="module" src="/app.js">`.
- Offline Node.js test suites (`node --test tests/web/*.test.mjs`) with zero npm packages.

### Real-Time Two-Way Bridge (`LocalWebBridge`)
The browser connects to `ws://127.0.0.1:<port>/ws?token=<256-bit-token>` with exponential backoff (`1s` to `8s`) on disconnect.

```mermaid
flowchart LR
    subgraph Browser["Web Studio (app.js + graph-store.js)"]
        Dash["Workflows Dashboard"]
        Canvas["Canvas Editor & Wire Customizer"]
        SettingsUI["Plugin & Studio Settings Modal"]
        GameUI["Live Game State & Console"]
    end

    subgraph Bridge["LocalWebBridge (127.0.0.1 TcpListener + WS)"]
        RPC["JSON-RPC Dispatcher"]
        Push["Bounded Broadcast Channel"]
    end

    subgraph Plugin["AetherFlow Plugin & Core"]
        Repo["WorkflowRepository"]
        Runner["WorkflowRunner"]
        Settings["PluginSettingsBridge (Configuration)"]
        GW["ECommonsGameGateway (IGameGateway)"]
        ImGui["In-Game ImGui Window"]
    end

    Browser -->|JSON-RPC| RPC
    Push -->|Push Events| Browser
    RPC <--> Repo
    RPC <--> Runner
    RPC <--> Settings
    RPC <--> GW
    Repo -->|workflow.changed| Push
    Settings -->|settings.changed| Push
    Runner -->|run.state / run.log| Push
    GW -->|game.status 2Hz| Push
    ImGui <--> Repo
    ImGui <--> Runner
    ImGui <--> Settings
```

Key runtime behaviors:
1. **Live Two-Way Sync:** Saving, renaming, duplicating, or deleting a workflow in the in-game ImGui UI emits `workflow.changed`, updating the browser Dashboard and clean open canvases automatically. Changing settings in either UI (including Safety Supervisor toggles `PauseOnCutscene`, `PauseOnDutyPop`, `PauseOnTell`, `PauseOnGmChat`, `StuckWatchdogThreshold`, and `ShowMiniHudWhenRunning`) emits `settings.changed` and persists immediately to Dalamud `Configuration`.
2. **Focus-Safe Incremental Patching:** `run.state` push events update node status classes (including `skipped` for bypassed muted nodes), elapsed badges, live loop progress pills (`Iter N / M`) and 2px progress bars (`formatLoopProgress`), active wire dashes, the amber `DRY RUN` topbar pill, Pin Output `<pre>` text, and the left-dock `Variables` live runtime watch (`Live: <value>` badges with amber highlight when changed from default plus dynamic `Runtime Variables`) in place without rebuilding Canvas, Inspector, or Variable inputs, so typing while a workflow runs never loses keyboard focus. Similarly, `updateValidationChip()` patches per-node inline validation badges (`! N` / `⚠ N`, indexed via `indexValidationIssuesByNode`) and subtle card border tints in place; hovering lists errors before warnings, and clicking jumps straight to the offending Inspector parameter via `ValidationIssue.ParamKey`.
3. **Debug, Simulation & Expression Preview:** Press `D` (or use the node context menu, multi-selection bar, or Inspector `Disable (Bypass)` switch) to mute/unmute selected non-start nodes in 1 atomic undo step via `GraphStore.setNodesDisabled`. Click `Dry Run` in the topbar (or `Run From Here` / `Dry Run From Here` in node menus and Inspector) to invoke `run.start` with `dryRun`, `startFromNodeId`, and cached `seededNodeOutputs`. Clicking `Test This Node` calls `run.testNode` against the live `IGameGateway` without altering active run state. Expression and `{{ ... }}` inputs feature floating keyboard-navigable autocomplete (`getExpressionCompletions`, supporting `vars.*`, `nodes.<id>.*`, `$prev.*`, `$json.*`, `$before.*`, and `expression.getCatalog` namespaces) and inline `Evaluate` / `Ctrl+Enter` / 300 ms blur preview pills backed by off-thread `expression.eval` (1500 ms timeout, zero run mutation).
4. **Live Game Pickers & Grouped Snapshot:** `game.status` pushes `GameStateSnapshot` at 2 Hz into collapsible, filterable namespace groups (`Character`, `World`, `Target`, `Inventory`, `Leves`, `UI & Addons`, `Crafting`, `Extensions`) inside the left-dock `Game State` panel (including `character.isInCutscene`, `world.isBoundByDuty`, and `ui.isDutyPopped` flags), patching DOM values in place without rebuilding hovered elements and persisting group collapse state in `localStorage`. The `Inventory` group displays live `WatchedItems` (Total, HQ, and NQ pills with `Pinned`/`Auto` badges and click-to-copy `inventory.count(id)` / `inventory.count(id, true)` chips), an inline `+ Pin` item search bar backed by `game.searchItems` and `game.setWatchedItems` (synced live with ImGui via `settings.changed`), and automatic workflow item discovery via `game.watchWorkflow`. Clicking any metric, flag, or chip copies its canonical namespaced expression (with legacy aliases shown in tooltips). The Expressions Reference drawer syncs live over `expression.getCatalog` / `expression.catalogChanged` with namespace filter pills. Inside the Inspector, `Pick Target` (`capture.targetNpc`), `Capture Open` (`capture.openAddons`), `Pick Item` (`capture.inventoryItems` + `game.searchItems`), `Capture Menu` (`capture.openMenu` with regex escaping via `escapeRegexPattern`), and `Pick Leve` (`capture.openLeves`) provide inline HTML modal pickers with zero browser `prompt()`/`confirm()` dialogs.
