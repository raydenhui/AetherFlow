using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class GuildLeveEntryResolverTests
{
    private static readonly Dictionary<uint, LeveMetadata> SampleById = new()
    {
        [88] = new LeveMetadata(88, "Out to Sea", 20),
        [1658] = new LeveMetadata(1658, "The Mountain Steeped", 88),
        [1659] = new LeveMetadata(1659, "Practical Command", 88)
    };

    private static readonly Dictionary<string, LeveMetadata> SampleByTitle = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Out to Sea"] = SampleById[88],
        ["The Mountain Steeped"] = SampleById[1658],
        ["Practical Command"] = SampleById[1659]
    };

    private static LeveMetadata? LookupById(uint id)
        => SampleById.TryGetValue(id, out var meta)
            ? meta
            : new LeveMetadata(id, $"Leve #{id}", 0);

    private static bool LookupByTitle(string? title, out LeveMetadata meta)
    {
        if (!string.IsNullOrWhiteSpace(title) && SampleByTitle.TryGetValue(title.Trim(), out meta))
            return true;

        meta = default;
        return false;
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("Leve #1658", true)]
    [InlineData("  Leve #0  ", true)]
    [InlineData("The Mountain Steeped", false)]
    [InlineData("leve #1658", false)]
    public void IsPlaceholderTitle_IdentifiesBlankAndFallbackTitles(string? input, bool expected)
    {
        Assert.Equal(expected, GuildLeveEntryResolver.IsPlaceholderTitle(input));
    }

    [Fact]
    public void TryResolveOpenEntry_ValidIdMatchingVisibleText_ReturnsCanonicalMetadataWithoutTitleFallback()
    {
        var titleLookupCalled = false;
        bool TrackTitleLookup(string? title, out LeveMetadata meta)
        {
            titleLookupCalled = true;
            return LookupByTitle(title, out meta);
        }

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1658, "  the mountain steeped  "),
            LookupById,
            TrackTitleLookup,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.False(titleLookupCalled);
        Assert.Equal(1658u, id);
        Assert.Equal("The Mountain Steeped", title);
        Assert.Equal(88, level);
    }

    [Fact]
    public void TryResolveOpenEntry_BogusIdWithConflictingTitle_RecoversTrueLeveViaTitleFallback()
    {
        // Case 2: bogus UIntValues slot 88 ("Out to Sea") disagrees with visible text "The Mountain Steeped".
        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(88, "The Mountain Steeped"),
            LookupById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(1658u, id);
        Assert.Equal("The Mountain Steeped", title);
        Assert.Equal(88, level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryResolveOpenEntry_PlaceholderOrNullMetaWithVisibleText_RecoversTrueLeveViaTitleFallback(bool returnNull)
    {
        // Case 3: out-of-range bogus slot returning placeholder "Leve #99999" or null.
        Func<uint, LeveMetadata?> resolveById = returnNull
            ? _ => null
            : id => new LeveMetadata(id, $"Leve #{id}", 0);

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(99999, "The Mountain Steeped"),
            resolveById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(1658u, id);
        Assert.Equal("The Mountain Steeped", title);
        Assert.Equal(88, level);
    }

    [Fact]
    public void TryResolveOpenEntry_ConflictingRealTitleAndMissedTitleLookup_RejectsBogusIdToZero()
    {
        // Case 4: rawId 88 resolves to real leve "Out to Sea", contradicting visible text; title lookup fails.
        // Must NOT accept wrong leve #88.
        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(88, "Unknown Decorated Row"),
            LookupById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(0u, id);
        Assert.Equal("Unknown Decorated Row", title);
        Assert.Equal(0, level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryResolveOpenEntry_UnloadedSheetWithVisibleText_PreservesRawIdAndVisibleText(bool returnNull)
    {
        // Case 5: no conflicting real Lumina title (null or placeholder) and title lookup misses.
        Func<uint, LeveMetadata?> resolveById = returnNull
            ? _ => null
            : id => new LeveMetadata(id, $"Leve #{id}", 0);

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1658, "Some Unloaded Leve"),
            resolveById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(1658u, id);
        Assert.Equal("Some Unloaded Leve", title);
        Assert.Equal(0, level);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryResolveOpenEntry_ValidIdWithBlankVisibleText_TrustsResolveByIdWithoutCallingTitleLookup(string? visibleText)
    {
        // Case 6
        var titleLookupCalled = false;
        bool TrackTitleLookup(string? t, out LeveMetadata m)
        {
            titleLookupCalled = true;
            return LookupByTitle(t, out m);
        }

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1658, visibleText!),
            LookupById,
            TrackTitleLookup,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.False(titleLookupCalled);
        Assert.Equal(1658u, id);
        Assert.Equal("The Mountain Steeped", title);
        Assert.Equal(88, level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryResolveOpenEntry_RawIdWithBlankVisibleTextAndMissingMeta_ReturnsPlaceholderTitle(bool returnNull)
    {
        // Case 7
        Func<uint, LeveMetadata?> resolveById = returnNull
            ? _ => null
            : id => new LeveMetadata(id, $"Leve #{id}", 0);

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1658, string.Empty),
            resolveById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(1658u, id);
        Assert.Equal("Leve #1658", title);
        Assert.Equal(0, level);
    }

    [Fact]
    public void TryResolveOpenEntry_ZeroRawIdWithMatchedTitle_ResolvesViaTitleLookupWithoutResolveById()
    {
        // Case 8
        var idLookupCalled = false;
        LeveMetadata? TrackIdLookup(uint id)
        {
            idLookupCalled = true;
            return LookupById(id);
        }

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, "The Mountain Steeped"),
            TrackIdLookup,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.False(idLookupCalled);
        Assert.Equal(1658u, id);
        Assert.Equal("The Mountain Steeped", title);
        Assert.Equal(88, level);
    }

    [Fact]
    public void TryResolveOpenEntry_ZeroRawIdWithUnmatchedTitle_KeepsDisplayOnlyEntry()
    {
        // Case 9
        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, "  Unmatched Leve  "),
            LookupById,
            LookupByTitle,
            out var id,
            out var title,
            out var level);

        Assert.True(ok);
        Assert.Equal(0u, id);
        Assert.Equal("Unmatched Leve", title);
        Assert.Equal(0, level);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryResolveOpenEntry_ZeroRawIdAndBlankVisibleText_ReturnsFalse(string? visibleText)
    {
        // Case 10
        var anyDelegateCalled = false;
        LeveMetadata? TrackId(uint id)
        {
            anyDelegateCalled = true;
            return LookupById(id);
        }

        bool TrackTitle(string? t, out LeveMetadata m)
        {
            anyDelegateCalled = true;
            return LookupByTitle(t, out m);
        }

        var ok = GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, visibleText!),
            TrackId,
            TrackTitle,
            out var id,
            out var title,
            out var level);

        Assert.False(ok);
        Assert.False(anyDelegateCalled);
        Assert.Equal(0u, id);
        Assert.Equal(string.Empty, title);
        Assert.Equal(0, level);
    }

    [Fact]
    public void TryResolveOpenEntry_NullDelegatesAndZeroLeveIdTitleHit_DegradeCleanly()
    {
        Assert.True(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1658, "Fallback Title"),
            resolveById: null,
            tryFindByTitle: null,
            out var id1,
            out var title1,
            out var level1));
        Assert.Equal(1658u, id1);
        Assert.Equal("Fallback Title", title1);
        Assert.Equal(0, level1);

        // Title lookup returning LeveId == 0 must be ignored.
        static bool BogusZeroTitleLookup(string? _, out LeveMetadata meta)
        {
            meta = new LeveMetadata(0, "Bogus", 99);
            return true;
        }

        Assert.True(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, "Visible Row"),
            resolveById: null,
            tryFindByTitle: BogusZeroTitleLookup,
            out var id2,
            out var title2,
            out var level2));
        Assert.Equal(0u, id2);
        Assert.Equal("Visible Row", title2);
        Assert.Equal(0, level2);

        // Title lookup returning blank title falls back to visibleText while preserving resolved ID & level.
        static bool BlankTitleHit(string? _, out LeveMetadata meta)
        {
            meta = new LeveMetadata(1658, "   ", 88);
            return true;
        }

        Assert.True(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, "Visible Row"),
            resolveById: null,
            tryFindByTitle: BlankTitleHit,
            out var id3,
            out var title3,
            out var level3));
        Assert.Equal(1658u, id3);
        Assert.Equal("Visible Row", title3);
        Assert.Equal(88, level3);
    }

    [Fact]
    public void ResolveEntries_DeduplicatesRecoveredIdsTagsAcceptedAndAppendsAcceptedOnly()
    {
        var openRaw = new RawOpenLeveEntry[]
        {
            new(0, "   "),
            new(88, "The Mountain Steeped"),       // Recovers to 1658 (accepted)
            new(1658, "The Mountain Steeped"),     // Duplicate after recovery -> skipped
            new(88, "Unknown Decorated Row"),      // Conflicting bogus ID -> display-only (0)
            new(0, "Another Unresolved Row")       // Second display-only (0) -> NOT deduped away
        };

        uint[] acceptedIds = [0, 1658, 1659, 1659, 4040];

        var entries = GuildLeveEntryResolver.ResolveEntries(
            openRaw,
            acceptedIds,
            id => SampleById.TryGetValue(id, out var m) ? m : null,
            LookupByTitle);

        Assert.Equal(5, entries.Count);

        Assert.Equal(1658u, entries[0].LeveId);
        Assert.Equal("The Mountain Steeped", entries[0].Title);
        Assert.True(entries[0].IsAccepted);
        Assert.Equal(88, entries[0].ClassJobLevel);

        Assert.Equal(0u, entries[1].LeveId);
        Assert.Equal("Unknown Decorated Row", entries[1].Title);
        Assert.False(entries[1].IsAccepted);

        Assert.Equal(0u, entries[2].LeveId);
        Assert.Equal("Another Unresolved Row", entries[2].Title);
        Assert.False(entries[2].IsAccepted);

        Assert.Equal(1659u, entries[3].LeveId);
        Assert.Equal("Practical Command", entries[3].Title);
        Assert.True(entries[3].IsAccepted);
        Assert.Equal(88, entries[3].ClassJobLevel);

        Assert.Equal(4040u, entries[4].LeveId);
        Assert.Equal("Leve #4040", entries[4].Title);
        Assert.True(entries[4].IsAccepted);
        Assert.Equal(0, entries[4].ClassJobLevel);
    }

    [Fact]
    public void ResolveEntries_HandlesNullInputsAndHonorsCancellation()
    {
        var empty = GuildLeveEntryResolver.ResolveEntries(null, null, LookupById, LookupByTitle);
        Assert.Empty(empty);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            GuildLeveEntryResolver.ResolveEntries(
                [new RawOpenLeveEntry(1658, "The Mountain Steeped")],
                null,
                LookupById,
                LookupByTitle,
                cts.Token));

        Assert.Throws<OperationCanceledException>(() =>
            GuildLeveEntryResolver.ResolveEntries(
                null,
                [1658u],
                LookupById,
                LookupByTitle,
                cts.Token));
    }
}
