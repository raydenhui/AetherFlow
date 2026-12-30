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

            INodeHandler? handler = null;
            var unknownNodeType = false;
            if (registry is not null && !string.IsNullOrWhiteSpace(node.Type))
            {
                if (!registry.TryGet(node.Type, out handler))
                    unknownNodeType = true;
            }

            ValidateNodeResilience(node, issues);
            ValidateNodeCompletion(node, handler, issues);
            ValidateNodeParameters(graph, node, handler, unknownNodeType, registry, resolver, strictRunMode, issues);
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

    private static void ValidateNodeCompletion(WorkflowNode node, INodeHandler? handler, List<ValidationIssue> issues)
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

        if (handler is not null && !handler.Definition.SupportsCompletionCondition)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "UNSUPPORTED_COMPLETION_CONDITION",
                $"Node '{node.Id}' ({node.Type}) does not support Wait for Completion.",
                NodeId: node.Id));
        }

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
        INodeHandler? handler,
        bool unknownNodeType,
        INodeRegistry? registry,
        IWorkflowResolver? resolver,
        bool strictRunMode,
        List<ValidationIssue> issues)
    {
        if (unknownNodeType)
        {
            issues.Add(new ValidationIssue(
                strictRunMode ? ValidationSeverity.Error : ValidationSeverity.Warning,
                "UNKNOWN_NODE_TYPE",
                $"Node '{node.Id}' uses unknown or unloaded node type '{node.Type}'.",
                NodeId: node.Id));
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
                        NodeId: node.Id,
                        ParamKey: "itemsExpression"));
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

        var validationContext = new NodeValidationContext(graph, registry, resolver, strictRunMode);
        if (handler is INodeValidator nodeValidator)
        {
            nodeValidator.Validate(node, validationContext, issues);
        }
        else if (handler is null)
        {
            ValidateBuiltInNodeParameters(node, validationContext, issues);
        }
    }

    private static void ValidateBuiltInNodeParameters(
        WorkflowNode node,
        NodeValidationContext context,
        List<ValidationIssue> issues)
    {
        switch (node.Type)
        {
            case "core.for":
                Nodes.ForNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.while":
                Nodes.WhileNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.forEach":
                Nodes.ForEachNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.switch":
                Nodes.SwitchNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.transform":
                Nodes.TransformNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.code":
                Nodes.CodeNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.return":
                Nodes.ReturnNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.delay":
                Nodes.DelayNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.waitUntil":
                Nodes.WaitUntilNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "game.selectMenu":
                Nodes.SelectMenuNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "game.leveAction":
                Nodes.LeveActionNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "game.completeTurnIn":
                Nodes.CompleteTurnInNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "game.closeAddons":
                Nodes.CloseAddonsNodeHandler.ValidateParameters(node, context, issues);
                break;
            case "core.subWorkflow":
                Nodes.SubWorkflowNodeHandler.ValidateParameters(node, context, issues);
                break;
        }
    }

    private static bool IsStructuredJsonConfigParam(string nodeType, string paramKey)
        => (string.Equals(nodeType, "core.subWorkflow", StringComparison.Ordinal) && string.Equals(paramKey, "inputBindings", StringComparison.Ordinal))
        || (string.Equals(nodeType, "core.transform", StringComparison.Ordinal) && string.Equals(paramKey, "fields", StringComparison.Ordinal))
        || (string.Equals(nodeType, "core.return", StringComparison.Ordinal) && string.Equals(paramKey, "returnFields", StringComparison.Ordinal))
        || (string.Equals(nodeType, "core.code", StringComparison.Ordinal) && string.Equals(paramKey, "script", StringComparison.Ordinal));

    internal static void ValidateJsonObjectFieldExpressions(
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

    internal static bool TryGetLiteralInt(Dictionary<string, WorkflowValue> config, string key, out long value)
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
