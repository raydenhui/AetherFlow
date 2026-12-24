using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class ExpressionEvaluatorTests
{
    private readonly ExpressionEvaluator _eval = new();

    [Fact]
    public async Task EvaluatesArithmeticPrecedenceAndParentheses()
    {
        var ctx = new ExpressionContext(new Dictionary<string, WorkflowValue>(), new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), new FakeGameGateway());
        var res = await _eval.EvaluateAsync("2 + 3 * 4 == (10 + 4)", ctx, CancellationToken.None);
        Assert.True(res.AsBool());
    }

    [Fact]
    public async Task EvaluatesGameFunctionsAndVariables()
    {
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, hq: true, count: 9);
        var vars = new Dictionary<string, WorkflowValue>
        {
            ["itemId"] = WorkflowValue.FromInt(36116),
            ["minLeves"] = WorkflowValue.FromInt(2)
        };
        var ctx = new ExpressionContext(vars, new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), gw);

        var ok = await _eval.EvaluateAsync("leveAllowances() >= vars.minLeves && itemCount(vars.itemId, true) >= 3", ctx, CancellationToken.None);
        Assert.True(ok.AsBool());
    }

    [Fact]
    public async Task ShortCircuitsLogicalAnd()
    {
        var ctx = new ExpressionContext(new Dictionary<string, WorkflowValue>(), new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), new FakeGameGateway());
        // Division by zero on RHS must not execute when LHS is false
        var res = await _eval.EvaluateAsync("false && (10 / 0 == 1)", ctx, CancellationToken.None);
        Assert.False(res.AsBool());
    }

    [Fact]
    public async Task RendersTemplateInterpolationAndTypedSingleExpression()
    {
        var gw = new FakeGameGateway();
        var vars = new Dictionary<string, WorkflowValue> { ["count"] = WorkflowValue.FromInt(7) };
        var ctx = new ExpressionContext(vars, new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), gw);

        var rendered = await _eval.RenderTemplateAsync("Remaining: {{ leveAllowances() }}, Count: {{ vars.count + 1 }}", ctx, CancellationToken.None);
        Assert.Equal("Remaining: 3, Count: 8", rendered);

        var resolvedInt = await _eval.ResolveValueAsync(WorkflowValue.FromString("{{ vars.count * 2 }}"), ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Int, resolvedInt.Kind);
        Assert.Equal(14, resolvedInt.AsInt());
    }

    [Fact]
    public async Task ThrowsExpressionExceptionOnMalformedInput()
    {
        var ctx = new ExpressionContext(new Dictionary<string, WorkflowValue>(), new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), new FakeGameGateway());
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("1 + (2 * 3", ctx, CancellationToken.None));
    }
}
