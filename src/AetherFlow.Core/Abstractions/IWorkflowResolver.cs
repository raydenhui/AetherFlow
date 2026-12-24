using AetherFlow.Core.Model;

namespace AetherFlow.Core.Abstractions;

/// <summary>
/// Resolves workflow graphs by ID (used for sub-workflow execution and static cycle validation).
/// </summary>
public interface IWorkflowResolver
{
    WorkflowGraph? Get(string id);
}
