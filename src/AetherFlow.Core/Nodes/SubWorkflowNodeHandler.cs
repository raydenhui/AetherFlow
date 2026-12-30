using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class SubWorkflowNodeHandler : INodeHandler, INodeValidator
{
    private const int MaxStaticSubWorkflowDepth = 32;

    public string TypeId => "core.subWorkflow";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        var rootGraph = context.Graph;
        var resolver = context.Resolver;
        var strictRunMode = context.StrictRunMode;

        Dictionary<string, (string RawExpr, bool IsTemplate, bool IsLiteral)>? parsedInputs = null;
        if (node.Config.TryGetValue("inputBindings", out var rawInBindings))
        {
            if (!TryParseInputBindingExpressions(rawInBindings, out parsedInputs, out var inErr))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_INPUT_BINDINGS",
                    $"Sub-workflow node '{node.Id}' has invalid inputBindings: {inErr}",
                    NodeId: node.Id,
                    ParamKey: "inputBindings"));
            }
            else
            {
                foreach (var (childKey, entry) in parsedInputs)
                {
                    if (entry.IsLiteral)
                        continue;

                    if (entry.IsTemplate)
                    {
                        var tmplErr = ExpressionEvaluator.ValidateTemplate(entry.RawExpr);
                        if (tmplErr is not null)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_TEMPLATE",
                                $"Sub-workflow node '{node.Id}' input binding '{childKey}' has invalid template syntax: {tmplErr}",
                                NodeId: node.Id,
                                ParamKey: "inputBindings"));
                        }
                    }
                    else
                    {
                        var exprErr = ExpressionEvaluator.ValidateSyntax(entry.RawExpr);
                        if (exprErr is not null)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_EXPRESSION",
                                $"Sub-workflow node '{node.Id}' input binding '{childKey}' has invalid expression syntax: {exprErr}",
                                NodeId: node.Id,
                                ParamKey: "inputBindings"));
                        }
                    }
                }
            }
        }

        Dictionary<string, string>? parsedOutputs = null;
        if (node.Config.TryGetValue("outputBindings", out var rawOutBindings))
        {
            if (!TryParseOutputBindingMap(rawOutBindings, out parsedOutputs, out var outErr))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_OUTPUT_BINDINGS",
                    $"Sub-workflow node '{node.Id}' has invalid outputBindings: {outErr}",
                    NodeId: node.Id,
                    ParamKey: "outputBindings"));
            }
        }

        if (!node.Config.TryGetValue("workflowId", out var wfIdVal) ||
            wfIdVal.Kind != WorkflowValueKind.String ||
            string.IsNullOrWhiteSpace(wfIdVal.StringValue))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "MISSING_SUBWORKFLOW_ID",
                $"Sub-workflow node '{node.Id}' requires a non-empty 'workflowId'.",
                NodeId: node.Id,
                ParamKey: "workflowId"));
            return;
        }

        var targetId = wfIdVal.StringValue.Trim();
        if (targetId.Contains("{{", StringComparison.Ordinal))
            return;

        if (!WorkflowGraph.IsValidId(targetId))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_SUBWORKFLOW_ID",
                $"Sub-workflow node '{node.Id}' has invalid target workflowId '{targetId}'.",
                NodeId: node.Id,
                ParamKey: "workflowId"));
            return;
        }

        if (string.Equals(targetId, rootGraph.Id, StringComparison.Ordinal))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "SUBWORKFLOW_CYCLE",
                $"Sub-workflow node '{node.Id}' directly references its own workflow '{rootGraph.Id}'.",
                NodeId: node.Id,
                ParamKey: "workflowId"));
            return;
        }

        if (resolver is null)
            return;

        var targetGraph = resolver.Get(targetId);
        if (targetGraph is null)
        {
            issues.Add(new ValidationIssue(
                strictRunMode ? ValidationSeverity.Error : ValidationSeverity.Warning,
                "MISSING_SUBWORKFLOW",
                $"Sub-workflow node '{node.Id}' references missing workflow '{targetId}'.",
                NodeId: node.Id,
                ParamKey: "workflowId"));
            return;
        }

        // Contract check 1: Required child inputs without binding or non-empty default.
        var contract = WorkflowContractInfo.FromGraph(targetGraph);
        foreach (var reqInput in contract.Inputs)
        {
            if (!reqInput.Required)
                continue;

            var hasBinding = parsedInputs is not null && parsedInputs.ContainsKey(reqInput.Name);
            var hasDefault = reqInput.Default.Kind != WorkflowValueKind.Null &&
                             !(reqInput.Default.Kind == WorkflowValueKind.String && string.IsNullOrWhiteSpace(reqInput.Default.StringValue));

            if (!hasBinding && !hasDefault)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "MISSING_REQUIRED_SUBWORKFLOW_INPUT",
                    $"Sub-workflow node '{node.Id}' does not bind required input '{reqInput.Name}' of '{targetGraph.Name}' ({targetId}).",
                    NodeId: node.Id,
                    ParamKey: "inputBindings"));
            }
        }

        // Contract check 2: Output bindings referencing undeclared child variables/return fields.
        if (parsedOutputs is { Count: > 0 })
        {
            var declaredChildOutputs = new HashSet<string>(targetGraph.Variables.Keys, StringComparer.Ordinal);
            foreach (var o in contract.Outputs)
                declaredChildOutputs.Add(o.Name);

            foreach (var (parentVar, childKey) in parsedOutputs)
            {
                if (!declaredChildOutputs.Contains(childKey))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Warning,
                        "UNDECLARED_SUBWORKFLOW_OUTPUT",
                        $"Sub-workflow node '{node.Id}' binds '{parentVar}' from undeclared child output '{childKey}' on '{targetGraph.Name}' ({targetId}).",
                        NodeId: node.Id,
                        ParamKey: "outputBindings"));
                }
            }
        }

        var stack = new HashSet<string>(StringComparer.Ordinal) { rootGraph.Id };
        if (HasSubWorkflowCycle(targetGraph, resolver, stack, 1))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "SUBWORKFLOW_CYCLE",
                $"Sub-workflow node '{node.Id}' creates a cyclic call chain through '{targetId}'.",
                NodeId: node.Id,
                ParamKey: "workflowId"));
        }
    }

    private static bool HasSubWorkflowCycle(
        WorkflowGraph current,
        IWorkflowResolver resolver,
        HashSet<string> activePath,
        int depth)
    {
        if (depth > MaxStaticSubWorkflowDepth)
            return true;

        if (!activePath.Add(current.Id))
            return true;

        try
        {
            foreach (var node in current.Nodes)
            {
                if (!string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal))
                    continue;
                if (!node.Config.TryGetValue("workflowId", out var wfIdVal) ||
                    wfIdVal.Kind != WorkflowValueKind.String ||
                    string.IsNullOrWhiteSpace(wfIdVal.StringValue))
                    continue;

                var nextId = wfIdVal.StringValue.Trim();
                if (nextId.Contains("{{", StringComparison.Ordinal) || !WorkflowGraph.IsValidId(nextId))
                    continue;

                if (activePath.Contains(nextId))
                    return true;

                var nextGraph = resolver.Get(nextId);
                if (nextGraph is not null && HasSubWorkflowCycle(nextGraph, resolver, activePath, depth + 1))
                    return true;
            }
            return false;
        }
        finally
        {
            activePath.Remove(current.Id);
        }
    }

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
            new ParameterDefinition("inputBindings", "Input Bindings", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Optional JSON object ({\"childVar\": \"literal\"} or {\"childVar\": \"{{ expr }}\"}) or comma-separated childVar=expression pairs passed to the sub-workflow."),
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
