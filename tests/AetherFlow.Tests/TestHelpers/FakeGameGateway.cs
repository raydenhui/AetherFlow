using AetherFlow.Core.Abstractions;

namespace AetherFlow.Tests;

internal sealed class FakeGameGateway : IGameGateway
{
    private readonly Dictionary<(uint ItemId, bool Hq), int> _items = new();
    private readonly HashSet<string> _readyAddons = new(StringComparer.OrdinalIgnoreCase);

    public GameStateSnapshot LatestSnapshot { get; set; } = new()
    {
        IsLoggedIn = true,
        TerritoryType = 962,
        Gil = 500_000,
        LeveAllowances = 3,
        AcceptedLeveQuests = 1,
        TargetDataId = 1037282,
        TargetName = "Grigge",
        PlayerPosition = new Vec3(10, 0, 10)
    };

    public bool FailNextInteract { get; set; }
    public int RemainingInteractFailures { get; set; }
    public bool AutoOpenInteractAddons { get; set; } = true;
    public int TalkAdvancesBeforeClose { get; set; } = 1;
    public Func<string, string?, int?, MenuSelectResult>? SelectMenuHandler { get; set; }
    public bool SelectYesNoResult { get; set; } = true;
    public bool LeveActionResult { get; set; } = true;
    public bool JournalActionResult { get; set; } = true;
    public Func<string, int, bool>? IsAddonReadyHandler { get; set; }
    public Func<uint, CancellationToken, Task<bool>>? InteractOverrideAsync { get; set; }
    public Action<string>? OnAddonClosed { get; set; }
    public Func<IReadOnlyList<string>, int>? CloseAddonsOverride { get; set; }

    public int InteractCalls { get; private set; }
    public int TalkAdvanceCalls { get; private set; }
    public int SelectMenuCalls { get; private set; }
    public int SelectYesNoCalls { get; private set; }
    public int LeveActionCalls { get; private set; }
    public int JournalActionCalls { get; private set; }
    public int HandOverCalls { get; private set; }
    public int LeveCompleteCalls { get; private set; }
    public int CloseAddonsCalls { get; private set; }
    public int AddonReadyPolls { get; private set; }
    public int GetItemCountCalls { get; private set; }

    public List<string> ClosedAddons { get; } = [];
    public (string AddonName, string? Pattern, int? FallbackIndex)? LastSelectMenuArgs { get; private set; }
    public (bool Accept, string? PromptContains, bool SkipIfClosed)? LastYesNoArgs { get; private set; }
    public (string Mode, uint LeveId, string? TitleContains)? LastLeveArgs { get; private set; }
    public string? LastJournalAction { get; private set; }
    public CapturedNpcInfo? TargetNpc { get; set; } = new(1037282, "Grigge", 2.1f, new Vec3(10, 0, 12));

    public void SetItemCount(uint itemId, bool hq, int count) => _items[(itemId, hq)] = count;
    public void OpenAddon(string name) => _readyAddons.Add(name);
    public void CloseAddon(string name) => _readyAddons.Remove(name);

    public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        GetItemCountCalls++;
        if (hqOnly)
            return Task.FromResult(_items.TryGetValue((itemId, true), out var hq) ? hq : 0);

