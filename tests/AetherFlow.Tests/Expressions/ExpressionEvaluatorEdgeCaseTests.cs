using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class ExpressionEvaluatorEdgeCaseTests
{
    private readonly ExpressionEvaluator _eval = new();

    private static ExpressionContext MakeContext(
        FakeGameGateway? gw = null,
        Dictionary<string, WorkflowValue>? vars = null,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? nodeOutputs = null)
    {
        return new ExpressionContext(
            vars ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            nodeOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw ?? new FakeGameGateway());
    }

    private Task<WorkflowValue> EvalAsync(string expr, ExpressionContext? ctx = null)
        => _eval.EvaluateAsync(expr, ctx ?? MakeContext(), CancellationToken.None).AsTask();

    [Theory]
    [InlineData("1 + 2 * 3", 7.0)]
    [InlineData("(1 + 2) * 3", 9.0)]
    [InlineData("10 - 3 - 2", 5.0)]
    [InlineData("20 / 4 / 2", 2.5)]
    [InlineData("17 % 5", 2.0)]
    [InlineData("-5 + 12", 7.0)]
    [InlineData("--4", 4.0)]
    public async Task ArithmeticPrecedenceAndUnaryOperators_EvaluateAccurately(string expr, double expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsDouble(), precision: 6);
    }

    [Theory]
    [InlineData("5 == 5", true)]
    [InlineData("5 != 4", true)]
    [InlineData("5 < 4", false)]
    [InlineData("5 <= 5", true)]
    [InlineData("6 > 5", true)]
    [InlineData("6 >= 7", false)]
    [InlineData("!false", true)]
    [InlineData("!true", false)]
    [InlineData("true && false", false)]
    [InlineData("false || true", true)]
    [InlineData("'abc' == 'abc'", true)]
    [InlineData("'abc' != 'xyz'", true)]
    public async Task ComparisonAndLogicalOperators_ReturnExpectedBooleans(string expr, bool expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsBool());
    }

    [Theory]
    [InlineData("10 / 0")]
    [InlineData("10 % 0")]
    public async Task DivisionOrModuloByZero_ThrowsExpressionException(string expr)
    {
        await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(expr));
    }

    [Fact]
    public async Task ShortCircuitLogicalOperators_SkipRightHandSideEvaluation()
    {
        var falseAndDivZero = await EvalAsync("false && (1 / 0 == 0)");
        Assert.False(falseAndDivZero.AsBool());

        var trueOrDivZero = await EvalAsync("true || (1 / 0 == 0)");
        Assert.True(trueOrDivZero.AsBool());
    }

    [Fact]
    public async Task AllBuiltInSnapshotFunctions_ReadLiveGatewayValues()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                IsBetweenAreas = false,
                IsDead = false,
                IsInCombat = true,
                IsMounted = true,
                IsOccupied = false,
                TerritoryType = 963,
                PlayerPosition = new Vec3(3, 0, 4),
                Gil = 12_345_678,
                LeveAllowances = 42,
                AcceptedLeveQuests = 4,
                TargetDataId = 1037282,
                TargetName = "Grigge",
                VisibleAddons = new HashSet<string>(["Request", "SelectString"], StringComparer.OrdinalIgnoreCase),
                ActiveConditions = new HashSet<string>(["Mounted", "InCombat"], StringComparer.OrdinalIgnoreCase)
            }
        };
        gw.SetItemCount(36116, true, 18);
        gw.SetItemCount(36116, false, 7);

        var ctx = MakeContext(gw);

        Assert.Equal(18L, (await EvalAsync("itemCount(36116, true)", ctx)).AsInt());
        Assert.Equal(25L, (await EvalAsync("itemCount(36116)", ctx)).AsInt());
        Assert.Equal(42L, (await EvalAsync("leveAllowances()", ctx)).AsInt());
        Assert.Equal(4L, (await EvalAsync("acceptedLeves()", ctx)).AsInt());
        Assert.Equal(12_345_678L, (await EvalAsync("gil()", ctx)).AsInt());
        Assert.Equal(963L, (await EvalAsync("territoryId()", ctx)).AsInt());
        Assert.True((await EvalAsync("isLoggedIn()", ctx)).AsBool());
        Assert.False((await EvalAsync("isBetweenAreas()", ctx)).AsBool());
        Assert.False((await EvalAsync("isDead()", ctx)).AsBool());
        Assert.True((await EvalAsync("isInCombat()", ctx)).AsBool());
        Assert.True((await EvalAsync("isMounted()", ctx)).AsBool());
        Assert.False((await EvalAsync("isOccupied()", ctx)).AsBool());
        Assert.Equal(1037282L, (await EvalAsync("targetDataId()", ctx)).AsInt());
        Assert.Equal("Grigge", (await EvalAsync("targetName()", ctx)).AsString());
        Assert.True((await EvalAsync("addonVisible('request')", ctx)).AsBool());
        Assert.False((await EvalAsync("addonVisible('Talk')", ctx)).AsBool());
        Assert.True((await EvalAsync("hasCondition('mounted')", ctx)).AsBool());
        Assert.False((await EvalAsync("hasCondition('BoundByDuty')", ctx)).AsBool());
        Assert.Equal(5.0, (await EvalAsync("distanceTo(0, 0, 0)", ctx)).AsDouble(), precision: 4);
    }

    [Theory]
    [InlineData("len('AetherFlow')", 10L)]
    [InlineData("len('')", 0L)]
    [InlineData("min(9, 3)", 3L)]
    [InlineData("max(9, 3)", 9L)]
    public async Task PureStringAndMathHelpers_EvaluateAccurately(string expr, long expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsInt());
    }

    [Theory]
    [InlineData("contains('Old Sharlayan', 'sharlayan')", true)]
    [InlineData("contains('Old Sharlayan', 'Gridania')", false)]
    public async Task ContainsHelper_IsCaseInsensitive(string expr, bool expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsBool());
    }

    [Theory]
    [InlineData("replace('foo-bar-foo', 'foo', 'baz')", "baz-bar-baz")]
    [InlineData("replace('hello', '', 'x')", "hello")]
    [InlineData("replace('hello', 'l')", "heo")]
    [InlineData("replace('only')", "only")]
    [InlineData("replace()", "")]
    public async Task ReplaceHelper_HandlesNormalAndEdgeCases(string expr, string expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsString());
    }

    [Theory]
    [InlineData("startsWith('AetherFlow', 'Aether')", true)]
    [InlineData("startsWith('AetherFlow', 'aether')", false)]
    [InlineData("startsWith('AetherFlow')", false)]
    [InlineData("endsWith('AetherFlow', 'Flow')", true)]
    [InlineData("endsWith('AetherFlow', 'flow')", false)]
    [InlineData("endsWith('AetherFlow')", false)]
    public async Task StartsAndEndsWithHelpers_UseOrdinalMatching(string expr, bool expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(expected, res.AsBool());
    }

    [Theory]
    [InlineData("floor(3.9)", 3L)]
    [InlineData("floor(-3.1)", -4L)]
    [InlineData("ceil(3.1)", 4L)]
    [InlineData("ceil(-3.9)", -3L)]
    [InlineData("abs(-42)", 42L)]
    [InlineData("abs(42)", 42L)]
    public async Task FloorCeilAbsHelpers_ReturnExpectedIntegers(string expr, long expected)
    {
        var res = await EvalAsync(expr);
        Assert.Equal(WorkflowValueKind.Int, res.Kind);
        Assert.Equal(expected, res.AsInt());
    }

    [Fact]
    public async Task FloorCeilAbsHelpers_HandleFloatsAndInvalidArgs()
    {
        Assert.Equal(2.5, (await EvalAsync("abs(-2.5)")).AsDouble(), precision: 6);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("floor()")).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("ceil()")).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("abs()")).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("floor('not-a-number')")).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("ceil('not-a-number')")).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("abs('not-a-number')")).Kind);
    }

    [Fact]
    public async Task NowHelper_UsesTimeProviderAndRejectsArguments()
    {
        var expectedMs = DateTimeOffset.Parse("2026-12-30T12:34:56.789Z").ToUnixTimeMilliseconds();
        var manualTime = new ManualTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(expectedMs));
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new FakeGameGateway(),
            Time: manualTime);

        var res = await _eval.EvaluateAsync("now()", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, res.Kind);
        Assert.Equal(expectedMs, res.AsInt());

        await Assert.ThrowsAsync<ExpressionException>(async () => await _eval.EvaluateAsync("now(1)", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task VariableAndNodeOutputPaths_SupportBothDollarAndPlainSyntax()
    {
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["npc"] = WorkflowValue.FromInt(1037282),
            ["label"] = WorkflowValue.FromString("Grigge")
        };
        var outputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
        {
            ["n_step"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["count"] = WorkflowValue.FromInt(9)
            }
        };
        var ctx = MakeContext(vars: vars, nodeOutputs: outputs);

        Assert.Equal(1037282L, (await EvalAsync("vars.npc", ctx)).AsInt());
        Assert.Equal(1037282L, (await EvalAsync("$vars.npc", ctx)).AsInt());
        Assert.Equal(9L, (await EvalAsync("nodes.n_step.count", ctx)).AsInt());
        Assert.Equal(9L, (await EvalAsync("$nodes.n_step.count", ctx)).AsInt());
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("vars.missing", ctx)).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await EvalAsync("nodes.missing.x", ctx)).Kind);
    }

    [Fact]
    public async Task ResolveValueAsync_PreservesTypedValueForSingleTemplateAndStringifiesMixedTemplates()
    {
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["loops"] = WorkflowValue.FromInt(5),
            ["enabled"] = WorkflowValue.FromBool(true)
        };
        var ctx = MakeContext(vars: vars);

        var typedInt = await _eval.ResolveValueAsync(WorkflowValue.FromString("{{ vars.loops }}"), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, typedInt.Kind);
        Assert.Equal(5L, typedInt.AsInt());

        var typedBool = await _eval.ResolveValueAsync(WorkflowValue.FromString("{{ vars.enabled }}"), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Bool, typedBool.Kind);
        Assert.True(typedBool.AsBool());

        var mixed = await _eval.ResolveValueAsync(WorkflowValue.FromString("Loops={{ vars.loops }}, On={{ vars.enabled }}"), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.String, mixed.Kind);
        Assert.Equal("Loops=5, On=true", mixed.AsString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyOrWhitespaceExpression_EvaluatesToNull(string expr)
    {
        Assert.Null(ExpressionEvaluator.ValidateSyntax(expr));
        var res = await EvalAsync(expr);
        Assert.Equal(WorkflowValueKind.Null, res.Kind);
    }

    [Theory]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("1 + 2)")]
    [InlineData("'unterminated")]
    [InlineData("1 * * 2")]
    [InlineData("min(1,")]
    public void ValidateSyntax_RejectsMalformedExpressions(string expr)
    {
        Assert.NotNull(ExpressionEvaluator.ValidateSyntax(expr));
    }

    [Fact]
    public async Task EvaluateAsync_RejectsUnknownFunctionNames()
    {
        await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync("unknownFn(1, 2)"));
    }

    [Theory]
    [InlineData("Hello {{ vars.x")]
    [InlineData("Bad {{ 1 + }}")]
    [InlineData("Broken {{ (1 + 2 }}")]
    public void ValidateTemplate_ReportsUnclosedOrInvalidTemplateBlocks(string template)
    {
        Assert.NotNull(ExpressionEvaluator.ValidateTemplate(template));
    }

    [Theory]
    [InlineData("+", "1", 200)]
    [InlineData("-", "1", 200)]
    [InlineData("*", "1", 200)]
    [InlineData("&&", "true", 200)]
    [InlineData("||", "false", 200)]
    [InlineData("==", "1", 200)]
    [InlineData("<", "1", 200)]
    [InlineData("+", "1", 5000)]
    public async Task RejectsLeftRecursiveBinaryChainsWithoutStackOverflow(string op, string operand, int opCount)
    {
        var expr = operand + string.Concat(Enumerable.Repeat($" {op} {operand}", opCount));

        Assert.NotNull(ExpressionEvaluator.ValidateSyntax(expr));
        Assert.NotNull(ExpressionEvaluator.ValidateTemplate($"{{{{ {expr} }}}}"));
        await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(expr));
        Assert.Empty(ExpressionEvaluator.ExtractReferencedVariables(expr));

        var discoveredItems = new List<long>();
        ExpressionEvaluator.ExtractInventoryItemIds(expr, null, discoveredItems.Add);
        Assert.Empty(discoveredItems);
        Assert.False(ExpressionEvaluator.UsesGatewayDispatch(expr));
    }

    [Fact]
    public async Task EnforcesMaxExpressionLength_MaxTokenCount_And_MaxAstNodes()
    {
        // Exact MaxExpressionLength succeeds; MaxExpressionLength + 1 fails with length error
        var maxLenString = "'" + new string('a', ExpressionEvaluator.MaxExpressionLength - 2) + "'";
        Assert.Equal(ExpressionEvaluator.MaxExpressionLength, maxLenString.Length);
        Assert.Equal(ExpressionEvaluator.MaxExpressionLength - 2, (await EvalAsync(maxLenString)).AsString().Length);

        var overLenString = "'" + new string('a', ExpressionEvaluator.MaxExpressionLength) + "'";
        var lenEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(overLenString));
        Assert.Contains("maximum length", lenEx.Message, StringComparison.OrdinalIgnoreCase);

        // Over MaxTokenCount (2,052 tokens, depth 1, well under MaxExpressionLength) fails with token error
        var overTokens = "coalesce(" + string.Join(",", Enumerable.Repeat("1", 1025)) + ")";
        Assert.True(overTokens.Length <= ExpressionEvaluator.MaxExpressionLength);
        var tokEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(overTokens));
        Assert.Contains("maximum token count", tokEx.Message, StringComparison.OrdinalIgnoreCase);

        // Dotted-number member expansion stays under MaxExpressionLength, MaxTokenCount, and MaxParseDepth,
        // but exceeds MaxAstNodes (18 * 121 = 2,178 > 2,048)
        var dottedChain = "a." + string.Join(".", Enumerable.Repeat("0", 120));
        var overAstNodes = "coalesce(" + string.Join(",", Enumerable.Repeat(dottedChain, 18)) + ")";
        Assert.True(overAstNodes.Length <= ExpressionEvaluator.MaxExpressionLength);
        var astEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(overAstNodes));
        Assert.Contains("maximum AST node count", astEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AllowsValidComplexExpressionsWithinLimitsAndDoesNotAccumulateSiblingDepth()
    {
        // Exact MaxParseDepth (128) chained '+' succeeds; 129 fails with nesting depth error
        var exactDepth = "1" + string.Concat(Enumerable.Repeat("+1", ExpressionEvaluator.MaxParseDepth));
        Assert.Equal(ExpressionEvaluator.MaxParseDepth + 1L, (await EvalAsync(exactDepth)).AsInt());

        var overDepth = "1" + string.Concat(Enumerable.Repeat("+1", ExpressionEvaluator.MaxParseDepth + 1));
        var depthEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(overDepth));
        Assert.Contains("nesting depth", depthEx.Message, StringComparison.OrdinalIgnoreCase);

        // Sibling binary chains inside function calls must reset depth after each sibling
        var chain64 = "1" + string.Concat(Enumerable.Repeat("+1", 64));
        var siblings = $"min({chain64}, {chain64}) + max({chain64}, {chain64})";
        Assert.Equal(130L, (await EvalAsync(siblings)).AsInt());

        // Parentheses-only nesting creates no wrapper AST nodes, so parser recursion guard enforces MaxParseDepth
        var exactParens = new string('(', ExpressionEvaluator.MaxParseDepth) + "42" + new string(')', ExpressionEvaluator.MaxParseDepth);
        Assert.Equal(42L, (await EvalAsync(exactParens)).AsInt());

        var overParens = new string('(', ExpressionEvaluator.MaxParseDepth + 1) + "42" + new string(')', ExpressionEvaluator.MaxParseDepth + 1);
        var parenEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(overParens));
        Assert.Contains("nesting depth", parenEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RejectsCrossPrecedenceAndParenthesizedAstHeightBypassPayloads()
    {
        // 1. Zero-parenthesis precedence staircase (unbounded height = 768, under length/token/AST node caps)
        var staircase = "1"
            + string.Concat(Enumerable.Repeat("*1", ExpressionEvaluator.MaxParseDepth))
            + string.Concat(Enumerable.Repeat("+1", ExpressionEvaluator.MaxParseDepth))
            + string.Concat(Enumerable.Repeat("<1", ExpressionEvaluator.MaxParseDepth))
            + string.Concat(Enumerable.Repeat("==1", ExpressionEvaluator.MaxParseDepth))
            + string.Concat(Enumerable.Repeat("&&1", ExpressionEvaluator.MaxParseDepth))
            + string.Concat(Enumerable.Repeat("||1", ExpressionEvaluator.MaxParseDepth));
        Assert.True(staircase.Length <= ExpressionEvaluator.MaxExpressionLength);

        // 2. Parenthesized left-recursive binary chain (8 nested groups of 120 '+1', unbounded height = 960)
        var parenBinary = "1";
        for (var g = 0; g < 8; g++)
            parenBinary = "(" + parenBinary + string.Concat(Enumerable.Repeat("+1", 120)) + ")";
        Assert.True(parenBinary.Length <= ExpressionEvaluator.MaxExpressionLength);

        // 3. Parenthesized dotted-number member chain (18 nested groups of 110 '.0', unbounded height = 1,980)
        var dottedStep = "." + string.Join(".", Enumerable.Repeat("0", 110));
        var parenDotted = "a";
        for (var g = 0; g < 18; g++)
            parenDotted = "(" + parenDotted + ")" + dottedStep;
        Assert.True(parenDotted.Length <= ExpressionEvaluator.MaxExpressionLength);

        foreach (var payload in new[] { staircase, parenBinary, parenDotted })
        {
            var syntaxErr = ExpressionEvaluator.ValidateSyntax(payload);
            Assert.NotNull(syntaxErr);
            Assert.Contains("nesting depth", syntaxErr, StringComparison.OrdinalIgnoreCase);

            var evalEx = await Assert.ThrowsAsync<ExpressionException>(() => EvalAsync(payload));
            Assert.Contains("nesting depth", evalEx.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Verify both StackOverflow-inducing binary bypass payloads fail cleanly in AnalyzePreflight
        var wf = new WorkflowGraph
        {
            Id = "ast-height-bypass",
            Name = "AST Height Bypass",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_staircase",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString(staircase) }
                },
                new WorkflowNode
                {
                    Id = "n_paren_bin",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString(parenBinary) }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_staircase", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_staircase", FromPort = "exec.true", ToNode = "n_paren_bin", ToPort = "exec.in" }
            ]
        };

        var preflight = WorkflowShareCodec.AnalyzePreflight(
            wf,
            "json",
            new BuiltInNodeRegistry(),
            resolver: null,
            existingWorkflowIds: null);

        Assert.False(preflight.CanRun);
        Assert.Contains(preflight.ValidationIssues, i => i.NodeId == "n_staircase" && i.Code == "INVALID_EXPRESSION");
        Assert.Contains(preflight.ValidationIssues, i => i.NodeId == "n_paren_bin" && i.Code == "INVALID_EXPRESSION");
    }

    [Fact]
    public void AnalyzePreflight_TurnsOverLimitExpressionIntoValidationErrorWithoutCrashing()
    {
        var hostileExpr = "1" + string.Concat(Enumerable.Repeat("+1", 5000));
        var hostileTemplate = "{{ " + "1" + string.Concat(Enumerable.Repeat("+1", 200)) + " }}";
        var wf = new WorkflowGraph
        {
            Id = "hostile-import",
            Name = "Hostile Import",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_if",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString(hostileExpr) }
                },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString(hostileTemplate) }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n_if", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_if", FromPort = "exec.true", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };

        var code = WorkflowShareCodec.Encode(wf);
        Assert.True(WorkflowShareCodec.TryDecodeInput(code, out var decoded, out var format, out var decodeError));
        Assert.Null(decodeError);
        Assert.NotNull(decoded);

        var preflight = WorkflowShareCodec.AnalyzePreflight(
            decoded!,
            format,
            new BuiltInNodeRegistry(),
            resolver: null,
            existingWorkflowIds: null);

        Assert.False(preflight.CanRun);
        Assert.Contains(preflight.ValidationIssues, i => i.NodeId == "n_if" && i.Code == "INVALID_EXPRESSION");
        Assert.Contains(preflight.ValidationIssues, i => i.NodeId == "n_log" && i.Code == "INVALID_TEMPLATE");
    }
}
