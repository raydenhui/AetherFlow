namespace AetherFlow.Core.Runtime;

/// <summary>
/// Bounded periodic background worker that only disposes its <see cref="CancellationTokenSource"/>
/// once the loop task has exited, preventing <see cref="ObjectDisposedException"/> when shutdown
/// waits time out while a tick is still in flight.
/// </summary>
public sealed class BackgroundPeriodicWorker : IDisposable
{
    public static readonly TimeSpan DefaultDisposeWaitTimeout = TimeSpan.FromMilliseconds(250);

    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _period;
    private readonly Func<CancellationToken, Task> _onTick;
    private readonly TimeProvider _time;
    private readonly TimeSpan _disposeWaitTimeout;
    private readonly Task _loopTask;
    private int _disposed;
    private int _ctsDisposed;

    public BackgroundPeriodicWorker(
        TimeSpan period,
        Func<CancellationToken, Task> onTick,
        TimeProvider? time = null,
        TimeSpan? disposeWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(onTick);
        _period = period;
        _onTick = onTick;
        _time = time ?? TimeProvider.System;
        _disposeWaitTimeout = disposeWaitTimeout ?? DefaultDisposeWaitTimeout;
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public CancellationToken Token => _cts.Token;

    public bool IsLoopCompleted => _loopTask.IsCompleted;

    public bool WasCtsDisposed => Volatile.Read(ref _ctsDisposed) != 0;

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_period, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _onTick(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _loopTask.Wait(_disposeWaitTimeout); } catch { }

        // Only dispose _cts once the background loop has completed so an in-flight tick never hits ObjectDisposedException.
        if (_loopTask.IsCompleted)
        {
            try
            {
                _cts.Dispose();
                Volatile.Write(ref _ctsDisposed, 1);
            }
            catch (ObjectDisposedException) { }
        }
    }
}
