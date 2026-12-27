namespace AetherFlow.Core.Storage;

/// <summary>
/// Coalesces burst save requests onto a single background pump without overlapping disk writes.
/// <see cref="Dispose"/> blocks until any in-flight save completes, flushes one final pending save
/// if needed, and prevents any new saves from starting after return.
/// </summary>
public sealed class CoalescedAsyncSaver : IDisposable
{
    private readonly Action _saveAction;
    private readonly object _saveLock = new();
    private int _savePending;
    private int _saveRunning;
    private int _disposed;

    public CoalescedAsyncSaver(Action saveAction)
    {
        _saveAction = saveAction ?? throw new ArgumentNullException(nameof(saveAction));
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

                    try
                    {
                        _saveAction();
                    }
                    catch
                    {
                        // Never crash the background save pump on transient filesystem errors.
                    }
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Acquiring _saveLock waits for any in-flight DrainLoop save to finish before flushing.
        lock (_saveLock)
        {
            if (Interlocked.Exchange(ref _savePending, 0) != 0)
            {
                try
                {
                    _saveAction();
                }
                catch
                {
                    // Best-effort final flush on unload.
                }
            }
        }
    }
}
