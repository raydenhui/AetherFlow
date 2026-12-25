using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using Xunit;

namespace AetherFlow.Tests.Model;

public sealed class WorkflowAnnotationTests
{
    private static WorkflowGraph BaseGraph(List<WorkflowAnnotation>? annotations = null) => new()
    {
        Id = "wf-annot",
        Name = "Annotated Workflow",
        Nodes =
        [
            new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new WorkflowNode
            {
                Id = "n_log",
                Type = "core.log",
                Label = "Log",
                Position = new(340, 120),
                Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("hello") }
            }
        ],
        Edges =
        [
            new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
        ],
        Annotations = annotations
    };

    [Fact]
    public void WorkflowGraph_OmitsAnnotationsWhenNullOrEmpty()
    {
        var jsonNull = WorkflowJson.Serialize(BaseGraph(null));
        var jsonEmpty = WorkflowJson.Serialize(BaseGraph([]));

        Assert.DoesNotContain("\"annotations\"", jsonNull, StringComparison.Ordinal);
        Assert.DoesNotContain("\"annotations\"", jsonEmpty, StringComparison.Ordinal);
        Assert.Null(BaseGraph([]).Annotations);
    }

    [Fact]
    public void WorkflowGraph_RoundTripsNotesAndFrames_AndClonesCleanly()
    {
        var annotations = new List<WorkflowAnnotation>
        {
            new()
            {
                Id = "a_note_1",
                Kind = "note",
                Title = "Turn-In Prep",
                Text = "Ensure 3 HQ items before running.",
                Position = new(80, 320),
                Width = 260,
                Height = 150,
                Color = "amber"
            },
            new()
            {
                Id = "a_frame_1",
                Kind = "frame",
                Title = "Main Loop",
                Text = "",
                Position = new(20, 80),
                Width = 640,
                Height = 240,
                Color = "indigo"
            }
        };

        var original = BaseGraph(annotations);
        var json = WorkflowJson.Serialize(original);
        Assert.Contains("\"annotations\"", json, StringComparison.Ordinal);

        var deserialized = WorkflowJson.Deserialize<WorkflowGraph>(json);
        Assert.NotNull(deserialized);
        Assert.NotNull(deserialized!.Annotations);
        Assert.Equal(2, deserialized.Annotations!.Count);
        Assert.Equal("a_note_1", deserialized.Annotations[0].Id);
        Assert.Equal("note", deserialized.Annotations[0].Kind);
        Assert.Equal("amber", deserialized.Annotations[0].Color);
        Assert.Equal(260, deserialized.Annotations[0].Width);
        Assert.Equal("a_frame_1", deserialized.Annotations[1].Id);
        Assert.Equal("frame", deserialized.Annotations[1].Kind);
        Assert.Equal("indigo", deserialized.Annotations[1].Color);

        var cloned = WorkflowGraphEditor.Clone(original);
        Assert.NotNull(cloned.Annotations);
        Assert.Equal(2, cloned.Annotations!.Count);
        Assert.NotSame(original.Annotations, cloned.Annotations);
    }

    [Fact]
    public void WorkflowValidator_FlagsMissingAndDuplicateAnnotationIds()
    {
        var invalid = BaseGraph(
        [
            new WorkflowAnnotation { Id = "  ", Kind = "note", Title = "Empty" },
            new WorkflowAnnotation { Id = "a1", Kind = "note", Title = "First" },
            new WorkflowAnnotation { Id = "a1", Kind = "frame", Title = "Dup" }
        ]);

        var issues = WorkflowValidator.ValidateForSave(invalid);
        Assert.Contains(issues, i => i.Code == "EMPTY_ANNOTATION_ID" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.Code == "DUPLICATE_ANNOTATION_ID" && i.Severity == ValidationSeverity.Error);

        var valid = BaseGraph([new WorkflowAnnotation { Id = "a1", Kind = "note", Title = "OK" }]);
        Assert.DoesNotContain(WorkflowValidator.ValidateForSave(valid), i => i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public async Task WorkflowRunner_IgnoresAnnotationsCompletelyDuringExecution()
    {
        var wf = BaseGraph(
        [
            new WorkflowAnnotation { Id = "a1", Kind = "note", Title = "Note", Text = "{{ invalid syntax!!!" },
            new WorkflowAnnotation { Id = "a2", Kind = "frame", Title = "Frame", Color = "emerald" }
        ]);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(2, snap.StepsExecuted);
    }
}
