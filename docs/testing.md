# Testing

## Running Tests

Run all offline .NET tests, JavaScript syntax checks, and `node --test` suites in Release mode:

```sh
pwsh -File scripts/Test.ps1
```

Fast-path filtering during local iteration:

```sh
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~ExpressionEvaluator" -SkipJs
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~LocalWebBridge" -SkipJs
node --test tests/web/*.test.mjs
```

Verify the full Dalamud API 15 plugin build and dev deployment link:

```sh
pwsh -File scripts/Build.ps1 -Configuration Release
pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "$HOME/.xlcore/devPlugins" -WhatIf
```

`tests/AetherFlow.Tests` targets pure `net10.0` and references only `AetherFlow.Core`. `tests/web` runs directly under Node's built-in test runner (`node --test`) with zero npm packages. Both suites run offline on Linux, macOS, and Windows in seconds without Dalamud DLLs or FFXIV.

## Test Organization

### .NET Suite (`tests/AetherFlow.Tests/`)

All C# test files share the flat namespace `AetherFlow.Tests` so `--filter` stays short while files are grouped by domain:

- `TestHelpers/` — `ManualTimeProvider` (deterministic `TimeProvider` with `Advance()` and timer control), `FakeGameGateway`, `GraphBuilders`, and `RepoPaths`.
- `Model/` — `WorkflowValidatorTests`, `WorkflowGraphPropertyTests`, `WorkflowValuePropertyTests`, `WorkflowEdgeSerializationTests`, `WorkflowGraphEditorTests`, and `WorkflowGraphEditorExtendedTests`.
- `Expressions/` — `ExpressionEvaluatorTests`, `ExpressionEvaluatorPropertyTests`, and `ExpressionEvaluatorEdgeCaseTests`.
- `Runtime/` — `WorkflowRunnerTests`, `SubWorkflowTests`, `MicroLoopIntegrationTests`, `MainThreadMicroDispatcherTests`, and `TestSingleNodeTests`.
- `Nodes/` — `BuiltInNodesTests` and `BuiltInNodesExtendedTests` (catalog, `INodeProvider` registration, and node handlers).
- `Safety/` — `SafetyPolicyTests` (edge-latched hotkey, logout, unconsciousness, and zone change rules).
- `Storage/` — `WorkflowRepositoryTests` and `WorkflowRepositoryExtendedTests` (atomic saves, rename, duplicate, import/export, corrupt file resilience, safe ID boundaries).
- `Diagnostics/` — `SessionLogFileTests` (bounded async file writer and fail-open behavior).
- `Web/` — `LocalWebBridgeTests`, `LocalWebBridgeSecurityTests`, `LocalWebBridgeFuzzPropertyTests`, `LocalWebBridgeFullProtocolTests`, and `PluginSettingsBridgeTests` over real `127.0.0.1` ephemeral ports.
- `Contracts/` — `CorePurityContractTests`, `MainThreadIsolationContractTests`, `NodeRegistryContractTests`, `DocsSyncContractTests`, `WebAssetsContractTests`, `WebUiContractTests`, and `ImGuiDesignContractTests`.
- `Stress/` — `WorkflowRunnerStressTests` and `LocalWebBridgeStressTests` (rapid state bursts and concurrent WebSocket disconnects).

### Web Editor JS Suite (`tests/web/`)

Pure ES module tests covering `src/AetherFlow.Plugin/Resources/Web/graph-store.js` with zero DOM dependencies:

- `graph-store.test.mjs` — Node CRUD, `core.start` delete guard, edge replacement and rejection rules, bounded undo/redo and `isDirty`, copy/paste/duplicate ID remapping, typed variable CRUD, Ghost Node preservation and `inferGhostPorts`, `parseConfigValue`, and `computeFitView`.
- `graph-store.property.test.mjs` — Seeded Mulberry32 PRNG command sequences asserting graph invariants after every operation (unique IDs, zero dangling edges, zero self-loops, one `core.start`, and full undo round-trip).
- `wire-and-layout.test.mjs` — Per-wire customization (`updateEdge`, bend drag batching, `insertNodeOnEdge`, `disconnectNode`), DFS cycle back-edge detection, edge routing geometry (`bezier`/`step`/`straight`/loops), 100-graph seeded zero-overlap `computeTidyLayout` property test, settings normalization, and dashboard filtering/sorting.
- `studio-edge-cases.test.mjs` — Edge cases for reversed wires, zero-distance ports, empty/orphan tidy layouts, variable coercion fallbacks, and malformed dashboard/validation payloads.

## Testing Strategy and Rules

Pick the right tool for each subsystem:

