using System.Text;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class StructuredDataExpressionTests
{
    private readonly ExpressionEvaluator _eval = new();
    private readonly FakeGameGateway _gw = new();

    private ExpressionContext MakeCtx(
        Dictionary<string, WorkflowValue>? vars = null,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? nodeOutputs = null,
        IReadOnlyDictionary<string, WorkflowValue>? lastOutputs = null,
        WorkflowValue? item = null,
        long? index = null)
        => new(
            vars ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            nodeOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            _gw,
            Before: null,
            LastNodeOutputs: lastOutputs,
            CurrentItem: item,
            CurrentIndex: index);

    [Fact]
    public void WorkflowValue_JsonCachesPayload_Enforces1MiBAndDepth32Limits()
    {
        var a = WorkflowValue.FromJson("""{"a":1,"nested":[2,3]}""");
        var b = WorkflowValue.FromJson("""{"a":1,"nested":[2,3]}""");

        Assert.Equal(WorkflowValueKind.Json, a.Kind);
        Assert.NotNull(a.JsonPayload);
        Assert.True(a.TryGetJsonRoot(out var root));
        Assert.Equal(1, root.GetProperty("a").GetInt32());
        // Value equality ignores distinct JsonValuePayload references
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        // > 1 MiB rejected
        var huge = "\"" + new string('a', WorkflowValue.MaxJsonValueBytes + 10) + "\"";
        Assert.Throws<InvalidOperationException>(() => WorkflowValue.FromJson(huge));

        // Depth 32 succeeds, depth 33 fails
        var depth32 = new string('[', 32) + "1" + new string(']', 32);
        var okVal = WorkflowValue.FromJsonStrict(depth32);
        Assert.Equal(WorkflowValueKind.Json, okVal.Kind);

        var depth33 = new string('[', 33) + "1" + new string(']', 33);
        Assert.Throws<InvalidOperationException>(() => WorkflowValue.FromJsonStrict(depth33));
    }

    [Fact]
    public async Task NullCoalescingOperator_OnlyFallsBackOnNull_AndShortCircuits()
    {
        var ctx = MakeCtx(new(StringComparer.Ordinal)
        {
            ["zero"] = WorkflowValue.FromInt(0),
            ["flag"] = WorkflowValue.FromBool(false),
            ["empty"] = WorkflowValue.FromString(""),
            ["missing"] = WorkflowValue.Null
        });

        Assert.Equal(0L, (await _eval.EvaluateAsync("vars.zero ?? 5", ctx, CancellationToken.None)).AsInt());
        Assert.False((await _eval.EvaluateAsync("vars.flag ?? true", ctx, CancellationToken.None)).AsBool());
        Assert.Equal("", (await _eval.EvaluateAsync("vars.empty ?? \"x\"", ctx, CancellationToken.None)).AsString());
        Assert.Equal(5L, (await _eval.EvaluateAsync("vars.missing ?? 5", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(9L, (await _eval.EvaluateAsync("null ?? vars.missing ?? 9", ctx, CancellationToken.None)).AsInt());

        // Short-circuits RHS (10 / 0 never evaluated when LHS is non-null)
        Assert.Equal(7L, (await _eval.EvaluateAsync("7 ?? (10 / 0)", ctx, CancellationToken.None)).AsInt());
    }

    [Fact]
    public async Task TernaryOperator_ShortCircuitsAndSupportsRightAssociativeNesting()
    {
        var ctx = MakeCtx();

        Assert.Equal(1L, (await _eval.EvaluateAsync("true ? 1 : (10 / 0)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2L, (await _eval.EvaluateAsync("false ? (10 / 0) : 2", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("mid", (await _eval.EvaluateAsync("false ? \"a\" : true ? \"mid\" : \"z\"", ctx, CancellationToken.None)).AsString());
        Assert.Equal(10L, (await _eval.EvaluateAsync("(null ?? true) ? 10 : 20", ctx, CancellationToken.None)).AsInt());
    }

    [Fact]
    public async Task WorkflowDataRoots_NodesSingleStep_DollarNode_DollarJsonPrev_ItemIndex()
    {
        var n1Out = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["qty"] = WorkflowValue.FromInt(6),
            ["meta"] = WorkflowValue.FromJson("""{"name":"Tsai"}""")
        };
        var n2Out = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["status"] = WorkflowValue.FromString("ready"),
            ["count"] = WorkflowValue.FromInt(3)
        };

        var ctx = MakeCtx(
            nodeOutputs: new(StringComparer.Ordinal) { ["n1"] = n1Out, ["n2"] = n2Out },
            lastOutputs: n2Out,
            item: WorkflowValue.FromJson("""{"id":36116,"qty":4}"""),
            index: 2);

        // Single-step nodes.n1 materializes JSON object
        var wholeNode = await _eval.EvaluateAsync("nodes.n1", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Json, wholeNode.Kind);
        Assert.Equal(6L, (await _eval.EvaluateAsync("nodes.n1.qty", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("hasKey(nodes.n1, \"meta\")", ctx, CancellationToken.None)).AsBool());

        // $node["id"].json.<path> and $node("id").json.<path>
        Assert.Equal("Tsai", (await _eval.EvaluateAsync("$node[\"n1\"].json.meta.name", ctx, CancellationToken.None)).AsString());
        Assert.Equal("Tsai", (await _eval.EvaluateAsync("$node(\"n1\").json.meta.name", ctx, CancellationToken.None)).AsString());
        Assert.Equal(6L, (await _eval.EvaluateAsync("$node(\"n1\").json.qty", ctx, CancellationToken.None)).AsInt());

        // $json and $prev access LastNodeOutputs
        Assert.Equal("ready", (await _eval.EvaluateAsync("$json.status", ctx, CancellationToken.None)).AsString());
        Assert.Equal(3L, (await _eval.EvaluateAsync("$prev.count", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2L, (await _eval.EvaluateAsync("len(keys($json))", ctx, CancellationToken.None)).AsInt());

        // $item and $index
        Assert.Equal(36116L, (await _eval.EvaluateAsync("$item.id", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2L, (await _eval.EvaluateAsync("$index", ctx, CancellationToken.None)).AsInt());
    }

    [Fact]
    public async Task All23PureDataHelpers_EvaluateAccurately()
    {
        var ctx = MakeCtx(new(StringComparer.Ordinal)
        {
            ["raw"] = WorkflowValue.FromString("""{"a":1,"b":2}"""),
            ["objA"] = WorkflowValue.FromJson("""{"a":1,"b":2}"""),
            ["objB"] = WorkflowValue.FromJson("""{"b":9,"c":3}"""),
            ["items"] = WorkflowValue.FromJson("""[{"id":1,"name":"Alpha","qty":2},{"id":2,"name":"Beta","qty":5},{"id":3,"name":"Gamma","qty":3}]"""),
            ["nums"] = WorkflowValue.FromJson("[10, 20, 30]")
        });

        // JSON / Objects (6)
        Assert.Equal(2L, (await _eval.EvaluateAsync("jsonParse(vars.raw).b", ctx, CancellationToken.None)).AsInt());
        Assert.Contains("\"a\":1", (await _eval.EvaluateAsync("jsonStringify(vars.objA)", ctx, CancellationToken.None)).AsString(), StringComparison.Ordinal);
        Assert.Contains("\n", (await _eval.EvaluateAsync("jsonStringify(vars.objA, true)", ctx, CancellationToken.None)).AsString(), StringComparison.Ordinal);
        Assert.Equal("a,b", (await _eval.EvaluateAsync("join(keys(vars.objA), \",\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal(3L, (await _eval.EvaluateAsync("sum(values(vars.objA))", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("hasKey(vars.objA, \"b\")", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("hasKey(vars.objA, \"z\")", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(9L, (await _eval.EvaluateAsync("jsonMerge(vars.objA, vars.objB).b", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(3L, (await _eval.EvaluateAsync("jsonMerge(vars.objA, vars.objB).c", ctx, CancellationToken.None)).AsInt());

        // Arrays (8)
        Assert.Equal(10L, (await _eval.EvaluateAsync("first(vars.nums)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(30L, (await _eval.EvaluateAsync("last(vars.nums)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("20", (await _eval.EvaluateAsync("join(slice(vars.nums, 1, -1), \",\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("Alpha|Beta|Gamma", (await _eval.EvaluateAsync("join(pluck(vars.items, \"name\"), \"|\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal(2L, (await _eval.EvaluateAsync("len(where(vars.items, \"qty\", \">=\", 3))", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(1L, (await _eval.EvaluateAsync("len(where(vars.items, \"name\", \"startsWith\", \"be\"))", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2L, (await _eval.EvaluateAsync("find(vars.items, \"name\", \"Beta\").id", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("includes(vars.nums, 20)", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("includes(vars.nums, 99)", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(60L, (await _eval.EvaluateAsync("sum(vars.nums)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(10L, (await _eval.EvaluateAsync("sum(vars.items, \"qty\")", ctx, CancellationToken.None)).AsInt());

        // Strings / Math / Types (9)
        Assert.Equal(3L, (await _eval.EvaluateAsync("len(split(\"a,b,c\", \",\"))", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("a-b-c", (await _eval.EvaluateAsync("join(split(\"a,b,c\", \",\"), \"-\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("hi", (await _eval.EvaluateAsync("trim(\"  hi  \")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("abc", (await _eval.EvaluateAsync("lower(\"AbC\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("ABC", (await _eval.EvaluateAsync("upper(\"AbC\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal(4L, (await _eval.EvaluateAsync("round(3.5)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(3.14, (await _eval.EvaluateAsync("round(3.14159, 2)", ctx, CancellationToken.None)).AsDouble(), 2);
        Assert.Equal("ok", (await _eval.EvaluateAsync("coalesce(null, null, \"ok\", \"later\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("null", (await _eval.EvaluateAsync("typeOf(null)", ctx, CancellationToken.None)).AsString());
        Assert.Equal("bool", (await _eval.EvaluateAsync("typeOf(true)", ctx, CancellationToken.None)).AsString());
        Assert.Equal("int", (await _eval.EvaluateAsync("typeOf(42)", ctx, CancellationToken.None)).AsString());
        Assert.Equal("double", (await _eval.EvaluateAsync("typeOf(3.5)", ctx, CancellationToken.None)).AsString());
        Assert.Equal("string", (await _eval.EvaluateAsync("typeOf(\"hi\")", ctx, CancellationToken.None)).AsString());
        Assert.Equal("array", (await _eval.EvaluateAsync("typeOf(vars.nums)", ctx, CancellationToken.None)).AsString());
        Assert.Equal("object", (await _eval.EvaluateAsync("typeOf(vars.objA)", ctx, CancellationToken.None)).AsString());
        Assert.True((await _eval.EvaluateAsync("isNull(null)", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("isNull(0)", ctx, CancellationToken.None)).AsBool());
    }

    [Fact]
    public async Task JsonParse_MalformedOrDeepJson_ThrowsExpressionException()
    {
        var ctx = MakeCtx();
        await Assert.ThrowsAsync<ExpressionException>(() => _eval.EvaluateAsync("jsonParse(\"{bad\")", ctx, CancellationToken.None).AsTask());

        var deep = new string('[', 33) + "1" + new string(']', 33);
        ctx = MakeCtx(new(StringComparer.Ordinal) { ["deep"] = WorkflowValue.FromString(deep) });
        await Assert.ThrowsAsync<ExpressionException>(() => _eval.EvaluateAsync("jsonParse(vars.deep)", ctx, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task SeededPropertyTest_DataHelpersAndOperatorsMaintainInvariants()
    {
        var rng = new Random(23_2026);
        for (var seed = 0; seed < 150; seed++)
        {
            var count = rng.Next(0, 12);
            var nums = Enumerable.Range(0, count).Select(_ => rng.Next(-50, 51)).ToArray();
            var jsonArr = "[" + string.Join(",", nums) + "]";
            var threshold = rng.Next(-30, 31);

            var ctx = MakeCtx(new(StringComparer.Ordinal)
            {
                ["arr"] = WorkflowValue.FromJson(jsonArr),
                ["t"] = WorkflowValue.FromInt(threshold)
            });

            // sum matches LINQ sum
            var sumVal = await _eval.EvaluateAsync("sum(vars.arr)", ctx, CancellationToken.None);
            Assert.Equal((long)nums.Sum(), sumVal.AsInt());

            // first/last match or null when empty
            var firstVal = await _eval.EvaluateAsync("first(vars.arr)", ctx, CancellationToken.None);
            var lastVal = await _eval.EvaluateAsync("last(vars.arr)", ctx, CancellationToken.None);
            if (count == 0)
            {
                Assert.Equal(WorkflowValueKind.Null, firstVal.Kind);
                Assert.Equal(WorkflowValueKind.Null, lastVal.Kind);
                Assert.Equal(999L, (await _eval.EvaluateAsync("first(vars.arr) ?? 999", ctx, CancellationToken.None)).AsInt());
            }
            else
            {
                Assert.Equal(nums[0], firstVal.AsInt());
                Assert.Equal(nums[^1], lastVal.AsInt());
                Assert.Equal(nums[0], (await _eval.EvaluateAsync("first(vars.arr) ?? 999", ctx, CancellationToken.None)).AsInt());
            }

            // jsonParse(jsonStringify(arr)) preserves length and sum
            var rtSum = await _eval.EvaluateAsync("sum(jsonParse(jsonStringify(vars.arr)))", ctx, CancellationToken.None);
            Assert.Equal((long)nums.Sum(), rtSum.AsInt());

            // where + ternary agree with LINQ filter count
            var expectedFiltered = nums.Count(n => n >= threshold);
            var actualFiltered = await _eval.EvaluateAsync("len(where(vars.arr, \"\", \">=\", vars.t))", ctx, CancellationToken.None);
            Assert.Equal(expectedFiltered, actualFiltered.AsInt());
        }
    }
}
