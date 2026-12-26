using AetherFlow.Core.Extensions;
using AetherFlow.Plugin.Diagnostics;

namespace AetherFlow.Plugin.Extensions;

/// <summary>
/// Background <see cref="PeriodicTimer"/> host for Tier 1 pack <c>stateProviders</c>.
/// Delegates scheduling, &gt;= 250 ms clamping, single-micro-dispatch batching, and
/// 3-error / 5 s circuit-breaker backoff to pure <see cref="PackStatePollScheduler"/>
/// so polling never touches the 20 Hz <c>PublishSnapshot</c> path and tests offline.
/// </summary>
public sealed class ExtensionStatePoller : IDisposable
{
    private const int BaseTickMs = 100;

    private readonly DeclarativePackManager _packManager;
    private readonly PackStatePollScheduler _scheduler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private int _disposed;

    public ExtensionStatePoller(
        DeclarativePackManager packManager,
        IExternalStateStore stateStore,
        IBatchIpcInvoker ipc,
        AetherFlowLog log)
    {
        _packManager = packManager ?? throw new ArgumentNullException(nameof(packManager));
        _scheduler = new PackStatePollScheduler(
            stateStore,
            ipc,
            TimeProvider.System,
            onWarning: msg => log.Warning(msg, "Extensions"));
        _loopTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(BaseTickMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _scheduler.TickAsync(_packManager.ActivePollSpecs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown on plugin unload.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }
        try { _loopTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
