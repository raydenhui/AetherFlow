using System.Text.Json;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class StartNodeHandler : INodeHandler
{
    public string TypeId => "core.start";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.start",
        DisplayName: "Start",
        Category: "Control Flow",
        Description: "Entry point for the workflow.",
        AccentColor: "#22c55e",
        ExecInputs: [],
        ExecOutputs: [new PortDefinition("exec.out", "Out")],
        Parameters: []);

    public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["startedAtUtc"] = WorkflowValue.FromString(ctx.Time.GetUtcNow().ToString("O")),
            ["trigger"] = ctx.TriggerValue is { Kind: not WorkflowValueKind.Null } tv
                ? tv
                : WorkflowValue.FromJson("""{"source":"manual"}""")
        };
        return Task.FromResult(NodeResult.Next("exec.out", outputs));
    }
}

public sealed class IfNodeHandler : INodeHandler
{
    public string TypeId => "core.if";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.if",
        DisplayName: "If / Else",
        Category: "Control Flow",
        Description: "Branches execution based on an expression evaluated off-thread.",
        AccentColor: "#3b82f6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.true", "True"),
            new PortDefinition("exec.false", "False"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("condition", "Condition", ParameterFieldType.Expression, WorkflowValue.FromString("true"), true, "Boolean expression, e.g. leveAllowances() > 0 && itemCount(36116, true) >= 3")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var expr = ctx.Node.Config.TryGetValue("condition", out var raw) ? raw.AsString() : "false";
        var evaluated = await ctx.Expressions.EvaluateAsync(expr, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
        var passed = evaluated.AsBool();
        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["result"] = WorkflowValue.FromBool(passed)
        };
        return NodeResult.Next(passed ? "exec.true" : "exec.false", outputs);
    }
}

public sealed class WhileNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.while";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "maxIterations", out var maxIter) && maxIter <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_MAX_ITERATIONS",
                $"Node '{node.Id}' While loop 'maxIterations' must be greater than 0 (got {maxIter}).",
                NodeId: node.Id,
                ParamKey: "maxIterations"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.while",
        DisplayName: "While Loop",
        Category: "Control Flow",
        Description: "Loops while a condition remains true, protected by a maxIterations safety cap.",
        AccentColor: "#8b5cf6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.body", "Body"),
            new PortDefinition("exec.done", "Done"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("condition", "Condition", ParameterFieldType.Expression, WorkflowValue.FromString("leveAllowances() >= 1"), true, "Loop condition checked before each iteration."),
            new ParameterDefinition("maxIterations", "Max Iterations", ParameterFieldType.Int, WorkflowValue.FromInt(50), true, "Safety limit to prevent runaway loops.")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var expr = ctx.Node.Config.TryGetValue("condition", out var raw) ? raw.AsString() : "false";
        var maxIter = Math.Max(1, (int)await ctx.GetIntParamAsync("maxIterations", 50, ct).ConfigureAwait(false));
        var count = ctx.GetLoopCount(ctx.Node.Id);

        if (count >= maxIter)
        {
            ctx.ResetLoopCount(ctx.Node.Id);
            return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["iterations"] = WorkflowValue.FromInt(count),
                ["maxIterations"] = WorkflowValue.FromInt(maxIter),
                ["stoppedByCap"] = WorkflowValue.FromBool(true)
            });
        }

        var evaluated = await ctx.Expressions.EvaluateAsync(expr, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
        if (evaluated.AsBool())
        {
            var nextCount = count + 1;
            ctx.SetLoopCount(ctx.Node.Id, nextCount);
            return NodeResult.Next("exec.body", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["iteration"] = WorkflowValue.FromInt(nextCount),
                ["maxIterations"] = WorkflowValue.FromInt(maxIter),
                ["passed"] = WorkflowValue.FromBool(true)
            });
        }

        ctx.ResetLoopCount(ctx.Node.Id);
        return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["iterations"] = WorkflowValue.FromInt(count),
            ["maxIterations"] = WorkflowValue.FromInt(maxIter),
            ["stoppedByCap"] = WorkflowValue.FromBool(false)
        });
    }
}

