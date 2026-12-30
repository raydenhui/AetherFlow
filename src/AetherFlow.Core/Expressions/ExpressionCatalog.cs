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
            Id: "character.clientLanguage",
            Group: "Character",
            Kind: "property",
            Signature: "character.clientLanguage",
            ReturnType: "string",
            ThreadingMode: "Snapshot",
            Description: "Active FFXIV client language code (en, ja, de, fr, etc.).",
            Example: "character.clientLanguage == \"ja\"",
            SnapshotKey: "clientLanguage"),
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
            Example: "max(vars.retryDelay, 250)"),

        // JSON / Objects (6)
        new(
            Id: "jsonParse",
            Group: "Utilities",
            Kind: "function",
            Signature: "jsonParse(str)",
            ReturnType: "json",
            ThreadingMode: "Pure",
            Description: "Parses a JSON string into a cached structured value (max 1 MiB, depth 32).",
            Example: "jsonParse(vars.rawPayload).items[0]"),
        new(
            Id: "jsonStringify",
            Group: "Utilities",
            Kind: "function",
            Signature: "jsonStringify(val[, pretty])",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Serializes any value to compact or indented JSON text.",
            Example: "jsonStringify($json, true)"),
        new(
            Id: "keys",
            Group: "Utilities",
            Kind: "function",
            Signature: "keys(obj)",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Returns a JSON array of property names from a JSON object.",
            Example: "keys(vars.config)"),
        new(
            Id: "values",
            Group: "Utilities",
            Kind: "function",
            Signature: "values(obj)",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Returns a JSON array of property values from a JSON object.",
            Example: "values(vars.config)"),
        new(
            Id: "hasKey",
            Group: "Utilities",
            Kind: "function",
            Signature: "hasKey(obj, key)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "True if the JSON object contains the specified property key.",
            Example: "hasKey($json, \"itemId\")"),
        new(
            Id: "jsonMerge",
            Group: "Utilities",
            Kind: "function",
            Signature: "jsonMerge(objA, objB)",
            ReturnType: "object",
            ThreadingMode: "Pure",
            Description: "Shallow-merges two JSON objects (objB keys override objA).",
            Example: "jsonMerge(vars.defaults, $json)"),

        // Arrays (8)
        new(
            Id: "first",
            Group: "Utilities",
            Kind: "function",
            Signature: "first(arr)",
            ReturnType: "any",
            ThreadingMode: "Pure",
            Description: "Returns the first element of a JSON array, or null if empty.",
            Example: "first(vars.items)"),
        new(
            Id: "last",
            Group: "Utilities",
            Kind: "function",
            Signature: "last(arr)",
            ReturnType: "any",
            ThreadingMode: "Pure",
            Description: "Returns the last element of a JSON array, or null if empty.",
            Example: "last(vars.items)"),
        new(
            Id: "slice",
            Group: "Utilities",
            Kind: "function",
            Signature: "slice(arr, start[, end])",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Slices a JSON array or string (supports negative indices).",
            Example: "slice(vars.items, 0, 5)"),
        new(
            Id: "pluck",
            Group: "Utilities",
            Kind: "function",
            Signature: "pluck(arr, fieldPath)",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Extracts a dotted field path from every object in a JSON array.",
            Example: "pluck(vars.items, \"itemId\")"),
        new(
            Id: "where",
            Group: "Utilities",
            Kind: "function",
            Signature: "where(arr, fieldPath, op, value)",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Filters a JSON array using ==, !=, <, <=, >, >=, contains, startsWith, or endsWith.",
            Example: "where(vars.items, \"qty\", \">=\", 3)"),
        new(
            Id: "find",
            Group: "Utilities",
            Kind: "function",
            Signature: "find(arr, fieldPath, value)",
            ReturnType: "any",
            ThreadingMode: "Pure",
            Description: "Returns the first element whose fieldPath equals value, or null.",
            Example: "find(vars.items, \"name\", \"Tsai tou Vounou\")"),
        new(
            Id: "includes",
            Group: "Utilities",
            Kind: "function",
            Signature: "includes(arr, value)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "True if a JSON array contains value (or string contains substring).",
            Example: "includes(vars.zones, world.territoryId)"),
        new(
            Id: "sum",
            Group: "Utilities",
            Kind: "function",
            Signature: "sum(arr[, fieldPath])",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Sums numeric elements or a numeric field path across a JSON array.",
            Example: "sum(vars.items, \"qty\")"),

        // Strings / Math / Time / Types (16)
        new(
            Id: "split",
            Group: "Utilities",
            Kind: "function",
            Signature: "split(str, sep)",
            ReturnType: "array",
            ThreadingMode: "Pure",
            Description: "Splits a string by separator into a JSON array of strings.",
            Example: "split(\"a,b,c\", \",\")"),
        new(
            Id: "join",
            Group: "Utilities",
            Kind: "function",
            Signature: "join(arr, sep)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Joins JSON array elements into a string with separator.",
            Example: "join(vars.names, \", \")"),
        new(
            Id: "trim",
            Group: "Utilities",
            Kind: "function",
            Signature: "trim(s)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Removes leading and trailing whitespace.",
            Example: "trim($json.text)"),
        new(
            Id: "lower",
            Group: "Utilities",
            Kind: "function",
            Signature: "lower(s)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Converts a string to lowercase.",
            Example: "lower(target.name)"),
        new(
            Id: "upper",
            Group: "Utilities",
            Kind: "function",
            Signature: "upper(s)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Converts a string to uppercase.",
            Example: "upper(vars.code)"),
        new(
            Id: "replace",
            Group: "Utilities",
            Kind: "function",
            Signature: "replace(str, old, new)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Replaces all literal occurrences of old with new.",
            Example: "replace(target.name, \" \", \"_\")"),
        new(
            Id: "startsWith",
            Group: "Utilities",
            Kind: "function",
            Signature: "startsWith(str, prefix)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "True if str begins with prefix (ordinal).",
            Example: "startsWith(target.name, \"Grigge\")"),
        new(
            Id: "endsWith",
            Group: "Utilities",
            Kind: "function",
            Signature: "endsWith(str, suffix)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "True if str ends with suffix (ordinal).",
            Example: "endsWith(target.name, \"HQ\")"),
        new(
            Id: "round",
            Group: "Utilities",
            Kind: "function",
            Signature: "round(n[, digits])",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Rounds a number to digits decimal places (default 0).",
            Example: "round(target.distance, 1)"),
        new(
            Id: "floor",
            Group: "Utilities",
            Kind: "function",
            Signature: "floor(n)",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Rounds a number down to the nearest integer.",
            Example: "floor(target.distance)"),
        new(
            Id: "ceil",
            Group: "Utilities",
            Kind: "function",
            Signature: "ceil(n)",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Rounds a number up to the nearest integer.",
            Example: "ceil(target.distance)"),
        new(
            Id: "abs",
            Group: "Utilities",
            Kind: "function",
            Signature: "abs(n)",
            ReturnType: "number",
            ThreadingMode: "Pure",
            Description: "Absolute value of a number.",
            Example: "abs(vars.delta)"),
        new(
            Id: "now",
            Group: "Utilities",
            Kind: "function",
            Signature: "now()",
            ReturnType: "int",
            ThreadingMode: "Pure",
            Description: "Current UTC Unix epoch time in milliseconds (via TimeProvider).",
            Example: "now() >= vars.nextRunMs"),
        new(
            Id: "coalesce",
            Group: "Utilities",
            Kind: "function",
            Signature: "coalesce(a, b, ...)",
            ReturnType: "any",
            ThreadingMode: "Pure",
            Description: "Returns the first non-null argument.",
            Example: "coalesce(vars.overrideId, vars.defaultId)"),
        new(
            Id: "typeOf",
            Group: "Utilities",
            Kind: "function",
            Signature: "typeOf(v)",
            ReturnType: "string",
            ThreadingMode: "Pure",
            Description: "Returns null, bool, int, double, string, array, or object.",
            Example: "typeOf(vars.payload) == \"array\""),
        new(
            Id: "isNull",
            Group: "Utilities",
            Kind: "function",
            Signature: "isNull(v)",
            ReturnType: "bool",
            ThreadingMode: "Pure",
            Description: "True only when value is null.",
            Example: "isNull($json.error)")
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
