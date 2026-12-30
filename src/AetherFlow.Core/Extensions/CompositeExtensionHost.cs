namespace AetherFlow.Core.Extensions;

/// <summary>
/// Unified <see cref="IExtensionHost"/> merging Tier 1 declarative JSON/IPC packs
/// and Tier 3 standalone Dalamud IPC addons for <c>LocalWebBridge</c> RPCs and ImGui Settings.
/// </summary>
public sealed class CompositeExtensionHost : IExtensionHost, IDisposable
{
    private readonly DeclarativePackManager _packs;
    private readonly Tier3AddonManager _addons;
    private bool _disposed;

    public CompositeExtensionHost(DeclarativePackManager packs, Tier3AddonManager addons)
    {
        _packs = packs ?? throw new ArgumentNullException(nameof(packs));
        _addons = addons ?? throw new ArgumentNullException(nameof(addons));
        _packs.ExtensionsChanged += OnChildChanged;
        _addons.AddonsChanged += OnChildChanged;
    }

    public string PacksDirectory => _packs.PacksDirectory;

    public event Action? ExtensionsChanged;

    public IReadOnlyList<ExtensionSummary> ListExtensions()
    {
        var packList = _packs.ListExtensions();
        var addonList = _addons.ListAddons();

        if (addonList.Count == 0)
            return packList;
        if (packList.Count == 0)
            return addonList;

        var combined = new ExtensionSummary[packList.Count + addonList.Count];
        for (var i = 0; i < packList.Count; i++)
            combined[i] = packList[i];
        for (var i = 0; i < addonList.Count; i++)
            combined[packList.Count + i] = addonList[i];
        return combined;
    }

    public IReadOnlyList<ExtensionSummary> ReloadPacks()
    {
        _packs.ReloadPacks();
        return ListExtensions();
    }

    public IReadOnlyList<SamplePackInfo> ListSamplePacks() => _packs.ListSamplePacks();

    public PackInstallResult InstallSamplePack(string packId, bool overwrite = false)
    {
        var result = _packs.InstallSamplePack(packId, overwrite);
        return result with { Extensions = ListExtensions() };
    }

    public PackInstallResult ImportPackJson(string rawJson, bool overwrite = false)
    {
        var result = _packs.ImportPackJson(rawJson, overwrite);
        return result with { Extensions = ListExtensions() };
    }

    private void OnChildChanged()
    {
        var handlers = ExtensionsChanged;
        if (handlers is null)
            return;

        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { /* Isolate listener errors from extension updates. */ }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _packs.ExtensionsChanged -= OnChildChanged;
        _addons.AddonsChanged -= OnChildChanged;
    }
}
