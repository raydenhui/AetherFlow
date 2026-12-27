using System.Collections.Concurrent;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Pure, testable main-thread micro-dispatcher.
/// Enforces bounded queue capacity, per-frame op and time budgets via TimeProvider,
/// cancellation eviction without burning frame budget, and RunContinuationsAsynchronously
/// so awaited continuations never hijack the game render thread.
/// </summary>
public sealed class MainThreadMicroDispatcher : IDisposable
{
    public const int DefaultMaxQueueCapacity = 256;
    public const int DefaultMaxOpsPerFrame = 2;
    public const double DefaultMaxFrameBudgetMs = 0.5;

    private readonly ConcurrentQueue<IQueuedWorkItem> _queue = new();
    private readonly TimeProvider _time;
    private int _pendingCount;
    private int _disposed;

    public MainThreadMicroDispatcher(
        int maxQueueCapacity = DefaultMaxQueueCapacity,
        TimeProvider? time = null)
    {
        if (maxQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxQueueCapacity), "MaxQueueCapacity must be greater than 0.");

        MaxQueueCapacity = maxQueueCapacity;
        _time = time ?? TimeProvider.System;
    }

    public int MaxQueueCapacity { get; }

    public int PendingCount => Math.Max(0, Volatile.Read(ref _pendingCount));

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Task<T> DispatchAsync<T>(Func<T> mainThreadFunc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mainThreadFunc);

        if (IsDisposed)
            return Task.FromCanceled<T>(ct.IsCancellationRequested ? ct : new CancellationToken(canceled: true));

        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        if (!TryReserveCapacity())
            throw new InvalidOperationException($"Main-thread micro-dispatch queue exceeded capacity ({MaxQueueCapacity}).");

        var item = new QueuedWorkItem<T>(mainThreadFunc, ct);
        _queue.Enqueue(item);

        // Guard against a Dispose() race right after enqueue so queued waiters never hang.
        if (IsDisposed)
            DrainCancelAll();

        return item.Task;
    }

    public Task DispatchAsync(Action mainThreadAction, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mainThreadAction);
        return DispatchAsync(() =>
        {
            mainThreadAction();
            return true;
        }, ct);
    }

    /// <summary>
    /// Drains up to <paramref name="maxOps"/> live operations or until <paramref name="maxBudgetMs"/> elapses.
    /// Already-cancelled operations are evicted without invoking their delegate or consuming op budget.
    /// Returns the number of live operations actually executed.
    /// </summary>
    public int Drain(int maxOps = DefaultMaxOpsPerFrame, double maxBudgetMs = DefaultMaxFrameBudgetMs)
    {
        if (maxOps <= 0 || _queue.IsEmpty || IsDisposed)
            return 0;

        var startTs = _time.GetTimestamp();
        var executed = 0;
        var evicted = 0;

        while (executed < maxOps && _queue.TryDequeue(out var item))
        {
            Interlocked.Decrement(ref _pendingCount);

            if (!item.TryExecute())
            {
                if ((++evicted & 15) == 0 && _time.GetElapsedTime(startTs).TotalMilliseconds >= maxBudgetMs)
                    break;
                continue;
            }

            executed++;

            if (_time.GetElapsedTime(startTs).TotalMilliseconds >= maxBudgetMs)
                break;
        }

        return executed;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DrainCancelAll();
    }

    private bool TryReserveCapacity()
    {
        while (true)
        {
            var current = Volatile.Read(ref _pendingCount);
            if (current >= MaxQueueCapacity)
                return false;

            if (Interlocked.CompareExchange(ref _pendingCount, current + 1, current) == current)
                return true;
        }
    }

    private void DrainCancelAll()
    {
        while (_queue.TryDequeue(out var item))
        {
            Interlocked.Decrement(ref _pendingCount);
            item.CancelForDispose();
        }
    }

    private interface IQueuedWorkItem
    {
        bool TryExecute();
        void CancelForDispose();
    }

    private sealed class QueuedWorkItem<T> : IQueuedWorkItem
    {
        private const int StatePending = 0;
        private const int StateClaimed = 1;
        private const int StateCancelled = 2;

        private readonly Func<T> _func;
        private readonly CancellationToken _ct;
        private readonly TaskCompletionSource<T> _tcs;
        private readonly CancellationTokenRegistration _registration;
        private int _state;

        public QueuedWorkItem(Func<T> func, CancellationToken ct)
        {
            _func = func;
            _ct = ct;
            _tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _registration = ct.CanBeCanceled
                ? ct.Register(static state => ((QueuedWorkItem<T>)state!).CancelFromToken(), this)
                : default;
        }

        public Task<T> Task => _tcs.Task;

        public bool TryExecute()
        {
            if (_ct.IsCancellationRequested)
            {
                CancelFromToken();
                UnregisterCallback();
                return false;
            }

            if (Interlocked.CompareExchange(ref _state, StateClaimed, StatePending) != StatePending)
            {
                UnregisterCallback();
                return false;
            }

            try
            {
                var result = _func();
                _tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                UnregisterCallback();
            }

            return true;
        }

        public void CancelForDispose()
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) == StatePending)
                _tcs.TrySetCanceled();
            UnregisterCallback();
        }

        private void CancelFromToken()
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) == StatePending)
                _tcs.TrySetCanceled(_ct);
        }

        private void UnregisterCallback() => _registration.Unregister();
    }
}
