using System.Text.Json.Serialization;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Abstractions;

public readonly record struct Vec3(float X, float Y, float Z)
{
    public float DistanceTo(Vec3 other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        var dz = Z - other.Z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}

/// <summary>
/// Immutable, lightweight game-state snapshot published via Volatile.Write on IFramework.Update
/// so the off-thread async workflow runner can evaluate conditions without blocking FFXIV.
/// </summary>
public sealed record GameStateSnapshot
{
    public static readonly GameStateSnapshot Disconnected = new();

    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool IsLoggedIn { get; init; }
    public bool IsBetweenAreas { get; init; }
    public bool IsDead { get; init; }
    public bool IsInCombat { get; init; }
    public bool IsMounted { get; init; }
    public bool IsOccupied { get; init; }
    public bool IsInCutscene { get; init; }
    public bool IsBoundByDuty { get; init; }
    public bool IsDutyPopped { get; init; }
    public uint TerritoryType { get; init; }
    public string ClientLanguage { get; init; } = "en";
    public Vec3 PlayerPosition { get; init; }
    public long Gil { get; init; }
    public int LeveAllowances { get; init; }
    public int AcceptedLeveQuests { get; init; }
    public uint TargetDataId { get; init; }
    public string TargetName { get; init; } = string.Empty;
    public float TargetDistance { get; init; }
    public IReadOnlySet<string> VisibleAddons { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> ActiveConditions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Live counts for watched inventory items (pinned + auto-discovered from active workflow),
    /// polled at 4 Hz with zero steady-state allocations when counts are unchanged.
    /// </summary>
    public IReadOnlyList<WatchedItemSnapshot> WatchedItems { get; init; } = [];

    /// <summary>
    /// Optional extension-provided state keyed by extension namespace and field name (backing ext.&lt;plugin&gt;.&lt;field&gt;).
    /// Omitted from JSON when null so 2 Hz ticks pay zero overhead until extensions register state.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? ExtensionValues { get; init; }
}

public sealed record WatchedItemSnapshot(
    uint ItemId,
    string Name,
    int NqCount,
    int HqCount,
    int TotalCount,
    bool IsPinned,
    bool IsAutoDiscovered);

public sealed record ItemSearchEntry(
    uint ItemId,
    string Name,
    uint IconId,
    bool CanBeHq);

public sealed record CapturedNpcInfo(uint DataId, string Name, float Distance, Vec3 Position);

public sealed record CapturedMenuEntry(int Index, string Text);

public sealed record CapturedMenuInfo(string AddonName, IReadOnlyList<CapturedMenuEntry> Entries);

public sealed record CapturedLeveEntry(uint LeveId, string Title, bool IsAccepted, int ClassJobLevel);

public sealed record CapturedInventoryItem(uint ItemId, string Name, int NqCount, int HqCount, bool CanBeHq);

public sealed record MenuSelectResult(bool Success, string? MatchedText = null, int MatchedIndex = -1, string? Error = null);
