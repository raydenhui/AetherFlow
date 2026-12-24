using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

internal sealed class InMemoryWorkflowResolver : IWorkflowResolver
{
    private readonly Dictionary<string, WorkflowGraph> _workflows = new(StringComparer.Ordinal);

    public InMemoryWorkflowResolver(params WorkflowGraph[] graphs)
    {
        foreach (var g in graphs)
            _workflows[g.Id] = g;
    }

    public void Add(WorkflowGraph graph) => _workflows[graph.Id] = graph;

    public WorkflowGraph? Get(string id)
        => _workflows.TryGetValue(id, out var g) ? g : null;
}

internal sealed class DelegateNodeHandler : INodeHandler
{
    private readonly Func<NodeExecutionContext, CancellationToken, Task<NodeResult>> _execute;

    public DelegateNodeHandler(
        string typeId,
        Func<NodeExecutionContext, CancellationToken, Task<NodeResult>> execute,
        IReadOnlyList<PortDefinition>? execOutputs = null,
        IReadOnlyList<ParameterDefinition>? parameters = null)
    {
        TypeId = typeId;
        _execute = execute;
        Definition = new NodeDefinition(
            TypeId: typeId,
            DisplayName: typeId,
            Category: "Test",
            Description: "Test helper node",
            AccentColor: "#10b981",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs: execOutputs ??
            [
                new PortDefinition("exec.out", "Out"),
                new PortDefinition("exec.error", "OnError")
            ],
            Parameters: parameters ?? []);
    }

    public string TypeId { get; }
    public NodeDefinition Definition { get; }

    public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
        => _execute(ctx, ct);
}

internal sealed class StaticNodeProvider(string providerId, params INodeHandler[] handlers) : INodeProvider
{
    public string ProviderId { get; } = providerId;
    public IReadOnlyList<INodeHandler> GetHandlers() => handlers;
}

internal static class GraphBuilders
{
    public static WorkflowGraph MinimalWorkflow(string id = "wf-min", string name = "Minimal") => new()
    {
        Id = id,
        Name = name,
        Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }],
        Edges = []
    };

    public static WorkflowGraph LinearLogs(string id, params string[] nodeIds)
    {
        var nodes = new List<WorkflowNode> { new() { Id = "s", Type = "core.start" } };
        var edges = new List<WorkflowEdge>();
        var prev = "s";
        for (var i = 0; i < nodeIds.Length; i++)
        {
            var nid = nodeIds[i];
            nodes.Add(new WorkflowNode
            {
                Id = nid,
                Type = "core.log",
                Config = new() { ["message"] = WorkflowValue.FromString($"at {nid}") }
            });
            edges.Add(new WorkflowEdge
            {
                Id = $"e{i + 1}",
                FromNode = prev,
                FromPort = "exec.out",
                ToNode = nid,
                ToPort = "exec.in"
            });
            prev = nid;
        }

        return new WorkflowGraph
        {
            Id = id,
            Name = id,
            Nodes = nodes,
            Edges = edges
        };
    }
}