public sealed class ForNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.for";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "step", out var stepVal) && stepVal <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_FOR_STEP",
                $"Node '{node.Id}' For loop 'step' must be greater than 0 (got {stepVal}).",
                NodeId: node.Id,
                ParamKey: "step"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.for",
        DisplayName: "For Loop",
        Category: "Control Flow",
        Description: "Iterates a fixed numeric range and stores the current index in a variable.",
        AccentColor: "#8b5cf6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.body", "Body"),
            new PortDefinition("exec.done", "Done"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("from", "From", ParameterFieldType.Int, WorkflowValue.FromInt(0)),
            new ParameterDefinition("to", "To (Exclusive)", ParameterFieldType.Int, WorkflowValue.FromInt(5)),
            new ParameterDefinition("step", "Step", ParameterFieldType.Int, WorkflowValue.FromInt(1)),
            new ParameterDefinition("indexVar", "Index Variable", ParameterFieldType.String, WorkflowValue.FromString("i"), false)
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var from = await ctx.GetIntParamAsync("from", 0, ct).ConfigureAwait(false);
        var to = await ctx.GetIntParamAsync("to", 5, ct).ConfigureAwait(false);
        var step = await ctx.GetIntParamAsync("step", 1, ct).ConfigureAwait(false);
        var indexVar = await ctx.GetStringParamAsync("indexVar", "i", ct).ConfigureAwait(false);

        if (step <= 0)
            return NodeResult.Fault("INVALID_STEP", "For loop 'step' must be greater than 0.");

        var totalIterations = to > from ? ((to - from - 1) / step) + 1 : 0L;
        var iteration = ctx.GetLoopCount(ctx.Node.Id);
        var current = from + (iteration * step);
        if (current < to)
        {
            ctx.SetLoopCount(ctx.Node.Id, iteration + 1);
            if (!string.IsNullOrWhiteSpace(indexVar))
                ctx.SetVariable(indexVar, WorkflowValue.FromInt(current));

            return NodeResult.Next("exec.body", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["index"] = WorkflowValue.FromInt(current),
                ["iteration"] = WorkflowValue.FromInt(iteration + 1),
                ["totalIterations"] = WorkflowValue.FromInt(totalIterations)
            });
        }

        ctx.ResetLoopCount(ctx.Node.Id);
        return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["iterations"] = WorkflowValue.FromInt(iteration),
            ["totalIterations"] = WorkflowValue.FromInt(totalIterations)
        });
    }
}

public sealed class DelayNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.delay";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "durationMs", out var durationMs) && durationMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_DELAY",
                $"Node '{node.Id}' Delay 'durationMs' cannot be negative (got {durationMs}).",
                NodeId: node.Id,
                ParamKey: "durationMs"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.delay",
        DisplayName: "Delay",
        Category: "Control Flow",
        Description: "Waits asynchronously off-thread for a fixed duration.",
        AccentColor: "#64748b",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs: [new PortDefinition("exec.out", "Out")],
        Parameters:
        [
            new ParameterDefinition("durationMs", "Duration (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(300))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var ms = Math.Clamp((int)await ctx.GetIntParamAsync("durationMs", 300, ct).ConfigureAwait(false), 0, 600_000);
        if (ms > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(ms), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["waitedMs"] = WorkflowValue.FromInt(ms)
        });
    }
}

