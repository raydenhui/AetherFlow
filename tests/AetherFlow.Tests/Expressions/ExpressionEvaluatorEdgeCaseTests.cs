using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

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
}
