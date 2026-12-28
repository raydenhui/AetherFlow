using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Model;

public sealed record SubWorkflowExtractionResult(
    bool Success,
    string? Error = null,
    WorkflowGraph? ChildWorkflow = null,
    WorkflowGraph? ParentWorkflow = null,
    string? CreatedCallNodeId = null,
    IReadOnlyList<string>? InferredInputs = null,
    IReadOnlyList<string>? InferredOutputs = null,
    IReadOnlyList<string>? InferredInOuts = null);

/// <summary>
/// Pure offline refactoring engine that extracts a selected subgraph into a standalone
/// reusable child <see cref="WorkflowGraph"/> with inferred typed input/output/inout contracts
/// and replaces the selection in the parent with a single wired <c>core.subWorkflow</c> node.
/// </summary>
public static class WorkflowSubWorkflowExtractor
{
    private static readonly HashSet<string> KnownExpressionKeys = new(StringComparer.Ordinal)
    {
        "condition",
        "expression",
        "itemsExpression",
        "valueExpression",
        "sourceExpression",
        "case1",
        "case2",
        "case3",
        "case4",
        "filterExpression"
    };

    private static readonly HashSet<string> RuntimeErrorVars = new(StringComparer.Ordinal)
    {
        "lastErrorCode",
        "lastErrorMessage"
    };