public sealed class WaitUntilNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.waitUntil";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "pollIntervalMs", out var pollMs) && pollMs <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_POLL_INTERVAL",
                $"Node '{node.Id}' WaitUntil 'pollIntervalMs' must be greater than 0 (got {pollMs}).",
                NodeId: node.Id,
                ParamKey: "pollIntervalMs"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.waitUntil",
        DisplayName: "Wait Until Condition",
        Category: "Control Flow",
        Description: "Polls an expression off-thread against the lock-free GameStateSnapshot until true.",
        AccentColor: "#06b6d4",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Matched"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("condition", "Condition", ParameterFieldType.Expression, WorkflowValue.FromString("!isOccupied()"), true, "Expression polled off-thread until true."),
            new ParameterDefinition("pollIntervalMs", "Poll Interval (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(100))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var expr = ctx.Node.Config.TryGetValue("condition", out var raw) ? raw.AsString() : "true";
        var pollMs = Math.Clamp((int)await ctx.GetIntParamAsync("pollIntervalMs", 100, ct).ConfigureAwait(false), 20, 5000);
        var polls = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            polls++;
            var res = await ctx.Expressions.EvaluateAsync(expr, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
            if (res.AsBool())
            {
                return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["polls"] = WorkflowValue.FromInt(polls)
                });
            }

            await Task.Delay(TimeSpan.FromMilliseconds(pollMs), ctx.Time, ct).ConfigureAwait(false);
        }
    }
}

