# Logging and Performance

AetherFlow is built to never freeze FFXIV's game thread. Every change to `src/AetherFlow.Plugin/` and `src/AetherFlow.Core/Runtime/` must keep these rules intact.

## Main-Thread Performance Rules

### 1. Keep `IFramework.Update` under 0.5 ms
`Plugin.OnFrameworkUpdate` runs every game frame inside `FrameGuard`. It only does bounded, lock-free main-thread work:

1. `ECommonsGameGateway.TickMainThread()` — publishes an immutable `GameStateSnapshot` at most once every `50 ms` (20 Hz) via `Volatile.Write`, then drains `MainThreadMicroDispatcher` up to **`2` micro-operations or `0.5 ms`** per frame.
2. `GlobalSafetySupervisor.Check(snapshot)` — reads lock-free settings via `IPluginSettingsStore.GetSettings()`, delegates O(1) flag and edge-latched emergency hotkey/GM-chat checks to `SafetyPolicy`, and routes stops through `EmergencyStopCoordinator` (which flips the lock-free trigger kill-switch immediately and completes disarm persistence/logging off-thread).
3. `TriggerEventPump.TickHotkeys()` and draining up to `8` queued local chat feedback messages from off-thread `/af` commands.

2 Hz `game.status` pushes and all WebSocket broadcast JSON serialization run off the game thread inside `LocalWebBridge` (`PeriodicTimer` + bounded `Channel<ServerPushEvent>` pump). `ExtensionStatePoller` and `AddonIpcHost` (2 s unload watchdog) also run strictly off-thread. Never run workflow graph traversal, expression evaluation, regex matching, JSON serialization, file I/O, or retry loops inside `OnFrameworkUpdate`.

### 2. Wrap Per-Frame Hooks in `FrameGuard`
Both `Plugin.OnFrameworkUpdate` and `Plugin.DrawUi` run through `FrameGuard.Run(surface, state, static self => ...)`:

- Uses static lambdas with explicit state passing to avoid per-frame closure allocations.
- Catches unhandled exceptions fail-open so a bad frame skips cleanly instead of crashing FFXIV.
- Rate-limits error logs per surface (default 5-second cooldown) and reports how many repeated failures were suppressed, preventing `/xllog` log floods.

### 3. Never Hijack the Game Thread with Continuations
When `MainThreadMicroDispatcher` completes a `TaskCompletionSource<T>` on `IFramework.Update`, it **must** use `TaskCreationOptions.RunContinuationsAsynchronously`.

Without that flag, the `await` continuation inside the calling node runs inline on `IFramework.Update`, pulling downstream workflow logic back onto the game thread and causing frame stutters.

`MainThreadMicroDispatcher` also enforces:

- Bounded queue capacity (rejects excess work under backpressure instead of growing memory unbounded).
- Non-blocking `CancellationTokenRegistration.Unregister()` (never blocking `.Dispose()`) so `Drain()` never waits on a background cancellation callback.
- Eviction of already-cancelled operations without spending the 2-op/frame budget, checking `maxBudgetMs` every `16` evictions so bulk cancellations cannot overrun the frame budget.
- Deterministic time-budget cutoff via `TimeProvider`.
- Safe disposal that cancels all pending queued operations so awaiting tasks never hang on plugin unload.

### 4. Keep `RunnerHudWindow.Draw` Free of Synchronous Disk I/O
- Never call `WorkflowRepository.ListAll()`, `Get()`, `WorkflowRunner.StartAsync()`, synchronous trigger arm/disarm, or any `File`/`Directory` API directly inside `RunnerHudWindow.Draw()`.
- Dispatch workflow starts off the render thread via `Task.Run` with an in-flight guard and `PostUi` error routing so sub-workflow resolution (`WorkflowRepository.Get`) never touches disk during ImGui draw.
- Read settings and selected workflow ID through `PluginSettingsBridge`'s lock-free `Volatile.Read` snapshots; `CoalescedAsyncSaver` persists cloned `Configuration` copies outside `_gate` and flushes cleanly on unload.
- Refresh cached workflow lists asynchronously on startup, on `WorkflowRepository.Changed`, and when the user clicks **Refresh**, publishing the new list with `Volatile.Write`.
- Read `WorkflowRunner.LatestSnapshot` directly (`Volatile.Read`, zero locks).
- Cache `WorkflowHealthSummary`, filtered workflow lists, flow order, and serialized `pin.Outputs` across frames (invalidated on `_cachedWorkflows` reference swap, `_flowCacheEpoch`, and `INodeRegistry.CatalogChanged`), and clip large uniform-row History/Trace/Log tables via `ImGui.ImGuiListClipper()` with `End()`/`Destroy()` inside `finally`.
- Do not build large temporary strings or emit logs inside `Draw()`.

