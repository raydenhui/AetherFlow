# Logging and Performance

AetherFlow was designed from day one to avoid freezing FFXIV's game thread. Every change to `src/AetherFlow.Plugin/` must preserve these rules.

## Main-Thread Performance Rules

### 1. Keep `IFramework.Update` under 0.5 ms
`Plugin.OnFrameworkUpdate` runs every game frame. It is only allowed to do three tiny things:

1. `ECommonsGameGateway.TickMainThread()` — publishes `GameStateSnapshot` at most once every `50 ms` (20 Hz) via `Volatile.Write`, then drains at most **`2` micro-operations or `0.5 ms`** from `_mainThreadQueue`.
2. `GlobalSafetySupervisor.Check(snapshot)` — O(1) flag checks and emergency-hotkey check.
3. Broadcast `game.status` over WebSocket at most once every `500 ms` (2 Hz).

Never run workflow graph traversal, expression evaluation, regex matching, JSON serialization, file I/O, or retry loops inside `OnFrameworkUpdate`.

### 2. Never Hijack the Game Thread with Continuations
When `ECommonsGameGateway.DispatchAsync<T>` completes a `TaskCompletionSource<T>` on `IFramework.Update`, it **must** be constructed with `TaskCreationOptions.RunContinuationsAsynchronously`.

Without that flag, the `await` continuation inside the calling node runs inline on `IFramework.Update`, dragging downstream workflow logic back onto the game thread and causing frame stutters.

### 3. Keep `RunnerHudWindow.Draw` Lightweight
- Do not call `WorkflowRepository.ListAll()` (disk I/O) every frame. `RunnerHudWindow` caches the list and refreshes at most every 2 seconds or when the user clicks **Refresh**.
- Do not build large temporary strings or log inside `Draw()`.
- Read `WorkflowRunner.LatestSnapshot` directly (`Volatile.Read`, zero locks).

### 4. Off-Thread Loop Safety
- Even off-thread, a buggy infinite loop must not peg a CPU core or spam the game thread.
- `WorkflowRunner` yields via `await Task.Yield()` between node transitions and enforces `MaxGlobalStepsPerRun` (`50,000`).
- `WhileNodeHandler` enforces a `maxIterations` cap (default `50`).
- `WaitUntilNodeHandler` clamps `pollIntervalMs` to at least `20 ms`.

### 5. Wine / Linux / macOS Compatibility
- Never use `System.Net.HttpListener` — its `http.sys` dependency breaks WebSocket upgrades under Wine / XIVLauncher.Core.
- Always bind `TcpListener` explicitly to `IPAddress.Loopback` (`127.0.0.1`), never `localhost` hostname resolution or `IPAddress.Any`.
- Never bundle native C++ ImGui node libraries (`cimnodes.dll`) or CEF/WebView2 binaries.

## Logging Rules

AetherFlow has two distinct log streams:

1. **Workflow Execution Console (`WorkflowRunner` ring buffer, max 250 entries):**
   - Used for run start/finish, node faults, retry attempts, safety-supervisor pauses, and `core.log` nodes.
   - Streamed live to both the in-game Runner HUD **Logs** tab and the Web Editor bottom console.
2. **Dalamud Plugin Log (`IPluginLog`):**
   - Used only for plugin lifecycle events (startup port, unexpected bridge errors, unhandled micro-dispatch exceptions).
   - Never prefix messages with `[AetherFlow]` — Dalamud already prefixes plugin logs.

### Log Levels
- `INFO` — Workflow started/completed, user-requested save/import, plugin server started.
- `WARN` — Retried node failure, `OnError` routing, emergency stop, missing NPC target during picker capture.
- `ERROR` — Unhandled node fault, broken workflow load, failed server bind.

Never log inside `RunnerHudWindow.Draw`, `OnFrameworkUpdate`, or `PublishSnapshot`. When adding any new work to `OnFrameworkUpdate`, document its per-frame cost in the PR description.
