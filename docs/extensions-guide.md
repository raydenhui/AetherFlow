# AetherFlow Extensions Developer Guide

AetherFlow supports third-party automation nodes and live state providers without loading raw `.dll` files via nested `AssemblyLoadContext`.

- **Tier 1 (Declarative JSON / IPC Packs):** Wrap existing Dalamud plugin IPC CallGates with a `*.pack.json` manifest. No C# build needed.
- **Tier 3 (Standalone Dalamud Addons):** Ship a normal Dalamud plugin with zero binary reference to `AetherFlow.dll` that registers nodes and state over JSON-over-IPC.

For ready-to-copy samples, see [examples/packs/](examples/packs/) and [examples/addon/](examples/addon/).

---

## Tier 1: Declarative JSON / IPC Packs (`packSchemaVersion: 1`)

Place `*.pack.json` files inside `<PluginConfigDir>/packs/`, click **Install** on a curated sample pack, or click **Import .pack.json** inside Settings -> **Extensions & Packs** (Web Studio or `/af`).

### Top-Level Manifest Schema

| Field | Type | Required | Rules |
| :--- | :--- | :--- | :--- |
| `packSchemaVersion` | `int` | Yes | Must be `1`. |
| `packId` | `string` | Yes | `1–48` lowercase letters, digits, `-`, or `_`. |
| `name` | `string` | Yes | Non-empty display name. |
| `version` | `string` | No | Defaults to `"1.0.0"`. |
| `requiredPlugin` | `string` | No | Dalamud `InternalName` checked before invoking IPC. |
| `category` | `string` | No | Default palette category for pack nodes. |
| `accentColor` | `string` | No | 6-digit hex color like `#06b6d4`. |
| `nodes` | `array` | Yes* | Up to `100` nodes. At least one node or `stateProviders` entry is required. |
| `stateProviders` | `array` | Yes* | Optional polled namespaces exposed as `ext.<namespace>.<field>`. |

Node `typeId` values must start with `pack.<packId>.`. Reserved prefixes `core.*` and `game.*` are rejected.

### Parameter Field Types & `visibleWhen`

Supported `fieldType` values match `ParameterFieldType`: `String`, `Int`, `Float`, `Bool`, `Select` (requires non-empty `options`), `TextArea`, `NpcPicker`, `ItemPicker`, `LevePicker`.

Use `visibleWhen: { "paramKey": "<key>", "values": ["<v1>", ...] }` to hide dependent parameters until a controller matches. `PackManifestValidator` verifies that `paramKey` exists on the same node and `values` is non-empty.

### Supported CLR Wire Types (14)

| Wire Type | CLR Type | Workflow JSON Representation |
| :--- | :--- | :--- |
| `void` | (action) | `null` (returnType only) |
| `bool` | `bool` | `true` / `false` |
| `byte` | `byte` | integer (`0..255`, clamped) |
| `ushort` | `ushort` | integer (`0..65535`, clamped) |
| `int` | `int` | integer |
| `uint` | `uint` | non-negative integer |
| `long` | `long` | 64-bit integer |
| `float` | `float` | number |
| `double` | `double` | number |
| `string` | `string` | string |
| `vec3` | `System.Numerics.Vector3` | `{ "x": 1.0, "y": 2.0, "z": 3.0 }` |
| `vec3?` | `Vector3?` | `null` or `{ "x": 1.0, "y": 2.0, "z": 3.0 }` |
| `vec3[]` | `List<Vector3>` | `[{ "x": 1.0, "y": 2.0, "z": 3.0 }, ...]` |
| `json` | `string` | parsed JSON value (falls back to string) |

Non-finite float components (`NaN`, `Infinity`) sanitize to `0`.

### Argument Binding Rules (`ipc.args` and `ipc.poll.args`)

Each call supports up to `8` arguments. `PackManifestValidator` enforces:

1. Every argument must declare a valid non-`void` `clrType`.
2. Empty bindings are rejected:
   - Non-`vec3` arguments must specify at least one of `param` or `const`.
   - `vec3` and `vec3?` arguments must specify at least one of `param`, `const`, or axis fields (`x`, `y`, `z`).
3. Every `param` name must match a declared key in `node.parameters`.
4. Every `$<paramName>` reference inside `vec3` / `vec3?` `x`, `y`, or `z` must match a declared parameter (bare `"$"` is rejected).
5. When `ipc.poll.whenParamTrue` is set, it must match a declared parameter.

### Execution Modes

- `mode: "call"` — Invokes `ipc.gate` once and stores the result under `ipc.outputKey` (default `"result"`).
- `mode: "startAndPoll"` — Invokes `ipc.gate`, optionally checks `ipc.poll.whenParamTrue`, then polls `ipc.poll.gate` every `intervalMs` (clamped `50..5000 ms`) until the value matches `untilEquals`.
- `cancelGate` — Best-effort cleanup invoked on timeout, user abort, or Emergency Stop (1 s timeout).
- `mainThread` — Defaults to `true` (dispatched through `MainThreadMicroDispatcher` with `RunContinuationsAsynchronously`).
- **Delegate cache invalidation:** Reloading packs clears `DalamudDynamicIpcInvoker`'s compiled delegate cache so changed IPC signatures recompile cleanly.

### State Providers (`stateProviders[]`)

Each provider declares a unique `namespace` (`<= 64` fields). All fields of one provider batch into a single `MainThreadMicroDispatcher` op per `pollIntervalMs` (minimum `250 ms`), skip when `requiredPlugin` is unloaded, and trip a 5 s backoff after 3 consecutive errors.

### Embedded Sample Packs & Import Limits

