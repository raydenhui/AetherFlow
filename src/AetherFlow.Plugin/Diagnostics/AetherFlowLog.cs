using AetherFlow.Core.Diagnostics;

namespace AetherFlow.Plugin.Diagnostics;

/// <summary>
/// Structured logger wrapping Dalamud's IPluginLog and an optional dev SessionLogFile
/// under &lt;PluginConfigDir&gt;/logs/aetherflow-YYYYMMDD-HHMMSS.log when PluginInterface.IsDev is true.
/// Never prefixes messages with "[AetherFlow]" (Dalamud already tags plugin logs).
/// </summary>
public sealed class AetherFlowLog : IDisposable
{
    private readonly IPluginLog _pluginLog;
    private readonly SessionLogFile? _sessionLog;
    private int _minLogSeverity;
    private int _disposed;

    public AetherFlowLog(
        IPluginLog pluginLog,
        string? pluginConfigDir = null,
        bool isDev = false,
        string? logLevel = LogLevelFilter.DefaultMinimumLevel)
    {
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _minLogSeverity = (int)LogLevelFilter.ParseMinimumSeverity(logLevel);

        if (isDev && !string.IsNullOrWhiteSpace(pluginConfigDir))
        {
            var fileName = $"aetherflow-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.log";
            var logPath = Path.Combine(pluginConfigDir, "logs", fileName);
            _sessionLog = new SessionLogFile(logPath);
        }
    }

    public string? SessionLogPath => _sessionLog is { IsEnabled: true } ? _sessionLog.FilePath : null;

    public string LogLevel => LogLevelFilter.FormatMinimumLevel((LogSeverity)Volatile.Read(ref _minLogSeverity));

    public void SetLogLevel(string? level)
        => Volatile.Write(ref _minLogSeverity, (int)LogLevelFilter.ParseMinimumSeverity(level));

    public void Debug(string message, string? category = null)
    {
        if (!LogLevelFilter.ShouldEmit(LogSeverity.Debug, (LogSeverity)Volatile.Read(ref _minLogSeverity)))
            return;

        WriteSession("DEBUG", category, message, exception: null);
        _pluginLog.Debug(FormatForPluginLog(category, message));
    }

    public void Information(string message, string? category = null)
    {
        if (!LogLevelFilter.ShouldEmit(LogSeverity.Info, (LogSeverity)Volatile.Read(ref _minLogSeverity)))
            return;

        WriteSession("INFO", category, message, exception: null);
        _pluginLog.Information(FormatForPluginLog(category, message));
    }

    public void Warning(string message, string? category = null)
    {
        WriteSession("WARN", category, message, exception: null);
        _pluginLog.Warning(FormatForPluginLog(category, message));
    }

    public void Warning(Exception exception, string message, string? category = null)
    {
        WriteSession("WARN", category, message, exception);
        _pluginLog.Warning(exception, FormatForPluginLog(category, message));
    }

    public void Error(string message, string? category = null)
    {
        WriteSession("ERROR", category, message, exception: null);
        _pluginLog.Error(FormatForPluginLog(category, message));
    }

    public void Error(Exception exception, string message, string? category = null)
    {
        WriteSession("ERROR", category, message, exception);
        _pluginLog.Error(exception, FormatForPluginLog(category, message));
    }

    private void WriteSession(string level, string? category, string message, Exception? exception)
    {
        var sessionLog = _sessionLog;
        if (sessionLog is null || Volatile.Read(ref _disposed) != 0)
            return;

        var text = exception is null
            ? message
            : $"{message} | {exception.GetType().Name}: {exception.Message}";
        sessionLog.Write(level, category, text);
    }

    private static string FormatForPluginLog(string? category, string message)
        => string.IsNullOrWhiteSpace(category) ? message : $"[{category.Trim()}] {message}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _sessionLog?.Dispose();
    }
}
