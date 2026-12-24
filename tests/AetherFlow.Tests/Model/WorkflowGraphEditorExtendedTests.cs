using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class WorkflowGraphEditorExtendedTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private NodeDefinition Schema(string typeId)
    {
        Assert.True(_registry.TryGet(typeId, out var h));
        return h.Definition;
    }

    [Theory]
    [InlineData("42", "int", WorkflowValueKind.Int, "42")]
    [InlineData("3.9", "int", WorkflowValueKind.Int, "3")]
    [InlineData("notanint", "int", WorkflowValueKind.Int, "0")]
    [InlineData("NaN", "int", WorkflowValueKind.Int, "0")]
    [InlineData("Infinity", "int", WorkflowValueKind.Int, "0")]
    [InlineData("3.25", "float", WorkflowValueKind.Double, "3.25")]
    [InlineData("NaN", "float", WorkflowValueKind.Double, "0")]
    [InlineData("true", "bool", WorkflowValueKind.Bool, "true")]
    [InlineData("TRUE", "bool", WorkflowValueKind.Bool, "true")]
    [InlineData("1", "bool", WorkflowValueKind.Bool, "true")]
    [InlineData("false", "bool", WorkflowValueKind.Bool, "false")]
    [InlineData("0", "bool", WorkflowValueKind.Bool, "false")]
    [InlineData("hello", "string", WorkflowValueKind.String, "hello")]
    [InlineData("hello", "unknownType", WorkflowValueKind.String, "hello")]
    public void CoerceVariableDefault_HandlesEdgeInputsSafely(
        string raw, string type, WorkflowValueKind expectedKind, string expectedString)
    {
        var val = WorkflowGraphEditor.CoerceVariableDefault(raw, type);
        Assert.Equal(expectedKind, val.Kind);
        Assert.Equal(expectedString, val.AsString());
    }

    [Fact]
    public void RenameVariable_PreservesCustomHudLabelAndUpdatesDefaultLabel()
    {
        var wf = WorkflowGraphEditor.CreateBlank("ren-var", "Rename Var");
        (wf, _) = WorkflowGraphEditor.AddVariable(wf, "a", "int", "1", true, label: "a");
        (wf, _) = WorkflowGraphEditor.AddVariable(wf, "b", "int", "2", true, label: "Custom Label B");

        (wf, var okA) = WorkflowGraphEditor.RenameVariable(wf, "a", "alpha");
        Assert.True(okA);
        Assert.Equal("alpha", wf.Variables["alpha"].Label);

        (wf, var okB) = WorkflowGraphEditor.RenameVariable(wf, "b", "beta");
        Assert.True(okB);
        Assert.Equal("Custom Label B", wf.Variables["beta"].Label);

        // Collision or missing old name rejected
        Assert.False(WorkflowGraphEditor.RenameVariable(wf, "alpha", "beta").Renamed);
        Assert.False(WorkflowGraphEditor.RenameVariable(wf, "missing", "gamma").Renamed);
        Assert.False(WorkflowGraphEditor.RenameVariable(wf, "alpha", "   ").Renamed);
        Assert.False(WorkflowGraphEditor.RenameVariable(wf, "alpha", "alpha").Renamed);
    }

    [Fact]
    public void UpdateAndDeleteEdge_HandlesUnknownIdsAndBendClearing()
    {
        var wf = WorkflowGraphEditor.CreateBlank("edge-ext", "Edge Ext");
        (wf, var n1) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));
        (wf, var edge) = WorkflowGraphEditor.Connect(wf, "n_start", "exec.out", n1!.Id, "exec.in");
        Assert.NotNull(edge);

        // Add bend manually then clear via UpdateEdgeStyle
        wf = wf with { Edges = [edge! with { Bend = new NodePosition(120, 40) }] };
        wf = WorkflowGraphEditor.UpdateEdgeStyle(wf, edge.Id, clearBend: true, routing: "invalid-style");
        Assert.Null(wf.Edges[0].Bend);
        Assert.Null(wf.Edges[0].Routing);

        // Unknown edge IDs are safe no-ops
        Assert.Same(wf, WorkflowGraphEditor.UpdateEdgeStyle(wf, "missing", label: "x"));
        Assert.False(WorkflowGraphEditor.DeleteEdge(wf, "missing").Deleted);

        // Delete existing edge
        (wf, var delOk) = WorkflowGraphEditor.DeleteEdge(wf, edge.Id);
        Assert.True(delOk);
        Assert.Empty(wf.Edges);
    }

    [Fact]
    public void UpdateNodePosition_IgnoresNaNOrInfinityCoordinates()
    {
        var wf = WorkflowGraphEditor.CreateBlank("pos-nan", "Pos NaN");
        var origPos = wf.Nodes[0].Position;

        Assert.Same(wf, WorkflowGraphEditor.UpdateNodePosition(wf, "n_start", double.NaN, 10));
        Assert.Same(wf, WorkflowGraphEditor.UpdateNodePosition(wf, "n_start", 10, double.PositiveInfinity));
        Assert.Equal(origPos, wf.Nodes[0].Position);
    }

    [Fact]
    public void MoveNodeOrder_HandlesZeroDeltaMissingNodeAndBoundaries()
    {
        var wf = WorkflowGraphEditor.CreateBlank("ord-edge", "Ord Edge");
        (wf, var n1) = WorkflowGraphEditor.AddNode(wf, Schema("core.log"));

        Assert.Same(wf, WorkflowGraphEditor.MoveNodeOrder(wf, n1!.Id, 0));
        Assert.Same(wf, WorkflowGraphEditor.MoveNodeOrder(wf, "missing", -1));
        Assert.Same(wf, WorkflowGraphEditor.MoveNodeOrder(wf, "n_start", -5));
        Assert.Same(wf, WorkflowGraphEditor.MoveNodeOrder(wf, n1.Id, +5));
    }

    [Fact]
    public void ImportFromJson_RejectsInvalidGraphsAndPreservesGhostNodes()
    {
        const string multiStart = """
        {
          "schemaVersion": 1,
          "id": "multi-start",
          "name": "Multi Start",
          "nodes": [
            { "id": "s1", "type": "core.start" },
            { "id": "s2", "type": "core.start" }
          ],
          "edges": []
        }
        """;
        var multiRes = WorkflowGraphEditor.ImportFromJson(multiStart, _registry);
        Assert.False(multiRes.Success);
        Assert.Contains("core.start", multiRes.Error, StringComparison.Ordinal);

        const string ghostGraph = """
        {
          "schemaVersion": 1,
          "id": "ghost-import",
          "name": "Ghost Import",
          "nodes": [
            { "id": "s1", "type": "core.start" },
            { "id": "g1", "type": "vnavmesh.pathTo", "config": { "destination": "Limsa" } }
          ],
          "edges": [
            { "id": "e1", "fromNode": "s1", "fromPort": "exec.out", "toNode": "g1", "toPort": "exec.in" }
          ]
        }
        """;
        var ghostRes = WorkflowGraphEditor.ImportFromJson(ghostGraph, _registry);
        Assert.True(ghostRes.Success);
        Assert.Equal("Limsa", ghostRes.Workflow!.Nodes[1].Config["destination"].AsString());
    }

    [Fact]
    public void ExportToJson_HandlesNullGracefully()
    {
        var res = WorkflowGraphEditor.ExportToJson(null!);
        Assert.False(res.Success);
        Assert.NotNull(res.Error);
    }

    [Fact]
    public void FilterWorkflows_MatchesByNodeTypeAndNodeLabel()
    {
        var wf = WorkflowGraphEditor.CreateBlank("wf-search", "Generic Flow");
        (wf, var npc) = WorkflowGraphEditor.AddNode(wf, Schema("game.interactNpc"));
        wf = WorkflowGraphEditor.UpdateNodeLabel(wf, npc!.Id, "Talk to Levemete Grigge");
        (wf, _) = WorkflowGraphEditor.Connect(wf, "n_start", "exec.out", npc.Id, "exec.in");

        Assert.Single(WorkflowGraphEditor.FilterWorkflows([wf], _registry, null, "grigge", null));
        Assert.Single(WorkflowGraphEditor.FilterWorkflows([wf], _registry, null, "game.interactNpc", null));
        Assert.Empty(WorkflowGraphEditor.FilterWorkflows([wf], _registry, null, "not-found", null));
    }
}
