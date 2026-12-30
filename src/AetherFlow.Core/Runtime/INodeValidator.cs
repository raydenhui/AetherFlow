using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Context passed to <see cref="INodeValidator"/> implementations during workflow validation.
/// </summary>
public sealed record NodeValidationContext(
    WorkflowGraph Graph,
    INodeRegistry? Registry,
    IWorkflowResolver? Resolver,
    bool StrictRunMode);

/// <summary>
/// Optional interface for node handlers that perform custom parameter validation.
/// Invoked automatically by <see cref="WorkflowValidator"/> when a registered handler implements it.
/// </summary>
public interface INodeValidator
{
    void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues);
}