### 5. Off-Thread Loop & Bridge Safety
- `WorkflowRunner` yields via `await Task.Yield()` between node transitions, enforces `MaxGlobalStepsPerRun` (`50,000`), and caps sub-workflow nesting at `MaxCallDepth` (`16`).
- `WhileNodeHandler` enforces a `maxIterations` cap (default `50`).
- `WaitUntilNodeHandler` clamps `pollIntervalMs` to at least `20 ms`.
- `LocalWebBridge` pushes `game.status` at 2 Hz from a `TimeProvider`-backed background `PeriodicTimer` (doing zero work when no clients are connected) and serializes server push events on a dedicated bounded `Channel<ServerPushEvent>` pump off the caller thread. Each connected `WebSocketClient` drains three outbound priority lanes on one dedicated async writer task: Priority 1 unbounded `_rpcReplyOutbound` (RPC replies and initial connect frames), Priority 2 coalesced `_latestRunStateJson` / `_latestGameStatusJson` latest-value slots (so log bursts never evict terminal run states or snapshots), and Priority 3 bounded `_broadcastOutbound` (capacity `128` with `DropOldest` for logs and info broadcasts). This layout keeps slow browsers from stalling the engine, starving RPC replies, or racing on socket sends.

### 6. Wine / Linux / macOS Compatibility
- Never use `System.Net.HttpListener` — its `http.sys` dependency breaks WebSocket upgrades under Wine / XIVLauncher.Core.
- Always bind `TcpListener` explicitly to `IPAddress.Loopback` (`127.0.0.1`), never `localhost` hostname resolution or `IPAddress.Any`.
- Never bundle native C++ ImGui node libraries (`cimnodes.dll`) or CEF/WebView2 binaries.

## Logging Rules

AetherFlow uses two separate log streams:

1. **Workflow Execution Console (`WorkflowRunner` ring buffer, max 250 entries):**
   - Records run start/finish, verbose `DEBUG` node transitions (when `LogLevel == "DEBUG"`), node faults, retry attempts, safety-supervisor pauses, and `core.log` nodes (tagged with `RunId`).
   - Enforces the configured minimum level (`DEBUG`, `INFO`, `WARN`) live via `WorkflowRunner.SetLogLevel(...)` and `LogLevelFilter` before allocating `RunLogEntry`, while **never** suppressing `ERROR` entries or safety pause/stop logs (`forceLog: true` / `alwaysEmit: true`).
   - Streamed live to both the in-game Runner HUD **Logs** tab (with `ALL`/`DEBUG`/`INFO`/`WARN`/`ERROR` toggles, text search, and **Copy Logs**) and the Web Editor bottom console.
2. **Plugin Diagnostics (`AetherFlowLog`):**
   - Wraps Dalamud's `IPluginLog` with structured `[Category]` tags for lifecycle events, bridge errors, `FrameGuard` failures, and unhandled micro-dispatch faults.
   - Enforces the configured minimum level live via `AetherFlowLog.SetLogLevel(...)` and `LogLevelFilter`, gating `Debug` and `Information` on both `IPluginLog` and `SessionLogFile` while keeping `Warning` and `Error` unconditional.
   - Never prefixes messages with `[AetherFlow]` because Dalamud already tags plugin logs.
   - When `PluginInterface.IsDev` is true, mirrors entries to an asynchronous bounded `SessionLogFile` under `<PluginConfigDir>/logs/aetherflow-YYYYMMDD-HHMMSS.log`. `SessionLogFile` fails open if the disk or path is unwritable so logging can never take down the plugin.

`Plugin.ApplyRuntimeSettings` (called on startup and in `Plugin.OnSettingsChanged`) owns unified live sync of `LogLevel` (both `AetherFlowLog` and `WorkflowRunner`), `StuckWatchdogThreshold`, `MaxLogsPerRunRecord`, and `ExecutionHistoryStore.ApplySettings(...)`. `LocalWebBridge.OnSettingsChanged` stays focused on watched-item sync and broadcasting `settings.changed`.

### Log Levels
- `DEBUG` — Verbose node transitions (`WorkflowRunner`), diagnostics, and dev-only traces.
- `INFO` — Workflow started/completed, user-requested save/import/rename, plugin server started.
- `WARN` — Retried node failure, `OnError` routing, safety watchdog/supervisor pauses, emergency stop, missing NPC target during picker capture, workflow deletion. Always recorded regardless of `LogLevel`.
- `ERROR` — Unhandled node fault, `FrameGuard` exception, broken workflow load, failed server bind. Always recorded regardless of `LogLevel`.

Never log inside `RunnerHudWindow.Draw`, `OnFrameworkUpdate`, or `PublishSnapshot`. When adding any new work to `OnFrameworkUpdate`, document its per-frame cost in the PR description.
