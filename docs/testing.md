# Testing

## Running Tests

Run all offline unit and integration tests in Release mode:

```sh
pwsh -File scripts/Test.ps1
```

Fast-path filtering during local iteration:

```sh
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~ExpressionEvaluator"
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~LocalWebBridge"
```

Verify the full Dalamud API 15 plugin compilation and embedded web script syntax:

```sh
node --check src/AetherFlow.Plugin/Resources/Web/app.js
pwsh -File scripts/Build.ps1 -Configuration Release
```

`tests/AetherFlow.Tests` targets pure `net10.0` and references only `AetherFlow.Core`. It runs offline on Linux, macOS, and Windows in under a second without Dalamud DLLs or FFXIV.

## Test Organization

Put tests in `tests/AetherFlow.Tests/` with flat namespace `AetherFlow.Tests`:

- `FakeGameGateway.cs` — Deterministic in-memory `IGameGateway` simulating inventory counts, leve allowances, NPC interaction, open addons, and fault injection.
- `ExpressionEvaluatorTests.cs` — Operator precedence, short-circuiting, variables, game functions, template interpolation, and syntax errors.
- `WorkflowRunnerTests.cs` — `For`/`While` loops, `maxIterations` caps, breakpoints, pause/resume, retries, and cancellation.
- `MicroLoopIntegrationTests.cs` — Full starter Levequest Turn-In loop end-to-end plus `OnError` → `game.closeAddons` recovery.
- `WorkflowRepositoryTests.cs` — Atomic save/load/list/delete, starter provisioning, and path-traversal rejection.
- `LocalWebBridgeTests.cs` — Real `127.0.0.1` TCP + `ClientWebSocket` tests verifying static serving, `403` DNS-rebinding Host rejection, `401` invalid-token and cross-origin rejection, initial push snapshots, and JSON-RPC round-trips.

## Writing Tests

- **Do not mock what you can run directly.** Test `ExpressionEvaluator`, `WorkflowGraph.Validate`, `WorkflowRepository`, and `LocalWebBridge` against real instances (using temp directories and ephemeral port `0`).
- **Keep tests deterministic.** Pass `FakeGameGateway` and (when testing timeouts/delays) a fake `TimeProvider` so tests never flake on wall-clock timing.
- **One behaviour per test.** Name tests clearly (`Method_Behaviour_WhenCondition` or explicit behaviour sentences) and assert exact output values, not just non-null.
- **Fix bugs before tests.** When a test fails unexpectedly, check whether the production code has a bug before changing the test.
- **Test security boundaries.** Any new HTTP route or WebSocket RPC method must have a test proving unauthorized tokens or foreign `Origin`/`Host` headers are rejected.

## Manual In-Game Verification Checklist

`ECommonsGameGateway`, `GlobalSafetySupervisor`, and `RunnerHudWindow` touch live FFXIV memory and ImGui and cannot run in offline unit tests. Verify these in-game before a release or after any change to `src/AetherFlow.Plugin/`:

1. **Plugin Load & Zero Hitching:**
   - Load `AetherFlow.dll` via Dalamud Dev Plugin Loader.
   - Verify no errors in `/xllog` and no FPS drop while idle or running a loop.
2. **Loopback Web Editor (Windows & Linux/Wine):**
   - Run `/af` and click **Open Visual Editor (Browser)**.
   - Verify the browser loads `http://127.0.0.1:<port>/?token=...`, shows `Connected`, lists all 15 nodes in the palette, and displays the starter workflow.
   - Verify opening `ws://127.0.0.1:<port>/ws?token=invalid` is rejected.
3. **Live Game Pickers:**
   - Target an NPC in-game and click **🎯 Pick** on an `Interact NPC` node in the browser Inspector.
   - Verify the NPC's `BaseId` populates immediately.
4. **End-to-End Micro-Loop & Debugging:**
   - Set a breakpoint on a node, click **▶ Run**, verify execution pauses and highlights the active node in the browser.
   - Click **⏭ Step** and inspect the node's **Last-Run Pin Data**.
   - Close the browser and run/tweak exposed parameters strictly from the in-game `/af` Runner HUD.
5. **Safety Supervisors & Emergency Stop:**
   - Press `Ctrl + Shift + Backspace` during a running workflow and verify immediate abort.
   - Run `/af stop` and verify immediate abort.
   - Teleport to another zone while running and verify the workflow pauses cleanly.
