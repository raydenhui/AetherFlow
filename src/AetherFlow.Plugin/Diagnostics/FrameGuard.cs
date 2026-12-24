namespace AetherFlow.Plugin.Diagnostics;

/// <summary>
/// Fail-open execution boundary for per-frame Dalamud callbacks (Framework.Update and UiBuilder.Draw).
/// Prevents unhandled plugin exceptions from unwinding into the game client and rate-limits error
/// logging per surface so a recurring failure never spams /xllog every frame.
/// </summary>
public sealed class FrameGuard
{
    public static readonly TimeSpan DefaultLogCooldown = TimeSpan.FromSeconds(5);

    private readonly AetherFlowLog _log;
    private readonly TimeSpan _logCooldown;
    private readonly ConcurrentDictionary<string, SurfaceErrorState> _surfaces = new(StringComparer.Ordinal);

    public FrameGuard(AetherFlowLog log, TimeSpan? logCooldown = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _logCooldown = logCooldown ?? DefaultLogCooldown;
    }

    public void Run(string surface, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            RecordFailure(surface, ex);
        }
    }

    /// <summary>
    /// State-passing overload for static lambdas in per-frame hooks to avoid closure allocations.
    /// </summary>
    public void Run<TState>(string surface, TState state, Action<TState> action)
    {
        try
        {
            action(state);
        }
        catch (Exception ex)
        {
            RecordFailure(surface, ex);
        }
    }

    private void RecordFailure(string surface, Exception ex)
    {
        var state = _surfaces.GetOrAdd(surface, static _ => new SurfaceErrorState());
        var now = Stopwatch.GetTimestamp();
        var shouldLog = false;
        long suppressedBeforeThis = 0;

        lock (state.Gate)
        {
            if (state.LastLoggedTimestamp == 0 ||
                Stopwatch.GetElapsedTime(state.LastLoggedTimestamp, now) >= _logCooldown)
            {
                state.LastLoggedTimestamp = now;
                suppressedBeforeThis = state.SuppressedCount;
                state.SuppressedCount = 0;
                shouldLog = true;
            }
            else
            {
                state.SuppressedCount++;
            }
        }

        if (!shouldLog)
            return;

        var suffix = suppressedBeforeThis > 0
            ? $" ({suppressedBeforeThis} repeated error(s) suppressed since last report)"
            : string.Empty;

        _log.Error(ex, $"Unhandled exception in {surface}; frame skipped fail-open.{suffix}", "FrameGuard");
    }

    private sealed class SurfaceErrorState
    {
        public readonly object Gate = new();
        public long LastLoggedTimestamp;
        public long SuppressedCount;
    }
}
