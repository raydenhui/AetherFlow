using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Nodes;

/// <summary>
/// Raw leaf row read from the FFXIV GuildLeve tree list on the main thread.
/// </summary>
public readonly record struct RawOpenLeveEntry(uint RawLeveId, string VisibleText);

/// <summary>
/// Localized metadata returned by a Lumina Leve sheet lookup.
/// </summary>
public readonly record struct LeveMetadata(uint LeveId, string Title, int ClassJobLevel);

/// <summary>
/// Lookup delegate matching <c>ItemMetadataCache.TryFindLeveByTitle</c>.
/// </summary>
public delegate bool TryFindLeveByTitleDelegate(string? visibleTitle, out LeveMetadata metadata);

/// <summary>
/// Pure off-thread resolution and title cross-verification for raw GuildLeve entries.
/// Guards against bogus UIntValues slots (such as class, level, or icon IDs) misidentifying a leve.
/// </summary>
public static class GuildLeveEntryResolver
{
    public static bool IsPlaceholderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return true;

        return title.AsSpan().Trim().StartsWith("Leve #", StringComparison.Ordinal);
    }

    public static bool TryResolveOpenEntry(
        RawOpenLeveEntry raw,
        Func<uint, LeveMetadata?>? resolveById,
        TryFindLeveByTitleDelegate? tryFindByTitle,
        out uint resolvedId,
        out string title,
        out int classJobLevel)
    {
        var visibleText = (raw.VisibleText ?? string.Empty).Trim();

        if (raw.RawLeveId == 0)
        {
            if (visibleText.Length == 0)
            {
                resolvedId = 0;
                title = string.Empty;
                classJobLevel = 0;
                return false;
            }

            if (TryFindValidByTitle(visibleText, tryFindByTitle, out resolvedId, out title, out classJobLevel))
                return true;

            resolvedId = 0;
            title = visibleText;
            classJobLevel = 0;
            return true;
        }

        var meta = resolveById?.Invoke(raw.RawLeveId);
        var metaTitle = meta is { Title: not null } ? meta.Value.Title.Trim() : string.Empty;
        var hasRealMetaTitle = meta is { LeveId: > 0 } && !IsPlaceholderTitle(metaTitle);

        if (visibleText.Length == 0)
        {
            resolvedId = raw.RawLeveId;
            if (hasRealMetaTitle)
            {
                title = metaTitle;
                classJobLevel = meta!.Value.ClassJobLevel;
            }
            else
            {
                title = $"Leve #{raw.RawLeveId}";
                classJobLevel = 0;
            }

            return true;
        }

        if (hasRealMetaTitle && string.Equals(metaTitle, visibleText, StringComparison.OrdinalIgnoreCase))
        {
            resolvedId = raw.RawLeveId;
            title = metaTitle;
            classJobLevel = meta!.Value.ClassJobLevel;
            return true;
        }

        if (TryFindValidByTitle(visibleText, tryFindByTitle, out resolvedId, out title, out classJobLevel))
            return true;

        if (hasRealMetaTitle)
        {
            // Reject a raw ID whose real Lumina title disagrees with the visible GuildLeve text.
            resolvedId = 0;
            title = visibleText;
            classJobLevel = 0;
            return true;
        }

        resolvedId = raw.RawLeveId;
        title = visibleText;
        classJobLevel = 0;
        return true;
    }

    public static IReadOnlyList<CapturedLeveEntry> ResolveEntries(
        IReadOnlyList<RawOpenLeveEntry>? openRaw,
        IReadOnlyList<uint>? acceptedIds,
        Func<uint, LeveMetadata?>? resolveById,
        TryFindLeveByTitleDelegate? tryFindByTitle,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var acceptedSet = new HashSet<uint>();
        if (acceptedIds is not null)
        {
            for (var i = 0; i < acceptedIds.Count; i++)
            {
                if (acceptedIds[i] != 0)
                    acceptedSet.Add(acceptedIds[i]);
            }
        }

        var seen = new HashSet<uint>();
        var results = new List<CapturedLeveEntry>((openRaw?.Count ?? 0) + acceptedSet.Count);

        if (openRaw is not null)
        {
            for (var i = 0; i < openRaw.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryResolveOpenEntry(openRaw[i], resolveById, tryFindByTitle, out var resolvedId, out var title, out var level))
                    continue;

                if (resolvedId != 0 && !seen.Add(resolvedId))
                    continue;

                results.Add(new CapturedLeveEntry(
                    resolvedId,
                    title,
                    IsAccepted: resolvedId != 0 && acceptedSet.Contains(resolvedId),
                    ClassJobLevel: level));
            }
        }

        if (acceptedIds is not null)
        {
            for (var i = 0; i < acceptedIds.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var id = acceptedIds[i];
                if (id == 0 || !seen.Add(id))
                    continue;

                var meta = resolveById?.Invoke(id);
                var metaTitle = meta is { Title: not null } ? meta.Value.Title.Trim() : string.Empty;
                var title = metaTitle.Length > 0 ? metaTitle : $"Leve #{id}";
                var level = meta is { LeveId: > 0 } && !IsPlaceholderTitle(title)
                    ? meta.Value.ClassJobLevel
                    : 0;

                results.Add(new CapturedLeveEntry(
                    id,
                    title,
                    IsAccepted: true,
                    ClassJobLevel: level));
            }
        }

        return results;
    }

    /// <summary>
    /// Selects a verified GuildLeve ID to accept from resolved entries.
    /// When <paramref name="titleContains"/> is provided, matches the first non-accepted entry with a
    /// non-zero ID whose title contains the trimmed substring (case-insensitive).
    /// When <paramref name="titleContains"/> is blank, selects the first non-accepted entry with a non-zero ID.
    /// </summary>
    public static bool TrySelectAcceptLeveId(
        IReadOnlyList<CapturedLeveEntry>? entries,
        string? titleContains,
        out uint leveId)
    {
        leveId = 0;
        if (entries is null || entries.Count == 0)
            return false;

        var filterByTitle = !string.IsNullOrWhiteSpace(titleContains);
        var needle = filterByTitle ? titleContains!.Trim() : string.Empty;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsAccepted || entry.LeveId == 0)
                continue;

            if (!filterByTitle || (!string.IsNullOrEmpty(entry.Title) && entry.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            {
                leveId = entry.LeveId;
                return true;
            }
        }

        return false;
    }

    private static bool TryFindValidByTitle(
        string visibleText,
        TryFindLeveByTitleDelegate? tryFindByTitle,
        out uint resolvedId,
        out string title,
        out int classJobLevel)
    {
        if (tryFindByTitle is not null && tryFindByTitle(visibleText, out var byTitle) && byTitle.LeveId != 0)
        {
            resolvedId = byTitle.LeveId;
            var matchedTitle = (byTitle.Title ?? string.Empty).Trim();
            title = matchedTitle.Length > 0 ? matchedTitle : visibleText;
            classJobLevel = byTitle.ClassJobLevel;
            return true;
        }

        resolvedId = 0;
        title = string.Empty;
        classJobLevel = 0;
        return false;
    }
}
