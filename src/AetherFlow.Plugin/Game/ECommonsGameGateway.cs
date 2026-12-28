using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Sole owner of ECommons and FFXIVClientStructs game interaction.
/// - Publishes a lightweight immutable GameStateSnapshot via Volatile.Write at <= 20 Hz (< 0.05 ms).
/// - Polls watched inventory items at 4 Hz via single-pass bag + crystal scans with zero steady-state allocations.
/// - Marshals off-thread async requests onto IFramework.Update via MainThreadMicroDispatcher
///   (<= 2 micro-operations OR 0.5 ms per frame, RunContinuationsAsynchronously, clean dispose cancellation).
/// </summary>
public sealed unsafe class ECommonsGameGateway : IGameGateway, IDisposable
{
    private const int SnapshotIntervalMs = 50; // 20 Hz
    private const int InventoryPollIntervalMs = 250; // 4 Hz
    private const int MaxOpsPerFrame = 2;
    private const double MaxFrameBudgetMs = 0.5;

    private sealed record WatchedItemSpec(
        uint ItemId,
        string Name,
        bool IsPinned,
        bool IsAutoDiscovered);

    private static readonly string[] TrackedAddons =
    [
        "Talk",
        "SelectString",
        "SelectIconString",
        "SelectYesno",
        "GuildLeve",
        "Request",
        "JournalResult",
        "JournalAccept",
        "Shop",
        "GrandCompanySupplyList",
        "ContentsFinderConfirm"
    ];

    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly ITargetManager _targetManager;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IAddonLifecycle _addonLifecycle;
    private readonly ItemMetadataCache _itemCache;
    private readonly AetherFlow.Core.Extensions.IExternalStateStore? _externalStateStore;

    private readonly MainThreadMicroDispatcher _dispatcher = new();
    private readonly HashSet<string> _visibleAddons = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _addonLock = new();
    private bool _addonsSeeded;

    // Off-thread published watch specs + dirty flag
    private WatchedItemSpec[] _watchSpecs = [];
    private int _watchSpecDirty;

    // Main-thread-only reusable buffers for zero-alloc 4 Hz inventory scanning
    private readonly int[] _nqBuf = new int[WorkflowItemExtractor.MaxWatchedItems];
    private readonly int[] _hqBuf = new int[WorkflowItemExtractor.MaxWatchedItems];
    private readonly Dictionary<uint, int> _idToIndex = new(WorkflowItemExtractor.MaxWatchedItems);
    private WatchedItemSpec[] _activeMainThreadSpecs = [];
    private IReadOnlyList<WatchedItemSnapshot> _lastWatchedItems = [];
    private long _lastInventoryPollTimestamp;

    private GameStateSnapshot _latestSnapshot = GameStateSnapshot.Disconnected;
    private long _lastSnapshotTimestamp;
    private int _disposed;

    public ECommonsGameGateway(
        IClientState clientState,
        IObjectTable objectTable,
        ITargetManager targetManager,
        ICondition condition,
        IGameGui gameGui,
        IAddonLifecycle addonLifecycle,
        ItemMetadataCache itemCache,
        AetherFlow.Core.Extensions.IExternalStateStore? externalStateStore = null)
    {
        _clientState = clientState;
        _objectTable = objectTable;
        _targetManager = targetManager;
        _condition = condition;
        _gameGui = gameGui;
        _addonLifecycle = addonLifecycle;
        _itemCache = itemCache;
        _externalStateStore = externalStateStore;

        foreach (var name in TrackedAddons)
        {
            _addonLifecycle.RegisterListener(AddonEvent.PostSetup, name, OnAddonSetup);
            _addonLifecycle.RegisterListener(AddonEvent.PostShow, name, OnAddonSetup);
            _addonLifecycle.RegisterListener(AddonEvent.PostHide, name, OnAddonFinalize);
            _addonLifecycle.RegisterListener(AddonEvent.PreFinalize, name, OnAddonFinalize);
        }
    }

    public GameStateSnapshot LatestSnapshot => Volatile.Read(ref _latestSnapshot);

    public MainThreadMicroDispatcher Dispatcher => _dispatcher;