- **Deterministic unit tests:** Use `ManualTimeProvider` and `FakeGameGateway` for stateful orchestration, timeouts, retries, breakpoints, micro-dispatch budgets, safety rules, and storage edge cases. Never sleep on wall-clock time.
- **Seeded property-based tests:** Use fixed seeds (`new Random(seed)` in C#, Mulberry32 in JS) with domain generators for parsers, serializers, HTTP header/query parsing, and `GraphStore` command sequences. Assert exact invariants on every generated case.
- **Contract and docs-sync tests:** Automatically check structural guarantees across the repo—`AetherFlow.Core` dependency purity, async main-thread continuation isolation (`RunContinuationsAsynchronously`), registry schemas, doc tables (`docs/workflow-schema.md`, `docs/architecture.md`), `Deploy-DevPlugin.ps1` rules, and embedded web asset references.
- **Concurrency and stress tests:** Hammer `WorkflowRunner` control transitions and multi-client `LocalWebBridge` broadcasts with abrupt disconnects to catch races and `ObjectDisposedException`.
- **Mutation checks:** When landing a critical security, threading, or graph invariant, briefly weaken the production guard to confirm the suite turns red, then restore it cleanly.
- **Do not mock what you can run directly.** Run real `ExpressionEvaluator`, `WorkflowValidator`, `WorkflowRepository`, `LocalWebBridge`, and `GraphStore` instances against temp directories and ephemeral port `0`.
- **Fix bugs before tests.** When a test fails unexpectedly, check whether production code has a bug before changing the test.

## CI Gates

`.github/workflows/ci.yml` runs on every push to `main` and every pull request:

1. Installs Dalamud API 15 libraries and compiles `AetherFlow.sln` in `Release`.
2. Runs `dotnet test` with `--logger trx` into `TestResults/`.
3. **Minimum `.NET` test floor (`MINIMUM_VALIDATION_TESTS`):** Parses all `.trx` result files, verifies zero failures, and fails the build if total executed tests drop below the configured floor (`345`). Raise this floor whenever new test suites land.
4. **JavaScript syntax and unit/property gate:** Runs `node --check` on every `src/AetherFlow.Plugin/Resources/Web/*.js` file and runs `node --test` on every `tests/web/*.test.mjs` suite under Node 22.

## Manual In-Game Verification Checklist

`ECommonsGameGateway`, `GlobalSafetySupervisor`, `FrameGuard`, and `RunnerHudWindow` touch live FFXIV memory and ImGui and cannot run in offline unit tests. Verify these in-game before a release or after any change to `src/AetherFlow.Plugin/`:

1. **Dev Deploy, Plugin Load & Zero Hitching:**
   - Run `pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "<devPlugins>"` and load `AetherFlow` in Dalamud.
   - Verify no errors in `/xllog`, a dev session log appears under `<PluginConfigDir>/logs/`, and FPS stays smooth while idle or running a loop.
2. **Loopback Web Editor (Windows & Linux/Wine):**
   - Run `/af` and click **Open Visual Editor (Browser)**.
   - Verify the browser loads `http://127.0.0.1:<port>/?token=...`, shows `Connected`, lists all 16 built-in nodes in the palette, and displays the starter workflow.
   - Verify Undo/Redo (`Ctrl+Z` / `Ctrl+Y`), Copy/Paste/Duplicate (`Ctrl+C`/`V`/`D`), Save (`Ctrl+S`), inline modals (New, Rename, Delete, Import, Variable Editor), and the collapsible validation banner work without browser prompts.
   - Verify opening `ws://127.0.0.1:<port>/ws?token=invalid` is rejected with `401`.
3. **Ghost Nodes & Live Editing:**
   - Import a workflow containing an unknown node type and verify it renders as a dashed Ghost Card with inferred ports and a raw JSON config editor, and saves without losing data.
   - Edit an Inspector input while a workflow is running and verify keyboard focus is never stolen by live `run.state` updates.
4. **Live Game Pickers & Debugging:**
   - Target an NPC in-game and click **🎯 Pick** on an `Interact NPC` node in the Inspector; verify `BaseId` populates immediately.
   - Set a breakpoint, click **▶ Run**, verify execution pauses and highlights the active node, then click **⏭ Step** and inspect **Last-Run Pin Data**.
   - Close the browser and run/tweak exposed parameters from the `/af` Runner HUD.
5. **Safety Supervisors & Emergency Stop:**
   - Press `Ctrl + Shift + Backspace` during a running workflow and verify immediate abort.
   - Run `/af stop` and verify immediate abort.
   - Teleport to another zone while running and verify the workflow pauses cleanly.
