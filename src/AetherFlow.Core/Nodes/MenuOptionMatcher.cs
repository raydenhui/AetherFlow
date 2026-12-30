using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Nodes;

/// <summary>
/// Pure off-thread regex compilation and null-safe menu entry matching helper.
/// Uses <see cref="RegexOptions.NonBacktracking"/> for linear-time immunity against ReDoS
/// and falls back to a strict 100 ms timeout only for patterns requiring backtracking features.
/// </summary>
public static class MenuOptionMatcher
{
    public static readonly TimeSpan FallbackRegexTimeout = TimeSpan.FromMilliseconds(100);

    public static bool TryCompilePattern(string? pattern, out Regex? regex, out string? error)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            regex = null;
            error = null;
            return true;
        }

        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
            error = null;
            return true;
        }
        catch (NotSupportedException)
        {
            try
            {
                regex = new Regex(pattern, RegexOptions.IgnoreCase, FallbackRegexTimeout);
                error = null;
                return true;
            }
            catch (ArgumentException ex)
            {
                regex = null;
                error = $"Invalid menu regex '{pattern}': {ex.Message}";
                return false;
            }
        }
        catch (ArgumentException ex)
        {
            regex = null;
            error = $"Invalid menu regex '{pattern}': {ex.Message}";
            return false;
        }
    }

    public static MenuSelectResult MatchEntry(
        IReadOnlyList<string?> entries,
        Regex? compiledRegex,
        string? rawPattern,
        int? fallbackIndex,
        out int selectedIndex)
    {
        selectedIndex = -1;
        if (entries.Count == 0)
            return new MenuSelectResult(false, Error: "Menu has no selectable entries.");

        if (compiledRegex is not null)
        {
            try
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    var text = entries[i] ?? string.Empty;
                    if (compiledRegex.IsMatch(text))
                    {
                        selectedIndex = i;
                        return new MenuSelectResult(true, text, i);
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return new MenuSelectResult(
                    false,
                    Error: $"Menu pattern '{rawPattern}' timed out after {FallbackRegexTimeout.TotalMilliseconds:0} ms.");
            }
        }

        if (fallbackIndex is >= 0 && fallbackIndex.Value < entries.Count)
        {
            selectedIndex = fallbackIndex.Value;
            return new MenuSelectResult(true, entries[selectedIndex] ?? string.Empty, selectedIndex);
        }

        return new MenuSelectResult(false, Error: $"No menu option matched '{rawPattern}' and no valid fallback index.");
    }
}
