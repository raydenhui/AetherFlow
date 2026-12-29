using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class BackgroundPeriodicWorkerTests
{
    [Fact]
    public async Task Dispose_WithSlowInFlightTick_ReturnsBoundedlyWithoutDisposingCtsEarly()
    {
        var tickStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTick = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tickObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? tickException = null;

        var worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(10),
            async ct =>
            {
                tickStarted.TrySetResult(true);
                await releaseTick.Task;
                try
                {
                    // Accessing WaitHandle/IsCancellationRequested after Dispose() times out must never throw ObjectDisposedException.
                    var cancelled = ct.IsCancellationRequested;
                    tickObserved.TrySetResult(cancelled);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    tickObserved.TrySetException(ex);
                    throw;
                }
                ct.ThrowIfCancellationRequested();
            },
            disposeWaitTimeout: TimeSpan.FromMilliseconds(50));

        await tickStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker.Dispose();

        Assert.False(worker.IsLoopCompleted);
        Assert.False(worker.WasCtsDisposed);

        var observedTokenAccessAfterDispose = false;
        try
        {
            releaseTick.TrySetResult(true);
            observedTokenAccessAfterDispose = await tickObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            tickException = ex;
        }

        Assert.Null(tickException);
        Assert.True(observedTokenAccessAfterDispose);
    }

    [Fact]
    public async Task Dispose_WithFastTick_CompletesAndDisposesCts()
    {
        var ticked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(10),
            _ =>
            {
                ticked.TrySetResult(true);
                return Task.CompletedTask;
            });

        await ticked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker.Dispose();

        Assert.True(worker.IsLoopCompleted);
        Assert.True(worker.WasCtsDisposed);
    }
}
