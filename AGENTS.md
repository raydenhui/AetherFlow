# AGENTS.md

Guidance for coding agents working on AetherFlow. Read this before changing code.

## Project

AetherFlow is a Dalamud plugin for Final Fantasy XIV. It lets players build, debug, and share custom gameplay automation workflows as visual node graphs (similar to n8n).

Three ideas explain the whole plugin:

1. **Workflows run off the game thread.** All graph traversal, loops, branches, expressions, retries, and debugging run on a background async task (`WorkflowRunner`). `IFramework.Update` only publishes a lightweight lock-free `GameStateSnapshot` (`Volatile.Write`) and drains a strictly bounded micro-dispatch queue (`<= 2` ops or `0.5 ms` per frame). A heavy loop or bad expression can never freeze FFXIV.
2. **Hybrid UI: local web editor + thin in-game HUD.** Visual graph editing runs in the user's browser over an embedded loopback server (`LocalWebBridge`) using pure `.NET 10` `TcpListener` + `WebSocket.CreateFromStream` (never `HttpListener`, which fails on Wine). Inside the game, a thin ImGui Runner HUD (`/af`) handles Run, Pause, Step, Emergency Stop, and quick-tweak parameters without opening a browser.
3. **Standalone MVP, extensible by design.** MVP ships 15 built-in nodes with zero external plugin dependencies, isolating `ECommons` behind `IGameGateway` to limit FFXIV patch breakage. All node forms are generated from `NodeDefinition` schemas so future Tier 1 JSON/IPC Node Packs, Tier 2 Jint JS nodes, and Tier 3 standalone Dalamud IPC addons plug into the same engine and inspector.

The project is in early development. Expect the workflow JSON schema, node catalog, and WebSocket RPC methods to grow as phases land.

## Architecture

The solution splits into three projects:

- `src/AetherFlow.Core` — Pure `net10.0` library with zero Dalamud or Windows references. Owns `WorkflowGraph`, `NodeDefinition`, `ExpressionEvaluator`, `WorkflowRunner`, the built-in node handlers, `WorkflowRepository`, and `LocalWebBridge`.
- `src/AetherFlow.Plugin` — `net10.0-windows7.0` Dalamud API 15 host. Owns `Plugin`, `Configuration`, `ECommonsGameGateway`, `GlobalSafetySupervisor`, `RunnerHudWindow`, and embedded static web assets under `Resources/Web/`.
- `tests/AetherFlow.Tests` — Pure `net10.0` offline xUnit suite covering the engine, expressions, micro-loops, storage, and real `127.0.0.1` WebSocket security.

Read these docs before making architectural changes:

- [docs/architecture.md](docs/architecture.md) — File map, threading contract, `ECommonsGameGateway` micro-dispatch, loopback security, and extensibility roadmap.
- [docs/workflow-schema.md](docs/workflow-schema.md) — `schemaVersion: 1` JSON format, expressions, resilience rules, and the built-in node catalog.
- [docs/testing.md](docs/testing.md) — Offline unit/integration tests, `FakeGameGateway` patterns, and the in-game verification checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — Frame-budget rules, continuation rules, and Wine/Linux requirements.

Key invariants that every change must preserve:

- **Never block `IFramework.Update`.** Never call `.Result`, `.Wait()`, synchronous file I/O, or graph logic on the game thread.
- **Never hijack the game thread with async continuations.** Every `TaskCompletionSource<T>` completed inside `ECommonsGameGateway` must use `TaskCreationOptions.RunContinuationsAsynchronously`.
- **Never touch Dalamud or `ECommons` off-thread.** Background nodes only talk to FFXIV through `IGameGateway` (`LatestSnapshot` for lock-free reads, `async` methods for micro-dispatched queries and actions).
- **Never use `System.Net.HttpListener`.** It relies on Windows `http.sys` and breaks under Wine / XIVLauncher.Core. Keep `LocalWebBridge` on `TcpListener(IPAddress.Loopback)` + `WebSocket.CreateFromStream`.
- **Always validate loopback security.** Every WebSocket connection must present the 256-bit per-session token and pass `Host` and `Origin` checks matching `127.0.0.1:<port>` or `localhost:<port>`.

## Commands

The plugin targets `net10.0-windows7.0` (`win-x64`) with `Dalamud.NET.SDK/15.0.0`. Core and Tests target pure `net10.0` and run offline on Linux, macOS, and Windows without Dalamud DLLs.

