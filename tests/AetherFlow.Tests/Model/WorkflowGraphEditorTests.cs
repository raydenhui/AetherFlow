using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class WorkflowGraphEditorTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private NodeDefinition Schema(string typeId)
    {
        Assert.True(_registry.TryGet(typeId, out var handler));
        return handler.Definition;
    }

    [Theory]
    [InlineData("My Leve Loop!", "my-leve-loop")]
    [InlineData("   Hello   World   ", "hello-world")]
    [InlineData("GC_Expert-Delivery_01", "gc_expert-delivery_01")]
    [InlineData("!!!", "workflow")]
    [InlineData("", "workflow")]
    [InlineData(null, "workflow")]
    public void SlugifyId_NormalizesArbitraryInputToSafeWorkflowId(string? input, string expected)
    {
        var slug = WorkflowGraphEditor.SlugifyId(input);
        Assert.Equal(expected, slug);
        Assert.True(WorkflowGraph.IsValidId(slug));
    }

    [Fact]
    public void SlugifyId_AvoidsExistingIdCollisionsCaseInsensitively()
    {
        var existing = new[] { "my-loop", "MY-LOOP-2", "my-loop-3" };
        var slug = WorkflowGraphEditor.SlugifyId("My Loop", existing);
        Assert.Equal("my-loop-4", slug);
    }

    [Fact]
    public void SlugifyId_TruncatesOver64CharsAndPreservesSuffixUniqueness()
    {
        var longName = new string('a', 90);
        var slug1 = WorkflowGraphEditor.SlugifyId(longName);
        var slug2 = WorkflowGraphEditor.SlugifyId(longName, [slug1]);

        Assert.True(slug1.Length <= 64);
        Assert.True(slug2.Length <= 64);
        Assert.NotEqual(slug1, slug2);
        Assert.True(WorkflowGraph.IsValidId(slug1));
        Assert.True(WorkflowGraph.IsValidId(slug2));
    }

    [Fact]
    public void CreateBlank_ProducesValidSingleStartWorkflow()
    {
        var wf = WorkflowGraphEditor.CreateBlank("my-wf", "My WF", "Desc", defaultTimeoutMs: 12000, defaultMaxRetries: 2);
        Assert.Equal("my-wf", wf.Id);
        Assert.Equal("My WF", wf.Name);
        Assert.Equal("Desc", wf.Description);
        var start = Assert.Single(wf.Nodes);
        Assert.Equal("core.start", start.Type);
        Assert.Equal(12000, start.Resilience.TimeoutMs);
        Assert.Equal(2, start.Resilience.MaxRetries);
        Assert.Empty(WorkflowValidator.ValidateForRun(wf, _registry));
    }

    [Fact]
    public void UpdateMetadata_UpdatesIdNameAndDescriptionWithoutMutatingOriginal()
    {
        var orig = WorkflowGraphEditor.CreateBlank("orig-id", "Orig Name", "Old");
        var next = WorkflowGraphEditor.UpdateMetadata(orig, newId: "new-id", newName: "New Name", newDescription: "New Desc");

        Assert.Equal("orig-id", orig.Id);
        Assert.Equal("new-id", next.Id);
        Assert.Equal("New Name", next.Name);
        Assert.Equal("New Desc", next.Description);
    }

    [Fact]
    public void AddNode_CreatesNodeWithSchemaDefaultsForAllBuiltInNodesExceptDuplicateStart()
    {
        var wf = WorkflowGraphEditor.CreateBlank("all-nodes", "All Nodes");
        var defs = _registry.GetDefinitions();

        foreach (var def in defs)
        {
            var (next, added) = WorkflowGraphEditor.AddNode(wf, def);
            if (def.TypeId == "core.start")
            {
                Assert.Null(added);
            }
            else
            {
                Assert.NotNull(added);
                Assert.Equal(def.TypeId, added!.Type);
                Assert.Equal(def.DisplayName, added.Label);
                foreach (var param in def.Parameters)
                {
                    Assert.True(added.Config.ContainsKey(param.Key));
                }
                wf = next;
            }
        }

        Assert.Equal(defs.Count, wf.Nodes.Count);
        Assert.Equal(defs.Count, wf.Nodes.Select(n => n.Id).Distinct().Count());
    }

    [Fact]
    public void UpdateNodeLabelPositionParameterAndResilience_ProducesImmutableUpdatedGraph()
    {
        var wf = WorkflowGraphEditor.CreateBlank("edit-node", "Edit Node");
        (wf, var logNode) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        Assert.NotNull(logNode);

        wf = WorkflowGraphEditor.UpdateNodeLabel(wf, logNode!.Id, "Step 1 Log");
        wf = WorkflowGraphEditor.UpdateNodePosition(wf, logNode.Id, 420.6, 180.4);
        wf = WorkflowGraphEditor.UpdateNodeParameter(wf, logNode.Id, "message", WorkflowValue.FromString("Hello {{ vars.x }}"));
        wf = WorkflowGraphEditor.UpdateNodeResilience(wf, logNode.Id, timeoutMs: 5000, maxRetries: 3, retryDelayMs: 250);

        var updated = wf.Nodes.Single(n => n.Id == logNode.Id);
        Assert.Equal("Step 1 Log", updated.Label);
        Assert.Equal(new NodePosition(421, 180), updated.Position);
        Assert.Equal("Hello {{ vars.x }}", updated.Config["message"].AsString());
        Assert.Equal(5000, updated.Resilience.TimeoutMs);
        Assert.Equal(3, updated.Resilience.MaxRetries);
        Assert.Equal(250, updated.Resilience.RetryDelayMs);
    }

    [Fact]
    public void UpdateNodeResilience_ClampsNegativeValuesToZero()
    {
        var wf = WorkflowGraphEditor.CreateBlank("clamp-res", "Clamp");
        (wf, var delayNode) = WorkflowGraphEditor.AddNode(wf, Schema("core.delay"));
        wf = WorkflowGraphEditor.UpdateNodeResilience(wf, delayNode!.Id, timeoutMs: -50, maxRetries: -3, retryDelayMs: -10);

        var updated = wf.Nodes.Single(n => n.Id == delayNode.Id);
        Assert.Equal(0, updated.Resilience.TimeoutMs);
        Assert.Equal(0, updated.Resilience.MaxRetries);
        Assert.Equal(0, updated.Resilience.RetryDelayMs);
    }

    [Fact]
    public void ReplaceNodeConfigFromJson_ValidatesJsonObjectsAndRejectsInvalidPayloads()
    {
        var wf = WorkflowGraphEditor.CreateBlank("ghost-cfg", "Ghost Config");
        wf = wf with
        {
            Nodes =
            [
                .. wf.Nodes,
                new WorkflowNode { Id = "g1", Type = "custom.ghost", Config = new() { ["a"] = WorkflowValue.FromInt(1) } }
            ]
        };

        var (okWf, okErr) = WorkflowGraphEditor.ReplaceNodeConfigFromJson(wf, "g1", """{"dest":"Gridania","fly":true,"radius":3.5}""");
        Assert.Null(okErr);
        var ghost = okWf.Nodes.Single(n => n.Id == "g1");
        Assert.Equal("Gridania", ghost.Config["dest"].AsString());
        Assert.True(ghost.Config["fly"].AsBool());
        Assert.Equal(3.5, ghost.Config["radius"].AsDouble());

        var (_, arrayErr) = WorkflowGraphEditor.ReplaceNodeConfigFromJson(wf, "g1", "[1,2,3]");
        Assert.NotNull(arrayErr);

        var (_, syntaxErr) = WorkflowGraphEditor.ReplaceNodeConfigFromJson(wf, "g1", "{bad");
        Assert.NotNull(syntaxErr);

        var (_, emptyErr) = WorkflowGraphEditor.ReplaceNodeConfigFromJson(wf, "g1", "   ");
        Assert.NotNull(emptyErr);
    }

    [Fact]
    public void DuplicateAndDeleteNode_ProtectsStartNodeAndCascadesEdges()
    {
        var wf = WorkflowGraphEditor.CreateBlank("dup-del", "Dup Del");
        (wf, var n1) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        (wf, var e1) = WorkflowGraphEditor.Connect(wf, "n_start", "exec.out", n1!.Id, "exec.in");
        Assert.NotNull(e1);

        // Cannot duplicate or delete core.start
        var (_, startDup) = WorkflowGraphEditor.DuplicateNode(wf, "n_start");
        Assert.Null(startDup);
        var (_, startDel) = WorkflowGraphEditor.DeleteNode(wf, "n_start");
        Assert.False(startDel);

        // Duplicate regular node
        (wf, var copy) = WorkflowGraphEditor.DuplicateNode(wf, n1.Id);
        Assert.NotNull(copy);
        Assert.NotEqual(n1.Id, copy!.Id);
        Assert.Equal(n1.Position.X + 48, copy.Position.X);

        // Deleting n1 cascades edge e1
        (wf, var deleted) = WorkflowGraphEditor.DeleteNode(wf, n1.Id);
        Assert.True(deleted);
        Assert.DoesNotContain(wf.Nodes, n => n.Id == n1.Id);
        Assert.Empty(wf.Edges);
    }

    [Fact]
    public void MoveNodeOrder_ReordersNodesWithinBounds()
    {
        var wf = WorkflowGraphEditor.CreateBlank("order", "Order");
        (wf, var n1) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        (wf, var n2) = WorkflowGraphEditor.AddNode(wf, Schema("core.delay"));

        wf = WorkflowGraphEditor.MoveNodeOrder(wf, n2!.Id, -1);
        Assert.Equal(n2.Id, wf.Nodes[1].Id);
        Assert.Equal(n1!.Id, wf.Nodes[2].Id);

        wf = WorkflowGraphEditor.MoveNodeOrder(wf, n2.Id, +10);
        Assert.Equal(n2.Id, wf.Nodes[^1].Id);
    }

    [Fact]
    public void ConnectDisconnectAndUpdateEdgeStyle_EnforcesGraphInvariants()
    {
        var wf = WorkflowGraphEditor.CreateBlank("edges", "Edges");
        (wf, var n1) = WorkflowGraphEditor.AddNode(wf, Schema("core.if"));
        (wf, var n2) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        (wf, var n3) = WorkflowGraphEditor.AddNode(wf, Schema("core.delay"));

        // Reject self-loop, reversed ports, missing nodes
        Assert.Null(WorkflowGraphEditor.Connect(wf, n1!.Id, "exec.true", n1.Id, "exec.in").Added);
        Assert.Null(WorkflowGraphEditor.Connect(wf, n1.Id, "exec.in", n2!.Id, "exec.in").Added);
        Assert.Null(WorkflowGraphEditor.Connect(wf, n1.Id, "exec.true", n2.Id, "exec.out").Added);
        Assert.Null(WorkflowGraphEditor.Connect(wf, "missing", "exec.out", n2.Id, "exec.in").Added);

        // Connect and replace same outgoing port
        (wf, var e1) = WorkflowGraphEditor.Connect(wf, n1.Id, "exec.true", n2.Id, "exec.in");
        Assert.NotNull(e1);
        (wf, var e2) = WorkflowGraphEditor.Connect(wf, n1.Id, "exec.true", n3!.Id, "exec.in");
        Assert.NotNull(e2);
        Assert.Single(wf.Edges);
        Assert.Equal(n3.Id, wf.Edges[0].ToNode);

        // Update wire style & clear fields
        wf = WorkflowGraphEditor.UpdateEdgeStyle(wf, e2!.Id, routing: "step", loopSide: "bottom", aboveNodes: true, color: "#10b981", label: "Yes");
        var styled = wf.Edges.Single();
        Assert.Equal("step", styled.Routing);
        Assert.Equal("bottom", styled.LoopSide);
        Assert.True(styled.AboveNodes);
        Assert.Equal("#10b981", styled.Color);
        Assert.Equal("Yes", styled.Label);

        wf = WorkflowGraphEditor.UpdateEdgeStyle(wf, e2.Id, clearRouting: true, clearColor: true, clearLabel: true, clearAboveNodes: true);
        var cleared = wf.Edges.Single();
        Assert.Null(cleared.Routing);
        Assert.Null(cleared.Color);
        Assert.Null(cleared.Label);
        Assert.Null(cleared.AboveNodes);

        // Disconnect port
        wf = WorkflowGraphEditor.DisconnectPort(wf, n1.Id, "exec.true");
        Assert.Empty(wf.Edges);
    }

    [Fact]
    public void VariableCrud_SupportsAddUpdateRenameDeleteAndCoercion()
    {
        var wf = WorkflowGraphEditor.CreateBlank("vars", "Vars");

        (wf, var added) = WorkflowGraphEditor.AddVariable(wf, "maxLoops", "int", "7", exposed: true, label: "Max Loops");
        Assert.True(added);
        Assert.Equal(7L, wf.Variables["maxLoops"].Default.AsInt());

        // Reject duplicate or blank
        Assert.False(WorkflowGraphEditor.AddVariable(wf, "maxLoops", "int", "1").Added);
        Assert.False(WorkflowGraphEditor.AddVariable(wf, "  ", "string", "").Added);

        // Update type coerces default
        (wf, var updated) = WorkflowGraphEditor.UpdateVariable(wf, "maxLoops", type: "bool", rawDefault: "true", exposed: false);
        Assert.True(updated);
        Assert.Equal("bool", wf.Variables["maxLoops"].Type);
        Assert.True(wf.Variables["maxLoops"].Default.AsBool());
        Assert.False(wf.Variables["maxLoops"].Exposed);

        // Rename preserves value
        (wf, var renamed) = WorkflowGraphEditor.RenameVariable(wf, "maxLoops", "enabledFlag");
        Assert.True(renamed);
        Assert.False(wf.Variables.ContainsKey("maxLoops"));
        Assert.True(wf.Variables["enabledFlag"].Default.AsBool());

        // Delete
        (wf, var deleted) = WorkflowGraphEditor.DeleteVariable(wf, "enabledFlag");
        Assert.True(deleted);
        Assert.Empty(wf.Variables);
    }

    [Theory]
    [InlineData("42", ParameterFieldType.Int, WorkflowValueKind.Int)]
    [InlineData("{{ vars.x }}", ParameterFieldType.Int, WorkflowValueKind.String)]
    [InlineData("3.25", ParameterFieldType.Float, WorkflowValueKind.Double)]
    [InlineData("{{ vars.dist }}", ParameterFieldType.Float, WorkflowValueKind.String)]
    [InlineData("true", ParameterFieldType.Bool, WorkflowValueKind.Bool)]
    [InlineData("false", ParameterFieldType.Bool, WorkflowValueKind.Bool)]
    [InlineData("1037282", ParameterFieldType.NpcPicker, WorkflowValueKind.Int)]
    [InlineData("36116", ParameterFieldType.ItemPicker, WorkflowValueKind.Int)]
    [InlineData("leveAllowances() > 0", ParameterFieldType.Expression, WorkflowValueKind.String)]
    [InlineData("SelectString", ParameterFieldType.AddonPicker, WorkflowValueKind.String)]
    public void ParseParameterInput_PreservesTemplatesAndCoercesTypedLiterals(
        string raw, ParameterFieldType fieldType, WorkflowValueKind expectedKind)
    {
        var val = WorkflowGraphEditor.ParseParameterInput(raw, fieldType);
        Assert.Equal(expectedKind, val.Kind);
    }

    [Fact]
    public void ImportAndExportJson_RoundTripAndAutoDeduplicateIdWhenNotOverwriting()
    {
        var wf = WorkflowGraphEditor.CreateBlank("export-me", "Export Me");
        (wf, var log) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        (wf, _) = WorkflowGraphEditor.Connect(wf, "n_start", "exec.out", log!.Id, "exec.in");

        var exp = WorkflowGraphEditor.ExportToJson(wf);
        Assert.True(exp.Success);
        Assert.NotNull(exp.Json);

        var impDedup = WorkflowGraphEditor.ImportFromJson(exp.Json!, _registry, existingIds: ["export-me"], overwrite: false);
        Assert.True(impDedup.Success);
        Assert.Equal("export-me-2", impDedup.Workflow!.Id);

        var impOver = WorkflowGraphEditor.ImportFromJson(exp.Json!, _registry, existingIds: ["export-me"], overwrite: true);
        Assert.True(impOver.Success);
        Assert.Equal("export-me", impOver.Workflow!.Id);

        Assert.False(WorkflowGraphEditor.ImportFromJson("not-json").Success);
        Assert.False(WorkflowGraphEditor.ImportFromJson("").Success);
    }

    [Fact]
    public void EvaluateHealthAndFilterWorkflows_ClassifiesValidWarningsAndInvalid()
    {
        var valid = WorkflowGraphEditor.CreateBlank("wf-valid", "Valid Flow", "Ready");

        var withWarn = WorkflowGraphEditor.CreateBlank("wf-warn", "Warn Flow", "Has orphan");
        (withWarn, _) = WorkflowGraphEditor.AddNode(withWarn, Schema("core.log"));

        var invalid = WorkflowGraphEditor.CreateBlank("wf-bad", "Bad Flow", "Missing subworkflow");
        (invalid, var sub) = WorkflowGraphEditor.AddNode(invalid, Schema("core.subWorkflow"));
        (invalid, _) = WorkflowGraphEditor.Connect(invalid, "n_start", "exec.out", sub!.Id, "exec.in");

        Assert.Equal(WorkflowHealthStatus.Valid, WorkflowGraphEditor.EvaluateHealth(valid, _registry).Status);
        Assert.Equal(WorkflowHealthStatus.Warnings, WorkflowGraphEditor.EvaluateHealth(withWarn, _registry).Status);
        Assert.Equal(WorkflowHealthStatus.Invalid, WorkflowGraphEditor.EvaluateHealth(invalid, _registry).Status);

        var all = new[] { valid, withWarn, invalid };
        Assert.Single(WorkflowGraphEditor.FilterWorkflows(all, _registry, null, null, WorkflowHealthStatus.Valid));
        Assert.Single(WorkflowGraphEditor.FilterWorkflows(all, _registry, null, null, WorkflowHealthStatus.Warnings));
        Assert.Single(WorkflowGraphEditor.FilterWorkflows(all, _registry, null, null, WorkflowHealthStatus.Invalid));
        Assert.Single(WorkflowGraphEditor.FilterWorkflows(all, _registry, null, "orphan", null));
    }

    [Fact]
    public void FilterWorkflows_PreEvaluatedHealthMap_FiltersByStatusSearchAndMissingEntries()
    {
        var valid = WorkflowGraphEditor.CreateBlank("wf-valid", "Valid Crafting Flow", "Craft food");
        var withWarn = WorkflowGraphEditor.CreateBlank("wf-warn", "Leve Turn-In", "Has orphan node");
        (withWarn, var logNode) = WorkflowGraphEditor.AddNode(withWarn, Schema("core.log"));
        withWarn = WorkflowGraphEditor.UpdateNodeLabel(withWarn, logNode!.Id, "Emit Audit");

        var unindexed = WorkflowGraphEditor.CreateBlank("wf-unindexed", "Unindexed Flow", "Missing from map");

        var healthById = new Dictionary<string, WorkflowHealthSummary>(StringComparer.Ordinal)
        {
            [valid.Id] = WorkflowGraphEditor.EvaluateHealth(valid, _registry),
            [withWarn.Id] = WorkflowGraphEditor.EvaluateHealth(withWarn, _registry)
        };

        var all = new[] { valid, withWarn, unindexed };

        // Status filter uses precomputed map and excludes workflows missing from healthById.
        var validOnly = WorkflowGraphEditor.FilterWorkflows(all, healthById, null, WorkflowHealthStatus.Valid);
        Assert.Equal([valid.Id], validOnly.Select(static w => w.Id));

        var warnOnly = WorkflowGraphEditor.FilterWorkflows(all, healthById, null, WorkflowHealthStatus.Warnings);
        Assert.Equal([withWarn.Id], warnOnly.Select(static w => w.Id));

        Assert.Empty(WorkflowGraphEditor.FilterWorkflows(all, healthById, null, WorkflowHealthStatus.Invalid));

        // Null status filter includes workflows missing from healthById and matches across Name, ID, Description, Node Label, and Node Type.
        Assert.Equal(3, WorkflowGraphEditor.FilterWorkflows(all, healthById, "   ", null).Count);
        Assert.Equal([valid.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "crafting", null).Select(static w => w.Id));
        Assert.Equal([unindexed.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "wf-unindexed", null).Select(static w => w.Id));
        Assert.Equal([withWarn.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "orphan", null).Select(static w => w.Id));
        Assert.Equal([withWarn.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "emit audit", null).Select(static w => w.Id));
        Assert.Equal([withWarn.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "core.log", null).Select(static w => w.Id));
        Assert.Equal([withWarn.Id], WorkflowGraphEditor.FilterWorkflows(all, healthById, "emit audit", WorkflowHealthStatus.Warnings).Select(static w => w.Id));
        Assert.Empty(WorkflowGraphEditor.FilterWorkflows(all, healthById, "emit audit", WorkflowHealthStatus.Valid));
    }

    [Fact]
    public void SeededRandomEditingSequences_PreserveGraphInvariantsAcross200Runs()
    {
        var rng = new Random(20260422);
        var addableDefs = _registry.GetDefinitions().Where(d => d.TypeId != "core.start").ToList();

        for (var trial = 0; trial < 200; trial++)
        {
            var wf = WorkflowGraphEditor.CreateBlank($"prop-{trial}", $"Prop {trial}");
            for (var step = 0; step < 15; step++)
            {
                var op = rng.Next(6);
                if (op == 0 && wf.Nodes.Count < 8)
                {
                    var def = addableDefs[rng.Next(addableDefs.Count)];
                    (wf, _) = WorkflowGraphEditor.AddNode(wf, def);
                }
                else if (op == 1 && wf.Nodes.Count >= 2)
                {
                    var a = wf.Nodes[rng.Next(wf.Nodes.Count)];
                    var b = wf.Nodes[rng.Next(wf.Nodes.Count)];
                    var outPort = _registry.TryGet(a.Type, out var h) && h.Definition.ExecOutputs.Count > 0
                        ? h.Definition.ExecOutputs[rng.Next(h.Definition.ExecOutputs.Count)].Id
                        : "exec.out";
                    (wf, _) = WorkflowGraphEditor.Connect(wf, a.Id, outPort, b.Id, "exec.in");
                }
                else if (op == 2 && wf.Nodes.Count > 1)
                {
                    var victim = wf.Nodes[rng.Next(wf.Nodes.Count)];
                    (wf, _) = WorkflowGraphEditor.DeleteNode(wf, victim.Id);
                }
                else if (op == 3 && wf.Edges.Count > 0)
                {
                    var e = wf.Edges[rng.Next(wf.Edges.Count)];
                    wf = WorkflowGraphEditor.UpdateEdgeStyle(wf, e.Id, routing: rng.Next(2) == 0 ? "step" : "bezier", label: "L");
                }
                else if (op == 4)
                {
                    (wf, _) = WorkflowGraphEditor.AddVariable(wf, $"v{rng.Next(4)}", "int", rng.Next(0, 10).ToString());
                }
                else if (op == 5 && wf.Nodes.Count > 1)
                {
                    var target = wf.Nodes[rng.Next(wf.Nodes.Count)];
                    (wf, _) = WorkflowGraphEditor.DuplicateNode(wf, target.Id);
                }

                // Assert core invariants after every mutation
                Assert.Single(wf.Nodes, n => n.Type == "core.start");
                var nodeIds = wf.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
                Assert.Equal(wf.Nodes.Count, nodeIds.Count);
                Assert.Equal(wf.Edges.Count, wf.Edges.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count());
                foreach (var edge in wf.Edges)
                {
                    Assert.Contains(edge.FromNode, nodeIds);
                    Assert.Contains(edge.ToNode, nodeIds);
                    Assert.NotEqual(edge.FromNode, edge.ToNode);
                }
            }
        }
    }

    [Fact]
    public void EffectiveParameterValueAndVisibility_MatchLegacyCloseAddonsAndExpressionFailOpen()
    {
        var closeDef = Schema("game.closeAddons");
        var modeParam = closeDef.Parameters.Single(p => p.Key == "mode");
        var addonNamesParam = closeDef.Parameters.Single(p => p.Key == "addonNames");

        // Legacy saved node: has addonNames without mode -> effective mode is 'specific' and addonNames is visible
        var legacyNode = new WorkflowNode
        {
            Id = "cw_legacy",
            Type = "game.closeAddons",
            Config = new() { ["addonNames"] = WorkflowValue.FromString("GuildLeve,Request") }
        };
        Assert.Equal("specific", WorkflowGraphEditor.GetEffectiveParameterValue(legacyNode, modeParam).AsString());
        Assert.True(WorkflowGraphEditor.IsParameterVisible(addonNamesParam, legacyNode, closeDef));

        // New default node: no config -> effective mode is 'all' and addonNames is hidden
        var defaultNode = new WorkflowNode { Id = "cw_default", Type = "game.closeAddons" };
        Assert.Equal("all", WorkflowGraphEditor.GetEffectiveParameterValue(defaultNode, modeParam).AsString());
        Assert.False(WorkflowGraphEditor.IsParameterVisible(addonNamesParam, defaultNode, closeDef));

        // Expression-driven controller fails open so dependent field stays editable
        var exprNode = new WorkflowNode
        {
            Id = "cw_expr",
            Type = "game.closeAddons",
            Config = new() { ["mode"] = WorkflowValue.FromString("{{ vars.closeMode }}") }
        };
        Assert.True(WorkflowGraphEditor.IsParameterVisible(addonNamesParam, exprNode, closeDef));
    }
}
