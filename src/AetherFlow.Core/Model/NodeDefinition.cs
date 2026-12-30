using System.Text.Json;
using AetherFlow.Core.Abstractions;

namespace AetherFlow.Core.Model;

public enum ParameterFieldType
{
    String,
    Int,
    Float,
    Bool,
    Expression,
    Select,
    NpcPicker,
    AddonPicker,
    ItemPicker,
    MenuPicker,
    LevePicker,
    WorkflowPicker,
    Code
}

public sealed record PortDefinition(
    string Id,
    string Label,
    string Kind = "exec");

public sealed record ParameterOption(string Value, string Label);

public sealed record ParameterCondition(
    string ParamKey,
    IReadOnlyList<string> Values);

public sealed record ParameterDefinition(
    string Key,
    string Label,
    ParameterFieldType FieldType,
    WorkflowValue DefaultValue,
    bool AllowExpression = true,
    string? Description = null,
    IReadOnlyList<ParameterOption>? Options = null,
    ParameterCondition? VisibleWhen = null);

public sealed record NodeDefinition(
    string TypeId,
    string DisplayName,
    string Category,
    string Description,
    string AccentColor,
    IReadOnlyList<PortDefinition> ExecInputs,
    IReadOnlyList<PortDefinition> ExecOutputs,
    IReadOnlyList<ParameterDefinition> Parameters,
    bool SupportsCompletionCondition = false);

public sealed record NodeResilienceConfig
{
    public int TimeoutMs { get; init; } = 10_000;
    public int MaxRetries { get; init; } = 0;
    public int RetryDelayMs { get; init; } = 500;
}

/// <summary>
/// Optional post-action completion condition evaluated off-thread by WorkflowRunner
/// immediately after a node handler returns NodeOutcomeKind.Next.
/// </summary>
public sealed record NodeCompletionConfig
{
    public bool Enabled { get; init; } = false;
    public string Preset { get; init; } = "custom"; // "custom"|"addonClosed"|"addonOpened"|"notOccupied"|"levesDecreased"|"acceptedLevesChanged"|"gilChanged"
    public string? PresetTarget { get; init; }
    public string Condition { get; init; } = string.Empty;
    public int PollIntervalMs { get; init; } = 100; // clamped 20..5000 at runtime
    public int TimeoutMs { get; init; } = 5000;     // 0 = share remaining outer Resilience.TimeoutMs
    public int StableForMs { get; init; } = 0;      // condition must remain true continuously for N ms
    public string OnTimeout { get; init; } = "fault"; // "fault" | "continue"
}