    public static SubWorkflowExtractionResult Extract(
        WorkflowGraph parent,
        IEnumerable<string> selectedNodeIds,
        string newId,
        string newName,
        INodeRegistry? registry = null,
        IEnumerable<string>? existingWorkflowIds = null,
        IWorkflowResolver? resolver = null)
    {
        if (parent is null)
            return Fail("Parent workflow is required.");

        if (parent.Nodes is null || parent.Edges is null || parent.Variables is null)
            return Fail("Parent workflow is missing required collections (nodes, edges, or variables).");

        var trimmedId = (newId ?? string.Empty).Trim();
        if (!WorkflowGraph.IsValidId(trimmedId))
            return Fail($"Invalid sub-workflow ID '{trimmedId}'. Use 1-64 characters: letters, digits, '-' or '_'.");

        if (string.Equals(trimmedId, parent.Id, StringComparison.OrdinalIgnoreCase))
            return Fail("Sub-workflow ID cannot match the parent workflow ID.");

        if (existingWorkflowIds is not null &&
            existingWorkflowIds.Any(id => string.Equals(id, trimmedId, StringComparison.OrdinalIgnoreCase)))
        {
            return Fail($"Workflow '{trimmedId}' already exists. Choose a different sub-workflow ID.");
        }

        var trimmedName = (newName ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
            return Fail("Sub-workflow name cannot be empty.");

        if (selectedNodeIds is null)
            return Fail("Select at least one node to extract into a sub-workflow.");

        var nodesById = new Dictionary<string, WorkflowNode>(StringComparer.Ordinal);
        foreach (var node in parent.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
                return Fail("Parent workflow contains null or unnamed node entries.");
            nodesById[node.Id] = node;
        }

        if (parent.Edges.Any(static e => e is null))
            return Fail("Parent workflow contains null edge entries.");

        var selectedList = new List<WorkflowNode>();
        var selectedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in selectedNodeIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                continue;
            var id = rawId.Trim();
            if (!selectedSet.Add(id))
                continue;
            if (!nodesById.TryGetValue(id, out var found))
                return Fail($"Selected node '{id}' was not found in workflow '{parent.Id}'.");
            if (string.Equals(found.Type, "core.start", StringComparison.Ordinal))
                return Fail("Cannot extract the 'core.start' entry node into a sub-workflow.");
            selectedList.Add(found);
        }

        if (selectedList.Count == 0)
            return Fail("Select at least one non-start node to extract into a sub-workflow.");

        // Classify all parent edges relative to the selected subgraph boundary.
        var internalEdges = new List<WorkflowEdge>();
        var externalEdges = new List<WorkflowEdge>();
        var incomingEdges = new List<WorkflowEdge>();
        var normalExitEdges = new List<WorkflowEdge>();
        var errorExitEdges = new List<WorkflowEdge>();

        foreach (var edge in parent.Edges)
        {
            var fromIn = selectedSet.Contains(edge.FromNode);
            var toIn = selectedSet.Contains(edge.ToNode);

            if (fromIn && toIn)
            {
                internalEdges.Add(edge);
            }
            else if (!fromIn && !toIn)
            {
                externalEdges.Add(edge);
            }
            else if (!fromIn && toIn)
            {
                incomingEdges.Add(edge);
            }
            else
            {
                if (string.Equals(edge.FromPort, "exec.error", StringComparison.Ordinal))
                    errorExitEdges.Add(edge);
                else
                    normalExitEdges.Add(edge);
            }
        }

        // Single-entry check from external unselected nodes.
        var incomingTargets = incomingEdges
            .Select(static e => e.ToNode)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (incomingTargets.Count > 1)
        {
            return Fail(
                $"Selection has {incomingTargets.Count} distinct incoming entry nodes ({string.Join(", ", incomingTargets)}). " +
                "Select a subgraph with at most one entry point.");
        }

        string entryNodeId;
        if (incomingTargets.Count == 1)
        {
            entryNodeId = incomingTargets[0];
        }
        else
        {
            // No external incoming edges: identify root(s) with zero internal incoming edges.
            var hasInternalIncoming = internalEdges
                .Select(static e => e.ToNode)
                .ToHashSet(StringComparer.Ordinal);
            var internalRoots = selectedList
                .Where(n => !hasInternalIncoming.Contains(n.Id))
                .ToList();

            if (internalRoots.Count > 1)
            {
                return Fail(
                    $"Selection contains {internalRoots.Count} disconnected entry nodes ({string.Join(", ", internalRoots.Select(static n => n.Id))}). " +
                    "Connect them or narrow the selection to one entry point.");
            }

            entryNodeId = internalRoots.Count == 1
                ? internalRoots[0].Id
                : selectedList.OrderBy(static n => n.Position.X).ThenBy(static n => n.Position.Y).First().Id;
        }

        // Single normal exit target check (!= exec.error).
        var normalExitTargets = normalExitEdges
            .Select(static e => (e.ToNode, e.ToPort))
            .Distinct()
            .ToList();

        if (normalExitTargets.Count > 1)
        {
            var desc = string.Join(", ", normalExitTargets.Select(static t => t.ToNode));
            return Fail(
                $"Selection exits to {normalExitTargets.Count} distinct targets ({desc}). " +
                "Select a subgraph with at most one normal exit target.");
        }

        // Single error exit target check (core.subWorkflow exposes one exec.error output port).
        var errorExitTargets = errorExitEdges
            .Select(static e => (e.ToNode, e.ToPort))
            .Distinct()
            .ToList();

        if (errorExitTargets.Count > 1)
        {
            var desc = string.Join(", ", errorExitTargets.Select(static t => t.ToNode));
            return Fail(
                $"Selection routes exec.error to {errorExitTargets.Count} distinct recovery targets ({desc}). " +
                "Select a subgraph with at most one external error target.");
        }

        // Static variable read/write flow analysis across inside vs outside nodes.
        var outsideNodes = parent.Nodes.Where(n => !selectedSet.Contains(n.Id)).ToList();

        var insideReads = new HashSet<string>(StringComparer.Ordinal);
        var insideWrites = new HashSet<string>(StringComparer.Ordinal);
        var insideIntWrites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in selectedList)
            CollectNodeVariableUsage(node, registry, insideReads, insideWrites, insideIntWrites);

