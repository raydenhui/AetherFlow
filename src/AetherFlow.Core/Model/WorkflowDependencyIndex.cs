using System.Text.Json;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Core.Model;

public sealed record WorkflowContractVar(
    string Name,
    string Type,
    string Direction,
    bool Required,
    WorkflowValue Default,
    string Label,
    string? Description);

public sealed record WorkflowContractInfo(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<WorkflowContractVar> Inputs,
    IReadOnlyList<WorkflowContractVar> Outputs,
    bool HasReturnNode)
{
    public static WorkflowContractInfo FromGraph(WorkflowGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var inputs = new List<WorkflowContractVar>();
        var outputs = new List<WorkflowContractVar>();

        foreach (var (name, v) in graph.Variables)
        {
            var dir = NormalizeDirection(v.Direction);
            var item = new WorkflowContractVar(
                Name: name,
                Type: v.Type,
                Direction: dir,
                Required: v.Required,
                Default: v.Default,
                Label: string.IsNullOrWhiteSpace(v.Label) ? name : v.Label,
                Description: v.Description);

            if (dir is "input" or "inout")
                inputs.Add(item);
            if (dir is "output" or "inout")
                outputs.Add(item);
        }

        var hasReturnNode = false;
        var seenOutNames = new HashSet<string>(outputs.Select(static o => o.Name), StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            if (!string.Equals(node.Type, "core.return", StringComparison.Ordinal))
                continue;

            hasReturnNode = true;
            if (node.Config.TryGetValue("returnFields", out var rawFields) &&
                rawFields.Kind == WorkflowValueKind.String &&
                TransformNodeHandler.TryParseFieldsObject(rawFields.StringValue ?? "{}", out var doc, out _))
            {
                using (doc)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (seenOutNames.Add(prop.Name))
                        {
                            outputs.Add(new WorkflowContractVar(
                                Name: prop.Name,
                                Type: "any",
                                Direction: "output",
                                Required: false,
                                Default: WorkflowValue.Null,
                                Label: prop.Name,
                                Description: $"Returned by '{node.Label ?? node.Id}' (core.return)"));
                        }
                    }
                }
            }
        }

        return new WorkflowContractInfo(
            Id: graph.Id,
            Name: graph.Name,
            Description: graph.Description,
            Inputs: inputs,
            Outputs: outputs,
            HasReturnNode: hasReturnNode);
    }

    public static string NormalizeDirection(string? direction)
    {
        var lower = (direction ?? "local").Trim().ToLowerInvariant();
        return lower is "local" or "input" or "output" or "inout" ? lower : "local";
    }
}

public sealed record WorkflowReferenceEntry(
    string WorkflowId,
    string WorkflowName,
    string NodeId,
    string? NodeLabel,
    string? RawTarget = null,
    bool IsDynamic = false);

public sealed record WorkflowDependencyReport(
    string WorkflowId,
    IReadOnlyList<WorkflowReferenceEntry> UsedBy,
    IReadOnlyList<WorkflowReferenceEntry> Calls,
    IReadOnlyList<WorkflowReferenceEntry> DynamicCallSites,
    IReadOnlyList<string> CycleCreatingIds);

public sealed record WorkflowDeleteResult(
    bool Deleted,
    IReadOnlyList<WorkflowReferenceEntry> BlockedBy);

public sealed record WorkflowRenameResult(
    WorkflowGraph Workflow,
    IReadOnlyList<string> UpdatedCallerIds);

/// <summary>
/// Pure off-thread dependency graph across saved workflows: computes UsedBy, Calls,
/// dynamic {{ ... }} sub-workflow references, and cycle detection without any disk I/O.
/// </summary>
public sealed class WorkflowDependencyIndex
{
    private readonly Dictionary<string, List<WorkflowReferenceEntry>> _usedBy;
    private readonly Dictionary<string, List<WorkflowReferenceEntry>> _calls;
    private readonly Dictionary<string, List<WorkflowReferenceEntry>> _dynamicSites;
    private readonly Dictionary<string, HashSet<string>> _staticAdjacency;

    private WorkflowDependencyIndex(
        Dictionary<string, List<WorkflowReferenceEntry>> usedBy,
        Dictionary<string, List<WorkflowReferenceEntry>> calls,
        Dictionary<string, List<WorkflowReferenceEntry>> dynamicSites,
        Dictionary<string, HashSet<string>> staticAdjacency)
    {
        _usedBy = usedBy;
        _calls = calls;
        _dynamicSites = dynamicSites;
        _staticAdjacency = staticAdjacency;
    }

    public static WorkflowDependencyIndex Build(IEnumerable<WorkflowGraph> workflows)
    {
        ArgumentNullException.ThrowIfNull(workflows);

        var wfList = workflows.ToList();
        var namesById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wf in wfList)
            namesById[wf.Id] = wf.Name;