Use the scripts:

```sh
# Run all offline unit and integration tests (no Dalamud or FFXIV install needed)
pwsh -File scripts/Test.ps1

# Run a filtered subset of tests
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~ExpressionEvaluator"

# Download Dalamud API 15 libraries if you do not have a local install
pwsh -File scripts/Get-DalamudLib.ps1

# Build the full solution in Release (requires DALAMUD_HOME)
pwsh -File scripts/Build.ps1 -Configuration Release

# Syntax-check the embedded web editor script
node --check src/AetherFlow.Plugin/Resources/Web/app.js
```

Underlying commands if running a step directly:

```sh
dotnet test tests/AetherFlow.Tests/AetherFlow.Tests.csproj -c Release
dotnet build AetherFlow.sln -c Release
```

On Linux, set `DALAMUD_HOME` before running `Build.ps1` (for example to `~/.local/share/AetherFlow/dalamud-lib`). Release builds invoke `DalamudPackager` and emit `latest.zip` under `src/AetherFlow.Plugin/bin/x64/Release/win-x64/AetherFlow/`.

### Scripts

Any step you run more than once belongs in `scripts/` as a PowerShell 7 script. Do not leave multi-step work as prose in a PR description.

Rules for scripts:

- Target PowerShell 7 (`pwsh`). One script covers Windows, Linux, and macOS.
- Start with `Set-StrictMode -Version Latest` and `$ErrorActionPreference = 'Stop'`.
- Accept paths as parameters. Never hardcode a user path, drive letter, or Dalamud location.
- Check inputs before acting and print what the script will do.
- A script must be safe to run twice. Do not delete or overwrite user files.
- Add `-WhatIf` support for anything that writes or deletes.
- Keep scripts short (under ~100 lines).

## Git workflow

`main` is the only long-lived branch and must always build.

1. **Branch per feature.** Create the branch from an up-to-date `main` before the first edit. Use a prefix: `feat/`, `fix/`, `docs/`, `chore/`, `test/`, `refactor/`.
2. **Commit at milestones.** One commit per working stage, not per file and not one giant commit at the end. A stage is something you can describe in one sentence, such as "add expression short-circuiting" or "wire Request handover retries".
3. **Push when a stage is done.** Do not sit on unpushed work across sessions.
4. **Open one pull request when the feature is complete.** Not per stage. The PR body says what changed, why, and how it was tested.
5. **Squash merge, then delete the branch.** The squash commit message follows the same rules as a normal commit.

Commit messages use Conventional Commits:

```text
<type>(<scope>): <short summary>

<optional body: what changed and why>
```

Types in use: `feat`, `fix`, `docs`, `test`, `refactor`, `chore`, `perf`. Scope is the area, such as `core`, `nodes`, `gateway`, `web`, `hud`, `tooling`.

Never force-push to `main`. Never commit to `main` directly.

### Releases

Push a `vX.Y.Z` tag to release. `.github/workflows/release.yml` builds `latest.zip` with `DalamudPackager`, creates the GitHub release, and updates `pluginmaster.json` on `main` with the four-part assembly version and new `LastUpdate`.

**List every change since the last tag before writing a release:**

```sh
git log --oneline "$(git describe --tags --abbrev=0)..main"
```

`pluginmaster.json` is the custom repository manifest users add in Dalamud. It must stay a JSON array even with one plugin, or Dalamud cannot load it. Keep download links pointing to `releases/latest/download/latest.zip`.

## Testing

Run `pwsh -File scripts/Test.ps1` and `pwsh -File scripts/Build.ps1` before opening a pull request. If you edit `src/AetherFlow.Plugin/Resources/Web/app.js`, also run `node --check src/AetherFlow.Plugin/Resources/Web/app.js`.

- Keep all logic that does not need live game memory inside `AetherFlow.Core` and test it offline in `tests/AetherFlow.Tests`.
- Test new nodes against `FakeGameGateway` and deterministic `TimeProvider` delays.
- Test new WebSocket RPC methods and security guards over real `127.0.0.1` ephemeral ports in `LocalWebBridgeTests`.
- Name tests `Method_Behaviour_WhenCondition` (or clear behaviour-first sentence names matching the file).
- Read [docs/testing.md](docs/testing.md) for the test layout and the manual in-game checklist.

