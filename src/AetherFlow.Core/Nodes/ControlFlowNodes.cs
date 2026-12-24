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
            ["startedAtUtc"] = WorkflowValue.FromString(ctx.Time.GetUtcNow().ToString("O"))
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

public sealed class WhileNodeHandler : INodeHandler
{
    public string TypeId => "core.while";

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
                ["passed"] = WorkflowValue.FromBool(true)
            });
        }

        ctx.ResetLoopCount(ctx.Node.Id);
        return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["iterations"] = WorkflowValue.FromInt(count),
            ["stoppedByCap"] = WorkflowValue.FromBool(false)
        });
    }
}

public sealed class ForNodeHandler : INodeHandler
{
    public string TypeId => "core.for";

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
                ["iteration"] = WorkflowValue.FromInt(iteration + 1)
            });
        }

        ctx.ResetLoopCount(ctx.Node.Id);
        return NodeResult.Next("exec.done", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["iterations"] = WorkflowValue.FromInt(iteration)
        });
    }
}

public sealed class DelayNodeHandler : INodeHandler
{
    public string TypeId => "core.delay";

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

public sealed class WaitUntilNodeHandler : INodeHandler
{
    public string TypeId => "core.waitUntil";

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
