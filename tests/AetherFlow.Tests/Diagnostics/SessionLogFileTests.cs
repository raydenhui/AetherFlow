using AetherFlow.Core.Diagnostics;

namespace AetherFlow.Tests;

public sealed class SessionLogFileTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-log-{Guid.NewGuid():N}");

    [Fact]
    public void WritesFormattedLinesFlushesOnDisposeAndStripsRedundantPrefixes()
    {
        var logPath = Path.Combine(_tempDir, "nested", "session.log");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 15, 10, 20, 30, 123, TimeSpan.Zero));

        using (var log = new SessionLogFile(logPath, capacity: 64, time: clock))
        {
            Assert.True(log.IsEnabled);
            Assert.Null(log.LastError);

            log.Write("info", "Runner", "[AetherFlow] Started loop");
            log.Write("warn", null, "[AetherFlow]: [aetherflow] - Double prefix stripped");
            clock.AdvanceMilliseconds(500);
            log.Write("", "Bridge", "Defaulted level");
        }

        Assert.True(File.Exists(logPath));
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(3, lines.Length);
        Assert.Equal("2026-04-15 10:20:30.123 [INFO] [Runner] Started loop", lines[0]);
        Assert.Equal("2026-04-15 10:20:30.123 [WARN] Double prefix stripped", lines[1]);
        Assert.Equal("2026-04-15 10:20:30.623 [INFO] [Bridge] Defaulted level", lines[2]);
    }

    [Fact]
    public void FailsOpenOnEmptyOrUnwritablePathWithoutThrowing()
    {
        using (var emptyLog = new SessionLogFile("   "))
        {
            Assert.False(emptyLog.IsEnabled);
            Assert.NotNull(emptyLog.LastError);
            emptyLog.Write("INFO", "ignored");
        }

        // Create a directory at the target file path so opening it as a FileStream fails reliably cross-platform.
        Directory.CreateDirectory(_tempDir);
        using (var unwritableLog = new SessionLogFile(_tempDir))
        {
            Assert.False(unwritableLog.IsEnabled);
            Assert.NotNull(unwritableLog.LastError);
            unwritableLog.Write("ERROR", "must not throw");
        }
    }

    [Fact]
    public void BoundedChannelDropsGracefullyAndDoubleDisposeIsSafe()
    {
        var logPath = Path.Combine(_tempDir, "bounded.log");
        var log = new SessionLogFile(logPath, capacity: 2);

        for (var i = 0; i < 500; i++)
            log.Write("INFO", $"line {i}");

        log.Dispose();
        log.Dispose(); // Idempotent
        log.Write("INFO", "after dispose ignored");

        Assert.False(log.IsEnabled);
        Assert.Equal(500, log.WrittenCount + log.DroppedCount);
        Assert.True(log.WrittenCount > 0);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
