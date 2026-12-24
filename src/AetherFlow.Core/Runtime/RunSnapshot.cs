using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public enum RunStatus
{
    Idle,
    Running,
    Paused,
    Completed,
    Faulted,
    Aborted
}

public sealed record NodePinSnapshot(
    string NodeId,
    string Status,
    double ElapsedMs,
    IReadOnlyDictionary<string, WorkflowValue> Outputs,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record RunLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string? NodeId,
    string Message);

public sealed record RunSnapshot(
    string? RunId,
    string? WorkflowId,
    string? WorkflowName,
    RunStatus Status,
    string? ActiveNodeId,
    string? LastEdgeId,
    int StepsExecuted,
    string? StatusReason,
    IReadOnlyDictionary<string, WorkflowValue> Variables,
    IReadOnlyDictionary<string, NodePinSnapshot> NodePins,
    IReadOnlyList<string> Breakpoints);
