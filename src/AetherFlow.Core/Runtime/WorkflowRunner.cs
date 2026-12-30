using System.Collections.Concurrent;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Diagnostics;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Storage;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Off-thread asynchronous workflow runner. All graph traversal, loop evaluation, expressions,
/// sub-workflow call stacks, waits, and debugging run on a background Task — never blocking
/// FFXIV's IFramework.Update thread.
/// </summary>
public sealed class WorkflowRunner : IDisposable
{
    public const int MaxLogEntries = 250;
    public const int MaxGlobalStepsPerRun = 50_000;
    public const int MaxCallDepth = 16;
    public const int MaxRunHistory = 50;
    public const int MaxTraceStepsPerRun = 500;

    private readonly INodeRegistry _registry;
    private readonly IGameGateway _game;
    private readonly ExpressionEvaluator _expressions;
    private readonly TimeProvider _time;
    private readonly IWorkflowResolver? _workflowResolver;
    private readonly IExecutionHistoryStore? _historyStore;
    private int _maxLogsPerRun;

    private readonly object _gate = new();
    private readonly object _snapshotNotifyGate = new();
    private long _snapshotSeq;
    private long _lastNotifiedSnapshotSeq;
    private readonly HashSet<string> _breakpoints = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _cachedBreakpoints = [];
    private readonly ConcurrentQueue<RunLogEntry> _logs = new();
    private readonly ConcurrentQueue<RunSummary> _recentRuns = new();

    private enum StepMode
    {
        None,
        Into,
        Over,
        Out
    }

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private TaskCompletionSource<bool>? _pauseTcs;
    private string? _pauseReason;
    private StepMode _stepMode = StepMode.None;
    private int _stepTargetDepth;
    private int _currentDepth;
    private bool _stepArmOnAdvance;
    private string? _stopReason;
    private string? _activeRunId;
    private BoundedHeadTailBuffer<RunLogEntry>? _activeRunLogs;
    private int _stuckWatchdogThreshold;
    private int _minLogSeverity;
    private bool _disposed;

    private RunSnapshot _latestSnapshot = new(
        RunId: null,
        WorkflowId: null,
        WorkflowName: null,
        Status: RunStatus.Idle,
        ActiveNodeId: null,
        LastEdgeId: null,
        StepsExecuted: 0,
        StatusReason: null,
        Variables: new Dictionary<string, WorkflowValue>(),
        NodePins: new Dictionary<string, NodePinSnapshot>(),
        Breakpoints: [],
        CallStack: [],
        ActiveNodeLabel: null);

    public WorkflowRunner(
        INodeRegistry registry,
        IGameGateway game,
        ExpressionEvaluator? expressions = null,
        TimeProvider? time = null,
        IWorkflowResolver? workflowResolver = null,
        IExecutionHistoryStore? historyStore = null,
        int maxLogsPerRun = PluginSettingsSnapshot.DefaultMaxLogsPerRunRecord,
        int stuckWatchdogThreshold = 0,
        string? logLevel = LogLevelFilter.DefaultMinimumLevel)
    {
        _registry = registry;
        _game = game;
        _expressions = expressions ?? new ExpressionEvaluator();
        _time = time ?? TimeProvider.System;
        _workflowResolver = workflowResolver;
        _historyStore = historyStore;
        _maxLogsPerRun = Math.Clamp(maxLogsPerRun, PluginSettingsSnapshot.MinLogsPerRunRecord, PluginSettingsSnapshot.MaxLogsPerRunRecordLimit);
        _stuckWatchdogThreshold = PluginSettingsSnapshot.NormalizeStuckWatchdogThreshold(stuckWatchdogThreshold);
        _minLogSeverity = (int)LogLevelFilter.ParseMinimumSeverity(logLevel);
    }

    public event Action<RunSnapshot>? SnapshotChanged;
    public event Action<RunLogEntry>? LogAdded;
    public event Action<RunHistoryDetail>? RunCompleted;

    public string LogLevel => LogLevelFilter.FormatMinimumLevel((LogSeverity)Volatile.Read(ref _minLogSeverity));

    public void SetLogLevel(string? level)
        => Volatile.Write(ref _minLogSeverity, (int)LogLevelFilter.ParseMinimumSeverity(level));

    private bool IsLogLevelEnabled(LogSeverity severity)
        => LogLevelFilter.ShouldEmit(severity, (LogSeverity)Volatile.Read(ref _minLogSeverity));

    public void SetMaxLogsPerRunRecord(int maxLogsPerRun)
        => Volatile.Write(ref _maxLogsPerRun, Math.Clamp(maxLogsPerRun, PluginSettingsSnapshot.MinLogsPerRunRecord, PluginSettingsSnapshot.MaxLogsPerRunRecordLimit));

    /// <summary>
    /// Opt-in stuck/no-progress watchdog threshold (0 = disabled, or clamped to 5..100).
    /// When a single game.* action node repeats this many consecutive times with no change
    /// in TerritoryType, Gil, LeveAllowances, AcceptedLeveQuests, or VisibleAddons, the runner pauses.
    /// </summary>
    public int StuckWatchdogThreshold
    {
        get => Volatile.Read(ref _stuckWatchdogThreshold);
        set => Volatile.Write(ref _stuckWatchdogThreshold, PluginSettingsSnapshot.NormalizeStuckWatchdogThreshold(value));
    }

    public RunSnapshot LatestSnapshot => Volatile.Read(ref _latestSnapshot);

    public IReadOnlyList<RunLogEntry> RecentLogs => _logs.ToArray();

    public IReadOnlyList<RunSummary> RecentRuns => _recentRuns.ToArray();

    public void ClearLogs()
    {
        while (_logs.TryDequeue(out _)) { }
    }

    public const int DefaultExpressionEvalTimeoutMs = 1500;

    /// <summary>
    /// Evaluates a raw expression or `{{ ... }}` template off-thread against live game state
    /// and either the active run's snapshot variables/node pins (when Running/Paused) or
    /// workflow variable defaults merged with optional overrides. Never mutates runner state.
    /// </summary>
    public async Task<ExpressionEvalResult> EvaluateExpressionAsync(
        string? expression,
        bool isTemplate = false,
        WorkflowGraph? workflow = null,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides = null,
        CancellationToken ct = default,
        int timeoutMs = DefaultExpressionEvalTimeoutMs)
    {
        var startTs = _time.GetTimestamp();
        if (string.IsNullOrWhiteSpace(expression))
        {
            var elapsedEmpty = _time.GetElapsedTime(startTs).TotalMilliseconds;
            return isTemplate
                ? new ExpressionEvalResult(true, WorkflowValue.FromString(string.Empty), "string", Rendered: string.Empty, ElapsedMs: elapsedEmpty)
                : new ExpressionEvalResult(true, WorkflowValue.Null, "null", ElapsedMs: elapsedEmpty);
        }

        var effectiveTimeoutMs = Math.Clamp(timeoutMs, 50, 10_000);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(effectiveTimeoutMs), _time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            var snap = LatestSnapshot;
            ExecutionFrameSnapshot? matchedFrame = null;
            if (snap.CallStack is { Count: > 0 } stack)
            {
                if (workflow is null)
                {
                    matchedFrame = stack[^1];
                }
                else
                {
                    for (var i = stack.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(stack[i].WorkflowId, workflow.Id, StringComparison.Ordinal))
                        {
                            matchedFrame = stack[i];
                            break;
                        }
                    }
                }
            }

            var isLiveRun = snap.Status is RunStatus.Running or RunStatus.Paused &&
                            (workflow is null || matchedFrame is not null || string.Equals(snap.WorkflowId, workflow.Id, StringComparison.Ordinal));

            var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            if (workflow is not null)
            {
                foreach (var (k, vDef) in workflow.Variables)
                    vars[k] = vDef.Default;
            }

            if (isLiveRun)
            {
                var sourceVars = matchedFrame?.Variables ?? snap.ActiveVariables;
                foreach (var (k, v) in sourceVars)
                    vars[k] = v;
            }

            if (variableOverrides is not null)
            {
                foreach (var (k, v) in variableOverrides)
                    vars[k] = v;
            }

            var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
            IReadOnlyDictionary<string, WorkflowValue>? lastNodeOutputs = null;
            if (isLiveRun || matchedFrame is not null || (workflow is not null && string.Equals(snap.WorkflowId, workflow.Id, StringComparison.Ordinal)))
            {
                var sourcePins = matchedFrame?.NodePins ?? snap.NodePins;
                foreach (var (nodeId, pin) in sourcePins)
                {
                    if (pin.Outputs is not null)
                        nodeOutputs[nodeId] = pin.Outputs;
                }

                var activeNodeForFrame = matchedFrame?.ActiveNodeId ?? snap.ActiveNodeId;
                if (!string.IsNullOrEmpty(activeNodeForFrame) &&
                    nodeOutputs.TryGetValue(activeNodeForFrame, out var activeOuts))
                {
                    lastNodeOutputs = activeOuts;
                }
                else
                {
                    foreach (var (_, outs) in nodeOutputs)
                        lastNodeOutputs = outs;
                }
            }

            var liveFrame = matchedFrame ?? (isLiveRun ? snap.ActiveFrame : null);
            var triggerVal = liveFrame?.Trigger ?? (isLiveRun && snap.CallStack is { Count: > 0 } ? snap.CallStack[0].Trigger : null);
            var beforeVal = PreActionBaseline.Capture(_game.LatestSnapshot).ToWorkflowValue();
            var exprCtx = new ExpressionContext(
                vars,
                nodeOutputs,
                _game,
                Before: beforeVal,
                LastNodeOutputs: lastNodeOutputs,
                CurrentItem: liveFrame?.CurrentItem,
                CurrentIndex: liveFrame?.CurrentIndex,
                Trigger: triggerVal,
                Time: _time);

