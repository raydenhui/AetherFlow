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
}