public sealed class SwitchNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.switch";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        var mode = node.Config.TryGetValue("mode", out var modeVal) && modeVal.Kind == WorkflowValueKind.String
            ? modeVal.StringValue?.Trim()
            : "value";
        if (!string.IsNullOrEmpty(mode) &&
            !mode.Contains("{{", StringComparison.Ordinal) &&
            !string.Equals(mode, "value", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, "rules", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_SWITCH_MODE",
                $"Node '{node.Id}' has invalid switch mode '{mode}'. Use 'value' or 'rules'.",
                NodeId: node.Id,
                ParamKey: "mode"));
        }

        if (WorkflowValidator.TryGetLiteralInt(node.Config, "caseCount", out var caseCount) && (caseCount < 2 || caseCount > 4))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_SWITCH_CASES",
                $"Node '{node.Id}' Switch 'caseCount' must be between 2 and 4 (got {caseCount}).",
                NodeId: node.Id,
                ParamKey: "caseCount"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.switch",
        DisplayName: "Switch / Multi-Branch",
        Category: "Control Flow",
        Description: "Routes execution to one of up to 4 cases by matching a value or evaluating boolean rules.",
        AccentColor: "#3b82f6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.case1", "Case 1"),
            new PortDefinition("exec.case2", "Case 2"),
            new PortDefinition("exec.case3", "Case 3"),
            new PortDefinition("exec.case4", "Case 4"),
            new PortDefinition("exec.default", "Default"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition(
                "mode",
                "Match Mode",
                ParameterFieldType.Select,
                WorkflowValue.FromString("value"),
                false,
                "Match a single valueExpression against cases, or evaluate independent boolean rules.",
                [
                    new("value", "Match Value"),
                    new("rules", "Boolean Rules")
                ]),
            new ParameterDefinition(
                "valueExpression",
                "Value Expression",
                ParameterFieldType.Expression,
                WorkflowValue.FromString("vars.state"),
                true,
                "Expression whose result is compared against Case 1..4.",
                VisibleWhen: new ParameterCondition("mode", ["value"])),
            new ParameterDefinition(
                "caseCount",
                "Active Cases",
                ParameterFieldType.Select,
                WorkflowValue.FromString("2"),
                false,
                "Number of active cases to evaluate (2–4).",
                [
                    new("2", "2 Cases"),
                    new("3", "3 Cases"),
                    new("4", "4 Cases")
                ]),
            new ParameterDefinition("case1", "Case 1", ParameterFieldType.Expression, WorkflowValue.FromString(string.Empty), true, "Expected value (value mode) or boolean expression (rules mode)."),
            new ParameterDefinition("case2", "Case 2", ParameterFieldType.Expression, WorkflowValue.FromString(string.Empty), true, "Expected value (value mode) or boolean expression (rules mode)."),
            new ParameterDefinition("case3", "Case 3", ParameterFieldType.Expression, WorkflowValue.FromString(string.Empty), true, "Expected value (value mode) or boolean expression (rules mode).",
                VisibleWhen: new ParameterCondition("caseCount", ["3", "4"])),
            new ParameterDefinition("case4", "Case 4", ParameterFieldType.Expression, WorkflowValue.FromString(string.Empty), true, "Expected value (value mode) or boolean expression (rules mode).",
                VisibleWhen: new ParameterCondition("caseCount", ["4"]))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var mode = (await ctx.GetStringParamAsync("mode", "value", ct).ConfigureAwait(false)).Trim();
        var rawCount = await ctx.GetIntParamAsync("caseCount", 2, ct).ConfigureAwait(false);
        var caseCount = (int)Math.Clamp(rawCount, 2, 4);
        var exprCtx = ctx.CreateExpressionContext();

        if (string.Equals(mode, "value", StringComparison.OrdinalIgnoreCase))
        {
            var valExpr = ctx.Node.Config.TryGetValue("valueExpression", out var rawValExpr) ? rawValExpr.AsString() : "null";
            var targetVal = await ctx.Expressions.EvaluateAsync(valExpr, exprCtx, ct).ConfigureAwait(false);

            for (var i = 1; i <= caseCount; i++)
            {
                var key = $"case{i}";
                if (!ctx.Node.Config.TryGetValue(key, out var rawCase) || string.IsNullOrWhiteSpace(rawCase.AsString()))
                    continue;

                var caseVal = await EvaluateSwitchCaseAsync(ctx.Expressions, rawCase, exprCtx, ct).ConfigureAwait(false);
                if (ExpressionDataHelpers.ValuesEqual(targetVal, caseVal))
                {
                    return NodeResult.Next($"exec.case{i}", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["matchedCase"] = WorkflowValue.FromInt(i),
                        ["matchedValue"] = targetVal
                    });
                }
            }

            return NodeResult.Next("exec.default", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["matchedCase"] = WorkflowValue.FromInt(0),
                ["matchedValue"] = targetVal
            });
        }

        if (string.Equals(mode, "rules", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 1; i <= caseCount; i++)
            {
                var key = $"case{i}";
                if (!ctx.Node.Config.TryGetValue(key, out var rawRule) || string.IsNullOrWhiteSpace(rawRule.AsString()))
                    continue;

                var ruleVal = await ctx.Expressions.EvaluateAsync(rawRule.AsString(), exprCtx, ct).ConfigureAwait(false);
                if (ruleVal.AsBool())
                {
                    return NodeResult.Next($"exec.case{i}", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["matchedCase"] = WorkflowValue.FromInt(i),
                        ["matchedValue"] = WorkflowValue.FromBool(true)
                    });
                }
            }

            return NodeResult.Next("exec.default", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["matchedCase"] = WorkflowValue.FromInt(0),
                ["matchedValue"] = WorkflowValue.FromBool(false)
            });
        }

        return NodeResult.Fault("INVALID_SWITCH_MODE", $"Unsupported switch mode '{mode}'. Use 'value' or 'rules'.");
    }

    private static ValueTask<WorkflowValue> EvaluateSwitchCaseAsync(
        ExpressionEvaluator evaluator,
        WorkflowValue rawCase,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        if (rawCase.Kind != WorkflowValueKind.String)
            return ValueTask.FromResult(rawCase);

        var text = rawCase.StringValue ?? string.Empty;
        if (text.Contains("{{", StringComparison.Ordinal))
            return evaluator.ResolveValueAsync(rawCase, exprCtx, ct);

        return evaluator.EvaluateAsync(text, exprCtx, ct);
    }
}

