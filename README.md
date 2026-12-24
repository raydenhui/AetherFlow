# AetherFlow

An n8n-style visual node workflow automation framework for Final Fantasy XIV (**Dalamud API 15 / .NET 10**).

## Key Highlights

- **Off-Thread Async Execution (Zero Game Freezes):** Workflow graphs, loops, branches, expressions, retries, and debugging execute completely off the FFXIV main thread (`Task.Run` + `CancellationToken`). `IFramework.Update` only publishes a lock-free `GameStateSnapshot` (`Volatile.Write`) and drains a strictly frame-budgeted micro-dispatch queue (`<= 2 ops` / `0.5 ms` per frame) with `RunContinuationsAsynchronously`.
- **Hybrid Authoring & Running UX:**
  - **Embedded Localhost Visual Editor:** Self-contained visual node-graph editor served on `http://127.0.0.1:<port>/?token=<secret>` over a Wine/Linux/Windows-safe `.NET 10` `TcpListener` + `WebSocket.CreateFromStream` bridge (zero `http.sys`, zero external CDN, zero npm build step required).
  - **Thin In-Game ImGui Runner HUD (`/af`):** Start, pause, step, emergency-stop, and tweak exposed workflow variables directly in-game without switching windows.
- **100% Standalone MVP:** Ships 13 built-in control-flow, state, NPC, and UI nodes (powered by `ECommons` isolated behind `IGameGateway`) with zero required external plugins.
- **Extensible by Design:** Schema-driven `NodeDefinition` metadata powers both the built-in nodes and future Tier 1 Declarative JSON/IPC Node Packs, Tier 2 Sandboxed Jint JS nodes, and Tier 3 Standalone Dalamud IPC Addon plugins.

## Repository Layout

| Path | Description |
| :--- | :--- |
| `src/AetherFlow.Core` | Pure `net10.0` core: workflow JSON v1 schema, async `WorkflowRunner`, Pratt `ExpressionEvaluator`, 13 built-in nodes, atomic `WorkflowRepository`, and Wine-safe `LocalWebBridge`. |
| `src/AetherFlow.Plugin` | Dalamud API 15 host (`net10.0-windows7.0`): `ECommonsGameGateway`, `GlobalSafetySupervisor`, `RunnerHudWindow`, and embedded `Resources/Web` editor assets. |
| `tests/AetherFlow.Tests` | Offline `net10.0` xUnit test suite covering the async runner, freeze-isolation guarantees, expression evaluator, simulated Levequest micro-loop, and real loopback WebSocket security tests. |

## Building & Testing

```powershell
# 1. Run offline unit & integration tests (no FFXIV install required)
pwsh -File scripts/Test.ps1

# 2. Download Dalamud API 15 libraries (if not using an existing XIVLauncher install)
pwsh -File scripts/Get-DalamudLib.ps1
$env:DALAMUD_HOME = "<path-from-script>"

# 3. Build the full plugin solution
pwsh -File scripts/Build.ps1 -Configuration Release
```

## Documentation

- [AGENTS.md](AGENTS.md) — Contributor & coding-agent guide (git workflow, boundaries, scripts).
- [docs/architecture.md](docs/architecture.md) — Threading contract, `ECommonsGameGateway`, loopback WebSocket security, and extensibility roadmap.
- [docs/workflow-schema.md](docs/workflow-schema.md) — Workflow JSON v1 schema, expression language, and 15 built-in MVP nodes.
- [docs/testing.md](docs/testing.md) — Offline xUnit suite and manual in-game checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — `< 0.5 ms` main-thread budget and Wine/Linux rules.

## Custom Dalamud Repository

Add the following URL to Dalamud Settings → Experimental → Custom Plugin Repositories once a release tag (`v*`) is published:

```text
https://raw.githubusercontent.com/raydenhui/AetherFlow/main/pluginmaster.json
```

> **Disclaimer:** Automation plugins are prohibited from the official Dalamud repository and violate Square Enix's Terms of Service. Use responsibly and at your own risk.

## License

Apache-2.0 — see [LICENSE](LICENSE).
