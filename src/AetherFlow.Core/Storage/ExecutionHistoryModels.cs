using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Storage;

/// <summary>
/// Chronological per-node execution trace entry persisted in <see cref="RunHistoryDetail"/>.
/// <see cref="Depth"/> carries call-stack nesting depth for sub-workflow execution traces.
/// </summary>
public sealed record ExecutionStepTrace(
    int Seq,
    string NodeId,
    string? NodeLabel,
    string? NodeType,
    string Status,
    DateTimeOffset StartedAtUtc,
    long ElapsedMs,
    IReadOnlyDictionary<string, WorkflowValue> Outputs,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int Depth = 0,
    string? WorkflowId = null);

/// <summary>
/// Full persisted execution detail record written to <c>history/runs/&lt;runId&gt;.json</c>.
/// </summary>
public sealed record RunHistoryDetail(
    RunSummary Summary,
    IReadOnlyList<ExecutionStepTrace> Trace,
    IReadOnlyList<RunLogEntry> Logs,
    IReadOnlyDictionary<string, NodePinSnapshot> NodePins,
    IReadOnlyDictionary<string, WorkflowValue> FinalVariables,
    IReadOnlyList<ExecutionFrameSnapshot> CallStack,
    bool TraceTruncated = false,
    bool LogsTruncated = false);

public enum ExecutionHistoryChangeKind
{
    Added,
    Deleted,
    Cleared,
    Pruned
}

public sealed record ExecutionHistoryChangedEventArgs(
    ExecutionHistoryChangeKind Kind,
    string? RunId,
    int TotalCount);

public sealed record ExecutionHistoryQuery(
    string? WorkflowId = null,
    string? Status = null,
    string? Search = null,
    int Limit = 50,
    int Offset = 0);

public sealed record ExecutionHistoryListResult(
    IReadOnlyList<RunSummary> Items,
    int TotalCount,
    int MaxRecords,
    bool PersistEnabled);

public interface IExecutionHistoryStore
{
    event Action<ExecutionHistoryChangedEventArgs>? HistoryChanged;

    int MaxRecords { get; }
    bool PersistEnabled { get; }

    /// <summary>
    /// Lock-free, zero-I/O summary list (newest first) safe to read inside ImGui Draw().
    /// </summary>
    IReadOnlyList<RunSummary> GetSummaries();

    ExecutionHistoryListResult QuerySummaries(ExecutionHistoryQuery query);

    Task<RunHistoryDetail?> GetDetailAsync(string runId, CancellationToken ct = default);

    Task<string?> ExportJsonAsync(string runId, CancellationToken ct = default);

    void Record(RunHistoryDetail detail);

    Task<bool> DeleteAsync(string runId, CancellationToken ct = default);

    Task<int> ClearAsync(string? workflowId = null, CancellationToken ct = default);

    void ApplyRetention(int maxRecords);

    void ApplySettings(bool persistEnabled, int maxRecords);

    Task FlushAsync(CancellationToken ct = default);
}

/// <summary>
/// Bounds persisted execution values so every run file and WebSocket payload stays well
/// below <c>LocalWebBridge.MaxWebSocketMessageBytes</c> (2 MiB).
/// </summary>
public static class ExecutionHistorySanitizer
{
    public const int MaxValueChars = 4096;
    private const string TruncatedSuffix = "… [truncated]";

    public static WorkflowValue SanitizeValue(WorkflowValue value)
    {
        if (value.Kind is WorkflowValueKind.String or WorkflowValueKind.Json &&
            value.StringValue is { Length: > MaxValueChars } s)
        {
            return WorkflowValue.FromString(s[..MaxValueChars] + TruncatedSuffix);
        }

        return value;
    }

    public static Dictionary<string, WorkflowValue> SanitizeDictionary(IReadOnlyDictionary<string, WorkflowValue>? source)
    {
        var result = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (source is null)
            return result;

        foreach (var (k, v) in source)
            result[k] = SanitizeValue(v);
        return result;
    }

    public static Dictionary<string, NodePinSnapshot> SanitizePins(IReadOnlyDictionary<string, NodePinSnapshot>? pins)
    {
        var result = new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal);
        if (pins is null)
            return result;

        foreach (var (k, pin) in pins)
        {
            result[k] = pin with { Outputs = SanitizeDictionary(pin.Outputs) };
        }
        return result;
    }

    public static RunHistoryDetail SanitizeDetail(RunHistoryDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var trace = new ExecutionStepTrace[detail.Trace.Count];
        for (var i = 0; i < detail.Trace.Count; i++)
        {
            var step = detail.Trace[i];
            trace[i] = step with { Outputs = SanitizeDictionary(step.Outputs) };
        }

        var callStack = new ExecutionFrameSnapshot[detail.CallStack.Count];
        for (var i = 0; i < detail.CallStack.Count; i++)
        {
            var frame = detail.CallStack[i];
            callStack[i] = frame with
            {
                Variables = frame.Variables is not null ? SanitizeDictionary(frame.Variables) : null,
                NodePins = frame.NodePins is not null ? SanitizePins(frame.NodePins) : null
            };
        }

        return detail with
        {
            Trace = trace,
            NodePins = SanitizePins(detail.NodePins),
            FinalVariables = SanitizeDictionary(detail.FinalVariables),
            CallStack = callStack
        };
    }
}
