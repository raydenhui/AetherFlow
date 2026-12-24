using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class MainThreadMicroDispatcherTests
{
    [Fact]
    public async Task EnforcesMaxOpsPerFrameAndLeavesRemainderForNextFrame()
    {
        var clock = new ManualTimeProvider();
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 16, time: clock);

        var t1 = dispatcher.DispatchAsync(() => 1);
        var t2 = dispatcher.DispatchAsync(() => 2);
        var t3 = dispatcher.DispatchAsync(() => 3);
        var t4 = dispatcher.DispatchAsync(() => 4);

        Assert.Equal(4, dispatcher.PendingCount);

        // Default maxOps = 2
        Assert.Equal(2, dispatcher.Drain());
        Assert.Equal(2, dispatcher.PendingCount);
        Assert.Equal(1, await t1);
        Assert.Equal(2, await t2);
        Assert.False(t3.IsCompleted);
        Assert.False(t4.IsCompleted);

        Assert.Equal(2, dispatcher.Drain());
        Assert.Equal(0, dispatcher.PendingCount);
        Assert.Equal(3, await t3);
        Assert.Equal(4, await t4);
        Assert.Equal(0, dispatcher.Drain());
    }

    [Fact]
    public async Task EnforcesFrameTimeBudgetViaTimeProvider()
    {
        var clock = new ManualTimeProvider();
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 16, time: clock);

        var t1 = dispatcher.DispatchAsync(() =>
        {
            clock.AdvanceMilliseconds(0.6); // Exceeds 0.5ms default frame budget
            return "slow";
        });
        var t2 = dispatcher.DispatchAsync(() => "deferred");

        var executed = dispatcher.Drain(maxOps: 5, maxBudgetMs: 0.5);
        Assert.Equal(1, executed);
        Assert.Equal("slow", await t1);
        Assert.False(t2.IsCompleted);

        // Next frame drains the deferred op
        Assert.Equal(1, dispatcher.Drain(maxOps: 5, maxBudgetMs: 0.5));
        Assert.Equal("deferred", await t2);
    }

    [Fact]
    public async Task SkipsPreCancelledAndMidQueueCancelledOpsWithoutBurningOpBudget()
    {
        var clock = new ManualTimeProvider();
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 16, time: clock);

        using var preCanceledCts = new CancellationTokenSource();
        preCanceledCts.Cancel();
        var preCanceledTask = dispatcher.DispatchAsync(() => 99, preCanceledCts.Token);
        Assert.True(preCanceledTask.IsCanceled);
        Assert.Equal(0, dispatcher.PendingCount);

        var invoked = 0;
        using var midCts1 = new CancellationTokenSource();
        using var midCts2 = new CancellationTokenSource();
        var c1 = dispatcher.DispatchAsync(() => { invoked++; return 1; }, midCts1.Token);
        var c2 = dispatcher.DispatchAsync(() => { invoked++; return 2; }, midCts2.Token);
        var live1 = dispatcher.DispatchAsync(() => { invoked++; return 3; });
        var live2 = dispatcher.DispatchAsync(() => { invoked++; return 4; });

        midCts1.Cancel();
        midCts2.Cancel();

        // Drain with maxOps = 2 must skip the 2 cancelled items AND still run both live items
        var executed = dispatcher.Drain(maxOps: 2, maxBudgetMs: 5.0);
        Assert.Equal(2, executed);
        Assert.Equal(2, invoked);
        Assert.True(c1.IsCanceled);
        Assert.True(c2.IsCanceled);
        Assert.Equal(3, await live1);
        Assert.Equal(4, await live2);
    }

    [Fact]
    public async Task EnforcesBoundedQueueCapacityAndRestoresCapacityOnDrain()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 2);

        var t1 = dispatcher.DispatchAsync(() => 1);
        var t2 = dispatcher.DispatchAsync(() => 2);

        Assert.Throws<InvalidOperationException>(() => { _ = dispatcher.DispatchAsync(() => 3); });
        Assert.Equal(2, dispatcher.PendingCount);

        Assert.Equal(1, dispatcher.Drain(maxOps: 1));
        Assert.Equal(1, await t1);

        var t3 = dispatcher.DispatchAsync(() => 3);
        Assert.Equal(2, dispatcher.Drain(maxOps: 2));
        Assert.Equal(2, await t2);
        Assert.Equal(3, await t3);
    }

    [Fact]
    public async Task IsolatesDelegateExceptionsWithoutAbortingRemainingFrameBudget()
    {
        var clock = new ManualTimeProvider();
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 8, time: clock);

        var failing = dispatcher.DispatchAsync<int>(() => throw new InvalidOperationException("boom"));
        var succeeding = dispatcher.DispatchAsync(() => 42);

        var executed = dispatcher.Drain(maxOps: 2, maxBudgetMs: 5.0);
        Assert.Equal(2, executed);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.Equal("boom", ex.Message);
        Assert.Equal(42, await succeeding);
    }

    [Fact]
    public async Task DisposeCancelsAllQueuedOpsAndRejectsFutureDispatches()
    {
        var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 8);
        using var cts = new CancellationTokenSource();

        var ran = false;
        var t1 = dispatcher.DispatchAsync(() => { ran = true; return 1; }, cts.Token);
        var t2 = dispatcher.DispatchAsync(() => { ran = true; });

        dispatcher.Dispose();
        dispatcher.Dispose(); // Idempotent

        Assert.True(dispatcher.IsDisposed);
        Assert.Equal(0, dispatcher.PendingCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);
        Assert.False(ran);

        var afterDispose = dispatcher.DispatchAsync(() => 99);
        Assert.True(afterDispose.IsCanceled);
        Assert.Equal(0, dispatcher.Drain());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RejectsNonPositiveQueueCapacity(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MainThreadMicroDispatcher(capacity));
    }
}
