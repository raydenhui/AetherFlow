using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using Lumina.Excel.Sheets;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Thread-safe Lumina Item sheet cache. Resolves item names off-thread and serves
/// zero-disk-I/O lock-free catalog searches for both ImGui Draw() and WebSocket RPCs.
/// Keeps Lumina strictly confined to AetherFlow.Plugin.
/// </summary>
public sealed class ItemMetadataCache
{
    private readonly IDataManager _dataManager;
    private readonly ConcurrentDictionary<uint, ItemSearchEntry> _byId = new();
    private readonly object _buildLock = new();
    private ItemSearchEntry[]? _catalog;
    private int _catalogBuilding;

    public ItemMetadataCache(IDataManager dataManager)
    {
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
    }

    public bool IsCatalogReady => Volatile.Read(ref _catalog) is not null;

    /// <summary>
    /// Starts building the searchable in-memory item catalog on a background thread once.
    /// Safe to call from ImGui Draw() without blocking or performing synchronous disk I/O.
    /// </summary>
    public void WarmCatalogAsync()
    {
        if (Volatile.Read(ref _catalog) is not null)
            return;

        if (Interlocked.CompareExchange(ref _catalogBuilding, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                BuildCatalog();
            }
            catch
            {
                Interlocked.Exchange(ref _catalogBuilding, 0);
            }
        });
    }

    /// <summary>
    /// Resolves metadata for a single item ID off-thread. Unknown Lumina rows return "Item #&lt;id&gt;".
    /// </summary>
    public ItemSearchEntry ResolveItem(uint rawItemId)
    {
        var itemId = WorkflowItemExtractor.NormalizeItemId(rawItemId);
        if (itemId == 0)
            return new ItemSearchEntry(0, "Item #0", 0, false);

        if (_byId.TryGetValue(itemId, out var cached))
            return cached;

        ItemSearchEntry resolved;
        try
        {
            var sheet = _dataManager.GetExcelSheet<Item>();
            if (sheet is not null && sheet.TryGetRow(itemId, out var row))
            {
                var name = row.Name.ExtractText().Trim();
                if (string.IsNullOrEmpty(name))
                    name = $"Item #{itemId}";

                resolved = new ItemSearchEntry(itemId, name, row.Icon, row.CanBeHq);
            }
            else
            {
                resolved = new ItemSearchEntry(itemId, $"Item #{itemId}", 0, false);
            }
        }
        catch
        {
            resolved = new ItemSearchEntry(itemId, $"Item #{itemId}", 0, false);
        }

        _byId.TryAdd(itemId, resolved);
        return resolved;
    }

    public string GetItemName(uint rawItemId) => ResolveItem(rawItemId).Name;

    /// <summary>
    /// Non-blocking lock-free search over the cached catalog for ImGui Draw().
    /// If the catalog is still warming up, kicks off WarmCatalogAsync() and returns any cached ID hit.
    /// </summary>
    public IReadOnlyList<ItemSearchEntry> SearchCached(string? query, int limit = 20)
    {
        var cap = Math.Clamp(limit, 1, 100);
        var catalog = Volatile.Read(ref _catalog);
        if (catalog is null)
        {
            WarmCatalogAsync();
            var trimmed = (query ?? string.Empty).Trim();
            if (uint.TryParse(trimmed, out var rawId))
            {
                var normId = WorkflowItemExtractor.NormalizeItemId(rawId);
                if (normId != 0 && _byId.TryGetValue(normId, out var hit))
                    return [hit];
            }
            return [];
        }

        return SearchArray(catalog, query, cap);
    }

    /// <summary>
    /// Off-thread item search for WebSocket RPCs (`game.searchItems`), waiting for catalog build if needed.
    /// Zero main-thread cost.
    /// </summary>
    public Task<IReadOnlyList<ItemSearchEntry>> SearchAsync(string? query, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cap = Math.Clamp(limit, 1, 100);
        var existing = Volatile.Read(ref _catalog);
        if (existing is not null)
            return Task.FromResult<IReadOnlyList<ItemSearchEntry>>(SearchArray(existing, query, cap));

        return Task.Run<IReadOnlyList<ItemSearchEntry>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var built = BuildCatalog();
            ct.ThrowIfCancellationRequested();
            return SearchArray(built, query, cap);
        }, ct);
    }

    private ItemSearchEntry[] BuildCatalog()
    {
        var existing = Volatile.Read(ref _catalog);
        if (existing is not null)
            return existing;

        lock (_buildLock)
        {
            existing = Volatile.Read(ref _catalog);
            if (existing is not null)
                return existing;

            var list = new List<ItemSearchEntry>(40_000);
            var sheet = _dataManager.GetExcelSheet<Item>();
            if (sheet is not null)
            {
                foreach (var row in sheet)
                {
                    if (row.RowId == 0)
                        continue;

                    var name = row.Name.ExtractText().Trim();
                    if (string.IsNullOrEmpty(name))
                        continue;

                    var entry = new ItemSearchEntry(row.RowId, name, row.Icon, row.CanBeHq);
                    list.Add(entry);
                    _byId.TryAdd(row.RowId, entry);
                }
            }

            var array = list.ToArray();
            Volatile.Write(ref _catalog, array);
            return array;
        }
    }

    private IReadOnlyList<ItemSearchEntry> SearchArray(ItemSearchEntry[] catalog, string? rawQuery, int limit)
    {
        var q = (rawQuery ?? string.Empty).Trim();
        if (q.Length == 0)
            return [];

        var results = new List<ItemSearchEntry>(Math.Min(limit, 32));
        var isAllDigits = IsAllAsciiDigits(q);
        uint exactMatchId = 0;

        if (isAllDigits && uint.TryParse(q, out var parsedId))
        {
            var normId = WorkflowItemExtractor.NormalizeItemId(parsedId);
            if (normId != 0 && _byId.TryGetValue(normId, out var exact))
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
            if (entry.ItemId == exactMatchId)
                continue;

            if (entry.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                results.Add(entry);
        }

        // Then substring matches by name, or zero-alloc numeric ID substring when query is all ASCII digits.
        if (results.Count < limit)
        {
            var prefixCount = results.Count;
            Span<char> idBuf = stackalloc char[16];
            var qSpan = q.AsSpan();

            for (var i = 0; i < catalog.Length && results.Count < limit; i++)
            {
                var entry = catalog[i];
                if (entry.ItemId == exactMatchId)
                    continue;

                if (entry.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                var matched = entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!matched && isAllDigits && entry.ItemId.TryFormat(idBuf, out var idLen))
                    matched = idBuf[..idLen].Contains(qSpan, StringComparison.Ordinal);

                if (matched)
                {
                    var dup = false;
                    for (var j = 0; j < prefixCount; j++)
                    {
                        if (results[j].ItemId == entry.ItemId)
                        {
                            dup = true;
                            break;
                        }
                    }

                    if (!dup)
                        results.Add(entry);
                }
            }
        }

        return results;
    }

    private static bool IsAllAsciiDigits(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if ((uint)(text[i] - '0') > 9u)
                return false;
        }
        return text.Length > 0;
    }
}
