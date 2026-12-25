namespace AetherFlow.Core.Abstractions;

/// <summary>
/// Strictly async boundary between AetherFlow.Core (background worker) and FFXIV/Dalamud/ECommons.
/// Implementations must marshal game memory / UI calls to IFramework.Update with bounded per-frame
/// cost and complete Tasks using TaskCreationOptions.RunContinuationsAsynchronously.
/// </summary>
public interface IGameGateway
{
    /// <summary>Lock-free latest immutable game-state snapshot for zero-stall condition reads.</summary>
    GameStateSnapshot LatestSnapshot { get; }

    Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct);

    Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct);

    Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct);

    Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct);

    Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct);

    Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct);

    Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct);

    Task<bool> JournalActionAsync(string action, CancellationToken ct);

    Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct);

    Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct);

    Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct);

    Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct);

    /// <summary>
    /// Updates the watched inventory item IDs (pinned take priority over auto-discovered, capped at 64).
    /// Item names must be resolved off the game thread before publishing watch specs to IFramework.Update.
    /// </summary>
    void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds);

    /// <summary>
    /// Searches the cached item catalog off-thread (zero main-thread cost).
    /// </summary>
    Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct);
}
