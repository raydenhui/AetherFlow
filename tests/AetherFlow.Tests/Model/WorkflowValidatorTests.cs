using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowValidatorTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Fact]
    public void StarterWorkflowPassesStrictRunValidationWithZeroIssues()
    {
        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var issues = WorkflowValidator.ValidateForRun(starter, _registry);
        Assert.Empty(issues);
    }

    [Fact]
    public void ReportsSchemaVersionIdNameAndStartNodeErrors()
    {
        var graph = new WorkflowGraph
        {
            SchemaVersion = 99,
            Id = "../bad id",
            Name = "   ",
            Nodes = [],
            Edges = []
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);
        Assert.Contains(issues, i => i.Code == "INVALID_SCHEMA_VERSION" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.Code == "INVALID_WORKFLOW_ID" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.Code == "EMPTY_WORKFLOW_NAME" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.Code == "MISSING_START_NODE" && i.Severity == ValidationSeverity.Error);

        var multiStart = new WorkflowGraph
        {
            Id = "multi-start",
            Name = "Multi Start",
            Nodes =
            [
                new WorkflowNode { Id = "s1", Type = "core.start" },
                new WorkflowNode { Id = "s2", Type = "core.start" }
            ]
        };
        var multiIssues = WorkflowValidator.ValidateForRun(multiStart, _registry);
        Assert.Contains(multiIssues, i => i.Code == "MULTIPLE_START_NODES" && i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public void ReportsDuplicateIdsDanglingEdgesInvalidPortsAndDuplicateOutgoingEdges()
    {
        var graph = new WorkflowGraph
        {
            Id = "edge-checks",
            Name = "Edge Checks",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "n1", Type = "core.log" },
                new WorkflowNode { Id = "n1", Type = "core.log" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "s", FromPort = "nonexistent.out", ToNode = "n1", ToPort = "nonexistent.in" },
                new WorkflowEdge { Id = "e3", FromNode = "ghost_src", FromPort = "exec.out", ToNode = "ghost_dst", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);
        Assert.Contains(issues, i => i.Code == "DUPLICATE_NODE_ID" && i.NodeId == "n1");
        Assert.Contains(issues, i => i.Code == "DUPLICATE_EDGE_ID" && i.EdgeId == "e1");
        Assert.Contains(issues, i => i.Code == "DUPLICATE_OUTGOING_EDGE" && i.NodeId == "s");
        Assert.Contains(issues, i => i.Code == "INVALID_SOURCE_PORT" && i.EdgeId == "e2");
        Assert.Contains(issues, i => i.Code == "INVALID_TARGET_PORT" && i.EdgeId == "e2");
        Assert.Contains(issues, i => i.Code == "MISSING_EDGE_SOURCE" && i.EdgeId == "e3");
        Assert.Contains(issues, i => i.Code == "MISSING_EDGE_TARGET" && i.EdgeId == "e3");
    }

    [Fact]
    public void GhostNodeIsWarningOnSaveAndErrorOnRun()
    {
        var graph = new WorkflowGraph
        {
            Id = "ghost-wf",
            Name = "Ghost Node",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "g1", Type = "unloaded.customAction" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "g1", ToPort = "exec.in" }
            ]
        };

        var saveIssues = WorkflowValidator.ValidateForSave(graph, _registry);
        var saveGhost = Assert.Single(saveIssues, i => i.Code == "UNKNOWN_NODE_TYPE");
        Assert.Equal(ValidationSeverity.Warning, saveGhost.Severity);
        Assert.Equal("g1", saveGhost.NodeId);

        var runIssues = WorkflowValidator.ValidateForRun(graph, _registry);
        var runGhost = Assert.Single(runIssues, i => i.Code == "UNKNOWN_NODE_TYPE");
        Assert.Equal(ValidationSeverity.Error, runGhost.Severity);
        Assert.Equal("g1", runGhost.NodeId);
    }

    [Fact]
    public void DetectsUnreachableNodesViaBfsAsWarning()
    {
        var graph = new WorkflowGraph
        {
            Id = "unreachable-wf",
            Name = "Unreachable",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "reach", Type = "core.log" },
                new WorkflowNode { Id = "island", Type = "core.log" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "reach", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);
        var warn = Assert.Single(issues);
        Assert.Equal(ValidationSeverity.Warning, warn.Severity);
        Assert.Equal("UNREACHABLE_NODE", warn.Code);
        Assert.Equal("island", warn.NodeId);
    }

    [Fact]
    public void DetectsNegativeResilienceInvalidLoopBoundsExpressionsTemplatesAndRegex()
    {
        var graph = new WorkflowGraph
        {
            Id = "param-checks",
            Name = "Param Checks",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_for",
                    Type = "core.for",
                    Config = new() { ["step"] = WorkflowValue.FromInt(0) },
                    Resilience = new() { TimeoutMs = -1, MaxRetries = -2, RetryDelayMs = -3 }
                },
                new WorkflowNode
                {
                    Id = "n_while",
                    Type = "core.while",
                    Config = new() { ["condition"] = WorkflowValue.FromString("1 + ("), ["maxIterations"] = WorkflowValue.FromInt(0) }
                },
                new WorkflowNode
                {
                    Id = "n_delay",
                    Type = "core.delay",
                    Config = new() { ["durationMs"] = WorkflowValue.FromInt(-50) }
                },
                new WorkflowNode
                {
                    Id = "n_wait",
                    Type = "core.waitUntil",
                    Config = new() { ["condition"] = WorkflowValue.FromString("true"), ["pollIntervalMs"] = WorkflowValue.FromInt(0) }
                },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new() { ["message"] = WorkflowValue.FromString("bad {{ 1 +") }
                },
                new WorkflowNode
                {
                    Id = "n_menu",
                    Type = "game.selectMenu",
                    Config = new() { ["textPattern"] = WorkflowValue.FromString("[unclosed(") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_for", FromPort = "exec.done", ToNode = "n_while", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_delay", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "n_delay", FromPort = "exec.out", ToNode = "n_wait", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "n_wait", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "n_log", FromPort = "exec.out", ToNode = "n_menu", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(graph, _registry);
        Assert.Equal(3, issues.Count(i => i.Code == "INVALID_RESILIENCE" && i.NodeId == "n_for"));
        Assert.Contains(issues, i => i.Code == "INVALID_FOR_STEP" && i.NodeId == "n_for");
        Assert.Contains(issues, i => i.Code == "INVALID_EXPRESSION" && i.NodeId == "n_while");
        Assert.Contains(issues, i => i.Code == "INVALID_MAX_ITERATIONS" && i.NodeId == "n_while");
        Assert.Contains(issues, i => i.Code == "INVALID_DELAY" && i.NodeId == "n_delay");
        Assert.Contains(issues, i => i.Code == "INVALID_POLL_INTERVAL" && i.NodeId == "n_wait");
        Assert.Contains(issues, i => i.Code == "INVALID_TEMPLATE" && i.NodeId == "n_log");
        Assert.Contains(issues, i => i.Code == "INVALID_REGEX" && i.NodeId == "n_menu");

        // Also validate expressions when registry is omitted (ValidateForSave without registry).
        var noRegIssues = WorkflowValidator.ValidateForSave(graph);
        Assert.Contains(noRegIssues, i => i.Code == "INVALID_EXPRESSION" && i.NodeId == "n_while");
    }

    [Fact]
    public void ValidatesSubWorkflowReferencesMissingTargetAndStaticCycles()
    {
        WorkflowGraph MakeCaller(string id, string targetId) => new()
        {
            Id = id,
            Name = id,
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call",
                    Type = "core.subWorkflow",
                    Config = new() { ["workflowId"] = WorkflowValue.FromString(targetId) }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call", ToPort = "exec.in" }
            ]
        };

        // Direct self-cycle
        var selfCycle = MakeCaller("wf-self", "wf-self");
        Assert.Contains(WorkflowValidator.ValidateForRun(selfCycle, _registry),
            i => i.Code == "SUBWORKFLOW_CYCLE" && i.Severity == ValidationSeverity.Error);

        // Indirect cycle A -> B -> A
        var wfA = MakeCaller("wf-a", "wf-b");
        var wfB = MakeCaller("wf-b", "wf-a");
        var cycleResolver = new InMemoryWorkflowResolver(wfA, wfB);
        Assert.Contains(WorkflowValidator.ValidateForRun(wfA, _registry, cycleResolver),
            i => i.Code == "SUBWORKFLOW_CYCLE" && i.Severity == ValidationSeverity.Error);

        // Missing target: Warning on Save, Error on Run
        var dangling = MakeCaller("wf-dangling", "wf-does-not-exist");
        var emptyResolver = new InMemoryWorkflowResolver();
        Assert.Contains(WorkflowValidator.ValidateForSave(dangling, _registry, emptyResolver),
            i => i.Code == "MISSING_SUBWORKFLOW" && i.Severity == ValidationSeverity.Warning);
        Assert.Contains(WorkflowValidator.ValidateForRun(dangling, _registry, emptyResolver),
            i => i.Code == "MISSING_SUBWORKFLOW" && i.Severity == ValidationSeverity.Error);

        // Valid acyclic chain passes cleanly
        var leaf = GraphBuilders.MinimalWorkflow("wf-leaf");
        var validCaller = MakeCaller("wf-parent", "wf-leaf");
        var validResolver = new InMemoryWorkflowResolver(validCaller, leaf);
        Assert.Empty(WorkflowValidator.ValidateForRun(validCaller, _registry, validResolver));
    }

    [Fact]
    public void ValidatesDeprecatedLeveModesAndNewTurnInAndCloseModes()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-node-modes",
            Name = "Node Modes",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "l1", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("complete") } },
                new WorkflowNode { Id = "l2", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("close") } },
                new WorkflowNode { Id = "l3", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("explode") } },
                new WorkflowNode { Id = "ct", Type = "game.completeTurnIn", Config = new() { ["action"] = WorkflowValue.FromString("badAction") } },
                new WorkflowNode { Id = "cw", Type = "game.closeAddons", Config = new() { ["mode"] = WorkflowValue.FromString("badMode") } },
                new WorkflowNode { Id = "sm", Type = "game.selectMenu", Config = new() { ["addonName"] = WorkflowValue.FromString("GuildLeve") } },
                new WorkflowNode { Id = "sm_ok", Type = "game.selectMenu", Config = new() { ["addonName"] = WorkflowValue.FromString("auto") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "l1", FromPort = "exec.out", ToNode = "l2", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "l2", FromPort = "exec.out", ToNode = "l3", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "l3", FromPort = "exec.out", ToNode = "ct", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "ct", FromPort = "exec.out", ToNode = "cw", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "cw", FromPort = "exec.out", ToNode = "sm", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e7", FromNode = "sm", FromPort = "exec.out", ToNode = "sm_ok", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(wf, _registry);
        Assert.Contains(issues, i => i.NodeId == "l1" && i.Code == "DEPRECATED_LEVE_ACTION_MODE" && i.Severity == ValidationSeverity.Warning);
        Assert.Contains(issues, i => i.NodeId == "l2" && i.Code == "DEPRECATED_LEVE_ACTION_MODE" && i.Severity == ValidationSeverity.Warning);
        Assert.Contains(issues, i => i.NodeId == "l3" && i.Code == "INVALID_LEVE_ACTION_MODE" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "ct" && i.Code == "INVALID_JOURNAL_ACTION" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "cw" && i.Code == "INVALID_CLOSE_MODE" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "sm" && i.Code == "INVALID_MENU_ADDON" && i.Severity == ValidationSeverity.Error);
        Assert.DoesNotContain(issues, i => i.NodeId == "sm_ok");
    }

    [Fact]
    public async Task StructuredJsonParams_WithEscapedQuotesInTemplate_SaveValidateAndRun()
    {
        var child = new WorkflowGraph
        {
            Id = "wf-esc-child",
            Name = "Escaped Child",
            Variables = new() { ["msg"] = new() { Type = "string", Direction = "input", Default = WorkflowValue.FromString("") } },
            Nodes =
            [
                new WorkflowNode { Id = "cs", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "cret",
                    Type = "core.return",
                    Config = new() { ["returnFields"] = WorkflowValue.FromString("""{"msg": "{{ \"hi\" }}"}""") }
                }
            ],
            Edges = [new WorkflowEdge { Id = "ce1", FromNode = "cs", FromPort = "exec.out", ToNode = "cret", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "wf-esc-parent",
            Name = "Escaped Parent",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "tx",
                    Type = "core.transform",
                    Config = new()
                    {
                        ["mode"] = WorkflowValue.FromString("setFields"),
                        ["fields"] = WorkflowValue.FromString("""{"msg": "{{ \"hi\" }}"}""")
                    }
                },
                new WorkflowNode
                {
                    Id = "call",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("wf-esc-child"),
                        ["inputBindings"] = WorkflowValue.FromString("""{"msg": "{{ \"hi\" }}"}""")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "tx", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "tx", FromPort = "exec.out", ToNode = "call", ToPort = "exec.in" }
            ]
        };

        var tempDir = Path.Combine(Path.GetTempPath(), $"af-val-esc-{Guid.NewGuid():N}");
        try
        {
            var repo = new AetherFlow.Core.Storage.WorkflowRepository(tempDir);
            // Registry-less validation via Save() must succeed.
            Assert.DoesNotContain(WorkflowValidator.ValidateForSave(child, registry: null), i => i.Severity == ValidationSeverity.Error);
            Assert.DoesNotContain(WorkflowValidator.ValidateForSave(parent, registry: null), i => i.Severity == ValidationSeverity.Error);
            repo.Save(child);
            repo.Save(parent);

            Assert.DoesNotContain(WorkflowValidator.ValidateForRun(parent, _registry, repo), i => i.Severity == ValidationSeverity.Error);

            using var runner = new AetherFlow.Core.Runtime.WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: repo);
            await runner.StartAsync(parent).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AetherFlow.Core.Runtime.RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.Equal("hi", runner.LatestSnapshot.NodePins["tx"].Outputs["msg"].AsString());
            Assert.Equal("hi", runner.LatestSnapshot.NodePins["call"].Outputs["msg"].AsString());
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TransformFields_ReportsInvalidExpressionAndTemplateWithParamKey_AndSelectMenuMatchesRuntime()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-bad-transform-fields",
            Name = "Bad Transform Fields",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "t1",
                    Type = "core.transform",
                    Config = new()
                    {
                        ["mode"] = WorkflowValue.FromString("setFields"),
                        ["fields"] = WorkflowValue.FromString("""{"badExpr": "1 + ", "badTmpl": "{{ 2 + }}"}""")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "t1", ToPort = "exec.in" }]
        };

        var issues = WorkflowValidator.ValidateForRun(wf, _registry);
        Assert.Contains(issues, i => i.NodeId == "t1" && i.Code == "INVALID_EXPRESSION" && i.ParamKey == "fields");
        Assert.Contains(issues, i => i.NodeId == "t1" && i.Code == "INVALID_TEMPLATE" && i.ParamKey == "fields");

        Assert.True(_registry.TryGet("game.selectMenu", out var selectMenu));
        var localeParam = selectMenu.Definition.Parameters.Single(p => p.Key == "localePatterns");
        var luminaParam = selectMenu.Definition.Parameters.Single(p => p.Key == "luminaSheetRef");
        Assert.True(localeParam.AllowExpression);
        Assert.True(luminaParam.AllowExpression);
    }
}
