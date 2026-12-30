using System.Text;
using System.Text.Json;
using Acornima;
using Acornima.Ast;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using Jint;
using Jint.Native;
using Jint.Native.Json;
using Jint.Native.Object;
using Jint.Runtime;
using JsonSerializer = Jint.Native.Json.JsonSerializer;

namespace AetherFlow.Core.Nodes;

/// <summary>
/// Tier 2 sandboxed JavaScript execution node powered by pure-managed Jint 4.x.
/// Enforces zero CLR interop, fresh Engine per run, bounded memory/statements/recursion/time,
/// CancellationToken abort propagation, and a bounded Prepared&lt;Script&gt; LRU cache.
/// </summary>
public sealed class CodeNodeHandler : INodeHandler, INodeValidator
{
    public const int MaxScriptLength = 32_768;
    public const int MaxStatements = 10_000;
    public const long MaxMemoryBytes = 4L * 1024 * 1024;
    public const int MaxRecursionDepth = 64;
    public const int DefaultTimeoutMs = 2_000;
    public const int MaxTimeoutMs = 10_000;
    public const int MaxPreparedCacheEntries = 128;
    private const int MaxMergedOutputKeys = 256;
    private const double MaxExactJsInteger = 9_007_199_254_740_991.0;

    private sealed class PreparedCacheEntry(string key, Prepared<Script> prepared)
    {
        public string Key { get; } = key;
        public Prepared<Script> Prepared { get; } = prepared;
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<PreparedCacheEntry>> PreparedCacheMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<PreparedCacheEntry> PreparedCacheOrder = new();
    private static long _cacheHits;

    internal static long CacheHits
    {
        get
        {
            lock (CacheGate)
                return _cacheHits;
        }
    }

    internal static int CacheCount
    {
        get
        {
            lock (CacheGate)
                return PreparedCacheMap.Count;
        }
    }

    internal static void ClearCacheForTests()
    {
        lock (CacheGate)
        {
            PreparedCacheMap.Clear();
            PreparedCacheOrder.Clear();
            _cacheHits = 0;
        }
    }