public sealed class ForEachNodeHandler : INodeHandler, INodeValidator
{
    public const int DefaultMaxIterations = 200;
    public const int HardMaxIterations = 10_000;

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "batchSize", out var batchSize) && (batchSize < 1 || batchSize > 1000))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_BATCH_SIZE",
                $"Node '{node.Id}' ForEach 'batchSize' must be between 1 and 1000 (got {batchSize}).",
                NodeId: node.Id,
                ParamKey: "batchSize"));
        }
        if (WorkflowValidator.TryGetLiteralInt(node.Config, "maxIterations", out var feMaxIter) && (feMaxIter < 1 || feMaxIter > 10_000))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_MAX_ITERATIONS",
                $"Node '{node.Id}' ForEach 'maxIterations' must be between 1 and 10000 (got {feMaxIter}).",
                NodeId: node.Id,
                ParamKey: "maxIterations"));
        }
    }

    private sealed class ForEachLoopState(WorkflowValue[] items)
    {
        public WorkflowValue[] Items { get; } = items;
        public int Iteration { get; set; }
    }

    public string TypeId => "core.forEach";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.forEach",
        DisplayName: "For Each / Split In Batches",
        Category: "Control Flow",
        Description: "Iterates a snapshotted JSON array item-by-item or in fixed-size batches, setting item/index variables and $item/$index.",
        AccentColor: "#8b5cf6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.body", "Body"),
            new PortDefinition("exec.done", "Done"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("itemsExpression", "Items Expression", ParameterFieldType.Expression, WorkflowValue.FromString("vars.items"), true, "Expression evaluating to a JSON array (snapshotted on iteration 0)."),
            new ParameterDefinition("batchSize", "Batch Size", ParameterFieldType.Int, WorkflowValue.FromInt(1), true, "Items per iteration (1–1000). Batch > 1 passes a JSON array slice."),
            new ParameterDefinition("itemVar", "Item Variable", ParameterFieldType.String, WorkflowValue.FromString("item"), false, "Variable receiving the current item (or batch array)."),
            new ParameterDefinition("indexVar", "Index Variable", ParameterFieldType.String, WorkflowValue.FromString("index"), false, "Variable receiving the 0-based iteration index."),
            new ParameterDefinition("maxIterations", "Max Iterations", ParameterFieldType.Int, WorkflowValue.FromInt(DefaultMaxIterations), true, "Safety cap on loop iterations (1–10000).")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var batchSize = (int)Math.Clamp(await ctx.GetIntParamAsync("batchSize", 1, ct).ConfigureAwait(false), 1, 1000);
        var itemVar = (await ctx.GetStringParamAsync("itemVar", "item", ct).ConfigureAwait(false)).Trim();
        var indexVar = (await ctx.GetStringParamAsync("indexVar", "index", ct).ConfigureAwait(false)).Trim();
        var maxIterations = (int)Math.Clamp(await ctx.GetIntParamAsync("maxIterations", DefaultMaxIterations, ct).ConfigureAwait(false), 1, HardMaxIterations);

        if (!ctx.TryGetLoopState<ForEachLoopState>(ctx.Node.Id, out var state) || state is null)
        {
            var itemsExpr = ctx.Node.Config.TryGetValue("itemsExpression", out var rawItems) ? rawItems.AsString() : "null";
            var evaluated = await ctx.Expressions.EvaluateAsync(itemsExpr, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);

            if (evaluated.Kind == WorkflowValueKind.Null)
            {
                ctx.ClearCurrentItem();
                return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["iterations"] = WorkflowValue.FromInt(0),
                    ["totalItems"] = WorkflowValue.FromInt(0)
                });
            }

            if (!evaluated.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
                return NodeResult.Fault("INVALID_ARRAY", "core.forEach 'itemsExpression' must evaluate to a JSON array or null.");

            var len = root.GetArrayLength();
            if (len == 0)
            {
                ctx.ClearCurrentItem();
                return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["iterations"] = WorkflowValue.FromInt(0),
                    ["totalItems"] = WorkflowValue.FromInt(0)
                });
            }

            var snapshot = new WorkflowValue[len];
            for (var i = 0; i < len; i++)
                snapshot[i] = WorkflowValue.FromJsonElement(root[i]);

            state = new ForEachLoopState(snapshot);
            ctx.SetLoopState(ctx.Node.Id, state);
        }

        var offset = state.Iteration * batchSize;
        if (offset >= state.Items.Length)
        {
            var totalIterations = state.Iteration;
            var totalItems = state.Items.Length;
            ctx.ClearLoopState(ctx.Node.Id);
            ctx.ClearCurrentItem();

            return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["iterations"] = WorkflowValue.FromInt(totalIterations),
                ["totalItems"] = WorkflowValue.FromInt(totalItems)
            });
        }

        if (state.Iteration >= maxIterations)
        {
            ctx.ClearLoopState(ctx.Node.Id);
            ctx.ClearCurrentItem();
            return NodeResult.Fault("MAX_ITERATIONS_EXCEEDED", $"core.forEach node '{ctx.Node.Id}' exceeded maxIterations ({maxIterations}).");
        }

        var currentIndex = state.Iteration;
        WorkflowValue currentItem;
        if (batchSize == 1)
        {
            currentItem = state.Items[offset];
        }
        else
        {
            var end = Math.Min(state.Items.Length, offset + batchSize);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartArray();
                for (var i = offset; i < end; i++)
                    ExpressionDataHelpers.WriteWorkflowValue(writer, state.Items[i]);
                writer.WriteEndArray();
            }
            currentItem = ExpressionDataHelpers.FromUtf8BufferStrict(ms);
        }

        state.Iteration++;

        if (!string.IsNullOrWhiteSpace(itemVar))
            ctx.SetVariable(itemVar, currentItem);
        if (!string.IsNullOrWhiteSpace(indexVar))
            ctx.SetVariable(indexVar, WorkflowValue.FromInt(currentIndex));
        ctx.SetCurrentItem(currentItem, currentIndex);

        return NodeResult.Next("exec.body", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["item"] = currentItem,
            ["index"] = WorkflowValue.FromInt(currentIndex),
            ["totalItems"] = WorkflowValue.FromInt(state.Items.Length)
        });
    }
}

