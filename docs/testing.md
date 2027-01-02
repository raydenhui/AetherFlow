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

All C# test files share the flat namespace `AetherFlow.Tests` so `--filter` stays short while files are grouped by domain (89 test files plus 4 `TestHelpers` and 2 E2E harnesses across 14 folders):

- `TestHelpers/` — `ManualTimeProvider` (deterministic `TimeProvider` with `Advance()` and timer control), `FakeGameGateway`, `GraphBuilders`, and `RepoPaths`.
- `Model/` — Validator, graph/value property tests, edge serialization, graph editor, flow sorter, sub-workflow extraction, annotations, inline validation, and watched item extraction (11 suites).
- `Expressions/` — Pratt parser, property tests, edge-case depth/length guards, namespaced symbols, and structured JSON/array data helpers (5 suites).
- `Runtime/` — `WorkflowRunner`, live `LogLevel` filtering & safety log non-suppression (`WorkflowRunnerLogLevelTests`), sub-workflows and nested debugging, Levequest micro-loop integration, `MainThreadMicroDispatcher`, completion conditions, debug/dry-run modes, pause/resume concurrency, background periodic worker, slash commands, stuck watchdog, single-node tests, and `WorkflowTriggerEngine` (15 suites).
- `Nodes/` — Built-in node catalog, handlers, extended built-in handlers, loop execution, menu option matching, structured data nodes, sub-workflow contracts, `TurnInSlotSelector`, and `GuildLeveEntryResolver` (9 suites).
- `Extensions/` — `ExternalStateStore`, Tier 1 declarative pack manifest/handler/manager/poller, and Tier 3 standalone IPC addon engine (4 suites).
- `Localization/` — `LocalizationTests` (4-locale key parity, fallback rules, and third-party node label fallback).
- `Safety/` — `SafetyPolicyTests` (edge-latched hotkey, logout, unconsciousness, cutscene, duty pop, Tell, GM chat, and zone change rules) and `EmergencyStopCoordinatorTests`.
- `Storage/` — `WorkflowRepository`, rolling backups, templates and `AF1:` share codec, `ExecutionHistoryStore`, `ItemCatalogSearch`, and `CoalescedAsyncSaver` (7 suites).
- `Diagnostics/` — `SessionLogFileTests` (bounded async file writer and fail-open behavior), `FrameGuardTests` (deterministic `TimeProvider` cooldowns, per-surface rollups, and fail-open isolation), and `LogLevelFilterTests` (minimum-level parsing, emission overrides, console search, and clipboard formatting) (3 suites).
- `Web/` — `LocalWebBridge`, loopback security, HTTP/query fuzzing, full protocol, settings bridge, history, expression eval, live pickers, watched inventory, templates/sharing, triggers, extensions RPCs (including end-to-end assertions for all 14 server push events), `LanNetworkDiscoveryTests`, `QrCodeEncoderTests`, and `RemotePairingAndScopeTests` over real `127.0.0.1` ephemeral ports (15 suites).
- `Contracts/` — `CorePurityContractTests`, `MainThreadIsolationContractTests`, `ConfigurationParityContractTests`, `NodeRegistryContractTests`, `DocsSyncContractTests`, `WebAssetsContractTests`, `WebUiContractTests`, and `ImGuiDesignContractTests` (8 suites).
- `Stress/` — `WorkflowRunnerStressTests` and `LocalWebBridgeStressTests` (rapid state bursts and concurrent WebSocket disconnects).
- `E2E/` — Full-stack opaque-box Stages 0–4 verification suites (`RuntimeLoopsAndDebuggerE2ETests`, `ExpressionsAndValidationE2ETests`, `SafetyAndTriggersE2ETests`, `StorageTemplatesAndBundlesE2ETests`, `WebBridgeProtocolAndSecurityE2ETests`, `ExtensionsAndCodeSandboxE2ETests`, `PurePluginHelpersAndContractsE2ETests`) plus shared harnesses `E2ETestHarness.cs` and `E2EWebSocketClient.cs` (7 suites, 2 harnesses).

### Web Editor JS Suite (`tests/web/`)

32 zero-DOM `node --test` suites (plus shared helper `e2e-helpers.mjs`) covering `src/AetherFlow.Plugin/Resources/Web/graph-store.js`, `node-catalog.js`, `ws-client.js`, `studio-helpers.js`, and `remote-helpers.js`:

- Core store, protocol & helpers (`graph-store.test.mjs`, `graph-store.property.test.mjs`, `studio-edge-cases.test.mjs`, `ws-client.test.mjs`, `studio-helpers.test.mjs`, `remote-helpers.test.mjs`) — Node/variable CRUD, `core.start` guards, bounded undo/redo, copy/paste/duplicate, Ghost Nodes, Mulberry32 command sequences, WebSocket RPC/reconnect client logic, escaping/pin/log helpers, `/remote` auth/prefs/timeline/override/alert helpers, and edge cases.
- Layout, wiring & wayfinding (`wire-and-layout.test.mjs`, `multi-selection.test.mjs`, `port-context-menu.test.mjs`, `canvas-wayfinding.test.mjs`, `shortcuts-and-guardrails.test.mjs`) — Per-wire styles, cycle back-edges, zero-overlap Tidy layout, marquee selection, port menus, annotations, minimap, command palette, and keyboard shortcuts.
- Runtime, authoring & ecosystem (`node-catalog.test.mjs`, `expression-autocomplete.test.mjs`, `completion-conditions.test.mjs`, `debug-modes.test.mjs`, `execution-history.test.mjs`, `validation-and-loop-progress.test.mjs`, `subworkflow-contracts.test.mjs`, `subworkflow-debugging.test.mjs`, `subworkflow-extraction.test.mjs`, `templates-and-sharing.test.mjs`, `live-pickers.test.mjs`, `watched-inventory.test.mjs`, `workflow-triggers.test.mjs`, `extensions-packs.test.mjs`, `safety-settings.test.mjs`, `json-structured-data.test.mjs`, `i18n.test.mjs`, `view-modules.test.mjs`).
- Opaque-box E2E journeys (`e2e-studio-authoring.test.mjs`, `e2e-ws-client-and-helpers.test.mjs`, `e2e-ecosystem-and-sharing.test.mjs`, using `e2e-helpers.mjs`) — Multi-step authoring/undo/layout journeys, `ws-client.js` and `studio-helpers.js` edge coverage, and extension/sharing/i18n parity flows.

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

`.github/workflows/ci.yml` runs two jobs on every push to `main` and every pull request (with `concurrency` cancelling superseded PR runs and all GitHub Actions pinned to 40-char commit SHAs):

1. **Windows full build & test (`windows-latest`):**
   - Installs Dalamud API 15 libraries via `scripts/Get-DalamudLib.ps1` (3-attempt retry + atomic extraction) and runs `dotnet restore src/AetherFlow.Plugin/AetherFlow.Plugin.csproj --locked-mode`.
   - Compiles `AetherFlow.sln` in `Release` with `-warnaserror` and verifies idempotent `scripts/Deploy-DevPlugin.ps1` junction creation.
   - Runs `dotnet test` with `--blame-hang-timeout 30s` and `--logger trx` into `TestResults/`.
   - **Minimum `.NET` test floor (`MINIMUM_VALIDATION_TESTS`):** Parses all `.trx` result files, verifies zero failures and zero skips, and fails the build if passed tests drop below the configured floor (`1297`). Raise this floor whenever new test suites land.
   - **JavaScript syntax, test floor (`MINIMUM_WEB_TESTS`), and coverage gate:** Runs `node --check` on every `src/AetherFlow.Plugin/Resources/Web/*.js` file and single-pass `node --test --experimental-test-coverage --test-coverage-exclude="tests/**" --test-reporter=tap` across `tests/web/*.test.mjs` under Node 22, verifying zero failed/cancelled/skipped/todo tests, passed tests at or above the configured web floor (`242`), and writing a per-file coverage table to `$GITHUB_STEP_SUMMARY`.
2. **Linux offline & script check (`ubuntu-latest`):**
   - Runs `pwsh -File scripts/Test.ps1` (offline `.NET` tests + JS syntax/tests) and `pwsh -File scripts/Deploy-DevPlugin.ps1 -NoBuild -WhatIf` against a temporary dev-plugin directory.

## Manual In-Game Verification Checklist

`ECommonsGameGateway`, `GlobalSafetySupervisor`, `ItemMetadataCache` (Lumina Excel sheet reads), and `RunnerHudWindow` touch live FFXIV memory, Lumina sheets, and ImGui, while their pure Core logic (`FrameGuard`, `LogLevelFilter`, `ItemCatalogSearch`, `CoalescedAsyncSaver`, `SafetyPolicy`, `TurnInSlotSelector`, `GuildLeveEntryResolver`, `PluginSettingsSnapshot.Normalize`) runs offline in `tests/AetherFlow.Tests/`. Verify the host integrations in-game before a release or after any change to `src/AetherFlow.Plugin/`:

1. **Dev Deploy, Plugin Load & Zero Hitching:**
   - Run `pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "<devPlugins>"` and load `AetherFlow` in Dalamud.
   - Verify no errors in `/xllog`, a dev session log appears under `<PluginConfigDir>/logs/`, and FPS stays smooth while idle or running a loop.
