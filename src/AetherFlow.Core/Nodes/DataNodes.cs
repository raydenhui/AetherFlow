using System.Text.Json;
using AetherFlow.Core.Expressions;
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

public sealed class TransformNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "core.transform";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        var mode = node.Config.TryGetValue("mode", out var modeVal) && modeVal.Kind == WorkflowValueKind.String
            ? (modeVal.StringValue ?? "setFields").Trim()
            : "setFields";
        if (!mode.Contains("{{", StringComparison.Ordinal) &&
            mode is not ("setFields" or "parseJson" or "filterArray" or "mapArray"))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_TRANSFORM_MODE",
                $"Node '{node.Id}' has invalid transform mode '{mode}'. Use 'setFields', 'parseJson', 'filterArray', or 'mapArray'.",
                NodeId: node.Id,
                ParamKey: "mode"));
        }

        if (mode is "setFields" or "mapArray" &&
            node.Config.TryGetValue("fields", out var fieldsVal) &&
            fieldsVal.Kind == WorkflowValueKind.String &&
            fieldsVal.StringValue is not null)
        {
            if (!TryParseFieldsObject(fieldsVal.StringValue, out var fieldsDoc, out var parseErr))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_TRANSFORM_CONFIG",
                    $"Node '{node.Id}' parameter 'fields' is not a valid JSON object: {parseErr}",
                    NodeId: node.Id,
                    ParamKey: "fields"));
            }
            else
            {
                using (fieldsDoc)
                {
                    WorkflowValidator.ValidateJsonObjectFieldExpressions(node.Id, "fields", "transform field", fieldsDoc.RootElement, issues);
                }
            }
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "core.transform",
        DisplayName: "Edit Fields / Transform",
        Category: "State & Data",
        Description: "Builds, parses, filters, or maps structured JSON objects and arrays off-thread.",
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
                "mode",
                "Transform Mode",
                ParameterFieldType.Select,
                WorkflowValue.FromString("setFields"),
                false,
                "Choose how to reshape or parse JSON data.",
                [
                    new("setFields", "Set Fields (Object)"),
                    new("parseJson", "Parse JSON String"),
                    new("filterArray", "Filter Array"),
                    new("mapArray", "Map Array")
                ]),
            new ParameterDefinition(
                "sourceExpression",
                "Source Expression",
                ParameterFieldType.Expression,
                WorkflowValue.FromString("$json"),
                true,
                "Base JSON object/array or string expression (optional in setFields)."),
            new ParameterDefinition(
                "fields",
                "Fields (JSON Object)",
                ParameterFieldType.String,
                WorkflowValue.FromString("{}"),
                false,
                "JSON object mapping outputKey -> expression or {{ template }} (e.g. {\"total\": \"vars.a + 1\"}).",
                VisibleWhen: new ParameterCondition("mode", ["setFields", "mapArray"])),
            new ParameterDefinition(
                "keepOnlySet",
                "Keep Only Set Fields",
                ParameterFieldType.Bool,
                WorkflowValue.FromBool(false),
                true,
                "When enabled, drop existing fields from sourceExpression and output only fields listed above.",
                VisibleWhen: new ParameterCondition("mode", ["setFields"])),
            new ParameterDefinition(
                "filterField",
                "Filter Field Path",
                ParameterFieldType.String,
                WorkflowValue.FromString(string.Empty),
                true,
                "Dotted field path on each element (leave empty for scalar arrays).",
                VisibleWhen: new ParameterCondition("mode", ["filterArray"])),
            new ParameterDefinition(
                "filterOp",
                "Filter Operator",
                ParameterFieldType.Select,
                WorkflowValue.FromString("=="),
                false,
                "Comparison operator applied to each array element.",
                [
                    new("==", "Equals (==)"),
                    new("!=", "Not Equals (!=)"),
                    new("<", "Less Than (<)"),
                    new("<=", "Less or Equal (<=)"),
                    new(">", "Greater Than (>)"),
                    new(">=", "Greater or Equal (>=)"),
                    new("contains", "Contains"),
                    new("startsWith", "Starts With"),
                    new("endsWith", "Ends With")
                ],
                VisibleWhen: new ParameterCondition("mode", ["filterArray"])),
            new ParameterDefinition(
                "filterValue",
                "Filter Value",
                ParameterFieldType.String,
                WorkflowValue.FromString(string.Empty),
                true,
                "Comparison value or {{ expression }}.",
                VisibleWhen: new ParameterCondition("mode", ["filterArray"])),
            new ParameterDefinition(
                "targetVar",
                "Store In Variable (Optional)",
                ParameterFieldType.String,
                WorkflowValue.FromString(string.Empty),
                false,
                "Optional workflow variable name to write the resulting JSON value.")
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var mode = (await ctx.GetStringParamAsync("mode", "setFields", ct).ConfigureAwait(false)).Trim();
        var sourceExpr = ctx.Node.Config.TryGetValue("sourceExpression", out var rawSrc) ? rawSrc.AsString().Trim() : string.Empty;
        var targetVar = (await ctx.GetStringParamAsync("targetVar", string.Empty, ct).ConfigureAwait(false)).Trim();
        var baseExprCtx = ctx.CreateExpressionContext();

        switch (mode)
        {
            case "setFields":
                return await ExecuteSetFieldsAsync(ctx, sourceExpr, targetVar, baseExprCtx, ct).ConfigureAwait(false);
            case "parseJson":
                return await ExecuteParseJsonAsync(ctx, sourceExpr, targetVar, baseExprCtx, ct).ConfigureAwait(false);
            case "filterArray":
                return await ExecuteFilterArrayAsync(ctx, sourceExpr, targetVar, baseExprCtx, ct).ConfigureAwait(false);
            case "mapArray":
                return await ExecuteMapArrayAsync(ctx, sourceExpr, targetVar, baseExprCtx, ct).ConfigureAwait(false);
            default:
                return NodeResult.Fault("INVALID_TRANSFORM_MODE", $"Unsupported transform mode '{mode}'.");
        }
    }

    private static async Task<NodeResult> ExecuteSetFieldsAsync(
        NodeExecutionContext ctx,
        string sourceExpr,
        string targetVar,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        var keepOnlySet = await ctx.GetBoolParamAsync("keepOnlySet", false, ct).ConfigureAwait(false);
        var fieldsRaw = ctx.Node.Config.TryGetValue("fields", out var rawFields) ? rawFields.AsString() : "{}";

        if (!TryParseFieldsObject(fieldsRaw, out var fieldsDoc, out var parseErr))
            return NodeResult.Fault("INVALID_TRANSFORM_CONFIG", $"Invalid 'fields' JSON object: {parseErr}");

        using (fieldsDoc)
        {
            var merged = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            if (!keepOnlySet && !string.IsNullOrWhiteSpace(sourceExpr))
            {
                var baseVal = await ctx.Expressions.EvaluateAsync(sourceExpr, exprCtx, ct).ConfigureAwait(false);
                if (baseVal.TryGetJsonRoot(out var baseRoot) && baseRoot.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in baseRoot.EnumerateObject())
                        merged[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
                }
            }

            foreach (var prop in fieldsDoc.RootElement.EnumerateObject())
            {
                merged[prop.Name] = await EvaluateFieldMappingAsync(ctx.Expressions, prop.Value, exprCtx, ct).ConfigureAwait(false);
            }

            var resultJson = BuildObjectJsonStrict(merged);
            if (!string.IsNullOrWhiteSpace(targetVar))
                ctx.SetVariable(targetVar, resultJson);

            var outputs = new Dictionary<string, WorkflowValue>(merged, StringComparer.Ordinal)
            {
                ["json"] = resultJson
            };
            return NodeResult.Next("exec.out", outputs);
        }
    }

    private static async Task<NodeResult> ExecuteParseJsonAsync(
        NodeExecutionContext ctx,
        string sourceExpr,
        string targetVar,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceExpr))
            return NodeResult.Fault("INVALID_TRANSFORM_CONFIG", "sourceExpression is required in parseJson mode.");

        var rawVal = await ctx.Expressions.EvaluateAsync(sourceExpr, exprCtx, ct).ConfigureAwait(false);
        var parsed = ExpressionDataHelpers.EvalJsonParse([rawVal]);

        if (!string.IsNullOrWhiteSpace(targetVar))
            ctx.SetVariable(targetVar, parsed);

        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (parsed.TryGetJsonRoot(out var root) && root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
                outputs[prop.Name] = WorkflowValue.FromJsonElement(prop.Value);
        }
        outputs["json"] = parsed;
        return NodeResult.Next("exec.out", outputs);
    }

    private static async Task<NodeResult> ExecuteFilterArrayAsync(
        NodeExecutionContext ctx,
        string sourceExpr,
        string targetVar,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceExpr))
            return NodeResult.Fault("INVALID_TRANSFORM_CONFIG", "sourceExpression is required in filterArray mode.");

        var srcVal = await ctx.Expressions.EvaluateAsync(sourceExpr, exprCtx, ct).ConfigureAwait(false);
        if (srcVal.Kind == WorkflowValueKind.Null)
        {
            var empty = WorkflowValue.FromJson("[]");
            if (!string.IsNullOrWhiteSpace(targetVar))
                ctx.SetVariable(targetVar, empty);
            return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["json"] = empty,
                ["count"] = WorkflowValue.FromInt(0)
            });
        }

        if (!srcVal.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
            return NodeResult.Fault("INVALID_ARRAY", "filterArray sourceExpression must evaluate to a JSON array or null.");

        var fieldPath = await ctx.GetStringParamAsync("filterField", string.Empty, ct).ConfigureAwait(false);
        var op = await ctx.GetStringParamAsync("filterOp", "==", ct).ConfigureAwait(false);
        var filterVal = await ctx.GetParamAsync("filterValue", WorkflowValue.Null, ct).ConfigureAwait(false);

        var filtered = ExpressionDataHelpers.FilterArray(srcVal, fieldPath, op, filterVal);
        var count = filtered.TryGetJsonRoot(out var fRoot) && fRoot.ValueKind == JsonValueKind.Array ? fRoot.GetArrayLength() : 0;

        if (!string.IsNullOrWhiteSpace(targetVar))
            ctx.SetVariable(targetVar, filtered);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["json"] = filtered,
            ["count"] = WorkflowValue.FromInt(count)
        });
    }

    private static async Task<NodeResult> ExecuteMapArrayAsync(
        NodeExecutionContext ctx,
        string sourceExpr,
        string targetVar,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceExpr))
            return NodeResult.Fault("INVALID_TRANSFORM_CONFIG", "sourceExpression is required in mapArray mode.");

        var fieldsRaw = ctx.Node.Config.TryGetValue("fields", out var rawFields) ? rawFields.AsString() : "{}";
        if (!TryParseFieldsObject(fieldsRaw, out var fieldsDoc, out var parseErr))
            return NodeResult.Fault("INVALID_TRANSFORM_CONFIG", $"Invalid 'fields' JSON object: {parseErr}");

        using (fieldsDoc)
        {
            var srcVal = await ctx.Expressions.EvaluateAsync(sourceExpr, exprCtx, ct).ConfigureAwait(false);
            if (srcVal.Kind == WorkflowValueKind.Null)
            {
                var empty = WorkflowValue.FromJson("[]");
                if (!string.IsNullOrWhiteSpace(targetVar))
                    ctx.SetVariable(targetVar, empty);
                return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["json"] = empty,
                    ["count"] = WorkflowValue.FromInt(0)
                });
            }

            if (!srcVal.TryGetJsonRoot(out var root) || root.ValueKind != JsonValueKind.Array)
                return NodeResult.Fault("INVALID_ARRAY", "mapArray sourceExpression must evaluate to a JSON array or null.");

            var len = root.GetArrayLength();
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartArray();
                for (var i = 0; i < len; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var itemVal = WorkflowValue.FromJsonElement(root[i]);
                    var itemCtx = ctx.CreateExpressionContext(itemOverride: itemVal, indexOverride: i);

                    writer.WriteStartObject();
                    foreach (var prop in fieldsDoc.RootElement.EnumerateObject())
                    {
                        var mappedVal = await EvaluateFieldMappingAsync(ctx.Expressions, prop.Value, itemCtx, ct).ConfigureAwait(false);
                        writer.WritePropertyName(prop.Name);
                        ExpressionDataHelpers.WriteWorkflowValue(writer, mappedVal);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            var mappedJson = ExpressionDataHelpers.FromUtf8BufferStrict(ms);
            if (!string.IsNullOrWhiteSpace(targetVar))
                ctx.SetVariable(targetVar, mappedJson);

            return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["json"] = mappedJson,
                ["count"] = WorkflowValue.FromInt(len)
            });
        }
    }

    private static async ValueTask<WorkflowValue> EvaluateFieldMappingAsync(
        ExpressionEvaluator evaluator,
        JsonElement rawValue,
        ExpressionContext exprCtx,
        CancellationToken ct)
    {
        if (rawValue.ValueKind != JsonValueKind.String)
            return WorkflowValue.FromJsonElement(rawValue);

        var str = rawValue.GetString() ?? string.Empty;
        if (str.Contains("{{", StringComparison.Ordinal))
            return await evaluator.ResolveValueAsync(WorkflowValue.FromString(str), exprCtx, ct).ConfigureAwait(false);

        return await evaluator.EvaluateAsync(str, exprCtx, ct).ConfigureAwait(false);
    }

    internal static bool TryParseFieldsObject(string raw, out JsonDocument doc, out string? error)
    {
        doc = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            doc = JsonDocument.Parse("{}");
            return true;
        }

        try
        {
            var parsed = JsonDocument.Parse(raw);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                parsed.Dispose();
                error = "Expected a JSON object mapping output keys to expressions.";
                return false;
            }
            doc = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static WorkflowValue BuildObjectJsonStrict(Dictionary<string, WorkflowValue> map)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (k, v) in map)
            {
                writer.WritePropertyName(k);
                ExpressionDataHelpers.WriteWorkflowValue(writer, v);
            }
            writer.WriteEndObject();
        }
        return ExpressionDataHelpers.FromUtf8BufferStrict(ms);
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
