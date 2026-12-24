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
    ItemPicker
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
    IReadOnlyList<ParameterDefinition> Parameters);

public sealed record NodeResilienceConfig
{
    public int TimeoutMs { get; init; } = 10_000;
    public int MaxRetries { get; init; } = 0;
    public int RetryDelayMs { get; init; } = 500;
}
