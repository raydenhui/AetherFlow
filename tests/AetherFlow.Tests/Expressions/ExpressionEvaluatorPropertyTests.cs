using System.Text;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class ExpressionEvaluatorPropertyTests
{
    private static readonly string[] FuzzTokens =
    [
        "0", "1", "42", "1.2.3", "99999999999999999999999", "3.14", "12.",
        "true", "false", "null", "\"hi\"", "'a}}'", "\"unterminated",
        "vars.x", "vars.x-1", "$nodes.n1.out", "vars.obj.a[0]",
        "+", "-", "*", "/", "%", "!", "==", "!=", "<", "<=", ">", ">=", "&&", "||",
        "(", ")", "[", "]", ",", ".", "@", "?", "min(", "max(", "len(", "unknown("
    ];

    [Fact]
    public async Task ParseAndEvaluate_NeverThrowsNonExpressionException_OnFuzzedInputs()
    {
        var rng = new Random(20260401);
        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["x"] = WorkflowValue.FromInt(7),
                ["obj"] = WorkflowValue.FromJson("""{"a":[1,2,3]}""")
            },
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new FakeGameGateway());

        for (var i = 0; i < 600; i++)
        {
            var tokenCount = rng.Next(1, 14);
            var sb = new StringBuilder();
            for (var t = 0; t < tokenCount; t++)
            {
                if (t > 0 && rng.NextDouble() > 0.25)
                    sb.Append(' ');
                sb.Append(FuzzTokens[rng.Next(FuzzTokens.Length)]);
            }

            var expr = sb.ToString();
            _ = ExpressionEvaluator.ValidateSyntax(expr);

            try
            {
                _ = await eval.EvaluateAsync(expr, ctx, CancellationToken.None);
            }
            catch (ExpressionException)
            {
                // Expected for malformed expressions or div/mod by zero.
            }
        }
    }

    [Fact]
    public async Task GeneratedValidArithmetic_MatchesReferenceOracle_ForSeededExpressions()
    {
        var rng = new Random(20260402);
        var eval = new ExpressionEvaluator();

        for (var i = 0; i < 500; i++)
        {
            long a = rng.Next(-500, 501);
            long b = rng.Next(-500, 501);
            long c = rng.Next(1, 50); // non-zero for mod
            var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["a"] = WorkflowValue.FromInt(a),
                ["b"] = WorkflowValue.FromInt(b),
                ["c"] = WorkflowValue.FromInt(c)
            };
            var ctx = new ExpressionContext(vars, new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(), new FakeGameGateway());

            // Deliberately test tight subtraction syntax (vars.a-1, vars.a-vars.b) and precedence.
            var expr = "(vars.a-vars.b) * 2 + (+vars.a-1) - (vars.b % vars.c)";
            var expected = ((a - b) * 2) + (a - 1) - (b % c);

            var actual = await eval.EvaluateAsync(expr, ctx, CancellationToken.None);
            Assert.Equal(WorkflowValueKind.Int, actual.Kind);
            Assert.Equal(expected, actual.AsInt());
        }
    }

    [Fact]
    public async Task OperatorLaws_HoldAcrossSeededIntegersAndBooleans()
    {
        var rng = new Random(20260403);
        var eval = new ExpressionEvaluator();
        var emptyOutputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>();
        var gw = new FakeGameGateway();

        for (var i = 0; i < 400; i++)
        {
            long x = rng.Next(-10_000, 10_001);
            long y = rng.Next(-10_000, 10_001);
            var p = rng.Next(2) == 0;
            var q = rng.Next(2) == 0;

            var ctx = new ExpressionContext(
                new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["x"] = WorkflowValue.FromInt(x),
                    ["y"] = WorkflowValue.FromInt(y),
                    ["p"] = WorkflowValue.FromBool(p),
                    ["q"] = WorkflowValue.FromBool(q)
                },
                emptyOutputs,
                gw);

            // Commutativity of + and *
            Assert.True((await eval.EvaluateAsync("(vars.x + vars.y) == (vars.y + vars.x)", ctx, CancellationToken.None)).AsBool());
            Assert.True((await eval.EvaluateAsync("(vars.x * vars.y) == (vars.y * vars.x)", ctx, CancellationToken.None)).AsBool());

            // Double negation & ordering trichotomy
            Assert.True((await eval.EvaluateAsync("-(-vars.x) == vars.x", ctx, CancellationToken.None)).AsBool());
            Assert.True((await eval.EvaluateAsync("(vars.x < vars.y) == (vars.y > vars.x)", ctx, CancellationToken.None)).AsBool());
            Assert.True((await eval.EvaluateAsync("(vars.x <= vars.y) == !(vars.x > vars.y)", ctx, CancellationToken.None)).AsBool());

            // De Morgan's laws
            Assert.True((await eval.EvaluateAsync("!(vars.p && vars.q) == (!vars.p || !vars.q)", ctx, CancellationToken.None)).AsBool());
            Assert.True((await eval.EvaluateAsync("!(vars.p || vars.q) == (!vars.p && !vars.q)", ctx, CancellationToken.None)).AsBool());
        }
    }

    [Fact]
    public async Task TemplateRoundTrip_PreservesLiteralTextAndStringBraces_ForSeededInputs()
    {
        var rng = new Random(20260404);
        var eval = new ExpressionEvaluator();
        var gw = new FakeGameGateway();
        var literalPool = new[] { "abc", " ", "}", "x-y", "123", "->", "日本語" };

        for (var i = 0; i < 400; i++)
        {
            var left = literalPool[rng.Next(literalPool.Length)];
            var right = literalPool[rng.Next(literalPool.Length)];
            var val = rng.Next(-1000, 1001);
            var braceStr = rng.Next(2) == 0 ? "a}}b" : "plain";

            var ctx = new ExpressionContext(
                new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["v"] = WorkflowValue.FromInt(val) },
                new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(),
                gw);

            var template = $"{left}\\{{{{keep}}}} {left}{{{{ vars.v + 1 }}}}{{{{ \"{braceStr}\" }}}}{right}";
            Assert.Null(ExpressionEvaluator.ValidateTemplate(template));

            var rendered = await eval.RenderTemplateAsync(template, ctx, CancellationToken.None);
            var expected = $"{left}{{{{keep}}}} {left}{val + 1}{braceStr}{right}";
            Assert.Equal(expected, rendered);
        }
    }
}