## Logging and performance

Keep `IFramework.Update` fast and predictable. Never log inside `RunnerHudWindow.Draw` or on every frame of `OnFrameworkUpdate`. Log node transitions and user actions through `WorkflowRunner`'s structured log ring buffer (shown in both the Runner HUD and the Web Editor console) and log plugin lifecycle/errors through `IPluginLog`.

Read [docs/logging-and-performance.md](docs/logging-and-performance.md) for the frame-budget and threading rules.

## Writing

Write plain text. Use short sentences and common words.

- Say "use" not "utilize". Say "start" not "initialize". Say "check" not "ascertain".
- One idea per sentence. If a sentence has three commas, split it.
- Explain what the reader needs to know. Do not pad.

This applies to commit messages, PR bodies, code comments, log messages, and documentation. Comments explain why, not what.

Two docs own the system description, and both move with the code:

- `docs/architecture.md` owns the file map, threading rules, gateway design, and loopback protocol.
- `docs/workflow-schema.md` owns the JSON schema, expressions, and built-in node catalog.

Update them in the same pull request whenever a change alters what they describe.

## Boundaries

**Always**

- Run `scripts/Test.ps1` and `scripts/Build.ps1` before opening a pull request.
- Add a unit or integration test when you add a node, expression function, or RPC method.
- Keep `AetherFlow.Core` free of Dalamud, `ECommons`, and Windows dependencies.
- Keep `ECommons` confined to `src/AetherFlow.Plugin/Game/`.
- Update `docs/architecture.md` and `docs/workflow-schema.md` in the same pull request when behaviour changes.
- Update this file when you learn a trap or rule a future agent needs.

**Never**

- Run workflow graph logic, loops, or blocking I/O on `IFramework.Update`.
- Call Dalamud or `FFXIVClientStructs` APIs directly from a background thread.
- Use `System.Net.HttpListener` or bind the web server to `0.0.0.0` / non-loopback addresses.
- Load third-party C# `.dll` addons via nested `AssemblyLoadContext` inside the plugin.
- Bundle native C++ `imnodes` / `imgui-node-editor` or CEF/WebView2 binaries.
- Add a NuGet package without asking.
- Commit to `main` or force-push.
- Log inside a per-frame draw or update loop.

## Small changes

Make the smallest change that reaches the goal. A large rewrite is a last resort, not a shortcut.

Before you rewrite a file, ask: can I change the one function that is wrong? If yes, do that. If a rewrite is truly needed, explain why in the PR.

Do not rename things, reformat unrelated code, or add abstractions for a problem you do not have yet. Three similar lines are better than a premature interface.

## Known limitations

- **Custom repository only.** Official Dalamud policy bans plugins that automate server interactions. AetherFlow must ship through `pluginmaster.json`.
- **Standalone MVP scope.** MVP has no pathfinding (`vnavmesh`) or teleport (`Lifestream`) nodes yet. Those belong in Phase 4 as Declarative JSON/IPC Node Packs.
- **Levequest `Request` slot handover.** `ECommonsGameGateway.HandOverItemAsync` currently uses `AddonMaster.Request.HandOver()` and falls back to firing the slot callback when the button is disabled. Complex multi-slot HQ/NQ selection will need live in-game verification and refinement.
- **Patch-day downtime.** Major FFXIV patches bump the Dalamud API level and `FFXIVClientStructs` / `ECommons` layouts. Expect `ECommons` updates before automation works on patch day; `AetherFlow.Core` needs no patch-day changes.

## References

- [Dalamud plugin docs](https://dalamud.dev/)
- [Dalamud API reference](https://dalamud.dev/api/)
- [ECommons](https://github.com/NightmareXIV/ECommons)
- [AGENTS.md format](https://agents.md/)
- [docs/architecture.md](docs/architecture.md) — File map, threading model, gateway micro-dispatch, loopback WebSocket security, and extensibility roadmap.
- [docs/workflow-schema.md](docs/workflow-schema.md) — Workflow JSON v1 schema, expression language, and built-in node catalog.
- [docs/testing.md](docs/testing.md) — Offline tests, fakes, and manual in-game checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — Main-thread frame budget, logging levels, and Wine/Linux rules.

When you find a source or trap that explains something this file does not, add it here with one line saying what it covers.