    public string TypeId => "core.code";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.code",
        DisplayName: "Code (JavaScript)",
        Category: "State & Data",
        Description: "Runs sandboxed JavaScript off-thread with read-only game state and workflow context (zero direct game actuation).",
        AccentColor: "#f59e0b",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition(
                "script",
                "JavaScript",
                ParameterFieldType.Code,
                WorkflowValue.FromString("return { ok: true };"),
                AllowExpression: false,
                Description: "Sandboxed JS body (strict mode, no CLR/IO). Read-only inputs: $state, $vars, $json, $prev, $nodes, $item, $index, $trigger. Use return to emit values."),
            new ParameterDefinition(
                "targetVar",
                "Store In Variable (Optional)",
                ParameterFieldType.String,
                WorkflowValue.FromString(string.Empty),
                AllowExpression: false,
                Description: "Optional workflow variable name to write the returned value.")
        ]);

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        var script = GetRawScript(node);
        if (string.IsNullOrWhiteSpace(script))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "EMPTY_SCRIPT",
                $"Node '{node.Id}' parameter 'script' cannot be empty.",
                NodeId: node.Id,
                ParamKey: "script"));
            return;
        }

        if (script.Length > MaxScriptLength)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "SCRIPT_TOO_LARGE",
                $"Node '{node.Id}' parameter 'script' exceeds maximum length of {MaxScriptLength} characters.",
                NodeId: node.Id,
                ParamKey: "script"));
            return;
        }

        try
        {
            _ = PrepareScriptCached(script);
        }
        catch (Exception ex) when (ex is ParseErrorException or JintException)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_SCRIPT",
                $"Node '{node.Id}' JavaScript syntax error: {ex.Message}",
                NodeId: node.Id,
                ParamKey: "script"));
        }
    }

    public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var script = GetRawScript(ctx.Node);
        if (string.IsNullOrWhiteSpace(script))
            return Task.FromResult(NodeResult.Fault("EMPTY_SCRIPT", "JavaScript 'script' parameter cannot be empty."));

        if (script.Length > MaxScriptLength)
            return Task.FromResult(NodeResult.Fault("SCRIPT_TOO_LARGE", $"JavaScript exceeds maximum length of {MaxScriptLength} characters."));

        ct.ThrowIfCancellationRequested();

        Prepared<Script> prepared;
        try
        {
            prepared = PrepareScriptCached(script);
        }
        catch (Exception ex) when (ex is ParseErrorException or JintException)
        {
            return Task.FromResult(NodeResult.Fault("INVALID_SCRIPT", $"JavaScript syntax error: {ex.Message}"));
        }

        var effectiveTimeoutMs = ctx.Node.Resilience.TimeoutMs > 0
            ? Math.Min(ctx.Node.Resilience.TimeoutMs, MaxTimeoutMs)
            : DefaultTimeoutMs;

        var targetVar = ctx.Node.Config.TryGetValue("targetVar", out var rawTarget)
            ? rawTarget.AsString().Trim()
            : string.Empty;

        try
        {
            using var engine = new Engine(options =>
            {
                options.Strict(true);
                options.LimitMemory(MaxMemoryBytes);
                options.MaxStatements(MaxStatements);
                options.LimitRecursion(MaxRecursionDepth);
                options.TimeoutInterval(TimeSpan.FromMilliseconds(effectiveTimeoutMs));
                options.CancellationToken(ct);
                options.Interop.Enabled = false;
            });

            var jsonParser = new JsonParser(engine);
            var snapshot = ctx.Game.LatestSnapshot ?? GameStateSnapshot.Disconnected;

            engine.SetValue("$state", BuildStateObject(engine, snapshot, jsonParser));
            engine.SetValue("$vars", BuildDictionaryObject(engine, ctx.Variables, jsonParser));
            engine.SetValue("$prev", BuildDictionaryObject(engine, ctx.LastNodeOutputs, jsonParser));
            engine.SetValue("$json", BuildDictionaryObject(engine, ctx.LastNodeOutputs, jsonParser));
            engine.SetValue("$nodes", BuildNodesObject(engine, ctx.NodeOutputs, jsonParser));
            engine.SetValue("$item", ctx.CurrentItem is { } curItem ? ToJsValue(engine, curItem, jsonParser) : JsValue.Null);
            engine.SetValue("$index", ctx.CurrentIndex is { } curIdx ? JsNumber.Create(curIdx) : JsValue.Null);
            engine.SetValue("$trigger", ctx.TriggerValue is { } trig ? ToJsValue(engine, trig, jsonParser) : JsValue.Null);

            var rawResult = engine.Evaluate(prepared);
            var resultVal = FromJsValue(engine, rawResult, out var conversionError);
            if (conversionError is not null)
                return Task.FromResult(NodeResult.Fault("SCRIPT_ERROR", conversionError));

            var outputs = BuildOutputs(resultVal);
            if (!string.IsNullOrEmpty(targetVar))
                ctx.SetVariable(targetVar, resultVal);

            return Task.FromResult(NodeResult.Next("exec.out", outputs));
        }
        catch (ExecutionCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (ExecutionCanceledException)
        {
            return Task.FromResult(NodeResult.Fault("TIMEOUT", $"JavaScript execution timed out after {effectiveTimeoutMs}ms."));
        }
        catch (TimeoutException)
        {
            return Task.FromResult(NodeResult.Fault("TIMEOUT", $"JavaScript execution timed out after {effectiveTimeoutMs}ms."));
        }
        catch (StatementsCountOverflowException ex)
        {
            return Task.FromResult(NodeResult.Fault("SCRIPT_ERROR", $"JavaScript statement limit exceeded ({MaxStatements}): {ex.Message}"));
        }
        catch (MemoryLimitExceededException ex)
        {
            return Task.FromResult(NodeResult.Fault("SCRIPT_ERROR", $"JavaScript memory limit exceeded ({MaxMemoryBytes / (1024 * 1024)} MiB): {ex.Message}"));
        }
        catch (RecursionDepthOverflowException ex)
        {
            return Task.FromResult(NodeResult.Fault("SCRIPT_ERROR", $"JavaScript recursion depth exceeded ({MaxRecursionDepth}): {ex.Message}"));
        }
        catch (Exception ex) when (ex is JavaScriptException or ParseErrorException or JintException or InvalidOperationException)
        {
            return Task.FromResult(NodeResult.Fault("SCRIPT_ERROR", ex.Message));
        }
    }

    internal static string GetRawScript(WorkflowNode node)
        => node.Config.TryGetValue("script", out var raw) && raw.Kind != WorkflowValueKind.Null
            ? raw.AsString()
            : string.Empty;

    private static Prepared<Script> PrepareScriptCached(string script)
    {
        lock (CacheGate)
        {
            if (PreparedCacheMap.TryGetValue(script, out var existing))
            {
                _cacheHits++;
                PreparedCacheOrder.Remove(existing);
                PreparedCacheOrder.AddFirst(existing);
                return existing.Value.Prepared;
            }
        }

        // Keep line 1 aligned with user input; terminate with a newline so trailing // comments stay inside the function.
        var wrapped = "(function() { \"use strict\"; " + script + "\n})();";
        var prepared = Engine.PrepareScript(wrapped, source: "core.code", strict: true);

        lock (CacheGate)
        {
            if (PreparedCacheMap.TryGetValue(script, out var existing))
            {
                PreparedCacheOrder.Remove(existing);
                PreparedCacheOrder.AddFirst(existing);
                return existing.Value.Prepared;
            }

            if (PreparedCacheMap.Count >= MaxPreparedCacheEntries && PreparedCacheOrder.Last is { } oldest)
            {
                PreparedCacheOrder.RemoveLast();
                PreparedCacheMap.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<PreparedCacheEntry>(new PreparedCacheEntry(script, prepared));
            PreparedCacheOrder.AddFirst(node);
            PreparedCacheMap[script] = node;
        }

        return prepared;
    }

    private static ObjectInstance BuildStateObject(Engine engine, GameStateSnapshot snapshot, JsonParser jsonParser)
    {
        var pos = new JsObject(engine);
        pos.Set("x", snapshot.PlayerPosition.X);
        pos.Set("y", snapshot.PlayerPosition.Y);
        pos.Set("z", snapshot.PlayerPosition.Z);

        var addons = BuildStringArray(engine, snapshot.VisibleAddons);
        var conditions = BuildStringArray(engine, snapshot.ActiveConditions);

        var watchedArr = new JsArray(engine);
        var watchedIndex = 0;
        foreach (var item in snapshot.WatchedItems)
        {
            var obj = new JsObject(engine);
            obj.Set("itemId", item.ItemId);
            obj.Set("name", item.Name);
            obj.Set("nqCount", item.NqCount);
            obj.Set("hqCount", item.HqCount);
            obj.Set("totalCount", item.TotalCount);
            obj.Set("isPinned", item.IsPinned);
            obj.Set("isAutoDiscovered", item.IsAutoDiscovered);
            watchedArr.Set(watchedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), obj);
            watchedIndex++;
        }

        var character = new JsObject(engine);
        character.Set("isLoggedIn", snapshot.IsLoggedIn);
        character.Set("isBetweenAreas", snapshot.IsBetweenAreas);
        character.Set("isDead", snapshot.IsDead);
        character.Set("isInCombat", snapshot.IsInCombat);
        character.Set("isMounted", snapshot.IsMounted);
        character.Set("isOccupied", snapshot.IsOccupied);
        character.Set("isInCutscene", snapshot.IsInCutscene);
        character.Set("isBoundByDuty", snapshot.IsBoundByDuty);
        character.Set("isDutyPopped", snapshot.IsDutyPopped);
        character.Set("gil", snapshot.Gil);
        character.Set("clientLanguage", snapshot.ClientLanguage);
        character.Set("position", pos);

        var world = new JsObject(engine);
        world.Set("territoryType", snapshot.TerritoryType);
        world.Set("territoryId", snapshot.TerritoryType);
        world.Set("isBetweenAreas", snapshot.IsBetweenAreas);
        world.Set("isBoundByDuty", snapshot.IsBoundByDuty);
        world.Set("isDutyPopped", snapshot.IsDutyPopped);
        world.Set("activeConditions", conditions);

        var target = new JsObject(engine);
        target.Set("dataId", snapshot.TargetDataId);
        target.Set("name", snapshot.TargetName);
        target.Set("distance", snapshot.TargetDistance);

        var leves = new JsObject(engine);
        leves.Set("allowances", snapshot.LeveAllowances);
        leves.Set("accepted", snapshot.AcceptedLeveQuests);

        var ui = new JsObject(engine);
        ui.Set("visibleAddons", addons);

        var inventory = new JsObject(engine);
        inventory.Set("watchedItems", watchedArr);

        var ext = new JsObject(engine);
        if (snapshot.ExtensionValues is not null)
        {
            foreach (var (ns, fields) in snapshot.ExtensionValues)
                ext.Set(ns, BuildDictionaryObject(engine, fields, jsonParser));
        }

        var state = new JsObject(engine);
        // Canonical grouped namespaces
        state.Set("character", character);
        state.Set("world", world);
        state.Set("target", target);
        state.Set("leves", leves);
        state.Set("ui", ui);
        state.Set("inventory", inventory);
        state.Set("ext", ext);

        // Flat camelCase snapshot properties for direct convenience
        state.Set("isLoggedIn", snapshot.IsLoggedIn);
        state.Set("isBetweenAreas", snapshot.IsBetweenAreas);
        state.Set("isDead", snapshot.IsDead);
        state.Set("isInCombat", snapshot.IsInCombat);
        state.Set("isMounted", snapshot.IsMounted);
        state.Set("isOccupied", snapshot.IsOccupied);
        state.Set("isInCutscene", snapshot.IsInCutscene);
        state.Set("isBoundByDuty", snapshot.IsBoundByDuty);
        state.Set("isDutyPopped", snapshot.IsDutyPopped);
        state.Set("territoryType", snapshot.TerritoryType);
        state.Set("clientLanguage", snapshot.ClientLanguage);
        state.Set("playerPosition", ClonePos(engine, snapshot.PlayerPosition));
        state.Set("gil", snapshot.Gil);
        state.Set("leveAllowances", snapshot.LeveAllowances);
        state.Set("acceptedLeveQuests", snapshot.AcceptedLeveQuests);
        state.Set("targetDataId", snapshot.TargetDataId);
        state.Set("targetName", snapshot.TargetName);
        state.Set("targetDistance", snapshot.TargetDistance);
        state.Set("visibleAddons", BuildStringArray(engine, snapshot.VisibleAddons));
        state.Set("activeConditions", BuildStringArray(engine, snapshot.ActiveConditions));
        state.Set("watchedItems", watchedArr);

        return state;
    }

    private static JsObject ClonePos(Engine engine, Vec3 vec)
    {
        var pos = new JsObject(engine);
        pos.Set("x", vec.X);
        pos.Set("y", vec.Y);
        pos.Set("z", vec.Z);
        return pos;
    }

    private static JsArray BuildStringArray(Engine engine, IEnumerable<string> values)
    {
        var arr = new JsArray(engine);
        var idx = 0;
        foreach (var v in values)
        {
            arr.Set(idx.ToString(System.Globalization.CultureInfo.InvariantCulture), v);
            idx++;
        }
        return arr;
    }

    private static JsObject BuildNodesObject(
        Engine engine,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>> nodeOutputs,
        JsonParser jsonParser)
    {
        var root = new JsObject(engine);
        foreach (var (nodeId, outputs) in nodeOutputs)
            root.Set(nodeId, BuildDictionaryObject(engine, outputs, jsonParser));
        return root;
    }

    private static JsObject BuildDictionaryObject(
        Engine engine,
        IReadOnlyDictionary<string, WorkflowValue>? values,
        JsonParser jsonParser)
    {
        var obj = new JsObject(engine);
        if (values is null)
            return obj;

        foreach (var (key, val) in values)
            obj.Set(key, ToJsValue(engine, val, jsonParser));
        return obj;
    }

    private static JsValue ToJsValue(Engine engine, WorkflowValue value, JsonParser jsonParser)
    {
        switch (value.Kind)
        {
            case WorkflowValueKind.Null:
                return JsValue.Null;
            case WorkflowValueKind.Bool:
                return value.BoolValue ? JsBoolean.True : JsBoolean.False;
            case WorkflowValueKind.Int:
                return JsNumber.Create(value.IntValue);
            case WorkflowValueKind.Double:
                return double.IsFinite(value.DoubleValue) ? JsNumber.Create(value.DoubleValue) : JsValue.Null;
            case WorkflowValueKind.String:
                return value.StringValue is null ? JsValue.Null : new JsString(value.StringValue);
            case WorkflowValueKind.Json:
                if (string.IsNullOrWhiteSpace(value.StringValue))
                    return JsValue.Null;
                try
                {
                    return jsonParser.Parse(value.StringValue);
                }
                catch (Exception ex) when (ex is JavaScriptException or ParseErrorException or JintException)
                {
                    return new JsString(value.StringValue);
                }
            default:
                return JsValue.Null;
        }
    }

    private static WorkflowValue FromJsValue(Engine engine, JsValue jsVal, out string? error)
    {
        error = null;

        if (jsVal.IsUndefined() || jsVal.IsNull())
            return WorkflowValue.Null;

        if (jsVal.IsBoolean())
            return WorkflowValue.FromBool(jsVal.AsBoolean());

        if (jsVal.IsNumber())
        {
            var d = jsVal.AsNumber();
            if (!double.IsFinite(d))
                return WorkflowValue.Null;
            if (Math.Truncate(d) == d && d >= -MaxExactJsInteger && d <= MaxExactJsInteger)
                return WorkflowValue.FromInt((long)d);
            return WorkflowValue.FromDouble(d);
        }

        if (jsVal.IsString())
        {
            var s = jsVal.AsString();
            if (Encoding.UTF8.GetByteCount(s) > WorkflowValue.MaxJsonValueBytes)
            {
                error = $"JavaScript string output exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).";
                return WorkflowValue.Null;
            }
            return WorkflowValue.FromString(s);
        }

        if (jsVal.IsSymbol() || jsVal.IsBigInt())
            return WorkflowValue.FromString(jsVal.ToString());

        var serializer = new JsonSerializer(engine);
        var serialized = serializer.Serialize(jsVal);
        if (serialized.IsUndefined() || serialized.IsNull())
            return WorkflowValue.Null;

        var rawJson = serialized.AsString();
        if (Encoding.UTF8.GetByteCount(rawJson) > WorkflowValue.MaxJsonValueBytes)
        {
            error = $"JavaScript JSON output exceeds maximum size of {WorkflowValue.MaxJsonValueBytes} bytes (1 MiB).";
            return WorkflowValue.Null;
        }

        return WorkflowValue.FromJsonStrict(rawJson);
    }

    private static Dictionary<string, WorkflowValue> BuildOutputs(WorkflowValue resultVal)
    {
        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (resultVal.TryGetJsonRoot(out var root))
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                var count = 0;
                foreach (var prop in root.EnumerateObject())
                {
                    if (count >= MaxMergedOutputKeys)
                        break;
                    outputs[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
                    count++;
                }

                outputs["json"] = resultVal;
                if (!outputs.ContainsKey("result"))
                    outputs["result"] = resultVal;
                return outputs;
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                outputs["result"] = resultVal;
                outputs["json"] = resultVal;
                return outputs;
            }
        }

        outputs["result"] = resultVal;
        return outputs;
    }
}