    /// <summary>
    /// Updates the watched item list off-thread (resolving Lumina names off the game thread)
    /// and signals the next main-thread snapshot tick to refresh counts immediately.
    /// </summary>
    public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds)
    {
        var entries = WorkflowItemExtractor.BuildWatchList(pinnedIds, autoDiscoveredIds, WorkflowItemExtractor.MaxWatchedItems);
        var specs = entries.Count == 0
            ? []
            : new WatchedItemSpec[entries.Count];

        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            specs[i] = new WatchedItemSpec(
                e.ItemId,
                _itemCache.GetItemName(e.ItemId),
                e.IsPinned,
                e.IsAutoDiscovered);
        }

        Volatile.Write(ref _watchSpecs, specs);
        Interlocked.Exchange(ref _watchSpecDirty, 1);
    }

    public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
        => _itemCache.SearchAsync(query, limit, ct);

    public string? ResolveLuminaSheetRef(string sheetRef)
        => _itemCache.ResolveLuminaSheetRef(sheetRef);

    private static string MapClientLanguage(Dalamud.Game.ClientLanguage lang) => lang switch
    {
        Dalamud.Game.ClientLanguage.Japanese => "ja",
        Dalamud.Game.ClientLanguage.German => "de",
        Dalamud.Game.ClientLanguage.French => "fr",
        Dalamud.Game.ClientLanguage.English => "en",
        _ => lang.ToString() switch
        {
            "ChineseSimplified" => "zh-CN",
            "ChineseTraditional" => "zh-TW",
            _ => "en"
        }
    };

    /// <summary>
    /// Called once per frame on IFramework.Update. Strictly bounded to avoid ever freezing FFXIV.
    /// </summary>
    public GameStateSnapshot TickMainThread()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedMs = Stopwatch.GetElapsedTime(_lastSnapshotTimestamp, now).TotalMilliseconds;
        if (_lastSnapshotTimestamp == 0 || elapsedMs >= SnapshotIntervalMs)
        {
            _lastSnapshotTimestamp = now;
            PublishSnapshot(now);
        }

        _dispatcher.Drain(MaxOpsPerFrame, MaxFrameBudgetMs);
        return LatestSnapshot;
    }

    private void PublishSnapshot(long nowTimestamp)
    {
        if (!_clientState.IsLoggedIn || _objectTable.LocalPlayer is null)
        {
            _lastWatchedItems = [];
            _lastInventoryPollTimestamp = 0;
            Volatile.Write(ref _latestSnapshot, GameStateSnapshot.Disconnected);
            return;
        }

        var player = _objectTable.LocalPlayer;
        var pos = player.Position;
        var target = _targetManager.Target;
        var targetDist = target is not null ? Vector3.Distance(pos, target.Position) : 0f;

        long gil = 0;
        var inv = InventoryManager.Instance();
        if (inv != null)
            gil = inv->GetGil();

        var watchedItems = PollWatchedInventory(inv, nowTimestamp);

        int leveAllowances = 0;
        int acceptedLeves = 0;
        var qm = QuestManager.Instance();
        if (qm != null)
        {
            leveAllowances = qm->NumLeveAllowances;
            acceptedLeves = qm->NumAcceptedLeveQuests;
        }

        if (!_addonsSeeded)
        {
            _addonsSeeded = true;
            SeedVisibleAddonsOnMainThread();
        }

        HashSet<string> addonsCopy;
        lock (_addonLock)
            addonsCopy = new HashSet<string>(_visibleAddons, StringComparer.OrdinalIgnoreCase);

        var isMounted = IsPlayerMounted();
        var isInCutscene = _condition[ConditionFlag.OccupiedInCutSceneEvent] ||
                           _condition[ConditionFlag.WatchingCutscene] ||
                           _condition[ConditionFlag.WatchingCutscene78];
        var isBoundByDuty = _condition[ConditionFlag.BoundByDuty];
        var isDutyPopped = addonsCopy.Contains("ContentsFinderConfirm");
        var activeConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_condition[ConditionFlag.InCombat]) activeConditions.Add("InCombat");
        if (isMounted) activeConditions.Add("Mounted");
        if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]) activeConditions.Add("BetweenAreas");
        if (_condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent]) activeConditions.Add("Occupied");
        if (isInCutscene) activeConditions.Add("WatchingCutscene");
        if (isBoundByDuty) activeConditions.Add("BoundByDuty");
        if (_condition[ConditionFlag.Crafting]) activeConditions.Add("Crafting");
        if (_condition[ConditionFlag.Gathering]) activeConditions.Add("Gathering");

        var snap = new GameStateSnapshot
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            IsLoggedIn = true,
            IsBetweenAreas = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51],
            IsDead = _condition[ConditionFlag.Unconscious] || player.CurrentHp == 0,
            IsInCombat = _condition[ConditionFlag.InCombat],
            IsMounted = isMounted,
            IsOccupied = _condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent] || _condition[ConditionFlag.OccupiedInCutSceneEvent],
            IsInCutscene = isInCutscene,
            IsBoundByDuty = isBoundByDuty,
            IsDutyPopped = isDutyPopped,
            TerritoryType = _clientState.TerritoryType,
            ClientLanguage = MapClientLanguage(_clientState.ClientLanguage),
            PlayerPosition = new Vec3(pos.X, pos.Y, pos.Z),
            Gil = gil,
            LeveAllowances = leveAllowances,
            AcceptedLeveQuests = acceptedLeves,
            TargetDataId = target?.BaseId ?? 0,
            TargetName = target?.Name.TextValue ?? string.Empty,
            TargetDistance = targetDist,
            VisibleAddons = addonsCopy,
            ActiveConditions = activeConditions,
            WatchedItems = watchedItems,
            ExtensionValues = _externalStateStore?.LatestValueMap
        };

        Volatile.Write(ref _latestSnapshot, snap);
    }

    private IReadOnlyList<WatchedItemSnapshot> PollWatchedInventory(InventoryManager* inv, long nowTimestamp)
    {
        var specDirty = Interlocked.Exchange(ref _watchSpecDirty, 0) == 1;
        if (specDirty)
        {
            var nextSpecs = Volatile.Read(ref _watchSpecs);
            _activeMainThreadSpecs = nextSpecs;
            _idToIndex.Clear();
            for (var i = 0; i < nextSpecs.Length; i++)
                _idToIndex[nextSpecs[i].ItemId] = i;
        }

        var count = _activeMainThreadSpecs.Length;
        if (count == 0)
        {
            _lastWatchedItems = [];
            return _lastWatchedItems;
        }

        if (!specDirty &&
            _lastInventoryPollTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_lastInventoryPollTimestamp, nowTimestamp).TotalMilliseconds < InventoryPollIntervalMs)
        {
            return _lastWatchedItems;
        }

        _lastInventoryPollTimestamp = nowTimestamp;
        if (inv == null)
            return _lastWatchedItems;

        Array.Clear(_nqBuf, 0, count);
        Array.Clear(_hqBuf, 0, count);

        // Single-pass scan over player bags (140 slots) + crystals (18 slots) in O(158) constant time.
        ScanContainer(inv, InventoryType.Inventory1);
        ScanContainer(inv, InventoryType.Inventory2);
        ScanContainer(inv, InventoryType.Inventory3);
        ScanContainer(inv, InventoryType.Inventory4);
        ScanContainer(inv, InventoryType.Crystals);

        var unchanged = _lastWatchedItems.Count == count;
        if (unchanged)
        {
            for (var i = 0; i < count; i++)
            {
                var prev = _lastWatchedItems[i];
                var spec = _activeMainThreadSpecs[i];
                if (prev.ItemId != spec.ItemId ||
                    prev.NqCount != _nqBuf[i] ||
                    prev.HqCount != _hqBuf[i] ||
                    prev.IsPinned != spec.IsPinned ||
                    prev.IsAutoDiscovered != spec.IsAutoDiscovered ||
                    !string.Equals(prev.Name, spec.Name, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (unchanged)
            return _lastWatchedItems;

        var snapshots = new WatchedItemSnapshot[count];
        for (var i = 0; i < count; i++)
        {
            var spec = _activeMainThreadSpecs[i];
            var nq = _nqBuf[i];
            var hq = _hqBuf[i];
            snapshots[i] = new WatchedItemSnapshot(
                spec.ItemId,
                spec.Name,
                nq,
                hq,
                nq + hq,
                spec.IsPinned,
                spec.IsAutoDiscovered);
        }

        _lastWatchedItems = snapshots;
        return snapshots;
    }

    private void ScanContainer(InventoryManager* inv, InventoryType containerType)
    {
        var container = inv->GetInventoryContainer(containerType);
        if (container == null || !container->IsLoaded)
            return;

        var size = (int)container->Size;
        for (var slot = 0; slot < size; slot++)
        {
            var item = container->GetInventorySlot(slot);
            if (item == null || item->ItemId == 0 || item->Quantity <= 0)
                continue;

            var baseId = item->GetBaseItemId();
            if (!_idToIndex.TryGetValue(baseId, out var idx))
                continue;

            if (item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                _hqBuf[idx] += item->Quantity;
            else
                _nqBuf[idx] += item->Quantity;
        }
    }

    private Task<T> DispatchAsync<T>(Func<T> mainThreadFunc, CancellationToken ct)
        => _dispatcher.DispatchAsync(mainThreadFunc, ct);

    public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
    {
        var normalizedId = WorkflowItemExtractor.NormalizeItemId(itemId);
        return DispatchAsync(() =>
        {
            var inv = InventoryManager.Instance();
            if (inv == null) return 0;
            if (hqOnly)
                return inv->GetInventoryItemCount(normalizedId, isHq: true);
            return inv->GetInventoryItemCount(normalizedId, isHq: false) + inv->GetInventoryItemCount(normalizedId, isHq: true);
        }, ct);
    }

    private bool IsPlayerMounted()
        => _condition[ConditionFlag.Mounted] || _condition[ConditionFlag.RidingPillion];

    public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct)
        => DispatchAsync(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null) return false;

            Dalamud.Game.ClientState.Objects.Types.IGameObject? best = null;
            var bestDist = float.MaxValue;
            foreach (var obj in _objectTable)
            {
                if (obj.BaseId != dataId || !obj.IsTargetable) continue;
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d <= maxDistance && d < bestDist)
                {
                    best = obj;
                    bestDist = d;
                }
            }

            if (best is null) return false;

            _targetManager.Target = best;
            var ts = TargetSystem.Instance();
            if (ts == null) return false;
            ts->InteractWithObject((GameObject*)best.Address, false);
            return true;
        }, ct);

    public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct)
        => DispatchAsync(() => TryGetReadyAddon(addonName, out _), ct);

    public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct)
        => DispatchAsync(() =>
        {
            if (!TryGetReadyAddon("Talk", out var addon))
                return skipIfAlreadyClosed;
            new AddonMaster.Talk(addon).Click();
            return true;
        }, ct);

    public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct)
    {
        // Compile regex strictly off-thread before queuing on IFramework.Update.
        if (!MenuOptionMatcher.TryCompilePattern(textPattern, out var compiledRegex, out var compileError))
            return Task.FromResult(new MenuSelectResult(false, Error: compileError));

        return DispatchAsync(() =>
        {
            if (!TryGetReadyAddon(addonName, out var addon))
                return new MenuSelectResult(false, Error: $"Addon '{addonName}' is not ready.");

            if (string.Equals(addonName, "SelectIconString", StringComparison.OrdinalIgnoreCase))
            {
                var master = new AddonMaster.SelectIconString(addon);
                var entries = master.Entries;
                return SelectEntry(entries.Select(e => (e.Text ?? string.Empty, (Action)e.Select)).ToList(), compiledRegex, textPattern, fallbackIndex);
            }
            if (string.Equals(addonName, "SelectString", StringComparison.OrdinalIgnoreCase))
            {
                var master = new AddonMaster.SelectString(addon);
                var entries = master.Entries;
                return SelectEntry(entries.Select(e => (e.Text ?? string.Empty, (Action)e.Select)).ToList(), compiledRegex, textPattern, fallbackIndex);
            }
            return new MenuSelectResult(false, Error: $"Unsupported menu addon '{addonName}'.");
        }, ct);
    }

    private static MenuSelectResult SelectEntry(
        List<(string Text, Action Select)> entries,
        Regex? compiledRegex,
        string? rawPattern,
        int? fallbackIndex)
    {
        var texts = new string?[entries.Count];
        for (var i = 0; i < entries.Count; i++)
            texts[i] = entries[i].Text;

        var res = MenuOptionMatcher.MatchEntry(texts, compiledRegex, rawPattern, fallbackIndex, out var chosenIdx);
        if (res.Success && chosenIdx >= 0 && chosenIdx < entries.Count)
            entries[chosenIdx].Select();
        return res;
    }

    public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
        => DispatchAsync(() =>
        {
            if (!TryGetReadyAddon("SelectYesno", out var addon))
                return skipIfAlreadyClosed;

            var master = new AddonMaster.SelectYesno(addon);
            if (!string.IsNullOrWhiteSpace(promptContains) &&
                !(master.Text ?? string.Empty).Contains(promptContains, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (accept) master.Yes();
            else master.No();
            return true;
        }, ct);

    public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
    {
        var normalizedMode = mode.ToLowerInvariant();
        if (normalizedMode == "accept" && leveId == 0 && !string.IsNullOrWhiteSpace(titleContains))
            return GatewayAsyncHelper.AcceptLeveByTitleAsync(this, titleContains, ct);

        return DispatchAsync(() => ExecuteLeveActionOnMainThread(normalizedMode, leveId), ct);
    }

    internal Task<bool> FireAcceptLeveOnMainThreadAsync(uint leveId, CancellationToken ct)
        => DispatchAsync(() => ExecuteLeveActionOnMainThread("accept", leveId), ct);

    private bool ExecuteLeveActionOnMainThread(string normalizedMode, uint leveId)
    {
        switch (normalizedMode)
        {
            case "complete":
                if (!TryGetReadyAddon("JournalResult", out var jr)) return false;
                new AddonMaster.JournalResult(jr).Complete();
                return true;

            case "close":
                if (!TryGetReadyAddon("GuildLeve", out var glClose)) return true;
                glClose->Close(true);
                return true;

            case "accept":
                if (!TryGetReadyAddon("GuildLeve", out var gl)) return false;
                var targetId = leveId;
                if (targetId == 0)
                {
                    var openRaw = ReadOpenGuildLeveEntriesOnMainThread((AddonGuildLeve*)gl);
                    if (openRaw.Count > 0 && openRaw[0].LeveId > 0)
                        targetId = openRaw[0].LeveId;
                }
                ECommons.Automation.Callback.Fire(gl, true, 3, (int)targetId);
                return true;

            default:
                return false;
        }
    }

    public Task<bool> JournalActionAsync(string action, CancellationToken ct)
        => DispatchAsync(() =>
        {
            switch (action.Trim().ToLowerInvariant())
            {
                case "complete":
                    if (!TryGetReadyAddon("JournalResult", out var jrComplete)) return false;
                    new AddonMaster.JournalResult(jrComplete).Complete();
                    return true;

                case "accept":
                    if (!TryGetReadyAddon("JournalAccept", out var jaAccept)) return false;
                    new AddonMaster.JournalAccept(jaAccept).Accept();
                    return true;

                case "decline":
                    if (TryGetReadyAddon("JournalResult", out var jrDecline))
                    {
                        new AddonMaster.JournalResult(jrDecline).Decline();
                        return true;
                    }
                    if (TryGetReadyAddon("JournalAccept", out var jaDecline))
                    {
                        new AddonMaster.JournalAccept(jaDecline).Decline();
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }, ct);

    public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
    {
        var normalizedItemId = WorkflowItemExtractor.NormalizeItemId(itemId);
        return GatewayAsyncHelper.HandOverItemAsync(this, normalizedItemId, hqOnly, quantity, ct);
    }

    internal Task<HandOverAttempt> FillAndTryHandOverAsync(uint normalizedItemId, bool hqOnly, int quantity, CancellationToken ct)
        => DispatchAsync(() => FillAndTryHandOverOnMainThread(normalizedItemId, hqOnly, quantity), ct);

    internal Task<bool> TrySubmitReadyHandOverAsync(CancellationToken ct)
        => DispatchAsync(TrySubmitReadyHandOverOnMainThread, ct);

    private bool TrySubmitReadyHandOverOnMainThread()
    {
        if (!TryGetReadyAddon("Request", out var addon))
            return false;

        var master = new AddonMaster.Request(addon);
        if (!master.IsHandOverEnabled)
            return false;

        master.HandOver();
        Interlocked.Exchange(ref _watchSpecDirty, 1);
        return true;
    }

    private HandOverAttempt FillAndTryHandOverOnMainThread(uint normalizedItemId, bool hqOnly, int quantity)
    {
        if (!TryGetReadyAddon("Request", out var addon))
            return HandOverAttempt.Failed;

        var master = new AddonMaster.Request(addon);
        // Only fast-path a pre-enabled Hand Over button when the caller did not constrain itemId or HQ.
        if (master.IsHandOverEnabled && normalizedItemId == 0 && !hqOnly)
        {
            master.HandOver();
            Interlocked.Exchange(ref _watchSpecDirty, 1);
            return HandOverAttempt.Submitted;
        }

        var uiState = UIState.Instance();
        var agent = AgentNpcTrade.Instance();
        if (uiState == null || agent == null || !agent->IsAgentActive())
            return HandOverAttempt.Failed;

        var npcTrade = &uiState->NpcTrade;
        if (npcTrade->Requests.Count == 0 || !npcTrade->CanSatisfyRequests())
            return HandOverAttempt.Failed;

        var res = new AtkValue();
        Span<AtkValue> param = stackalloc AtkValue[4];
        Span<TurnInOptionCandidate> candidateBuffer = stackalloc TurnInOptionCandidate[140];
        Span<int> plannedIndices = stackalloc int[TurnInSlotSelector.DefaultMaxPicksPerSlot];
        fixed (AtkValue* paramPtr = param)
        {
            // Clear any stale open slot popup before filling slots from scratch.
            if (agent->SelectedTurnInSlot >= 0)
            {
                param[0].SetInt(-1);
                agent->ReceiveEvent(&res, paramPtr, 4, 1);
            }

            var slotCount = npcTrade->Requests.Count;
            for (ushort slot = 0; slot < slotCount; slot++)
            {
                var req = npcTrade->Requests.Items[slot];
                var reqBaseItemId = WorkflowItemExtractor.NormalizeItemId(req.ItemId);
                var effectiveItemId = normalizedItemId > 0 && (slotCount == 1 || reqBaseItemId == normalizedItemId)
                    ? normalizedItemId
                    : reqBaseItemId;
                var effectiveHqOnly = hqOnly || req.WantHQ;
                var effectiveQty = normalizedItemId > 0 && reqBaseItemId == normalizedItemId
                    ? Math.Max(req.RequiredQuantity, quantity)
                    : Math.Max(1, req.RequiredQuantity);

                agent->SelectTurnInSlot(slot);
                if (agent->SelectedTurnInSlot != slot || agent->SelectedTurnInSlotItemOptions <= 0)
                    return HandOverAttempt.Failed;

                var candidates = ReadTurnInCandidates(agent, candidateBuffer);
                var plan = TurnInSlotSelector.PlanSlotSelections(
                    candidates,
                    effectiveItemId,
                    effectiveHqOnly,
                    effectiveQty,
                    plannedIndices);
                if (!plan.CanSatisfy)
                {
                    param[0].SetInt(-1);
                    agent->ReceiveEvent(&res, paramPtr, 4, 1);
                    return HandOverAttempt.Failed;
                }

                var remaining = Math.Max(1, effectiveQty);
                var picks = 0;
                while (remaining > 0 && picks < TurnInSlotSelector.DefaultMaxPicksPerSlot)
                {
                    if (picks > 0)
                    {
                        agent->SelectTurnInSlot(slot);
                        if (agent->SelectedTurnInSlot != slot || agent->SelectedTurnInSlotItemOptions <= 0)
                            return HandOverAttempt.Failed;
                        candidates = ReadTurnInCandidates(agent, candidateBuffer);
                    }

                    var chosenIndex = TurnInSlotSelector.SelectBestOptionIndex(
                        candidates,
                        effectiveItemId,
                        effectiveHqOnly,
                        remaining);
                    if (chosenIndex < 0)
                    {
                        param[0].SetInt(-1);
                        agent->ReceiveEvent(&res, paramPtr, 4, 1);
                        return HandOverAttempt.Failed;
                    }

                    var chosenQty = candidates[chosenIndex].Quantity;
                    param[0].SetInt(0);
                    param[1].SetInt(chosenIndex);
                    agent->ReceiveEvent(&res, paramPtr, 4, 1);
                    remaining -= chosenQty;
                    picks++;
                }

                if (remaining > 0)
                    return HandOverAttempt.Failed;
            }

            if (master.IsHandOverEnabled)
            {
                master.HandOver();
                Interlocked.Exchange(ref _watchSpecDirty, 1);
                return HandOverAttempt.Submitted;
            }

            // Do not blindly force-close Request; re-check IsHandOverEnabled on the next frame off-thread.
            return HandOverAttempt.NeedsNextFrameCheck;
        }
    }

    private static Span<TurnInOptionCandidate> ReadTurnInCandidates(
        AgentNpcTrade* agent,
        Span<TurnInOptionCandidate> candidateBuffer)
    {
        var optCount = Math.Min(
            Math.Min((int)agent->SelectedTurnInSlotItemOptions, agent->SelectedTurnInSlotItemOptionValues.Length),
            candidateBuffer.Length);

        var candidates = candidateBuffer[..optCount];
        candidates.Clear();
        for (var opt = 0; opt < optCount; opt++)
        {
            var invItem = agent->SelectedTurnInSlotItemOptionValues[opt].Value;
            if (invItem == null)
                continue;

            candidates[opt] = new TurnInOptionCandidate(
                BaseItemId: WorkflowItemExtractor.NormalizeItemId(invItem->GetBaseItemId()),
                IsHighQuality: invItem->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                Quantity: invItem->Quantity);
        }

        return candidates;
    }

    public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
        => DispatchAsync(() =>
        {
            var closed = 0;
            foreach (var name in addonNames)
            {
                if (!TryGetReadyAddon(name, out var addon))
                    continue;

                if (string.Equals(name, "SelectString", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "SelectIconString", StringComparison.OrdinalIgnoreCase))
                {
                    ECommons.Automation.Callback.Fire(addon, true, -1);
                }
                else if (string.Equals(name, "Request", StringComparison.OrdinalIgnoreCase))
                {
                    new AddonMaster.Request(addon).Cancel();
                }
                else if (string.Equals(name, "SelectYesno", StringComparison.OrdinalIgnoreCase))
                {
                    new AddonMaster.SelectYesno(addon).No();
                }
                else if (string.Equals(name, "JournalResult", StringComparison.OrdinalIgnoreCase))
                {
                    new AddonMaster.JournalResult(addon).Decline();
                }
                else if (string.Equals(name, "JournalAccept", StringComparison.OrdinalIgnoreCase))
                {
                    new AddonMaster.JournalAccept(addon).Decline();
                }
                else if (string.Equals(name, "Talk", StringComparison.OrdinalIgnoreCase))
                {
                    new AddonMaster.Talk(addon).Click();
                }
                else
                {
                    addon->Close(true);
                }

                closed++;
            }
            return closed;
        }, ct);

    public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct)
        => DispatchAsync(() =>
        {
            var target = _targetManager.Target;
            var player = _objectTable.LocalPlayer;
            if (target is null) return null;
            var dist = player is not null ? Vector3.Distance(player.Position, target.Position) : 0f;
            var p = target.Position;
            return new CapturedNpcInfo(target.BaseId, target.Name.TextValue, dist, new Vec3(p.X, p.Y, p.Z));
        }, ct);

    public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct)
        => DispatchAsync<IReadOnlyList<string>>(() =>
        {
            var open = new List<string>();
            foreach (var name in TrackedAddons)
                if (TryGetReadyAddon(name, out _))
                    open.Add(name);
            return open;
        }, ct);

    public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct)
        => DispatchAsync<CapturedMenuInfo?>(() =>
        {
            if (TryGetReadyAddon("SelectString", out var ss))
            {
                var master = new AddonMaster.SelectString(ss);
                var entries = master.Entries
                    .Select((e, i) => new CapturedMenuEntry(i, e.Text ?? string.Empty))
                    .ToArray();
                return new CapturedMenuInfo("SelectString", entries);
            }

            if (TryGetReadyAddon("SelectIconString", out var sis))
            {
                var master = new AddonMaster.SelectIconString(sis);
                var entries = master.Entries
                    .Select((e, i) => new CapturedMenuEntry(i, e.Text ?? string.Empty))
                    .ToArray();
                return new CapturedMenuInfo("SelectIconString", entries);
            }

            return null;
        }, ct);

    public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct)
        => GatewayAsyncHelper.CaptureOpenLevesAsync(
            DispatchAsync(CaptureOpenLevesRawOnMainThread, ct),
            _itemCache,
            ct);

    private (List<(uint LeveId, string VisibleText)> OpenRaw, List<uint> AcceptedIds) CaptureOpenLevesRawOnMainThread()
    {
        List<(uint LeveId, string VisibleText)> openList = [];
        if (TryGetReadyAddon("GuildLeve", out var gl))
            openList = ReadOpenGuildLeveEntriesOnMainThread((AddonGuildLeve*)gl);

        var accepted = new List<uint>();
        var qm = QuestManager.Instance();
        if (qm != null)
        {
            var leves = qm->LeveQuests;
            for (var i = 0; i < leves.Length; i++)
            {
                var id = (uint)leves[i].LeveId;
                if (id != 0)
                    accepted.Add(id);
            }
        }

        return (openList, accepted);
    }

    public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct)
        => GatewayAsyncHelper.CaptureInventoryItemsAsync(
            DispatchAsync(CaptureInventoryTotalsOnMainThread, ct),
            _itemCache,
            ct);

    private Dictionary<uint, (int Nq, int Hq)> CaptureInventoryTotalsOnMainThread()
    {
        var totals = new Dictionary<uint, (int Nq, int Hq)>(140);
        var inv = InventoryManager.Instance();
        if (inv == null)
            return totals;

        ReadOnlySpan<InventoryType> bags =
        [
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4
        ];

        for (var b = 0; b < bags.Length; b++)
        {
            var container = inv->GetInventoryContainer(bags[b]);
            if (container == null || !container->IsLoaded)
                continue;

            var size = (int)container->Size;
            for (var slot = 0; slot < size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item == null || item->ItemId == 0 || item->Quantity <= 0)
                    continue;

                var baseId = WorkflowItemExtractor.NormalizeItemId(item->GetBaseItemId());
                if (baseId == 0)
                    continue;

                var isHq = item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                totals.TryGetValue(baseId, out var cur);
                totals[baseId] = isHq
                    ? (cur.Nq, cur.Hq + item->Quantity)
                    : (cur.Nq + item->Quantity, cur.Hq);
            }
        }

        return totals;
    }

    private static List<(uint LeveId, string VisibleText)> ReadOpenGuildLeveEntriesOnMainThread(AddonGuildLeve* gl)
    {
        var entries = new List<(uint LeveId, string VisibleText)>();
        if (gl == null || gl->AtkComponentTreeList228 == null)
            return entries;

        var items = gl->AtkComponentTreeList228->Items;
        var count = (int)items.Count;
        for (var i = 0; i < count; i++)
        {
            var item = items[i].Value;
            if (item == null || item->IsHidden)
                continue;

            if (item->Type is not (TreeListItemType.None or TreeListItemType.LastItemInGroup))
                continue;

            uint leveId = 0;
            if (item->UIntValues.Count > 0)
            {
                // GuildLeve leaf rows store the Leve row ID in UIntValues (index 0 or 1 depending on layout).
                for (var u = 0; u < (int)item->UIntValues.Count; u++)
                {
                    var candidate = item->UIntValues[u];
                    if (candidate is > 0 and < 100_000)
                    {
                        leveId = candidate;
                        break;
                    }
                }
            }

            var visibleText = string.Empty;
            if (item->StringValues.Count > 0)
            {
                var strPtr = item->StringValues[0];
                if (strPtr.Value != null)
                    visibleText = strPtr.ToString().Trim();
            }

            if (leveId != 0 || visibleText.Length > 0)
                entries.Add((leveId, visibleText));
        }

        return entries;
    }

    private void SeedVisibleAddonsOnMainThread()
    {
        lock (_addonLock)
        {
            foreach (var name in TrackedAddons)
            {
                if (TryGetReadyAddon(name, out _))
                    _visibleAddons.Add(name);
            }
        }
    }

    private bool TryGetReadyAddon(string name, out AtkUnitBase* addon)
    {
        addon = null;
        var ptr = _gameGui.GetAddonByName(name, 1);
        if (ptr == nint.Zero) return false;
        var unit = (AtkUnitBase*)ptr.Address;
        if (unit == null || !unit->IsReady || !unit->IsVisible || unit->AtkValues == null || unit->AtkValuesCount == 0)
            return false;
        addon = unit;
        return true;
    }

    private void OnAddonSetup(AddonEvent type, AddonArgs args)
    {
        lock (_addonLock)
            _visibleAddons.Add(args.AddonName);
    }

    private void OnAddonFinalize(AddonEvent type, AddonArgs args)
    {
        lock (_addonLock)
            _visibleAddons.Remove(args.AddonName);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var name in TrackedAddons)
        {
            _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, name, OnAddonSetup);
            _addonLifecycle.UnregisterListener(AddonEvent.PostShow, name, OnAddonSetup);
            _addonLifecycle.UnregisterListener(AddonEvent.PostHide, name, OnAddonFinalize);
            _addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, name, OnAddonFinalize);
        }

        _dispatcher.Dispose();
    }
}