        var nq = _items.TryGetValue((itemId, false), out var n) ? n : 0;
        var h = _items.TryGetValue((itemId, true), out var q) ? q : 0;
        return Task.FromResult(nq + h);
    }

    public async Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        InteractCalls++;

        if (InteractOverrideAsync is not null)
            return await InteractOverrideAsync(dataId, ct).ConfigureAwait(false);

        if (FailNextInteract)
        {
            FailNextInteract = false;
            return false;
        }

        if (RemainingInteractFailures > 0)
        {
            RemainingInteractFailures--;
            return false;
        }

        if (AutoOpenInteractAddons)
        {
            _readyAddons.Add("SelectString");
            _readyAddons.Add("Request");
        }
        return true;
    }

    public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AddonReadyPolls++;
        if (IsAddonReadyHandler is not null)
            return Task.FromResult(IsAddonReadyHandler(addonName, AddonReadyPolls));
        return Task.FromResult(_readyAddons.Contains(addonName));
    }

    public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TalkAdvanceCalls++;
        if (TalkAdvanceCalls >= TalkAdvancesBeforeClose)
            _readyAddons.Remove("Talk");
        return Task.FromResult(true);
    }

    public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SelectMenuCalls++;
        LastSelectMenuArgs = (addonName, textPattern, fallbackIndex);
        if (SelectMenuHandler is not null)
            return Task.FromResult(SelectMenuHandler(addonName, textPattern, fallbackIndex));

        _readyAddons.Remove(addonName);
        return Task.FromResult(new MenuSelectResult(true, textPattern ?? "Option 0", fallbackIndex ?? 0));
    }

    public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SelectYesNoCalls++;
        LastYesNoArgs = (accept, promptContains, skipIfAlreadyClosed);
        if (SelectYesNoResult)
            _readyAddons.Remove("SelectYesno");
        return Task.FromResult(SelectYesNoResult);
    }

    public List<CapturedLeveEntry> OpenLeves { get; } = [];
    public CapturedMenuInfo? OpenMenu { get; set; }
    public bool EnforceLeveTitleMatch { get; set; }
    public uint LastAcceptedLeveId { get; private set; }

    public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LeveActionCalls++;
        LastLeveArgs = (mode, leveId, titleContains);
        if (!LeveActionResult)
            return Task.FromResult(false);

        if (string.Equals(mode, "complete", StringComparison.OrdinalIgnoreCase))
        {
            LeveCompleteCalls++;
            LatestSnapshot = LatestSnapshot with { LeveAllowances = Math.Max(0, LatestSnapshot.LeveAllowances - 1) };
            _readyAddons.Remove("JournalResult");
            return Task.FromResult(true);
        }

        if (string.Equals(mode, "accept", StringComparison.OrdinalIgnoreCase))
        {
            if (leveId == 0 && !string.IsNullOrWhiteSpace(titleContains) && (OpenLeves.Count > 0 || EnforceLeveTitleMatch))
            {
                if (!AetherFlow.Core.Nodes.LeveActionNodeHandler.TryMatchOpenLeveId(OpenLeves, titleContains, out var matchedId))
                    return Task.FromResult(false);

                LastAcceptedLeveId = matchedId;
                return Task.FromResult(true);
            }

            LastAcceptedLeveId = leveId;
        }

        return Task.FromResult(true);
    }

    public Task<bool> JournalActionAsync(string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        JournalActionCalls++;
        LastJournalAction = action;
        if (!JournalActionResult)
            return Task.FromResult(false);

        switch (action.Trim().ToLowerInvariant())
        {
            case "complete":
                if (!_readyAddons.Remove("JournalResult"))
                    return Task.FromResult(false);
                LeveCompleteCalls++;
                LatestSnapshot = LatestSnapshot with { LeveAllowances = Math.Max(0, LatestSnapshot.LeveAllowances - 1) };
                return Task.FromResult(true);

            case "accept":
                return Task.FromResult(_readyAddons.Remove("JournalAccept"));

            case "decline":
                return Task.FromResult(_readyAddons.Remove("JournalResult") || _readyAddons.Remove("JournalAccept"));

            default:
                return Task.FromResult(false);
        }
    }

    public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (itemId, hqOnly);
        var current = _items.TryGetValue(key, out var c) ? c : 0;
        if (current < quantity) return Task.FromResult(false);
        _items[key] = current - quantity;
        HandOverCalls++;
        _readyAddons.Remove("Request");
        _readyAddons.Add("JournalResult");
        return Task.FromResult(true);
    }

    public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CloseAddonsCalls++;
        if (CloseAddonsOverride is not null)
            return Task.FromResult(CloseAddonsOverride(addonNames));

        var closedThisPass = new List<string>();
        foreach (var name in addonNames)
        {
            ClosedAddons.Add(name);
            if (_readyAddons.Remove(name))
                closedThisPass.Add(name);
        }

        // Fire reopen callbacks after the frame pass finishes, matching real FFXIV where
        // closing GuildLeve reopens SelectString on a later frame rather than synchronously.
        foreach (var name in closedThisPass)
            OnAddonClosed?.Invoke(name);

        return Task.FromResult(closedThisPass.Count);
    }

    public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct) => Task.FromResult(TargetNpc);

    public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(_readyAddons.ToArray());

    public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(OpenMenu);
    }

    public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<CapturedLeveEntry>>(OpenLeves.ToArray());
    }

    public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var totals = new Dictionary<uint, (int Nq, int Hq)>();
        foreach (var ((rawId, isHq), qty) in _items)
        {
            if (qty <= 0) continue;
            var baseId = AetherFlow.Core.Model.WorkflowItemExtractor.NormalizeItemId(rawId);
            if (baseId == 0) continue;
            totals.TryGetValue(baseId, out var cur);
            totals[baseId] = isHq ? (cur.Nq, cur.Hq + qty) : (cur.Nq + qty, cur.Hq);
        }

        var result = new List<CapturedInventoryItem>(totals.Count);
        foreach (var (id, (nq, hq)) in totals)
        {
            var meta = SearchCatalog.FirstOrDefault(e => e.ItemId == id);
            result.Add(new CapturedInventoryItem(
                id,
                meta?.Name ?? $"Item #{id}",
                nq,
                hq,
                meta?.CanBeHq ?? hq > 0));
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<CapturedInventoryItem>>(result);
    }

    public IReadOnlyList<uint> LastPinnedItemIds { get; private set; } = [];
    public IReadOnlyList<uint> LastAutoDiscoveredItemIds { get; private set; } = [];
    public int SetWatchedItemsCalls { get; private set; }
    public List<ItemSearchEntry> SearchCatalog { get; } =
    [
        new(36116, "Tsai tou Vounou", 24001, true),
        new(36117, "Carrot Nibbles", 24002, true),
        new(2, "Fire Shard", 20001, false),
        new(3, "Ice Shard", 20002, false),
        new(19904, "Commanding Craftsman's Syrup", 24003, true)
    ];

    public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds)
    {
        SetWatchedItemsCalls++;
        LastPinnedItemIds = pinnedIds.ToArray();
        LastAutoDiscoveredItemIds = autoDiscoveredIds.ToArray();

        var watchList = AetherFlow.Core.Model.WorkflowItemExtractor.BuildWatchList(pinnedIds, autoDiscoveredIds);
        var snapshots = new List<WatchedItemSnapshot>(watchList.Count);
        foreach (var entry in watchList)
        {
            var nq = _items.TryGetValue((entry.ItemId, false), out var n) ? n : 0;
            var hq = _items.TryGetValue((entry.ItemId, true), out var h) ? h : 0;
            var match = SearchCatalog.FirstOrDefault(e => e.ItemId == entry.ItemId);
            var name = match?.Name ?? $"Item #{entry.ItemId}";
            snapshots.Add(new WatchedItemSnapshot(
                entry.ItemId,
                name,
                nq,
                hq,
                nq + hq,
                entry.IsPinned,
                entry.IsAutoDiscovered));
        }

        LatestSnapshot = LatestSnapshot with { WatchedItems = snapshots };
    }

    public Dictionary<string, string> LuminaSheetRefs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ResolveLuminaSheetRef(string sheetRef)
        => LuminaSheetRefs.TryGetValue(sheetRef, out var val) ? val : null;

    public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var q = (query ?? string.Empty).Trim();
        var cap = Math.Clamp(limit, 1, 100);
        if (q.Length == 0)
            return Task.FromResult<IReadOnlyList<ItemSearchEntry>>(SearchCatalog.Take(cap).ToArray());

        var results = new List<ItemSearchEntry>();
        if (uint.TryParse(q, out var exactId))
        {
            var normId = AetherFlow.Core.Model.WorkflowItemExtractor.NormalizeItemId(exactId);
            foreach (var entry in SearchCatalog)
            {
                if (entry.ItemId == normId)
                {
                    results.Add(entry);
                    break;
                }
            }
        }

        foreach (var entry in SearchCatalog)
        {
            if (results.Count >= cap)
                break;
            if (results.Any(e => e.ItemId == entry.ItemId))
                continue;
            if (entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                entry.ItemId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(entry);
            }
        }

        return Task.FromResult<IReadOnlyList<ItemSearchEntry>>(results);
    }
}
