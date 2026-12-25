using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public sealed class NodeExecutionContext
{
    private readonly Dictionary<string, WorkflowValue> _variables;
    private readonly Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>> _nodeOutputs;
    private readonly Dictionary<string, int> _loopCounters;
    private readonly Action<string, string?, string> _log;

    public NodeExecutionContext(
        WorkflowNode node,
        IGameGateway game,
        ExpressionEvaluator expressions,
        TimeProvider time,
        Dictionary<string, WorkflowValue> variables,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>> nodeOutputs,
        Dictionary<string, int> loopCounters,
        Action<string, string?, string> log)
    {
        Node = node;
        Game = game;
        Expressions = expressions;
        Time = time;
        _variables = variables;
        _nodeOutputs = nodeOutputs;
        _loopCounters = loopCounters;
        _log = log;
    }

    public WorkflowNode Node { get; }
    public IGameGateway Game { get; }
    public ExpressionEvaluator Expressions { get; }
    public TimeProvider Time { get; }
    public IReadOnlyDictionary<string, WorkflowValue> Variables => _variables;
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>> NodeOutputs => _nodeOutputs;

    public ExpressionContext CreateExpressionContext(WorkflowValue? before = null) => new(_variables, _nodeOutputs, Game, before);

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

    public void Log(string level, string message) => _log(level, Node.Id, message);
}
