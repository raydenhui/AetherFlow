using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class BackgroundPeriodicWorkerTests
{
    [Fact]
    public async Task Dispose_WithSlowInFlightTick_ReturnsBoundedlyWithoutDisposingCtsEarly()
    {
        var tickStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTick = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedTokenAccessAfterDispose = false;
        Exception? tickException = null;

        var worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(10),
            async ct =>
            {
                tickStarted.TrySetResult(true);
                await releaseTick.Task;
                // Accessing WaitHandle/IsCancellationRequested after Dispose() times out must never throw ObjectDisposedException.
                observedTokenAccessAfterDispose = ct.IsCancellationRequested;
                ct.ThrowIfCancellationRequested();
            },
            disposeWaitTimeout: TimeSpan.FromMilliseconds(50));

        await tickStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker.Dispose();

        Assert.False(worker.IsLoopCompleted);
        Assert.False(worker.WasCtsDisposed);

        try
        {
            releaseTick.TrySetResult(true);
            await Task.Delay(50);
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