internal enum HandOverAttempt
{
    Failed,
    Submitted,
    NeedsNextFrameCheck
}

/// <summary>
/// Non-unsafe async continuations that resolve Lumina Item and Leve metadata strictly off the game thread
/// after micro-dispatched main-thread reads complete.
/// </summary>
file static class GatewayAsyncHelper
{
    public static async Task<bool> HandOverItemAsync(
        ECommonsGameGateway gateway,
        uint normalizedItemId,
        bool hqOnly,
        int quantity,
        CancellationToken ct)
    {
        var attempt = await gateway.FillAndTryHandOverAsync(normalizedItemId, hqOnly, quantity, ct).ConfigureAwait(false);
        if (attempt == HandOverAttempt.Submitted)
            return true;
        if (attempt == HandOverAttempt.Failed)
            return false;

        // Re-check once after ~1 frame when AgentNpcTrade finishes enabling Hand Over asynchronously.
        await Task.Delay(34, ct).ConfigureAwait(false);
        return await gateway.TrySubmitReadyHandOverAsync(ct).ConfigureAwait(false);
    }

    public static async Task<bool> AcceptLeveByTitleAsync(
        ECommonsGameGateway gateway,
        string titleContains,
        CancellationToken ct)
    {
        var openLeves = await gateway.CaptureOpenLevesAsync(ct).ConfigureAwait(false);
        if (!LeveActionNodeHandler.TryMatchOpenLeveId(openLeves, titleContains, out var matchedLeveId))
            return false;

        return await gateway.FireAcceptLeveOnMainThreadAsync(matchedLeveId, ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(
        Task<(List<(uint LeveId, string VisibleText)> OpenRaw, List<uint> AcceptedIds)> rawTask,
        ItemMetadataCache cache,
        CancellationToken ct)
    {
        var (openRaw, acceptedIds) = await rawTask.ConfigureAwait(false);

        var acceptedSet = new HashSet<uint>(acceptedIds);
        var seen = new HashSet<uint>();
        var results = new List<CapturedLeveEntry>(openRaw.Count + acceptedIds.Count);

        foreach (var (rawId, visibleText) in openRaw)
        {
            ct.ThrowIfCancellationRequested();
            uint resolvedId = rawId;
            string title = visibleText;
            int level = 0;

            if (resolvedId != 0)
            {
                var meta = cache.ResolveLeve(resolvedId);
                title = string.IsNullOrWhiteSpace(meta.Title) || meta.Title.StartsWith("Leve #", StringComparison.Ordinal)
                    ? (!string.IsNullOrWhiteSpace(visibleText) ? visibleText : meta.Title)
                    : meta.Title;
                level = meta.ClassJobLevel;
            }
            else if (!string.IsNullOrWhiteSpace(visibleText) && cache.TryFindLeveByTitle(visibleText, out var byTitle))
            {
                resolvedId = byTitle.LeveId;
                title = byTitle.Title;
                level = byTitle.ClassJobLevel;
            }

            if (resolvedId != 0 && !seen.Add(resolvedId))
                continue;

            if (resolvedId != 0 || !string.IsNullOrWhiteSpace(title))
            {
                results.Add(new CapturedLeveEntry(
                    resolvedId,
                    string.IsNullOrWhiteSpace(title) ? $"Leve #{resolvedId}" : title,
                    IsAccepted: resolvedId != 0 && acceptedSet.Contains(resolvedId),
                    ClassJobLevel: level));
            }
        }

        foreach (var id in acceptedIds)
        {
            ct.ThrowIfCancellationRequested();
            if (id == 0 || !seen.Add(id))
                continue;

            var meta = cache.ResolveLeve(id);
            results.Add(new CapturedLeveEntry(
                id,
                meta.Title,
                IsAccepted: true,
                ClassJobLevel: meta.ClassJobLevel));
        }

        return results;
    }

    public static async Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(
        Task<Dictionary<uint, (int Nq, int Hq)>> rawTask,
        ItemMetadataCache cache,
        CancellationToken ct)
    {
        var rawTotals = await rawTask.ConfigureAwait(false);
        var results = new List<CapturedInventoryItem>(rawTotals.Count);

        foreach (var (baseId, (nq, hq)) in rawTotals)
        {
            ct.ThrowIfCancellationRequested();
            var meta = cache.ResolveItem(baseId);
            results.Add(new CapturedInventoryItem(
                baseId,
                meta.Name,
                nq,
                hq,
                meta.CanBeHq));
        }

        results.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return results;
    }
}
