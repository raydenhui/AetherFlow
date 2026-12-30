using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public sealed class CompiledGraphMetadata
{
    internal CompiledGraphMetadata(
        Dictionary<string, WorkflowNode> nodesById,
        Dictionary<(string FromNode, string FromPort), WorkflowEdge> edgesBySource,
        WorkflowNode? entryStartNode,
        Dictionary<string, HashSet<string>> loopPostDone,
        Dictionary<string, HashSet<string>> loopBodyReachable,
        Dictionary<string, HashSet<string>> dominators)
    {
        NodesById = nodesById;
        EdgesBySource = edgesBySource;
        EntryStartNode = entryStartNode;
        LoopPostDone = loopPostDone;
        LoopBodyReachable = loopBodyReachable;
        Dominators = dominators;
    }

    public Dictionary<string, WorkflowNode> NodesById { get; }
    public Dictionary<(string FromNode, string FromPort), WorkflowEdge> EdgesBySource { get; }
    public WorkflowNode? EntryStartNode { get; }
    public Dictionary<string, HashSet<string>> LoopPostDone { get; }
    public Dictionary<string, HashSet<string>> LoopBodyReachable { get; }
    public Dictionary<string, HashSet<string>> Dominators { get; }

    public static CompiledGraphMetadata Build(WorkflowGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var nodesById = graph.Nodes.ToDictionary(static n => n.Id, StringComparer.Ordinal);
        var edgesBySource = graph.Edges
            .GroupBy(static e => (e.FromNode, e.FromPort))
            .ToDictionary(static g => g.Key, static g => g.First());
        var entryStartNode = graph.Nodes.FirstOrDefault(static n => string.Equals(n.Type, "core.start", StringComparison.Ordinal));
        var (postDone, bodyReachable, dominators) = ExecutionFrame.BuildLoopMetadata(nodesById, edgesBySource, entryStartNode?.Id);

        return new CompiledGraphMetadata(nodesById, edgesBySource, entryStartNode, postDone, bodyReachable, dominators);
    }
}

/// <summary>
/// Isolated per-workflow execution frame pushed onto WorkflowRunner's call stack
/// for the root workflow and each nested core.subWorkflow invocation.
/// </summary>
public sealed class ExecutionFrame
{
    private readonly List<(string NodeId, WorkflowValue Item, long Index)> _itemStack = [];
    private readonly List<string> _activeLoops = [];
    private readonly Dictionary<string, HashSet<string>> _loopPostDone;
    private readonly Dictionary<string, HashSet<string>> _loopBodyReachable;
    private readonly Dictionary<string, HashSet<string>> _dominators;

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

