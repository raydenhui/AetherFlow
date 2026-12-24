# Architecture

AetherFlow separates workflow logic, game actuation, and visual editing into three strict boundaries so workflow bugs cannot freeze FFXIV and core logic tests offline in milliseconds.

## File Map

| Path | Target | Role |
| :--- | :--- | :--- |
| `src/AetherFlow.Core/Model/` | `net10.0` | `WorkflowGraph`, `WorkflowValue`, `NodeDefinition`, validation, and JSON serialization. |
| `src/AetherFlow.Core/Abstractions/` | `net10.0` | `GameStateSnapshot` and the async `IGameGateway` contract. |
| `src/AetherFlow.Core/Expressions/` | `net10.0` | Pure-C# Pratt `ExpressionEvaluator` with cached ASTs and `{{ ... }}` templating. |
| `src/AetherFlow.Core/Runtime/` | `net10.0` | `WorkflowRunner` (background async engine), `INodeHandler`, `NodeExecutionContext`, `RunSnapshot`. |
| `src/AetherFlow.Core/Nodes/` | `net10.0` | `BuiltInNodeRegistry` and the 15 standalone MVP nodes. |
| `src/AetherFlow.Core/Storage/` | `net10.0` | Atomic `WorkflowRepository` and starter Levequest Turn-In template. |
| `src/AetherFlow.Core/Web/` | `net10.0` | Wine-safe `LocalWebBridge` (`TcpListener` + `WebSocket.CreateFromStream`) and JSON-RPC DTOs. |
| `src/AetherFlow.Plugin/Game/` | `net10.0-windows7.0` | `ECommonsGameGateway` and `GlobalSafetySupervisor`. |
| `src/AetherFlow.Plugin/UI/` | `net10.0-windows7.0` | Thin ImGui `RunnerHudWindow` (`/af`). |
| `src/AetherFlow.Plugin/Resources/Web/` | Embedded | Zero-CDN visual editor (`index.html`, `styles.css`, `app.js`) embedded inside `AetherFlow.dll`. |
| `tests/AetherFlow.Tests/` | `net10.0` | Offline xUnit unit, micro-loop, and loopback WebSocket security tests. |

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
        Queue["Micro-Dispatch Queue (<= 2 ops/frame)"]
    end

    UI <-->|127.0.0.1 HTTP + WS| Bridge
    Bridge <-->|RPC + RunSnapshot| Runner
    Runner -->|Lock-Free Volatile.Read| Snap
    Runner <-->|Async DispatchAsync| Queue
    Super -->|Cancels CTS| Runner
```

### 1. Background Workflow Worker (`WorkflowRunner`)
- Runs on `Task.Run` with a per-run `CancellationTokenSource`.
- Owns graph traversal, loop counters, `ExpressionEvaluator`, retries, timeouts, breakpoints, pause/step gates, and log capture.
- Never touches Dalamud services, ImGui, or `FFXIVClientStructs` directly.

### 2. FFXIV Main Thread (`IFramework.Update`)
- `Plugin.OnFrameworkUpdate` calls `ECommonsGameGateway.TickMainThread()` and `GlobalSafetySupervisor.Check(snapshot)`.
- **Read path:** Publishes an immutable `GameStateSnapshot` at most every `50 ms` (20 Hz) via `Volatile.Write`. Background expressions read `LatestSnapshot` with zero locks.
- **Write/Query path:** Drains at most `2` queued micro-operations or `0.5 ms` per frame. Every `TaskCompletionSource<T>` uses `TaskCreationOptions.RunContinuationsAsynchronously` so awaiting nodes resume on the thread pool and never hijack the game thread.
- **Safety supervisor:** Checks `Ctrl+Shift+Backspace`, logout, unconsciousness, and unexpected `TerritoryType` changes every frame and immediately cancels or pauses the background runner.

### 3. Background IO Thread (`LocalWebBridge`)
- Listens on `IPAddress.Loopback` (`127.0.0.1`) using `System.Net.Sockets.TcpListener`.
- Serves static embedded web files over HTTP/1.1 and upgrades `/ws` via `WebSocket.CreateFromStream`.
- Never uses `System.Net.HttpListener` because Windows `http.sys` fails or deadlocks on WebSocket upgrades under Wine / XIVLauncher.Core.

## Loopback Web Editor Security

Because WebSocket commands can start workflows and actuate FFXIV UI, `LocalWebBridge` enforces four layers of defense:

1. **Loopback bind only:** `TcpListener(IPAddress.Loopback, port)` refuses LAN/external traffic.
2. **DNS rebinding guard:** Every HTTP and WebSocket request must carry a `Host` header equal to `127.0.0.1:<port>` or `localhost:<port>` (`403 Forbidden` otherwise).
3. **256-bit per-session token:** Generated via `RandomNumberGenerator.GetBytes(32)` on plugin load. `/ws?token=<secret>` is checked with `CryptographicOperations.FixedTimeEquals` (`401 Unauthorized` otherwise).
4. **Origin guard:** If an `Origin` header is present on `/ws`, it must match `http://127.0.0.1:<port>` or `http://localhost:<port>`.

## WebSocket JSON-RPC Protocol

Client requests follow `{ "id": "<reqId>", "method": "<name>", "params": { ... } }` and receive `{ "id": "<reqId>", "ok": true|false, "result": ..., "error": ... }`.

| Method | Purpose |
| :--- | :--- |
| `registry.getNodeSchemas` | Returns all `NodeDefinition` schemas used to build the palette and Inspector. |
| `workflow.list` / `workflow.get` / `workflow.save` / `workflow.delete` | Manages workflow JSON files in `<PluginConfigDir>/workflows/`. |
| `run.start` / `run.pause` / `run.resume` / `run.step` / `run.stop` / `run.logs` | Controls `WorkflowRunner` execution and reads recent logs. |
| `debug.setBreakpoints` | Updates active breakpoint node IDs. |
| `capture.targetNpc` / `capture.openAddons` / `game.status` | Live game pickers dispatched via `IGameGateway`. |

Server push events follow `{ "event": "<name>", "payload": ... }`:
- `run.state` — Published on every node transition, pause, fault, or completion.
- `run.log` — Published for each structured `RunLogEntry`.
- `game.status` — Published at 2 Hz with the latest `GameStateSnapshot`.

## Extensibility Roadmap (Post-MVP)

AetherFlow deliberately avoids loading raw third-party C# `.dll` files via nested `AssemblyLoadContext` (which causes unload leaks, type-identity bugs, and security issues). Instead, extensibility scales in three tiers:

1. **Tier 1 (Phase 4 — Zero-C# JSON Node Packs + Generic Dynamic IPC Invoker + Sub-Workflows):** Wrap existing Dalamud plugin IPCs (`vnavmesh`, `Lifestream`, `Artisan`, `GatherBuddyReborn`, `AutoRetainer`, `Deliveroo`) using declarative JSON packs and reusable Sub-Workflows.
2. **Tier 2 (Phase 5 — Sandboxed Code Node):** Optional pure-managed **Jint 4.x** JavaScript node with `Engine.PrepareScript()` caching and strict `MaxStatements`, `TimeoutInterval`, `LimitMemory`, and `LimitRecursion` limits.
3. **Tier 3 (Phase 5 — Standalone Dalamud Addon Plugins over JSON-over-IPC):** Third-party C# addons ship as normal Dalamud plugins and register `NodeDefinition` JSON schemas + non-blocking `Start(execId, json) / Poll(execId) / Cancel(execId)` IPC endpoints.