        var outsideReads = new HashSet<string>(StringComparer.Ordinal);
        var outsideWrites = new HashSet<string>(StringComparer.Ordinal);
        var outsideIntWrites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in outsideNodes)
            CollectNodeVariableUsage(node, registry, outsideReads, outsideWrites, outsideIntWrites);

        var parentVars = parent.Variables;
        var touchedInside = new HashSet<string>(insideReads, StringComparer.Ordinal);
        touchedInside.UnionWith(insideWrites);

        var inferredInputs = new List<string>();
        var inferredOutputs = new List<string>();
        var inferredInOuts = new List<string>();
        var childVars = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal);

        foreach (var varName in touchedInside.OrderBy(static k => k, StringComparer.Ordinal))
        {
            var definedInParent = parentVars.TryGetValue(varName, out var parentDef);
            if (!definedInParent && RuntimeErrorVars.Contains(varName))
                continue;

            var isInput = insideReads.Contains(varName) && (definedInParent || outsideWrites.Contains(varName));
            var isOutput = insideWrites.Contains(varName) && outsideReads.Contains(varName);

            string direction;
            if (isInput && isOutput)
            {
                direction = "inout";
                inferredInOuts.Add(varName);
            }
            else if (isInput)
            {
                direction = "input";
                inferredInputs.Add(varName);
            }
            else if (isOutput)
            {
                direction = "output";
                inferredOutputs.Add(varName);
            }
            else if (definedInParent)
            {
                direction = "local";
            }
            else
            {
                continue;
            }

            var inferredType = definedInParent
                ? parentDef!.Type
                : (insideIntWrites.Contains(varName) || outsideIntWrites.Contains(varName) ? "int" : "string");
            var defaultVal = definedInParent
                ? parentDef!.Default
                : (inferredType == "int" ? WorkflowValue.FromInt(0) : WorkflowValue.Null);
            var isEmptyDefault = defaultVal.Kind == WorkflowValueKind.Null ||
                (defaultVal.Kind == WorkflowValueKind.String && string.IsNullOrEmpty(defaultVal.StringValue));

            childVars[varName] = new WorkflowVariable
            {
                Type = inferredType,
                Default = defaultVal,
                Exposed = false,
                Label = definedInParent && !string.IsNullOrWhiteSpace(parentDef!.Label) ? parentDef.Label : varName,
                Direction = direction,
                Required = isInput && isEmptyDefault,
                Description = definedInParent ? parentDef!.Description : null
            };
        }

        // Build child workflow: core.start at (60, 160), selected subgraph shifted cleanly near (300, 160).
        const double ChildStartX = 60;
        const double ChildStartY = 160;
        const double ChildSubgraphOriginX = 300;
        const double ChildSubgraphOriginY = 160;

        var minX = selectedList.Min(static n => n.Position.X);
        var minY = selectedList.Min(static n => n.Position.Y);
        var dx = ChildSubgraphOriginX - minX;
        var dy = ChildSubgraphOriginY - minY;

        var childStartId = AllocateUniqueId("n_start", selectedSet);
        var childNodes = new List<WorkflowNode>(selectedList.Count + 1)
        {
            new()
            {
                Id = childStartId,
                Type = "core.start",
                Label = "Start",
                Position = new NodePosition(ChildStartX, ChildStartY)
            }
        };

        foreach (var node in selectedList)
        {
            childNodes.Add(CloneNode(node, new NodePosition(
                Math.Round(node.Position.X + dx),
                Math.Round(node.Position.Y + dy))));
        }

        var childEdgeIds = new HashSet<string>(internalEdges.Select(static e => e.Id), StringComparer.Ordinal);
        var childStartEdgeId = AllocateUniqueId("e_start", childEdgeIds);
        var childEdges = new List<WorkflowEdge>(internalEdges.Count + 1)
        {
            new()
            {
                Id = childStartEdgeId,
                FromNode = childStartId,
                FromPort = "exec.out",
                ToNode = entryNodeId,
                ToPort = "exec.in"
            }
        };

        foreach (var edge in internalEdges)
        {
            var shiftedBend = edge.Bend is { } b
                ? new NodePosition(Math.Round(b.X + dx), Math.Round(b.Y + dy))
                : null;
            childEdges.Add(edge with { Bend = shiftedBend });
        }

        var childWorkflow = new WorkflowGraph
        {
            SchemaVersion = WorkflowGraph.CurrentSchemaVersion,
            Id = trimmedId,
            Name = trimmedName,
            Description = $"Extracted from '{parent.Name}' ({parent.Id}).",
            RequiredPacks = [],
            Variables = childVars,
            Nodes = childNodes,
            Edges = childEdges
        };
        childWorkflow = childWorkflow with
        {
            RequiredPacks = WorkflowDependencyIndex.InferRequiredPacks(childWorkflow)
        };

        // Build updated parent workflow with a single core.subWorkflow call node at the selection centroid.
        var centroidX = Math.Round(selectedList.Average(static n => n.Position.X));
        var centroidY = Math.Round(selectedList.Average(static n => n.Position.Y));

        var remainingNodes = outsideNodes.Select(static n => CloneNode(n, n.Position)).ToList();
        var remainingNodeIds = remainingNodes.Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
        var callNodeId = AllocateUniqueNodeId("n_subWorkflow", remainingNodeIds);

        var inputKeys = inferredInputs.Concat(inferredInOuts)
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToList();
        var outputKeys = inferredOutputs.Concat(inferredInOuts)
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToList();

        var callConfig = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["workflowId"] = WorkflowValue.FromString(trimmedId)
        };
        if (inputKeys.Count > 0)
        {
            var inputBindingsStr = string.Join(", ", inputKeys.Select(static k => $"{k}=vars.{k}"));
            callConfig["inputBindings"] = WorkflowValue.FromString(inputBindingsStr);
        }
        if (outputKeys.Count > 0)
        {
            var outputBindingsStr = string.Join(", ", outputKeys.Select(static k => $"{k}={k}"));
            callConfig["outputBindings"] = WorkflowValue.FromString(outputBindingsStr);
        }

        var callNode = new WorkflowNode
        {
            Id = callNodeId,
            Type = "core.subWorkflow",
            Label = trimmedName,
            Position = new NodePosition(centroidX, centroidY),
            Config = callConfig
        };
        remainingNodes.Add(callNode);

        var parentEdges = externalEdges.Select(static e => e with { }).ToList();
        var parentEdgeIds = parentEdges.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);

        // Rewire every incoming boundary edge to callNode.exec.in (preserving style, clearing stale bend).
        foreach (var inEdge in incomingEdges)
        {
            var edgeId = parentEdgeIds.Add(inEdge.Id)
                ? inEdge.Id
                : AllocateUniqueId(inEdge.Id, parentEdgeIds);
            parentEdgeIds.Add(edgeId);
            parentEdges.Add(inEdge with
            {
                Id = edgeId,
                ToNode = callNodeId,
                ToPort = "exec.in",
                Bend = null
            });
        }

        // Rewire single normal exit target to callNode.exec.out.
        if (normalExitTargets.Count == 1)
        {
            var templateEdge = normalExitEdges[0];
            var target = normalExitTargets[0];
            var edgeId = parentEdgeIds.Add(templateEdge.Id)
                ? templateEdge.Id
                : AllocateUniqueId("e_sub_out", parentEdgeIds);
            parentEdgeIds.Add(edgeId);
            parentEdges.Add(new WorkflowEdge
            {
                Id = edgeId,
                FromNode = callNodeId,
                FromPort = "exec.out",
                ToNode = target.ToNode,
                ToPort = target.ToPort,
                Routing = templateEdge.Routing,
                LoopSide = templateEdge.LoopSide,
                AboveNodes = templateEdge.AboveNodes,
                Color = templateEdge.Color,
                Label = templateEdge.Label
            });
        }

        // Rewire single error exit target to callNode.exec.error.
        if (errorExitTargets.Count == 1)
        {
            var templateErr = errorExitEdges[0];
            var target = errorExitTargets[0];
            var edgeId = parentEdgeIds.Add(templateErr.Id)
                ? templateErr.Id
                : AllocateUniqueId("e_sub_err", parentEdgeIds);
            parentEdgeIds.Add(edgeId);
            parentEdges.Add(new WorkflowEdge
            {
                Id = edgeId,
                FromNode = callNodeId,
                FromPort = "exec.error",
                ToNode = target.ToNode,
                ToPort = target.ToPort,
                Routing = templateErr.Routing,
                LoopSide = templateErr.LoopSide,
                AboveNodes = templateErr.AboveNodes,
                Color = templateErr.Color,
                Label = templateErr.Label
            });
        }

        var parentVarsClone = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal);
        foreach (var (k, v) in parent.Variables)
            parentVarsClone[k] = v with { };

        var parentWorkflow = parent with
        {
            RequiredPacks = [],
            Variables = parentVarsClone,
            Nodes = remainingNodes,
            Edges = parentEdges
        };
        parentWorkflow = parentWorkflow with
        {
            RequiredPacks = WorkflowDependencyIndex.InferRequiredPacks(parentWorkflow)
        };

        // Validate both resulting graphs before succeeding.
        var compositeResolver = new OverlayWorkflowResolver(childWorkflow, resolver);
        var childErrors = WorkflowValidator.ValidateForSave(childWorkflow, registry, compositeResolver)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .ToList();
        if (childErrors.Count > 0)
            return Fail("Extracted child workflow failed validation: " + string.Join("; ", childErrors.Select(static e => e.Message)));

        var parentErrors = WorkflowValidator.ValidateForSave(parentWorkflow, registry, compositeResolver)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .ToList();
        if (parentErrors.Count > 0)
            return Fail("Updated parent workflow failed validation: " + string.Join("; ", parentErrors.Select(static e => e.Message)));

        return new SubWorkflowExtractionResult(
            Success: true,
            ChildWorkflow: childWorkflow,
            ParentWorkflow: parentWorkflow,
            CreatedCallNodeId: callNodeId,
            InferredInputs: inferredInputs,
            InferredOutputs: inferredOutputs,
            InferredInOuts: inferredInOuts);
    }

    private static void CollectNodeVariableUsage(
        WorkflowNode node,
        INodeRegistry? registry,
        HashSet<string> reads,
        HashSet<string> writes,
        HashSet<string> intWrites)
    {
        // 1. Writes
        switch (node.Type)
        {
            case "core.setVariable":
                if (TryGetLiteralVarName(node.Config, "name", out var setVar))
                    writes.Add(setVar);
                break;

            case "core.for":
                if (node.Config.ContainsKey("indexVar"))
                {
                    if (TryGetLiteralVarName(node.Config, "indexVar", out var forIdx))
                    {
                        writes.Add(forIdx);
                        intWrites.Add(forIdx);
                    }
                }
                else
                {
                    writes.Add("i");
                    intWrites.Add("i");
                }
                break;

            case "core.forEach":
                if (node.Config.ContainsKey("itemVar"))
                {
                    if (TryGetLiteralVarName(node.Config, "itemVar", out var feItem))
                        writes.Add(feItem);
                }
                else
                {
                    writes.Add("item");
                }

                if (node.Config.ContainsKey("indexVar"))
                {
                    if (TryGetLiteralVarName(node.Config, "indexVar", out var feIdx))
                    {
                        writes.Add(feIdx);
                        intWrites.Add(feIdx);
                    }
                }
                else
                {
                    writes.Add("index");
                    intWrites.Add("index");
                }
                break;

            case "core.transform":
                if (TryGetLiteralVarName(node.Config, "targetVar", out var targetVar))
                    writes.Add(targetVar);
                break;

            case "core.subWorkflow":
                if (node.Config.TryGetValue("outputBindings", out var outRaw) &&
                    SubWorkflowNodeHandler.TryParseOutputBindingMap(outRaw, out var outMap, out _))
                {
                    foreach (var parentVar in outMap.Keys)
                    {
                        if (!string.IsNullOrWhiteSpace(parentVar))
                            writes.Add(parentVar.Trim());
                    }
                }
                break;
        }

        // 2. Reads across parameters
        NodeDefinition? def = null;
        if (registry is not null && registry.TryGet(node.Type, out var handler))
            def = handler.Definition;

        var exprKeys = new HashSet<string>(StringComparer.Ordinal);
        if (def is not null)
        {
            foreach (var p in def.Parameters)
            {
                if (p.FieldType == ParameterFieldType.Expression)
                    exprKeys.Add(p.Key);
            }
        }
        else
        {
            exprKeys.UnionWith(KnownExpressionKeys);
        }

        foreach (var (key, val) in node.Config)
        {
            if (val.Kind != WorkflowValueKind.String && val.Kind != WorkflowValueKind.Json)
                continue;

            var text = val.StringValue;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal) &&
                string.Equals(key, "inputBindings", StringComparison.Ordinal))
            {
                CollectInputBindingReads(val, reads);
                continue;
            }

            if ((string.Equals(node.Type, "core.transform", StringComparison.Ordinal) && string.Equals(key, "fields", StringComparison.Ordinal)) ||
                (string.Equals(node.Type, "core.return", StringComparison.Ordinal) && string.Equals(key, "returnFields", StringComparison.Ordinal)))
            {
                CollectFieldsJsonReads(text, reads);
                continue;
            }

            if (exprKeys.Contains(key))
            {
                if (text.Contains("{{", StringComparison.Ordinal))
                    ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(text, reads);
                else
                    ExpressionEvaluator.ExtractReferencedVariables(text, reads);
            }
            else if (text.Contains("{{", StringComparison.Ordinal))
            {
                ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(text, reads);
            }
        }

        // 3. Reads in post-action completion condition / target
        if (node.Completion is { Enabled: true } comp)
        {
            if (!string.IsNullOrWhiteSpace(comp.Condition))
                ExpressionEvaluator.ExtractReferencedVariables(comp.Condition, reads);
            if (!string.IsNullOrWhiteSpace(comp.PresetTarget) && comp.PresetTarget.Contains("{{", StringComparison.Ordinal))
                ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(comp.PresetTarget, reads);
        }
    }

    private static void CollectInputBindingReads(WorkflowValue raw, HashSet<string> reads)
    {
        if (!SubWorkflowNodeHandler.TryParseInputBindingExpressions(raw, out var entries, out _))
            return;

        foreach (var (_, (valueExpr, isTemplate, isLiteral)) in entries)
        {
            if (isLiteral || string.IsNullOrWhiteSpace(valueExpr))
                continue;

            if (isTemplate || valueExpr.Contains("{{", StringComparison.Ordinal))
                ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(valueExpr, reads);
            else
                ExpressionEvaluator.ExtractReferencedVariables(valueExpr, reads);
        }
    }

    private static void CollectFieldsJsonReads(string jsonText, HashSet<string> reads)
    {
        if (!TransformNodeHandler.TryParseFieldsObject(jsonText, out var doc, out _))
            return;

        using (doc)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                    continue;

                var expr = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(expr))
                    continue;

                if (expr.Contains("{{", StringComparison.Ordinal))
                    ExpressionEvaluator.ExtractReferencedVariablesFromTemplate(expr, reads);
                else
                    ExpressionEvaluator.ExtractReferencedVariables(expr, reads);
            }
        }
    }

    private static bool TryGetLiteralVarName(Dictionary<string, WorkflowValue> config, string key, out string varName)
    {
        varName = string.Empty;
        if (!config.TryGetValue(key, out var val) || val.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(val.StringValue))
            return false;

        var trimmed = val.StringValue.Trim();
        if (trimmed.Contains("{{", StringComparison.Ordinal))
            return false;

        varName = trimmed;
        return true;
    }

    private static WorkflowNode CloneNode(WorkflowNode node, NodePosition position)
    {
        var cfg = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        foreach (var (k, v) in node.Config)
            cfg[k] = v;

        return node with
        {
            Position = position,
            Config = cfg,
            Resilience = node.Resilience with { },
            Completion = node.Completion is not null ? node.Completion with { } : null
        };
    }

    private static string AllocateUniqueId(string preferred, HashSet<string> used)
    {
        if (!used.Contains(preferred))
            return preferred;

        for (var i = 1; i < 10_000; i++)
        {
            var candidate = $"{preferred}_{i}";
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"{preferred}_{Guid.NewGuid():N}"[..32];
    }

    private static string AllocateUniqueNodeId(string prefix, HashSet<string> used)
    {
        for (var i = 1; i < 10_000; i++)
        {
            var candidate = $"{prefix}_{i}";
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"{prefix}_{Guid.NewGuid():N}"[..32];
    }

    private static SubWorkflowExtractionResult Fail(string error)
        => new(false, Error: error);

    private sealed class OverlayWorkflowResolver(WorkflowGraph overlay, IWorkflowResolver? inner) : IWorkflowResolver
    {
        public WorkflowGraph? Get(string id)
            => string.Equals(id, overlay.Id, StringComparison.Ordinal) ? overlay : inner?.Get(id);
    }
}
