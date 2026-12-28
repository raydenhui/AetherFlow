using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class ExpressionEvaluatorTests
{
    private readonly ExpressionEvaluator _eval = new();

    private static ExpressionContext CreateContext(
        Dictionary<string, WorkflowValue>? vars = null,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? nodeOutputs = null,
        FakeGameGateway? gw = null)
        => new(
            vars ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            nodeOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw ?? new FakeGameGateway());

    [Fact]
    public async Task EvaluatesArithmeticPrecedenceAndParentheses()
    {
        var ctx = CreateContext();
        var res = await _eval.EvaluateAsync("2 + 3 * 4 == (10 + 4)", ctx, CancellationToken.None);
        Assert.True(res.AsBool());

        var unary = await _eval.EvaluateAsync("+5 + -2 + !false", ctx, CancellationToken.None);
        Assert.Equal(4.0, unary.AsDouble(), 6);
    }

    [Fact]
    public async Task UnaryPlusAndMinusPreserveIntAndHandleLongMinValue()
    {
        var ctx = CreateContext(new()
        {
            ["min"] = WorkflowValue.FromInt(long.MinValue),
            ["n"] = WorkflowValue.FromInt(42)
        });

        var plus = await _eval.EvaluateAsync("+vars.n", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, plus.Kind);
        Assert.Equal(42, plus.AsInt());

        var minus = await _eval.EvaluateAsync("-vars.n", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, minus.Kind);
        Assert.Equal(-42, minus.AsInt());

        var negMin = await _eval.EvaluateAsync("-vars.min", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Double, negMin.Kind);
        Assert.True(negMin.AsDouble() > 0);
    }

    [Fact]
    public async Task HyphenLexesAsSubtractionNotPartOfIdentifier()
    {
        var ctx = CreateContext(new()
        {
            ["a"] = WorkflowValue.FromInt(10),
            ["x"] = WorkflowValue.FromInt(25),
            ["y"] = WorkflowValue.FromInt(7)
        });

        var r1 = await _eval.EvaluateAsync("vars.a-1", ctx, CancellationToken.None);
        var r2 = await _eval.EvaluateAsync("vars.x-vars.y", ctx, CancellationToken.None);

        Assert.Equal(WorkflowValueKind.Int, r1.Kind);
        Assert.Equal(9, r1.AsInt());
        Assert.Equal(18, r2.AsInt());
    }

    [Fact]
    public async Task EnforcesStrictNullAndBoolEqualityAndComparisonSemantics()
    {
        var ctx = CreateContext();

        Assert.False((await _eval.EvaluateAsync("null == \"\"", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("null != \"\"", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("null == null", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("false == \"false\"", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("true == 1", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("1 == 1.0", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("null < 5", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("null > -5", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("null <= 0", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("null >= 0", ctx, CancellationToken.None)).AsBool());
    }

    [Fact]
    public async Task ShortCircuitsLogicalAndAndLogicalOr()
    {
        var ctx = CreateContext();
        // Division by zero on RHS must not execute when short-circuited
        var andRes = await _eval.EvaluateAsync("false && (10 / 0 == 1)", ctx, CancellationToken.None);
        var orRes = await _eval.EvaluateAsync("true || (10 / 0 == 1)", ctx, CancellationToken.None);

        Assert.False(andRes.AsBool());
        Assert.True(orRes.AsBool());
    }

    [Fact]
    public async Task HandlesLongMinModMinusOneAndFloatModuloAndZeroGuard()
    {
        var ctx = CreateContext(new() { ["min"] = WorkflowValue.FromInt(long.MinValue) });

        var minMod = await _eval.EvaluateAsync("vars.min % -1", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, minMod.Kind);
        Assert.Equal(0, minMod.AsInt());

        var floatMod = await _eval.EvaluateAsync("5.5 % 0.5", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Double, floatMod.Kind);
        Assert.Equal(0.0, floatMod.AsDouble(), 6);

        var floatMod2 = await _eval.EvaluateAsync("5.75 % 0.5", ctx, CancellationToken.None);
        Assert.Equal(0.25, floatMod2.AsDouble(), 6);

        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("10 % 0", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("10.0 / 0.0", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task MinAndMaxPreserveIntKindWhenBothArgsAreInt()
    {
        var ctx = CreateContext();

        var minInt = await _eval.EvaluateAsync("min(7, 3)", ctx, CancellationToken.None);
        var maxInt = await _eval.EvaluateAsync("max(7, 3)", ctx, CancellationToken.None);
        var minMixed = await _eval.EvaluateAsync("min(7, 3.5)", ctx, CancellationToken.None);

        Assert.Equal(WorkflowValueKind.Int, minInt.Kind);
        Assert.Equal(3, minInt.AsInt());
        Assert.Equal(WorkflowValueKind.Int, maxInt.Kind);
        Assert.Equal(7, maxInt.AsInt());
        Assert.Equal(WorkflowValueKind.Double, minMixed.Kind);
        Assert.Equal(3.5, minMixed.AsDouble(), 6);
    }

    [Fact]
    public async Task EvaluatesStringEscapesAndConcatenation()
    {
        var ctx = CreateContext();
        var res = await _eval.EvaluateAsync("\"a\\nb\\tc\\\"d\\\\e\" + '!'", ctx, CancellationToken.None);
        Assert.Equal("a\nb\tc\"d\\e!", res.AsString());
    }

    [Fact]
    public async Task EvaluatesAllBuiltInGameAndUtilityFunctions()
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
                TerritoryType = 962,
                Gil = 123_456,
                LeveAllowances = 12,
                AcceptedLeveQuests = 4,
                TargetDataId = 1037282,
                TargetName = "Grigge",
                PlayerPosition = new Vec3(0, 0, 0),
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GuildLeve" },
                ActiveConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OccupiedInQuestEvent" }
            }
        };
        gw.SetItemCount(36116, hq: true, count: 9);
        gw.SetItemCount(36116, hq: false, count: 4);

        var ctx = CreateContext(
            vars: new()
            {
                ["arr"] = WorkflowValue.FromJson("[10, 20, 30]"),
                ["obj"] = WorkflowValue.FromJson("""{"a":1,"b":2}""")
            },
            gw: gw);

        Assert.Equal(9, (await _eval.EvaluateAsync("itemCount(36116, true)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(13, (await _eval.EvaluateAsync("itemCount(36116, false)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(12, (await _eval.EvaluateAsync("leveAllowances()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(4, (await _eval.EvaluateAsync("acceptedLeves()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(123_456, (await _eval.EvaluateAsync("gil()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(962, (await _eval.EvaluateAsync("territoryId()", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("isLoggedIn()", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("isBetweenAreas()", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("isDead()", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("isInCombat()", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("isMounted()", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("isOccupied()", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(1037282, (await _eval.EvaluateAsync("targetDataId()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("Grigge", (await _eval.EvaluateAsync("targetName()", ctx, CancellationToken.None)).AsString());
        Assert.True((await _eval.EvaluateAsync("addonVisible(\"GuildLeve\")", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("hasCondition(\"OccupiedInQuestEvent\")", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(5.0, (await _eval.EvaluateAsync("distanceTo(3, 4, 0)", ctx, CancellationToken.None)).AsDouble(), 5);
        Assert.Equal(3, (await _eval.EvaluateAsync("len(vars.arr)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2, (await _eval.EvaluateAsync("len(vars.obj)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(5, (await _eval.EvaluateAsync("len(\"hello\")", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("contains(\"Hello World\", \"world\")", ctx, CancellationToken.None)).AsBool());

        // Arity & unknown function errors
        await Assert.ThrowsAsync<ExpressionException>(async () => await _eval.EvaluateAsync("itemCount()", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () => await _eval.EvaluateAsync("distanceTo(1, 2)", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () => await _eval.EvaluateAsync("unknownFunc(1)", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task TraversesVarsNodesAndNestedJsonPathsWithDotAndBracketIndexing()
    {
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["idx"] = WorkflowValue.FromInt(1),
            ["payload"] = WorkflowValue.FromJson("""{"items":[{"name":"first","qty":2},{"name":"second","qty":5}]}""")
        };
        var nodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
        {
            ["n1"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["data"] = WorkflowValue.FromJson("""{"meta":{"ok":true}}""")
            }
        };
        var ctx = CreateContext(vars, nodeOutputs);

        Assert.Equal("second", (await _eval.EvaluateAsync("vars.payload.items[vars.idx].name", ctx, CancellationToken.None)).AsString());
        Assert.Equal(2, (await _eval.EvaluateAsync("$vars.payload.items.0.qty", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("$nodes.n1.data.meta.ok", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(WorkflowValueKind.Null, (await _eval.EvaluateAsync("vars.payload.items[99].name", ctx, CancellationToken.None)).Kind);
        Assert.Equal(WorkflowValueKind.Null, (await _eval.EvaluateAsync("vars.missing.foo", ctx, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task RendersStringAwareTemplatesEscapedBracesAndTypedSingleExpressions()
    {
        var gw = new FakeGameGateway();
        var ctx = CreateContext(new() { ["count"] = WorkflowValue.FromInt(7) }, gw: gw);

        var rendered = await _eval.RenderTemplateAsync("Remaining: {{ leveAllowances() }}, Count: {{ vars.count + 1 }}", ctx, CancellationToken.None);
        Assert.Equal("Remaining: 3, Count: 8", rendered);

        // }} inside quoted string must not prematurely terminate the expression
        var withBraces = await _eval.RenderTemplateAsync("Val={{ \"a}}\" + 'b}}' }}!", ctx, CancellationToken.None);
        Assert.Equal("Val=a}}b}}!", withBraces);

        // \{{ emits literal {{
        var escaped = await _eval.RenderTemplateAsync("""Literal \{{ vars.count }} and real {{ vars.count }}""", ctx, CancellationToken.None);
        Assert.Equal("Literal {{ vars.count }} and real 7", escaped);

        // Single expression preserves exact typed WorkflowValue
        var resolvedInt = await _eval.ResolveValueAsync(WorkflowValue.FromString("  {{ vars.count * 2 }}  "), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, resolvedInt.Kind);
        Assert.Equal(14, resolvedInt.AsInt());

        // Expression followed by trailing literal must render as string, NOT parse as single expression
        var trailing = await _eval.ResolveValueAsync(WorkflowValue.FromString("{{ vars.count }} literal }}"), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.String, trailing.Kind);
        Assert.Equal("7 literal }}", trailing.AsString());

        // Escaped single block must resolve as literal string
        var escapedSingle = await _eval.ResolveValueAsync(WorkflowValue.FromString("""\{{ vars.count }}"""), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.String, escapedSingle.Kind);
        Assert.Equal("{{ vars.count }}", escapedSingle.AsString());
    }

    [Theory]
    [InlineData("1 + (2 * 3")]
    [InlineData("1.2.3")]
    [InlineData("12.")]
    [InlineData("99999999999999999999999999999")]
    [InlineData("\"unterminated")]
    [InlineData("1 @ 2")]
    [InlineData("vars.")]
    [InlineData("1 2")]
    public async Task RejectsMalformedOrOverflowingExpressionsWithExpressionException(string expr)
    {
        var ctx = CreateContext();
        Assert.NotNull(ExpressionEvaluator.ValidateSyntax(expr));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync(expr, ctx, CancellationToken.None));
    }

    [Fact]
    public void EnforcesMaxParseDepthAndStaticTemplateValidation()
    {
        var deep = new string('(', 200) + "1" + new string(')', 200);
        var err = ExpressionEvaluator.ValidateSyntax(deep);
        Assert.NotNull(err);
        Assert.Contains("depth", err, StringComparison.OrdinalIgnoreCase);

        Assert.Null(ExpressionEvaluator.ValidateTemplate("hello {{ 1 + 2 }}"));
        Assert.Null(ExpressionEvaluator.ValidateTemplate("""literal \{{ not closed"""));
        Assert.Null(ExpressionEvaluator.ValidateTemplate("""{{ "}}" }}"""));
        Assert.NotNull(ExpressionEvaluator.ValidateTemplate("unclosed {{ 1 + 2"));
        Assert.NotNull(ExpressionEvaluator.ValidateTemplate("bad {{ 1 + }}"));
    }

    [Fact]
    public async Task BoundsAstCacheAtMaxCacheEntries()
    {
        var eval = new ExpressionEvaluator();
        var ctx = CreateContext();

        for (var i = 0; i < ExpressionEvaluator.MaxCacheEntries + 50; i++)
            await eval.EvaluateAsync($"{i} + 1", ctx, CancellationToken.None);

        Assert.InRange(eval.CacheCount, 1, ExpressionEvaluator.MaxCacheEntries);
    }

    [Theory]
    [InlineData("inventory.count(36116) > 0 ? true : false", true)]
    [InlineData("character.isLoggedIn ? inventory.count(36116) > 0 : false", true)]
    [InlineData("character.isLoggedIn ? false : itemCount(36116) > 0", true)]
    [InlineData("character.isLoggedIn ? world.territoryId == 962 : false", false)]
    public void UsesGatewayDispatch_InspectsAllTernaryBranches(string expr, bool expected)
    {
        Assert.Equal(expected, ExpressionEvaluator.UsesGatewayDispatch(expr));
    }
}
