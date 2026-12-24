using AetherFlow.Core.Abstractions;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Sole owner of ECommons and FFXIVClientStructs game interaction.
/// - Publishes a lightweight immutable GameStateSnapshot via Volatile.Write at <= 20 Hz (< 0.05 ms).
/// - Marshals off-thread async requests onto IFramework.Update via a bounded queue capped at
///   <= 2 micro-operations OR 0.5 ms per frame so workflow execution can never freeze FFXIV.
/// - Every TaskCompletionSource uses RunContinuationsAsynchronously so async continuations never
///   hijack the game render thread.
/// </summary>
public sealed unsafe class ECommonsGameGateway : IGameGateway, IDisposable
{
    private const int SnapshotIntervalMs = 50; // 20 Hz
    private const int MaxOpsPerFrame = 2;
    private const double MaxFrameBudgetMs = 0.5;

    private static readonly string[] TrackedAddons =
    [
        "Talk",
        "SelectString",
        "SelectIconString",
        "SelectYesno",
        "GuildLeve",
        "Request",
        "JournalResult",
        "Shop",
        "GrandCompanySupplyList"
    ];

    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly ITargetManager _targetManager;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IAddonLifecycle _addonLifecycle;
    private readonly IPluginLog _log;

    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private readonly HashSet<string> _visibleAddons = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _addonLock = new();

    private GameStateSnapshot _latestSnapshot = GameStateSnapshot.Disconnected;
    private long _lastSnapshotTimestamp;
    private bool _disposed;

    public ECommonsGameGateway(
        IClientState clientState,
        IObjectTable objectTable,
        ITargetManager targetManager,
        ICondition condition,
        IGameGui gameGui,
        IAddonLifecycle addonLifecycle,
        IPluginLog log)
    {
        _clientState = clientState;
        _objectTable = objectTable;
        _targetManager = targetManager;
        _condition = condition;
        _gameGui = gameGui;
        _addonLifecycle = addonLifecycle;
        _log = log;

        foreach (var name in TrackedAddons)
        {
            _addonLifecycle.RegisterListener(AddonEvent.PostSetup, name, OnAddonSetup);
            _addonLifecycle.RegisterListener(AddonEvent.PreFinalize, name, OnAddonFinalize);
        }
    }