/// <summary>
/// Lock-free pre-action GameStateSnapshot baseline exposed as $before inside completion expressions.
/// </summary>
public sealed record PreActionBaseline(
    int LeveAllowances,
    int AcceptedLeves,
    long Gil,
    uint TerritoryId,
    bool IsOccupied,
    uint TargetDataId,
    IReadOnlyList<string> VisibleAddons)
{
    public static PreActionBaseline Capture(GameStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new PreActionBaseline(
            LeveAllowances: snapshot.LeveAllowances,
            AcceptedLeves: snapshot.AcceptedLeveQuests,
            Gil: snapshot.Gil,
            TerritoryId: snapshot.TerritoryType,
            IsOccupied: snapshot.IsOccupied,
            TargetDataId: snapshot.TargetDataId,
            VisibleAddons: snapshot.VisibleAddons.OrderBy(static a => a, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public WorkflowValue ToWorkflowValue()
        => WorkflowValue.FromJsonElement(JsonSerializer.SerializeToElement(this, WorkflowJson.Options));
}

public static class NodeCompletionPresets
{
    public const int MinPollIntervalMs = 20;
    public const int MaxPollIntervalMs = 5000;

    public static readonly IReadOnlyList<string> AllPresets =
    [
        "custom",
        "addonClosed",
        "addonOpened",
        "notOccupied",
        "levesDecreased",
        "acceptedLevesChanged",
        "gilChanged"
    ];

    public static readonly IReadOnlyList<string> AllOnTimeoutModes =
    [
        "fault",
        "continue"
    ];

    public static bool IsValidPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
            return false;

        var trimmed = preset.Trim();
        foreach (var p in AllPresets)
        {
            if (string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string NormalizePreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
            return "custom";

        var trimmed = preset.Trim();
        foreach (var p in AllPresets)
        {
            if (string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return trimmed;
    }

    public static bool IsValidOnTimeout(string? onTimeout)
    {
        if (string.IsNullOrWhiteSpace(onTimeout))
            return false;

        var trimmed = onTimeout.Trim();
        return string.Equals(trimmed, "fault", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "continue", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeOnTimeout(string? onTimeout)
        => string.Equals(onTimeout?.Trim(), "continue", StringComparison.OrdinalIgnoreCase) ? "continue" : "fault";

    public static bool RequiresPresetTarget(string? preset)
        => string.Equals(preset?.Trim(), "addonClosed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(preset?.Trim(), "addonOpened", StringComparison.OrdinalIgnoreCase);

    public static bool TryResolveExpression(
        string? preset,
        string? resolvedTarget,
        string? customCondition,
        out string expression,
        out string? error)
    {
        expression = string.Empty;
        error = null;

        var normalized = NormalizePreset(preset);
        switch (normalized)
        {
            case "custom":
                if (string.IsNullOrWhiteSpace(customCondition))
                {
                    error = "Custom completion condition cannot be empty.";
                    return false;
                }
                expression = customCondition.Trim();
                return true;

            case "addonClosed":
                if (string.IsNullOrWhiteSpace(resolvedTarget))
                {
                    error = "Completion preset 'addonClosed' requires a non-empty addon target.";
                    return false;
                }
                expression = $"!ui.addonVisible(\"{EscapeStringLiteral(resolvedTarget.Trim())}\")";
                return true;

            case "addonOpened":
                if (string.IsNullOrWhiteSpace(resolvedTarget))
                {
                    error = "Completion preset 'addonOpened' requires a non-empty addon target.";
                    return false;
                }
                expression = $"ui.addonVisible(\"{EscapeStringLiteral(resolvedTarget.Trim())}\")";
                return true;

            case "notOccupied":
                expression = "!character.isOccupied";
                return true;

            case "levesDecreased":
                expression = "leves.allowances < $before.leveAllowances";
                return true;

            case "acceptedLevesChanged":
                expression = "leves.accepted != $before.acceptedLeves";
                return true;

            case "gilChanged":
                expression = "character.gil != $before.gil";
                return true;

            default:
                error = $"Unsupported completion preset '{preset}'.";
                return false;
        }
    }

    public static NodeCompletionConfig GetRecommendedConfig(string? nodeType) => nodeType switch
    {
        "game.handOverItem" => new NodeCompletionConfig { Enabled = true, Preset = "addonClosed", PresetTarget = "Request" },
        "game.completeTurnIn" => new NodeCompletionConfig { Enabled = true, Preset = "levesDecreased" },
        "game.selectYesNo" => new NodeCompletionConfig { Enabled = true, Preset = "addonClosed", PresetTarget = "SelectYesno" },
        "game.selectMenu" => new NodeCompletionConfig { Enabled = true, Preset = "addonClosed", PresetTarget = "SelectString" },
        "game.interactNpc" => new NodeCompletionConfig { Enabled = true, Preset = "addonOpened", PresetTarget = "SelectString" },
        "game.talkAdvance" => new NodeCompletionConfig { Enabled = true, Preset = "notOccupied", StableForMs = 200 },
        "game.closeAddons" => new NodeCompletionConfig { Enabled = true, Preset = "notOccupied", StableForMs = 200 },
        "game.leveAction" => new NodeCompletionConfig { Enabled = true, Preset = "acceptedLevesChanged" },
        _ => new NodeCompletionConfig { Enabled = true, Preset = "notOccupied", StableForMs = 200 }
    };

    private static string EscapeStringLiteral(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
