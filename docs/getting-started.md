# Getting Started with AetherFlow

AetherFlow lets you build, test, and run visual node workflows in Final Fantasy XIV. Workflows run off the game thread so loops and expressions do not freeze FFXIV.

## 1. Install AetherFlow

Automation plugins are not allowed in the official Dalamud repository. Install AetherFlow from its custom plugin repository:

1. Open **Dalamud Settings** in FFXIV (`/xlsettings`).
2. Go to **Experimental** and find **Custom Plugin Repositories**.
3. Add this repository URL and save:

```text
https://raw.githubusercontent.com/raydenhui/AetherFlow/main/pluginmaster.json
```

4. Open the **Plugin Installer** (`/xlplugins`), search for **AetherFlow**, and install it.

> **Disclaimer:** Gameplay automation violates Square Enix's Terms of Service. Use AetherFlow responsibly and at your own risk.

## 2. First Run with `/af` (In-Game Runner HUD)

Type `/af` (or `/aetherflow`) in chat to open the in-game Runner HUD.

AetherFlow creates a sample workflow called `starter-leve-turnin` on first load. Use it to learn the controls before running anything live:

1. Select `starter-leve-turnin` in the **Runner** tab.
2. Review its exposed variables (NPC ID, HQ item ID, minimum allowances, max turn-ins).
3. Click **Dry Run** (or run `/af dryrun starter-leve-turnin`). Dry Run evaluates expressions and steps through the graph without clicking live game UI.
4. Watch the live status badge, node progress, and **Logs** tab.
5. Once satisfied, use **Run**, **Pause**, **Step**, or **Stop** to control live execution.
6. Run `/af mini` to toggle the compact pinned Mini-HUD while playing.

### Slash Command Cheat Sheet

| Command | Action |
| :--- | :--- |
| `/af` / `/af open` | Toggle or open the Runner HUD. |
| `/af run <id\|"name"> [k=v ...]` | Start a workflow with optional variable overrides. |
| `/af toggle <id\|"name"> [k=v ...]` | Stop the workflow if it is running, or start it if idle. |
| `/af dryrun <id\|"name"> [k=v ...]` | Run a workflow in safe Dry-Run mode with no live clicks. |
| `/af pause` / `/af resume` / `/af step` / `/af stop` | Pause, resume, step, or stop the active workflow. |
| `/af mini` | Toggle the compact pinned Mini-HUD overlay. |
| `/af list` | Print saved workflow IDs, names, and node counts to local chat. |
| `/af web` | Start the local web bridge (if stopped) and open Web Studio. |
| `/af help` | Print this command list in local chat. |

## 3. Opening Web Studio

Run `/af web` in chat or click **Open Web Studio** inside `/af`.

Web Studio opens in your browser at `http://127.0.0.1:38412/?token=<session-token>`. The default port is `38412` (configurable from `1024` to `65535` in Settings). The server listens on `127.0.0.1` only.

Key areas in Web Studio:

- **Workflows Dashboard:** View all saved workflows, health badges, execution history, and the 22 built-in nodes catalog.
- **Starter Templates Gallery:** Click **Templates** to create a workflow from 7 verified starter blueprints.
- **Canvas Editor:** Drag nodes, draw or style wires, set breakpoints, run **Dry Run** or **Test This Node**, and inspect live pin outputs.
- **Share Codes & Import Preflight:** Export compact `AF1:` share codes or JSON files. Importing runs a read-only preflight check first so you can review packs, NPC/Item IDs, sub-workflows, and conflicts before saving.
- **Live Two-Way Sync:** Edits, saves, and settings changes sync live between Web Studio and `/af`.

See [docs/web-editor.md](web-editor.md) for the full Web Studio layout and keyboard shortcuts.

## 4. Safety Controls & Emergency Stop

AetherFlow includes built-in safety guards and an immediate stop path:

- **Emergency Stop:** Press `Ctrl+Shift+Backspace` or run `/af stop` (or click **Stop** in `/af`, Mini-HUD, or Web Studio). This stops the active run immediately and disarms automatic triggers when **Auto-Disarm Triggers on Emergency Stop** is on (enabled by default).
- **Default Safety Rules:**
  - **Abort on Logout** (on by default).
  - **Abort on GM Chat** (on by default; always disarms armed triggers).
  - **Pause on Death, Zone Change, Cutscene, and Duty Finder Pop** (on by default).
  - **Pause on Incoming Tell** and **Stuck Loop Watchdog** (opt-in under Settings).
- **Two-Level Trigger Arming:** Automatic triggers only fire when both global **Triggers Armed** (off by default) and the workflow's own `triggersEnabled` toggle are on.

## 5. Optional Extension Packs (`vnavmesh`, `Lifestream`)

AetherFlow works standalone with 22 built-in nodes. To add pathfinding or teleport nodes without installing extra C# addons, use Tier 1 Declarative JSON/IPC Packs:

1. Open **Settings -> Extensions & Packs** in `/af` or Web Studio and copy the `<PluginConfigDir>/packs/` folder path.
2. Copy `vnavmesh.pack.json` or `lifestream.pack.json` from `docs/examples/packs/` into `<PluginConfigDir>/packs/`.
3. Click **Reload Packs** in **Settings -> Extensions & Packs**.

The new `pack.*` nodes and `ext.*` state fields appear immediately without restarting FFXIV. See [docs/examples/packs/README.md](examples/packs/README.md) for details.

## 6. Troubleshooting & FAQ

- **Wine / Linux / XIVLauncher.Core:** AetherFlow uses a pure `.NET 10` loopback `TcpListener` (no Windows `http.sys`). If your browser does not open automatically when you run `/af web`, copy the `http://127.0.0.1:<port>/?token=...` URL from `/af` and paste it into your browser.
- **Port `38412` is already in use:** Open **Settings** in `/af`, set **Loopback Port (1024-65535)** to another port, and restart the web bridge.
- **Web Studio says disconnected or unauthorized after plugin reload:** AetherFlow creates a fresh 256-bit session token each time the plugin loads. Run `/af web` (or click **Open Web Studio**) to open a tab with the new token.
- **Plugin does not load after an FFXIV patch:** Major game patches bump the Dalamud API level and `ECommons` layouts. Wait for Dalamud and a matching AetherFlow update.
- **Where to find logs for bug reports:** Check `/xllog` in Dalamud. Dev builds also write session logs to `<PluginConfigDir>/logs/`.
