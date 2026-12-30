using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AetherFlow.Core.Model;

public sealed record NodePosition(double X, double Y);

public sealed record WorkflowVariable
{
    public string Type { get; init; } = "string";
    public WorkflowValue Default { get; init; } = WorkflowValue.Null;
    public bool Exposed { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Direction { get; init; } = "local";
    public bool Required { get; init; } = false;
    public string? Description { get; init; }
}

public sealed record WorkflowNode
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public string? Label { get; init; }
    public NodePosition Position { get; init; } = new(0, 0);
    public Dictionary<string, WorkflowValue> Config { get; init; } = new(StringComparer.Ordinal);
    public NodeResilienceConfig Resilience { get; init; } = new();
    public NodeCompletionConfig? Completion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Disabled { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record WorkflowEdge
{
    public required string Id { get; init; }
    public required string FromNode { get; init; }
    public required string FromPort { get; init; }
    public required string ToNode { get; init; }
    public required string ToPort { get; init; }
    public string? Routing { get; init; }
    public string? LoopSide { get; init; }
    public bool? AboveNodes { get; init; }
    public string? Color { get; init; }
    public string? Label { get; init; }
    public NodePosition? Bend { get; init; }
}

public sealed record WorkflowAnnotation
{
    public required string Id { get; init; }
    public string Kind { get; init; } = "note";
    public string Title { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public NodePosition Position { get; init; } = new(0, 0);
    public double Width { get; init; } = 240;
    public double Height { get; init; } = 140;
    public string? Color { get; init; }
}

public sealed partial record WorkflowGraph
{
    public const int CurrentSchemaVersion = 1;
    private readonly List<WorkflowAnnotation>? _annotations;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    public List<string> RequiredPacks { get; init; } = ["core.builtin"];
    public Dictionary<string, WorkflowVariable> Variables { get; init; } = new(StringComparer.Ordinal);
    public List<WorkflowNode> Nodes { get; init; } = [];
    public List<WorkflowEdge> Edges { get; init; } = [];
    public bool TriggersEnabled { get; init; } = false;
    public List<WorkflowTrigger>? Triggers { get; init; }

    public List<WorkflowAnnotation>? Annotations
    {
        get => _annotations is { Count: > 0 } ? _annotations : null;
        init => _annotations = value is { Count: > 0 } ? value : null;
    }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsValidId(string? id)
        => !string.IsNullOrWhiteSpace(id) &&
           SafeIdRegex().IsMatch(id) &&
           !ReservedDeviceNames.Contains(id);

    public IReadOnlyList<string> Validate()
        => WorkflowValidator.ValidateForSave(this)
            .Where(static issue => issue.Severity == ValidationSeverity.Error)
            .Select(static issue => issue.Message)
            .ToList();

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex SafeIdRegex();
}

public static class WorkflowJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
