# AetherFlow

An n8n-style visual node workflow automation framework for Final Fantasy XIV (**Dalamud API 15 / .NET 10**).

## Key Highlights

- **Off-Thread Async Execution (Zero Game Freezes):** Workflow graphs, loops, branches, expressions, retries, and debugging execute completely off the FFXIV main thread (`Task.Run` + `CancellationToken`). `IFramework.Update` only publishes a lock-free `GameStateSnapshot` (`Volatile.Write`) and drains a strictly frame-budgeted micro-dispatch queue (`<= 2 ops` / `0.5 ms` per frame) with `RunContinuationsAsynchronously`.
- **Hybrid Authoring & Running UX:**
  - **Embedded Localhost Visual Editor:** Self-contained visual node-graph editor served on `http://127.0.0.1:<port>/?token=<secret>` over a Wine/Linux/Windows-safe `.NET 10` `TcpListener` + `WebSocket.CreateFromStream` bridge (zero `http.sys`, zero external CDN, zero npm build step required).
  - **Thin In-Game ImGui Runner HUD (`/af`):** Start, pause, step, emergency-stop, and tweak exposed workflow variables directly in-game without switching windows.
- **100% Standalone Core:** Ships 22 built-in control-flow, state/data, NPC/UI, and quest/turn-in nodes (powered by `ECommons` isolated behind `IGameGateway`) with zero required external plugins.
- **Extensible by Design:** Schema-driven `NodeDefinition` metadata powers the 22 built-in nodes, shipped Tier 1 Declarative JSON/IPC Node Packs, shipped Tier 2 Sandboxed Jint JS nodes (`core.code`), and shipped Tier 3 Standalone Dalamud IPC Addons.

## Repository Layout

| Path | Description |
| :--- | :--- |
| `src/AetherFlow.Core` | Pure `net10.0` core: workflow JSON v1 schema, async `WorkflowRunner`, Pratt `ExpressionEvaluator`, 22 built-in nodes, Tier 1/2/3 extension engine, 4-locale i18n, atomic `WorkflowRepository`, and Wine-safe `LocalWebBridge`. |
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

- [docs/getting-started.md](docs/getting-started.md) — Player quickstart: install, `/af` HUD, Web Studio, safety controls, extension packs, and FAQ.
- [AGENTS.md](AGENTS.md) — Contributor & coding-agent guide (git workflow, boundaries, scripts).
- [docs/architecture.md](docs/architecture.md) — Threading contract, `ECommonsGameGateway`, loopback WebSocket security, and extensibility architecture.
- [docs/workflow-schema.md](docs/workflow-schema.md) — Workflow JSON v1 schema, expression language, and 22 built-in nodes.
- [docs/web-editor.md](docs/web-editor.md) — Web Studio layout, wire routing, and pure ES module design.
- [docs/examples/packs/README.md](docs/examples/packs/README.md) — Tier 1 Declarative JSON/IPC packs (`vnavmesh` and `Lifestream` samples).
- [docs/extensions-guide.md](docs/extensions-guide.md) — Complete Tier 1 pack and Tier 3 standalone IPC addon developer guide ([addon sample](docs/examples/addon/README.md)).
- [docs/testing.md](docs/testing.md) — Offline xUnit and Node.js suites plus manual in-game checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — `< 0.5 ms` main-thread budget and Wine/Linux rules.

## Custom Dalamud Repository

Add the following URL to Dalamud Settings → Experimental → Custom Plugin Repositories once a release tag (`v*`) is published:

```text
https://raw.githubusercontent.com/raydenhui/AetherFlow/main/pluginmaster.json
```

> **Disclaimer:** Automation plugins are prohibited from the official Dalamud repository and violate Square Enix's Terms of Service. Use responsibly and at your own risk.

## License

Apache-2.0 — see [LICENSE](LICENSE).
