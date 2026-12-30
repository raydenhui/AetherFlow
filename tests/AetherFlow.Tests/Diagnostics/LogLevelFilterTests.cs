using AetherFlow.Core.Diagnostics;

namespace AetherFlow.Tests;

public sealed class LogLevelFilterTests
{
    [Theory]
    [InlineData("DEBUG", LogSeverity.Debug, "DEBUG")]
    [InlineData("debug", LogSeverity.Debug, "DEBUG")]
    [InlineData("  DeBuG  ", LogSeverity.Debug, "DEBUG")]
    [InlineData("INFO", LogSeverity.Info, "INFO")]
    [InlineData(" info ", LogSeverity.Info, "INFO")]
    [InlineData("WARN", LogSeverity.Warn, "WARN")]
    [InlineData("warn", LogSeverity.Warn, "WARN")]
    [InlineData("  WaRn ", LogSeverity.Warn, "WARN")]
    [InlineData(null, LogSeverity.Info, "INFO")]
    [InlineData("", LogSeverity.Info, "INFO")]
    [InlineData("   ", LogSeverity.Info, "INFO")]
    [InlineData("TRACE", LogSeverity.Info, "INFO")]
    [InlineData("ERROR", LogSeverity.Info, "INFO")]
    [InlineData("WARNING", LogSeverity.Info, "INFO")]
    public void ParseAndNormalizeMinimumLevel_MatchesSettingsContract(
        string? input,
        LogSeverity expectedSeverity,
        string expectedNormalized)
    {
        Assert.Equal(expectedSeverity, LogLevelFilter.ParseMinimumSeverity(input));
        Assert.Equal(expectedNormalized, LogLevelFilter.NormalizeMinimumLevel(input));
    }

    [Theory]
    [InlineData("DEBUG", LogSeverity.Debug)]
    [InlineData(" debug ", LogSeverity.Debug)]
    [InlineData("INFO", LogSeverity.Info)]
    [InlineData("WARN", LogSeverity.Warn)]
    [InlineData("WARNING", LogSeverity.Warn)]
    [InlineData("warning", LogSeverity.Warn)]
    [InlineData("ERROR", LogSeverity.Error)]
    [InlineData("  error ", LogSeverity.Error)]
    [InlineData(null, LogSeverity.Info)]
    [InlineData("", LogSeverity.Info)]
    [InlineData("CUSTOM", LogSeverity.Info)]
    public void ParseEntrySeverity_RecognizesAllStandardLevelsAndDefaultsUnknownToInfo(
        string? entryLevel,
        LogSeverity expected)
    {
        Assert.Equal(expected, LogLevelFilter.ParseEntrySeverity(entryLevel));
    }

    [Theory]
    // Minimum = DEBUG
    [InlineData(LogSeverity.Debug, LogSeverity.Debug, false, true)]
    [InlineData(LogSeverity.Info, LogSeverity.Debug, false, true)]
    [InlineData(LogSeverity.Warn, LogSeverity.Debug, false, true)]
    [InlineData(LogSeverity.Error, LogSeverity.Debug, false, true)]
    // Minimum = INFO
    [InlineData(LogSeverity.Debug, LogSeverity.Info, false, false)]
    [InlineData(LogSeverity.Info, LogSeverity.Info, false, true)]
    [InlineData(LogSeverity.Warn, LogSeverity.Info, false, true)]
    [InlineData(LogSeverity.Error, LogSeverity.Info, false, true)]
    // Minimum = WARN
    [InlineData(LogSeverity.Debug, LogSeverity.Warn, false, false)]
    [InlineData(LogSeverity.Info, LogSeverity.Warn, false, false)]
    [InlineData(LogSeverity.Warn, LogSeverity.Warn, false, true)]
    [InlineData(LogSeverity.Error, LogSeverity.Warn, false, true)]
    // alwaysEmit overrides any minimum level
    [InlineData(LogSeverity.Debug, LogSeverity.Warn, true, true)]
    [InlineData(LogSeverity.Info, LogSeverity.Warn, true, true)]
    [InlineData(LogSeverity.Warn, LogSeverity.Warn, true, true)]
    [InlineData(LogSeverity.Error, LogSeverity.Warn, true, true)]
    // Even against hypothetical Error minimum, Error never drops
    [InlineData(LogSeverity.Error, LogSeverity.Error, false, true)]
    public void ShouldEmit_EnforcesSeverityAndSafetyOverrides(
        LogSeverity entrySeverity,
        LogSeverity minimumSeverity,
        bool alwaysEmit,
        bool expected)
    {
        Assert.Equal(expected, LogLevelFilter.ShouldEmit(entrySeverity, minimumSeverity, alwaysEmit));
    }

    [Fact]
    public void ShouldEmit_StringOverload_MatchesParsedSeverity()
    {
        Assert.False(LogLevelFilter.ShouldEmit("DEBUG", LogSeverity.Info));
        Assert.True(LogLevelFilter.ShouldEmit("DEBUG", LogSeverity.Debug));
        Assert.False(LogLevelFilter.ShouldEmit("INFO", LogSeverity.Warn));
        Assert.True(LogLevelFilter.ShouldEmit("WARNING", LogSeverity.Warn));
        Assert.True(LogLevelFilter.ShouldEmit("ERROR", LogSeverity.Warn));
        Assert.True(LogLevelFilter.ShouldEmit("INFO", LogSeverity.Warn, alwaysEmit: true));
    }

