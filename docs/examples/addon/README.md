# Reference Tier 3 Addon Example

This folder holds a minimal standalone Dalamud plugin integrating with AetherFlow over Tier 3 JSON-over-IPC (zero binary reference to `AetherFlow.dll`).

- [manifest.json](manifest.json) — Complete `apiVersion: 1` addon manifest validated in CI by `Tier3AddonManifestValidator.Validate`.
- [SampleAddonPlugin.cs](SampleAddonPlugin.cs) — Reference implementation covering `AetherFlow.OnHostReady`, `RegisterAddon`, `Start` / `Poll` / `Cancel` / `QueryState`, `PushState`, and clean `UnregisterAddon` in `Dispose()`.

See [../../extensions-guide.md](../../extensions-guide.md) for the full wire protocol, limits, and error codes.
