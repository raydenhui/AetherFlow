namespace AetherFlow.Core.Diagnostics;

public enum LogSeverity
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
}

/// <summary>
/// Shared minimum log-level parser, normalizer, and zero-allocation emission filter
/// used by PluginSettingsSnapshot, WorkflowRunner, and AetherFlowLog.
/// </summary>
public static class LogLevelFilter
{
    public const string DefaultMinimumLevel = "INFO";

    public static string NormalizeMinimumLevel(string? level)
        => FormatMinimumLevel(ParseMinimumSeverity(level));

    public static string FormatMinimumLevel(LogSeverity severity) => severity switch
    {
        LogSeverity.Debug => "DEBUG",
        LogSeverity.Warn => "WARN",
        _ => "INFO"
    };

    /// <summary>
    /// Parses a configured minimum log level ("DEBUG", "INFO", or "WARN"; trimmed, case-insensitive).
    /// Null, empty, or unrecognized values default to <see cref="LogSeverity.Info"/>.
    /// </summary>
    public static LogSeverity ParseMinimumSeverity(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return LogSeverity.Info;

        var trimmed = level.AsSpan().Trim();
        if (trimmed.Equals("DEBUG", StringComparison.OrdinalIgnoreCase))
            return LogSeverity.Debug;
        if (trimmed.Equals("WARN", StringComparison.OrdinalIgnoreCase))
            return LogSeverity.Warn;

        return LogSeverity.Info;
    }

    /// <summary>
    /// Parses an emitted log entry level ("DEBUG", "INFO", "WARN"/"WARNING", "ERROR"; trimmed, case-insensitive).
    /// Unrecognized values default to <see cref="LogSeverity.Info"/>.
    /// </summary>
    public static LogSeverity ParseEntrySeverity(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return LogSeverity.Info;

        var trimmed = level.AsSpan().Trim();
        if (trimmed.Equals("DEBUG", StringComparison.OrdinalIgnoreCase))
            return LogSeverity.Debug;
        if (trimmed.Equals("WARN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("WARNING", StringComparison.OrdinalIgnoreCase))
            return LogSeverity.Warn;
        if (trimmed.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
            return LogSeverity.Error;

        return LogSeverity.Info;
    }

    public static bool ShouldEmit(LogSeverity entrySeverity, LogSeverity minimumSeverity, bool alwaysEmit = false)
        => alwaysEmit || entrySeverity >= LogSeverity.Error || entrySeverity >= minimumSeverity;

    public static bool ShouldEmit(string? entryLevel, LogSeverity minimumSeverity, bool alwaysEmit = false)
        => alwaysEmit || ShouldEmit(ParseEntrySeverity(entryLevel), minimumSeverity, alwaysEmit: false);
}
