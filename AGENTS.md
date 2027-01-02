# AGENTS.md

Guidance for coding agents working on AetherFlow. Read this before changing code.

## Project

AetherFlow is a Dalamud plugin for Final Fantasy XIV. It lets players build, debug, and share custom gameplay automation workflows as visual node graphs (similar to n8n).

Three ideas explain the whole plugin:

1. **Workflows run off the game thread.** All graph traversal, loops, branches, sub-workflows, expressions, retries, and debugging run on a background async task (`WorkflowRunner`). `IFramework.Update` runs inside `FrameGuard`, publishes a lightweight lock-free `GameStateSnapshot` (`Volatile.Write`), and drains `MainThreadMicroDispatcher` (`<= 2` ops or `0.5 ms` per frame). A heavy loop or bad expression can never freeze FFXIV.
2. **Hybrid UI: local web editor + thin in-game HUD.** Visual graph editing runs in the user's browser over an embedded loopback server (`LocalWebBridge`) using pure `.NET 10` `TcpListener` + `WebSocket.CreateFromStream` (never `HttpListener`, which fails on Wine). Inside the game, a thin ImGui Runner HUD (`/af`) handles Run, Pause, Step, Emergency Stop, and quick-tweak parameters without opening a browser.
3. **Standalone core, extensible by design.** AetherFlow ships 22 built-in nodes (including `core.subWorkflow` and sandboxed `core.code`) with zero external plugin dependencies, isolating `ECommons` behind `IGameGateway` to limit FFXIV patch breakage. All node forms are generated from `NodeDefinition` schemas (including conditional `VisibleWhen` parameter visibility) so shipped Tier 1 JSON/IPC Node Packs, shipped Tier 2 Jint JS nodes (`core.code`), and shipped Tier 3 standalone Dalamud IPC addons plug into the same engine and inspector.

The project is in early development. Expect the workflow JSON schema, node catalog, and WebSocket RPC methods to grow as phases land.

## Architecture

The solution splits into three projects plus offline web tests:

- `src/AetherFlow.Core` — Pure `net10.0` library with zero Dalamud or Windows references. Owns `WorkflowGraph`, `WorkflowValidator`, `NodeDefinition`, `ExpressionEvaluator`, `WorkflowRunner`, `MainThreadMicroDispatcher`, `SafetyPolicy`, `FrameGuard`, `SessionLogFile`, `ItemCatalogSearch`, `CoalescedAsyncSaver`, the built-in node handlers, `WorkflowRepository`, and `LocalWebBridge`.
- `src/AetherFlow.Plugin` — `net10.0-windows7.0` Dalamud API 15 host. Owns `Plugin`, `Configuration`, `ConfigurationMigration`, `AetherFlowLog`, the thin `FrameGuard` adapter, `ECommonsGameGateway`, `GlobalSafetySupervisor`, `RunnerHudWindow`, and embedded static web assets under `Resources/Web/` (`index.html`, `styles.css`, `app.js`, `graph-store.js`, `node-catalog.js`, `ws-client.js`, `studio-helpers.js`, `remote.html`, `remote.css`, `remote.js`, `remote-helpers.js`, `icon.png`, `favicon.svg`).
- `tests/AetherFlow.Tests` — Pure `net10.0` offline xUnit suite covering unit tests, seeded property tests, contract/docs-sync tests, concurrency stress tests, and real `127.0.0.1` WebSocket security.
- `tests/web` — Zero-npm `node --test` unit and seeded property suite for the pure ES modules `graph-store.js`, `node-catalog.js`, `ws-client.js`, `studio-helpers.js`, and `remote-helpers.js` (including `tests/web/remote-helpers.test.mjs`).

Read these docs before making architectural changes:

- [docs/architecture.md](docs/architecture.md) — File map, threading contract, `ECommonsGameGateway` micro-dispatch, loopback security, and extensibility roadmap.
- [docs/workflow-schema.md](docs/workflow-schema.md) — `schemaVersion: 1` JSON format, expressions, resilience rules, and the built-in node catalog.
- [docs/testing.md](docs/testing.md) — Offline .NET and JS test suites, property/contract/stress rules, CI gates, and the in-game verification checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — `FrameGuard`, `AetherFlowLog`, frame-budget rules, continuation rules, and Wine/Linux requirements.

Key invariants that every change must preserve:

