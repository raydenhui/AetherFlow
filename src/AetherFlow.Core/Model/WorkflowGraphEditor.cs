using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Model;

public enum WorkflowHealthStatus
{
    Valid,
    Warnings,
    Invalid
}

public sealed record WorkflowHealthSummary(
    WorkflowHealthStatus Status,
    IReadOnlyList<ValidationIssue> SaveIssues,
    IReadOnlyList<ValidationIssue> RunIssues,
    int ErrorCount,
    int WarningCount,
    bool CanSave,
    bool CanRun,
    string? FirstIssueMessage,
    string? FirstIssueSeverity);

public sealed record WorkflowTransferResult(
    bool Success,
    WorkflowGraph? Workflow = null,
    string? Json = null,
    string? Error = null);

/// <summary>
/// Pure, deterministic workflow document editor and transfer engine.
/// Powers the standalone in-game ImGui workflow editor (with zero Dalamud/ImGui coupling)
/// so users can create, edit, reorder, connect, duplicate, import, and export workflows
/// without opening a browser.
/// </summary>
public static partial class WorkflowGraphEditor
{
    private static readonly HashSet<string> OutputOnlyPorts = new(StringComparer.Ordinal)
    {
        "exec.out", "exec.true", "exec.false", "exec.body", "exec.done", "exec.error",
        "exec.case1", "exec.case2", "exec.case3", "exec.case4", "exec.default"
    };

    private static readonly HashSet<string> ValidVarTypes = new(StringComparer.Ordinal)
    {
        "string", "int", "float", "bool", "json"
    };

    private static readonly HashSet<string> ValidRoutings = new(StringComparer.OrdinalIgnoreCase)
    {
        "bezier", "step", "straight"
    };

    public static WorkflowGraph Clone(WorkflowGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var json = WorkflowJson.Serialize(graph);
        return WorkflowJson.Deserialize<WorkflowGraph>(json)
               ?? throw new InvalidOperationException("Failed to clone workflow graph.");
    }

    public static string SlugifyId(string? name, IEnumerable<string>? existingIds = null)
    {
        var raw = (name ?? string.Empty).Trim().ToLowerInvariant();
        var slug = NonSlugCharRegex().Replace(raw, "-").Trim('-');
        if (slug.Length > 64)
            slug = slug[..64].TrimEnd('-');
        if (string.IsNullOrEmpty(slug) || !WorkflowGraph.IsValidId(slug))
            slug = "workflow";

        if (existingIds is null)
            return slug;

        var used = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(slug))
            return slug;

        for (var i = 2; i < 10_000; i++)
        {
            var suffix = $"-{i}";
            var maxBase = Math.Max(1, 64 - suffix.Length);
            var basePart = slug.Length > maxBase ? slug[..maxBase].TrimEnd('-') : slug;
            var candidate = basePart + suffix;
            if (!used.Contains(candidate))
                return candidate;
        }