2. **Loopback Web Studio (Windows & Linux/Wine):**
   - Run `/af` and click **Open Web Studio** in the sidebar.
   - Verify the browser loads `http://127.0.0.1:<port>/?token=...`, opens the **Workflows** dashboard showing `Connected` and workflow health badges, and switches cleanly into the **Canvas Editor** with all 22 built-in nodes.
   - Verify custom right-click menus (dashboard, canvas, nodes, wires), per-wire customization (routing, loop side, above-nodes, color, label, bend), zero-overlap **Tidy**, left-side **Console & Diagnostics**, **Game State** live snapshot panel, **Plugin & Studio Settings** modal, Undo/Redo (`Ctrl+Z` / `Ctrl+Y`), Copy/Paste/Duplicate (`Ctrl+C`/`V`/`D`), Save (`Ctrl+S`), and inline modals without browser prompts.
   - Verify opening `ws://127.0.0.1:<port>/ws?token=invalid` is rejected with `401` and zero `/favicon.ico` 404 errors occur.
3. **Standalone In-Game ImGui Editor (`/af`) & Live Two-Way Sync:**
   - Open `/af` and verify the Sinophone-aligned sidebar (`Runner`, `Workflows`, `Game State`, `History`, `Logs`, `Settings`) and card layouts render cleanly at 100%, 150%, and 200% Dalamud Global Font Scale (English and CJK locales) with zero hitching.
   - In **Workflows**, verify search, health filters, `+ New Workflow`, `Import .json File`, `Import JSON Text`, `Dup`, `Export`, and `Del` popups all work without opening a browser.
   - Click a workflow to open the **Structured Workflow Editor** and verify editing nodes (`+ Add Node`, `Up`/`Down`/`Dup`/`Del`, parameters, `Fixed/Expr` toggle, `Pick Target NPC`, `Capture Open Addons`, resilience, breakpoints, `Test Node`), connections & wire styles, variables (`+ Add`, `Ren`, `Del`), `Overview & JSON`, unsaved-edit `Save / Discard / Cancel` navigation prompts, and dismissible auto-clearing feedback banners.
   - Save or rename a workflow in `/af` while the Web Studio is open and verify the browser updates live (and vice versa), including **Settings** theme/safety/`LogLevel` sync, **Copy Session Log Path**, and **Logs** (`DEBUG` filter, text search, and **Copy Logs**).
4. **Ghost Nodes, Live Pickers & Debugging:**
   - Import a workflow containing an unknown node type and verify it renders as a dashed Ghost Card in the browser and raw JSON config editor in `/af`, preserving all data on save.
   - Edit an Inspector input while a workflow is running and verify keyboard focus is never stolen by live `run.state` updates.
   - Target an NPC in-game and click **Pick Target** / **Pick Target NPC** on an `Interact NPC` node; verify `BaseId` populates immediately.
   - Click **Step** from `IDLE` (verifying no stuck breakpoint is added to `core.start`), set an explicit breakpoint, click **Run**, verify execution pauses on the active node, then click **Step** and inspect **Pin Output**.
5. **Safety Supervisors & Emergency Stop:**
   - Press `Ctrl + Shift + Backspace` during a running workflow and verify immediate abort.
   - Run `/af stop` and verify immediate abort.
   - Teleport to another zone while running and verify the workflow pauses cleanly.
6. **LAN Phone Remote (Real Phone + QR Pairing):**
   - In `/af` -> Settings -> **Phone Remote (LAN)** (and Web Studio Settings -> Server), verify the plaintext-LAN warning is shown and the listener starts off by default.
   - Select your private LAN IPv4 interface (never `0.0.0.0`), enable LAN Phone Remote, and confirm Windows Firewall permits inbound TCP on the chosen port (`38413` by default) for the Private profile.
   - Click **Pair Phone (QR Code)** in `/af` (and verify inline SVG QR in Web Studio). Scan the QR code with a phone on the same Wi-Fi network, verify `/remote` pairs cleanly, strips `?pair=` from the URL bar, persists the device token, and updates the paired device list live.
   - Verify the 5 tabs (`Live`, `Workflows`, `Triggers`, `Executions`, `Game`), Quick-Tweak `Exposed`-only run launch, sticky **Emergency Stop**, conditional `Step` / `Step Into` / `Step Out`, and **Arm / Disarm** permissions (confirm Disarm always works even when remote arming is disabled).
   - Rename and revoke the phone from `/af` or Web Studio; verify the phone immediately sees the **Device Access Revoked** gate (WebSocket close `4001`) and reconnects are rejected with `401`. Also verify **Copy Remote URL (Loopback)** opens `/remote` on `127.0.0.1` without enabling the LAN listener.
