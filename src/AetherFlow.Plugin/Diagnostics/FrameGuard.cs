namespace AetherFlow.Plugin.Diagnostics;

/// <summary>
/// Thin Dalamud plugin adapter wiring <see cref="AetherFlow.Core.Diagnostics.FrameGuard"/>
/// to <see cref="AetherFlowLog"/> for per-frame fail-open execution.
/// </summary>
public sealed class FrameGuard
{
    public static readonly TimeSpan DefaultLogCooldown = AetherFlow.Core.Diagnostics.FrameGuard.DefaultLogCooldown;

    private readonly AetherFlow.Core.Diagnostics.FrameGuard _inner;

    public FrameGuard(AetherFlowLog log, TimeSpan? logCooldown = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        _inner = new AetherFlow.Core.Diagnostics.FrameGuard(
            (ex, message) => log.Error(ex, message, "FrameGuard"),
            logCooldown,
            timeProvider);
    }

    public void Run(string surface, Action action) => _inner.Run(surface, action);

    /// <summary>
    /// State-passing overload for static lambdas in per-frame hooks to avoid closure allocations.
    /// </summary>
    public void Run<TState>(string surface, TState state, Action<TState> action)
        => _inner.Run(surface, state, action);
}
