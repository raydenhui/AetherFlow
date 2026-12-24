using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class MainThreadIsolationContractTests
{
    [Fact]
    public async Task DispatchAsync_ContinuationsNeverExecuteOnFakeMainThread()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 256);
        using var drainTrigger = new ManualResetEventSlim(false);
        using var drainDone = new ManualResetEventSlim(false);
        using var stopCts = new CancellationTokenSource();

        var mainThreadId = -1;
        using var mainThreadReady = new ManualResetEventSlim(false);

        var fakeMainThread = new Thread(() =>
        {
            mainThreadId = Environment.CurrentManagedThreadId;
            mainThreadReady.Set();

            while (!stopCts.IsCancellationRequested)
            {
                try
                {
                    drainTrigger.Wait(stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                drainTrigger.Reset();
                dispatcher.Drain(maxOps: 10, maxBudgetMs: 100.0);
                drainDone.Set();
            }
        })
        {
            IsBackground = true,
            Name = "FakeFFXIVMainThread"
        };

        fakeMainThread.Start();
        Assert.True(mainThreadReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(mainThreadId > 0);

        try
        {
            // Run 100 dispatches where the await continuation is guaranteed to be attached
            // BEFORE Drain() runs on the fake main thread. If TaskCreationOptions.RunContinuationsAsynchronously
            // were removed, TrySetResult would inline the continuation directly on fakeMainThread and fail immediately.
            for (var i = 0; i < 100; i++)
            {
                var capturedDelegateThread = -1;
                var pending = dispatcher.DispatchAsync(() =>
                {
                    capturedDelegateThread = Environment.CurrentManagedThreadId;
                    return i;
                });

                // Attach async/await continuation synchronously before waking the fake main thread.
                var continuationThreadTask = AwaitAndCaptureContinuationThreadAsync(pending);

                drainDone.Reset();
                drainTrigger.Set();
                Assert.True(drainDone.Wait(TimeSpan.FromSeconds(5)));

                var (value, continuationThreadId) = await continuationThreadTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(i, value);
                Assert.Equal(mainThreadId, capturedDelegateThread);
                Assert.NotEqual(mainThreadId, continuationThreadId);
            }
        }
        finally
        {
            stopCts.Cancel();
            fakeMainThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<(int Value, int ContinuationThreadId)> AwaitAndCaptureContinuationThreadAsync(Task<int> task)
    {
        var value = await task.ConfigureAwait(false);
        return (value, Environment.CurrentManagedThreadId);
    }
}