        return $"wf-{Guid.NewGuid().ToString("N")[..8]}";
    }

    public static WorkflowGraph CreateBlank(
        string id,
        string name,
        string description = "",
        int defaultTimeoutMs = 10_000,
        int defaultMaxRetries = 0)
    {
        var safeName = string.IsNullOrWhiteSpace(name) ? "New Workflow" : name.Trim();
        var safeId = WorkflowGraph.IsValidId(id) ? id.Trim() : SlugifyId(safeName);

        return new WorkflowGraph
        {
            SchemaVersion = WorkflowGraph.CurrentSchemaVersion,
            Id = safeId,
            Name = safeName,
            Description = description?.Trim() ?? string.Empty,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            RequiredPacks = ["core.builtin"],
            Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal),
            Nodes =
            [
                new WorkflowNode
                {
                    Id = "n_start",
                    Type = "core.start",
                    Label = "Start",
                    Position = new NodePosition(60, 160),
                    Config = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                    Resilience = new NodeResilienceConfig
                    {
                        TimeoutMs = Math.Max(0, defaultTimeoutMs),
                        MaxRetries = Math.Max(0, defaultMaxRetries),
                        RetryDelayMs = 500
                    }
                }
            ],
            Edges = []
        };
    }

    public static WorkflowGraph UpdateMetadata(
        WorkflowGraph graph,
        string? newId = null,
        string? newName = null,
        string? newDescription = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return graph with
        {
            Id = newId is not null ? newId.Trim() : graph.Id,
            Name = newName is not null ? newName.Trim() : graph.Name,
            Description = newDescription is not null ? newDescription : graph.Description
        };
    }

    public static (WorkflowGraph Graph, WorkflowNode? Added) AddNode(
        WorkflowGraph graph,
        NodeDefinition schema,
        NodePosition? position = null,
        int defaultTimeoutMs = 10_000,
        int defaultMaxRetries = 0)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(schema);

        if (string.Equals(schema.TypeId, "core.start", StringComparison.Ordinal) &&
            graph.Nodes.Any(static n => string.Equals(n.Type, "core.start", StringComparison.Ordinal)))
        {
            return (graph, null);
        }

        var nextId = NextUniqueId("n", graph.Nodes.Select(static n => n.Id));
        var config = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var p in schema.Parameters)
            config[p.Key] = p.DefaultValue;

        var pos = position ?? ComputeNextNodePosition(graph);
        var node = new WorkflowNode
        {
            Id = nextId,
            Type = schema.TypeId,
            Label = schema.DisplayName,
            Position = new NodePosition(Math.Round(pos.X), Math.Round(pos.Y)),
            Config = config,
            Resilience = new NodeResilienceConfig
            {
                TimeoutMs = Math.Max(0, defaultTimeoutMs),
                MaxRetries = Math.Max(0, defaultMaxRetries),
                RetryDelayMs = 500
            }
        };

        var nodes = new List<WorkflowNode>(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(node);
        return (graph with { Nodes = nodes }, node);
    }

    public static WorkflowGraph UpdateNodeLabel(WorkflowGraph graph, string nodeId, string label)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return ReplaceNode(graph, nodeId, n => n with { Label = label });
    }

    public static WorkflowGraph SetNodeDisabled(WorkflowGraph graph, string nodeId, bool disabled)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return ReplaceNode(graph, nodeId, n =>
            string.Equals(n.Type, "core.start", StringComparison.Ordinal)
                ? n
                : n with { Disabled = disabled });
    }

    public static WorkflowGraph UpdateNodePosition(WorkflowGraph graph, string nodeId, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!double.IsFinite(x) || !double.IsFinite(y)) return graph;
        return ReplaceNode(graph, nodeId, n => n with { Position = new NodePosition(Math.Round(x), Math.Round(y)) });
    }

    public static WorkflowGraph UpdateNodeParameter(
        WorkflowGraph graph,
        string nodeId,
        string paramKey,
        WorkflowValue value)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrWhiteSpace(paramKey)) return graph;

        return ReplaceNode(graph, nodeId, n =>
        {
            var nextConfig = new Dictionary<string, WorkflowValue>(n.Config, StringComparer.Ordinal)
            {
                [paramKey] = value
            };
            return n with { Config = nextConfig };
        });
    }

    public static (WorkflowGraph Graph, string? Error) ReplaceNodeConfigFromJson(
        WorkflowGraph graph,
        string nodeId,
        string rawJson)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrWhiteSpace(rawJson))
            return (graph, "JSON config cannot be empty.");

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (graph, "Node config must be a JSON object.");

            var nextConfig = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
                nextConfig[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);

            var updated = ReplaceNode(graph, nodeId, n => n with { Config = nextConfig });
            return (updated, null);
        }
        catch (JsonException ex)
        {
            return (graph, $"Invalid JSON: {ex.Message}");
        }
    }

    public static WorkflowGraph UpdateNodeResilience(
        WorkflowGraph graph,
        string nodeId,
        int? timeoutMs = null,
        int? maxRetries = null,
        int? retryDelayMs = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return ReplaceNode(graph, nodeId, n => n with
        {
            Resilience = new NodeResilienceConfig
            {
                TimeoutMs = Math.Max(0, timeoutMs ?? n.Resilience.TimeoutMs),
                MaxRetries = Math.Max(0, maxRetries ?? n.Resilience.MaxRetries),
                RetryDelayMs = Math.Max(0, retryDelayMs ?? n.Resilience.RetryDelayMs)
            }
        });
    }

    public static WorkflowGraph UpdateNodeCompletion(
        WorkflowGraph graph,
        string nodeId,
        bool? enabled = null,
        string? preset = null,
        string? presetTarget = null,
        string? condition = null,
        int? pollIntervalMs = null,
        int? timeoutMs = null,
        int? stableForMs = null,
        string? onTimeout = null,
        bool clear = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (clear)
            return ReplaceNode(graph, nodeId, static n => n with { Completion = null });

        return ReplaceNode(graph, nodeId, n =>
        {
            var cur = n.Completion ?? new NodeCompletionConfig();
            var nextPreset = preset is not null ? NodeCompletionPresets.NormalizePreset(preset) : cur.Preset;
            var nextTarget = presetTarget is not null
                ? (string.IsNullOrWhiteSpace(presetTarget) ? null : presetTarget.Trim())
                : cur.PresetTarget;
            var nextCondition = condition ?? cur.Condition;
            var nextPoll = Math.Clamp(pollIntervalMs ?? cur.PollIntervalMs, NodeCompletionPresets.MinPollIntervalMs, NodeCompletionPresets.MaxPollIntervalMs);
            var nextTimeout = Math.Max(0, timeoutMs ?? cur.TimeoutMs);
            var nextStable = Math.Max(0, stableForMs ?? cur.StableForMs);
            var nextOnTimeout = onTimeout is not null ? NodeCompletionPresets.NormalizeOnTimeout(onTimeout) : cur.OnTimeout;

            return n with
            {
                Completion = new NodeCompletionConfig
                {
                    Enabled = enabled ?? cur.Enabled,
                    Preset = nextPreset,
                    PresetTarget = nextTarget,
                    Condition = nextCondition,
                    PollIntervalMs = nextPoll,
                    TimeoutMs = nextTimeout,
                    StableForMs = nextStable,
                    OnTimeout = nextOnTimeout
                }
            };
        });
    }

    /// <summary>
    /// Returns true when a game.* node carries an explicit or effective literal settleMs below 350 ms
    /// and does not have a post-action completion condition enabled.
    /// </summary>
    public static bool ShouldShowLowSettleHint(
        WorkflowNode node,
        NodeDefinition? def,
        out int currentSettleMs,
        out int recommendedSettleMs)
    {
        currentSettleMs = 0;
        recommendedSettleMs = 450;

        if (node is null || def is null || !node.Type.StartsWith("game.", StringComparison.Ordinal))
            return false;

        if (node.Completion is { Enabled: true })
            return false;

        var settleParam = def.Parameters.FirstOrDefault(static p => string.Equals(p.Key, "settleMs", StringComparison.Ordinal));
        if (settleParam is null)
            return false;

        recommendedSettleMs = (int)settleParam.DefaultValue.AsInt(450);

        if (!node.Config.TryGetValue("settleMs", out var raw))
            return false;

        if (raw.Kind == WorkflowValueKind.String && raw.StringValue is not null)
        {
            if (raw.StringValue.Contains("{{", StringComparison.Ordinal))
                return false;
            if (!int.TryParse(raw.StringValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentSettleMs))
                return false;
        }
        else if (raw.IsNumber)
        {
            currentSettleMs = (int)raw.AsInt();
        }
        else
        {
            return false;
        }

        return currentSettleMs < 350 && recommendedSettleMs >= 350;
    }

    public static (WorkflowGraph Graph, WorkflowNode? Copy) DuplicateNode(WorkflowGraph graph, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var src = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (src is null || string.Equals(src.Type, "core.start", StringComparison.Ordinal))
            return (graph, null);

        var nextId = NextUniqueId("n", graph.Nodes.Select(static n => n.Id));
        var copy = src with
        {
            Id = nextId,
            Position = new NodePosition(src.Position.X + 48, src.Position.Y + 48),
            Config = new Dictionary<string, WorkflowValue>(src.Config, StringComparer.Ordinal),
            Resilience = src.Resilience with { },
            Completion = src.Completion is not null ? src.Completion with { } : null
        };

        var nodes = new List<WorkflowNode>(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(copy);
        return (graph with { Nodes = nodes }, copy);
    }

    public static (WorkflowGraph Graph, bool Deleted) DeleteNode(WorkflowGraph graph, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var target = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (target is null || string.Equals(target.Type, "core.start", StringComparison.Ordinal))
            return (graph, false);

        var nextNodes = graph.Nodes.Where(n => !string.Equals(n.Id, nodeId, StringComparison.Ordinal)).ToList();
        var nextEdges = graph.Edges.Where(e =>
            !string.Equals(e.FromNode, nodeId, StringComparison.Ordinal) &&
            !string.Equals(e.ToNode, nodeId, StringComparison.Ordinal)).ToList();

        return (graph with { Nodes = nextNodes, Edges = nextEdges }, true);
    }

    public static WorkflowGraph MoveNodeOrder(WorkflowGraph graph, string nodeId, int delta)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (delta == 0) return graph;

        var idx = graph.Nodes.FindIndex(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (idx < 0) return graph;

        var targetIdx = Math.Clamp(idx + delta, 0, graph.Nodes.Count - 1);
        if (targetIdx == idx) return graph;

        var nextNodes = new List<WorkflowNode>(graph.Nodes);
        var item = nextNodes[idx];
        nextNodes.RemoveAt(idx);
        nextNodes.Insert(targetIdx, item);
        return graph with { Nodes = nextNodes };
    }

    public static (WorkflowGraph Graph, WorkflowEdge? Added) Connect(
        WorkflowGraph graph,
        string fromNode,
        string fromPort,
        string toNode,
        string toPort)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrWhiteSpace(fromNode) ||
            string.IsNullOrWhiteSpace(fromPort) ||
            string.IsNullOrWhiteSpace(toNode) ||
            string.IsNullOrWhiteSpace(toPort))
        {
            return (graph, null);
        }

        if (string.Equals(fromNode, toNode, StringComparison.Ordinal))
            return (graph, null);

        if (string.Equals(fromPort, "exec.in", StringComparison.Ordinal) || OutputOnlyPorts.Contains(toPort))
            return (graph, null);

        if (!graph.Nodes.Any(n => string.Equals(n.Id, fromNode, StringComparison.Ordinal)) ||
            !graph.Nodes.Any(n => string.Equals(n.Id, toNode, StringComparison.Ordinal)))
        {
            return (graph, null);
        }

        var existingExact = graph.Edges.FirstOrDefault(e =>
            string.Equals(e.FromNode, fromNode, StringComparison.Ordinal) &&
            string.Equals(e.FromPort, fromPort, StringComparison.Ordinal) &&
            string.Equals(e.ToNode, toNode, StringComparison.Ordinal) &&
            string.Equals(e.ToPort, toPort, StringComparison.Ordinal));
        if (existingExact is not null)
            return (graph, existingExact);

        // Replace existing outgoing edge on the same (fromNode, fromPort)
        var filtered = graph.Edges.Where(e =>
            !(string.Equals(e.FromNode, fromNode, StringComparison.Ordinal) &&
              string.Equals(e.FromPort, fromPort, StringComparison.Ordinal))).ToList();

        var edge = new WorkflowEdge
        {
            Id = NextUniqueId("e", filtered.Select(static e => e.Id)),
            FromNode = fromNode,
            FromPort = fromPort,
            ToNode = toNode,
            ToPort = toPort
        };
        filtered.Add(edge);

        return (graph with { Edges = filtered }, edge);
    }

    public static WorkflowGraph DisconnectPort(WorkflowGraph graph, string fromNode, string fromPort)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var filtered = graph.Edges.Where(e =>
            !(string.Equals(e.FromNode, fromNode, StringComparison.Ordinal) &&
              string.Equals(e.FromPort, fromPort, StringComparison.Ordinal))).ToList();
        return filtered.Count == graph.Edges.Count ? graph : graph with { Edges = filtered };
    }

    public static WorkflowGraph UpdateEdgeStyle(
        WorkflowGraph graph,
        string edgeId,
        string? routing = null,
        string? loopSide = null,
        bool? aboveNodes = null,
        string? color = null,
        string? label = null,
        bool clearRouting = false,
        bool clearLoopSide = false,
        bool clearAboveNodes = false,
        bool clearColor = false,
        bool clearLabel = false,
        bool clearBend = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var idx = graph.Edges.FindIndex(e => string.Equals(e.Id, edgeId, StringComparison.Ordinal));
        if (idx < 0) return graph;

        var cur = graph.Edges[idx];
        var nextRouting = clearRouting
            ? null
            : (routing is not null
                ? (ValidRoutings.Contains(routing.Trim()) ? routing.Trim().ToLowerInvariant() : null)
                : cur.Routing);

        var nextLoopSide = clearLoopSide
            ? null
            : (loopSide is not null
                ? (string.Equals(loopSide.Trim(), "bottom", StringComparison.OrdinalIgnoreCase) ? "bottom" : "top")
                : cur.LoopSide);

        var nextAbove = clearAboveNodes ? null : (aboveNodes ?? cur.AboveNodes);
        var nextColor = clearColor ? null : (color is not null ? (string.IsNullOrWhiteSpace(color) ? null : color.Trim()) : cur.Color);
        var nextLabel = clearLabel ? null : (label is not null ? (string.IsNullOrWhiteSpace(label) ? null : label.Trim()) : cur.Label);
        var nextBend = clearBend ? null : cur.Bend;

        var updated = cur with
        {
            Routing = nextRouting,
            LoopSide = nextLoopSide,
            AboveNodes = nextAbove,
            Color = nextColor,
            Label = nextLabel,
            Bend = nextBend
        };

        var edges = new List<WorkflowEdge>(graph.Edges);
        edges[idx] = updated;
        return graph with { Edges = edges };
    }

    public static (WorkflowGraph Graph, bool Deleted) DeleteEdge(WorkflowGraph graph, string edgeId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var nextEdges = graph.Edges.Where(e => !string.Equals(e.Id, edgeId, StringComparison.Ordinal)).ToList();
        return nextEdges.Count == graph.Edges.Count ? (graph, false) : (graph with { Edges = nextEdges }, true);
    }

    public static (WorkflowGraph Graph, bool Added) AddVariable(
        WorkflowGraph graph,
        string name,
        string type = "string",
        string rawDefault = "",
        bool exposed = true,
        string? label = null,
        string? direction = null,
        bool required = false,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var key = (name ?? string.Empty).Trim();
        if (key.Length == 0 || graph.Variables.ContainsKey(key))
            return (graph, false);

        var normalizedType = NormalizeVarType(type);
        var vars = new Dictionary<string, WorkflowVariable>(graph.Variables, StringComparer.Ordinal)
        {
            [key] = new WorkflowVariable
            {
                Type = normalizedType,
                Default = CoerceVariableDefault(rawDefault, normalizedType),
                Exposed = exposed,
                Label = string.IsNullOrWhiteSpace(label) ? key : label.Trim(),
                Direction = WorkflowContractInfo.NormalizeDirection(direction),
                Required = required,
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
            }
        };

        return (graph with { Variables = vars }, true);
    }

    public static (WorkflowGraph Graph, bool Updated) UpdateVariable(
        WorkflowGraph graph,
        string name,
        string? type = null,
        string? rawDefault = null,
        bool? exposed = null,
        string? label = null,
        string? direction = null,
        bool? required = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.Variables.TryGetValue(name, out var existing))
            return (graph, false);

        var nextType = type is not null ? NormalizeVarType(type) : NormalizeVarType(existing.Type);
        var nextDefault = rawDefault is not null
            ? CoerceVariableDefault(rawDefault, nextType)
            : CoerceVariableDefault(existing.Default.AsString(), nextType);

        var vars = new Dictionary<string, WorkflowVariable>(graph.Variables, StringComparer.Ordinal)
        {
            [name] = new WorkflowVariable
            {
                Type = nextType,
                Default = nextDefault,
                Exposed = exposed ?? existing.Exposed,
                Label = label is not null ? (string.IsNullOrWhiteSpace(label) ? name : label.Trim()) : existing.Label,
                Direction = direction is not null ? WorkflowContractInfo.NormalizeDirection(direction) : WorkflowContractInfo.NormalizeDirection(existing.Direction),
                Required = required ?? existing.Required,
                Description = description is not null ? (string.IsNullOrWhiteSpace(description) ? null : description.Trim()) : existing.Description
            }
        };

        return (graph with { Variables = vars }, true);
    }

    /// <summary>
    /// Rewrites static <c>core.subWorkflow</c> <c>workflowId</c> references from <paramref name="oldTargetId"/>
    /// to <paramref name="newTargetId"/> without mutating the original graph.
    /// </summary>
    public static (WorkflowGraph Graph, int ReplacedCount) RewriteSubWorkflowReferences(
        WorkflowGraph graph,
        string oldTargetId,
        string newTargetId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrWhiteSpace(oldTargetId) || string.IsNullOrWhiteSpace(newTargetId) ||
            string.Equals(oldTargetId, newTargetId, StringComparison.Ordinal))
        {
            return (graph, 0);
        }

        var replaced = 0;
        var nextNodes = new List<WorkflowNode>(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            if (string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal) &&
                node.Config.TryGetValue("workflowId", out var rawVal) &&
                rawVal.Kind == WorkflowValueKind.String &&
                string.Equals(rawVal.StringValue?.Trim(), oldTargetId, StringComparison.Ordinal))
            {
                var nextConfig = new Dictionary<string, WorkflowValue>(node.Config, StringComparer.Ordinal)
                {
                    ["workflowId"] = WorkflowValue.FromString(newTargetId)
                };
                nextNodes.Add(node with { Config = nextConfig });
                replaced++;
            }
            else
            {
                nextNodes.Add(node);
            }
        }

        return replaced > 0 ? (graph with { Nodes = nextNodes }, replaced) : (graph, 0);
    }

    public static (WorkflowGraph Graph, bool Renamed) RenameVariable(WorkflowGraph graph, string oldName, string newName)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var next = (newName ?? string.Empty).Trim();
        if (next.Length == 0 || string.Equals(oldName, next, StringComparison.Ordinal))
            return (graph, false);
        if (!graph.Variables.ContainsKey(oldName) || graph.Variables.ContainsKey(next))
            return (graph, false);

        var rebuilt = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal);
        foreach (var (k, v) in graph.Variables)
        {
            if (string.Equals(k, oldName, StringComparison.Ordinal))
            {
                var updatedLabel = string.IsNullOrWhiteSpace(v.Label) || string.Equals(v.Label, oldName, StringComparison.Ordinal)
                    ? next
                    : v.Label;
                rebuilt[next] = v with { Label = updatedLabel };
            }
            else
            {
                rebuilt[k] = v;
            }
        }

        return (graph with { Variables = rebuilt }, true);
    }

    public static (WorkflowGraph Graph, bool Deleted) DeleteVariable(WorkflowGraph graph, string name)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.Variables.ContainsKey(name))
            return (graph, false);

        var vars = new Dictionary<string, WorkflowVariable>(graph.Variables, StringComparer.Ordinal);
        vars.Remove(name);
        return (graph with { Variables = vars }, true);
    }

    public static WorkflowValue ParseParameterInput(string raw, ParameterFieldType fieldType)
    {
        var text = raw ?? string.Empty;
        if (text.Contains("{{", StringComparison.Ordinal))
            return WorkflowValue.FromString(text);

        return fieldType switch
        {
            ParameterFieldType.Bool => bool.TryParse(text.Trim(), out var b)
                ? WorkflowValue.FromBool(b)
                : WorkflowValue.FromString(text),
            ParameterFieldType.Int or ParameterFieldType.ItemPicker or ParameterFieldType.NpcPicker or ParameterFieldType.LevePicker =>
                long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                    ? WorkflowValue.FromInt(l)
                    : WorkflowValue.FromString(text),
            ParameterFieldType.Float =>
                double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                    ? WorkflowValue.FromDouble(d)
                    : WorkflowValue.FromString(text),
            _ => WorkflowValue.FromString(text)
        };
    }

    public static WorkflowValue CoerceVariableDefault(string? raw, string type)
    {
        var text = (raw ?? string.Empty).Trim();
        return NormalizeVarType(type) switch
        {
            "int" => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                ? WorkflowValue.FromInt(l)
                : (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dl) && double.IsFinite(dl)
                    ? WorkflowValue.FromInt((long)Math.Truncate(dl))
                    : WorkflowValue.FromInt(0)),
            "float" => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                ? WorkflowValue.FromDouble(d)
                : WorkflowValue.FromDouble(0),
            "bool" => WorkflowValue.FromBool(
                string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1"),
            "json" => string.IsNullOrWhiteSpace(text)
                ? WorkflowValue.FromJson("{}")
                : (WorkflowValue.TryParseJsonStrict(text, out var parsedJson, out _)
                    ? parsedJson
                    : WorkflowValue.FromJson(text)),
            _ => WorkflowValue.FromString(raw ?? string.Empty)
        };
    }

    public static WorkflowHealthSummary EvaluateHealth(
        WorkflowGraph graph,
        INodeRegistry registry,
        IWorkflowResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(registry);

        var saveIssues = WorkflowValidator.ValidateForSave(graph, registry, resolver);
        var runIssues = WorkflowValidator.ValidateForRun(graph, registry, resolver);

        var errors = runIssues.Where(static i => i.Severity == ValidationSeverity.Error).ToList();
        var warnings = runIssues.Where(static i => i.Severity == ValidationSeverity.Warning).ToList();
        var canSave = !saveIssues.Any(static i => i.Severity == ValidationSeverity.Error);
        var canRun = errors.Count == 0;

        var status = errors.Count > 0
            ? WorkflowHealthStatus.Invalid
            : (warnings.Count > 0 ? WorkflowHealthStatus.Warnings : WorkflowHealthStatus.Valid);

        var first = errors.FirstOrDefault() ?? warnings.FirstOrDefault();

        return new WorkflowHealthSummary(
            Status: status,
            SaveIssues: saveIssues,
            RunIssues: runIssues,
            ErrorCount: errors.Count,
            WarningCount: warnings.Count,
            CanSave: canSave,
            CanRun: canRun,
            FirstIssueMessage: first?.Message,
            FirstIssueSeverity: first?.Severity.ToString().ToLowerInvariant());
    }

    public static WorkflowTransferResult ExportToJson(WorkflowGraph graph, bool sanitize = false)
    {
        if (graph is null)
            return new WorkflowTransferResult(false, Error: "Workflow is null.");

        try
        {
            var exported = sanitize
                ? Storage.WorkflowShareCodec.SanitizeForSharing(graph, stripSenderFilters: true)
                : graph with { RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(graph) };
            return new WorkflowTransferResult(true, Workflow: exported, Json: WorkflowJson.Serialize(exported));
        }
        catch (Exception ex)
        {
            return new WorkflowTransferResult(false, Error: $"Failed to serialize workflow: {ex.Message}");
        }
    }

    public static WorkflowTransferResult ImportFromJson(
        string json,
        INodeRegistry? registry = null,
        IEnumerable<string>? existingIds = null,
        bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new WorkflowTransferResult(false, Error: "Workflow JSON cannot be empty.");

        WorkflowGraph? parsed;
        try
        {
            parsed = WorkflowJson.Deserialize<WorkflowGraph>(json);
        }
        catch (Exception ex)
        {
            return new WorkflowTransferResult(false, Error: $"Invalid JSON: {ex.Message}");
        }

        if (parsed is null)
            return new WorkflowTransferResult(false, Error: "Deserialized workflow was null.");

        parsed = parsed with { TriggersEnabled = false };

        if (!overwrite && existingIds is not null)
        {
            var used = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(parsed.Id) && used.Contains(parsed.Id))
            {
                var nextId = SlugifyId(parsed.Id, used);
                parsed = parsed with { Id = nextId };
            }
        }

        var saveIssues = WorkflowValidator.ValidateForSave(parsed, registry);
        var saveErrors = saveIssues.Where(static i => i.Severity == ValidationSeverity.Error).ToList();
        if (saveErrors.Count > 0)
            return new WorkflowTransferResult(false, Error: string.Join("; ", saveErrors.Select(static e => e.Message)));

        return new WorkflowTransferResult(true, Workflow: parsed, Json: WorkflowJson.Serialize(parsed));
    }

    /// <summary>
    /// Extracts a selected subgraph from <paramref name="parent"/> into a new reusable child workflow
    /// with inferred typed input/output/inout contracts and replaces the selection with a single wired
    /// <c>core.subWorkflow</c> node without mutating the original graph.
    /// </summary>
    public static SubWorkflowExtractionResult ExtractToSubWorkflow(
        WorkflowGraph parent,
        IEnumerable<string> selectedNodeIds,
        string newId,
        string newName,
        INodeRegistry? registry = null,
        IEnumerable<string>? existingWorkflowIds = null,
        IWorkflowResolver? resolver = null)
        => WorkflowSubWorkflowExtractor.Extract(
            parent,
            selectedNodeIds,
            newId,
            newName,
            registry,
            existingWorkflowIds,
            resolver);

    public static IReadOnlyList<WorkflowGraph> FilterWorkflows(
        IEnumerable<WorkflowGraph> workflows,
        INodeRegistry registry,
        IWorkflowResolver? resolver,
        string? searchQuery,
        WorkflowHealthStatus? statusFilter)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(registry);

        var q = (searchQuery ?? string.Empty).Trim();
        var result = new List<WorkflowGraph>();

        foreach (var wf in workflows)
        {
            if (statusFilter is { } targetStatus)
            {
                var health = EvaluateHealth(wf, registry, resolver);
                if (health.Status != targetStatus)
                    continue;
            }

            if (q.Length > 0 && !MatchesWorkflowSearch(wf, q))
                continue;

            result.Add(wf);
        }

        return result;
    }

    public static IReadOnlyList<WorkflowGraph> FilterWorkflows(
        IEnumerable<WorkflowGraph> workflows,
        IReadOnlyDictionary<string, WorkflowHealthSummary> healthById,
        string? searchQuery,
        WorkflowHealthStatus? statusFilter)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(healthById);

        var q = (searchQuery ?? string.Empty).Trim();
        var result = new List<WorkflowGraph>();

        foreach (var wf in workflows)
        {
            if (statusFilter is { } targetStatus)
            {
                if (!healthById.TryGetValue(wf.Id, out var health) || health.Status != targetStatus)
                    continue;
            }

            if (q.Length > 0 && !MatchesWorkflowSearch(wf, q))
                continue;

            result.Add(wf);
        }

        return result;
    }

    private static bool MatchesWorkflowSearch(WorkflowGraph wf, string trimmedQuery)
        => wf.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
            || wf.Id.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
            || wf.Description.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
            || wf.Nodes.Any(n =>
                (n.Label ?? string.Empty).Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ||
                n.Type.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves the effective parameter value for UI controls, matching runtime legacy defaults
    /// (such as legacy <c>game.closeAddons</c> nodes carrying <c>addonNames</c> without <c>mode</c>).
    /// </summary>
    public static WorkflowValue GetEffectiveParameterValue(WorkflowNode node, ParameterDefinition param)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(param);

        if (node.Config.TryGetValue(param.Key, out var existing))
            return existing;

        if (string.Equals(node.Type, "game.closeAddons", StringComparison.Ordinal) &&
            string.Equals(param.Key, "mode", StringComparison.Ordinal) &&
            node.Config.ContainsKey("addonNames"))
        {
            return WorkflowValue.FromString("specific");
        }

        return param.DefaultValue;
    }

    /// <summary>
    /// Evaluates optional <see cref="ParameterDefinition.VisibleWhen"/> metadata against a node's
    /// effective config. Expression templates (<c>{{ ... }}</c>) fail open so runtime-computed modes
    /// never hide dependent parameters in the editor.
    /// </summary>
    public static bool IsParameterVisible(ParameterDefinition param, WorkflowNode node, NodeDefinition def)
    {
        ArgumentNullException.ThrowIfNull(param);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(def);

        if (param.VisibleWhen is null ||
            string.IsNullOrWhiteSpace(param.VisibleWhen.ParamKey) ||
            param.VisibleWhen.Values.Count == 0)
        {
            return true;
        }

        var key = param.VisibleWhen.ParamKey.Trim();
        var controller = def.Parameters.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        var currentVal = controller is not null
            ? GetEffectiveParameterValue(node, controller)
            : (node.Config.TryGetValue(key, out var existing) ? existing : WorkflowValue.Null);

        var actual = currentVal.AsString().Trim();
        if (actual.Contains("{{", StringComparison.Ordinal))
            return true;

        foreach (var allowed in param.VisibleWhen.Values)
        {
            if (string.Equals(actual, allowed?.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static WorkflowGraph ReplaceNode(WorkflowGraph graph, string nodeId, Func<WorkflowNode, WorkflowNode> transform)
    {
        var idx = graph.Nodes.FindIndex(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (idx < 0) return graph;

        var nodes = new List<WorkflowNode>(graph.Nodes);
        nodes[idx] = transform(nodes[idx]);
        return graph with { Nodes = nodes };
    }

    private static NodePosition ComputeNextNodePosition(WorkflowGraph graph)
    {
        if (graph.Nodes.Count == 0)
            return new NodePosition(60, 160);

        var maxX = graph.Nodes.Max(static n => n.Position.X);
        var last = graph.Nodes[^1];
        return new NodePosition(Math.Round(maxX + 320), Math.Round(last.Position.Y));
    }

    private static string NormalizeVarType(string? type)
    {
        var lower = (type ?? "string").Trim().ToLowerInvariant();
        return ValidVarTypes.Contains(lower) ? lower : "string";
    }

    private static string NextUniqueId(string prefix, IEnumerable<string> existing)
    {
        var used = new HashSet<string>(existing, StringComparer.Ordinal);
        for (var i = 1; i < 1_000_000; i++)
        {
            var candidate = $"{prefix}_{i}";
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    [GeneratedRegex("[^a-z0-9_-]+")]
    private static partial Regex NonSlugCharRegex();
}
