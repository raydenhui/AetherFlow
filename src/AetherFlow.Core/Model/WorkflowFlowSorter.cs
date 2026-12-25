using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Model;

public enum FlowEdgeRefKind
{
    LoopBack,
    MergeJump
}

public sealed record FlowEdgeRef(
    string FromPort,
    string TargetNodeId,
    int TargetFlowIndex,
    FlowEdgeRefKind Kind);

public sealed record FlowOrderedNode(
    WorkflowNode Node,
    int FlowIndex,
    int IndentDepth,
    string? IncomingPort,
    string? ParentNodeId,
    bool IsUnreachable,
    IReadOnlyList<FlowEdgeRef> NonTreeRefs);

/// <summary>
/// Pure, deterministic branch-aware DFS sorter that orders workflow nodes in execution flow order
/// for structured editors. Guaranteed O(V + E) termination on cycles, self-loops, diamonds, and
/// unreachable sub-components with zero Dalamud or UI dependencies.
/// </summary>
public static class WorkflowFlowSorter
{
    public const int MaxVisualIndent = 6;

    private enum VisitColor : byte
    {
        White = 0,
        Gray = 1,
        Black = 2
    }

    private sealed class MutableFlowRow(
        WorkflowNode node,
        int flowIndex,
        int indentDepth,
        string? incomingPort,
        string? parentNodeId,
        bool isUnreachable)
    {
        public WorkflowNode Node { get; } = node;
        public int FlowIndex { get; } = flowIndex;
        public int IndentDepth { get; } = indentDepth;
        public string? IncomingPort { get; } = incomingPort;
        public string? ParentNodeId { get; } = parentNodeId;
        public bool IsUnreachable { get; } = isUnreachable;
        public List<FlowEdgeRef> NonTreeRefs { get; } = [];

        public FlowOrderedNode Build() => new(
            Node,
            FlowIndex,
            IndentDepth,
            IncomingPort,
            ParentNodeId,
            IsUnreachable,
            NonTreeRefs);
    }

    private sealed class DfsFrame(
        WorkflowNode node,
        List<WorkflowEdge> outgoing,
        int indentDepth,
        bool isUnreachable,
        MutableFlowRow row)
    {
        public WorkflowNode Node { get; } = node;
        public List<WorkflowEdge> Outgoing { get; } = outgoing;
        public int NextEdgeIndex { get; set; }
        public int IndentDepth { get; } = indentDepth;
        public bool IsUnreachable { get; } = isUnreachable;
        public MutableFlowRow Row { get; } = row;
    }

