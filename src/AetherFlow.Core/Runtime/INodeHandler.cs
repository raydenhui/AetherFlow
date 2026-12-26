using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public enum NodeOutcomeKind
{
    Next,
    Fault,
    Return
}

public sealed record SubWorkflowCallRequest(
    string WorkflowId,
    IReadOnlyDictionary<string, WorkflowValue> InputVariables,
    IReadOnlyDictionary<string, string> OutputBindings);

public readonly record struct NodeResult(
    NodeOutcomeKind Kind,
    string? ExecOutPort = null,
    IReadOnlyDictionary<string, WorkflowValue>? Outputs = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    SubWorkflowCallRequest? SubWorkflowCall = null)
{
    public static NodeResult Next(string port = "exec.out", IReadOnlyDictionary<string, WorkflowValue>? outputs = null)
        => new(NodeOutcomeKind.Next, ExecOutPort: port, Outputs: outputs);

    public static NodeResult Return(IReadOnlyDictionary<string, WorkflowValue>? outputs = null)
        => new(NodeOutcomeKind.Return, Outputs: outputs);

    public static NodeResult Fault(string code, string message, IReadOnlyDictionary<string, WorkflowValue>? outputs = null)
        => new(NodeOutcomeKind.Fault, Outputs: outputs, ErrorCode: code, ErrorMessage: message);

    public static NodeResult CallSubWorkflow(
        string workflowId,
        IReadOnlyDictionary<string, WorkflowValue>? inputVariables = null,
        IReadOnlyDictionary<string, string>? outputBindings = null,
        IReadOnlyDictionary<string, WorkflowValue>? outputs = null)
        => new(
            NodeOutcomeKind.Next,
            ExecOutPort: "exec.out",
            Outputs: outputs,
            SubWorkflowCall: new SubWorkflowCallRequest(
                workflowId,
                inputVariables ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                outputBindings ?? new Dictionary<string, string>(StringComparer.Ordinal)));
}

public interface INodeHandler
{
    string TypeId { get; }
    NodeDefinition Definition { get; }

    /// <summary>
    /// Executes completely off FFXIV's main thread. All game mutations must go through ctx.Game async methods.
    /// </summary>
    Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct);
}

/// <summary>
/// Supplies a grouped pack of node handlers that can be dynamically registered or unregistered.
/// </summary>
public interface INodeProvider
{
    string ProviderId { get; }
    IReadOnlyList<INodeHandler> GetHandlers();
}

public interface INodeRegistry
{
    event Action? CatalogChanged;
    bool TryGet(string typeId, out INodeHandler handler);
    IReadOnlyList<NodeDefinition> GetDefinitions();
}
