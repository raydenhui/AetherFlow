# Declarative JSON / IPC Packs (Tier 1)

AetherFlow supports third-party plugin automation without C# code or `.dll` loading.

## How to Use a Pack

1. Copy one or more `*.pack.json` files from this folder into `<PluginConfigDir>/packs/`.
   - You can copy the exact folder path from **Settings -> Extensions & Packs** in either the in-game HUD (`/af`) or Web Studio.
2. Click **Reload Packs** in **Settings -> Extensions & Packs**.
3. The pack's `pack.<packId>.*` nodes appear immediately in the Node Palette, wire `+` insert picker, and port right-click menu. Its `ext.<namespace>.*` state fields appear in Game State and Expressions.

## Included Reference Samples

- `vnavmesh.pack.json` — `pack.vnavmesh.moveTo`, `pack.vnavmesh.stop`, and `ext.vnavmesh.isReady` / `ext.vnavmesh.isMoving`.
- `lifestream.pack.json` — `pack.lifestream.executeCommand`, `pack.lifestream.abort`, and `ext.lifestream.isBusy`.