        // Compute dominators from core.start when present so Run From Here inside a loop body
        // still recognizes back-edges to the loop header instead of resetting the loop counter.
        var dominatorRootId = nodesById.Values
            .FirstOrDefault(static n => string.Equals(n.Type, "core.start", StringComparison.Ordinal))?.Id
            ?? currentNode?.Id;
        (_loopPostDone, _loopBodyReachable, _dominators) = BuildLoopMetadata(nodesById, edgesBySource, dominatorRootId);
    }

    public ExecutionFrame(
        WorkflowGraph graph,
        Dictionary<string, WorkflowValue> variables,
        CompiledGraphMetadata metadata,
        WorkflowNode? currentNode,
        int depth,
        long startedTimestamp,
        string? callingNodeId = null,
        IReadOnlyDictionary<string, string>? outputBindings = null,
        WorkflowValue? triggerValue = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        Graph = graph;
        Variables = variables;
        NodesById = metadata.NodesById;
        EdgesBySource = metadata.EdgesBySource;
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

        if (metadata.EntryStartNode is null && currentNode is not null && metadata.Dominators.Count == 0)
            (_loopPostDone, _loopBodyReachable, _dominators) = BuildLoopMetadata(metadata.NodesById, metadata.EdgesBySource, currentNode.Id);
        else
            (_loopPostDone, _loopBodyReachable, _dominators) = (metadata.LoopPostDone, metadata.LoopBodyReachable, metadata.Dominators);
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
    public string? LastSourceNodeId { get; set; }
    public string? LastSourcePort { get; set; }
    public IReadOnlyDictionary<string, WorkflowValue>? LastNodeOutputs { get; set; }
    public IReadOnlyDictionary<string, WorkflowValue>? ReturnOutputs { get; set; }
    public WorkflowValue? CurrentItem => _itemStack.Count > 0 ? _itemStack[^1].Item : null;
    public long? CurrentIndex => _itemStack.Count > 0 ? _itemStack[^1].Index : null;
    public int Depth { get; }
    public long StartedTimestamp { get; }
    public string? CallingNodeId { get; }
    public IReadOnlyDictionary<string, string> OutputBindings { get; }
    public WorkflowValue? TriggerValue { get; }

    public static bool IsLoopNodeType(string? typeId)
        => string.Equals(typeId, "core.for", StringComparison.Ordinal)
        || string.Equals(typeId, "core.while", StringComparison.Ordinal)
        || string.Equals(typeId, "core.forEach", StringComparison.Ordinal);

    public void SetCurrentItem(string nodeId, WorkflowValue item, long index)
    {
        for (var i = 0; i < _itemStack.Count; i++)
        {
            if (string.Equals(_itemStack[i].NodeId, nodeId, StringComparison.Ordinal))
            {
                _itemStack[i] = (nodeId, item, index);
                if (i + 1 < _itemStack.Count)
                    _itemStack.RemoveRange(i + 1, _itemStack.Count - (i + 1));
                return;
            }
        }

        _itemStack.Add((nodeId, item, index));
    }

    public void ClearCurrentItem(string nodeId)
    {
        for (var i = 0; i < _itemStack.Count; i++)
        {
            if (string.Equals(_itemStack[i].NodeId, nodeId, StringComparison.Ordinal))
            {
                _itemStack.RemoveRange(i, _itemStack.Count - i);
                return;
            }
        }
    }

    /// <summary>
    /// Cleans up abandoned or exited loop state before executing <paramref name="nodeId"/>.
    /// Back-edges inside an active loop body preserve its counter and snapshot; re-entry from
    /// outside the body or arrival in a loop's post-done continuation resets it cleanly.
    /// </summary>
    public void PrepareNodeEntry(string nodeId, string? fromNodeId, string? fromPort)
    {
        if (_activeLoops.Count > 0)
        {
            for (var i = 0; i < _activeLoops.Count; i++)
            {
                var activeLoopId = _activeLoops[i];
                if (_loopPostDone.TryGetValue(activeLoopId, out var postDone) && postDone.Contains(nodeId))
                {
                    PopAndResetActiveLoopsFrom(i);
                    break;
                }
            }
        }

        if (!NodesById.TryGetValue(nodeId, out var node) || !IsLoopNodeType(node.Type))
            return;

        var activeIdx = FindActiveLoopIndex(nodeId);
        if (activeIdx >= 0)
        {
            PopAndResetActiveLoopsFrom(activeIdx + 1);
            if (!IsBackEdge(nodeId, fromNodeId, fromPort))
                PopAndResetActiveLoopsFrom(activeIdx);
            return;
        }

        if ((LoopCounters.ContainsKey(nodeId) || LoopState.ContainsKey(nodeId)) &&
            !IsBackEdge(nodeId, fromNodeId, fromPort))
        {
            ResetLoopNode(nodeId);
        }
    }

    public void RecordLoopOutcome(string loopNodeId, string? outPort, bool faulted)
    {
        var activeIdx = FindActiveLoopIndex(loopNodeId);
        if (!faulted && string.Equals(outPort, "exec.body", StringComparison.Ordinal))
        {
            if (activeIdx >= 0)
                PopAndResetActiveLoopsFrom(activeIdx + 1);
            else
                _activeLoops.Add(loopNodeId);
            return;
        }

        if (activeIdx >= 0)
            PopAndResetActiveLoopsFrom(activeIdx);
        else
            ResetLoopNode(loopNodeId);
    }

    private int FindActiveLoopIndex(string nodeId)
    {
        for (var i = 0; i < _activeLoops.Count; i++)
        {
            if (string.Equals(_activeLoops[i], nodeId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private void PopAndResetActiveLoopsFrom(int startIndex)
    {
        for (var i = _activeLoops.Count - 1; i >= startIndex; i--)
        {
            var loopId = _activeLoops[i];
            _activeLoops.RemoveAt(i);
            ResetLoopNode(loopId);
        }
    }

    private void ResetLoopNode(string loopId)
    {
        LoopCounters.Remove(loopId);
        LoopState.Remove(loopId);
        ClearCurrentItem(loopId);
    }

    private bool IsBackEdge(string loopNodeId, string? fromNodeId, string? fromPort)
    {
        if (string.IsNullOrEmpty(fromNodeId))
            return false;

        if (string.Equals(fromNodeId, loopNodeId, StringComparison.Ordinal) &&
            string.Equals(fromPort, "exec.body", StringComparison.Ordinal))
        {
            return true;
        }

        if (!_dominators.TryGetValue(fromNodeId, out var doms) || !doms.Contains(loopNodeId))
            return false;

        if (!_loopBodyReachable.TryGetValue(loopNodeId, out var bodyReach) || !bodyReach.Contains(fromNodeId))
            return false;

        if (_loopPostDone.TryGetValue(loopNodeId, out var postDone) && postDone.Contains(fromNodeId))
            return false;

        return true;
    }

    internal static (
        Dictionary<string, HashSet<string>> PostDone,
        Dictionary<string, HashSet<string>> BodyReachable,
        Dictionary<string, HashSet<string>> Dominators) BuildLoopMetadata(
        Dictionary<string, WorkflowNode> nodesById,
        Dictionary<(string FromNode, string FromPort), WorkflowEdge> edgesBySource,
        string? entryNodeId)
    {
        var postDone = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var bodyReachable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var dominators = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var loopIds = nodesById.Values
            .Where(static n => IsLoopNodeType(n.Type))
            .Select(static n => n.Id)
            .ToList();
        if (loopIds.Count == 0)
            return (postDone, bodyReachable, dominators);

        var allOutgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in edgesBySource.Values)
        {
            if (!nodesById.ContainsKey(edge.ToNode))
                continue;

            if (!allOutgoing.TryGetValue(edge.FromNode, out var list))
            {
                list = [];
                allOutgoing[edge.FromNode] = list;
            }
            list.Add(edge.ToNode);
        }

        // Compute dominators from the frame entry node.
        if (!string.IsNullOrEmpty(entryNodeId) && nodesById.ContainsKey(entryNodeId))
        {
            var reachable = new HashSet<string>(StringComparer.Ordinal) { entryNodeId };
            var bfs = new Queue<string>();
            bfs.Enqueue(entryNodeId);
            while (bfs.Count > 0)
            {
                var cur = bfs.Dequeue();
                if (!allOutgoing.TryGetValue(cur, out var outs))
                    continue;
                foreach (var next in outs)
                {
                    if (reachable.Add(next))
                        bfs.Enqueue(next);
                }
            }

            var preds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var r in reachable)
                preds[r] = [];
            foreach (var r in reachable)
            {
                if (!allOutgoing.TryGetValue(r, out var outs))
                    continue;
                foreach (var next in outs)
                {
                    if (reachable.Contains(next))
                        preds[next].Add(r);
                }
            }

            foreach (var r in reachable)
            {
                dominators[r] = string.Equals(r, entryNodeId, StringComparison.Ordinal)
                    ? new HashSet<string>(StringComparer.Ordinal) { r }
                    : new HashSet<string>(reachable, StringComparer.Ordinal);
            }

            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var r in reachable)
                {
                    if (string.Equals(r, entryNodeId, StringComparison.Ordinal))
                        continue;

                    var rPreds = preds[r];
                    if (rPreds.Count == 0)
                        continue;

                    var updated = new HashSet<string>(dominators[rPreds[0]], StringComparer.Ordinal);
                    for (var i = 1; i < rPreds.Count; i++)
                        updated.IntersectWith(dominators[rPreds[i]]);
                    updated.Add(r);

                    if (!updated.SetEquals(dominators[r]))
                    {
                        dominators[r] = updated;
                        changed = true;
                    }
                }
            }
        }

        foreach (var loopId in loopIds)
        {
            if (edgesBySource.TryGetValue((loopId, "exec.done"), out var doneEdge) && nodesById.ContainsKey(doneEdge.ToNode))
                postDone[loopId] = CollectReachableStoppingAt(doneEdge.ToNode, loopId, allOutgoing);
            else
                postDone[loopId] = new HashSet<string>(StringComparer.Ordinal);

            if (edgesBySource.TryGetValue((loopId, "exec.body"), out var bodyEdge) && nodesById.ContainsKey(bodyEdge.ToNode))
                bodyReachable[loopId] = CollectReachableStoppingAt(bodyEdge.ToNode, loopId, allOutgoing);
            else
                bodyReachable[loopId] = new HashSet<string>(StringComparer.Ordinal);
        }

        return (postDone, bodyReachable, dominators);
    }

    private static HashSet<string> CollectReachableStoppingAt(
        string startNodeId,
        string stopNodeId,
        Dictionary<string, List<string>> outgoing)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (string.Equals(startNodeId, stopNodeId, StringComparison.Ordinal))
            return visited;

        var queue = new Queue<string>();
        visited.Add(startNodeId);
        queue.Enqueue(startNodeId);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!outgoing.TryGetValue(cur, out var nexts))
                continue;

            foreach (var next in nexts)
            {
                if (string.Equals(next, stopNodeId, StringComparison.Ordinal))
                    continue;
                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        return visited;
    }

    public ExecutionFrameSnapshot ToSnapshot()
        => new(
            WorkflowId: Graph.Id,
            WorkflowName: Graph.Name,
            ActiveNodeId: CurrentNode?.Id,
            Depth: Depth,
            CallingNodeId: CallingNodeId,
            LastEdgeId: LastEdgeId,
            Variables: new Dictionary<string, WorkflowValue>(Variables, StringComparer.Ordinal),
            NodePins: new Dictionary<string, NodePinSnapshot>(NodePins, StringComparer.Ordinal),
            CurrentItem: CurrentItem,
            CurrentIndex: CurrentIndex,
            Trigger: TriggerValue);

    public static ExecutionFrame Create(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides,
        int depth,
        long startedTimestamp,
        string? callingNodeId = null,
        IReadOnlyDictionary<string, string>? outputBindings = null,
        string? startFromNodeId = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? seededNodeOutputs = null,
        WorkflowValue? triggerValue = null,
        CompiledGraphMetadata? prebuiltMetadata = null)
    {
        var variables = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, v) in graph.Variables)
            variables[k] = v.Default;
        if (variableOverrides is not null)
        {
            foreach (var (k, v) in variableOverrides)
                variables[k] = v;
        }

        var metadata = prebuiltMetadata ?? CompiledGraphMetadata.Build(graph);

        WorkflowNode? startNode;
        if (!string.IsNullOrWhiteSpace(startFromNodeId))
        {
            if (!metadata.NodesById.TryGetValue(startFromNodeId, out startNode))
                throw new InvalidOperationException($"Start node '{startFromNodeId}' was not found in workflow '{graph.Id}'.");
        }
        else
        {
            startNode = metadata.EntryStartNode;
        }

        var frame = new ExecutionFrame(
            graph,
            variables,
            metadata,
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