    public static IReadOnlyList<FlowOrderedNode> Sort(WorkflowGraph? graph, INodeRegistry? registry = null)
    {
        if (graph is null || graph.Nodes.Count == 0)
            return [];

        var nodeCount = graph.Nodes.Count;
        var nodeById = new Dictionary<string, WorkflowNode>(nodeCount, StringComparer.Ordinal);
        var originalOrder = new Dictionary<string, int>(nodeCount, StringComparer.Ordinal);
        var uniqueNodes = new List<WorkflowNode>(nodeCount);

        for (var i = 0; i < nodeCount; i++)
        {
            var node = graph.Nodes[i];
            if (nodeById.TryAdd(node.Id, node))
            {
                originalOrder[node.Id] = i;
                uniqueNodes.Add(node);
            }
        }

        var outgoingByNode = new Dictionary<string, List<(WorkflowEdge Edge, int EdgeOrder)>>(nodeCount, StringComparer.Ordinal);
        for (var i = 0; i < graph.Edges.Count; i++)
        {
            var edge = graph.Edges[i];
            if (!nodeById.ContainsKey(edge.FromNode) || !nodeById.ContainsKey(edge.ToNode))
                continue;

            if (!outgoingByNode.TryGetValue(edge.FromNode, out var list))
            {
                list = [];
                outgoingByNode[edge.FromNode] = list;
            }
            list.Add((edge, i));
        }

        // Pre-sort outgoing edges per node by canonical execution port priority.
        var sortedOutgoing = new Dictionary<string, List<WorkflowEdge>>(outgoingByNode.Count, StringComparer.Ordinal);
        foreach (var (nodeId, rawEdges) in outgoingByNode)
        {
            var node = nodeById[nodeId];
            NodeDefinition? def = null;
            if (registry is not null && registry.TryGet(node.Type, out var handler))
                def = handler.Definition;

            rawEdges.Sort((a, b) => CompareEdges(a, b, def));
            var orderedEdges = new List<WorkflowEdge>(rawEdges.Count);
            for (var i = 0; i < rawEdges.Count; i++)
                orderedEdges.Add(rawEdges[i].Edge);
            sortedOutgoing[nodeId] = orderedEdges;
        }

        var colors = new Dictionary<string, VisitColor>(uniqueNodes.Count, StringComparer.Ordinal);
        var flowIndexById = new Dictionary<string, int>(uniqueNodes.Count, StringComparer.Ordinal);
        var rows = new List<MutableFlowRow>(uniqueNodes.Count);
        var stack = new Stack<DfsFrame>(Math.Min(uniqueNodes.Count, 64));

        void RunDfsFrom(WorkflowNode root, bool isUnreachable)
        {
            if (colors.TryGetValue(root.Id, out var c) && c != VisitColor.White)
                return;

            PushNode(root, indentDepth: 0, incomingPort: null, parentNodeId: null, isUnreachable);

            while (stack.Count > 0)
            {
                var frame = stack.Peek();
                if (frame.NextEdgeIndex < frame.Outgoing.Count)
                {
                    var edge = frame.Outgoing[frame.NextEdgeIndex++];
                    var targetNode = nodeById[edge.ToNode];
                    var targetColor = colors.TryGetValue(targetNode.Id, out var tc) ? tc : VisitColor.White;

                    if (targetColor == VisitColor.White)
                    {
                        var childDepth = IsSingleLinearOut(frame.Outgoing, edge)
                            ? frame.IndentDepth
                            : frame.IndentDepth + 1;
                        PushNode(targetNode, childDepth, edge.FromPort, frame.Node.Id, frame.IsUnreachable);
                    }
                    else if (targetColor == VisitColor.Gray)
                    {
                        frame.Row.NonTreeRefs.Add(new FlowEdgeRef(
                            edge.FromPort,
                            targetNode.Id,
                            flowIndexById[targetNode.Id],
                            FlowEdgeRefKind.LoopBack));
                    }
                    else
                    {
                        frame.Row.NonTreeRefs.Add(new FlowEdgeRef(
                            edge.FromPort,
                            targetNode.Id,
                            flowIndexById[targetNode.Id],
                            FlowEdgeRefKind.MergeJump));
                    }
                }
                else
                {
                    colors[frame.Node.Id] = VisitColor.Black;
                    stack.Pop();
                }
            }
        }

        void PushNode(WorkflowNode node, int indentDepth, string? incomingPort, string? parentNodeId, bool isUnreachable)
        {
            colors[node.Id] = VisitColor.Gray;
            var flowIndex = rows.Count + 1;
            flowIndexById[node.Id] = flowIndex;
            var row = new MutableFlowRow(node, flowIndex, indentDepth, incomingPort, parentNodeId, isUnreachable);
            rows.Add(row);

            var edges = sortedOutgoing.TryGetValue(node.Id, out var list) ? list : [];
            stack.Push(new DfsFrame(node, edges, indentDepth, isUnreachable, row));
        }

        // Pass 1: Reachable traversal starting from core.start node(s) in original order.
        foreach (var node in uniqueNodes)
        {
            if (string.Equals(node.Type, "core.start", StringComparison.Ordinal))
                RunDfsFrom(node, isUnreachable: false);
        }

        // Pass 2: Unreachable nodes — in-degree 0 roots among unvisited nodes first,
        // tie-broken by original array index, then any remaining disconnected cycles.
        if (rows.Count < uniqueNodes.Count)
        {
            var unvisitedInDegree = new Dictionary<string, int>(uniqueNodes.Count - rows.Count, StringComparer.Ordinal);
            foreach (var node in uniqueNodes)
            {
                if (!colors.ContainsKey(node.Id))
                    unvisitedInDegree[node.Id] = 0;
            }

            foreach (var (fromId, edges) in sortedOutgoing)
            {
                if (!unvisitedInDegree.ContainsKey(fromId))
                    continue;

                foreach (var edge in edges)
                {
                    if (!string.Equals(edge.FromNode, edge.ToNode, StringComparison.Ordinal) &&
                        unvisitedInDegree.TryGetValue(edge.ToNode, out var deg))
                    {
                        unvisitedInDegree[edge.ToNode] = deg + 1;
                    }
                }
            }

            // Roots of unreachable sub-components (in-degree 0 within unvisited subgraph)
            foreach (var node in uniqueNodes)
            {
                if (unvisitedInDegree.TryGetValue(node.Id, out var deg) && deg == 0)
                    RunDfsFrom(node, isUnreachable: true);
            }

            // Remaining pure cycles with no in-degree 0 root
            foreach (var node in uniqueNodes)
            {
                if (!colors.ContainsKey(node.Id))
                    RunDfsFrom(node, isUnreachable: true);
            }
        }

        var result = new FlowOrderedNode[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            result[i] = rows[i].Build();
        return result;
    }

    private static bool IsSingleLinearOut(List<WorkflowEdge> outgoing, WorkflowEdge edge)
        => outgoing.Count == 1 &&
           string.Equals(edge.FromPort, "exec.out", StringComparison.OrdinalIgnoreCase);

    private static int CompareEdges(
        (WorkflowEdge Edge, int EdgeOrder) a,
        (WorkflowEdge Edge, int EdgeOrder) b,
        NodeDefinition? def)
    {
        var pa = GetPortPriority(a.Edge.FromPort, def);
        var pb = GetPortPriority(b.Edge.FromPort, def);
        var cmp = pa.CompareTo(pb);
        if (cmp != 0)
            return cmp;

        var portCmp = string.Compare(a.Edge.FromPort, b.Edge.FromPort, StringComparison.OrdinalIgnoreCase);
        return portCmp != 0 ? portCmp : a.EdgeOrder.CompareTo(b.EdgeOrder);
    }

    public static int GetPortPriority(string? portId, NodeDefinition? def = null)
    {
        if (string.IsNullOrWhiteSpace(portId))
            return int.MaxValue - 1;

        var normalized = portId.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "exec.out":
                return 0;
            case "exec.true":
            case "exec.body":
                return 1;
            case "exec.false":
            case "exec.done":
                return 2;
            case "exec.error":
                return int.MaxValue;
        }

        if (def is not null)
        {
            for (var i = 0; i < def.ExecOutputs.Count; i++)
            {
                if (string.Equals(def.ExecOutputs[i].Id, portId, StringComparison.OrdinalIgnoreCase))
                    return 10 + i;
            }
        }

        return 10_000;
    }
}
