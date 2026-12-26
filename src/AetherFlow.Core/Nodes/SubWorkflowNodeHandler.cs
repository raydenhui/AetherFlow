using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class SubWorkflowNodeHandler : INodeHandler
{
    public string TypeId => "core.subWorkflow";

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.subWorkflow",
        DisplayName: "Call Sub-Workflow",
        Category: "Control Flow",
        Description: "Invokes another workflow by ID with isolated variables and optional input/output bindings.",
        AccentColor: "#6366f1",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("workflowId", "Sub-Workflow ID", ParameterFieldType.WorkflowPicker, WorkflowValue.FromString(string.Empty), true, "Target workflow ID to invoke."),
            new ParameterDefinition("inputBindings", "Input Bindings", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Optional JSON object or comma-separated childVar=expression pairs passed to the sub-workflow."),
            new ParameterDefinition("outputBindings", "Output Bindings", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), false, "Optional JSON object or comma-separated parentVar=childVar pairs copied back on completion.")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var workflowId = (await ctx.GetStringParamAsync("workflowId", string.Empty, ct).ConfigureAwait(false)).Trim();
        if (!WorkflowGraph.IsValidId(workflowId))
            return NodeResult.Fault("INVALID_SUBWORKFLOW", $"Sub-workflow ID '{workflowId}' is missing or invalid.");

        var inputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (ctx.Node.Config.TryGetValue("inputBindings", out var rawInputs))
        {
            var err = await ParseInputBindingsAsync(rawInputs, ctx, inputs, ct).ConfigureAwait(false);
            if (err is not null)
                return NodeResult.Fault("INVALID_INPUT_BINDINGS", err);
        }

        var outputBindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ctx.Node.Config.TryGetValue("outputBindings", out var rawOutputs))
        {
            var err = ParseOutputBindings(rawOutputs, outputBindings);
            if (err is not null)
                return NodeResult.Fault("INVALID_OUTPUT_BINDINGS", err);
        }

        return NodeResult.CallSubWorkflow(
            workflowId,
            inputs,
            outputBindings,
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["workflowId"] = WorkflowValue.FromString(workflowId)
            });
    }

    private static async ValueTask<string?> ParseInputBindingsAsync(
        WorkflowValue raw,
        NodeExecutionContext ctx,
        Dictionary<string, WorkflowValue> target,
        CancellationToken ct)
    {
        if (raw.Kind == WorkflowValueKind.Null)
            return null;

        var exprCtx = ctx.CreateExpressionContext();

        if (raw.Kind == WorkflowValueKind.Json)
            return await ParseJsonInputObjectAsync(raw.StringValue, ctx, exprCtx, target, ct).ConfigureAwait(false);

        if (raw.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(raw.StringValue))
            return null;

        var text = raw.StringValue.Trim();
        if (text.StartsWith('{'))
            return await ParseJsonInputObjectAsync(text, ctx, exprCtx, target, ct).ConfigureAwait(false);

        foreach (var entry in SplitBindings(text))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0)
                return $"Invalid input binding '{entry}'. Expected 'childVar=expression'.";

            var key = entry[..eq].Trim();
            var valueExpr = entry[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(key))
                return $"Invalid input binding '{entry}'. Variable name cannot be empty.";

            if (valueExpr.Contains("{{", StringComparison.Ordinal))
            {
                target[key] = await ctx.Expressions.ResolveValueAsync(WorkflowValue.FromString(valueExpr), exprCtx, ct).ConfigureAwait(false);
            }
            else if (valueExpr.StartsWith('{') || valueExpr.StartsWith('['))
            {
                if (!WorkflowValue.TryParseJsonStrict(valueExpr, out var jsonVal, out var jsonErr))
                    return $"Invalid JSON literal in input binding '{key}': {jsonErr}";
                target[key] = jsonVal;
            }
            else
            {
                target[key] = await ctx.Expressions.EvaluateAsync(valueExpr, exprCtx, ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async ValueTask<string?> ParseJsonInputObjectAsync(
        string? json,
        NodeExecutionContext ctx,
        Expressions.ExpressionContext exprCtx,
        Dictionary<string, WorkflowValue> target,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return "inputBindings JSON must be an object.";

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var val = WorkflowValue.FromJsonElement(prop.Value);
                target[prop.Name] = await ctx.Expressions.ResolveValueAsync(val, exprCtx, ct).ConfigureAwait(false);
            }

            return null;
        }
        catch (JsonException ex)
        {
            return $"Invalid JSON in inputBindings: {ex.Message}";
        }
    }

    private static string? ParseOutputBindings(WorkflowValue raw, Dictionary<string, string> target)
    {
        if (raw.Kind == WorkflowValueKind.Null)
            return null;

        if (raw.Kind == WorkflowValueKind.Json)
            return ParseJsonOutputObject(raw.StringValue, target);

        if (raw.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(raw.StringValue))
            return null;

        var text = raw.StringValue.Trim();
        if (text.StartsWith('{'))
            return ParseJsonOutputObject(text, target);

        foreach (var entry in SplitBindings(text))
        {
            var eq = entry.IndexOf('=');
            if (eq < 0)
            {
                var name = entry.Trim();
                if (!string.IsNullOrEmpty(name))
                    target[name] = name;
                continue;
            }

            var parentVar = entry[..eq].Trim();
            var childVar = entry[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(parentVar) || string.IsNullOrWhiteSpace(childVar))
                return $"Invalid output binding '{entry}'. Expected 'parentVar=childVar'.";

            target[parentVar] = childVar;
        }

        return null;
    }

    private static string? ParseJsonOutputObject(string? json, Dictionary<string, string> target)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return "outputBindings JSON must be an object.";

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var childVar = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()
                    : prop.Value.GetRawText();

                if (string.IsNullOrWhiteSpace(childVar))
                    return $"Output binding for '{prop.Name}' cannot map to an empty variable name.";

                target[prop.Name] = childVar.Trim();
            }

            return null;
        }
        catch (JsonException ex)
        {
            return $"Invalid JSON in outputBindings: {ex.Message}";
        }
    }

    private static List<string> SplitBindings(string text)
    {
        var items = new List<string>();
        var depth = 0;
        char inQuote = '\0';
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuote != '\0')
            {
                if (c == '\\' && i + 1 < text.Length) { i++; continue; }
                if (c == inQuote) inQuote = '\0';
                continue;
            }

            if (c is '"' or '\'') { inQuote = c; continue; }
            if (c is '(' or '[' or '{') { depth++; continue; }
            if (c is ')' or ']' or '}') { if (depth > 0) depth--; continue; }

            if (c == ',' && depth == 0)
            {
                var seg = text[start..i].Trim();
                if (seg.Length > 0) items.Add(seg);
                start = i + 1;
            }
        }

        var tail = text[start..].Trim();
        if (tail.Length > 0) items.Add(tail);
        return items;
    }

    internal static bool TryParseInputBindingExpressions(
        WorkflowValue raw,
        out Dictionary<string, (string RawExpr, bool IsTemplate, bool IsLiteral)> entries,
        out string? error)
    {
        entries = new Dictionary<string, (string, bool, bool)>(StringComparer.Ordinal);
        error = null;

        if (raw.Kind == WorkflowValueKind.Null)
            return true;

        var text = raw.Kind == WorkflowValueKind.Json ? (raw.StringValue ?? string.Empty).Trim() : raw.AsString().Trim();
        if (string.IsNullOrEmpty(text))
            return true;

        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "inputBindings JSON must be an object.";
                    return false;
                }
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var s = prop.Value.GetString() ?? string.Empty;
                        var isTmpl = s.Contains("{{", StringComparison.Ordinal);
                        entries[prop.Name] = (s, isTmpl, !isTmpl);
                    }
                    else
                    {
                        entries[prop.Name] = (prop.Value.GetRawText(), false, true);
                    }
                }
                return true;
            }
            catch (JsonException ex)
            {
                error = $"Invalid JSON in inputBindings: {ex.Message}";
                return false;
            }
        }

        foreach (var entry in SplitBindings(text))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0)
            {
                error = $"Invalid input binding '{entry}'. Expected 'childVar=expression'.";
                return false;
            }
            var key = entry[..eq].Trim();
            var valueExpr = entry[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                error = $"Invalid input binding '{entry}'. Variable name cannot be empty.";
                return false;
            }
            var isTmpl = valueExpr.Contains("{{", StringComparison.Ordinal);
            if (!isTmpl && (valueExpr.StartsWith('{') || valueExpr.StartsWith('[')))
            {
                if (!WorkflowValue.TryParseJsonStrict(valueExpr, out _, out var jsonErr))
                {
                    error = $"Invalid JSON literal in input binding '{key}': {jsonErr}";
                    return false;
                }
                entries[key] = (valueExpr, false, true);
            }
            else
            {
                entries[key] = (valueExpr, isTmpl, false);
            }
        }

        return true;
    }

    internal static bool TryParseOutputBindingMap(
        WorkflowValue raw,
        out Dictionary<string, string> entries,
        out string? error)
    {
        entries = new Dictionary<string, string>(StringComparer.Ordinal);
        error = ParseOutputBindings(raw, entries);
        return error is null;
    }
}
