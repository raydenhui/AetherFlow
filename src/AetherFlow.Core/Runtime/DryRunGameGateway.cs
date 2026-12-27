using System.Globalization;
using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Read-through <see cref="IGameGateway"/> decorator for safe Dry-Run workflow simulation.
/// - Read-only snapshot, inventory count, and capture queries pass through to the live gateway
///   so branch/loop expressions evaluate against real FFXIV state.
/// - All mutating UI/NPC actuation calls never touch the inner gateway; instead they log a
///   <c>[DRY-RUN]</c> simulation entry and return synthetic success.
/// </summary>
public sealed class DryRunGameGateway : IGameGateway
{
    private readonly IGameGateway _inner;
    private readonly Action<string, string?, string> _log;
    private readonly Func<string?>? _activeNodeIdProvider;
    private readonly object _simGate = new();
    private bool _talkClosedAfterAdvance;
    private string? _talkStateNodeId;
    private bool _closePassCompleted;
    private string? _closeStateNodeId;

    public DryRunGameGateway(
        IGameGateway inner,
        Action<string, string?, string> log,
        Func<string?>? activeNodeIdProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _activeNodeIdProvider = activeNodeIdProvider;
    }

    internal void BeginNodeStep()
    {
        lock (_simGate)
        {
            _talkClosedAfterAdvance = false;
            _talkStateNodeId = null;
            _closePassCompleted = false;
            _closeStateNodeId = null;
        }
    }

    public GameStateSnapshot LatestSnapshot => _inner.LatestSnapshot;

    public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        => _inner.GetItemCountAsync(itemId, hqOnly, ct);

    public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct)
        => _inner.CaptureTargetNpcAsync(ct);

    public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct)
        => _inner.CaptureOpenAddonsAsync(ct);

    public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct)
        => _inner.CaptureOpenMenuAsync(ct);

    public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct)
        => _inner.CaptureOpenLevesAsync(ct);

    public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct)
        => _inner.CaptureInventoryItemsAsync(ct);

    public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds)
        => _inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);

    public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
        => _inner.SearchItemsAsync(query, limit, ct);

    public string? ResolveLuminaSheetRef(string sheetRef)
        => _inner.ResolveLuminaSheetRef(sheetRef);

    public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated(string.Create(CultureInfo.InvariantCulture, $"TryInteractNpc(dataId={dataId}, maxDistance={maxDistance:0.##})"));
        return Task.FromResult(true);
    }

    public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.Equals(addonName, "Talk", StringComparison.OrdinalIgnoreCase))
        {
            var activeNode = _activeNodeIdProvider?.Invoke();
            bool ready;
            lock (_simGate)
            {
                if (_talkClosedAfterAdvance && string.Equals(_talkStateNodeId, activeNode, StringComparison.Ordinal))
                {
                    _talkClosedAfterAdvance = false;
                    _talkStateNodeId = null;
                    ready = false;
                }
                else
                {
                    if (_talkClosedAfterAdvance)
                    {
                        _talkClosedAfterAdvance = false;
                        _talkStateNodeId = null;
                    }
                    ready = true;
                }
            }

            LogSimulated($"IsAddonReady(addon='{addonName}') -> {(ready ? "true" : "false")}");
            return Task.FromResult(ready);
        }

        LogSimulated($"IsAddonReady(addon='{addonName}') -> true");
        return Task.FromResult(true);
    }

    public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var activeNode = _activeNodeIdProvider?.Invoke();
        lock (_simGate)
        {
            _talkClosedAfterAdvance = true;
            _talkStateNodeId = activeNode;
            _closePassCompleted = false;
            _closeStateNodeId = null;
        }

        LogSimulated($"AdvanceTalk(skipIfAlreadyClosed={skipIfAlreadyClosed})");
        return Task.FromResult(true);
    }

    public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated($"SelectMenu(addon='{addonName}', pattern='{textPattern ?? string.Empty}', fallbackIndex={fallbackIndex?.ToString(CultureInfo.InvariantCulture) ?? "null"})");
        return Task.FromResult(new MenuSelectResult(true, "<dry-run>", fallbackIndex ?? 0));
    }

    public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated($"SelectYesNo(accept={accept}, promptContains='{promptContains ?? string.Empty}', skipIfAlreadyClosed={skipIfAlreadyClosed})");
        return Task.FromResult(true);
    }

    public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated($"LeveAction(mode='{mode}', leveId={leveId}, titleContains='{titleContains ?? string.Empty}')");
        return Task.FromResult(true);
    }

    public Task<bool> JournalActionAsync(string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated($"JournalAction(action='{action}')");
        return Task.FromResult(true);
    }

    public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ResetClosePassState();
        LogSimulated($"HandOverItem(itemId={itemId}, hqOnly={hqOnly}, quantity={quantity})");
        return Task.FromResult(true);
    }

    public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var activeNode = _activeNodeIdProvider?.Invoke();
        bool alreadyClosedThisStep;
        lock (_simGate)
        {
            if (_closePassCompleted && string.Equals(_closeStateNodeId, activeNode, StringComparison.Ordinal))
            {
                alreadyClosedThisStep = true;
            }
            else
            {
                _closePassCompleted = true;
                _closeStateNodeId = activeNode;
                alreadyClosedThisStep = false;
            }
        }

        if (alreadyClosedThisStep)
            return Task.FromResult(0);

        var count = addonNames?.Count ?? 0;
        LogSimulated($"CloseAddons(count={count})");
        return Task.FromResult(1);
    }

    private void ResetClosePassState()
    {
        lock (_simGate)
        {
            _closePassCompleted = false;
            _closeStateNodeId = null;
        }
    }

    private void LogSimulated(string action)
        => _log("INFO", _activeNodeIdProvider?.Invoke(), $"[DRY-RUN] Simulated {action}");
}
