using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowEdgeSerializationTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    [Fact]
    public void WorkflowEdge_VisualMetadata_RoundTripsAllProperties()
    {
        var graph = new WorkflowGraph
        {
            Id = "wire-meta",
            Name = "Wire Metadata Test",
            UpdatedAtUtc = new DateTimeOffset(2026, 4, 21, 12, 30, 0, TimeSpan.Zero),
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start", Position = new(40, 120) },
                new WorkflowNode { Id = "n1", Type = "core.log", Position = new(340, 120) }
            ],
            Edges =
            [
                new WorkflowEdge
                {
                    Id = "e1",
                    FromNode = "s",
                    FromPort = "exec.out",
                    ToNode = "n1",
                    ToPort = "exec.in",
                    Routing = "step",
                    LoopSide = "bottom",
                    AboveNodes = true,
                    Color = "#8b5cf6",
                    Label = "Retry Branch",
                    Bend = new NodePosition(215, 42)
                }
            ]
        };

        var json = WorkflowJson.Serialize(graph);
        var restored = WorkflowJson.Deserialize<WorkflowGraph>(json);

        Assert.NotNull(restored);
        Assert.Equal(graph.UpdatedAtUtc, restored!.UpdatedAtUtc);
        var edge = Assert.Single(restored.Edges);
        Assert.Equal("step", edge.Routing);
        Assert.Equal("bottom", edge.LoopSide);
        Assert.True(edge.AboveNodes);
        Assert.Equal("#8b5cf6", edge.Color);
        Assert.Equal("Retry Branch", edge.Label);
        Assert.Equal(new NodePosition(215, 42), edge.Bend);
        Assert.Empty(WorkflowValidator.ValidateForRun(restored, _registry));
    }

    [Fact]
    public void WorkflowEdge_NullVisualMetadata_IsOmittedFromSerializedJson()
    {
        var edge = new WorkflowEdge
        {
            Id = "e1",
            FromNode = "s",
            FromPort = "exec.out",
            ToNode = "n1",
            ToPort = "exec.in"
        };

        var json = WorkflowJson.Serialize(edge);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("routing", out _));
        Assert.False(doc.RootElement.TryGetProperty("loopSide", out _));
        Assert.False(doc.RootElement.TryGetProperty("aboveNodes", out _));
        Assert.False(doc.RootElement.TryGetProperty("color", out _));
        Assert.False(doc.RootElement.TryGetProperty("label", out _));
        Assert.False(doc.RootElement.TryGetProperty("bend", out _));
    }

    [Fact]
    public void LegacySchemaV1JsonWithoutVisualEdgeFields_DeserializesCleanly()
    {
        const string legacyJson = """
        {
          "schemaVersion": 1,
          "id": "legacy-v1",
          "name": "Legacy Graph",
          "nodes": [
            { "id": "s", "type": "core.start", "position": { "x": 10, "y": 20 } },
            { "id": "l", "type": "core.log", "position": { "x": 210, "y": 20 }, "config": { "message": "hi" } }
          ],
          "edges": [
            { "id": "e1", "fromNode": "s", "fromPort": "exec.out", "toNode": "l", "toPort": "exec.in" }
          ]
        }
        """;

        var wf = WorkflowJson.Deserialize<WorkflowGraph>(legacyJson);
        Assert.NotNull(wf);
        Assert.Null(wf!.UpdatedAtUtc);
        var edge = Assert.Single(wf.Edges);
        Assert.Null(edge.Routing);
        Assert.Null(edge.LoopSide);
        Assert.Null(edge.AboveNodes);
        Assert.Null(edge.Color);
        Assert.Null(edge.Label);
        Assert.Null(edge.Bend);
        Assert.Empty(WorkflowValidator.ValidateForRun(wf, _registry));
    }

    [Theory]
    [InlineData("bezier", "top", true, "#6366f1", "Loop")]
    [InlineData("step", "bottom", false, "#10b981", "Fast Path")]
    [InlineData("straight", "top", true, "#f43f5e", "OnError")]
    [InlineData(null, null, null, null, null)]
    public void WorkflowEdge_AllWireStyleCombinations_RoundTripDeterministically(
        string? routing, string? loopSide, bool? aboveNodes, string? color, string? label)
    {
        var edge = new WorkflowEdge
        {
            Id = "e_combo",
            FromNode = "n1",
            FromPort = "exec.out",
            ToNode = "n2",
            ToPort = "exec.in",
            Routing = routing,
            LoopSide = loopSide,
            AboveNodes = aboveNodes,
            Color = color,
            Label = label
        };

        var json = WorkflowJson.Serialize(edge);
        var restored = WorkflowJson.Deserialize<WorkflowEdge>(json);

        Assert.NotNull(restored);
        Assert.Equal(edge, restored);
    }

    [Fact]
    public void StarterWorkflow_HasStyledLoopBackEdgeAndPassesStrictValidation()
    {
        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var loopEdge = Assert.Single(starter.Edges, e => e.Id == "e5");

        Assert.Equal("step", loopEdge.Routing);
        Assert.Equal("top", loopEdge.LoopSide);
        Assert.True(loopEdge.AboveNodes);
        Assert.Equal("Next Iteration", loopEdge.Label);
        Assert.Empty(WorkflowValidator.ValidateForRun(starter, _registry));
    }

    [Fact]
    public void WorkflowEdge_BendCoordinates_PreserveNegativeAndFractionalValues()
    {
        var edge = new WorkflowEdge
        {
            Id = "e_bend",
            FromNode = "a",
            FromPort = "exec.out",
            ToNode = "b",
            ToPort = "exec.in",
            Bend = new NodePosition(-125.5, 480.25)
        };

        var restored = WorkflowJson.Deserialize<WorkflowEdge>(WorkflowJson.Serialize(edge));
        Assert.NotNull(restored?.Bend);
        Assert.Equal(-125.5, restored!.Bend!.X);
        Assert.Equal(480.25, restored.Bend.Y);
    }

    [Fact]
    public void WorkflowGraph_GhostNodeAndStyledEdges_PreserveAllDataOnRoundTrip()
    {
        var wf = new WorkflowGraph
        {
            Id = "ghost-styled",
            Name = "Ghost Styled",
            RequiredPacks = ["core.builtin", "pack.navmesh"],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "g",
                    Type = "vnavmesh.pathTo",
                    Label = "Walk",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["destination"] = WorkflowValue.FromString("Limsa"),
                        ["fly"] = WorkflowValue.FromBool(false),
                        ["tolerance"] = WorkflowValue.FromDouble(2.5)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge
                {
                    Id = "e1",
                    FromNode = "s",
                    FromPort = "exec.out",
                    ToNode = "g",
                    ToPort = "exec.in",
                    Routing = "bezier",
                    Color = "#f59e0b",
                    Label = "Walk Path"
                }
            ]
        };

        var restored = WorkflowJson.Deserialize<WorkflowGraph>(WorkflowJson.Serialize(wf));
        Assert.NotNull(restored);
        Assert.Equal(2, restored!.RequiredPacks.Count);
        Assert.Equal("Limsa", restored.Nodes[1].Config["destination"].AsString());
        Assert.Equal(2.5, restored.Nodes[1].Config["tolerance"].AsDouble());
        Assert.Equal("#f59e0b", restored.Edges[0].Color);
        Assert.Equal("Walk Path", restored.Edges[0].Label);
    }
}