public sealed class ReturnNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.return";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (node.Config.TryGetValue("returnFields", out var retFieldsVal) &&
            retFieldsVal.Kind == WorkflowValueKind.String &&
            retFieldsVal.StringValue is not null)
        {
            if (!TransformNodeHandler.TryParseFieldsObject(retFieldsVal.StringValue, out var retDoc, out var retErr))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_RETURN_CONFIG",
                    $"Node '{node.Id}' parameter 'returnFields' is not a valid JSON object: {retErr}",
                    NodeId: node.Id,
                    ParamKey: "returnFields"));
            }
            else
            {
                using (retDoc)
                {
                    WorkflowValidator.ValidateJsonObjectFieldExpressions(node.Id, "returnFields", "return field", retDoc.RootElement, issues);
                }
            }
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.return",
        DisplayName: "Return",
        Category: "Control Flow",
        Description: "Ends the current workflow or sub-workflow frame early and exposes optional evaluated fields to the caller.",
        AccentColor: "#10b981",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs: [new PortDefinition("exec.error", "OnError")],
        Parameters:
        [
            new ParameterDefinition(
                "returnFields",
                "Return Fields (JSON)",
                ParameterFieldType.String,
                WorkflowValue.FromString("{}"),
                false,
                "Optional JSON object mapping output field names to expressions or {{ templates }} (e.g. {\"done\": \"true\", \"count\": \"vars.completed\"}).")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var rawFields = ctx.Node.Config.TryGetValue("returnFields", out var raw) ? raw.AsString() : "{}";
        if (!TransformNodeHandler.TryParseFieldsObject(rawFields, out var fieldsDoc, out var parseErr))
            return NodeResult.Fault("INVALID_RETURN_CONFIG", $"Invalid 'returnFields' JSON object: {parseErr}");

        using (fieldsDoc)
        {
            var exprCtx = ctx.CreateExpressionContext();
            var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var prop in fieldsDoc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    outputs[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
                }
                else
                {
                    var text = prop.Value.GetString() ?? string.Empty;
                    outputs[prop.Name] = text.Contains("{{", StringComparison.Ordinal)
                        ? await ctx.Expressions.ResolveValueAsync(WorkflowValue.FromString(text), exprCtx, ct).ConfigureAwait(false)
                        : await ctx.Expressions.EvaluateAsync(text, exprCtx, ct).ConfigureAwait(false);
                }
            }

            return NodeResult.Return(outputs);
        }
    }
}