            if (isTemplate)
            {
                var rendered = await _expressions.RenderTemplateAsync(expression, exprCtx, linkedCts.Token).ConfigureAwait(false);
                var elapsed = _time.GetElapsedTime(startTs).TotalMilliseconds;
                return new ExpressionEvalResult(
                    Ok: true,
                    Value: WorkflowValue.FromString(rendered),
                    ValueType: "string",
                    Rendered: rendered,
                    ElapsedMs: elapsed);
            }
            else
            {
                var value = await _expressions.EvaluateAsync(expression, exprCtx, linkedCts.Token).ConfigureAwait(false);
                var elapsed = _time.GetElapsedTime(startTs).TotalMilliseconds;
                var valueType = value.Kind switch
                {
                    WorkflowValueKind.Null => "null",
                    WorkflowValueKind.Bool => "bool",
                    WorkflowValueKind.Int => "int",
                    WorkflowValueKind.Double => "float",
                    WorkflowValueKind.String => "string",
                    WorkflowValueKind.Json => "json",
                    _ => "unknown"
                };
                return new ExpressionEvalResult(
                    Ok: true,
                    Value: value,
                    ValueType: valueType,
                    ElapsedMs: elapsed);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var elapsed = _time.GetElapsedTime(startTs).TotalMilliseconds;
            return new ExpressionEvalResult(
                Ok: false,
                Error: $"Expression evaluation timed out after {effectiveTimeoutMs} ms.",
                ElapsedMs: elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var elapsed = _time.GetElapsedTime(startTs).TotalMilliseconds;
            return new ExpressionEvalResult(
                Ok: false,
                Error: ex.Message,
                ElapsedMs: elapsed);
        }
    }

    /// <summary>
    /// Executes a single node in isolation against the current workflow variable defaults
    /// (plus any overrides) and returns its live NodePinSnapshot without altering any active run.
    /// </summary>
    public async Task<NodePinSnapshot> TestSingleNodeAsync(
        WorkflowGraph graph,
        string nodeId,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrWhiteSpace(nodeId))
            throw new ArgumentException("Node ID is required.", nameof(nodeId));

        ObjectDisposedException.ThrowIf(_disposed, this);

        var node = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Node '{nodeId}' was not found in workflow '{graph.Id}'.");

