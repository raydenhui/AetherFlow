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
        var clock = new ManualTimeProvider();
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 2, time: clock);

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
        var clock = new ManualTimeProvider();
        var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 8, time: clock);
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

    [Fact]
    public async Task Drain_RespectsMaxBudgetMsDuringBulkCancellationEviction()
    {
        // Advances 0.3 ms on each GetTimestamp() read after the initial start timestamp.
        // At 16 evictions -> 0.3 ms (< 0.5 ms); at 32 evictions -> 0.6 ms (>= 0.5 ms -> break).
        var clock = new SteppingTimestampTimeProvider(stepMs: 0.3);
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 128, time: clock);
        using var cts = new CancellationTokenSource();

        var canceledTasks = new List<Task<int>>(64);
        for (var i = 0; i < 64; i++)
            canceledTasks.Add(dispatcher.DispatchAsync(() => i, cts.Token));

        var live1 = dispatcher.DispatchAsync(() => 1001);
        var live2 = dispatcher.DispatchAsync(() => 1002);

        cts.Cancel();

        var firstExecuted = dispatcher.Drain(maxOps: 2, maxBudgetMs: 0.5);
        Assert.Equal(0, firstExecuted);
        Assert.Equal(34, dispatcher.PendingCount);
        Assert.False(live1.IsCompleted);
        Assert.False(live2.IsCompleted);

        var secondExecuted = dispatcher.Drain(maxOps: 2, maxBudgetMs: 10.0);
        Assert.Equal(2, secondExecuted);
        Assert.Equal(0, dispatcher.PendingCount);
        Assert.Equal(1001, await live1);
        Assert.Equal(1002, await live2);
        Assert.All(canceledTasks, static t => Assert.True(t.IsCanceled));
    }

    [Fact]
    public async Task Drain_NeverBlocksOnConcurrentCancellationCallbacks_HighContention()
    {
        // Part 1: Verify Drain() never waits on a blocking sibling callback registered on the same CTS.
        using (var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 64, time: new ManualTimeProvider()))
        using (var cts = new CancellationTokenSource())
        using (var siblingEntered = new ManualResetEventSlim(false))
        using (var releaseSibling = new ManualResetEventSlim(false))
        {
            // Register sibling callback AFTER DispatchAsync so LIFO CTS invocation runs sibling first
            // while holding CTS callback execution in-flight (where Registration.Dispose() would block).
            var task = dispatcher.DispatchAsync(() => 42, cts.Token);
            using var siblingReg = cts.Token.Register(() =>
            {
                siblingEntered.Set();
                releaseSibling.Wait(TimeSpan.FromSeconds(5));
            });

            var cancelTask = Task.Run(cts.Cancel);
            Assert.True(siblingEntered.Wait(TimeSpan.FromSeconds(5)));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var executed = dispatcher.Drain(maxOps: 4, maxBudgetMs: 5.0);
            sw.Stop();

            Assert.Equal(0, executed);
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(250),
                $"Drain() blocked for {sw.ElapsedMilliseconds} ms while cancellation callback was active.");

            releaseSibling.Set();
            await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(task.IsCanceled);
        }

        // Part 2: 2,000-iteration high-contention cancel + drain stress race.
        using (var stressDispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 256, time: new ManualTimeProvider()))
        {
            for (var i = 0; i < 2000; i++)
            {
                using var cts = new CancellationTokenSource();
                var value = i;
                var work = stressDispatcher.DispatchAsync(() => value, cts.Token);
                var cancelTask = Task.Run(() => cts.Cancel());
                stressDispatcher.Drain(maxOps: 4, maxBudgetMs: 5.0);
                await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));

                if (work.IsCompletedSuccessfully)
                    Assert.Equal(value, await work);
                else
                    Assert.True(work.IsCanceled);
            }

            Assert.Equal(0, stressDispatcher.PendingCount);
        }
    }

    private sealed class SteppingTimestampTimeProvider(double stepMs) : TimeProvider
    {
        private readonly long _stepTicks = (long)Math.Round(stepMs * TimeSpan.TicksPerMillisecond);
        private long _currentTicks;
        private int _calls;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            // First read returns 0 (startTs); each subsequent read advances by stepMs.
            var call = Interlocked.Increment(ref _calls);
            return call == 1 ? 0 : Interlocked.Add(ref _currentTicks, _stepTicks);
        }
    }
}
