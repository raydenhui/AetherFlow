namespace AetherFlow.Core.Storage;

/// <summary>
/// Coalesces burst save requests onto a single background pump without overlapping disk writes.
/// <see cref="Dispose"/> blocks until any in-flight save completes, flushes one final pending save
/// if needed, and prevents any new saves from starting after return.
/// </summary>
public sealed class CoalescedAsyncSaver : IDisposable
{
    private readonly Action _saveAction;
    private readonly Action<Exception>? _onError;
    private readonly object _saveLock = new();
    private int _savePending;
    private int _saveRunning;
    private int _disposed;
    private bool _finalFlushDone;

    public CoalescedAsyncSaver(Action saveAction, Action<Exception>? onError = null)
    {
        _saveAction = saveAction ?? throw new ArgumentNullException(nameof(saveAction));
        _onError = onError;
    }

    public void RequestSave()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Interlocked.Exchange(ref _savePending, 1);
        if (Interlocked.CompareExchange(ref _saveRunning, 1, 0) != 0)
            return;

        _ = Task.Run(DrainLoop);
    }

    private void DrainLoop()
    {
        try
        {
            while (true)
            {
                lock (_saveLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    if (Interlocked.Exchange(ref _savePending, 0) == 0)
                        return;

                    InvokeSaveSafe();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _saveRunning, 0);
            if (Volatile.Read(ref _disposed) == 0 &&
                Volatile.Read(ref _savePending) != 0 &&
                Interlocked.CompareExchange(ref _saveRunning, 1, 0) == 0)
            {
                _ = Task.Run(DrainLoop);
            }
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);

        // Wait on _saveLock even for concurrent Dispose() callers so no caller returns
        // while an in-flight save or the single final flush is still executing.
        lock (_saveLock)
        {
            if (!_finalFlushDone)
            {
                _finalFlushDone = true;
                if (Interlocked.Exchange(ref _savePending, 0) != 0)
                    InvokeSaveSafe();
            }
        }
    }

    private void InvokeSaveSafe()
    {
        try
        {
            _saveAction();
        }
        catch (Exception ex)
        {
            try
            {
                _onError?.Invoke(ex);
            }
            catch
            {
                // Keep background save pump and Dispose fail-open even if the error sink throws.
            }
        }
    }
}
