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

    public static string FormatEntryLevel(LogSeverity severity) => severity switch
    {
        LogSeverity.Debug => "DEBUG",
        LogSeverity.Warn => "WARN",
        LogSeverity.Error => "ERROR",
        _ => "INFO"
    };

    public static string NormalizeEntryLevel(string? level)
        => FormatEntryLevel(ParseEntrySeverity(level));

    /// <summary>
    /// Parses an emitted log entry level ("DEBUG", "INFO", "WARN"/"WARNING", "ERROR"; trimmed, case-insensitive).
    /// Unrecognized values default to <see cref="LogSeverity.Info"/>.
    /// </summary>
    public static LogSeverity ParseEntrySeverity(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
            return LogSeverity.Info;

        return TryParseKnownEntrySeverity(level.AsSpan().Trim(), out var severity)
            ? severity
            : LogSeverity.Info;
    }

    private static bool TryParseKnownEntrySeverity(ReadOnlySpan<char> trimmed, out LogSeverity severity)
    {
        if (trimmed.Equals("DEBUG", StringComparison.OrdinalIgnoreCase))
        {
            severity = LogSeverity.Debug;
            return true;
        }
        if (trimmed.Equals("INFO", StringComparison.OrdinalIgnoreCase))
        {
            severity = LogSeverity.Info;
            return true;
        }
        if (trimmed.Equals("WARN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("WARNING", StringComparison.OrdinalIgnoreCase))
        {
            severity = LogSeverity.Warn;
            return true;
        }
        if (trimmed.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
        {
            severity = LogSeverity.Error;
            return true;
        }

        severity = LogSeverity.Info;
        return false;
    }

    public static bool ShouldEmit(LogSeverity entrySeverity, LogSeverity minimumSeverity, bool alwaysEmit = false)
        => alwaysEmit || entrySeverity >= LogSeverity.Error || entrySeverity >= minimumSeverity;

    public static bool ShouldEmit(string? entryLevel, LogSeverity minimumSeverity, bool alwaysEmit = false)
        => alwaysEmit || ShouldEmit(ParseEntrySeverity(entryLevel), minimumSeverity, alwaysEmit: false);

    /// <summary>
    /// Case-insensitive filter for console log viewers matching level filter ("ALL" or canonical severity/level)
    /// and optional substring search across message, node ID, canonical level, or raw level.
    /// </summary>
    public static bool MatchesFilter(
        string? entryLevel,
        string? nodeId,
        string? message,
        string? levelFilter,
        string? searchQuery)
    {
        var entrySeverity = ParseEntrySeverity(entryLevel);
        var canonicalLevel = FormatEntryLevel(entrySeverity);

        if (!string.IsNullOrWhiteSpace(levelFilter))
        {
            var trimmedFilter = levelFilter.AsSpan().Trim();
            if (!trimmedFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseKnownEntrySeverity(trimmedFilter, out var filterSeverity))
                {
                    if (entrySeverity != filterSeverity)
                        return false;
                }
                else if (!canonicalLevel.AsSpan().Equals(trimmedFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        var query = (searchQuery ?? string.Empty).Trim();
        if (query.Length == 0)
            return true;

        return (message?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (nodeId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               canonicalLevel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entryLevel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// Formats a single log entry for clipboard export, matching Web Studio's console copy format:
    /// <c>[HH:mm:ss] [LEVEL] [nodeId] message</c> (omitting <c>[nodeId]</c> when blank).
    /// </summary>
    public static string FormatLineForClipboard(
        DateTimeOffset localTimestamp,
        string? level,
        string? nodeId,
        string? message)
    {
        var canonicalLevel = NormalizeEntryLevel(level);
        var time = localTimestamp.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(nodeId)
            ? $"[{time}] [{canonicalLevel}] {message ?? string.Empty}"
            : $"[{time}] [{canonicalLevel}] [{nodeId.Trim()}] {message ?? string.Empty}";
    }
}
