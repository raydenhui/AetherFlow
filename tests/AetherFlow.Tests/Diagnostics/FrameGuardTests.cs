using System.Collections.Concurrent;
using AetherFlow.Core.Diagnostics;

namespace AetherFlow.Tests;

public sealed class FrameGuardTests
{
    [Fact]
    public void Run_ExecutesActionAndDoesNotLog_WhenActionSucceeds()
    {
        var time = new ManualTimeProvider();
        var logged = new List<(Exception Ex, string Message)>();
        var guard = new FrameGuard((ex, msg) => logged.Add((ex, msg)), timeProvider: time);

        var count = 0;
        guard.Run("Framework.Update", () => count++);

        var box = new int[1];
        guard.Run("UiBuilder.Draw", box, static arr => arr[0] += 7);

        Assert.Equal(1, count);
        Assert.Equal(7, box[0]);
        Assert.Empty(logged);
    }

    [Fact]
    public void Run_SwallowsExceptionAndLogsFirstFailureImmediately()
    {
        var time = new ManualTimeProvider();
        var logged = new List<(Exception Ex, string Message)>();
        var guard = new FrameGuard((ex, msg) => logged.Add((ex, msg)), timeProvider: time);
        var boom = new InvalidOperationException("frame fault");

        guard.Run("Framework.Update", () => throw boom);

        var report = Assert.Single(logged);
        Assert.Same(boom, report.Ex);
        Assert.Equal("Unhandled exception in Framework.Update; frame skipped fail-open.", report.Message);
    }

