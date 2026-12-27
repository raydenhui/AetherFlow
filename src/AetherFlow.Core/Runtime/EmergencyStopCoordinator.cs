using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public readonly record struct EmergencyStopResult(bool WasRunning, bool DisarmedTriggers);

/// <summary>
/// Unified, non-blocking Emergency Stop coordinator shared by all stop surfaces
/// (in-game HUD sidebar/runner tab, Mini-HUD, Web Studio run.stop, /af stop,
/// Ctrl+Shift+Backspace hotkey, and GM-chat safety stops).
/// Flips the lock-free trigger kill-switch immediately before stopping the runner,
/// then completes trigger disarm persistence, cleanup, and logging asynchronously off-thread.
/// </summary>
public sealed class EmergencyStopCoordinator : IDisposable
{
    private readonly WorkflowRunner _runner;
    private readonly IPluginSettingsStore _settings;
    private readonly ITriggerEngine? _triggerEngine;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly CancellationToken _shutdownToken;
    private int _disposed;

    public EmergencyStopCoordinator(
        WorkflowRunner runner,
        IPluginSettingsStore settings,
        ITriggerEngine? triggerEngine = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _triggerEngine = triggerEngine;
        _shutdownToken = _shutdownCts.Token;
    }

    public EmergencyStopResult Trigger(string reason, bool forceDisarmTriggers = false)
    {
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Emergency Stop triggered" : reason;
        var wasRunning = _runner.LatestSnapshot.Status is RunStatus.Running or RunStatus.Paused;
        var disarmedTriggers = false;

        if (_triggerEngine is not null &&
            (forceDisarmTriggers || _settings.GetSettings().DisarmTriggersOnEmergencyStop))
        {
            disarmedTriggers = _triggerEngine.IsArmed;
            var disarmToken = _triggerEngine.RequestDisarmImmediate();

            if (Volatile.Read(ref _disposed) == 0)
            {
                var ct = _shutdownToken;
                _ = Task.Run(() =>
                {
                    if (ct.IsCancellationRequested)
                        return;

                    try
                    {
                        _triggerEngine.CompleteDisarm(effectiveReason, disarmToken);
                    }
                    catch
                    {
                        // Isolate off-thread disarm persistence/logging errors from Emergency Stop.
                    }
                });
            }
        }

        _runner.Stop(effectiveReason);
        return new EmergencyStopResult(wasRunning, disarmedTriggers);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _shutdownCts.Cancel(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
    }
}
