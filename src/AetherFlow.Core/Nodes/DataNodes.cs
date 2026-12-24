using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class SetVariableNodeHandler : INodeHandler
{
    public string TypeId => "core.setVariable";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.setVariable",
        DisplayName: "Set Variable",
        Category: "State & Data",
        Description: "Evaluates an expression and stores the result in a workflow variable.",
        AccentColor: "#f59e0b",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("name", "Variable Name", ParameterFieldType.String, WorkflowValue.FromString("counter"), false),
            new ParameterDefinition("expression", "Value Expression", ParameterFieldType.Expression, WorkflowValue.FromString("vars.counter + 1"))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var name = await ctx.GetStringParamAsync("name", string.Empty, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name))
            return NodeResult.Fault("INVALID_VAR", "Variable name cannot be empty.");

        var expr = ctx.Node.Config.TryGetValue("expression", out var raw) ? raw.AsString() : "null";
        var value = await ctx.Expressions.EvaluateAsync(expr, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
        ctx.SetVariable(name, value);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            [name] = value
        });
    }
}

public sealed class LogNodeHandler : INodeHandler
{
    public string TypeId => "core.log";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.log",
        DisplayName: "Log Message",
        Category: "State & Data",
        Description: "Writes a formatted message to the Runner HUD and Web Editor console.",
        AccentColor: "#64748b",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs: [new PortDefinition("exec.out", "Out")],
        Parameters:
        [
            new ParameterDefinition("level", "Level", ParameterFieldType.Select, WorkflowValue.FromString("INFO"), false, null,
                [new("INFO", "Info"), new("WARN", "Warning"), new("ERROR", "Error")]),
            new ParameterDefinition("message", "Message", ParameterFieldType.String, WorkflowValue.FromString("Step reached (leves={{ leveAllowances() }})"))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var level = await ctx.GetStringParamAsync("level", "INFO", ct).ConfigureAwait(false);
        var message = await ctx.GetStringParamAsync("message", string.Empty, ct).ConfigureAwait(false);
        ctx.Log(level, message);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["message"] = WorkflowValue.FromString(message)
        });
    }
}