    [Theory]
    [InlineData(LogSeverity.Debug, "DEBUG")]
    [InlineData(LogSeverity.Info, "INFO")]
    [InlineData(LogSeverity.Warn, "WARN")]
    [InlineData(LogSeverity.Error, "ERROR")]
    public void FormatEntryLevel_ReturnsCanonicalTokenForEverySeverity(LogSeverity severity, string expected)
    {
        Assert.Equal(expected, LogLevelFilter.FormatEntryLevel(severity));
    }

    [Theory]
    [InlineData("debug", "DEBUG")]
    [InlineData("  DeBuG  ", "DEBUG")]
    [InlineData("info", "INFO")]
    [InlineData("  INFO\t", "INFO")]
    [InlineData("warn", "WARN")]
    [InlineData("warning", "WARN")]
    [InlineData("WARNING", "WARN")]
    [InlineData("  warn  ", "WARN")]
    [InlineData("error", "ERROR")]
    [InlineData("  ErRoR ", "ERROR")]
    [InlineData(null, "INFO")]
    [InlineData("", "INFO")]
    [InlineData("   ", "INFO")]
    [InlineData("UNKNOWN", "INFO")]
    [InlineData("INFO\nSECOND_LINE", "INFO")]
    [InlineData("WARN\r\nEXTRA", "INFO")]
    public void NormalizeEntryLevel_CanonicalizesAliasesPaddingBlankUnknownAndMultiline(string? rawLevel, string expected)
    {
        Assert.Equal(expected, LogLevelFilter.NormalizeEntryLevel(rawLevel));
    }

    [Fact]
    public void MatchesFilter_MatchesLevelAndCaseInsensitiveQueryAcrossMessageNodeIdAndLevel()
    {
        Assert.True(LogLevelFilter.MatchesFilter("DEBUG", "n_talk", "Node transition -> exec.out", "ALL", ""));
        Assert.True(LogLevelFilter.MatchesFilter("DEBUG", "n_talk", "Node transition -> exec.out", "DEBUG", "transition"));
        Assert.True(LogLevelFilter.MatchesFilter("DEBUG", "n_talk", "Node transition -> exec.out", "ALL", "N_TALK"));
        Assert.True(LogLevelFilter.MatchesFilter("WARN", null, "Safety pause", "ALL", "warn"));
        Assert.False(LogLevelFilter.MatchesFilter("DEBUG", "n_talk", "Node transition", "INFO", ""));
        Assert.False(LogLevelFilter.MatchesFilter("INFO", "n_talk", "Completed", "INFO", "missing-term"));
    }

    [Fact]
    public void MatchesFilter_NormalizesWarningAliasesPaddedNullAndUnknownLevels()
    {
        Assert.True(LogLevelFilter.MatchesFilter("WARNING", "n1", "msg", "WARN", ""));
        Assert.True(LogLevelFilter.MatchesFilter("warning", "n1", "msg", "WARN", ""));
        Assert.True(LogLevelFilter.MatchesFilter("  warn  ", "n1", "msg", "WARN", ""));
        Assert.True(LogLevelFilter.MatchesFilter("WARN", "n1", "msg", "WARNING", ""));
        Assert.False(LogLevelFilter.MatchesFilter("WARNING", "n1", "msg", "INFO", ""));

        Assert.True(LogLevelFilter.MatchesFilter(null, "n1", "msg", "INFO", ""));
        Assert.True(LogLevelFilter.MatchesFilter("", "n1", "msg", "INFO", ""));
        Assert.True(LogLevelFilter.MatchesFilter("UNKNOWN", "n1", "msg", "INFO", ""));
        Assert.False(LogLevelFilter.MatchesFilter("INFO", "n1", "msg", "CUSTOM", ""));

        // Search query matches both canonical level ("WARN") and raw legacy level ("WARNING").
        Assert.True(LogLevelFilter.MatchesFilter("WARNING", "n1", "msg", "ALL", "warn"));
        Assert.True(LogLevelFilter.MatchesFilter("WARNING", "n1", "msg", "ALL", "WARNING"));
        Assert.True(LogLevelFilter.MatchesFilter(null, "n1", "msg", "ALL", "info"));
    }

    [Fact]
    public void FormatLineForClipboard_MatchesWebStudioFormatWithAndWithoutNodeId()
    {
        var ts = new DateTimeOffset(2026, 4, 22, 9, 5, 3, TimeSpan.Zero);
        Assert.Equal(
            "[09:05:03] [DEBUG] [n_step] Advanced dialog",
            LogLevelFilter.FormatLineForClipboard(ts, "debug", "n_step", "Advanced dialog"));
        Assert.Equal(
            "[09:05:03] [WARN] Emergency stop",
            LogLevelFilter.FormatLineForClipboard(ts, "warn", null, "Emergency stop"));
    }

    [Fact]
    public void FormatLineForClipboard_NormalizesWarningPaddedNullAndMultilineLevels()
    {
        var ts = new DateTimeOffset(2026, 4, 22, 9, 5, 3, TimeSpan.Zero);
        Assert.Equal(
            "[09:05:03] [WARN] [n1] Legacy warning",
            LogLevelFilter.FormatLineForClipboard(ts, "WARNING", "n1", "Legacy warning"));
        Assert.Equal(
            "[09:05:03] [WARN] Padded warn",
            LogLevelFilter.FormatLineForClipboard(ts, "  warn  ", null, "Padded warn"));
        Assert.Equal(
            "[09:05:03] [INFO] Null level",
            LogLevelFilter.FormatLineForClipboard(ts, null, null, "Null level"));
        Assert.Equal(
            "[09:05:03] [INFO] Multiline level",
            LogLevelFilter.FormatLineForClipboard(ts, "INFO\nSECOND_LINE", null, "Multiline level"));
    }
}
