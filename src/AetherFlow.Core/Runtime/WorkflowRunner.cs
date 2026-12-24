using System.Collections.Concurrent;
using System.Diagnostics;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Off-thread asynchronous workflow runner. All graph traversal, loop evaluation, expressions,
/// waits, and debugging run on a background Task — never blocking FFXIV's IFramework.Update thread.
/// </summary>
public sealed class WorkflowRunner : IDisposable
{
    private const int MaxLogEntries = 250;
    private const int MaxGlobalStepsPerRun = 50_000;

    private readonly INodeRegistry _registry;
    private readonly IGameGateway _game;
    private readonly ExpressionEvaluator _expressions;
    private readonly TimeProvider _time;

    private readonly object _gate = new();
    private readonly HashSet<string> _breakpoints = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<RunLogEntry> _logs = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private TaskCompletionSource<bool>? _pauseTcs;
    private bool _stepOnce;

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
        Breakpoints: []);

    public WorkflowRunner(
        INodeRegistry registry,
        IGameGateway game,
        ExpressionEvaluator? expressions = null,
        TimeProvider? time = null)
    {
        _registry = registry;
        _game = game;
        _expressions = expressions ?? new ExpressionEvaluator();
        _time = time ?? TimeProvider.System;
    }

    public event Action<RunSnapshot>? SnapshotChanged;
    public event Action<RunLogEntry>? LogAdded;

    public RunSnapshot LatestSnapshot => Volatile.Read(ref _latestSnapshot);

    public IReadOnlyList<RunLogEntry> RecentLogs => _logs.ToArray();

    public Task? ActiveRunTask
    {
        get { lock (_gate) return _runTask; }
    }

    public void SetBreakpoints(IEnumerable<string> nodeIds)
    {
        lock (_gate)
        {
            _breakpoints.Clear();
            foreach (var id in nodeIds)
                if (!string.IsNullOrWhiteSpace(id))
                    _breakpoints.Add(id);
        }

        PublishSnapshot(LatestSnapshot with { Breakpoints = GetBreakpointsSnapshot() });
    }

    public Task StartAsync(WorkflowGraph graph, IReadOnlyDictionary<string, WorkflowValue>? variableOverrides = null)
    {
        var errors = graph.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException("Workflow validation failed: " + string.Join("; ", errors));

        CancellationTokenSource cts;
        Task runTask;
        lock (_gate)
        {
            if (_runTask is { IsCompleted: false })
                throw new InvalidOperationException("A workflow is already running. Stop it before starting another.");

            _runCts?.Dispose();
            cts = new CancellationTokenSource();
            _runCts = cts;
            _pauseTcs = null;
            _stepOnce = false;

            runTask = Task.Run(() => ExecuteGraphLoopAsync(graph, variableOverrides, cts.Token), cts.Token);
            _runTask = runTask;
        }

        return runTask;
    }

    public void Pause(string reason = "Paused by user")
    {
        lock (_gate)
        {
            if (_runTask is null || _runTask.IsCompleted) return;
            _pauseTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stepOnce = false;
        }

        PublishSnapshot(LatestSnapshot with { Status = RunStatus.Paused, StatusReason = reason });
        AppendLog("INFO", LatestSnapshot.ActiveNodeId, reason);
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? toRelease;
        lock (_gate)
        {
            _stepOnce = false;
            toRelease = _pauseTcs;
            _pauseTcs = null;
        }

        if (toRelease is not null)
        {
            PublishSnapshot(LatestSnapshot with { Status = RunStatus.Running, StatusReason = null });
            toRelease.TrySetResult(true);
        }
    }

    public void StepOver()
    {
        TaskCompletionSource<bool>? toRelease;
        lock (_gate)
        {
            if (_runTask is null || _runTask.IsCompleted) return;
            _stepOnce = true;
            toRelease = _pauseTcs;
            _pauseTcs = null;
        }

        if (toRelease is not null)
        {
            PublishSnapshot(LatestSnapshot with { Status = RunStatus.Running, StatusReason = "Stepping" });
            toRelease.TrySetResult(true);
        }
    }

    public void Stop(string reason = "Stopped by user")
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? pauseTcs;
        lock (_gate)
        {
            cts = _runCts;
            pauseTcs = _pauseTcs;
            _pauseTcs = null;
        }

        AppendLog("WARN", LatestSnapshot.ActiveNodeId, reason);
        pauseTcs?.TrySetCanceled();
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task ExecuteGraphLoopAsync(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowValue>? variableOverrides,
        CancellationToken ct)
    {
        var runId = Guid.NewGuid().ToString("N")[..10];
        var variables = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, v) in graph.Variables)
            variables[k] = v.Default;
        if (variableOverrides is not null)
            foreach (var (k, v) in variableOverrides)
                variables[k] = v;

        var nodesById = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var edgesBySource = graph.Edges
            .GroupBy(e => (e.FromNode, e.FromPort))
            .ToDictionary(g => g.Key, g => g.First());

        var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal);
        var nodePins = new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal);
        var loopCounters = new Dictionary<string, int>(StringComparer.Ordinal);

        var currentNode = graph.Nodes.First(n => string.Equals(n.Type, "core.start", StringComparison.Ordinal));
        var steps = 0;
        string? lastEdgeId = null;

        AppendLog("INFO", currentNode.Id, $"Started workflow '{graph.Name}' (run {runId}).");
        PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Running, currentNode.Id, null, 0, null, variables, nodePins));

        try
        {
            while (currentNode is not null)
            {
                ct.ThrowIfCancellationRequested();

                if (++steps > MaxGlobalStepsPerRun)
                {
                    var msg = $"Aborted: exceeded safety cap of {MaxGlobalStepsPerRun} node transitions.";
                    AppendLog("ERROR", currentNode.Id, msg);
                    PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, msg, variables, nodePins));
                    return;
                }

                // Honor breakpoint or pause/step gate before executing this node
                await WaitIfPausedOrBreakpointAsync(runId, graph, currentNode.Id, lastEdgeId, steps, variables, nodePins, ct).ConfigureAwait(false);

                if (!_registry.TryGet(currentNode.Type, out var handler))
                {
                    var msg = $"Missing node handler for type '{currentNode.Type}'.";
                    nodePins[currentNode.Id] = new NodePinSnapshot(currentNode.Id, "faulted", 0, new Dictionary<string, WorkflowValue>(), "MISSING_NODE", msg);
                    AppendLog("ERROR", currentNode.Id, msg);
                    PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, msg, variables, nodePins));
                    return;
                }

                nodePins[currentNode.Id] = new NodePinSnapshot(currentNode.Id, "running", 0, new Dictionary<string, WorkflowValue>());
                PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Running, currentNode.Id, lastEdgeId, steps, null, variables, nodePins));

                var sw = Stopwatch.StartNew();
                var result = await ExecuteWithResilienceAsync(
                    handler,
                    new NodeExecutionContext(currentNode, _game, _expressions, _time, variables, nodeOutputs, loopCounters, AppendLog),
                    currentNode.Resilience,
                    ct).ConfigureAwait(false);
                sw.Stop();

                var outputs = result.Outputs ?? new Dictionary<string, WorkflowValue>();
                nodeOutputs[currentNode.Id] = outputs;

                if (result.Kind == NodeOutcomeKind.Fault)
                {
                    nodePins[currentNode.Id] = new NodePinSnapshot(
                        currentNode.Id, "faulted", Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                        outputs, result.ErrorCode, result.ErrorMessage);
                    AppendLog("ERROR", currentNode.Id, $"[{result.ErrorCode}] {result.ErrorMessage}");

                    if (edgesBySource.TryGetValue((currentNode.Id, "exec.error"), out var errEdge) &&
                        nodesById.TryGetValue(errEdge.ToNode, out var errNext))
                    {
                        variables["lastErrorCode"] = WorkflowValue.FromString(result.ErrorCode ?? "FAULT");
                        variables["lastErrorMessage"] = WorkflowValue.FromString(result.ErrorMessage ?? string.Empty);
                        lastEdgeId = errEdge.Id;
                        currentNode = errNext;
                        AppendLog("WARN", currentNode.Id, $"Routed fault to OnError handler '{currentNode.Id}'.");
                        await Task.Yield();
                        continue;
                    }

                    PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Faulted, currentNode.Id, lastEdgeId, steps, result.ErrorMessage ?? result.ErrorCode, variables, nodePins));
                    return;
                }

                nodePins[currentNode.Id] = new NodePinSnapshot(
                    currentNode.Id, "completed", Math.Round(sw.Elapsed.TotalMilliseconds, 1), outputs);

                var outPort = result.ExecOutPort ?? "exec.out";
                if (edgesBySource.TryGetValue((currentNode.Id, outPort), out var nextEdge) &&
                    nodesById.TryGetValue(nextEdge.ToNode, out var nextNode))
                {
                    lastEdgeId = nextEdge.Id;
                    currentNode = nextNode;

                    // If user clicked StepOver, arm pause before next node executes
                    ArmPauseIfStepOnce();
                    await Task.Yield();
                }
                else
                {
                    currentNode = null;
                }
            }

            AppendLog("INFO", null, $"Workflow '{graph.Name}' completed in {steps} step(s).");
            PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Completed, null, lastEdgeId, steps, "Completed", variables, nodePins));
        }
        catch (OperationCanceledException)
        {
            PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Aborted, LatestSnapshot.ActiveNodeId, lastEdgeId, steps, "Aborted", variables, nodePins));
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", LatestSnapshot.ActiveNodeId, $"Unhandled exception: {ex.Message}");
            PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Faulted, LatestSnapshot.ActiveNodeId, lastEdgeId, steps, ex.Message, variables, nodePins));
        }
    }

    private async Task<NodeResult> ExecuteWithResilienceAsync(
        INodeHandler handler,
        NodeExecutionContext ctx,
        NodeResilienceConfig resilience,
        CancellationToken runCt)
    {
        var maxAttempts = Math.Max(1, resilience.MaxRetries + 1);
        NodeResult lastFault = NodeResult.Fault("UNKNOWN", "Execution did not return a result.");

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            runCt.ThrowIfCancellationRequested();

            using var timeoutCts = resilience.TimeoutMs > 0
                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(resilience.TimeoutMs), _time)
                : null;
            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(runCt, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(runCt);

            try
            {
                var result = await handler.ExecuteAsync(ctx, linkedCts.Token).ConfigureAwait(false);
                if (result.Kind == NodeOutcomeKind.Next)
                    return result;

                lastFault = result;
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
                AppendLog("WARN", ctx.Node.Id, $"Attempt {attempt}/{maxAttempts} failed ({lastFault.ErrorCode}); retrying in {delay}ms.");
                await Task.Delay(TimeSpan.FromMilliseconds(delay), _time, runCt).ConfigureAwait(false);
            }
        }

        return lastFault;
    }

    private async Task WaitIfPausedOrBreakpointAsync(
        string runId,
        WorkflowGraph graph,
        string nodeId,
        string? lastEdgeId,
        int steps,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins,
        CancellationToken ct)
    {
        Task<bool>? waitTask = null;
        string? pauseReason = null;

        lock (_gate)
        {
            if (_breakpoints.Contains(nodeId) && !_stepOnce)
            {
                _pauseTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pauseReason = $"Breakpoint hit on '{nodeId}'";
            }

            if (_pauseTcs is not null)
                waitTask = _pauseTcs.Task;
        }

        if (waitTask is not null)
        {
            PublishSnapshot(BuildSnapshot(runId, graph, RunStatus.Paused, nodeId, lastEdgeId, steps, pauseReason ?? "Paused", variables, nodePins));
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void ArmPauseIfStepOnce()
    {
        lock (_gate)
        {
            if (_stepOnce)
            {
                _stepOnce = false;
                _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private RunSnapshot BuildSnapshot(
        string runId,
        WorkflowGraph graph,
        RunStatus status,
        string? activeNodeId,
        string? lastEdgeId,
        int steps,
        string? reason,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, NodePinSnapshot> nodePins)
        => new(
            RunId: runId,
            WorkflowId: graph.Id,
            WorkflowName: graph.Name,
            Status: status,
            ActiveNodeId: activeNodeId,
            LastEdgeId: lastEdgeId,
            StepsExecuted: steps,
            StatusReason: reason,
            Variables: new Dictionary<string, WorkflowValue>(variables, StringComparer.Ordinal),
            NodePins: new Dictionary<string, NodePinSnapshot>(nodePins, StringComparer.Ordinal),
            Breakpoints: GetBreakpointsSnapshot());

    private IReadOnlyList<string> GetBreakpointsSnapshot()
    {
        lock (_gate) return _breakpoints.OrderBy(static x => x, StringComparer.Ordinal).ToArray();
    }

    private void PublishSnapshot(RunSnapshot snapshot)
    {
        Volatile.Write(ref _latestSnapshot, snapshot);
        SnapshotChanged?.Invoke(snapshot);
    }

    private void AppendLog(string level, string? nodeId, string message)
    {
        var entry = new RunLogEntry(_time.GetUtcNow(), level, nodeId, message);
        _logs.Enqueue(entry);
        while (_logs.Count > MaxLogEntries)
            _logs.TryDequeue(out _);
        LogAdded?.Invoke(entry);
    }

    public void Dispose()
    {
        Stop("Runner disposed");
        lock (_gate)
        {
            _runCts?.Dispose();
            _runCts = null;
        }
    }
}
