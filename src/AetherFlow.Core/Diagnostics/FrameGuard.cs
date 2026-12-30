using System.Collections.Concurrent;

namespace AetherFlow.Core.Diagnostics;

/// <summary>
/// Fail-open execution boundary for per-frame callbacks (Framework.Update and UiBuilder.Draw).
/// Prevents unhandled exceptions from unwinding into the host loop and rate-limits error reporting
/// per surface so a recurring failure never spams logs every frame.
/// </summary>
public sealed class FrameGuard
{
    public static readonly TimeSpan DefaultLogCooldown = TimeSpan.FromSeconds(5);

    private readonly Action<Exception, string>? _onError;
    private readonly TimeSpan _logCooldown;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SurfaceErrorState> _surfaces = new(StringComparer.Ordinal);

    public FrameGuard(
        Action<Exception, string>? onError = null,
        TimeSpan? logCooldown = null,
        TimeProvider? timeProvider = null)
    {
        _onError = onError;
        var cooldown = logCooldown ?? DefaultLogCooldown;
        _logCooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
        _timeProvider = timeProvider ?? TimeProvider.System;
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
        if (_onError is null)
            return;

        var surfaceKey = string.IsNullOrWhiteSpace(surface) ? "Unknown" : surface;
        var state = _surfaces.GetOrAdd(surfaceKey, static _ => new SurfaceErrorState());
        var shouldLog = false;
        long suppressedBeforeThis = 0;

        lock (state.Gate)
        {
            var now = _timeProvider.GetTimestamp();
            if (!state.HasLogged ||
                _logCooldown == TimeSpan.Zero ||
                _timeProvider.GetElapsedTime(state.LastLoggedTimestamp, now) >= _logCooldown)
            {
                state.HasLogged = true;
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

        var message = $"Unhandled exception in {surfaceKey}; frame skipped fail-open.{suffix}";

        try
        {
            _onError(ex, message);
        }
        catch
        {
            // Keep the execution boundary fail-open even if the error sink throws.
        }
    }

    private sealed class SurfaceErrorState
    {
        public readonly object Gate = new();
        public bool HasLogged;
        public long LastLoggedTimestamp;
        public long SuppressedCount;
    }
}
