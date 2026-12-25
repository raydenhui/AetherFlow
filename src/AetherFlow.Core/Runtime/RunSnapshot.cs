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
    string Message,
    string? RunId = null);

public sealed record ExecutionFrameSnapshot(
    string WorkflowId,
    string WorkflowName,
    string? ActiveNodeId,
    int Depth);

public sealed record RunSummary(
    string RunId,
    string WorkflowId,
    string WorkflowName,
    RunStatus Status,
    string? StatusReason,
    int StepsExecuted,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    double DurationMs,
    string TriggerSource = "manual",
    string? TriggerId = null,
    string? FailedNodeId = null,
    string? ErrorCode = null,
    int NodeCount = 0,
    int LogCount = 0,
    bool LogsTruncated = false,
    bool TraceTruncated = false);

public sealed record RunStartOptions(
    bool StartPaused = false,
    string? StartFromNodeId = null,
    bool DryRun = false,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? SeededNodeOutputs = null,
    string? TriggerSource = null,
    string? TriggerId = null,
    TriggerFireContext? TriggerContext = null);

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
    IReadOnlyList<string> Breakpoints,
    IReadOnlyList<ExecutionFrameSnapshot>? CallStack = null,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? FinishedAtUtc = null,
    double ElapsedMs = 0,
    string? ActiveNodeLabel = null,
    bool IsDryRun = false);

public sealed record ExpressionEvalResult(
    bool Ok,
    WorkflowValue? Value = null,
    string? ValueType = null,
    string? Rendered = null,
    string? Error = null,
    double ElapsedMs = 0);