    [Fact]
    public void Run_SuppressesRepeatedFailuresWithinCooldownAndRollsUpCountOnNextReport()
    {
        var time = new ManualTimeProvider();
        var logged = new List<(Exception Ex, string Message)>();
        var guard = new FrameGuard((ex, msg) => logged.Add((ex, msg)), TimeSpan.FromSeconds(5), time);

        // t = 0s: first failure logs immediately.
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err0"));
        Assert.Single(logged);
        Assert.Equal("Unhandled exception in Framework.Update; frame skipped fail-open.", logged[0].Message);

        // t = 1s, 2s, 4.999s: all suppressed.
        time.Advance(TimeSpan.FromSeconds(1));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err1"));

        time.Advance(TimeSpan.FromSeconds(1));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err2"));

        time.Advance(TimeSpan.FromMilliseconds(2999));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err3"));
        Assert.Single(logged);

        // t = 5.000s (exact boundary >= cooldown): logs with 3 suppressed count rolled up.
        time.Advance(TimeSpan.FromMilliseconds(1));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err4"));
        Assert.Equal(2, logged.Count);
        Assert.Equal(
            "Unhandled exception in Framework.Update; frame skipped fail-open. (3 repeated error(s) suppressed since last report)",
            logged[1].Message);

        // t = 10.000s with no intermediate suppressed failures: clean message without suffix.
        time.Advance(TimeSpan.FromSeconds(5));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("err5"));
        Assert.Equal(3, logged.Count);
        Assert.Equal("Unhandled exception in Framework.Update; frame skipped fail-open.", logged[2].Message);
    }

    [Fact]
    public void Run_TracksCooldownIndependentlyPerSurface()
    {
        var time = new ManualTimeProvider();
        var logged = new List<string>();
        var guard = new FrameGuard((_, msg) => logged.Add(msg), TimeSpan.FromSeconds(5), time);

        guard.Run("Framework.Update", static () => throw new InvalidOperationException("fw1"));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("fw2"));
        Assert.Single(logged);

        // Separate surface logs immediately while Framework.Update is still on cooldown.
        time.Advance(TimeSpan.FromSeconds(1));
        guard.Run("UiBuilder.Draw", static () => throw new InvalidOperationException("ui1"));
        guard.Run("UiBuilder.Draw", static () => throw new InvalidOperationException("ui2"));
        guard.Run("UiBuilder.Draw", static () => throw new InvalidOperationException("ui3"));
        Assert.Equal(2, logged.Count);
        Assert.Equal("Unhandled exception in UiBuilder.Draw; frame skipped fail-open.", logged[1]);

        // Advance +4s (t=5s): Framework.Update cooldown elapsed (1 suppressed), UiBuilder.Draw still at 4s elapsed.
        time.Advance(TimeSpan.FromSeconds(4));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("fw3"));
        guard.Run("UiBuilder.Draw", static () => throw new InvalidOperationException("ui4"));
        Assert.Equal(3, logged.Count);
        Assert.Contains("(1 repeated error(s) suppressed since last report)", logged[2], StringComparison.Ordinal);

        // Advance +1s (t=6s): UiBuilder.Draw cooldown elapsed (3 suppressed).
        time.Advance(TimeSpan.FromSeconds(1));
        guard.Run("UiBuilder.Draw", static () => throw new InvalidOperationException("ui5"));
        Assert.Equal(4, logged.Count);
        Assert.Contains("UiBuilder.Draw", logged[3], StringComparison.Ordinal);
        Assert.Contains("(3 repeated error(s) suppressed since last report)", logged[3], StringComparison.Ordinal);
    }

    [Fact]
    public void Run_WithZeroTickTimestampEpoch_StillEnforcesCooldown()
    {
        var time = new ManualTimeProvider(DateTimeOffset.MinValue);
        Assert.Equal(0L, time.GetTimestamp());

        var logged = new List<string>();
        var guard = new FrameGuard((_, msg) => logged.Add(msg), TimeSpan.FromSeconds(5), time);

        guard.Run("Framework.Update", static () => throw new InvalidOperationException("first"));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("second"));

        Assert.Single(logged);

        time.Advance(TimeSpan.FromSeconds(5));
        guard.Run("Framework.Update", static () => throw new InvalidOperationException("third"));

        Assert.Equal(2, logged.Count);
        Assert.Contains("(1 repeated error(s) suppressed since last report)", logged[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ZeroOrNegativeCooldown_LogsEveryFailure()
    {
        var time = new ManualTimeProvider();
        var zeroLogged = new List<string>();
        var zeroGuard = new FrameGuard((_, msg) => zeroLogged.Add(msg), TimeSpan.Zero, time);

        zeroGuard.Run("SurfaceA", static () => throw new InvalidOperationException("a1"));
        zeroGuard.Run("SurfaceA", static () => throw new InvalidOperationException("a2"));
        Assert.Equal(2, zeroLogged.Count);

        var negLogged = new List<string>();
        var negGuard = new FrameGuard((_, msg) => negLogged.Add(msg), TimeSpan.FromSeconds(-3), time);

        negGuard.Run("SurfaceB", static () => throw new InvalidOperationException("b1"));
        negGuard.Run("SurfaceB", static () => throw new InvalidOperationException("b2"));
        Assert.Equal(2, negLogged.Count);
    }

    [Fact]
    public void Run_StateOverload_PassesStateToStaticLambdaAndHandlesFailures()
    {
        var time = new ManualTimeProvider();
        var logged = new List<(Exception Ex, string Message)>();
        var guard = new FrameGuard((ex, msg) => logged.Add((ex, msg)), TimeSpan.FromSeconds(5), time);

        var acc = new List<int>();
        guard.Run("StateSurface", (List: acc, Value: 42), static s => s.List.Add(s.Value));
        Assert.Equal([42], acc);
        Assert.Empty(logged);

        guard.Run("StateSurface", "payload", static s => throw new ArgumentException($"bad:{s}"));
        var report = Assert.Single(logged);
        Assert.IsType<ArgumentException>(report.Ex);
        Assert.Equal("bad:payload", report.Ex.Message);
        Assert.Equal("Unhandled exception in StateSurface; frame skipped fail-open.", report.Message);
    }

    [Fact]
    public void Run_NullCallbackNullTimeProviderNullSurfaceAndNullAction_NeverThrow()
    {
        var silentGuard = new FrameGuard(onError: null, timeProvider: null);
        silentGuard.Run("Silent", static () => throw new InvalidOperationException("ignored"));
        silentGuard.Run(null!, (Action)null!);

        var time = new ManualTimeProvider();
        var logged = new List<(Exception Ex, string Message)>();
        var guard = new FrameGuard((ex, msg) => logged.Add((ex, msg)), TimeSpan.Zero, time);

        guard.Run(null!, static () => throw new InvalidOperationException("null surface"));
        guard.Run("   ", static () => throw new InvalidOperationException("whitespace surface"));
        guard.Run("NullActionSurface", (Action)null!);
        guard.Run("NullStateActionSurface", 123, (Action<int>)null!);

        Assert.Equal(4, logged.Count);
        Assert.Equal("Unhandled exception in Unknown; frame skipped fail-open.", logged[0].Message);
        Assert.Equal("Unhandled exception in Unknown; frame skipped fail-open.", logged[1].Message);
        Assert.IsType<NullReferenceException>(logged[2].Ex);
        Assert.Contains("NullActionSurface", logged[2].Message, StringComparison.Ordinal);
        Assert.IsType<NullReferenceException>(logged[3].Ex);
        Assert.Contains("NullStateActionSurface", logged[3].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_SwallowsExceptionThrownByLogCallbackAndStillRateLimits()
    {
        var time = new ManualTimeProvider();
        var callbackCalls = 0;
        var guard = new FrameGuard(
            (_, _) =>
            {
                callbackCalls++;
                throw new InvalidOperationException("log sink fault");
            },
            TimeSpan.FromSeconds(5),
            time);

        guard.Run("Framework.Update", static () => throw new ApplicationException("e1"));
        guard.Run("Framework.Update", static () => throw new ApplicationException("e2"));
        Assert.Equal(1, callbackCalls);

        time.Advance(TimeSpan.FromSeconds(5));
        guard.Run("Framework.Update", static () => throw new ApplicationException("e3"));
        Assert.Equal(2, callbackCalls);
    }

    [Fact]
    public void Run_ConcurrentFailuresOnSameSurface_AreThreadSafeAndRespectCooldown()
    {
        var time = new ManualTimeProvider();
        var logged = new ConcurrentQueue<string>();
        var guard = new FrameGuard((_, msg) => logged.Enqueue(msg), TimeSpan.FromSeconds(5), time);

        const int threadCount = 8;
        const int perThread = 25;
        const int totalFailures = threadCount * perThread;
        using var startBarrier = new Barrier(threadCount);

        var threads = new Thread[threadCount];
        for (var i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                for (var j = 0; j < perThread; j++)
                    guard.Run("ConcurrentSurface", static () => throw new InvalidOperationException("boom"));
            });
            threads[i].Start();
        }

        foreach (var t in threads)
            Assert.True(t.Join(TimeSpan.FromSeconds(10)));

        Assert.Single(logged);

        time.Advance(TimeSpan.FromSeconds(5));
        guard.Run("ConcurrentSurface", static () => throw new InvalidOperationException("after cooldown"));

        var reports = logged.ToArray();
        Assert.Equal(2, reports.Length);
        Assert.Equal(
            $"Unhandled exception in ConcurrentSurface; frame skipped fail-open. ({totalFailures - 1} repeated error(s) suppressed since last report)",
            reports[1]);
    }

    [Fact]
    public void Run_ConcurrentFailuresWithZeroCooldown_NeverSuppressesAnyFailure()
    {
        foreach (var cooldown in new[] { TimeSpan.Zero, TimeSpan.MinValue })
        {
            var loggedCount = 0;
            var suppressedMessageCount = 0;
            var guard = new FrameGuard(
                (_, msg) =>
                {
                    Interlocked.Increment(ref loggedCount);
                    if (msg.Contains("suppressed", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref suppressedMessageCount);
                },
                cooldown,
                TimeProvider.System);

            const int threadCount = 8;
            const int perThread = 1000;
            const int totalFailures = threadCount * perThread;
            using var startBarrier = new Barrier(threadCount);

            var threads = new Thread[threadCount];
            for (var i = 0; i < threadCount; i++)
            {
                threads[i] = new Thread(() =>
                {
                    startBarrier.SignalAndWait(TimeSpan.FromSeconds(10));
                    for (var j = 0; j < perThread; j++)
                        guard.Run("ZeroCooldownSurface", static () => throw new InvalidOperationException("boom"));
                });
                threads[i].Start();
            }

            foreach (var t in threads)
                Assert.True(t.Join(TimeSpan.FromSeconds(30)));

            Assert.Equal(totalFailures, Volatile.Read(ref loggedCount));
            Assert.Equal(0, Volatile.Read(ref suppressedMessageCount));
        }

        // Even with a non-monotonic clock moving backwards, zero cooldown must never suppress failures.
        var backwardsClock = new BackwardsTimeProvider(startTimestamp: 1_000_000);
        var backwardsLogged = new List<string>();
        var backwardsGuard = new FrameGuard((_, msg) => backwardsLogged.Add(msg), TimeSpan.Zero, backwardsClock);

        backwardsGuard.Run("BackwardsSurface", static () => throw new InvalidOperationException("b1"));
        backwardsGuard.Run("BackwardsSurface", static () => throw new InvalidOperationException("b2"));
        backwardsGuard.Run("BackwardsSurface", static () => throw new InvalidOperationException("b3"));

        Assert.Equal(3, backwardsLogged.Count);
        Assert.All(backwardsLogged, static msg => Assert.DoesNotContain("suppressed", msg, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class BackwardsTimeProvider(long startTimestamp) : TimeProvider
    {
        private long _ticks = startTimestamp;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, -10_000);
    }
}
