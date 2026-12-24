using System.Text;
using System.Threading.Channels;

namespace AetherFlow.Core.Diagnostics;

/// <summary>
/// Bounded asynchronous session log writer backed by a drop-on-full Channel.
/// Fails open on unwritable paths so logging errors can never crash the host plugin,
/// flushes cleanly on Dispose, and strips redundant [AetherFlow] prefixes.
/// </summary>
public sealed class SessionLogFile : IDisposable
{
    public const int DefaultCapacity = 4096;
    private const string RedundantPrefix = "[AetherFlow]";

    private readonly TimeProvider _time;
    private readonly Channel<string>? _channel;
    private readonly StreamWriter? _writer;
    private readonly Task? _pumpTask;

    private long _writtenCount;
    private long _droppedCount;
    private int _disposed;

    public SessionLogFile(
        string filePath,
        int capacity = DefaultCapacity,
        TimeProvider? time = null)
    {
        FilePath = filePath ?? string.Empty;
        _time = time ?? TimeProvider.System;

        if (string.IsNullOrWhiteSpace(FilePath))
        {
            IsEnabled = false;
            LastError = "Session log file path is empty.";
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var stream = new FileStream(
                FilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);

            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = false
            };

            // Use Wait mode with non-blocking TryWrite so TryWrite returns false immediately on full,
            // allowing DroppedCount to accurately track every dropped line without ever blocking callers.
            _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, capacity))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

            IsEnabled = true;
            _pumpTask = Task.Run(PumpAsync);
        }
        catch (Exception ex)
        {
            IsEnabled = false;
            LastError = ex.Message;
            _writer?.Dispose();
            _writer = null;
            _channel = null;
        }
    }

    public string FilePath { get; }
    public bool IsEnabled { get; private set; }
    public string? LastError { get; private set; }
    public long WrittenCount => Volatile.Read(ref _writtenCount);
    public long DroppedCount => Volatile.Read(ref _droppedCount);

    public void Write(string level, string message) => Write(level, category: null, message);

    public void Write(string level, string? category, string message)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0 || _channel is null)
            return;

        var line = FormatLine(_time.GetUtcNow(), level, category, message);
        if (!_channel.Writer.TryWrite(line) && Volatile.Read(ref _disposed) == 0)
            Interlocked.Increment(ref _droppedCount);
    }

    public static string FormatLine(DateTimeOffset timestampUtc, string level, string? category, string message)
    {
        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant();
        var cleanMessage = StripRedundantPrefix(message);

        if (string.IsNullOrWhiteSpace(category))
            return $"{timestampUtc:yyyy-MM-dd HH:mm:ss.fff} [{normalizedLevel}] {cleanMessage}";

        return $"{timestampUtc:yyyy-MM-dd HH:mm:ss.fff} [{normalizedLevel}] [{category.Trim()}] {cleanMessage}";
    }

    private static string StripRedundantPrefix(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return string.Empty;

        var span = message.AsSpan().TrimStart();
        while (span.StartsWith(RedundantPrefix, StringComparison.OrdinalIgnoreCase))
        {
            span = span[RedundantPrefix.Length..].TrimStart();
            if (span.StartsWith(":", StringComparison.Ordinal) || span.StartsWith("-", StringComparison.Ordinal))
                span = span[1..].TrimStart();
        }

        return span.ToString();
    }

    private async Task PumpAsync()
    {
        if (_channel is null || _writer is null)
            return;

        try
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var wroteAny = false;
                while (reader.TryRead(out var line))
                {
                    await _writer.WriteLineAsync(line).ConfigureAwait(false);
                    Interlocked.Increment(ref _writtenCount);
                    wroteAny = true;
                }

                if (wroteAny)
                    await _writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            IsEnabled = false;
            LastError = ex.Message;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        IsEnabled = false;
        _channel?.Writer.TryComplete();

        if (_pumpTask is not null)
        {
            try
            {
                _pumpTask.Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // Never throw on dispose.
            }
        }

        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // Never throw on dispose.
        }
    }
}
