using System.Collections.Concurrent;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class CoalescedAsyncSaverTests
{
    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenSaveActionIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new CoalescedAsyncSaver(null!));
    }

    [Fact]
    public void Dispose_WhenIdleWithoutRequests_NeverInvokesSaveAction()
    {
        var calls = 0;
        var saver = new CoalescedAsyncSaver(() => Interlocked.Increment(ref calls));

        saver.Dispose();

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public void SequentialCycles_RestartsPumpCleanlyAcrossIdleGaps()
    {
        var calls = 0;
        var cycleSignals = new[]
        {
            new ManualResetEventSlim(false),
            new ManualResetEventSlim(false),
            new ManualResetEventSlim(false)
        };

        try
        {
            using var saver = new CoalescedAsyncSaver(() =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n <= cycleSignals.Length)
                    cycleSignals[n - 1].Set();
            });

            for (var i = 0; i < cycleSignals.Length; i++)
            {
                saver.RequestSave();
                Assert.True(cycleSignals[i].Wait(TimeSpan.FromSeconds(5)), $"Cycle #{i + 1} did not complete.");
            }

            saver.Dispose();
            Assert.Equal(3, Volatile.Read(ref calls));
        }
        finally
        {
            foreach (var signal in cycleSignals)
                signal.Dispose();
        }
    }

    [Fact]
    public void ErrorRecovery_AcrossSeparateIdleCycles_InvokesOnErrorAndAllowsSubsequentSaves()
    {
        using var errorReported = new ManualResetEventSlim(false);
        using var secondSaveDone = new ManualResetEventSlim(false);
        var errors = new ConcurrentQueue<Exception>();
        var calls = 0;

        using var saver = new CoalescedAsyncSaver(
            () =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                    throw new IOException("transient failure");

                secondSaveDone.Set();
            },
            ex =>
            {
                errors.Enqueue(ex);
                errorReported.Set();
                // Verify a faulting error sink is isolated fail-open.
                throw new InvalidOperationException("error sink fault");
            });

        saver.RequestSave();
        Assert.True(errorReported.Wait(TimeSpan.FromSeconds(5)));

        saver.RequestSave();
        Assert.True(secondSaveDone.Wait(TimeSpan.FromSeconds(5)));

        saver.Dispose();
        Assert.Equal(2, Volatile.Read(ref calls));
        var err = Assert.Single(errors);
        Assert.IsType<IOException>(err);
    }

    [Fact]
    public void Dispose_FinalFlushException_IsIsolatedAndReportedToOnError()
    {
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var reported = new ConcurrentQueue<Exception>();
        var calls = 0;

        var saver = new CoalescedAsyncSaver(
            () =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    firstEntered.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(5));
                    return;
                }

                throw new IOException("final flush disk error");
            },
            ex =>
            {
                reported.Enqueue(ex);
                throw new InvalidOperationException("sink error during dispose");
            });

        saver.RequestSave();
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        // Queue a pending save that will be flushed when save #1 finishes or inside Dispose().
        saver.RequestSave();
        var disposeThread = new Thread(saver.Dispose);
        disposeThread.Start();

        releaseFirst.Set();
        Assert.True(disposeThread.Join(TimeSpan.FromSeconds(5)));

        Assert.Equal(2, Volatile.Read(ref calls));
        var err = Assert.Single(reported);
        Assert.IsType<IOException>(err);
    }

    [Fact]
    public void MultiThreadedBurst_CoalescesAllConcurrentRequestsWhileSaveInFlightIntoSingleFollowUp()
    {
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var inFlight = 0;
        var overlapped = false;
        var saveCount = 0;

        var saver = new CoalescedAsyncSaver(() =>
        {
            if (Interlocked.Exchange(ref inFlight, 1) != 0)
                overlapped = true;
            try
            {
                var n = Interlocked.Increment(ref saveCount);
                if (n == 1)
                {
                    firstEntered.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                Interlocked.Exchange(ref inFlight, 0);
            }
        });

        saver.RequestSave();
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        const int threadCount = 8;
        const int requestsPerThread = 50;
        using var startBarrier = new Barrier(threadCount);
        using var finished = new CountdownEvent(threadCount);

        var threads = new Thread[threadCount];
        for (var i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                try
                {
                    startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    for (var j = 0; j < requestsPerThread; j++)
                        saver.RequestSave();
                }
                finally
                {
                    finished.Signal();
                }
            });
            threads[i].Start();
        }

        Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
        foreach (var t in threads)
            Assert.True(t.Join(TimeSpan.FromSeconds(5)));

        releaseFirst.Set();
        saver.Dispose();

        Assert.False(overlapped, "Save invocations must never overlap.");
        Assert.Equal(2, Volatile.Read(ref saveCount));
    }

    [Fact]
    public void HighContentionStress_NeverOverlapsAndAlwaysPersistsLatestVersionBeforeDispose()
    {
        const int threadCount = 8;
        const int updatesPerThread = 250;
        const int expectedLatestVersion = threadCount * updatesPerThread;

        var latestVersion = 0;
        var lastPersistedVersion = 0;
        var inFlight = 0;
        var overlapped = false;
        var saveCount = 0;

        var saver = new CoalescedAsyncSaver(() =>
        {
            if (Interlocked.Exchange(ref inFlight, 1) != 0)
                overlapped = true;
            try
            {
                var snapshot = Volatile.Read(ref latestVersion);
                Volatile.Write(ref lastPersistedVersion, snapshot);
                Interlocked.Increment(ref saveCount);
            }
            finally
            {
                Interlocked.Exchange(ref inFlight, 0);
            }
        });

        using var startBarrier = new Barrier(threadCount);
        var threads = new Thread[threadCount];
        for (var i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                for (var j = 0; j < updatesPerThread; j++)
                {
                    Interlocked.Increment(ref latestVersion);
                    saver.RequestSave();
                }
            });
            threads[i].Start();
        }

        foreach (var t in threads)
            Assert.True(t.Join(TimeSpan.FromSeconds(10)));

        saver.Dispose();

        Assert.False(overlapped, "Save invocations must never overlap.");
        Assert.True(Volatile.Read(ref saveCount) > 0);
        Assert.Equal(expectedLatestVersion, Volatile.Read(ref lastPersistedVersion));
    }

    [Fact]
    public void Dispose_RacingWithConcurrentRequestSave_NeverInvokesSaveAfterDisposeReturns()
    {
        const int rounds = 40;
        const int producerCount = 4;

        for (var round = 0; round < rounds; round++)
        {
            var disposeReturned = 0;
            var invokedAfterDispose = false;
            var inFlight = 0;
            var overlapped = false;

            var saver = new CoalescedAsyncSaver(() =>
            {
                if (Interlocked.Exchange(ref inFlight, 1) != 0)
                    overlapped = true;
                try
                {
                    if (Volatile.Read(ref disposeReturned) != 0)
                        invokedAfterDispose = true;
                }
                finally
                {
                    Interlocked.Exchange(ref inFlight, 0);
                }
            });

            using var barrier = new Barrier(producerCount + 1);
            var threads = new Thread[producerCount + 1];

            for (var p = 0; p < producerCount; p++)
            {
                threads[p] = new Thread(() =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    for (var i = 0; i < 30; i++)
                        saver.RequestSave();
                });
            }

            threads[producerCount] = new Thread(() =>
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                saver.Dispose();
                Volatile.Write(ref disposeReturned, 1);
            });

            foreach (var t in threads)
                t.Start();
            foreach (var t in threads)
                Assert.True(t.Join(TimeSpan.FromSeconds(5)));

            Assert.False(overlapped, $"Overlap detected on round {round}.");
            Assert.False(invokedAfterDispose, $"Save ran after Dispose returned on round {round}.");
        }
    }

    [Fact]
    public void MultipleDisposeCalls_SequentialAndConcurrent_AreIdempotentAndWaitForInFlightSave()
    {
        // Sequential idempotency.
        var seqCalls = 0;
        var seqSaver = new CoalescedAsyncSaver(() => Interlocked.Increment(ref seqCalls));
        seqSaver.RequestSave();
        seqSaver.Dispose();
        seqSaver.Dispose();
        seqSaver.Dispose();
        Assert.Equal(1, Volatile.Read(ref seqCalls));

        // Concurrent Dispose barrier: every caller must wait until save #1 AND queued save #2 finish.
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var inFlight = 0;
        var overlapped = false;
        var completedSaves = 0;

        var saver = new CoalescedAsyncSaver(() =>
        {
            if (Interlocked.Exchange(ref inFlight, 1) != 0)
                overlapped = true;
            try
            {
                if (Volatile.Read(ref completedSaves) == 0)
                {
                    firstEntered.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(5));
                }

                Interlocked.Increment(ref completedSaves);
            }
            finally
            {
                Interlocked.Exchange(ref inFlight, 0);
            }
        });

        saver.RequestSave();
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        // Queue pending save #2 while save #1 is blocked.
        saver.RequestSave();

        const int disposerCount = 4;
        var observedAfterDispose = new int[disposerCount];
        using var disposersStarted = new CountdownEvent(disposerCount);
        var threads = new Thread[disposerCount];
        for (var i = 0; i < disposerCount; i++)
        {
            var idx = i;
            threads[i] = new Thread(() =>
            {
                disposersStarted.Signal();
                saver.Dispose();
                observedAfterDispose[idx] = Volatile.Read(ref completedSaves);
            });
            threads[i].Start();
        }

        Assert.True(disposersStarted.Wait(TimeSpan.FromSeconds(5)));
        releaseFirst.Set();

        foreach (var t in threads)
            Assert.True(t.Join(TimeSpan.FromSeconds(5)));

        Assert.False(overlapped, "Save invocations must never overlap.");
        Assert.Equal(2, Volatile.Read(ref completedSaves));
        Assert.All(observedAfterDispose, count => Assert.Equal(2, count));
    }
}
