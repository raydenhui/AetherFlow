using System.Diagnostics;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class MenuOptionMatcherTests
{
    [Fact]
    public void MatchEntry_HandlesNullEntryTextsWithoutThrowing()
    {
        Assert.True(MenuOptionMatcher.TryCompilePattern("Tradecraft", out var regex, out var err));
        Assert.Null(err);

        var res = MenuOptionMatcher.MatchEntry([null, "Tradecraft Leves", null], regex, "Tradecraft", null, out var idx);
        Assert.True(res.Success);
        Assert.Equal(1, idx);
        Assert.Equal("Tradecraft Leves", res.MatchedText);
    }

    [Fact]
    public void TryCompileAndMatch_RedosPattern_CompletesQuicklyWithNonBacktracking()
    {
        Assert.True(MenuOptionMatcher.TryCompilePattern("(a+)+$", out var regex, out var err));
        Assert.Null(err);

        var sw = Stopwatch.StartNew();
        var res = MenuOptionMatcher.MatchEntry(["aaaaaaaaaaaaaaaaaaaaaaaaaaaa!"], regex, "(a+)+$", null, out var idx);
        sw.Stop();

        Assert.False(res.Success);
        Assert.Equal(-1, idx);
        Assert.True(sw.ElapsedMilliseconds < 50, $"Expected NonBacktracking ReDoS check in < 50ms, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void TryCompilePattern_BackreferencePattern_FallsBackCleanlyWithTimeout()
    {
        Assert.True(MenuOptionMatcher.TryCompilePattern(@"(\w+)\s+\1", out var regex, out var err));
        Assert.Null(err);
        Assert.NotNull(regex);
        Assert.Equal(MenuOptionMatcher.FallbackRegexTimeout, regex!.MatchTimeout);

        var res = MenuOptionMatcher.MatchEntry(["one two", "go go"], regex, @"(\w+)\s+\1", null, out var idx);
        Assert.True(res.Success);
        Assert.Equal(1, idx);
    }

    [Fact]
    public void TryCompilePattern_InvalidRegex_ReturnsCleanError()
    {
        Assert.False(MenuOptionMatcher.TryCompilePattern("[unclosed", out var regex, out var err));
        Assert.Null(regex);
        Assert.Contains("Invalid menu regex", err, StringComparison.Ordinal);
    }

    [Fact]
    public void MatchEntry_UsesFallbackIndexOrReportsMiss()
    {
        var fallback = MenuOptionMatcher.MatchEntry(["First", null], null, null, fallbackIndex: 1, out var idx);
        Assert.True(fallback.Success);
        Assert.Equal(1, idx);
        Assert.Equal(string.Empty, fallback.MatchedText);

        var miss = MenuOptionMatcher.MatchEntry(["First"], null, "Missing", fallbackIndex: 5, out var missIdx);
        Assert.False(miss.Success);
        Assert.Equal(-1, missIdx);
    }
}
