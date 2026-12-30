using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public sealed class NodeExecutionContext
{
    private readonly Dictionary<string, WorkflowValue> _variables;
    private readonly Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>> _nodeOutputs;
    private readonly Dictionary<string, int> _loopCounters;
    private readonly Dictionary<string, object?> _loopState;
    private readonly Action<string, string?, string> _log;
    private readonly IReadOnlyDictionary<string, WorkflowValue>? _lastNodeOutputs;
    private readonly Action<WorkflowValue?, long?>? _setCurrentItem;
    private readonly Action<string, WorkflowValue, long>? _setScopedCurrentItem;
    private readonly Action<string>? _clearScopedCurrentItem;
    private WorkflowValue? _currentItem;
    private long? _currentIndex;
    private readonly WorkflowValue? _triggerValue;

    public NodeExecutionContext(
        WorkflowNode node,
        IGameGateway game,
        ExpressionEvaluator expressions,
        TimeProvider time,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>> nodeOutputs,
        Dictionary<string, int> loopCounters,
        Action<string, string?, string> log,
        Dictionary<string, object?>? loopState = null,
        IReadOnlyDictionary<string, WorkflowValue>? lastNodeOutputs = null,
        WorkflowValue? currentItem = null,
        long? currentIndex = null,
        Action<WorkflowValue?, long?>? setCurrentItem = null,
        WorkflowValue? triggerValue = null,
        Action<string, WorkflowValue, long>? setScopedCurrentItem = null,
        Action<string>? clearScopedCurrentItem = null)
    {
        Node = node;
        Game = game;
        Expressions = expressions;
        Time = time;
        _variables = variables;
        _nodeOutputs = nodeOutputs;
        _loopCounters = loopCounters;
        _loopState = loopState ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        _log = log;
        _lastNodeOutputs = lastNodeOutputs;
        _currentItem = currentItem;
        _currentIndex = currentIndex;
        _setCurrentItem = setCurrentItem;
        _triggerValue = triggerValue;
        _setScopedCurrentItem = setScopedCurrentItem;
        _clearScopedCurrentItem = clearScopedCurrentItem;
    }

    public WorkflowNode Node { get; }
    public IGameGateway Game { get; }
    public ExpressionEvaluator Expressions { get; }
    public TimeProvider Time { get; }
    public IReadOnlyDictionary<string, WorkflowValue> Variables => _variables;
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>> NodeOutputs => _nodeOutputs;
    public IReadOnlyDictionary<string, WorkflowValue>? LastNodeOutputs => _lastNodeOutputs;
    public WorkflowValue? TriggerValue => _triggerValue;
    public WorkflowValue? CurrentItem => _currentItem;
    public long? CurrentIndex => _currentIndex;

    public ExpressionContext CreateExpressionContext(
        WorkflowValue? before = null,
        WorkflowValue? itemOverride = null,
        long? indexOverride = null)
        => new(
            _variables,
            _nodeOutputs,
            Game,
            before,
            _lastNodeOutputs,
            itemOverride ?? _currentItem,
            indexOverride ?? _currentIndex,
            _triggerValue,
            Time);

    public async ValueTask<WorkflowValue> GetParamAsync(string key, WorkflowValue fallback, CancellationToken ct)
    {
        if (!Node.Config.TryGetValue(key, out var raw))
            return fallback;
        return await Expressions.ResolveValueAsync(raw, CreateExpressionContext(), ct).ConfigureAwait(false);
    }

    public async ValueTask<string> GetStringParamAsync(string key, string fallback, CancellationToken ct)
        => (await GetParamAsync(key, WorkflowValue.FromString(fallback), ct).ConfigureAwait(false)).AsString();

    public async ValueTask<long> GetIntParamAsync(string key, long fallback, CancellationToken ct)
        => (await GetParamAsync(key, WorkflowValue.FromInt(fallback), ct).ConfigureAwait(false)).AsInt(fallback);

    public async ValueTask<double> GetDoubleParamAsync(string key, double fallback, CancellationToken ct)
        => (await GetParamAsync(key, WorkflowValue.FromDouble(fallback), ct).ConfigureAwait(false)).AsDouble(fallback);

    public async ValueTask<bool> GetBoolParamAsync(string key, bool fallback, CancellationToken ct)
        => (await GetParamAsync(key, WorkflowValue.FromBool(fallback), ct).ConfigureAwait(false)).AsBool();

    public void SetVariable(string name, WorkflowValue value) => _variables[name] = value;

    public int GetLoopCount(string nodeId) => _loopCounters.TryGetValue(nodeId, out var c) ? c : 0;

    public void SetLoopCount(string nodeId, int count) => _loopCounters[nodeId] = count;

    public void ResetLoopCount(string nodeId) => _loopCounters.Remove(nodeId);

    public bool TryGetLoopState<T>(string nodeId, out T? state) where T : class
    {
        if (_loopState.TryGetValue(nodeId, out var obj) && obj is T typed)
        {
            state = typed;
            return true;
        }
        state = null;
        return false;
    }

    public void SetLoopState(string nodeId, object? state) => _loopState[nodeId] = state;

    public void ClearLoopState(string nodeId) => _loopState.Remove(nodeId);

    public void SetCurrentItem(WorkflowValue item, long index)
    {
        _currentItem = item;
        _currentIndex = index;
        if (_setScopedCurrentItem is not null)
            _setScopedCurrentItem(Node.Id, item, index);
        else
            _setCurrentItem?.Invoke(item, index);
    }

    public void ClearCurrentItem()
    {
        _currentItem = null;
        _currentIndex = null;
        if (_clearScopedCurrentItem is not null)
            _clearScopedCurrentItem(Node.Id);
        else
            _setCurrentItem?.Invoke(null, null);
    }

    public void Log(string level, string message) => _log(level, Node.Id, message);
}