- Curated `vnavmesh` and `lifestream` packs are embedded in `AetherFlow.Core` (`SamplePackCatalog`) for offline 1-click install.
- Custom `.pack.json` imports enforce a `1 MiB` UTF-8 size cap, validate strictly before writing, use atomic temp-file replacement, and reject existing files unless `overwrite: true`.

### Tier 1 Error Codes

| Code | Meaning |
| :--- | :--- |
| `IPC_NOT_READY` | `requiredPlugin` is unloaded or the target CallGate is unavailable. |
| `IPC_ARG_ERROR` | Failed to resolve expression or parameter bindings for an argument. |
| `IPC_TYPE_ERROR` | Unsupported wire type, arity (`> 8`), or mismatched subscriber signature. |
| `IPC_ERROR` | The target Dalamud IPC handler threw an `IpcError`. |

---

## Tier 3: Standalone Dalamud Addon Plugins (JSON-over-IPC)

Tier 3 addons are normal Dalamud plugins that register `ext.<addonId>.<node>` nodes and optional `ext.<namespace>.<field>` live state via IPC strings.

### Lifecycle Sequence

```mermaid
sequenceDiagram
    participant Addon as Standalone Addon Plugin
    participant Host as AetherFlow (AddonIpcHost)
    participant Engine as WorkflowRunner

    Host->>Addon: AetherFlow.OnHostReady(1)
    Addon->>Host: AetherFlow.ApiVersion() -> 1
    Addon->>Host: AetherFlow.RegisterAddon(manifestJson)
    Host-->>Addon: {"ok":true}
    Addon->>Host: AetherFlow.PushState(addonId, stateJson)
    Engine->>Addon: {ipcPrefix}.Start(execId, requestJson)
    Addon-->>Engine: {"status":"running"}
    loop Every pollIntervalMs (50..5000 ms)
        Engine->>Addon: {ipcPrefix}.Poll(execId)
        Addon-->>Engine: {"status":"completed","nextPort":"exec.out","outputs":{...}}
    end
    Note over Engine,Addon: On timeout/abort/Emergency Stop: {ipcPrefix}.Cancel(execId)
    Addon->>Host: AetherFlow.UnregisterAddon(addonId)
```

### Host CallGates (`AetherFlow.*`)

| Gate | Signature | Notes |
| :--- | :--- | :--- |
| `AetherFlow.ApiVersion` | `Func<int>` | Returns `1`. |
| `AetherFlow.RegisterAddon` | `Func<string, string>` | Accepts `Tier3AddonManifest` JSON; returns `{"ok":true}` or `{"ok":false,"error":"..."}`. |
| `AetherFlow.UnregisterAddon` | `Func<string, bool>` | Removes nodes and state namespace cleanly. |
| `AetherFlow.PushState` | `Func<string, string, bool>` | Pushes JSON state object for `addonId` (`64 KiB` UTF-8 cap). |
| `AetherFlow.OnHostReady` | `Action<int>` message | Broadcast after initial Tier 1 pack scan completes so already-loaded addons re-register. |

### Addon CallGates (`{ipcPrefix}.*`)

| Gate | Signature | Notes |
| :--- | :--- | :--- |
| `{ipcPrefix}.Start` | `Func<string, string, string>` | `(execId, requestJson)` -> envelope JSON. |
| `{ipcPrefix}.Poll` | `Func<string, string>` | `(execId)` -> envelope JSON. |
| `{ipcPrefix}.Cancel` | `Action<string>` | `(execId)` best-effort abort on timeout/stop. |
| `{ipcPrefix}.QueryState` | `Func<string>` | Optional pull fallback (`>= 500 ms` interval, `queryStateMainThread` defaults to `false`). |

Execution runs **off-thread by default** (`mainThread: false`). Set `mainThread: true` on a node only when game-thread memory access is required.

### Wire Envelopes

`Start` request (`Tier3AddonExecuteRequest`):

```json
{
  "execId": "0195...",
  "nodeTypeId": "ext.sample_companion.echo",
  "nodeId": "node_2",
  "parameters": { "message": "hello", "mode": "upper" },
  "variables": {}
}
```

`variables` is `{}` unless the node opts into `includeVariables: true`.

`Start` / `Poll` response (`Tier3AddonExecuteEnvelope`):

```json
{
  "status": "running | completed | faulted",
  "nextPort": "exec.out",
  "outputs": { "text": "HELLO", "length": 5 },
  "errorCode": "OPTIONAL_CODE",
  "errorMessage": "Optional error text"
}
```

### Limits & Fault Isolation

- `apiVersion`: `1..CurrentApiVersion` (default `1`).
- `nodes`: up to `100` per addon; `typeId` must start with `ext.<addonId>.`.
- `stateNamespace`: up to `64` fields; duplicate namespaces across packs and addons are rejected.
- `manifestJson`: max `512 KiB` UTF-8.
- `PushState` payload: max `64 KiB` UTF-8.
- `Start` / `Poll` response: max `256 KiB` UTF-8 and max `64` output keys.
- A 2 s background watchdog unregisters crashed or unloaded addons automatically while preserving saved workflow nodes as Ghost Nodes.

### Tier 3 Error Codes

| Code | Meaning |
| :--- | :--- |
| `ADDON_PROTOCOL_ERROR` | Malformed envelope JSON, oversized response (`> 256 KiB`), `> 64` output keys, or invalid `status`. |
| `IPC_NOT_READY` | Addon plugin is unloaded or CallGate is missing (triggers auto-unregister). |
| `IPC_ERROR` | Addon threw an `IpcError`. |
| Custom `errorCode` | Returned directly when the addon responds with `status: "faulted"`. |

See [examples/addon/SampleAddonPlugin.cs](examples/addon/SampleAddonPlugin.cs) and [examples/addon/manifest.json](examples/addon/manifest.json) for a working template.
