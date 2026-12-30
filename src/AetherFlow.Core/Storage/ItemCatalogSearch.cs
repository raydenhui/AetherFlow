using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

/// <summary>
/// Pure 3-tier item catalog search (exact normalized ID, case-insensitive name prefix,
/// then name substring or zero-alloc ASCII numeric ID substring) preserving catalog order.
/// </summary>
public static class ItemCatalogSearch
{
    public static IReadOnlyList<ItemSearchEntry> SearchArray(
        ItemSearchEntry[]? catalog,
        IReadOnlyDictionary<uint, ItemSearchEntry>? byId,
        string? rawQuery,
        int limit)
    {
        if (limit <= 0)
            return [];

        var q = (rawQuery ?? string.Empty).Trim();
        if (q.Length == 0)
            return [];

        catalog ??= [];
        var results = new List<ItemSearchEntry>(Math.Min(limit, 32));
        var isAllDigits = IsAllAsciiDigits(q);
        // Tracks the Tier 1 exact match ID (0 when none matched); sentinel ItemId == 0 entries are skipped in every tier.
        uint exactMatchId = 0;

        if (isAllDigits && uint.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId))
        {
            var normId = WorkflowItemExtractor.NormalizeItemId(parsedId);
            if (normId != 0 && TryFindExactById(catalog, byId, normId, out var exact))
            {
                results.Add(exact);
                exactMatchId = normId;
                if (results.Count >= limit)
                    return results;
            }
        }

        // Prefix matches first for snappy item picker autocomplete.
        for (var i = 0; i < catalog.Length && results.Count < limit; i++)
        {
            var entry = catalog[i];
            if (entry is null || entry.ItemId == 0 || entry.ItemId == exactMatchId)
                continue;

            var name = entry.Name ?? string.Empty;
            if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase) && !ContainsItemId(results, entry.ItemId))
                results.Add(entry);
        }

        // Then substring matches by name, or zero-alloc numeric ID substring when query is all ASCII digits.
        if (results.Count < limit)
        {
            Span<char> idBuf = stackalloc char[16];
            var qSpan = q.AsSpan();

            for (var i = 0; i < catalog.Length && results.Count < limit; i++)
            {
                var entry = catalog[i];
                if (entry is null || entry.ItemId == 0 || entry.ItemId == exactMatchId)
                    continue;

                var name = entry.Name ?? string.Empty;
                if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                var matched = name.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!matched && isAllDigits && entry.ItemId.TryFormat(idBuf, out var idLen, default, CultureInfo.InvariantCulture))
                    matched = idBuf[..idLen].Contains(qSpan, StringComparison.Ordinal);

                if (matched && !ContainsItemId(results, entry.ItemId))
                    results.Add(entry);
            }
        }

        return results;
    }

    public static bool IsAllAsciiDigits(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        for (var i = 0; i < text.Length; i++)
        {
            if ((uint)(text[i] - '0') > 9u)
                return false;
        }

        return true;
    }

    private static bool TryFindExactById(
        ItemSearchEntry[] catalog,
        IReadOnlyDictionary<uint, ItemSearchEntry>? byId,
        uint normalizedId,
        [NotNullWhen(true)] out ItemSearchEntry? match)
    {
        if (normalizedId == 0)
        {
            match = null;
            return false;
        }

        if (byId is not null)
        {
            if (byId.TryGetValue(normalizedId, out match) && match is not null && match.ItemId != 0)
                return true;

            match = null;
            return false;
        }

        for (var i = 0; i < catalog.Length; i++)
        {
            var entry = catalog[i];
            if (entry is not null && entry.ItemId == normalizedId)
            {
                match = entry;
                return true;
            }
        }

        match = null;
        return false;
    }

    private static bool ContainsItemId(List<ItemSearchEntry> results, uint itemId)
    {
        for (var i = 0; i < results.Count; i++)
        {
            if (results[i].ItemId == itemId)
                return true;
        }

        return false;
    }
}