        if (!_registry.TryGet(node.Type, out var handler))
        {
            var errMsg = $"Unknown or unloaded node type '{node.Type}'.";
            AppendLog("ERROR", node.Id, $"Test Node failed: {errMsg}", runId: "test");
            return new NodePinSnapshot(
                node.Id,
                "faulted",
                0,
                new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                "UNKNOWN_NODE_TYPE",
                errMsg);
        }

        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, v) in graph.Variables)
            vars[k] = v.Default;
        if (variableOverrides is not null)
        {
            foreach (var (k, v) in variableOverrides)
                vars[k] = v;
        }

        var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
        var loopCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        void LogForTest(string level, string? nid, string message) => AppendLog(level, nid ?? node.Id, message, runId: "test");

        var startTs = _time.GetTimestamp();
        var result = await ExecuteWithResilienceAsync(
            handler,
            new NodeExecutionContext(node, _game, _expressions, _time, vars, nodeOutputs, loopCounters, LogForTest),
            node.Resilience,
            LogForTest,
            ct).ConfigureAwait(false);
        var elapsedMs = Math.Round(_time.GetElapsedTime(startTs).TotalMilliseconds, 1);

        var outputs = result.Outputs ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (result.Kind == NodeOutcomeKind.Fault)
        {
            var code = result.ErrorCode ?? "FAULT";
            var msg = result.ErrorMessage ?? code;
            LogForTest("ERROR", node.Id, $"Test Node '{node.Label ?? node.Type}' faulted ({code}): {msg}");
            return new NodePinSnapshot(node.Id, "faulted", elapsedMs, outputs, code, msg);
        }

        if (result.SubWorkflowCall is { } subCall)
        {
            var annotated = new Dictionary<string, WorkflowValue>(outputs, StringComparer.Ordinal)
            {
                ["subWorkflowSkipped"] = WorkflowValue.FromBool(true),
                ["targetWorkflowId"] = WorkflowValue.FromString(subCall.WorkflowId)
            };
            LogForTest("INFO", node.Id, $"Test Node '{node.Label ?? node.Type}' skipped sub-workflow '{subCall.WorkflowId}' in single-node mode ({elapsedMs:0.#}ms).");
            return new NodePinSnapshot(node.Id, "completed", elapsedMs, annotated);
        }

        LogForTest("INFO", node.Id, $"Test Node '{node.Label ?? node.Type}' completed in {elapsedMs:0.#}ms.");
        return new NodePinSnapshot(node.Id, "completed", elapsedMs, outputs);
    }

    public Task? ActiveRunTask
    {
        get { lock (_gate) return _runTask; }
    }

    public void SetBreakpoints(IEnumerable<string> nodeIds)
    {
        RunSnapshot next;
        long seq;
        lock (_gate)
        {
            _breakpoints.Clear();
            foreach (var id in nodeIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    _breakpoints.Add(id.Trim());
            }

            _cachedBreakpoints = _breakpoints.Count == 0
                ? []
                : _breakpoints.OrderBy(static x => x, StringComparer.Ordinal).ToArray();
            next = _latestSnapshot with { Breakpoints = GetBreakpointsSnapshotLocked() };
            seq = ++_snapshotSeq;
            Volatile.Write(ref _latestSnapshot, next);
        }

        NotifySnapshotChanged(next, seq);
    }

    public Task StartAsync(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides = null,
        bool startPaused = false,
        string triggerSource = "manual",
        string? triggerId = null,
        TriggerFireContext? triggerContext = null)
        => StartAsync(
            graph,
            new RunStartOptions(
                StartPaused: startPaused,
                TriggerSource: triggerSource,
                TriggerId: triggerId,
                TriggerContext: triggerContext),
            variableOverrides);

    public Task StartAsync(
        WorkflowGraph graph,
        RunStartOptions options,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(options);

        var preResolvedGraphs = new Dictionary<string, WorkflowGraph>(StringComparer.Ordinal);
        IWorkflowResolver? validationResolver = _workflowResolver is null
            ? null
            : new RunScopedWorkflowResolver(_workflowResolver, preResolvedGraphs);
        var errors = WorkflowValidator.ValidateForRun(graph, _registry, validationResolver)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Workflow validation failed: " + string.Join("; ", errors));

        var startFromNodeId = string.IsNullOrWhiteSpace(options.StartFromNodeId)
            ? null
            : options.StartFromNodeId.Trim();

        WorkflowNode startNode;
        if (startFromNodeId is not null)
        {
            startNode = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, startFromNodeId, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Start node '{startFromNodeId}' was not found in workflow '{graph.Id}'.");
        }
        else
        {
            startNode = graph.Nodes.First(static n => string.Equals(n.Type, "core.start", StringComparison.Ordinal));
        }

        var runId = Guid.NewGuid().ToString("N")[..10];
        var startedAtUtc = _time.GetUtcNow();
        var runStartTs = _time.GetTimestamp();
        var triggerContext = options.TriggerContext;
        var effectiveTriggerSource = triggerContext is not null && !string.IsNullOrWhiteSpace(triggerContext.Source)
            ? triggerContext.Source.Trim()
            : ResolveTriggerSource(options, startFromNodeId);
        var effectiveTriggerId = triggerContext?.TriggerId ?? options.TriggerId;
        var triggerValue = triggerContext?.ToWorkflowValue()
            ?? new TriggerFireContext(effectiveTriggerSource, effectiveTriggerId, null, startedAtUtc, new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)).ToWorkflowValue();
        var runLogs = new BoundedHeadTailBuffer<RunLogEntry>(Volatile.Read(ref _maxLogsPerRun));

        Task runTask;
        RunSnapshot initialSnapshot;
        long initialSeq;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is { IsCompleted: false })
                throw new InvalidOperationException("A workflow is already running. Stop it before starting another.");

            var cts = new CancellationTokenSource();
            _runCts = cts;
            _pauseTcs = options.StartPaused
                ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            _pauseReason = options.StartPaused ? "Paused at Start (Step mode)" : null;
            _stepMode = StepMode.None;
            _stepTargetDepth = 0;
            _currentDepth = 0;
            _stepArmOnAdvance = false;
            _stopReason = null;
            _activeRunId = runId;
            _activeRunLogs = runLogs;

            var initVars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var (k, v) in graph.Variables)
                initVars[k] = v.Default;
            if (variableOverrides is not null)
            {
                foreach (var (k, v) in variableOverrides)
                    initVars[k] = v;
            }
            var initPins = new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal);

            initialSnapshot = new RunSnapshot(
                RunId: runId,
                WorkflowId: graph.Id,
                WorkflowName: graph.Name,
                Status: options.StartPaused ? RunStatus.Paused : RunStatus.Running,
                ActiveNodeId: startNode.Id,
                LastEdgeId: null,
                StepsExecuted: 0,
                StatusReason: _pauseReason,
                Variables: initVars,
                NodePins: initPins,
                Breakpoints: GetBreakpointsSnapshotLocked(),
                CallStack:
                [
                    new ExecutionFrameSnapshot(
                        WorkflowId: graph.Id,
                        WorkflowName: graph.Name,
                        ActiveNodeId: startNode.Id,
                        Depth: 0,
                        CallingNodeId: null,
                        LastEdgeId: null,
                        Variables: initVars,
                        NodePins: initPins,
                        Trigger: triggerValue)
                ],
                StartedAtUtc: startedAtUtc,
                FinishedAtUtc: null,
                ElapsedMs: 0,
                ActiveNodeLabel: FormatNodeLabel(startNode),
                IsDryRun: options.DryRun);
            initialSeq = ++_snapshotSeq;
            Volatile.Write(ref _latestSnapshot, initialSnapshot);

            // Do not pass cts.Token to Task.Run so ExecuteGraphLoopAsync always executes its
            // cancellation/finalization path and owns cts disposal in finally.
            var normalizedOptions = options with { StartFromNodeId = startFromNodeId };
            runTask = Task.Run(() => ExecuteGraphLoopAsync(
                runId,
                graph,
                variableOverrides,
                normalizedOptions,
                startedAtUtc,
                runStartTs,
                effectiveTriggerSource,
                effectiveTriggerId,
                triggerValue,
                runLogs,
                preResolvedGraphs,
                cts));
            _runTask = runTask;
        }

        NotifySnapshotChanged(initialSnapshot, initialSeq);
        return runTask;
    }

    private static string ResolveTriggerSource(RunStartOptions options, string? startFromNodeId)
    {
        if (!string.IsNullOrWhiteSpace(options.TriggerSource) &&
            !string.Equals(options.TriggerSource.Trim(), "manual", StringComparison.OrdinalIgnoreCase))
        {
            return options.TriggerSource.Trim();
        }

        if (options.DryRun)
            return "dry-run";

        if (startFromNodeId is not null)
            return "manual:from-node";

        return "manual";
    }

    public void Pause(string reason = "Paused by user", string logLevel = "INFO", bool forceLog = false)
    {
        RunSnapshot? next = null;
        long seq = 0;
        string? activeNodeId = null;
        string? runId = null;

        lock (_gate)
        {
            if (_runTask is null || _runTask.IsCompleted) return;
            if (_latestSnapshot.Status is not (RunStatus.Running or RunStatus.Paused)) return;

            _pauseTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseReason = reason;
            _stepMode = StepMode.None;
            _stepArmOnAdvance = false;

            next = _latestSnapshot with { Status = RunStatus.Paused, StatusReason = reason };
            seq = ++_snapshotSeq;
            Volatile.Write(ref _latestSnapshot, next);
            activeNodeId = next.ActiveNodeId;
            runId = _activeRunId;
        }

        if (next is not null)
        {
            AppendLog(logLevel, activeNodeId, reason, runId, alwaysEmit: forceLog);
            NotifySnapshotChanged(next, seq);
        }
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? toRelease;
        RunSnapshot? next = null;
        long seq = 0;

        lock (_gate)
        {
            _stepMode = StepMode.None;
            _stepArmOnAdvance = false;
            toRelease = _pauseTcs;
            _pauseTcs = null;
            _pauseReason = null;

            if (toRelease is not null && _latestSnapshot.Status == RunStatus.Paused)
            {
                next = _latestSnapshot with { Status = RunStatus.Running, StatusReason = null };
                seq = ++_snapshotSeq;
                Volatile.Write(ref _latestSnapshot, next);
            }
        }

        if (next is not null)
            NotifySnapshotChanged(next, seq);

        toRelease?.TrySetResult(true);
    }

    /// <summary>
    /// Steps over the current node at the active call-stack depth (runs called sub-workflows
    /// at full speed unless a child breakpoint hits).
    /// </summary>
    public void StepOver() => RequestStep(StepMode.Over, "Stepping over");

    /// <summary>
    /// Steps to the very next node at any depth, entering sub-workflows on <c>core.subWorkflow</c>.
    /// </summary>
    public void StepInto() => RequestStep(StepMode.Into, "Stepping into");

    /// <summary>
    /// Runs the remainder of the current sub-workflow frame at full speed and pauses upon
    /// returning to the caller frame (unless a breakpoint hits first).
    /// </summary>
    public void StepOut() => RequestStep(StepMode.Out, "Stepping out");

    private void RequestStep(StepMode mode, string statusReason)
    {
        TaskCompletionSource<bool>? toRelease;
        RunSnapshot? next = null;
        long seq = 0;

        lock (_gate)
        {
            if (_runTask is null || _runTask.IsCompleted) return;
            if (_latestSnapshot.Status is not (RunStatus.Running or RunStatus.Paused)) return;

            _stepMode = mode;
            _stepTargetDepth = mode == StepMode.Into ? int.MaxValue : _currentDepth;
            toRelease = _pauseTcs;
            _pauseTcs = null;
            _pauseReason = null;
            _stepArmOnAdvance = toRelease is null;

            if (toRelease is not null && _latestSnapshot.Status == RunStatus.Paused)
            {
                next = _latestSnapshot with { Status = RunStatus.Running, StatusReason = statusReason };
                seq = ++_snapshotSeq;
                Volatile.Write(ref _latestSnapshot, next);
            }
        }

        if (next is not null)
            NotifySnapshotChanged(next, seq);

        toRelease?.TrySetResult(true);
    }

    public void Stop(string reason = "Stopped by user")
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? pauseTcs;
        string? activeNodeId;
        string? runId;

        lock (_gate)
        {
            cts = _runCts;
            pauseTcs = _pauseTcs;
            _pauseTcs = null;
            _stepMode = StepMode.None;
            _stepArmOnAdvance = false;
            if (cts is not null)
                _stopReason ??= reason;
            activeNodeId = _latestSnapshot.ActiveNodeId;
            runId = _activeRunId;
        }

        if (cts is not null)
            AppendLog("WARN", activeNodeId, reason, runId, alwaysEmit: true);

        pauseTcs?.TrySetCanceled();
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task ExecuteGraphLoopAsync(
        string runId,
        WorkflowGraph rootGraph,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides,
        RunStartOptions options,
        DateTimeOffset startedAtUtc,
        long runStartTs,
        string triggerSource,
        string? triggerId,
        WorkflowValue triggerValue,
        BoundedHeadTailBuffer<RunLogEntry> runLogs,
        Dictionary<string, WorkflowGraph> preResolvedGraphs,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var isDryRun = options.DryRun;
        var rootMetadata = CompiledGraphMetadata.Build(rootGraph);
        var childGraphCache = new Dictionary<string, (WorkflowGraph Graph, CompiledGraphMetadata Metadata)>(StringComparer.Ordinal);
        var rootFrame = ExecutionFrame.Create(
            rootGraph,
            variableOverrides,
            depth: 0,
            startedTimestamp: runStartTs,
            startFromNodeId: options.StartFromNodeId,
            seededNodeOutputs: options.SeededNodeOutputs,
            triggerValue: triggerValue,
            prebuiltMetadata: rootMetadata);
        var callStack = new Stack<ExecutionFrame>();
        callStack.Push(rootFrame);

        var nodePins = rootFrame.NodePins;
        var traceBuffer = new BoundedHeadTailBuffer<ExecutionStepTrace>(MaxTraceStepsPerRun);
        var executedNodes = new HashSet<string>(StringComparer.Ordinal);
        var steps = 0;
        var traceSeq = 0;
        string? lastEdgeId = null;
        string? watchdogLastGameNodeKey = null;
        WatchdogStateSignature watchdogLastSig = default;
        var watchdogStagnantStreak = 0;
        string? activeNodeIdForLog = rootFrame.CurrentNode?.Id;

        void LogForRun(string level, string? nodeId, string message) => AppendLog(level, nodeId, message, runId, runLogs);

        IGameGateway effectiveGame = isDryRun
            ? new DryRunGameGateway(_game, LogForRun, () => activeNodeIdForLog)
            : _game;

        var modePrefix = isDryRun ? "[DRY-RUN] " : string.Empty;
        var startSuffix = options.StartFromNodeId is not null ? $" from node '{options.StartFromNodeId}'" : string.Empty;
        LogForRun("INFO", rootFrame.CurrentNode?.Id, $"{modePrefix}Started workflow '{rootGraph.Name}'{startSuffix} (run {runId}).");

        try
        {
            while (callStack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                var frame = callStack.Peek();
                if (frame.CurrentNode is null)
                {
                    var finishedFrame = callStack.Pop();
                    if (callStack.Count == 0)
                        break;

                    var parent = callStack.Peek();
                    var callNodeId = finishedFrame.CallingNodeId!;
                    var callOutputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString(finishedFrame.Graph.Id)
                    };

                    // Auto-wire all child variables declared as "output" or "inout".
                    foreach (var (varName, varDef) in finishedFrame.Graph.Variables)
                    {
                        var dir = WorkflowContractInfo.NormalizeDirection(varDef.Direction);
                        if (dir is "output" or "inout" &&
                            finishedFrame.Variables.TryGetValue(varName, out var outVarVal))
                        {
                            callOutputs[varName] = outVarVal;
                        }
                    }

                    // Merge explicit core.return fields (wins on key overlap).
                    if (finishedFrame.ReturnOutputs is not null)
                    {
                        foreach (var (k, v) in finishedFrame.ReturnOutputs)
                            callOutputs[k] = v;
                    }

                    // Apply explicit outputBindings into parent.Variables (resolving ReturnOutputs first, then child Variables).
                    foreach (var (parentVar, childKey) in finishedFrame.OutputBindings)
                    {
                        if (finishedFrame.ReturnOutputs is not null &&
                            finishedFrame.ReturnOutputs.TryGetValue(childKey, out var retVal))
                        {
                            parent.Variables[parentVar] = retVal;
                            callOutputs[parentVar] = retVal;
                        }
                        else if (finishedFrame.Variables.TryGetValue(childKey, out var boundVal))
                        {
                            parent.Variables[parentVar] = boundVal;
                            callOutputs[parentVar] = boundVal;
                        }
                    }

                    parent.NodeOutputs[callNodeId] = callOutputs;
                    parent.LastNodeOutputs = callOutputs;
                    var callElapsed = Math.Round(_time.GetElapsedTime(finishedFrame.StartedTimestamp).TotalMilliseconds, 1);
                    parent.NodePins[callNodeId] = new NodePinSnapshot(callNodeId, "completed", callElapsed, callOutputs);

                    parent.NodesById.TryGetValue(callNodeId, out var callNode);
                    traceBuffer.Add(new ExecutionStepTrace(
                        Seq: ++traceSeq,
                        NodeId: callNodeId,
                        NodeLabel: callNode?.Label,
                        NodeType: callNode?.Type ?? "core.subWorkflow",
                        Status: "completed",
                        StartedAtUtc: _time.GetUtcNow(),
                        ElapsedMs: (long)Math.Round(callElapsed),
                        Outputs: ExecutionHistorySanitizer.SanitizeDictionary(callOutputs),
                        Depth: parent.Depth,
                        WorkflowId: parent.Graph.Id));

                    AdvanceFrameOnPort(parent, callNodeId, "exec.out", ref lastEdgeId);
                    ArmStepGate();
                    await Task.Yield();
                    continue;
                }

                var currentNode = frame.CurrentNode;
                activeNodeIdForLog = currentNode.Id;

                if (++steps > MaxGlobalStepsPerRun)
                {
                    var msg = $"Aborted: exceeded safety cap of {MaxGlobalStepsPerRun} node transitions.";
                    LogForRun("ERROR", currentNode.Id, msg);
                    PublishTerminalSnapshot(runId, rootGraph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, msg, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, currentNode.Id, "MAX_STEPS_EXCEEDED", executedNodes.Count, traceBuffer, runLogs, isDryRun);
                    return;
                }

                // Honor breakpoint or pause/step gate before executing this node.
                await WaitIfPausedOrBreakpointAsync(runId, rootGraph, frame, currentNode.Id, lastEdgeId, steps, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, isDryRun, ct).ConfigureAwait(false);

                frame.PrepareNodeEntry(currentNode.Id, frame.LastSourceNodeId, frame.LastSourcePort);
                executedNodes.Add($"{frame.Graph.Id}:{currentNode.Id}");

                // Bypass muted/disabled nodes without running their handler or post-action completion waits.
                if (currentNode.Disabled)
                {
                    var emptyOutputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
                    frame.NodeOutputs[currentNode.Id] = emptyOutputs;
                    frame.NodePins[currentNode.Id] = new NodePinSnapshot(currentNode.Id, "skipped", 0, emptyOutputs);

                    traceBuffer.Add(new ExecutionStepTrace(
                        Seq: ++traceSeq,
                        NodeId: currentNode.Id,
                        NodeLabel: currentNode.Label ?? currentNode.Type,
                        NodeType: currentNode.Type,
                        Status: "skipped",
                        StartedAtUtc: _time.GetUtcNow(),
                        ElapsedMs: 0,
                        Outputs: emptyOutputs,
                        Depth: frame.Depth,
                        WorkflowId: frame.Graph.Id));

                    LogForRun("INFO", currentNode.Id, $"Skipped muted node '{currentNode.Label ?? currentNode.Type}' ({currentNode.Id}).");
                    PublishRunningSnapshot(runId, rootGraph, RunStatus.Running, currentNode.Id, lastEdgeId, steps, null, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, isDryRun);

                    var bypassPort = ResolvePrimaryBypassPort(frame, currentNode);
                    var advanced = AdvanceFrameOnPort(frame, currentNode.Id, bypassPort, ref lastEdgeId);
                    ArmStepGate();
                    if (advanced)
                        await Task.Yield();
                    continue;
                }

                if (!_registry.TryGet(currentNode.Type, out var handler))
                {
                    var msg = $"Missing node handler for type '{currentNode.Type}'.";
                    frame.NodePins[currentNode.Id] = new NodePinSnapshot(currentNode.Id, "faulted", 0, new Dictionary<string, WorkflowValue>(), "MISSING_NODE", msg);
                    traceBuffer.Add(new ExecutionStepTrace(
                        Seq: ++traceSeq,
                        NodeId: currentNode.Id,
                        NodeLabel: currentNode.Label,
                        NodeType: currentNode.Type,
                        Status: "faulted",
                        StartedAtUtc: _time.GetUtcNow(),
                        ElapsedMs: 0,
                        Outputs: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                        ErrorCode: "MISSING_NODE",
                        ErrorMessage: msg,
                        Depth: frame.Depth,
                        WorkflowId: frame.Graph.Id));
                    LogForRun("ERROR", currentNode.Id, msg);

                    if (TryRouteFaultAcrossFrames(callStack, currentNode.Id, "MISSING_NODE", msg, ref lastEdgeId, LogForRun))
                    {
                        ArmStepGate();
                        await Task.Yield();
                        continue;
                    }

                    PublishTerminalSnapshot(runId, rootGraph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, msg, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, currentNode.Id, "MISSING_NODE", executedNodes.Count, traceBuffer, runLogs, isDryRun);
                    return;
                }

                frame.NodePins[currentNode.Id] = new NodePinSnapshot(currentNode.Id, "running", 0, new Dictionary<string, WorkflowValue>());

                PublishRunningSnapshot(runId, rootGraph, RunStatus.Running, currentNode.Id, lastEdgeId, steps, null, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, isDryRun);

                var nodeStartUtc = _time.GetUtcNow();
                var isGameActionNode = !isDryRun && currentNode.Type.StartsWith("game.", StringComparison.OrdinalIgnoreCase);
                var preGameSig = isGameActionNode ? new WatchdogStateSignature(_game.LatestSnapshot) : default;
                var nodeStartTs = _time.GetTimestamp();
                var result = await ExecuteWithResilienceAsync(
                    handler,
                    new NodeExecutionContext(
                        currentNode,
                        effectiveGame,
                        _expressions,
                        _time,
                        frame.Variables,
                        frame.NodeOutputs,
                        frame.LoopCounters,
                        LogForRun,
                        frame.LoopState,
                        frame.LastNodeOutputs,
                        frame.CurrentItem,
                        frame.CurrentIndex,
                        setCurrentItem: null,
                        frame.TriggerValue,
                        setScopedCurrentItem: frame.SetCurrentItem,
                        clearScopedCurrentItem: frame.ClearCurrentItem),
                    currentNode.Resilience,
                    LogForRun,
                    ct,
                    isDryRun).ConfigureAwait(false);
                var nodeElapsedMs = Math.Round(_time.GetElapsedTime(nodeStartTs).TotalMilliseconds, 1);

                var watchdogTriggered = false;
                if (isGameActionNode)
                {
                    var postGameSig = new WatchdogStateSignature(_game.LatestSnapshot);
                    var nodeKey = $"{frame.Graph.Id}:{currentNode.Id}";

                    if (!preGameSig.Equals(postGameSig))
                    {
                        // Observable game state changed during this action: reset stagnation streak.
                        watchdogLastGameNodeKey = nodeKey;
                        watchdogLastSig = postGameSig;
                        watchdogStagnantStreak = 0;
                    }
                    else if (string.Equals(nodeKey, watchdogLastGameNodeKey, StringComparison.Ordinal) &&
                             watchdogLastSig.Equals(postGameSig))
                    {
                        watchdogStagnantStreak++;
                    }
                    else
                    {
                        watchdogLastGameNodeKey = nodeKey;
                        watchdogLastSig = postGameSig;
                        watchdogStagnantStreak = 1;
                    }

                    var threshold = Volatile.Read(ref _stuckWatchdogThreshold);
                    if (threshold > 0 && watchdogStagnantStreak >= threshold)
                    {
                        watchdogTriggered = true;
                        watchdogStagnantStreak = 0;
                    }
                }

                var outputs = result.Outputs ?? new Dictionary<string, WorkflowValue>();
                frame.NodeOutputs[currentNode.Id] = outputs;
                frame.LastNodeOutputs = outputs;

                if (ExecutionFrame.IsLoopNodeType(currentNode.Type))
                    frame.RecordLoopOutcome(currentNode.Id, result.ExecOutPort, result.Kind == NodeOutcomeKind.Fault);

                // Handle sub-workflow frame push
                if (result.Kind == NodeOutcomeKind.Next && result.SubWorkflowCall is { } subCall)
                {
                    var pushFault = TryPushSubWorkflowFrame(callStack, currentNode.Id, subCall, nodeStartTs, preResolvedGraphs, childGraphCache);
                    if (pushFault is null)
                    {
                        ArmStepGate();
                        await Task.Yield();
                        continue;
                    }

                    result = pushFault.Value;
                }

                if (result.Kind == NodeOutcomeKind.Fault)
                {
                    var errCode = result.ErrorCode ?? "FAULT";
                    var errMessage = result.ErrorMessage ?? errCode;
                    frame.NodePins[currentNode.Id] = new NodePinSnapshot(
                        currentNode.Id, "faulted", nodeElapsedMs,
                        outputs, errCode, errMessage);
                    traceBuffer.Add(new ExecutionStepTrace(
                        Seq: ++traceSeq,
                        NodeId: currentNode.Id,
                        NodeLabel: currentNode.Label ?? handler.Definition.DisplayName,
                        NodeType: currentNode.Type,
                        Status: "faulted",
                        StartedAtUtc: nodeStartUtc,
                        ElapsedMs: (long)Math.Round(nodeElapsedMs),
                        Outputs: ExecutionHistorySanitizer.SanitizeDictionary(outputs),
                        ErrorCode: errCode,
                        ErrorMessage: errMessage,
                        Depth: frame.Depth,
                        WorkflowId: frame.Graph.Id));
                    LogForRun("ERROR", currentNode.Id, $"[{errCode}] {errMessage}");

                    if (TryRouteFaultAcrossFrames(callStack, currentNode.Id, errCode, errMessage, ref lastEdgeId, LogForRun))
                    {
                        if (watchdogTriggered)
                            Pause($"Safety Watchdog: possible stuck loop on '{FormatNodeLabel(currentNode)}'", logLevel: "WARN", forceLog: true);
                        ArmStepGate();
                        await Task.Yield();
                        continue;
                    }

                    PublishTerminalSnapshot(runId, rootGraph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, errMessage, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, currentNode.Id, errCode, executedNodes.Count, traceBuffer, runLogs, isDryRun);
                    return;
                }

                frame.NodePins[currentNode.Id] = new NodePinSnapshot(
                    currentNode.Id, "completed", nodeElapsedMs, outputs);

                traceBuffer.Add(new ExecutionStepTrace(
                    Seq: ++traceSeq,
                    NodeId: currentNode.Id,
                    NodeLabel: currentNode.Label ?? handler.Definition.DisplayName,
                    NodeType: currentNode.Type,
                    Status: "completed",
                    StartedAtUtc: nodeStartUtc,
                    ElapsedMs: (long)Math.Round(nodeElapsedMs),
                    Outputs: ExecutionHistorySanitizer.SanitizeDictionary(outputs),
                    Depth: frame.Depth,
                    WorkflowId: frame.Graph.Id));

                if (IsLogLevelEnabled(LogSeverity.Debug))
                {
                    var nextPort = result.Kind == NodeOutcomeKind.Return ? "return" : (result.ExecOutPort ?? "exec.out");
                    LogForRun("DEBUG", currentNode.Id, $"Node '{FormatNodeLabel(currentNode)}' ({currentNode.Type}) -> {nextPort} ({nodeElapsedMs:0.#}ms).");
                }

                if (result.Kind == NodeOutcomeKind.Return)
                {
                    frame.ReturnOutputs = outputs;
                    frame.CurrentNode = null;
                    ArmStepGate();
                    await Task.Yield();
                    continue;
                }

                var outPort = result.ExecOutPort ?? "exec.out";
                if (AdvanceFrameOnPort(frame, currentNode.Id, outPort, ref lastEdgeId))
                {
                    if (watchdogTriggered)
                        Pause($"Safety Watchdog: possible stuck loop on '{FormatNodeLabel(currentNode)}'", logLevel: "WARN", forceLog: true);
                    ArmStepGate();
                    await Task.Yield();
                }
                else
                {
                    ArmStepGate();
                }
            }

            LogForRun("INFO", null, $"{modePrefix}Workflow '{rootGraph.Name}' completed in {steps} step(s).");
            PublishTerminalSnapshot(runId, rootGraph, RunStatus.Completed, null, lastEdgeId, steps, isDryRun ? "Dry-Run Completed" : "Completed", rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, null, null, executedNodes.Count, traceBuffer, runLogs, isDryRun);
        }
        catch (OperationCanceledException)
        {
            string stopReason;
            lock (_gate)
                stopReason = _stopReason ?? "Aborted";

            var activeNode = callStack.Count > 0 ? callStack.Peek().CurrentNode?.Id : LatestSnapshot.ActiveNodeId;
            PublishTerminalSnapshot(runId, rootGraph, RunStatus.Aborted, activeNode, lastEdgeId, steps, stopReason, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, null, null, executedNodes.Count, traceBuffer, runLogs, isDryRun);
        }
        catch (Exception ex)
        {
            var activeNode = callStack.Count > 0 ? callStack.Peek().CurrentNode?.Id : LatestSnapshot.ActiveNodeId;
            LogForRun("ERROR", activeNode, $"Unhandled exception: {ex.Message}");
            PublishTerminalSnapshot(runId, rootGraph, RunStatus.Faulted, activeNode, lastEdgeId, steps, ex.Message, rootFrame.Variables, nodePins, callStack, startedAtUtc, runStartTs, triggerSource, triggerId, activeNode, "UNHANDLED_EXCEPTION", executedNodes.Count, traceBuffer, runLogs, isDryRun);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_runCts, cts))
                    _runCts = null;
                _pauseTcs = null;
                _pauseReason = null;
                _stepMode = StepMode.None;
                _stepTargetDepth = 0;
                _currentDepth = 0;
                _stepArmOnAdvance = false;
                _stopReason = null;
                if (string.Equals(_activeRunId, runId, StringComparison.Ordinal))
                {
                    _activeRunId = null;
                    _activeRunLogs = null;
                }
            }

            cts.Dispose();
        }
    }

    private NodeResult? TryPushSubWorkflowFrame(
        Stack<ExecutionFrame> callStack,
        string callingNodeId,
        SubWorkflowCallRequest call,
        long startedTimestamp,
        Dictionary<string, WorkflowGraph> preResolvedGraphs,
        Dictionary<string, (WorkflowGraph Graph, CompiledGraphMetadata Metadata)> childGraphCache)
    {
        if (callStack.Count >= MaxCallDepth)
        {
            return NodeResult.Fault(
                "CALL_DEPTH_EXCEEDED",
                $"Maximum sub-workflow call depth ({MaxCallDepth}) exceeded while calling '{call.WorkflowId}'.");
        }

        if (_workflowResolver is null)
        {
            return NodeResult.Fault(
                "SUBWORKFLOW_RESOLVER_MISSING",
                $"Cannot resolve sub-workflow '{call.WorkflowId}' because no IWorkflowResolver was configured.");
        }

        if (!childGraphCache.TryGetValue(call.WorkflowId, out var cached))
        {
            if (!preResolvedGraphs.TryGetValue(call.WorkflowId, out var childGraph))
                childGraph = _workflowResolver.Get(call.WorkflowId);
            if (childGraph is null)
            {
                return NodeResult.Fault(
                    "SUBWORKFLOW_NOT_FOUND",
                    $"Sub-workflow '{call.WorkflowId}' was not found.");
            }

            // Validate child graph structure and node types (allow dynamic recursion to hit MaxCallDepth cleanly).
            var validationErrors = WorkflowValidator.ValidateForRun(childGraph, _registry, resolver: null)
                .Where(static i => i.Severity == ValidationSeverity.Error)
                .Select(static i => i.Message)
                .ToList();
            if (validationErrors.Count > 0)
            {
                return NodeResult.Fault(
                    "SUBWORKFLOW_INVALID",
                    $"Sub-workflow '{call.WorkflowId}' failed validation: {string.Join("; ", validationErrors)}");
            }

            cached = (childGraph, CompiledGraphMetadata.Build(childGraph));
            childGraphCache[call.WorkflowId] = cached;
        }

        var childFrame = ExecutionFrame.Create(
            cached.Graph,
            call.InputVariables,
            depth: callStack.Count,
            startedTimestamp: startedTimestamp,
            callingNodeId: callingNodeId,
            outputBindings: call.OutputBindings,
            prebuiltMetadata: cached.Metadata);

        callStack.Push(childFrame);
        return null;
    }

    private sealed class RunScopedWorkflowResolver(
        IWorkflowResolver inner,
        Dictionary<string, WorkflowGraph> resolved) : IWorkflowResolver
    {
        public WorkflowGraph? Get(string id)
        {
            if (resolved.TryGetValue(id, out var cached))
                return cached;

            var graph = inner.Get(id);
            if (graph is not null)
                resolved[id] = graph;
            return graph;
        }
    }

    private static bool AdvanceFrameOnPort(ExecutionFrame frame, string fromNodeId, string port, ref string? lastEdgeId)
    {
        if (frame.EdgesBySource.TryGetValue((fromNodeId, port), out var nextEdge) &&
            frame.NodesById.TryGetValue(nextEdge.ToNode, out var nextNode))
        {
            frame.LastEdgeId = nextEdge.Id;
            frame.LastSourceNodeId = nextEdge.FromNode;
            frame.LastSourcePort = nextEdge.FromPort;
            if (frame.Depth == 0)
                lastEdgeId = nextEdge.Id;
            frame.CurrentNode = nextNode;
            return true;
        }

        frame.LastSourceNodeId = null;
        frame.LastSourcePort = null;
        frame.CurrentNode = null;
        return false;
    }

    private bool TryRouteFaultAcrossFrames(
        Stack<ExecutionFrame> callStack,
        string faultingNodeId,
        string errorCode,
        string errorMessage,
        ref string? lastEdgeId,
        Action<string, string?, string> log)
    {
        if (callStack.Count == 0)
            return false;

        // Inspect from top of stack downwards first so uncaught faults keep the full CallStack intact.
        var frames = callStack.ToArray(); // index 0 = top (deepest), frames[^1] = root
        var probeNodeId = faultingNodeId;
        var catchIndex = -1;
        WorkflowEdge? catchEdge = null;
        WorkflowNode? catchNext = null;

        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            if (frame.EdgesBySource.TryGetValue((probeNodeId, "exec.error"), out var errEdge) &&
                frame.NodesById.TryGetValue(errEdge.ToNode, out var errNext))
            {
                catchIndex = i;
                catchEdge = errEdge;
                catchNext = errNext;
                break;
            }

            if (i + 1 < frames.Length)
                probeNodeId = frame.CallingNodeId!;
        }

        if (catchIndex < 0)
        {
            // No handler caught the fault: mark each ancestor frame's calling node faulted,
            // while keeping all nested frames on callStack so PublishTerminalSnapshot reports full CallStack context.
            for (var i = 0; i + 1 < frames.Length; i++)
            {
                var child = frames[i];
                var parent = frames[i + 1];
                if (!string.IsNullOrEmpty(child.CallingNodeId))
                {
                    var elapsed = Math.Round(_time.GetElapsedTime(child.StartedTimestamp).TotalMilliseconds, 1);
                    parent.NodePins[child.CallingNodeId] = new NodePinSnapshot(
                        child.CallingNodeId, "faulted", elapsed,
                        new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                        {
                            ["workflowId"] = WorkflowValue.FromString(child.Graph.Id)
                        },
                        errorCode, errorMessage);
                }
            }
            return false;
        }

        // Unwind child frames down to the catching frame.
        for (var p = 0; p < catchIndex; p++)
        {
            var popped = callStack.Pop();
            var parent = callStack.Peek();
            if (!string.IsNullOrEmpty(popped.CallingNodeId))
            {
                var elapsed = Math.Round(_time.GetElapsedTime(popped.StartedTimestamp).TotalMilliseconds, 1);
                parent.NodePins[popped.CallingNodeId] = new NodePinSnapshot(
                    popped.CallingNodeId, "faulted", elapsed,
                    new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString(popped.Graph.Id)
                    },
                    errorCode, errorMessage);
            }
        }

        var catchingFrame = callStack.Peek();
        catchingFrame.Variables["lastErrorCode"] = WorkflowValue.FromString(errorCode);
        catchingFrame.Variables["lastErrorMessage"] = WorkflowValue.FromString(errorMessage);
        catchingFrame.LastEdgeId = catchEdge!.Id;
        catchingFrame.LastSourceNodeId = catchEdge.FromNode;
        catchingFrame.LastSourcePort = catchEdge.FromPort;
        if (catchingFrame.Depth == 0)
            lastEdgeId = catchEdge.Id;
        catchingFrame.CurrentNode = catchNext!;
        log("WARN", catchNext!.Id, $"Routed fault to OnError handler '{catchNext.Id}'.");
        return true;
    }

    private string ResolvePrimaryBypassPort(ExecutionFrame frame, WorkflowNode node)
    {
        if (frame.EdgesBySource.ContainsKey((node.Id, "exec.out")))
            return "exec.out";

        if (_registry.TryGet(node.Type, out var handler))
        {
            foreach (var port in handler.Definition.ExecOutputs)
            {
                if (!string.Equals(port.Id, "exec.error", StringComparison.Ordinal) &&
                    frame.EdgesBySource.ContainsKey((node.Id, port.Id)))
                {
                    return port.Id;
                }
            }
        }

        foreach (var edge in frame.Graph.Edges)
        {
            if (string.Equals(edge.FromNode, node.Id, StringComparison.Ordinal) &&
                !string.Equals(edge.FromPort, "exec.error", StringComparison.Ordinal))
            {
                return edge.FromPort;
            }
        }

        return "exec.out";
    }

    private async Task<NodeResult> ExecuteWithResilienceAsync(
        INodeHandler handler,
        NodeExecutionContext ctx,
        NodeResilienceConfig resilience,
        Action<string, string?, string> log,
        CancellationToken runCt,
        bool isDryRun = false)
    {
        var maxAttempts = Math.Max(1, resilience.MaxRetries + 1);
        NodeResult lastFault = NodeResult.Fault("UNKNOWN", "Execution did not return a result.");

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            runCt.ThrowIfCancellationRequested();

            if (ctx.Game is DryRunGameGateway dryGateway)
                dryGateway.BeginNodeStep();

            // Capture a fresh lock-free pre-action baseline per attempt when completion polling is enabled.
            WorkflowValue? beforeBaseline = !isDryRun && ctx.Node.Completion is { Enabled: true }
                ? PreActionBaseline.Capture(_game.LatestSnapshot).ToWorkflowValue()
                : null;

            using var timeoutCts = resilience.TimeoutMs > 0
                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(resilience.TimeoutMs), _time)
                : null;
            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(runCt, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(runCt);

            try
            {
                var result = await handler.ExecuteAsync(ctx, linkedCts.Token).ConfigureAwait(false);
                if (result.Kind == NodeOutcomeKind.Return)
                    return result;

                if (result.Kind == NodeOutcomeKind.Next)
                {
                    if (ctx.Node.Completion is { Enabled: true } comp && result.SubWorkflowCall is null)
                    {
                        if (isDryRun)
                        {
                            log("INFO", ctx.Node.Id, $"[DRY-RUN] Simulated Wait for Completion pass (preset='{comp.Preset}').");
                            return WithCompletionOutputs(result, waitMs: 0, polls: 1, timedOut: false);
                        }

                        result = await WaitForCompletionAsync(
                            ctx,
                            comp,
                            result,
                            beforeBaseline ?? WorkflowValue.Null,
                            timeoutCts,
                            linkedCts.Token,
                            log,
                            runCt).ConfigureAwait(false);

                        if (result.Kind == NodeOutcomeKind.Next)
                            return result;

                        if (string.Equals(result.ErrorCode, "INVALID_COMPLETION_CONFIG", StringComparison.Ordinal))
                            return result;

                        lastFault = result;
                    }
                    else
                    {
                        return result;
                    }
                }
                else
                {
                    lastFault = result;
                }
            }
            catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !runCt.IsCancellationRequested)
            {
                lastFault = NodeResult.Fault("TIMEOUT", $"Node '{ctx.Node.Id}' timed out after {resilience.TimeoutMs}ms.");
            }
            catch (ExpressionException ex)
            {
                return NodeResult.Fault("EXPRESSION_ERROR", ex.Message);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastFault = NodeResult.Fault("NODE_EXCEPTION", ex.Message);
            }

            if (attempt < maxAttempts)
            {
                var delay = Math.Max(50, resilience.RetryDelayMs);
                log("WARN", ctx.Node.Id, $"Attempt {attempt}/{maxAttempts} failed ({lastFault.ErrorCode}); retrying in {delay}ms.");
                await Task.Delay(TimeSpan.FromMilliseconds(delay), _time, runCt).ConfigureAwait(false);
            }
        }

        return lastFault;
    }

    private async Task<NodeResult> WaitForCompletionAsync(
        NodeExecutionContext ctx,
        NodeCompletionConfig comp,
        NodeResult actionResult,
        WorkflowValue beforeBaseline,
        CancellationTokenSource? outerTimeoutCts,
        CancellationToken outerLinkedCt,
        Action<string, string?, string> log,
        CancellationToken runCt)
    {
        var exprCtx = ctx.CreateExpressionContext(beforeBaseline);

        var target = NodeCompletionPresets.RequiresPresetTarget(comp.Preset) ? comp.PresetTarget : null;
        if (!string.IsNullOrWhiteSpace(target) && target.Contains("{{", StringComparison.Ordinal))
        {
            target = await _expressions.RenderTemplateAsync(target, exprCtx, outerLinkedCt).ConfigureAwait(false);
        }

        if (!NodeCompletionPresets.TryResolveExpression(comp.Preset, target, comp.Condition, out var effectiveExpr, out var resolveError))
        {
            return NodeResult.Fault("INVALID_COMPLETION_CONFIG", resolveError ?? "Invalid completion condition configuration.");
        }

        var pollIntervalMs = Math.Clamp(comp.PollIntervalMs, NodeCompletionPresets.MinPollIntervalMs, NodeCompletionPresets.MaxPollIntervalMs);
        var stableForMs = Math.Max(0, comp.StableForMs);
        var onTimeout = NodeCompletionPresets.NormalizeOnTimeout(comp.OnTimeout);
        var waitStartTs = _time.GetTimestamp();
        long? trueSinceTs = null;
        var polls = 0;

        using var compTimeoutCts = comp.TimeoutMs > 0
            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(comp.TimeoutMs), _time)
            : null;
        using var compLinkedCts = compTimeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(outerLinkedCt, compTimeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(outerLinkedCt);
        var compCt = compLinkedCts.Token;

        try
        {
            while (true)
            {
                compCt.ThrowIfCancellationRequested();
                polls++;
                var value = await _expressions.EvaluateAsync(effectiveExpr, exprCtx, compCt).ConfigureAwait(false);

                if (value.AsBool())
                {
                    if (stableForMs <= 0)
                    {
                        var waitMs = Math.Round(_time.GetElapsedTime(waitStartTs).TotalMilliseconds, 1);
                        return WithCompletionOutputs(actionResult, waitMs, polls, timedOut: false);
                    }

                    if (trueSinceTs is null)
                    {
                        trueSinceTs = _time.GetTimestamp();
                    }
                    else
                    {
                        var stableElapsedMs = _time.GetElapsedTime(trueSinceTs.Value).TotalMilliseconds;
                        if (stableElapsedMs >= stableForMs)
                        {
                            var waitMs = Math.Round(_time.GetElapsedTime(waitStartTs).TotalMilliseconds, 1);
                            return WithCompletionOutputs(actionResult, waitMs, polls, timedOut: false);
                        }
                    }
                }
                else
                {
                    trueSinceTs = null;
                }

                var delayMs = pollIntervalMs;
                if (trueSinceTs is { } sinceTs)
                {
                    var remainingStable = stableForMs - _time.GetElapsedTime(sinceTs).TotalMilliseconds;
                    delayMs = Math.Min(pollIntervalMs, Math.Max(1, (int)Math.Ceiling(remainingStable)));
                }

                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _time, compCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!runCt.IsCancellationRequested &&
            (compTimeoutCts is { IsCancellationRequested: true } || outerTimeoutCts is { IsCancellationRequested: true }))
        {
            var waitMs = Math.Round(_time.GetElapsedTime(waitStartTs).TotalMilliseconds, 1);
            if (string.Equals(onTimeout, "continue", StringComparison.Ordinal))
            {
                log("WARN", ctx.Node.Id, $"Completion condition '{effectiveExpr}' timed out after {waitMs:0.#}ms ({polls} polls); continuing (onTimeout=continue).");
                return WithCompletionOutputs(actionResult, waitMs, polls, timedOut: true);
            }

            var faultOutputs = BuildCompletionOutputs(actionResult.Outputs, waitMs, polls, timedOut: true);
            return NodeResult.Fault(
                "COMPLETION_TIMEOUT",
                $"Node '{ctx.Node.Id}' completion condition '{effectiveExpr}' timed out after {waitMs:0.#}ms ({polls} polls).",
                faultOutputs);
        }
    }

    private static Dictionary<string, WorkflowValue> BuildCompletionOutputs(
        IReadOnlyDictionary<string, WorkflowValue>? existing,
        double waitMs,
        int polls,
        bool timedOut)
    {
        var merged = existing is not null
            ? new Dictionary<string, WorkflowValue>(existing, StringComparer.Ordinal)
            : new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        merged["_completionWaitMs"] = WorkflowValue.FromDouble(waitMs);
        merged["_completionPolls"] = WorkflowValue.FromInt(polls);
        if (timedOut)
            merged["_completionTimedOut"] = WorkflowValue.FromBool(true);
        return merged;
    }

    private static NodeResult WithCompletionOutputs(NodeResult actionResult, double waitMs, int polls, bool timedOut)
        => actionResult with
        {
            Outputs = BuildCompletionOutputs(actionResult.Outputs, waitMs, polls, timedOut)
        };

    private async Task WaitIfPausedOrBreakpointAsync(
        string runId,
        WorkflowGraph rootGraph,
        ExecutionFrame frame,
        string nodeId,
        string? lastEdgeId,
        int steps,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins,
        Stack<ExecutionFrame> callStack,
        DateTimeOffset startedAtUtc,
        long runStartTs,
        bool isDryRun,
        CancellationToken ct)
    {
        Task<bool>? waitTask = null;
        RunSnapshot? pausedSnapshot = null;
        long pausedSeq = 0;

        lock (_gate)
        {
            _currentDepth = frame.Depth;

            if (_pauseTcs is null)
            {
                if (MatchesBreakpointLocked(frame, nodeId))
                {
                    _stepMode = StepMode.None;
                    _stepArmOnAdvance = false;
                    _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pauseReason = $"Breakpoint hit on '{nodeId}'";
                }
                else if (_stepArmOnAdvance && ShouldPauseForStepLocked(frame.Depth))
                {
                    var stepReason = _stepMode switch
                    {
                        StepMode.Into => "Stepped into",
                        StepMode.Out => "Stepped out",
                        _ => "Stepped"
                    };
                    _stepMode = StepMode.None;
                    _stepArmOnAdvance = false;
                    _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pauseReason = stepReason;
                }
            }

            if (_pauseTcs is not null)
            {
                waitTask = _pauseTcs.Task;
                pausedSnapshot = CreateRunningSnapshotLocked(
                    runId,
                    rootGraph,
                    RunStatus.Paused,
                    nodeId,
                    lastEdgeId,
                    steps,
                    _pauseReason ?? "Paused",
                    variables,
                    nodePins,
                    callStack,
                    startedAtUtc,
                    runStartTs,
                    isDryRun);
                pausedSeq = ++_snapshotSeq;
                Volatile.Write(ref _latestSnapshot, pausedSnapshot);
            }
        }

        if (pausedSnapshot is not null)
            NotifySnapshotChanged(pausedSnapshot, pausedSeq);

        if (waitTask is not null)
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private bool MatchesBreakpointLocked(ExecutionFrame frame, string nodeId)
    {
        // Workflow-scoped breakpoint: "workflowId:nodeId" matches at any depth.
        if (_breakpoints.Contains($"{frame.Graph.Id}:{nodeId}"))
            return true;

        // Unqualified bare "nodeId" matches root frame (Depth == 0) only so child node IDs never collide.
        return frame.Depth == 0 && _breakpoints.Contains(nodeId);
    }

    private bool ShouldPauseForStepLocked(int depth)
        => _stepMode switch
        {
            StepMode.Into => true,
            StepMode.Over => depth <= _stepTargetDepth,
            StepMode.Out => depth < _stepTargetDepth,
            _ => false
        };

    private void ArmStepGate()
    {
        lock (_gate)
        {
            if (_stepMode != StepMode.None)
                _stepArmOnAdvance = true;
        }
    }

    private RunSnapshot CreateRunningSnapshotLocked(
        string runId,
        WorkflowGraph rootGraph,
        RunStatus status,
        string? activeNodeId,
        string? lastEdgeId,
        int steps,
        string? reason,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins,
        Stack<ExecutionFrame> callStack,
        DateTimeOffset startedAtUtc,
        long runStartTs,
        bool isDryRun)
    {
        var elapsedMs = Math.Round(_time.GetElapsedTime(runStartTs).TotalMilliseconds, 1);
        var stackSnapshot = BuildCallStackSnapshot(callStack);
        var activeNodeLabel = ResolveActiveNodeLabel(callStack, activeNodeId);
        _currentDepth = callStack.Count > 0 ? callStack.Peek().Depth : 0;
        var rootVarsSnapshot = stackSnapshot.Count > 0 && stackSnapshot[0].Variables is { } sv
            ? sv
            : new Dictionary<string, WorkflowValue>(variables, StringComparer.Ordinal);
        var rootPinsSnapshot = stackSnapshot.Count > 0 && stackSnapshot[0].NodePins is { } sp
            ? sp
            : new Dictionary<string, NodePinSnapshot>(nodePins, StringComparer.Ordinal);

        return new RunSnapshot(
            RunId: runId,
            WorkflowId: rootGraph.Id,
            WorkflowName: rootGraph.Name,
            Status: status,
            ActiveNodeId: activeNodeId,
            LastEdgeId: lastEdgeId,
            StepsExecuted: steps,
            StatusReason: reason,
            Variables: rootVarsSnapshot,
            NodePins: rootPinsSnapshot,
            Breakpoints: GetBreakpointsSnapshotLocked(),
            CallStack: stackSnapshot,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: null,
            ElapsedMs: elapsedMs,
            ActiveNodeLabel: activeNodeLabel,
            IsDryRun: isDryRun);
    }

    private void PublishRunningSnapshot(
        string runId,
        WorkflowGraph rootGraph,
        RunStatus status,
        string? activeNodeId,
        string? lastEdgeId,
        int steps,
        string? reason,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins,
        Stack<ExecutionFrame> callStack,
        DateTimeOffset startedAtUtc,
        long runStartTs,
        bool isDryRun = false)
    {
        RunSnapshot snapshot;
        long seq;

        lock (_gate)
        {
            if (status == RunStatus.Running && _pauseTcs is not null)
            {
                status = RunStatus.Paused;
                reason = _pauseReason ?? reason;
            }

            snapshot = CreateRunningSnapshotLocked(
                runId,
                rootGraph,
                status,
                activeNodeId,
                lastEdgeId,
                steps,
                reason,
                variables,
                nodePins,
                callStack,
                startedAtUtc,
                runStartTs,
                isDryRun);
            seq = ++_snapshotSeq;
            Volatile.Write(ref _latestSnapshot, snapshot);
        }

        NotifySnapshotChanged(snapshot, seq);
    }

    private void PublishTerminalSnapshot(
        string runId,
        WorkflowGraph rootGraph,
        RunStatus status,
        string? activeNodeId,
        string? lastEdgeId,
        int steps,
        string? reason,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins,
        Stack<ExecutionFrame> callStack,
        DateTimeOffset startedAtUtc,
        long runStartTs,
        string triggerSource,
        string? triggerId,
        string? failedNodeId,
        string? errorCode,
        int nodeCount,
        BoundedHeadTailBuffer<ExecutionStepTrace> traceBuffer,
        BoundedHeadTailBuffer<RunLogEntry> runLogs,
        bool isDryRun = false)
    {
        var finishedAtUtc = _time.GetUtcNow();
        var durationMs = Math.Round(_time.GetElapsedTime(runStartTs).TotalMilliseconds, 1);
        var stackSnapshot = BuildCallStackSnapshot(callStack);
        var varsSnapshot = stackSnapshot.Count > 0 && stackSnapshot[0].Variables is { } sv
            ? sv
            : new Dictionary<string, WorkflowValue>(variables, StringComparer.Ordinal);
        var pinsSnapshot = stackSnapshot.Count > 0 && stackSnapshot[0].NodePins is { } sp
            ? sp
            : new Dictionary<string, NodePinSnapshot>(nodePins, StringComparer.Ordinal);
        var activeNodeLabel = ResolveActiveNodeLabel(callStack, activeNodeId);
        RunSnapshot snapshot;
        long seq;

        lock (_gate)
        {
            snapshot = new RunSnapshot(
                RunId: runId,
                WorkflowId: rootGraph.Id,
                WorkflowName: rootGraph.Name,
                Status: status,
                ActiveNodeId: activeNodeId,
                LastEdgeId: lastEdgeId,
                StepsExecuted: steps,
                StatusReason: reason,
                Variables: varsSnapshot,
                NodePins: pinsSnapshot,
                Breakpoints: GetBreakpointsSnapshotLocked(),
                CallStack: stackSnapshot,
                StartedAtUtc: startedAtUtc,
                FinishedAtUtc: finishedAtUtc,
                ElapsedMs: durationMs,
                ActiveNodeLabel: activeNodeLabel,
                IsDryRun: isDryRun);

            seq = ++_snapshotSeq;
            Volatile.Write(ref _latestSnapshot, snapshot);
        }

        var logsArray = runLogs.ToArray();
        var traceArray = traceBuffer.ToArray();
        var summary = new RunSummary(
            RunId: runId,
            WorkflowId: rootGraph.Id,
            WorkflowName: rootGraph.Name,
            Status: status,
            StatusReason: reason,
            StepsExecuted: steps,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: finishedAtUtc,
            DurationMs: durationMs,
            TriggerSource: triggerSource,
            TriggerId: triggerId,
            FailedNodeId: failedNodeId,
            ErrorCode: errorCode,
            NodeCount: nodeCount,
            LogCount: logsArray.Length,
            LogsTruncated: runLogs.IsTruncated,
            TraceTruncated: traceBuffer.IsTruncated);

        _recentRuns.Enqueue(summary);
        while (_recentRuns.Count > MaxRunHistory)
            _recentRuns.TryDequeue(out _);

        var detail = ExecutionHistorySanitizer.SanitizeDetail(new RunHistoryDetail(
            Summary: summary,
            Trace: traceArray,
            Logs: logsArray,
            NodePins: pinsSnapshot,
            FinalVariables: varsSnapshot,
            CallStack: stackSnapshot,
            TraceTruncated: traceBuffer.IsTruncated,
            LogsTruncated: runLogs.IsTruncated));

        try
        {
            _historyStore?.Record(detail);
        }
        catch
        {
            // Never let history store faults interrupt runner completion.
        }

        NotifyRunCompleted(detail);
        NotifySnapshotChanged(snapshot, seq);
    }

    private void NotifyRunCompleted(RunHistoryDetail detail)
    {
        var handlers = RunCompleted;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RunHistoryDetail>)d)(detail);
            }
            catch
            {
                // Isolate subscriber exceptions from runner finalization.
            }
        }
    }

    private static string FormatNodeLabel(WorkflowNode node)
        => string.IsNullOrWhiteSpace(node.Label) ? node.Type : node.Label.Trim();

    private static string? ResolveActiveNodeLabel(Stack<ExecutionFrame> callStack, string? activeNodeId)
    {
        if (string.IsNullOrEmpty(activeNodeId))
            return null;

        if (callStack.Count > 0)
        {
            var top = callStack.Peek();
            if (top.CurrentNode is { } current && string.Equals(current.Id, activeNodeId, StringComparison.Ordinal))
                return FormatNodeLabel(current);
            if (top.NodesById.TryGetValue(activeNodeId, out var matched))
                return FormatNodeLabel(matched);
        }

        return activeNodeId;
    }

    private readonly struct WatchdogStateSignature : IEquatable<WatchdogStateSignature>
    {
        private readonly uint _territoryType;
        private readonly long _gil;
        private readonly int _leveAllowances;
        private readonly int _acceptedLeveQuests;
        private readonly IReadOnlySet<string>? _visibleAddons;

        public WatchdogStateSignature(GameStateSnapshot snap)
        {
            _territoryType = snap.TerritoryType;
            _gil = snap.Gil;
            _leveAllowances = snap.LeveAllowances;
            _acceptedLeveQuests = snap.AcceptedLeveQuests;
            _visibleAddons = snap.VisibleAddons;
        }

        public bool Equals(WatchdogStateSignature other)
        {
            if (_territoryType != other._territoryType ||
                _gil != other._gil ||
                _leveAllowances != other._leveAllowances ||
                _acceptedLeveQuests != other._acceptedLeveQuests)
            {
                return false;
            }

            if (ReferenceEquals(_visibleAddons, other._visibleAddons))
                return true;

            if (_visibleAddons is null || other._visibleAddons is null || _visibleAddons.Count != other._visibleAddons.Count)
                return false;

            foreach (var addon in _visibleAddons)
            {
                if (!other._visibleAddons.Contains(addon))
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is WatchdogStateSignature other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(_territoryType, _gil, _leveAllowances, _acceptedLeveQuests, _visibleAddons?.Count ?? 0);
    }

    private static IReadOnlyList<ExecutionFrameSnapshot> BuildCallStackSnapshot(Stack<ExecutionFrame> callStack)
    {
        if (callStack.Count == 0)
            return [];

        // Stack enumerates top-to-bottom; reverse so index 0 is root (depth 0) and last is active frame.
        var arr = new ExecutionFrameSnapshot[callStack.Count];
        var idx = callStack.Count - 1;
        foreach (var frame in callStack)
            arr[idx--] = frame.ToSnapshot();
        return arr;
    }

    private IReadOnlyList<string> GetBreakpointsSnapshotLocked()
        => _cachedBreakpoints;

    private void NotifySnapshotChanged(RunSnapshot snapshot, long seq)
    {
        lock (_snapshotNotifyGate)
        {
            if (seq < _lastNotifiedSnapshotSeq)
                return;

            _lastNotifiedSnapshotSeq = seq;

            var handlers = SnapshotChanged;
            if (handlers is null) return;

            foreach (var d in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<RunSnapshot>)d)(snapshot);
                }
                catch
                {
                    // Isolate subscriber exceptions so UI/bridge bugs never crash the runner loop.
                }
            }
        }
    }

    private void AppendLog(
        string level,
        string? nodeId,
        string message,
        string? runId,
        BoundedHeadTailBuffer<RunLogEntry>? explicitRunLogs = null,
        bool alwaysEmit = false)
    {
        var minSeverity = (LogSeverity)Volatile.Read(ref _minLogSeverity);
        var entrySeverity = LogLevelFilter.ParseEntrySeverity(level);
        if (!LogLevelFilter.ShouldEmit(entrySeverity, minSeverity, alwaysEmit))
            return;

        var entry = new RunLogEntry(_time.GetUtcNow(), LogLevelFilter.FormatEntryLevel(entrySeverity), nodeId, message, runId);
        _logs.Enqueue(entry);
        while (_logs.Count > MaxLogEntries)
            _logs.TryDequeue(out _);

        var targetRunLogs = explicitRunLogs;
        if (targetRunLogs is null && !string.IsNullOrEmpty(runId))
        {
            lock (_gate)
            {
                if (string.Equals(_activeRunId, runId, StringComparison.Ordinal))
                    targetRunLogs = _activeRunLogs;
            }
        }
        targetRunLogs?.Add(entry);

        var handlers = LogAdded;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RunLogEntry>)d)(entry);
            }
            catch
            {
                // Isolate log subscriber exceptions from runner execution.
            }
        }
    }

    private sealed class BoundedHeadTailBuffer<T>
    {
        private const int HeadCount = 50;
        private readonly object _lock = new();
        private readonly int _headLimit;
        private readonly int _tailLimit;
        private readonly List<T> _head = [];
        private readonly Queue<T> _tail = new();
        private bool _truncated;

        public BoundedHeadTailBuffer(int capacity)
        {
            var safeCap = Math.Max(1, capacity);
            _headLimit = Math.Min(HeadCount, safeCap);
            _tailLimit = Math.Max(0, safeCap - _headLimit);
        }

        public bool IsTruncated
        {
            get { lock (_lock) return _truncated; }
        }

        public void Add(T item)
        {
            lock (_lock)
            {
                if (_head.Count < _headLimit)
                {
                    _head.Add(item);
                    return;
                }

                if (_tailLimit == 0)
                {
                    _truncated = true;
                    return;
                }

                if (_tail.Count >= _tailLimit)
                {
                    _tail.Dequeue();
                    _truncated = true;
                }

                _tail.Enqueue(item);
            }
        }

        public T[] ToArray()
        {
            lock (_lock)
            {
                var result = new T[_head.Count + _tail.Count];
                _head.CopyTo(result, 0);
                _tail.CopyTo(result, _head.Count);
                return result;
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? ctsToDispose = null;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop("Runner disposed");

        lock (_gate)
        {
            // Only dispose _runCts here if no active worker task exists to own disposal in its finally block.
            if (_runTask is null || _runTask.IsCompleted)
            {
                ctsToDispose = _runCts;
                _runCts = null;
            }
        }

        ctsToDispose?.Dispose();
    }
}