    public GameStateSnapshot LatestSnapshot => Volatile.Read(ref _latestSnapshot);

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
            PublishSnapshot();
        }

        DrainMicroDispatchQueue();
        return LatestSnapshot;
    }

    private void DrainMicroDispatchQueue()
    {
        if (_mainThreadQueue.IsEmpty) return;

        var start = Stopwatch.GetTimestamp();
        var executed = 0;
        while (executed < MaxOpsPerFrame && _mainThreadQueue.TryDequeue(out var op))
        {
            try
            {
                op();
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Unhandled exception inside AetherFlow main-thread micro-dispatch.");
            }

            executed++;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= MaxFrameBudgetMs)
                break;
        }
    }

    private void PublishSnapshot()
    {
        if (!_clientState.IsLoggedIn || _objectTable.LocalPlayer is null)
        {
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

        int leveAllowances = 0;
        int acceptedLeves = 0;
        var qm = QuestManager.Instance();
        if (qm != null)
        {
            leveAllowances = qm->NumLeveAllowances;
            acceptedLeves = qm->NumAcceptedLeveQuests;
        }

        HashSet<string> addonsCopy;
        lock (_addonLock)
            addonsCopy = new HashSet<string>(_visibleAddons, StringComparer.OrdinalIgnoreCase);

        var activeConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_condition[ConditionFlag.InCombat]) activeConditions.Add("InCombat");
        if (_condition[ConditionFlag.Mounted]) activeConditions.Add("Mounted");
        if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]) activeConditions.Add("BetweenAreas");
        if (_condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent]) activeConditions.Add("Occupied");
        if (_condition[ConditionFlag.Crafting]) activeConditions.Add("Crafting");
        if (_condition[ConditionFlag.Gathering]) activeConditions.Add("Gathering");

        var snap = new GameStateSnapshot
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            IsLoggedIn = true,
            IsBetweenAreas = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51],
            IsDead = _condition[ConditionFlag.Unconscious] || player.CurrentHp == 0,
            IsInCombat = _condition[ConditionFlag.InCombat],
            IsMounted = _condition[ConditionFlag.Mounted],
            IsOccupied = _condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent] || _condition[ConditionFlag.OccupiedInCutSceneEvent],
            TerritoryType = _clientState.TerritoryType,
            PlayerPosition = new Vec3(pos.X, pos.Y, pos.Z),
            Gil = gil,
            LeveAllowances = leveAllowances,
            AcceptedLeveQuests = acceptedLeves,
            TargetDataId = target?.BaseId ?? 0,
            TargetName = target?.Name.TextValue ?? string.Empty,
            TargetDistance = targetDist,
            VisibleAddons = addonsCopy,
            ActiveConditions = activeConditions
        };

        Volatile.Write(ref _latestSnapshot, snap);
    }

    private Task<T> DispatchAsync<T>(Func<T> mainThreadFunc, CancellationToken ct)
    {
        if (_disposed)
            return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration reg = default;
        if (ct.CanBeCanceled)
        {
            reg = ct.Register(static state => ((TaskCompletionSource<T>)state!).TrySetCanceled(), tcs);
        }

        _mainThreadQueue.Enqueue(() =>
        {
            try
            {
                if (ct.IsCancellationRequested || tcs.Task.IsCanceled)
                    return;

                var result = mainThreadFunc();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                reg.Dispose();
            }
        });

        return tcs.Task;
    }

    public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        => DispatchAsync(() =>
        {
            var inv = InventoryManager.Instance();
            if (inv == null) return 0;
            if (hqOnly)
                return inv->GetInventoryItemCount(itemId, isHq: true);
            return inv->GetInventoryItemCount(itemId, isHq: false) + inv->GetInventoryItemCount(itemId, isHq: true);
        }, ct);

    public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, bool dismountFirst, CancellationToken ct)
        => DispatchAsync(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null) return false;

            if (dismountFirst && _condition[ConditionFlag.Mounted])
            {
                ActionManager.Instance()->UseAction(ActionType.GeneralAction, 23); // Dismount
                return false; // Retry loop will interact once dismounted
            }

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
        => DispatchAsync(() =>
        {
            if (!TryGetReadyAddon(addonName, out var addon))
                return new MenuSelectResult(false, Error: $"Addon '{addonName}' is not ready.");

            if (string.Equals(addonName, "SelectIconString", StringComparison.OrdinalIgnoreCase))
            {
                var master = new AddonMaster.SelectIconString(addon);
                var entries = master.Entries;
                return SelectEntry(entries.Select((e, i) => (i, e.Text, (Action)e.Select)).ToList(), textPattern, fallbackIndex);
            }
            else
            {
                var master = new AddonMaster.SelectString(addon);
                var entries = master.Entries;
                return SelectEntry(entries.Select((e, i) => (i, e.Text, (Action)e.Select)).ToList(), textPattern, fallbackIndex);
            }
        }, ct);

    private static MenuSelectResult SelectEntry(List<(int Index, string Text, Action Select)> entries, string? pattern, int? fallbackIndex)
    {
        if (entries.Count == 0)
            return new MenuSelectResult(false, Error: "Menu has no selectable entries.");

        if (!string.IsNullOrWhiteSpace(pattern))
        {
            var regex = new Regex(pattern, RegexOptions.IgnoreCase);
            foreach (var entry in entries)
            {
                if (regex.IsMatch(entry.Text))
                {
                    entry.Select();
                    return new MenuSelectResult(true, entry.Text, entry.Index);
                }
            }
        }

        if (fallbackIndex is >= 0 && fallbackIndex.Value < entries.Count)
        {
            var chosen = entries[fallbackIndex.Value];
            chosen.Select();
            return new MenuSelectResult(true, chosen.Text, chosen.Index);
        }

        return new MenuSelectResult(false, Error: $"No menu option matched '{pattern}' and no valid fallback index.");
    }

    public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
        => DispatchAsync(() =>
        {
            if (!TryGetReadyAddon("SelectYesno", out var addon))
                return skipIfAlreadyClosed;

            var master = new AddonMaster.SelectYesno(addon);
            if (!string.IsNullOrWhiteSpace(promptContains) &&
                !master.Text.Contains(promptContains, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (accept) master.Yes();
            else master.No();
            return true;
        }, ct);

    public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
        => DispatchAsync(() =>
        {
            switch (mode.ToLowerInvariant())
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
                    // Select first matching leve via GuildLeve callback (index 0 fallback when leveId == 0)
                    ECommons.Automation.Callback.Fire(gl, true, 3, (int)leveId);
                    return true;

                default:
                    return false;
            }
        }, ct);

    public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
        => DispatchAsync(() =>
        {
            if (!TryGetReadyAddon("Request", out var addon)) return false;
            var master = new AddonMaster.Request(addon);
            if (!master.IsHandOverEnabled)
            {
                // Right-click slot 0 to open ContextIconMenu or hand over pre-filled Request slots
                ECommons.Automation.Callback.Fire(addon, true, 2, 0, 0, 0);
                return false;
            }
            master.HandOver();
            return true;
        }, ct);

    public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
        => DispatchAsync(() =>
        {
            var closed = 0;
            foreach (var name in addonNames)
            {
                if (TryGetReadyAddon(name, out var addon))
                {
                    addon->Close(true);
                    closed++;
                }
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

    private bool TryGetReadyAddon(string name, out AtkUnitBase* addon)
    {
        addon = null;
        var ptr = _gameGui.GetAddonByName(name, 1);
        if (ptr == nint.Zero) return false;
        var unit = (AtkUnitBase*)ptr.Address;
        if (unit == null || !unit->IsVisible || unit->AtkValuesCount == 0) return false;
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
        _disposed = true;
        foreach (var name in TrackedAddons)
        {
            _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, name, OnAddonSetup);
            _addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, name, OnAddonFinalize);
        }
        while (_mainThreadQueue.TryDequeue(out _)) { }
    }
}
