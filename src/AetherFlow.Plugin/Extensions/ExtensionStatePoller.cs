using AetherFlow.Core.Extensions;
using AetherFlow.Core.Runtime;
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
    private readonly BackgroundPeriodicWorker _worker;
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
        _worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(BaseTickMs),
            ct => _scheduler.TickAsync(_packManager.ActivePollSpecs, ct));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _worker.Dispose();
    }
}
