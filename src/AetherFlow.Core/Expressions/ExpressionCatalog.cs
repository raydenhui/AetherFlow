namespace AetherFlow.Core.Expressions;

/// <summary>
/// Metadata descriptor for a canonical expression property or function,
/// used as the single source of truth across the evaluator, Web Studio, and ImGui.
/// </summary>
public sealed record ExpressionSymbolDescriptor(
    string Id,
    string Group,
    string Kind,
    string Signature,
    string ReturnType,
    string ThreadingMode,
    string Description,
    string Example,
    string? LegacyAlias = null,
    string? SnapshotKey = null);

/// <summary>
/// Thread-safe registry of built-in and dynamically registered extension expression symbols.
/// </summary>
public sealed class ExpressionCatalog
{
    public static ExpressionCatalog Default { get; } = new();

    /// <summary>
    /// Tier 1 explicit workflow roots (highest precedence).
    /// </summary>
    public static readonly IReadOnlySet<string> ExplicitWorkflowRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "vars",
        "$vars",
        "nodes",
        "$nodes",
        "$node",
        "$json",
        "$prev",
        "$item",
        "$index",
        "$trigger",
        "$before"
    };

    /// <summary>
    /// Tier 2 reserved Game State namespaces (checked before bare variable fallback).
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "character",
        "world",
        "target",
        "inventory",
        "leves",
        "ui",
        "crafting",
        "ext"
    };

    public static readonly IReadOnlyList<string> GroupOrder =
    [
        "Character",
        "World",
        "Target",
        "Inventory",
        "Leves",
        "UI",
        "Crafting",
        "Utilities",
        "Extensions"
    ];

    public static readonly IReadOnlyList<ExpressionSymbolDescriptor> BuiltInSymbols =
    [
        // Character
        new(
            Id: "character.gil",
            Group: "Character",
            Kind: "property",
            Signature: "character.gil",
            ReturnType: "int",
            ThreadingMode: "Snapshot",
            Description: "Player Gil balance.",
            Example: "character.gil >= 10000",
            LegacyAlias: "gil",
            SnapshotKey: "gil"),
        new(
            Id: "character.isLoggedIn",
            Group: "Character",
            Kind: "property",
            Signature: "character.isLoggedIn",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True when logged into a character.",
            Example: "character.isLoggedIn",
            LegacyAlias: "isLoggedIn",
            SnapshotKey: "isLoggedIn"),
        new(
            Id: "character.isDead",
            Group: "Character",
            Kind: "property",
            Signature: "character.isDead",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while KO'd.",
            Example: "!character.isDead",
            LegacyAlias: "isDead",
            SnapshotKey: "isDead"),
        new(
            Id: "character.isInCombat",
            Group: "Character",
            Kind: "property",
            Signature: "character.isInCombat",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while in combat.",
            Example: "!character.isInCombat",
            LegacyAlias: "isInCombat",
            SnapshotKey: "isInCombat"),
        new(
            Id: "character.isMounted",
            Group: "Character",
            Kind: "property",
            Signature: "character.isMounted",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while mounted.",
            Example: "!character.isMounted",
            LegacyAlias: "isMounted",
            SnapshotKey: "isMounted"),
        new(
            Id: "character.isOccupied",
            Group: "Character",
            Kind: "property",
            Signature: "character.isOccupied",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True during NPC events or cutscenes.",
            Example: "!character.isOccupied",
            LegacyAlias: "isOccupied",
            SnapshotKey: "isOccupied"),
        new(
            Id: "character.isInCutscene",
            Group: "Character",
            Kind: "property",
            Signature: "character.isInCutscene",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while watching or occupied in a cutscene.",
            Example: "!character.isInCutscene",
            SnapshotKey: "isInCutscene"),
        new(
            Id: "character.pos.x",
            Group: "Character",
            Kind: "property",
            Signature: "character.pos.x",
            ReturnType: "double",
            ThreadingMode: "Snapshot",
            Description: "Player world X coordinate.",
            Example: "character.pos.x > 0",
            SnapshotKey: "playerPosition.x"),
        new(
            Id: "character.pos.y",
            Group: "Character",
            Kind: "property",
            Signature: "character.pos.y",
            ReturnType: "double",
            ThreadingMode: "Snapshot",
            Description: "Player world Y (elevation) coordinate.",
            Example: "character.pos.y > -20",
            SnapshotKey: "playerPosition.y"),
        new(
            Id: "character.pos.z",
            Group: "Character",
            Kind: "property",
            Signature: "character.pos.z",
            ReturnType: "double",
            ThreadingMode: "Snapshot",
            Description: "Player world Z coordinate.",
            Example: "character.pos.z < 100",
            SnapshotKey: "playerPosition.z"),
        new(
            Id: "character.hasCondition",
            Group: "Character",
            Kind: "function",
            Signature: "character.hasCondition(flagName)",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True if ConditionFlag is active.",
            Example: "character.hasCondition(\"OccupiedInQuestEvent\")",
            LegacyAlias: "hasCondition"),

        // World
        new(
            Id: "world.territoryId",
            Group: "World",
            Kind: "property",
            Signature: "world.territoryId",
            ReturnType: "int",
            ThreadingMode: "Snapshot",
            Description: "Current zone TerritoryType ID.",
            Example: "world.territoryId == 962",
            LegacyAlias: "territoryId",
            SnapshotKey: "territoryType"),
        new(
            Id: "world.isBetweenAreas",
            Group: "World",
            Kind: "property",
            Signature: "world.isBetweenAreas",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True during loading screens.",
            Example: "!world.isBetweenAreas",
            LegacyAlias: "isBetweenAreas",
            SnapshotKey: "isBetweenAreas"),
        new(
            Id: "world.isBoundByDuty",
            Group: "World",
            Kind: "property",
            Signature: "world.isBoundByDuty",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while inside an instanced duty.",
            Example: "!world.isBoundByDuty",
            SnapshotKey: "isBoundByDuty"),
        new(
            Id: "world.distanceTo",
            Group: "World",
            Kind: "function",
            Signature: "world.distanceTo(x, y, z)",
            ReturnType: "double",
            ThreadingMode: "Snapshot",
            Description: "3D distance in yalms from player to (x, y, z).",
            Example: "world.distanceTo(62.4, -14.0, -108.2) < 5.0",
            LegacyAlias: "distanceTo"),

        // Target
        new(
            Id: "target.dataId",
            Group: "Target",
            Kind: "property",
            Signature: "target.dataId",
            ReturnType: "int",
            ThreadingMode: "Snapshot",
            Description: "Current target BaseId (0 if none).",
            Example: "target.dataId == vars.npcDataId",
            LegacyAlias: "targetDataId",
            SnapshotKey: "targetDataId"),
        new(
            Id: "target.name",
            Group: "Target",
            Kind: "property",
            Signature: "target.name",
            ReturnType: "string",
            ThreadingMode: "Snapshot",
            Description: "Current target display name.",
            Example: "contains(target.name, \"Grigge\")",
            LegacyAlias: "targetName",
            SnapshotKey: "targetName"),
        new(
            Id: "target.distance",
            Group: "Target",
            Kind: "property",
            Signature: "target.distance",
            ReturnType: "double",
            ThreadingMode: "Snapshot",
            Description: "3D distance in yalms to current target.",
            Example: "target.distance <= 5.0",
            SnapshotKey: "targetDistance"),

        // Inventory
        new(
            Id: "inventory.count",
            Group: "Inventory",
            Kind: "function",
            Signature: "inventory.count(itemId[, hqOnly])",
            ReturnType: "int",
            ThreadingMode: "Micro-Dispatched",
            Description: "Total or HQ-only inventory count for an item ID.",
            Example: "inventory.count(36116, true) >= 3",
            LegacyAlias: "itemCount"),
        new(
            Id: "inventory.nq",
            Group: "Inventory",
            Kind: "function",
            Signature: "inventory.nq(itemId)",
            ReturnType: "int",
            ThreadingMode: "Micro-Dispatched",
            Description: "Normal-quality (NQ) inventory count for an item ID.",
            Example: "inventory.nq(36116) >= 3"),
        new(
            Id: "inventory.hq",
            Group: "Inventory",
            Kind: "function",
            Signature: "inventory.hq(itemId)",
            ReturnType: "int",
            ThreadingMode: "Micro-Dispatched",
            Description: "High-quality (HQ) inventory count for an item ID.",
            Example: "inventory.hq(36116) >= 3"),
        new(
            Id: "inventory.has",
            Group: "Inventory",
            Kind: "function",
            Signature: "inventory.has(itemId[, minQty[, hqOnly]])",
            ReturnType: "bool",
            ThreadingMode: "Micro-Dispatched",
            Description: "True if inventory holds at least minQty (default 1) of an item.",
            Example: "inventory.has(36116, 3, true)"),

        // Leves
        new(
            Id: "leves.allowances",
            Group: "Leves",
            Kind: "property",
            Signature: "leves.allowances",
            ReturnType: "int",
            ThreadingMode: "Snapshot",
            Description: "Remaining levequest allowances.",
            Example: "leves.allowances >= 1",
            LegacyAlias: "leveAllowances",
            SnapshotKey: "leveAllowances"),
        new(
            Id: "leves.accepted",
            Group: "Leves",
            Kind: "property",
            Signature: "leves.accepted",
            ReturnType: "int",
            ThreadingMode: "Snapshot",
            Description: "Currently accepted levequests.",
            Example: "leves.accepted < 16",
            LegacyAlias: "acceptedLeves",
            SnapshotKey: "acceptedLeveQuests"),

        // UI
        new(
            Id: "ui.addonVisible",
            Group: "UI",
            Kind: "function",
            Signature: "ui.addonVisible(name)",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True if tracked UI addon is open.",
            Example: "ui.addonVisible(\"SelectString\")",
            LegacyAlias: "addonVisible"),
        new(
            Id: "ui.isDutyPopped",
            Group: "UI",
            Kind: "property",
            Signature: "ui.isDutyPopped",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True while the Duty Finder confirmation popup (ContentsFinderConfirm) is open.",
            Example: "!ui.isDutyPopped",
            SnapshotKey: "isDutyPopped"),

        // Crafting
        new(
            Id: "crafting.isCrafting",
            Group: "Crafting",
            Kind: "property",
            Signature: "crafting.isCrafting",
            ReturnType: "bool",
            ThreadingMode: "Snapshot",
            Description: "True when the Crafting condition flag is active.",
            Example: "!crafting.isCrafting",
            SnapshotKey: "isCrafting"),

        // Utilities (global pure helpers)
        new(
            Id: "len",
            Group: "Utilities",
            Kind: "function",
            Signature: "len(value)",
            ReturnType: "int",
            ThreadingMode: "Pure",
            Description: "Length of string, JSON array, or JSON object.",
            Example: "len(vars.lastErrorCode) > 0"),
        new(
            Id: "contains",
            Group: "Utilities",
            Kind: "function",
            Signature: "contains(haystack, needle)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "Case-insensitive substring check.",
            Example: "contains(nodes.n_menu.matchedText, \"Leve\")"),
        new(
            Id: "min",
            Group: "Utilities",
            Kind: "function",
            Signature: "min(a, b)",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Smaller of two numbers.",
            Example: "min(leves.allowances, vars.maxLoops)"),
        new(
            Id: "max",
            Group: "Utilities",
            Kind: "function",
            Signature: "max(a, b)",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Larger of two numbers.",
            Example: "max(vars.retryDelay, 250)")
    ];

    private readonly object _lock = new();
    private readonly Dictionary<string, IReadOnlyList<ExpressionSymbolDescriptor>> _extensionSymbols = new(StringComparer.OrdinalIgnoreCase);

    public event Action? CatalogChanged;

    public static bool IsExplicitWorkflowRoot(string? name)
        => !string.IsNullOrWhiteSpace(name) && ExplicitWorkflowRoots.Contains(name.Trim());

    public static bool IsReservedNamespace(string? name)
        => !string.IsNullOrWhiteSpace(name) && ReservedNamespaces.Contains(name.Trim());

    public IReadOnlyList<ExpressionSymbolDescriptor> GetSymbols()
    {
        lock (_lock)
        {
            if (_extensionSymbols.Count == 0)
                return BuiltInSymbols;

            var combined = new List<ExpressionSymbolDescriptor>(BuiltInSymbols.Count + 16);
            combined.AddRange(BuiltInSymbols);
            foreach (var key in _extensionSymbols.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
            {
                combined.AddRange(_extensionSymbols[key]);
            }
            return combined;
        }
    }

    public void RegisterExtensionSymbols(string extensionNamespace, IEnumerable<ExpressionSymbolDescriptor> symbols)
    {
        if (string.IsNullOrWhiteSpace(extensionNamespace))
            throw new ArgumentException("Extension namespace cannot be empty.", nameof(extensionNamespace));
        ArgumentNullException.ThrowIfNull(symbols);

        var list = symbols.ToList();
        lock (_lock)
        {
            _extensionSymbols[extensionNamespace.Trim()] = list;
        }

        CatalogChanged?.Invoke();
    }

    public bool UnregisterExtensionSymbols(string extensionNamespace)
    {
        if (string.IsNullOrWhiteSpace(extensionNamespace))
            return false;

        bool removed;
        lock (_lock)
        {
            removed = _extensionSymbols.Remove(extensionNamespace.Trim());
        }

        if (removed)
            CatalogChanged?.Invoke();

        return removed;
    }
}
