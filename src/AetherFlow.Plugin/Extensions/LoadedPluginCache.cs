namespace AetherFlow.Plugin.Extensions;

/// <summary>
/// Shared 1-second TTL cache of loaded Dalamud plugin internal names used by both
/// <see cref="DalamudDynamicIpcInvoker"/> and <see cref="AddonIpcHost"/>.
/// </summary>
internal sealed class LoadedPluginCache
{
    private static readonly long PluginCacheTtlTicks = Stopwatch.Frequency;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly object _lock = new();
    private HashSet<string> _loadedPluginNames = new(StringComparer.OrdinalIgnoreCase);
    private long _expiresAt;

    public LoadedPluginCache(IDalamudPluginInterface pluginInterface)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
    }

    public void Invalidate()
        => Volatile.Write(ref _expiresAt, 0);

    public bool IsPluginLoaded(string pluginInternalName)
    {
        if (string.IsNullOrWhiteSpace(pluginInternalName))
            return true;

        var now = Stopwatch.GetTimestamp();
        var loaded = Volatile.Read(ref _loadedPluginNames);
        if (now >= Volatile.Read(ref _expiresAt))
            loaded = Refresh(now);

        return loaded.Contains(pluginInternalName.Trim());
    }

    private HashSet<string> Refresh(long now)
    {
        lock (_lock)
        {
            if (now < Volatile.Read(ref _expiresAt))
                return Volatile.Read(ref _loadedPluginNames);

            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in _pluginInterface.InstalledPlugins)
                {
                    if (p.IsLoaded && !string.IsNullOrWhiteSpace(p.InternalName))
                        next.Add(p.InternalName.Trim());
                }
            }
            catch
            {
                // Treat query errors conservatively as empty loaded set.
            }

            Volatile.Write(ref _loadedPluginNames, next);
            Volatile.Write(ref _expiresAt, now + PluginCacheTtlTicks);
            return next;
        }
    }
}
