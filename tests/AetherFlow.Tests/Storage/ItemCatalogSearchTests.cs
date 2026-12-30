using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class ItemCatalogSearchTests
{
    private static ItemSearchEntry Entry(uint id, string name, uint iconId = 1, bool canBeHq = true)
        => new(id, name, iconId, canBeHq);

    private static Dictionary<uint, ItemSearchEntry> BuildIndex(params ItemSearchEntry[] items)
    {
        var dict = new Dictionary<uint, ItemSearchEntry>();
        foreach (var item in items)
            dict.TryAdd(item.ItemId, item);
        return dict;
    }

    [Fact]
    public void SearchArray_RanksExactIdBeforePrefixBeforeSubstringAndPreservesCatalogOrderTieBreak()
    {
        var catalog = new[]
        {
            Entry(1420, "Beta"),
            Entry(99, "Item 42 Special"),
            Entry(77, "42-Carat Gem"),
            Entry(42, "Tsai tou Vounou"),
            Entry(88, "42nd Relic")
        };
        var byId = BuildIndex(catalog);

        var results = ItemCatalogSearch.SearchArray(catalog, byId, "42", 10);

        Assert.Equal(new uint[] { 42, 77, 88, 1420, 99 }, results.Select(static r => r.ItemId).ToArray());
    }

    [Fact]
    public void SearchArray_NormalizesHqItemIdOffsetForExactMatch()
    {
        var catalog = new[]
        {
            Entry(136116, "Other Brew"),
            Entry(36116, "Tsai tou Vounou")
        };
        var byId = BuildIndex(catalog);

        var withIndex = ItemCatalogSearch.SearchArray(catalog, byId, "1036116", 10);
        var withoutIndex = ItemCatalogSearch.SearchArray(catalog, byId: null, "1036116", 10);

        Assert.Equal(36116u, Assert.Single(withIndex).ItemId);
        Assert.Equal(36116u, Assert.Single(withoutIndex).ItemId);
    }

    [Fact]
    public void SearchArray_FallbackExactIdLookupWorksWhenByIdIsNull()
    {
        var catalog = new[]
        {
            Entry(136116, "Alpha Item"),
            Entry(36116, "Target Item")
        };

        var results = ItemCatalogSearch.SearchArray(catalog, byId: null, "36116", 10);

        Assert.Equal(new uint[] { 36116, 136116 }, results.Select(static r => r.ItemId).ToArray());
    }

    [Fact]
    public void SearchArray_EmptyCatalogWithByIdStillReturnsExactIdHit()
    {
        var exact = Entry(36116, "Tsai tou Vounou", 24001, true);
        var byId = BuildIndex(exact);

        var results = ItemCatalogSearch.SearchArray([], byId, "36116", 20);
        var hqResults = ItemCatalogSearch.SearchArray([], byId, "1036116", 20);
        var textResults = ItemCatalogSearch.SearchArray([], byId, "Tsai", 20);

        Assert.Equal(exact, Assert.Single(results));
        Assert.Equal(exact, Assert.Single(hqResults));
        Assert.Empty(textResults);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void SearchArray_NullOrEmptyOrWhitespaceQuery_ReturnsEmpty(string? query)
    {
        var catalog = new[] { Entry(1, "Potion") };
        var results = ItemCatalogSearch.SearchArray(catalog, BuildIndex(catalog), query, 10);
        Assert.Empty(results);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void SearchArray_ZeroOrNegativeLimit_ReturnsEmptyWithoutThrowing(int limit)
    {
        var catalog = new[] { Entry(36116, "Tsai tou Vounou") };
        var results = ItemCatalogSearch.SearchArray(catalog, BuildIndex(catalog), "36116", limit);
        Assert.Empty(results);
    }

    [Fact]
    public void SearchArray_EnforcesLimitAcrossTiers()
    {
        var catalog = new[]
        {
            Entry(100, "42 First Prefix"),
            Entry(101, "42 Second Prefix"),
            Entry(1420, "Numeric Substring"),
            Entry(42, "Exact Target")
        };
        var byId = BuildIndex(catalog);

        var limit1 = ItemCatalogSearch.SearchArray(catalog, byId, "42", 1);
        var limit2 = ItemCatalogSearch.SearchArray(catalog, byId, "42", 2);
        var limit3 = ItemCatalogSearch.SearchArray(catalog, byId, "42", 3);

        Assert.Equal(new uint[] { 42 }, limit1.Select(static r => r.ItemId).ToArray());
        Assert.Equal(new uint[] { 42, 100 }, limit2.Select(static r => r.ItemId).ToArray());
        Assert.Equal(new uint[] { 42, 100, 101 }, limit3.Select(static r => r.ItemId).ToArray());
    }

    [Fact]
    public void SearchArray_CaseInsensitiveNameMatchingAndLeadingTrailingTrim()
    {
        var catalog = new[]
        {
            Entry(2, "Iced Tsai"),
            Entry(1, "Tsai tou Vounou")
        };

        var results = ItemCatalogSearch.SearchArray(catalog, byId: null, "  tsai  ", 10);

        Assert.Equal(new uint[] { 1, 2 }, results.Select(static r => r.ItemId).ToArray());
    }

    [Fact]
    public void SearchArray_QueryZeroOrNormalizedZero_DoesNotReturnZeroIdExactMatch()
    {
        var catalog = new[]
        {
            Entry(0, "Sentinel"),
            Entry(55, "0-Grade Tonic")
        };
        var byId = BuildIndex(catalog);

        // Cold-cache byId lookup must never emit a Tier 1 exact hit for ItemId 0.
        Assert.Empty(ItemCatalogSearch.SearchArray([], byId, "0", 10));
        Assert.Empty(ItemCatalogSearch.SearchArray([], byId, "1000000", 10));

        // With catalog present, "0" must never return ItemId 0 while still matching valid items like "0-Grade Tonic".
        var zeroResults = ItemCatalogSearch.SearchArray(catalog, byId, "0", 10);
        Assert.Equal(new uint[] { 55 }, zeroResults.Select(static r => r.ItemId).ToArray());

        // "1000000" normalizes to 0 and must not match ItemId 0 at all.
        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, "1000000", 10));
    }

    [Fact]
    public void SearchArray_ExcludesZeroIdSentinelEntries_EvenWhenTier1ExactMatchSucceeds()
    {
        var catalog = new[]
        {
            Entry(42, "Target Item"),
            Entry(0, "42 Zero Prefix"),
            Entry(0, "Sub 42 Zero"),
            Entry(77, "42 Valid Prefix"),
            Entry(88, "Valid 42 Substring")
        };
        var byId = BuildIndex(catalog);

        var withIndex = ItemCatalogSearch.SearchArray(catalog, byId, "42", 10);
        var withoutIndex = ItemCatalogSearch.SearchArray(catalog, byId: null, "42", 10);

        Assert.Equal(new uint[] { 42, 77, 88 }, withIndex.Select(static r => r.ItemId).ToArray());
        Assert.Equal(new uint[] { 42, 77, 88 }, withoutIndex.Select(static r => r.ItemId).ToArray());

        // HQ-normalized exact match must likewise exclude ItemId == 0 entries matching the raw query string.
        var hqCatalog = new[]
        {
            Entry(42, "Target Item"),
            Entry(0, "1000042 Zero Prefix"),
            Entry(0, "Sub 1000042 Zero")
        };
        var hqResults = ItemCatalogSearch.SearchArray(hqCatalog, BuildIndex(hqCatalog), "1000042", 10);
        Assert.Equal(new uint[] { 42 }, hqResults.Select(static r => r.ItemId).ToArray());

        // Malformed byId entry whose payload has ItemId == 0 must also be rejected in Tier 1.
        var corruptById = new Dictionary<uint, ItemSearchEntry>
        {
            [42] = Entry(0, "Corrupt Sentinel")
        };
        var corruptCatalog = new[]
        {
            Entry(0, "42 Zero Prefix"),
            Entry(77, "42 Valid Prefix")
        };
        var corruptResults = ItemCatalogSearch.SearchArray(corruptCatalog, corruptById, "42", 10);
        Assert.Equal(new uint[] { 77 }, corruptResults.Select(static r => r.ItemId).ToArray());
    }

    [Fact]
    public void SearchArray_OverflowNumericQuery_DoesNotThrowAndMatchesByName()
    {
        const string huge = "99999999999999999999";
        var catalog = new[]
        {
            Entry(1, $"Prototype {huge} Core"),
            Entry(2, "Potion")
        };

        var results = ItemCatalogSearch.SearchArray(catalog, BuildIndex(catalog), huge, 10);

        Assert.Equal(1u, Assert.Single(results).ItemId);
    }

    [Fact]
    public void SearchArray_DeduplicatesDuplicateItemIdsAcrossTiers()
    {
        var catalog = new[]
        {
            Entry(42, "42 Exact"),
            Entry(77, "42 Prefix First"),
            Entry(77, "42 Prefix Duplicate"),
            Entry(77, "Contains 42 Substring"),
            Entry(99, "Contains 42 A"),
            Entry(99, "Contains 42 B")
        };
        var byId = BuildIndex(catalog);

        var results = ItemCatalogSearch.SearchArray(catalog, byId, "42", 10);

        Assert.Equal(new uint[] { 42, 77, 99 }, results.Select(static r => r.ItemId).ToArray());
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("36116", true)]
    [InlineData("1036116", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(" 123", false)]
    [InlineData("123 ", false)]
    [InlineData("+123", false)]
    [InlineData("-123", false)]
    [InlineData("12a3", false)]
    [InlineData("\u0661\u0662", false)]
    [InlineData("\uFF11\uFF12", false)]
    public void IsAllAsciiDigits_HandlesAsciiNonAsciiSignsWhitespaceAndEmpty(string? text, bool expected)
    {
        Assert.Equal(expected, ItemCatalogSearch.IsAllAsciiDigits(text));
    }
}
