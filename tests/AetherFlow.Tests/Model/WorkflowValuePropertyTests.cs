using System.Globalization;
using System.Text.Json.Nodes;
using AetherFlow.Core.Model;

namespace AetherFlow.Tests;

public sealed class WorkflowValuePropertyTests
{
    [Fact]
    public void WorkflowValue_JsonRoundTrip_PreservesAllValidKinds()
    {
        var rng = new Random(20260410);
        var strings = new[] { "", "hello", "line\nbreak", "quote\"slash\\", "日本語✨", "false", "12345" };

        for (var i = 0; i < 500; i++)
        {
            var pick = rng.Next(6);
            WorkflowValue original = pick switch
            {
                0 => WorkflowValue.Null,
                1 => WorkflowValue.FromBool(rng.Next(2) == 0),
                2 => WorkflowValue.FromInt(rng.Next(5) == 0
                    ? (rng.Next(2) == 0 ? long.MinValue : long.MaxValue)
                    : rng.NextInt64(-1_000_000_000_000L, 1_000_000_000_000L)),
                3 => WorkflowValue.FromDouble(Math.Round((rng.NextDouble() - 0.5) * 100_000.0, 5) + 0.12345),
                4 => WorkflowValue.FromString(strings[rng.Next(strings.Length)]),
                _ => WorkflowValue.FromJson(rng.Next(2) == 0
                    ? $$$"""{"k":{{{rng.Next(100)}}},"s":"ok"}"""
                    : $"[{rng.Next(10)},{rng.Next(10)}]")
            };

            var json = WorkflowJson.Serialize(original);
            var roundTripped = WorkflowJson.Deserialize<WorkflowValue>(json);

            if (original.Kind == WorkflowValueKind.Double)
            {
                Assert.True(roundTripped.IsNumber);
                Assert.Equal(original.AsDouble(), roundTripped.AsDouble(), 6);
            }
            else if (original.Kind == WorkflowValueKind.Json)
            {
                Assert.Equal(WorkflowValueKind.Json, roundTripped.Kind);
                Assert.True(JsonNode.DeepEquals(
                    JsonNode.Parse(original.StringValue!),
                    JsonNode.Parse(roundTripped.StringValue!)));
            }
            else
            {
                Assert.Equal(original, roundTripped);
            }
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void WorkflowValue_SpecialDoubles_SerializeAsNullAndAsIntUsesFallback(double special)
    {
        var val = WorkflowValue.FromDouble(special);

        var json = WorkflowJson.Serialize(val);
        Assert.Equal("null", json);

        var deserialized = WorkflowJson.Deserialize<WorkflowValue>(json);
        Assert.Equal(WorkflowValueKind.Null, deserialized.Kind);
        Assert.Equal(-77, val.AsInt(fallback: -77));
    }

    [Fact]
    public void WorkflowValue_InvalidJsonFallback_NeverThrowsOnSerialize()
    {
        var invalidJson = WorkflowValue.FromJson("{not-valid-json");
        var serialized = WorkflowJson.Serialize(invalidJson);
        var restored = WorkflowJson.Deserialize<WorkflowValue>(serialized);
        Assert.Equal(WorkflowValueKind.String, restored.Kind);
        Assert.Equal("{not-valid-json", restored.StringValue);

        var blankJson = WorkflowValue.FromJson("   ");
        Assert.Equal("null", WorkflowJson.Serialize(blankJson));
    }

    [Fact]
    public void WorkflowValue_Conversions_RespectInvariantsAcrossSeededInputs()
    {
        var rng = new Random(20260411);

        for (var i = 0; i < 400; i++)
        {
            long n = rng.NextInt64(-10_000_000, 10_000_001);
            var intVal = WorkflowValue.FromInt(n);
            Assert.True(intVal.IsNumber);
            Assert.Equal(n != 0, intVal.AsBool());
            Assert.Equal(n, intVal.AsInt());
            Assert.Equal((double)n, intVal.AsDouble(), 6);
            Assert.Equal(n.ToString(CultureInfo.InvariantCulture), intVal.AsString());
            Assert.Equal(n, intVal.ToClrObject());

            var strFromInt = WorkflowValue.FromString(n.ToString(CultureInfo.InvariantCulture));
            Assert.False(strFromInt.IsNumber);
            Assert.Equal(n, strFromInt.AsInt());
            Assert.Equal((double)n, strFromInt.AsDouble(), 6);
        }

        Assert.False(WorkflowValue.Null.AsBool());
        Assert.False(WorkflowValue.FromString("").AsBool());
        Assert.False(WorkflowValue.FromString("false").AsBool());
        Assert.False(WorkflowValue.FromString("FALSE").AsBool());
        Assert.True(WorkflowValue.FromString("true").AsBool());
        Assert.Equal(1, WorkflowValue.FromBool(true).AsInt());
        Assert.Equal(0, WorkflowValue.FromBool(false).AsInt());
        Assert.Equal(1.0, WorkflowValue.FromBool(true).AsDouble());
        Assert.Equal("true", WorkflowValue.FromBool(true).AsString());
        Assert.Equal("false", WorkflowValue.FromBool(false).AsString());
        Assert.Null(WorkflowValue.Null.ToClrObject());
    }
}