- **Never block `IFramework.Update`.** Never call `.Result`, `.Wait()`, synchronous file I/O, or graph logic on the game thread.
- **Keep per-frame hooks wrapped in `FrameGuard`.** Both `Plugin.OnFrameworkUpdate` and `Plugin.DrawUi` run through `FrameGuard` with static lambdas so unhandled errors skip the frame fail-open without crashing FFXIV or spamming logs.
- **Never hijack the game thread with async continuations.** Every `TaskCompletionSource<T>` completed inside `MainThreadMicroDispatcher` / `ECommonsGameGateway` must use `TaskCreationOptions.RunContinuationsAsynchronously`.
- **Never touch Dalamud or `ECommons` off-thread.** Background nodes only talk to FFXIV through `IGameGateway` (`LatestSnapshot` for lock-free reads, `async` methods for micro-dispatched queries and actions).
- **Never perform synchronous disk I/O inside `RunnerHudWindow.Draw()`.** Refresh workflow lists asynchronously via `Volatile.Write` snapshot swaps.
- **Never use `System.Net.HttpListener`.** It relies on Windows `http.sys` and breaks under Wine / XIVLauncher.Core. Keep `LocalWebBridge` on `TcpListener` + `WebSocket.CreateFromStream`.
- **Always validate listener and token security.** Default Web Studio binds strictly to `127.0.0.1` with the 256-bit per-session token and `Host`/`Origin` checks matching `127.0.0.1:<port>` or `localhost:<port>`. The opt-in secondary LAN listener binds only to a validated private IPv4 address (RFC 1918 or RFC 6598) for scoped `/remote` Runner control with single-use QR pairing, salted SHA-256 device tokens, and strict cross-listener token isolation. Never bind `0.0.0.0`, `IPAddress.Any`, or public interfaces.
- **Keep browser graph logic pure and testable.** Put graph state, undo/redo, copy/paste, variable CRUD, Ghost Node port inference, and fit-view math in `src/AetherFlow.Plugin/Resources/Web/graph-store.js` with zero DOM references.

## Commands

The plugin targets `net10.0-windows7.0` (`win-x64`) with `Dalamud.NET.SDK/15.0.0`. Core and Tests target pure `net10.0` and run offline on Linux, macOS, and Windows without Dalamud DLLs.

Use the scripts:

```sh
# Run all offline .NET tests, JS syntax checks, and node --test web store suites
pwsh -File scripts/Test.ps1

# Run a filtered subset of .NET tests (pass -SkipJs to skip JS checks)
pwsh -File scripts/Test.ps1 -Filter "FullyQualifiedName~ExpressionEvaluator" -SkipJs

# Download Dalamud API 15 libraries if you do not have a local install
pwsh -File scripts/Get-DalamudLib.ps1

# Build the full solution in Release (requires DALAMUD_HOME)
pwsh -File scripts/Build.ps1 -Configuration Release

# Build and link the plugin into a Dalamud dev plugin folder (supports -WhatIf and -NoBuild)
pwsh -File scripts/Deploy-DevPlugin.ps1 -DevPluginPath "$HOME/.xlcore/devPlugins"

# Syntax-check and test the embedded web editor modules directly
node --check src/AetherFlow.Plugin/Resources/Web/graph-store.js
node --check src/AetherFlow.Plugin/Resources/Web/node-catalog.js
node --check src/AetherFlow.Plugin/Resources/Web/ws-client.js
node --check src/AetherFlow.Plugin/Resources/Web/studio-helpers.js
node --check src/AetherFlow.Plugin/Resources/Web/app.js
node --test tests/web/*.test.mjs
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
- Keep scripts short (under ~120 lines).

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

Push a `vX.Y.Z` tag to release. `.github/workflows/release.yml` runs a read-only `verify` job (semver validation, version-injected Release build with `-warnaserror`, full `.NET` and JS tests, and `latest.zip` manifest checks) before the tag-only `publish` job creates the GitHub release and updates `pluginmaster.json` on `main` with the four-part assembly version and new `LastUpdate`.

**List every change since the last tag before writing a release:**

```sh
git log --oneline "$(git describe --tags --abbrev=0)..main"
```

`pluginmaster.json` is the custom repository manifest users add in Dalamud. It must stay a JSON array with an integer `DalamudApiLevel` even with one plugin, or Dalamud cannot load it. Keep download links pointing to `releases/latest/download/latest.zip`. If branch protection requiring pull requests is ever enabled on `main`, update `release.yml`'s `Update pluginmaster.json` step to use a bypass token or an automated pull request.

## Testing

Run `pwsh -File scripts/Test.ps1` and `pwsh -File scripts/Build.ps1 -Configuration Release` before opening a pull request. `scripts/Test.ps1` runs both the offline .NET suite and the JavaScript syntax/unit/property checks (`node --check` and `node --test`).

- Keep all logic that does not need live game memory inside `AetherFlow.Core` and test it offline in `tests/AetherFlow.Tests`.
- Keep all pure web editor graph logic in `graph-store.js` and test it offline with `node --test` under `tests/web/` (zero npm packages).
- Use deterministic `ManualTimeProvider` and `FakeGameGateway` so timing tests never flake.
- Use seeded property tests for parsers, serializers, HTTP/query parsing, and `GraphStore` command sequences; use contract tests to prevent docs, registry, purity, and asset drift; use stress tests for concurrency races.
- CI (`.github/workflows/ci.yml`) enforces a `MINIMUM_VALIDATION_TESTS` `.trx` test count floor plus `node --check` and `node --test`. Raise the floor as suites grow; never lower it to hide deleted tests.
- Name tests `Method_Behaviour_WhenCondition` (or clear behaviour-first sentence names matching the file).
- Read [docs/testing.md](docs/testing.md) for the test layout, mutation checks, and the manual in-game checklist.

## Logging and performance

Keep `IFramework.Update` fast and predictable. Never log inside `RunnerHudWindow.Draw` or on every frame of `OnFrameworkUpdate`. Wrap per-frame hooks in `FrameGuard`. Log node transitions and user actions through `WorkflowRunner`'s structured log ring buffer (shown in both the Runner HUD and the Web Editor console) and log plugin lifecycle/errors through `AetherFlowLog` (which forwards to `IPluginLog` and writes dev session files via `SessionLogFile`).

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
- Add a unit, property, or contract test when you add a node, expression function, RPC method, or web store command.
- Keep `AetherFlow.Core` free of Dalamud, `ECommons`, and Windows dependencies.
- Keep `ECommons` confined to `src/AetherFlow.Plugin/Game/`.
- Use inline HTML modals in the web editor instead of browser `prompt()` or `confirm()`.
- Update `docs/architecture.md` and `docs/workflow-schema.md` in the same pull request when behaviour changes.
- Update this file when you learn a trap or rule a future agent needs.

**Never**

- Run workflow graph logic, loops, or blocking I/O on `IFramework.Update`.
- Call Dalamud or `FFXIVClientStructs` APIs directly from a background thread.
- Perform synchronous disk I/O in `RunnerHudWindow.Draw()`.
- Use `System.Net.HttpListener` or bind the web server to `0.0.0.0`, `IPAddress.Any`, or public interfaces (the opt-in LAN remote listener may bind only to a validated private IPv4 address).
- Load third-party C# `.dll` addons via nested `AssemblyLoadContext` inside the plugin.
- Bundle native C++ `imnodes` / `imgui-node-editor` or CEF/WebView2 binaries.
- Add a NuGet or npm package without asking.
- Commit to `main` or force-push.
- Log inside a per-frame draw or update loop.

## Small changes

Make the smallest change that reaches the goal. A large rewrite is a last resort, not a shortcut.

Before you rewrite a file, ask: can I change the one function that is wrong? If yes, do that. If a rewrite is truly needed, explain why in the PR.

Do not rename things, reformat unrelated code, or add abstractions for a problem you do not have yet. Three similar lines are better than a premature interface.

## Known limitations

- **Custom repository only.** Official Dalamud policy bans plugins that automate server interactions. AetherFlow must ship through `pluginmaster.json`.
- **Optional external movement/teleport packs.** Pathfinding (`vnavmesh`) and teleport (`Lifestream`) are not built-in dependencies. Tier 1 Declarative JSON/IPC Packs are shipped with ready-to-copy samples under `docs/examples/packs/` (`vnavmesh.pack.json`, `lifestream.pack.json`).
- **Levequest `Request` slot handover.** `ECommonsGameGateway.HandOverItemAsync` fills all `UIState.NpcTrade` slots through `AgentNpcTrade` using `TurnInSlotSelector` (respecting `itemId`, `hqOnly`, `WantHQ`, and stack quantity) before submitting via `AddonMaster.Request.HandOver()` / `AgentNpcTrade.ReceiveEvent`. Multi-stack splits across partial stacks still need live verification if a single stack cannot satisfy a slot.
- **Patch-day downtime.** Major FFXIV patches bump the Dalamud API level and `FFXIVClientStructs` / `ECommons` layouts. Expect `ECommons` updates before automation works on patch day; `AetherFlow.Core` needs no patch-day changes.

## References

- [Dalamud plugin docs](https://dalamud.dev/)
- [Dalamud API reference](https://dalamud.dev/api/)
- [ECommons](https://github.com/NightmareXIV/ECommons)
- [AGENTS.md format](https://agents.md/)
- [docs/architecture.md](docs/architecture.md) — File map, threading model, gateway micro-dispatch, loopback WebSocket security, and extensibility roadmap.
- [docs/workflow-schema.md](docs/workflow-schema.md) — Workflow JSON v1 schema, expression language, and built-in node catalog.
- [docs/testing.md](docs/testing.md) — Offline .NET and JS tests, fakes, CI gates, and manual in-game checklist.
- [docs/logging-and-performance.md](docs/logging-and-performance.md) — `FrameGuard`, `AetherFlowLog`, main-thread frame budget, logging levels, and Wine/Linux rules.

When you find a source or trap that explains something this file does not, add it here with one line saying what it covers.
