using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class ExpressionsAndValidationE2ETests
{
    private sealed class CustomValidatedNodeHandler : INodeHandler, INodeValidator
    {
        public string TypeId => "custom.validated";

        public NodeDefinition Definition { get; } = new(
            TypeId: "custom.validated",
            DisplayName: "Custom Validated",
            Category: "Test",
            Description: "Custom validator probe.",
            AccentColor: "#123456",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs: [new PortDefinition("exec.out", "Out")],
            Parameters: [new ParameterDefinition("token", "Token", ParameterFieldType.String, DefaultValue: WorkflowValue.FromString(""))]);

        public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(node.Config.TryGetValue("token", out var v) ? v.AsString() : null))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "CUSTOM_TOKEN_REQUIRED",
                    "Custom token is required.",
                    NodeId: node.Id,
                    ParamKey: "token"));
            }
        }

        public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
            => Task.FromResult(NodeResult.Next());
    }

    // E2E-D2-T1-01 (#81)
    [Fact]
    public async Task E2E_D2_T1_01_StructuredJsonCsvParamsAndEscapedQuotes_ValidateAndExecute()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.Gateway.LuminaSheetRefs["Addon:1234"] = "Turn In \"Special\"";
        harness.Gateway.SelectMenuHandler = (_, pattern, _) => new MenuSelectResult(true, pattern ?? "", 0);
        harness.Gateway.OpenAddon("SelectString");

        var child = new WorkflowGraph
        {
            Id = "d2-json-child",
            Name = "JSON Child",
            Variables = new(StringComparer.Ordinal)
            {
                ["greeting"] = new() { Type = "string", Default = WorkflowValue.FromString(""), Direction = "input", Required = true },
                ["reply"] = new() { Type = "string", Default = WorkflowValue.FromString(""), Direction = "output" }
            },
            Nodes =
            [
                new() { Id = "c_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c_ret",
                    Type = "core.return",
                    Label = "Return",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["returnFields"] = WorkflowValue.FromString("{\"reply\":\"vars.greeting + '!'\"}")
                    }
                }
            ],
            Edges = [new() { Id = "ce1", FromNode = "c_start", FromPort = "exec.out", ToNode = "c_ret", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "d2-json-parent",
            Name = "JSON Parent",
            Variables = new(StringComparer.Ordinal)
            {
                ["reply"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new() { Id = "p_start", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "p_sub",
                    Type = "core.subWorkflow",
                    Label = "Call Child",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("d2-json-child"),
                        ["inputBindings"] = WorkflowValue.FromString("{\"greeting\":\"{{ \\\"quoted\\\" }}\"}"),
                        ["outputBindings"] = WorkflowValue.FromString("{\"reply\":\"reply\"}")
                    }
                },
                new()
                {
                    Id = "p_tx",
                    Type = "core.transform",
                    Label = "Transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["fields"] = WorkflowValue.FromString("{\"label\":\"\\\"ok\\\" + ':' + vars.reply\"}")
                    }
                },
                new()
                {
                    Id = "p_menu",
                    Type = "game.selectMenu",
                    Label = "Menu",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["addonName"] = WorkflowValue.FromString("SelectString"),
                        ["localePatterns"] = WorkflowValue.FromString("{\"en\":\"Turn In \\\"Special\\\"\"}"),
                        ["luminaSheetRef"] = WorkflowValue.FromString("Addon:1234"),
                        ["settleMs"] = WorkflowValue.FromInt(50)
                    }
                }
            ],
            Edges =
            [
                new() { Id = "pe1", FromNode = "p_start", FromPort = "exec.out", ToNode = "p_sub", ToPort = "exec.in" },
                new() { Id = "pe2", FromNode = "p_sub", FromPort = "exec.out", ToNode = "p_tx", ToPort = "exec.in" },
                new() { Id = "pe3", FromNode = "p_tx", FromPort = "exec.out", ToNode = "p_menu", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        var issuesWithRegistry = WorkflowValidator.ValidateForSave(parent, harness.Registry, harness.Repository);
        var issuesWithoutRegistry = WorkflowValidator.ValidateForSave(parent, registry: null, resolver: harness.Repository);
        Assert.DoesNotContain(issuesWithRegistry, static i => i.Code == "INVALID_TEMPLATE");
        Assert.DoesNotContain(issuesWithoutRegistry, static i => i.Code == "INVALID_TEMPLATE");

        var runTask = harness.Runner.StartAsync(parent, new RunStartOptions());
        await harness.DriveClockUntilCompleteAsync(runTask);

        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("quoted!", harness.Runner.LatestSnapshot.Variables["reply"].AsString());
        Assert.Equal("ok:quoted!", harness.Runner.LatestSnapshot.NodePins["p_tx"].Outputs["label"].AsString());
    }

    // E2E-D2-T1-02 (#100)
    [Fact]
    public void E2E_D2_T1_02_INodeValidatorHook_AndParamKeyCoverageOnBuiltInSites()
    {
        var registry = new BuiltInNodeRegistry();
        registry.RegisterProvider(new TestProvider(new CustomValidatedNodeHandler()));

        var customGraph = new WorkflowGraph
        {
            Id = "d2-custom-val",
            Name = "Custom Val",
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start" },
                new() { Id = "n_custom", Type = "custom.validated", Label = "Custom", Config = new(StringComparer.Ordinal) { ["token"] = WorkflowValue.FromString("") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_custom", ToPort = "exec.in" }]
        };

        var customIssues = WorkflowValidator.ValidateForRun(customGraph, registry);
        var customIssue = Assert.Single(customIssues, static i => i.Code == "CUSTOM_TOKEN_REQUIRED");
        Assert.Equal("token", customIssue.ParamKey);

        var tempDir = Path.Combine(Path.GetTempPath(), $"af-d2-val-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new WorkflowRepository(tempDir);
            repo.Save(new WorkflowGraph
            {
                Id = "d2-child-contract",
                Name = "Child",
                Variables = new(StringComparer.Ordinal)
                {
                    ["req"] = new() { Type = "int", Default = WorkflowValue.Null, Direction = "input", Required = true }
                },
                Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }]
            });

            var builtInProbe = new WorkflowGraph
            {
                Id = "d2-builtin-params",
                Name = "Probe",
                Nodes =
                [
                    new() { Id = "n_start", Type = "core.start", Label = "Start" },
                    new()
                    {
                        Id = "n_each",
                        Type = "core.forEach",
                        Label = "Each",
                        Config = new(StringComparer.Ordinal) { ["itemsExpression"] = WorkflowValue.FromString("1 +") }
                    },
                    new()
                    {
                        Id = "n_sub",
                        Type = "core.subWorkflow",
                        Label = "Sub",
                        Config = new(StringComparer.Ordinal)
                        {
                            ["workflowId"] = WorkflowValue.FromString("d2-child-contract"),
                            ["outputBindings"] = WorkflowValue.FromString("{invalid-json")
                        }
                    },
                    new()
                    {
                        Id = "n_sub2",
                        Type = "core.subWorkflow",
                        Label = "Sub2",
                        Config = new(StringComparer.Ordinal)
                        {
                            ["workflowId"] = WorkflowValue.FromString("d2-child-contract"),
                            ["outputBindings"] = WorkflowValue.FromString("{\"localVar\":\"nope\"}")
                        }
                    }
                ],
                Edges =
                [
                    new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_each", ToPort = "exec.in" },
                    new() { Id = "e2", FromNode = "n_each", FromPort = "exec.done", ToNode = "n_sub", ToPort = "exec.in" },
                    new() { Id = "e3", FromNode = "n_sub", FromPort = "exec.out", ToNode = "n_sub2", ToPort = "exec.in" }
                ]
            };

            var issues = WorkflowValidator.ValidateForRun(builtInProbe, registry, repo);
            Assert.Contains(issues, static i => i.NodeId == "n_each" && i.ParamKey == "itemsExpression");
            Assert.Contains(issues, static i => i.Code == "INVALID_OUTPUT_BINDINGS" && i.ParamKey == "outputBindings");
            Assert.Contains(issues, static i => i.Code == "MISSING_REQUIRED_SUBWORKFLOW_INPUT" && i.ParamKey == "inputBindings");
            Assert.Contains(issues, static i => i.Code == "UNDECLARED_SUBWORKFLOW_OUTPUT" && i.ParamKey == "outputBindings");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // E2E-D2-T1-03 (#112)
    [Fact]
    public async Task E2E_D2_T1_03_SevenNewExpressionHelpersAndClientLanguage_WorkAcrossCoreAndWs()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.Time.Advance(new DateTimeOffset(2026, 6, 15, 12, 34, 56, 789, TimeSpan.Zero) - harness.Time.GetUtcNow());
        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { ClientLanguage = "Japanese" };

        var client = await harness.ConnectClientAsync();
        var catalogRes = await client.RpcAsync("expression.getCatalog");
        Assert.True(catalogRes.GetProperty("ok").GetBoolean());
        var catalogJson = catalogRes.GetProperty("result").GetRawText();
        foreach (var sym in new[] { "replace", "startsWith", "endsWith", "floor", "ceil", "abs", "now", "character.clientLanguage" })
            Assert.Contains(sym, catalogJson, StringComparison.Ordinal);

        var t0 = await client.RpcAsync("expression.eval", new { expression = "now()" });
        var ms0 = t0.GetProperty("result").GetProperty("value").GetInt64();
        harness.Time.Advance(TimeSpan.FromSeconds(5));
        var t1 = await client.RpcAsync("expression.eval", new { expression = "now()" });
        var ms1 = t1.GetProperty("result").GetProperty("value").GetInt64();
        Assert.Equal(5000L, ms1 - ms0);

        var checks = new (string Expr, Func<WorkflowValue, bool> Check)[]
        {
            ("replace('a-b-c', '-', '_')", static v => v.AsString() == "a_b_c"),
            ("startsWith('AetherFlow', 'Aether')", static v => v.AsBool()),
            ("endsWith('AetherFlow', 'Flow')", static v => v.AsBool()),
            ("floor(3.9)", static v => v.AsInt() == 3),
            ("ceil(3.1)", static v => v.AsInt() == 4),
            ("abs(-42)", static v => v.AsInt() == 42),
            ("character.clientLanguage", static v => v.AsString() == "Japanese")
        };

        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            harness.Gateway,
            Time: harness.Time);

        foreach (var (expr, check) in checks)
            Assert.True(check(await eval.EvaluateAsync(expr, ctx, CancellationToken.None)), $"Expression failed: {expr}");
    }

    // E2E-D2-T2-01 (#100)
    [Fact]
    public async Task E2E_D2_T2_01_ValuesEqualAndTryCompare_MatchAcrossBinaryOperatorsAndDataHelpers()
    {
        var eval = new ExpressionEvaluator();
        var gw = new FakeGameGateway();
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["arr"] = WorkflowValue.FromJsonStrict("[{\"v\":1},{\"v\":1.0},{\"v\":2}]"),
            ["scalars"] = WorkflowValue.FromJsonStrict("[1, 1.0, \"2\", true, null]")
        };
        var ctx = new ExpressionContext(
            vars,
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw);

        Assert.True((await eval.EvaluateAsync("1 == 1.0", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("includes(vars.scalars, 1.0)", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("1 < 2", ctx, CancellationToken.None)).AsBool());
        Assert.False((await eval.EvaluateAsync("'a' < 2", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(2, (await eval.EvaluateAsync("len(where(vars.arr, 'v', '==', 1))", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(1L, (await eval.EvaluateAsync("find(vars.arr, 'v', 1.0).v", ctx, CancellationToken.None)).AsInt());
        Assert.True((await eval.EvaluateAsync("null == null", ctx, CancellationToken.None)).AsBool());
        Assert.False((await eval.EvaluateAsync("null != null", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("true == true", ctx, CancellationToken.None)).AsBool());
        Assert.False((await eval.EvaluateAsync("true == 1", ctx, CancellationToken.None)).AsBool());
    }

    // E2E-D2-T2-02 (#100)
    [Fact]
    public void E2E_D2_T2_02_CompletionEnabled_FlaggedOnUnsupportedNodesOnly()
    {
        var registry = new BuiltInNodeRegistry();
        var completion = new NodeCompletionConfig { Enabled = true, Condition = "true", TimeoutMs = 1000 };

        foreach (var nodeType in new[] { "core.for", "core.while", "core.forEach", "core.setVariable" })
        {
            var g = new WorkflowGraph
            {
                Id = "d2-comp-" + nodeType.Replace('.', '-'),
                Name = "Completion Probe",
                Nodes =
                [
                    new() { Id = "s", Type = "core.start", Label = "Start" },
                    new() { Id = "n", Type = nodeType, Label = "Target", Completion = completion }
                ],
                Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n", ToPort = "exec.in" }]
            };
            var issues = WorkflowValidator.ValidateForSave(g, registry);
            Assert.Contains(issues, static i => i.Code == "UNSUPPORTED_COMPLETION_CONDITION" && i.NodeId == "n");
        }

        var validGameGraph = new WorkflowGraph
        {
            Id = "d2-comp-npc",
            Name = "Valid NPC Completion",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "n",
                    Type = "game.interactNpc",
                    Label = "Interact",
                    Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282) },
                    Completion = completion
                }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n", ToPort = "exec.in" }]
        };
        Assert.DoesNotContain(
            WorkflowValidator.ValidateForSave(validGameGraph, registry),
            static i => i.Code == "UNSUPPORTED_COMPLETION_CONDITION");
    }

    // E2E-D2-T2-03 (#112)
    [Fact]
    public async Task E2E_D2_T2_03_NewExpressionHelpers_HandleBoundaryInputsAndArityErrors()
    {
        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new FakeGameGateway());

        Assert.Equal("abc", (await eval.EvaluateAsync("replace('abc', '', 'x')", ctx, CancellationToken.None)).AsString());
        Assert.Equal(-2L, (await eval.EvaluateAsync("floor(-1.2)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(-1L, (await eval.EvaluateAsync("ceil(-1.2)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(0L, (await eval.EvaluateAsync("abs(0)", ctx, CancellationToken.None)).AsInt());
        Assert.True((await eval.EvaluateAsync("startsWith('', '')", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("endsWith('日本語', '語')", ctx, CancellationToken.None)).AsBool());

        Assert.Equal(WorkflowValueKind.Null, (await eval.EvaluateAsync("abs()", ctx, CancellationToken.None)).Kind);
        Assert.Equal("a", (await eval.EvaluateAsync("replace('a', 'b')", ctx, CancellationToken.None)).AsString());
        Assert.False((await eval.EvaluateAsync("startsWith('a')", ctx, CancellationToken.None)).AsBool());
        await Assert.ThrowsAsync<ExpressionException>(async () => await eval.EvaluateAsync("now(1)", ctx, CancellationToken.None));
    }

    // E2E-D2-T2-04 (#98)
    [Fact]
    public async Task E2E_D2_T2_04_PreFlattenedAstMemberChain_NoStaleCacheLeak()
    {
        var eval = new ExpressionEvaluator();
        const string expr = "$node[\"n1\"].json.items[vars.idx].nested[\"key\"] ?? \"fallback\"";
        var gw = new FakeGameGateway();

        var outputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
        {
            ["n1"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["items"] = WorkflowValue.FromJsonStrict("[{\"nested\":{\"key\":\"first\"}},{\"nested\":{\"key\":null}},{\"nested\":{\"key\":\"third\"}}]")
            }
        };

        var ctx0 = new ExpressionContext(new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["idx"] = WorkflowValue.FromInt(0) }, outputs, gw);
        var ctx1 = new ExpressionContext(new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["idx"] = WorkflowValue.FromInt(1) }, outputs, gw);
        var ctx2 = new ExpressionContext(new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["idx"] = WorkflowValue.FromInt(2) }, outputs, gw);
        var ctxOut = new ExpressionContext(new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["idx"] = WorkflowValue.FromInt(9) }, outputs, gw);

        Assert.Equal("first", (await eval.EvaluateAsync(expr, ctx0, CancellationToken.None)).AsString());
        Assert.Equal("fallback", (await eval.EvaluateAsync(expr, ctx1, CancellationToken.None)).AsString());
        Assert.Equal("third", (await eval.EvaluateAsync(expr, ctx2, CancellationToken.None)).AsString());
        Assert.Equal("fallback", (await eval.EvaluateAsync(expr, ctxOut, CancellationToken.None)).AsString());
    }

    // E2E-D2-T3-01 (#68)
    [Fact]
    public async Task E2E_D2_T3_01_HostileAstDepthAndLengthBombs_RejectedAcrossAllEntryPoints()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        var deepBinary = string.Join(" + ", Enumerable.Repeat("1", ExpressionEvaluator.MaxParseDepth + 20));
        var deepDots = "vars." + string.Join('.', Enumerable.Repeat("a", ExpressionEvaluator.MaxParseDepth + 20));
        var tooLong = new string('1', ExpressionEvaluator.MaxExpressionLength + 100);
        var tooManyTokens = string.Join("+", Enumerable.Repeat("1", ExpressionEvaluator.MaxTokenCount + 10));

        foreach (var bomb in new[] { deepBinary, deepDots, tooLong, tooManyTokens })
        {
            var g = new WorkflowGraph
            {
                Id = "d2-bomb",
                Name = "Bomb",
                Triggers = [new() { Id = "t1", Kind = WorkflowTriggerKind.GameState, Condition = bomb }],
                Nodes =
                [
                    new() { Id = "s", Type = "core.start", Label = "Start" },
                    new()
                    {
                        Id = "tx",
                        Type = "core.transform",
                        Label = "Tx",
                        Config = new(StringComparer.Ordinal) { ["fields"] = WorkflowValue.FromString($"{{\"v\":\"{bomb}\"}}") }
                    },
                    new()
                    {
                        Id = "npc",
                        Type = "game.interactNpc",
                        Label = "Npc",
                        Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromInt(1037282) },
                        Completion = new() { Enabled = true, Condition = bomb, TimeoutMs = 1000 }
                    },
                    new()
                    {
                        Id = "ret",
                        Type = "core.return",
                        Label = "Ret",
                        Config = new(StringComparer.Ordinal) { ["returnFields"] = WorkflowValue.FromString($"{{\"r\":\"{bomb}\"}}") }
                    }
                ],
                Edges =
                [
                    new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "tx", ToPort = "exec.in" },
                    new() { Id = "e2", FromNode = "tx", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" },
                    new() { Id = "e3", FromNode = "npc", FromPort = "exec.out", ToNode = "ret", ToPort = "exec.in" }
                ]
            };

            var saveIssues = WorkflowValidator.ValidateForSave(g, harness.Registry, harness.Repository);
            var runIssues = WorkflowValidator.ValidateForRun(g, harness.Registry, harness.Repository);
            Assert.NotEmpty(saveIssues);
            Assert.NotEmpty(runIssues);

            var preflight = WorkflowShareCodec.AnalyzePreflight(g, "json", harness.Registry, harness.Repository, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Assert.False(preflight.CanRun);

            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Runner.StartAsync(g, new RunStartOptions()));
        }
    }

    // E2E-D2-T3-02 (#112)
    [Fact]
    public async Task E2E_D2_T3_02_WindowsReservedDeviceIds_RejectedEverywhereAndLookalikesAccepted()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        var reserved = new[]
        {
            "CON", "prn", "Aux", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "lpt2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        foreach (var badId in reserved)
        {
            Assert.False(WorkflowGraph.IsValidId(badId), $"Expected IsValidId({badId}) == false");
            var wf = new WorkflowGraph { Id = badId, Name = "Bad", Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }] };
            Assert.NotEmpty(WorkflowValidator.ValidateForSave(wf, harness.Registry));
            Assert.Throws<InvalidOperationException>(() => harness.Repository.Save(wf));

            var saveRes = await client.RpcAsync("workflow.save", new { workflow = wf });
            Assert.False(saveRes.GetProperty("ok").GetBoolean());
        }

        Assert.Empty(Directory.GetFiles(harness.WorkflowsDir, "*.json"));

        foreach (var goodId in new[] { "CON1", "console", "COM0", "my-nul-wf" })
        {
            Assert.True(WorkflowGraph.IsValidId(goodId), $"Expected IsValidId({goodId}) == true");
            var wf = new WorkflowGraph { Id = goodId, Name = goodId, Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }] };
            harness.Repository.Save(wf);
            Assert.NotNull(harness.Repository.Get(goodId));
        }
    }

    private sealed class TestProvider(params INodeHandler[] handlers) : INodeProvider
    {
        public string ProviderId => "test.provider";
        public IReadOnlyList<INodeHandler> GetHandlers() => handlers;
    }
}