        var usedBy = new Dictionary<string, List<WorkflowReferenceEntry>>(StringComparer.Ordinal);
        var calls = new Dictionary<string, List<WorkflowReferenceEntry>>(StringComparer.Ordinal);
        var dynamicSites = new Dictionary<string, List<WorkflowReferenceEntry>>(StringComparer.Ordinal);
        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var wf in wfList)
        {
            foreach (var node in wf.Nodes)
            {
                if (!string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal))
                    continue;

                if (!node.Config.TryGetValue("workflowId", out var rawVal) ||
                    rawVal.Kind != WorkflowValueKind.String ||
                    string.IsNullOrWhiteSpace(rawVal.StringValue))
                {
                    continue;
                }

                var targetText = rawVal.StringValue.Trim();
                var isDynamic = targetText.Contains("{{", StringComparison.Ordinal);
                if (isDynamic)
                {
                    GetOrAdd(dynamicSites, wf.Id).Add(new WorkflowReferenceEntry(
                        WorkflowId: wf.Id,
                        WorkflowName: wf.Name,
                        NodeId: node.Id,
                        NodeLabel: node.Label,
                        RawTarget: targetText,
                        IsDynamic: true));
                    continue;
                }

                var targetName = namesById.TryGetValue(targetText, out var n) ? n : targetText;

                GetOrAdd(calls, wf.Id).Add(new WorkflowReferenceEntry(
                    WorkflowId: targetText,
                    WorkflowName: targetName,
                    NodeId: node.Id,
                    NodeLabel: node.Label,
                    RawTarget: targetText,
                    IsDynamic: false));

                GetOrAdd(usedBy, targetText).Add(new WorkflowReferenceEntry(
                    WorkflowId: wf.Id,
                    WorkflowName: wf.Name,
                    NodeId: node.Id,
                    NodeLabel: node.Label,
                    RawTarget: targetText,
                    IsDynamic: false));

                if (!adjacency.TryGetValue(wf.Id, out var targets))
                {
                    targets = new HashSet<string>(StringComparer.Ordinal);
                    adjacency[wf.Id] = targets;
                }
                targets.Add(targetText);
            }
        }

        return new WorkflowDependencyIndex(usedBy, calls, dynamicSites, adjacency);
    }

    public IReadOnlyList<WorkflowReferenceEntry> GetUsedBy(string workflowId)
        => _usedBy.TryGetValue(workflowId, out var list) ? list : [];

    public IReadOnlyList<WorkflowReferenceEntry> GetCalls(string workflowId)
        => _calls.TryGetValue(workflowId, out var list) ? list : [];

    public IReadOnlyList<WorkflowReferenceEntry> GetDynamicCallSites(string workflowId)
        => _dynamicSites.TryGetValue(workflowId, out var list) ? list : [];

    /// <summary>
    /// Returns all workflow IDs (including <paramref name="callerId"/> and its transitive static callers)
    /// that would form a call cycle if invoked by <paramref name="callerId"/>.
    /// </summary>
    public IReadOnlyList<string> GetCycleCreatingTargets(string callerId)
    {
        if (string.IsNullOrWhiteSpace(callerId))
            return [];

        var blocked = new HashSet<string>(StringComparer.Ordinal) { callerId };
        var queue = new Queue<string>();
        queue.Enqueue(callerId);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!_usedBy.TryGetValue(cur, out var callers))
                continue;

            foreach (var entry in callers)
            {
                if (blocked.Add(entry.WorkflowId))
                    queue.Enqueue(entry.WorkflowId);
            }
        }

        var sorted = blocked.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    public WorkflowDependencyReport GetReport(string workflowId)
        => new(
            WorkflowId: workflowId,
            UsedBy: GetUsedBy(workflowId),
            Calls: GetCalls(workflowId),
            DynamicCallSites: GetDynamicCallSites(workflowId),
            CycleCreatingIds: GetCycleCreatingTargets(workflowId));

    /// <summary>
    /// Returns true if adding a static call <c>callerId -> candidateTargetId</c> would form a cycle.
    /// </summary>
    public bool WouldCreateCycle(string callerId, string candidateTargetId)
    {
        if (string.IsNullOrWhiteSpace(callerId) || string.IsNullOrWhiteSpace(candidateTargetId))
            return false;
        if (string.Equals(callerId, candidateTargetId, StringComparison.Ordinal))
            return true;

        // BFS from candidateTargetId to check if callerId is reachable.
        var visited = new HashSet<string>(StringComparer.Ordinal) { candidateTargetId };
        var queue = new Queue<string>();
        queue.Enqueue(candidateTargetId);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!_staticAdjacency.TryGetValue(cur, out var nexts))
                continue;

            foreach (var next in nexts)
            {
                if (string.Equals(next, callerId, StringComparison.Ordinal))
                    return true;
                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }

        return false;
    }

    private static List<WorkflowReferenceEntry> GetOrAdd(Dictionary<string, List<WorkflowReferenceEntry>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        return list;
    }
}
