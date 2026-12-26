using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Isolated per-workflow execution frame pushed onto WorkflowRunner's call stack
/// for the root workflow and each nested core.subWorkflow invocation.
/// </summary>
public sealed class ExecutionFrame
{
    public ExecutionFrame(
        WorkflowGraph graph,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, WorkflowNode> nodesById,
        Dictionary<(string FromNode, string FromPort), WorkflowEdge> edgesBySource,
        WorkflowNode? currentNode,
        int depth,
        long startedTimestamp,
        string? callingNodeId = null,
        IReadOnlyDictionary<string, string>? outputBindings = null,
        WorkflowValue? triggerValue = null)
    {
        Graph = graph;
        Variables = variables;
        NodesById = nodesById;
        EdgesBySource = edgesBySource;
        CurrentNode = currentNode;
        Depth = depth;
        StartedTimestamp = startedTimestamp;
        CallingNodeId = callingNodeId;
        OutputBindings = outputBindings ?? new Dictionary<string, string>(StringComparer.Ordinal);
        TriggerValue = triggerValue;
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
        NodePins = new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal);
        LoopCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        LoopState = new Dictionary<string, object?>(StringComparer.Ordinal);
    }

    public WorkflowGraph Graph { get; }
    public Dictionary<string, WorkflowValue> Variables { get; }
    public Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>> NodeOutputs { get; }
    public Dictionary<string, NodePinSnapshot> NodePins { get; }
    public Dictionary<string, int> LoopCounters { get; }
    public Dictionary<string, object?> LoopState { get; }
    public Dictionary<string, WorkflowNode> NodesById { get; }
    public Dictionary<(string FromNode, string FromPort), WorkflowEdge> EdgesBySource { get; }
    public WorkflowNode? CurrentNode { get; set; }
    public string? LastEdgeId { get; set; }
    public IReadOnlyDictionary<string, WorkflowValue>? LastNodeOutputs { get; set; }
    public IReadOnlyDictionary<string, WorkflowValue>? ReturnOutputs { get; set; }
    public WorkflowValue? CurrentItem { get; set; }
    public long? CurrentIndex { get; set; }
    public int Depth { get; }
    public long StartedTimestamp { get; }
    public string? CallingNodeId { get; }
    public IReadOnlyDictionary<string, string> OutputBindings { get; }
    public WorkflowValue? TriggerValue { get; }

    public ExecutionFrameSnapshot ToSnapshot()
        => new(
            WorkflowId: Graph.Id,
            WorkflowName: Graph.Name,
            ActiveNodeId: CurrentNode?.Id,
            Depth: Depth,
            CallingNodeId: CallingNodeId,
            LastEdgeId: LastEdgeId,
            Variables: new Dictionary<string, WorkflowValue>(Variables, StringComparer.Ordinal),
            NodePins: new Dictionary<string, NodePinSnapshot>(NodePins, StringComparer.Ordinal));

    public static ExecutionFrame Create(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides,
        int depth,
        long startedTimestamp,
        string? callingNodeId = null,
        IReadOnlyDictionary<string, string>? outputBindings = null,
        string? startFromNodeId = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? seededNodeOutputs = null,
        WorkflowValue? triggerValue = null)
    {
        var variables = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, v) in graph.Variables)
            variables[k] = v.Default;
        if (variableOverrides is not null)
        {
            foreach (var (k, v) in variableOverrides)
                variables[k] = v;
        }

        var nodesById = graph.Nodes.ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var edgesBySource = graph.Edges
            .GroupBy(static e => (e.FromNode, e.FromPort))
            .ToDictionary(static g => g.Key, static g => g.First());

        WorkflowNode? startNode;
        if (!string.IsNullOrWhiteSpace(startFromNodeId))
        {
            if (!nodesById.TryGetValue(startFromNodeId, out startNode))
                throw new InvalidOperationException($"Start node '{startFromNodeId}' was not found in workflow '{graph.Id}'.");
        }
        else
        {
            startNode = graph.Nodes.FirstOrDefault(static n => string.Equals(n.Type, "core.start", StringComparison.Ordinal));
        }

        var frame = new ExecutionFrame(
            graph,
            variables,
            nodesById,
            edgesBySource,
            startNode,
            depth,
            startedTimestamp,
            callingNodeId,
            outputBindings,
            triggerValue);

        if (seededNodeOutputs is not null)
        {
            foreach (var (nodeId, outputs) in seededNodeOutputs)
            {
                if (string.IsNullOrWhiteSpace(nodeId) || outputs is null)
                    continue;
                frame.NodeOutputs[nodeId] = new Dictionary<string, WorkflowValue>(outputs, StringComparer.Ordinal);
            }
        }

        return frame;
    }
}
