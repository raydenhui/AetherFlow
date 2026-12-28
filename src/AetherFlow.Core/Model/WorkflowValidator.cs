using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Model;

/// <summary>
/// Static validator for workflow graphs.
/// ValidateForSave warns on unknown/Ghost node types so unloaded pack nodes remain saveable.
/// ValidateForRun treats unknown node types and unresolved sub-workflows as hard errors.
/// </summary>
public static class WorkflowValidator
{
    private const int MaxStaticSubWorkflowDepth = 32;

    public static IReadOnlyList<ValidationIssue> ValidateForSave(
        WorkflowGraph graph,
        INodeRegistry? registry = null,
        IWorkflowResolver? resolver = null)
        => Validate(graph, registry, resolver, strictRunMode: false);

    public static IReadOnlyList<ValidationIssue> ValidateForRun(
        WorkflowGraph graph,
        INodeRegistry registry,
        IWorkflowResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return Validate(graph, registry, resolver, strictRunMode: true);
    }

    private static IReadOnlyList<ValidationIssue> Validate(
        WorkflowGraph graph,
        INodeRegistry? registry,
        IWorkflowResolver? resolver,
        bool strictRunMode)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var issues = new List<ValidationIssue>();

        if (graph.SchemaVersion <= 0 || graph.SchemaVersion > WorkflowGraph.CurrentSchemaVersion)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_SCHEMA_VERSION",
                $"Unsupported schemaVersion '{graph.SchemaVersion}'."));
        }

        if (string.IsNullOrWhiteSpace(graph.Id))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_WORKFLOW_ID",
                "Workflow Id cannot be empty."));
        }
        else if (!WorkflowGraph.IsValidId(graph.Id))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_WORKFLOW_ID",
                $"Invalid workflow Id '{graph.Id}'. Use 1-64 characters: letters, digits, '-' or '_'."));
        }

        if (string.IsNullOrWhiteSpace(graph.Name))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "EMPTY_WORKFLOW_NAME",
                "Workflow Name cannot be empty."));
        }

        foreach (var (varName, variable) in graph.Variables)
        {
            if (ExpressionCatalog.IsReservedNamespace(varName))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "SHADOWS_RESERVED_NAMESPACE",
                    $"Variable '{varName}' shadows reserved Game State namespace '{varName.ToLowerInvariant()}'. Reference it explicitly as 'vars.{varName}'."));
            }

            if (string.Equals(variable.Type, "json", StringComparison.OrdinalIgnoreCase))
            {
                if (variable.Default.Kind == WorkflowValueKind.Json)
                {
                    if (!string.IsNullOrWhiteSpace(variable.Default.StringValue) && variable.Default.JsonPayload is null)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_JSON_VARIABLE",
                            $"JSON variable '{varName}' has invalid JSON default value."));
                    }
                }
                else if (variable.Default.Kind == WorkflowValueKind.String &&
                         !string.IsNullOrWhiteSpace(variable.Default.StringValue) &&
                         !WorkflowValue.TryParseJsonStrict(variable.Default.StringValue, out _, out var jsonErr))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_JSON_VARIABLE",
                        $"JSON variable '{varName}' has invalid JSON default value: {jsonErr}"));
                }
            }
        }

        if (graph.Annotations is { Count: > 0 })
        {
            var annotationIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var annotation in graph.Annotations)
            {
                if (string.IsNullOrWhiteSpace(annotation.Id))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "EMPTY_ANNOTATION_ID",
                        "Annotation Id cannot be empty."));
                    continue;
                }

                if (!annotationIds.Add(annotation.Id))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "DUPLICATE_ANNOTATION_ID",
                        $"Duplicate annotation Id '{annotation.Id}'."));
                }
            }
        }

        var nodesById = new Dictionary<string, WorkflowNode>(StringComparer.Ordinal);
        var startNodes = new List<WorkflowNode>();

        foreach (var node in graph.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "EMPTY_NODE_ID",
                    "Node Id cannot be empty."));
                continue;
            }

            if (!nodesById.TryAdd(node.Id, node))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "DUPLICATE_NODE_ID",
                    $"Duplicate node Id '{node.Id}'.",
                    NodeId: node.Id));
            }

            if (string.IsNullOrWhiteSpace(node.Type))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "EMPTY_NODE_TYPE",
                    $"Node '{node.Id}' has an empty Type.",
                    NodeId: node.Id));
            }
            else if (string.Equals(node.Type, "core.start", StringComparison.Ordinal))
            {
                startNodes.Add(node);
                if (node.Disabled)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "START_NODE_DISABLED",
                        "The 'core.start' entry node cannot be disabled.",
                        NodeId: node.Id));
                }
            }

            ValidateNodeResilience(node, issues);
            ValidateNodeCompletion(node, issues);
            ValidateNodeParameters(graph, node, registry, resolver, strictRunMode, issues);
        }

        if (startNodes.Count == 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "MISSING_START_NODE",
                "Workflow must contain a 'core.start' entry node."));
        }
        else if (startNodes.Count > 1)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "MULTIPLE_START_NODES",
                "Workflow cannot contain more than one 'core.start' node."));
        }

        var edgeIds = new HashSet<string>(StringComparer.Ordinal);
        var outgoingPorts = new HashSet<(string FromNode, string FromPort)>();
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var normalOutgoingCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var edge in graph.Edges)
        {
            if (string.IsNullOrWhiteSpace(edge.Id))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "EMPTY_EDGE_ID",
                    "Edge Id cannot be empty."));
            }
            else if (!edgeIds.Add(edge.Id))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "DUPLICATE_EDGE_ID",
                    $"Duplicate edge Id '{edge.Id}'.",
                    EdgeId: edge.Id));
            }

            var hasSource = nodesById.TryGetValue(edge.FromNode, out var sourceNode);
            var hasTarget = nodesById.TryGetValue(edge.ToNode, out var targetNode);

            if (!hasSource)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "MISSING_EDGE_SOURCE",
                    $"Edge '{edge.Id}' references missing source node '{edge.FromNode}'.",
                    EdgeId: edge.Id));
            }

            if (!hasTarget)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "MISSING_EDGE_TARGET",
                    $"Edge '{edge.Id}' references missing target node '{edge.ToNode}'.",
                    EdgeId: edge.Id));
            }

            if (hasSource && string.IsNullOrWhiteSpace(edge.FromPort))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_SOURCE_PORT",
                    $"Edge '{edge.Id}' has an empty FromPort.",
                    NodeId: edge.FromNode,
                    EdgeId: edge.Id));
            }

            if (hasTarget && string.IsNullOrWhiteSpace(edge.ToPort))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_TARGET_PORT",
                    $"Edge '{edge.Id}' has an empty ToPort.",
                    NodeId: edge.ToNode,
                    EdgeId: edge.Id));
            }

            if (hasSource && !string.IsNullOrWhiteSpace(edge.FromPort))
            {
                if (!outgoingPorts.Add((edge.FromNode, edge.FromPort)))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "DUPLICATE_OUTGOING_EDGE",
                        $"Node '{edge.FromNode}' has multiple outgoing edges from port '{edge.FromPort}'.",
                        NodeId: edge.FromNode,
                        EdgeId: edge.Id));
                }
                else if (!string.Equals(edge.FromPort, "exec.error", StringComparison.Ordinal))
                {
                    normalOutgoingCounts[edge.FromNode] = normalOutgoingCounts.TryGetValue(edge.FromNode, out var cnt) ? cnt + 1 : 1;
                }
            }

            if (registry is not null)
            {
                if (hasSource && sourceNode is not null &&
                    !string.IsNullOrWhiteSpace(edge.FromPort) &&
                    registry.TryGet(sourceNode.Type, out var sourceHandler) &&
                    !sourceHandler.Definition.ExecOutputs.Any(p => string.Equals(p.Id, edge.FromPort, StringComparison.Ordinal)))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_SOURCE_PORT",
                        $"Node '{sourceNode.Id}' ({sourceNode.Type}) does not define output port '{edge.FromPort}'.",
                        NodeId: sourceNode.Id,
                        EdgeId: edge.Id));
                }

                if (hasTarget && targetNode is not null &&
                    !string.IsNullOrWhiteSpace(edge.ToPort) &&
                    registry.TryGet(targetNode.Type, out var targetHandler) &&
                    !targetHandler.Definition.ExecInputs.Any(p => string.Equals(p.Id, edge.ToPort, StringComparison.Ordinal)))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_TARGET_PORT",
                        $"Node '{targetNode.Id}' ({targetNode.Type}) does not define input port '{edge.ToPort}'.",
                        NodeId: targetNode.Id,
                        EdgeId: edge.Id));
                }
            }

            if (hasSource && hasTarget)
            {
                if (!adjacency.TryGetValue(edge.FromNode, out var targets))
                {
                    targets = [];
                    adjacency[edge.FromNode] = targets;
                }
                targets.Add(edge.ToNode);
            }
        }

        // Warn when a disabled node has more than one normal outgoing branch.
        foreach (var node in graph.Nodes)
        {
            if (node.Disabled &&
                !string.Equals(node.Type, "core.start", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(node.Id) &&
                normalOutgoingCounts.TryGetValue(node.Id, out var outCount) &&
                outCount > 1)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "DISABLED_BRANCH_NODE",
                    $"Disabled node '{node.Id}' has {outCount} outgoing branches; execution will bypass along its primary output port.",
                    NodeId: node.Id));
            }
        }

        // BFS from core.start to report unreachable nodes as warnings.
        if (startNodes.Count > 0)
        {
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            foreach (var start in startNodes)
            {
                if (reachable.Add(start.Id))
                    queue.Enqueue(start.Id);
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!adjacency.TryGetValue(current, out var nextList)) continue;
                foreach (var next in nextList)
                {
                    if (reachable.Add(next))
                        queue.Enqueue(next);
                }
            }

            foreach (var node in graph.Nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.Id) && !reachable.Contains(node.Id))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Warning,
                        "UNREACHABLE_NODE",
                        $"Node '{node.Id}' is not reachable from 'core.start'.",
                        NodeId: node.Id));
                }
            }
        }

        ValidateWorkflowTriggers(graph, issues);

        return issues;
    }

    private static void ValidateWorkflowTriggers(WorkflowGraph graph, List<ValidationIssue> issues)
    {
        if (graph.Triggers is null || graph.Triggers.Count == 0)
            return;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trigger in graph.Triggers)
        {
            if (string.IsNullOrWhiteSpace(trigger.Id) || !WorkflowGraph.IsValidId(trigger.Id))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_TRIGGER_ID",
                    $"Trigger Id '{trigger.Id}' is invalid. Use 1-64 letters, digits, '-' or '_'."));
                continue;
            }

            if (!seenIds.Add(trigger.Id))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "DUPLICATE_TRIGGER_ID",
                    $"Duplicate trigger Id '{trigger.Id}'."));
            }

            if (trigger.CooldownMs < WorkflowTrigger.MinCooldownMs)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_TRIGGER_COOLDOWN",
                    $"Trigger '{trigger.Id}' cooldownMs must be at least {WorkflowTrigger.MinCooldownMs} ms (got {trigger.CooldownMs})."));
            }

            switch (trigger.Kind)
            {
                case WorkflowTriggerKind.GameState:
                    if (string.IsNullOrWhiteSpace(trigger.Condition))
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TRIGGER_CONDITION",
                            $"GameState trigger '{trigger.Id}' requires a non-empty Condition expression."));
                    }
                    else
                    {
                        var condErr = ExpressionEvaluator.ValidateSyntax(trigger.Condition);
                        if (condErr is not null)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_TRIGGER_CONDITION",
                                $"GameState trigger '{trigger.Id}' has invalid Condition syntax: {condErr}"));
                        }
                    }

                    if (trigger.PollIntervalMs < WorkflowTrigger.MinPollIntervalMs)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TRIGGER_POLL",
                            $"GameState trigger '{trigger.Id}' pollIntervalMs must be at least {WorkflowTrigger.MinPollIntervalMs} ms."));
                    }

                    if (trigger.HoldMs < 0)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TRIGGER_HOLD",
                            $"GameState trigger '{trigger.Id}' holdMs cannot be negative."));
                    }
                    break;

                case WorkflowTriggerKind.Interval:
                    if (trigger.IntervalMs < WorkflowTrigger.MinIntervalMs)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TRIGGER_INTERVAL",
                            $"Interval trigger '{trigger.Id}' intervalMs must be at least {WorkflowTrigger.MinIntervalMs} ms (got {trigger.IntervalMs})."));
                    }

                    if (!string.IsNullOrWhiteSpace(trigger.Condition))
                    {
                        var condErr = ExpressionEvaluator.ValidateSyntax(trigger.Condition);
                        if (condErr is not null)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_TRIGGER_CONDITION",
                                $"Interval trigger '{trigger.Id}' has invalid Condition syntax: {condErr}"));
                        }
                    }
                    break;

                case WorkflowTriggerKind.Chat:
                    if (string.IsNullOrWhiteSpace(trigger.ChatPattern))
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TRIGGER_REGEX",
                            $"Chat trigger '{trigger.Id}' requires a non-empty ChatPattern."));
                    }
                    else
                    {
                        try
                        {
                            _ = new Regex(trigger.ChatPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                        }
                        catch (ArgumentException ex)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_TRIGGER_REGEX",
                                $"Chat trigger '{trigger.Id}' has invalid regex '{trigger.ChatPattern}': {ex.Message}"));
                        }
                    }
                    break;

                case WorkflowTriggerKind.Hotkey:
                    if (!TriggerHotkeyParser.TryParse(trigger.Hotkey, out _, out var hkErr, out var isReserved))
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            isReserved ? "RESERVED_HOTKEY" : "INVALID_TRIGGER_HOTKEY",
                            $"Hotkey trigger '{trigger.Id}': {hkErr}"));
                    }
                    break;
            }
        }
    }

    private static void ValidateNodeResilience(WorkflowNode node, List<ValidationIssue> issues)
    {
        if (node.Resilience.TimeoutMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_RESILIENCE",
                $"Node '{node.Id}' has negative resilience timeoutMs ({node.Resilience.TimeoutMs}).",
                NodeId: node.Id));
        }

        if (node.Resilience.MaxRetries < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_RESILIENCE",
                $"Node '{node.Id}' has negative resilience maxRetries ({node.Resilience.MaxRetries}).",
                NodeId: node.Id));
        }

        if (node.Resilience.RetryDelayMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_RESILIENCE",
                $"Node '{node.Id}' has negative resilience retryDelayMs ({node.Resilience.RetryDelayMs}).",
                NodeId: node.Id));
        }
    }

    private static void ValidateNodeCompletion(WorkflowNode node, List<ValidationIssue> issues)
    {
        if (node.Completion is not { } comp)
            return;

        if (comp.PollIntervalMs <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_COMPLETION_CONFIG",
                $"Node '{node.Id}' completion pollIntervalMs must be greater than 0 (got {comp.PollIntervalMs}).",
                NodeId: node.Id));
        }

        if (comp.TimeoutMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_COMPLETION_CONFIG",
                $"Node '{node.Id}' completion timeoutMs cannot be negative (got {comp.TimeoutMs}).",
                NodeId: node.Id));
        }

        if (comp.StableForMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_COMPLETION_CONFIG",
                $"Node '{node.Id}' completion stableForMs cannot be negative (got {comp.StableForMs}).",
                NodeId: node.Id));
        }

        if (!NodeCompletionPresets.IsValidOnTimeout(comp.OnTimeout))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_COMPLETION_CONFIG",
                $"Node '{node.Id}' has invalid completion onTimeout '{comp.OnTimeout}'. Use 'fault' or 'continue'.",
                NodeId: node.Id));
        }

        var validPreset = NodeCompletionPresets.IsValidPreset(comp.Preset);
        if (!validPreset)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_COMPLETION_CONFIG",
                $"Node '{node.Id}' has unsupported completion preset '{comp.Preset}'.",
                NodeId: node.Id));
        }

        if (!comp.Enabled)
            return;

        if (validPreset)
        {
            var normalizedPreset = NodeCompletionPresets.NormalizePreset(comp.Preset);
            if (normalizedPreset == "custom")
            {
                if (string.IsNullOrWhiteSpace(comp.Condition))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_COMPLETION_CONFIG",
                        $"Node '{node.Id}' has Wait for Completion enabled with preset 'custom' but an empty condition.",
                        NodeId: node.Id));
                }
                else
                {
                    var exprErr = ExpressionEvaluator.ValidateSyntax(comp.Condition);
                    if (exprErr is not null)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_EXPRESSION",
                            $"Node '{node.Id}' completion condition has invalid expression syntax: {exprErr}",
                            NodeId: node.Id));
                    }
                }
            }
            else if (NodeCompletionPresets.RequiresPresetTarget(normalizedPreset))
            {
                if (string.IsNullOrWhiteSpace(comp.PresetTarget))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_COMPLETION_CONFIG",
                        $"Node '{node.Id}' completion preset '{normalizedPreset}' requires a non-empty addon target.",
                        NodeId: node.Id));
                }
                else if (comp.PresetTarget.Contains("{{", StringComparison.Ordinal))
                {
                    var tmplErr = ExpressionEvaluator.ValidateTemplate(comp.PresetTarget);
                    if (tmplErr is not null)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TEMPLATE",
                            $"Node '{node.Id}' completion presetTarget has invalid template syntax: {tmplErr}",
                            NodeId: node.Id));
                    }
                }
            }
        }

        if (node.Resilience.TimeoutMs > 0 && comp.TimeoutMs >= node.Resilience.TimeoutMs)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Warning,
                "COMPLETION_EXCEEDS_NODE_TIMEOUT",
                $"Node '{node.Id}' completion timeoutMs ({comp.TimeoutMs}) is >= resilience timeoutMs ({node.Resilience.TimeoutMs}); the outer node timeout may cancel completion polling early.",
                NodeId: node.Id));
        }
    }

    private static void ValidateNodeParameters(
        WorkflowGraph graph,
        WorkflowNode node,
        INodeRegistry? registry,
        IWorkflowResolver? resolver,
        bool strictRunMode,
        List<ValidationIssue> issues)
    {
        INodeHandler? handler = null;
        if (registry is not null && !string.IsNullOrWhiteSpace(node.Type))
        {
            if (!registry.TryGet(node.Type, out handler))
            {
                issues.Add(new ValidationIssue(
                    strictRunMode ? ValidationSeverity.Error : ValidationSeverity.Warning,
                    "UNKNOWN_NODE_TYPE",
                    $"Node '{node.Id}' uses unknown or unloaded node type '{node.Type}'.",
                    NodeId: node.Id));
            }
        }

        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);

        if (handler is not null)
        {
            foreach (var param in handler.Definition.Parameters)
            {
                if (!node.Config.TryGetValue(param.Key, out var rawVal))
                    continue;

                checkedKeys.Add(param.Key);
                if (IsStructuredJsonConfigParam(node.Type, param.Key))
                    continue;
                if (!WorkflowGraphEditor.IsParameterVisible(param, node, handler.Definition))
                    continue;
                if (rawVal.Kind != WorkflowValueKind.String || rawVal.StringValue is null)
                    continue;

                if (param.FieldType == ParameterFieldType.Expression)
                {
                    var allowEmpty = string.IsNullOrEmpty(param.DefaultValue.AsString())
                        || (string.Equals(node.Type, "core.transform", StringComparison.Ordinal) &&
                            string.Equals(param.Key, "sourceExpression", StringComparison.Ordinal));
                    if (allowEmpty && string.IsNullOrWhiteSpace(rawVal.StringValue))
                        continue;

                    if (rawVal.StringValue.Contains("{{", StringComparison.Ordinal))
                    {
                        var tmplErr = ExpressionEvaluator.ValidateTemplate(rawVal.StringValue);
                        if (tmplErr is not null)
                        {
                            issues.Add(new ValidationIssue(
                                ValidationSeverity.Error,
                                "INVALID_TEMPLATE",
                                $"Node '{node.Id}' parameter '{param.Key}' has invalid template syntax: {tmplErr}",
                                NodeId: node.Id,
                                ParamKey: param.Key));
                        }
                        continue;
                    }

                    var exprErr = ExpressionEvaluator.ValidateSyntax(rawVal.StringValue);
                    if (exprErr is not null)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_EXPRESSION",
                            $"Node '{node.Id}' parameter '{param.Key}' has invalid expression syntax: {exprErr}",
                            NodeId: node.Id,
                            ParamKey: param.Key));
                    }
                }
                else if (param.AllowExpression && rawVal.StringValue.Contains("{{", StringComparison.Ordinal))
                {
                    var tmplErr = ExpressionEvaluator.ValidateTemplate(rawVal.StringValue);
                    if (tmplErr is not null)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_TEMPLATE",
                            $"Node '{node.Id}' parameter '{param.Key}' has invalid template syntax: {tmplErr}",
                            NodeId: node.Id,
                            ParamKey: param.Key));
                    }
                }
            }
        }
        else
        {
            // When no registry is provided, still check well-known expression keys on built-in control-flow/data nodes.
            if (node.Type is "core.if" or "core.while" or "core.waitUntil" &&
                node.Config.TryGetValue("condition", out var condVal) &&
                condVal.Kind == WorkflowValueKind.String &&
                condVal.StringValue is not null)
            {
                checkedKeys.Add("condition");
                var exprErr = ExpressionEvaluator.ValidateSyntax(condVal.StringValue);
                if (exprErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_EXPRESSION",
                        $"Node '{node.Id}' parameter 'condition' has invalid expression syntax: {exprErr}",
                        NodeId: node.Id,
                        ParamKey: "condition"));
                }
            }
            else if (node.Type == "core.setVariable" &&
                     node.Config.TryGetValue("expression", out var exprVal) &&
                     exprVal.Kind == WorkflowValueKind.String &&
                     exprVal.StringValue is not null)
            {
                checkedKeys.Add("expression");
                var exprErr = ExpressionEvaluator.ValidateSyntax(exprVal.StringValue);
                if (exprErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_EXPRESSION",
                        $"Node '{node.Id}' parameter 'expression' has invalid expression syntax: {exprErr}",
                        NodeId: node.Id,
                        ParamKey: "expression"));
                }
            }
            else if (node.Type == "core.forEach" &&
                     node.Config.TryGetValue("itemsExpression", out var itemsVal) &&
                     itemsVal.Kind == WorkflowValueKind.String &&
                     itemsVal.StringValue is not null)
            {
                checkedKeys.Add("itemsExpression");
                var exprErr = ExpressionEvaluator.ValidateSyntax(itemsVal.StringValue);
                if (exprErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_EXPRESSION",
                        $"Node '{node.Id}' parameter 'itemsExpression' has invalid expression syntax: {exprErr}",
                        NodeId: node.Id));
                }
            }
        }

        // Validate {{ }} template syntax on any remaining string config entries.
        foreach (var (key, val) in node.Config)
        {
            if (checkedKeys.Contains(key) || IsStructuredJsonConfigParam(node.Type, key)) continue;
            if (val.Kind == WorkflowValueKind.String && val.StringValue is not null &&
                val.StringValue.Contains("{{", StringComparison.Ordinal))
            {
                var tmplErr = ExpressionEvaluator.ValidateTemplate(val.StringValue);
                if (tmplErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_TEMPLATE",
                        $"Node '{node.Id}' parameter '{key}' has invalid template syntax: {tmplErr}",
                        NodeId: node.Id,
                        ParamKey: key));
                }
            }
        }

        // Static literal bounds for loop/timing/data nodes.
        if (string.Equals(node.Type, "core.for", StringComparison.Ordinal) &&
            TryGetLiteralInt(node.Config, "step", out var stepVal) &&
            stepVal <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_FOR_STEP",
                $"Node '{node.Id}' For loop 'step' must be greater than 0 (got {stepVal}).",
                NodeId: node.Id,
                ParamKey: "step"));
        }

        if (string.Equals(node.Type, "core.while", StringComparison.Ordinal) &&
            TryGetLiteralInt(node.Config, "maxIterations", out var maxIter) &&
            maxIter <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_MAX_ITERATIONS",
                $"Node '{node.Id}' While loop 'maxIterations' must be greater than 0 (got {maxIter}).",
                NodeId: node.Id,
                ParamKey: "maxIterations"));
        }

        if (string.Equals(node.Type, "core.forEach", StringComparison.Ordinal))
        {
            if (TryGetLiteralInt(node.Config, "batchSize", out var batchSize) && (batchSize < 1 || batchSize > 1000))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_BATCH_SIZE",
                    $"Node '{node.Id}' ForEach 'batchSize' must be between 1 and 1000 (got {batchSize}).",
                    NodeId: node.Id,
                    ParamKey: "batchSize"));
            }
            if (TryGetLiteralInt(node.Config, "maxIterations", out var feMaxIter) && (feMaxIter < 1 || feMaxIter > 10_000))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_MAX_ITERATIONS",
                    $"Node '{node.Id}' ForEach 'maxIterations' must be between 1 and 10000 (got {feMaxIter}).",
                    NodeId: node.Id,
                    ParamKey: "maxIterations"));
            }
        }

        if (string.Equals(node.Type, "core.switch", StringComparison.Ordinal))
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

            if (TryGetLiteralInt(node.Config, "caseCount", out var caseCount) && (caseCount < 2 || caseCount > 4))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_SWITCH_CASES",
                    $"Node '{node.Id}' Switch 'caseCount' must be between 2 and 4 (got {caseCount}).",
                    NodeId: node.Id,
                    ParamKey: "caseCount"));
            }
        }

        if (string.Equals(node.Type, "core.transform", StringComparison.Ordinal))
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
                if (!Nodes.TransformNodeHandler.TryParseFieldsObject(fieldsVal.StringValue, out var fieldsDoc, out var parseErr))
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
                        ValidateJsonObjectFieldExpressions(node.Id, "fields", "transform field", fieldsDoc.RootElement, issues);
                    }
                }
            }
        }

        if (string.Equals(node.Type, "core.return", StringComparison.Ordinal) &&
            node.Config.TryGetValue("returnFields", out var retFieldsVal) &&
            retFieldsVal.Kind == WorkflowValueKind.String &&
            retFieldsVal.StringValue is not null)
        {
            if (!Nodes.TransformNodeHandler.TryParseFieldsObject(retFieldsVal.StringValue, out var retDoc, out var retErr))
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
                    ValidateJsonObjectFieldExpressions(node.Id, "returnFields", "return field", retDoc.RootElement, issues);
                }
            }
        }

        if (string.Equals(node.Type, "core.delay", StringComparison.Ordinal) &&
            TryGetLiteralInt(node.Config, "durationMs", out var durationMs) &&
            durationMs < 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_DELAY",
                $"Node '{node.Id}' Delay 'durationMs' cannot be negative (got {durationMs}).",
                NodeId: node.Id,
                ParamKey: "durationMs"));
        }

        if (string.Equals(node.Type, "core.waitUntil", StringComparison.Ordinal) &&
            TryGetLiteralInt(node.Config, "pollIntervalMs", out var pollMs) &&
            pollMs <= 0)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_POLL_INTERVAL",
                $"Node '{node.Id}' WaitUntil 'pollIntervalMs' must be greater than 0 (got {pollMs}).",
                NodeId: node.Id,
                ParamKey: "pollIntervalMs"));
        }

        // Regex and addonName validation on game.selectMenu.
        if (string.Equals(node.Type, "game.selectMenu", StringComparison.Ordinal))
        {
            if (node.Config.TryGetValue("addonName", out var menuAddonVal) &&
                menuAddonVal.Kind == WorkflowValueKind.String &&
                !string.IsNullOrWhiteSpace(menuAddonVal.StringValue) &&
                !menuAddonVal.StringValue.Contains("{{", StringComparison.Ordinal))
            {
                var normalizedMenuAddon = menuAddonVal.StringValue.Trim();
                if (!string.Equals(normalizedMenuAddon, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(normalizedMenuAddon, "SelectString", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(normalizedMenuAddon, "SelectIconString", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_MENU_ADDON",
                        $"Node '{node.Id}' has invalid menu addon '{menuAddonVal.StringValue}'. Use 'auto', 'SelectString', or 'SelectIconString'.",
                        NodeId: node.Id,
                        ParamKey: "addonName"));
                }
            }

            if (node.Config.TryGetValue("textPattern", out var patVal) &&
                patVal.Kind == WorkflowValueKind.String &&
                !string.IsNullOrWhiteSpace(patVal.StringValue) &&
                !patVal.StringValue.Contains("{{", StringComparison.Ordinal))
            {
                try
                {
                    _ = new Regex(patVal.StringValue, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
                }
                catch (ArgumentException ex)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_REGEX",
                        $"Node '{node.Id}' has invalid regex pattern '{patVal.StringValue}': {ex.Message}",
                        NodeId: node.Id,
                        ParamKey: "textPattern"));
                }
            }

            if (node.Config.TryGetValue("localePatterns", out var localePatternsVal) &&
                localePatternsVal.Kind == WorkflowValueKind.String &&
                !string.IsNullOrWhiteSpace(localePatternsVal.StringValue) &&
                !localePatternsVal.StringValue.Contains("{{", StringComparison.Ordinal))
            {
                foreach (var kv in Nodes.SelectMenuNodeHandler.ParseLocalePatterns(localePatternsVal.StringValue))
                {
                    try
                    {
                        _ = new Regex(kv.Value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    }
                    catch (ArgumentException ex)
                    {
                        issues.Add(new ValidationIssue(
                            ValidationSeverity.Error,
                            "INVALID_LOCALE_PATTERN",
                            $"Node '{node.Id}' has invalid regex in localePatterns[{kv.Key}]: {ex.Message}",
                            NodeId: node.Id,
                            ParamKey: "localePatterns"));
                    }
                }
            }

            if (node.Config.TryGetValue("luminaSheetRef", out var sheetRefVal) &&
                sheetRefVal.Kind == WorkflowValueKind.String &&
                !string.IsNullOrWhiteSpace(sheetRefVal.StringValue) &&
                !sheetRefVal.StringValue.Contains("{{", StringComparison.Ordinal) &&
                !Nodes.SelectMenuNodeHandler.IsValidLuminaSheetRef(sheetRefVal.StringValue))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_LUMINA_SHEET_REF",
                    $"Node '{node.Id}' has invalid luminaSheetRef '{sheetRefVal.StringValue}'. Expected 'Sheet:RowId[:ColumnIndex]' (e.g. 'Addon:1234' or 'CustomSheet:100:2').",
                    NodeId: node.Id,
                    ParamKey: "luminaSheetRef"));
            }
        }

        // Deprecation guidance and mode check for legacy game.leveAction modes moved to dedicated nodes.
        if (string.Equals(node.Type, "game.leveAction", StringComparison.Ordinal) &&
            node.Config.TryGetValue("mode", out var legacyModeVal) &&
            legacyModeVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(legacyModeVal.StringValue) &&
            !legacyModeVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalized = legacyModeVal.StringValue.Trim().ToLowerInvariant();
            if (normalized == "complete")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "DEPRECATED_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' uses deprecated game.leveAction mode 'complete'. Replace it with 'Complete Turn-In' (game.completeTurnIn).",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
            else if (normalized == "close")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "DEPRECATED_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' uses deprecated game.leveAction mode 'close'. Replace it with 'Close Windows' (game.closeAddons).",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
            else if (normalized != "accept")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' has unsupported legacy mode '{legacyModeVal.StringValue}'. Remove 'mode' or use 'Complete Turn-In' / 'Close Windows'.",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
        }

        // Action validation on game.completeTurnIn.
        if (string.Equals(node.Type, "game.completeTurnIn", StringComparison.Ordinal) &&
            node.Config.TryGetValue("action", out var journalActionVal) &&
            journalActionVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(journalActionVal.StringValue) &&
            !journalActionVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalizedAction = journalActionVal.StringValue.Trim().ToLowerInvariant();
            if (normalizedAction is not ("complete" or "accept" or "decline"))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_JOURNAL_ACTION",
                    $"Node '{node.Id}' has invalid action '{journalActionVal.StringValue}'. Use 'complete', 'accept', or 'decline'.",
                    NodeId: node.Id,
                    ParamKey: "action"));
            }
        }

        // Mode validation on game.closeAddons.
        if (string.Equals(node.Type, "game.closeAddons", StringComparison.Ordinal) &&
            node.Config.TryGetValue("mode", out var closeModeVal) &&
            closeModeVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(closeModeVal.StringValue) &&
            !closeModeVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalizedClose = closeModeVal.StringValue.Trim().ToLowerInvariant();
            if (normalizedClose is not ("all" or "specific"))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_CLOSE_MODE",
                    $"Node '{node.Id}' has invalid close mode '{closeModeVal.StringValue}'. Use 'all' or 'specific'.",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
        }

        // Sub-workflow reference & cycle validation.
        if (string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal))
        {
            ValidateSubWorkflowNode(graph, node, resolver, strictRunMode, issues);
        }
    }

    private static bool IsStructuredJsonConfigParam(string nodeType, string paramKey)
        => (string.Equals(nodeType, "core.subWorkflow", StringComparison.Ordinal) && string.Equals(paramKey, "inputBindings", StringComparison.Ordinal))
        || (string.Equals(nodeType, "core.transform", StringComparison.Ordinal) && string.Equals(paramKey, "fields", StringComparison.Ordinal))
        || (string.Equals(nodeType, "core.return", StringComparison.Ordinal) && string.Equals(paramKey, "returnFields", StringComparison.Ordinal));

    private static void ValidateJsonObjectFieldExpressions(
        string nodeId,
        string paramKey,
        string fieldLabel,
        JsonElement rootObject,
        List<ValidationIssue> issues)
    {
        foreach (var prop in rootObject.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
                continue;

            var text = prop.Value.GetString() ?? string.Empty;
            if (text.Contains("{{", StringComparison.Ordinal))
            {
                var tmplErr = ExpressionEvaluator.ValidateTemplate(text);
                if (tmplErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_TEMPLATE",
                        $"Node '{nodeId}' {fieldLabel} '{prop.Name}' has invalid template syntax: {tmplErr}",
                        NodeId: nodeId,
                        ParamKey: paramKey));
                }
            }
            else
            {
                var exprErr = ExpressionEvaluator.ValidateSyntax(text);
                if (exprErr is not null)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_EXPRESSION",
                        $"Node '{nodeId}' {fieldLabel} '{prop.Name}' has invalid expression syntax: {exprErr}",
                        NodeId: nodeId,
                        ParamKey: paramKey));
                }
            }
        }
    }

    private static void ValidateSubWorkflowNode(
        WorkflowGraph rootGraph,
        WorkflowNode node,
        IWorkflowResolver? resolver,
        bool strictRunMode,
        List<ValidationIssue> issues)
    {
        // Validate inputBindings and outputBindings syntax regardless of whether workflowId is dynamic.
        Dictionary<string, (string RawExpr, bool IsTemplate, bool IsLiteral)>? parsedInputs = null;
        if (node.Config.TryGetValue("inputBindings", out var rawInBindings))
        {
            if (!Nodes.SubWorkflowNodeHandler.TryParseInputBindingExpressions(rawInBindings, out parsedInputs, out var inErr))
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
            if (!Nodes.SubWorkflowNodeHandler.TryParseOutputBindingMap(rawOutBindings, out parsedOutputs, out var outErr))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_OUTPUT_BINDINGS",
                    $"Sub-workflow node '{node.Id}' has invalid outputBindings: {outErr}",
                    NodeId: node.Id));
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
                    NodeId: node.Id));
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
                        NodeId: node.Id));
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

    private static bool TryGetLiteralInt(Dictionary<string, WorkflowValue> config, string key, out long value)
    {
        value = 0;
        if (!config.TryGetValue(key, out var raw))
            return false;

        switch (raw.Kind)
        {
            case WorkflowValueKind.Int:
                value = raw.IntValue;
                return true;
            case WorkflowValueKind.Double when !double.IsNaN(raw.DoubleValue) && !double.IsInfinity(raw.DoubleValue):
                value = (long)raw.DoubleValue;
                return true;
            case WorkflowValueKind.String when raw.StringValue is not null &&
                !raw.StringValue.Contains("{{", StringComparison.Ordinal) &&
                long.TryParse(raw.StringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }
}
