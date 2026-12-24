using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherFlow.Core.Model;

public sealed record NodePosition(double X, double Y);

public sealed record WorkflowVariable
{
    public string Type { get; init; } = "string";
    public WorkflowValue Default { get; init; } = WorkflowValue.Null;
    public bool Exposed { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed record WorkflowNode
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public string? Label { get; init; }
    public NodePosition Position { get; init; } = new(0, 0);
    public Dictionary<string, WorkflowValue> Config { get; init; } = new(StringComparer.Ordinal);
    public NodeResilienceConfig Resilience { get; init; } = new();
}

public sealed record WorkflowEdge
{
    public required string Id { get; init; }
    public required string FromNode { get; init; }
    public required string FromPort { get; init; }
    public required string ToNode { get; init; }
    public required string ToPort { get; init; }
}

public sealed record WorkflowGraph
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public List<string> RequiredPacks { get; init; } = ["core.builtin"];
    public Dictionary<string, WorkflowVariable> Variables { get; init; } = new(StringComparer.Ordinal);
    public List<WorkflowNode> Nodes { get; init; } = [];
    public List<WorkflowEdge> Edges { get; init; } = [];

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (SchemaVersion <= 0 || SchemaVersion > CurrentSchemaVersion)
            errors.Add($"Unsupported schemaVersion '{SchemaVersion}'.");
        if (string.IsNullOrWhiteSpace(Id))
            errors.Add("Workflow Id cannot be empty.");
        if (string.IsNullOrWhiteSpace(Name))
            errors.Add("Workflow Name cannot be empty.");

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        var startCount = 0;
        foreach (var node in Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                errors.Add("Node Id cannot be empty.");
                continue;
            }
            if (!nodeIds.Add(node.Id))
                errors.Add($"Duplicate node Id '{node.Id}'.");
            if (string.Equals(node.Type, "core.start", StringComparison.Ordinal))
                startCount++;
        }

        if (startCount == 0)
            errors.Add("Workflow must contain a 'core.start' entry node.");
        else if (startCount > 1)
            errors.Add("Workflow cannot contain more than one 'core.start' node.");

        foreach (var edge in Edges)
        {
            if (!nodeIds.Contains(edge.FromNode))
                errors.Add($"Edge '{edge.Id}' references missing source node '{edge.FromNode}'.");
            if (!nodeIds.Contains(edge.ToNode))
                errors.Add($"Edge '{edge.Id}' references missing target node '{edge.ToNode}'.");
        }

        return errors;
    }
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
