using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class WorkflowGraphPropertyTests
{
    private static readonly BuiltInNodeRegistry Registry = new();

    private static WorkflowGraph GenerateValidGraph(Random rng, int seedIndex, bool includeGhostNode)
    {
        var nodeCount = rng.Next(1, 7);
        var nodes = new List<WorkflowNode>
        {
            new() { Id = "n_start", Type = "core.start", Position = new(rng.Next(0, 500), rng.Next(0, 500)) }
        };
        var edges = new List<WorkflowEdge>();
        var prevId = "n_start";
        var prevPort = "exec.out";

        for (var i = 0; i < nodeCount; i++)
        {
            var id = $"n_{i}";
            var kind = rng.Next(4);
            WorkflowNode node;
            string nextOutPort;

            if (includeGhostNode && i == nodeCount - 1)
            {
                node = new WorkflowNode
                {
                    Id = id,
                    Type = $"plugin.ghost_{seedIndex % 5}",
                    Position = new(100 * (i + 1), 50),
                    Config = new() { ["rawKey"] = WorkflowValue.FromInt(rng.Next(1, 100)) }
                };
                nextOutPort = "exec.out";
            }
            else if (kind == 0)
            {
                node = new WorkflowNode
                {
                    Id = id,
                    Type = "core.log",
                    Position = new(100 * (i + 1), 50),
                    Config = new() { ["level"] = WorkflowValue.FromString("INFO"), ["message"] = WorkflowValue.FromString($"step {{{{ {i} + 1 }}}}") }
                };
                nextOutPort = "exec.out";
            }
            else if (kind == 1)
            {
                node = new WorkflowNode
                {
                    Id = id,
                    Type = "core.setVariable",
                    Position = new(100 * (i + 1), 50),
                    Config = new() { ["name"] = WorkflowValue.FromString("v"), ["expression"] = WorkflowValue.FromString($"vars.v + {rng.Next(1, 5)}") }
                };
                nextOutPort = "exec.out";
            }
            else if (kind == 2)
            {
                node = new WorkflowNode
                {
                    Id = id,
                    Type = "core.delay",
                    Position = new(100 * (i + 1), 50),
                    Config = new() { ["durationMs"] = WorkflowValue.FromInt(rng.Next(0, 1000)) },
                    Resilience = new() { TimeoutMs = rng.Next(0, 5000), MaxRetries = rng.Next(0, 3), RetryDelayMs = rng.Next(0, 500) }
                };
                nextOutPort = "exec.out";
            }
            else
            {
                node = new WorkflowNode
                {
                    Id = id,
                    Type = "core.if",
                    Position = new(100 * (i + 1), 50),
                    Config = new() { ["condition"] = WorkflowValue.FromString("vars.v >= 0") }
                };
                nextOutPort = rng.Next(2) == 0 ? "exec.true" : "exec.false";
            }

            nodes.Add(node);
            edges.Add(new WorkflowEdge
            {
                Id = $"e_{i}",
                FromNode = prevId,
                FromPort = prevPort,
                ToNode = id,
                ToPort = "exec.in"
            });

            prevId = id;
            prevPort = nextOutPort;
        }

        return new WorkflowGraph
        {
            Id = $"wf_prop_{seedIndex}",
            Name = $"Property Workflow {seedIndex}",
            Description = $"Seed {seedIndex}",
            Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
            {
                ["v"] = new() { Type = "int", Default = WorkflowValue.FromInt(rng.Next(-50, 51)), Exposed = rng.Next(2) == 0 }
            },
            Nodes = nodes,
            Edges = edges
        };
    }

    [Fact]
    public void WorkflowJson_RoundTrip_PreservesGraphAndValidationResult()
    {
        var rng = new Random(20260420);

        for (var i = 0; i < 300; i++)
        {
            var hasGhost = i % 3 == 0;
            var graph = GenerateValidGraph(rng, i, includeGhostNode: hasGhost);

            var beforeSave = WorkflowValidator.ValidateForSave(graph, Registry);
            var beforeRun = WorkflowValidator.ValidateForRun(graph, Registry);

            var json = WorkflowJson.Serialize(graph);
            var restored = WorkflowJson.Deserialize<WorkflowGraph>(json);

            Assert.NotNull(restored);
            Assert.Equal(graph.Id, restored!.Id);
            Assert.Equal(graph.Name, restored.Name);
            Assert.Equal(graph.Nodes.Count, restored.Nodes.Count);
            Assert.Equal(graph.Edges.Count, restored.Edges.Count);
            Assert.Equal(graph.Variables.Count, restored.Variables.Count);

            var afterSave = WorkflowValidator.ValidateForSave(restored, Registry);
            var afterRun = WorkflowValidator.ValidateForRun(restored, Registry);

            Assert.Equal(beforeSave.Select(x => (x.Severity, x.Code, x.NodeId, x.EdgeId)),
                         afterSave.Select(x => (x.Severity, x.Code, x.NodeId, x.EdgeId)));
            Assert.Equal(beforeRun.Select(x => (x.Severity, x.Code, x.NodeId, x.EdgeId)),
                         afterRun.Select(x => (x.Severity, x.Code, x.NodeId, x.EdgeId)));
        }
    }

    [Fact]
    public void WorkflowValidator_SaveVsRunGhostInvariants_HoldAcrossSeededGraphs()
    {
        var rng = new Random(20260421);

        for (var i = 0; i < 300; i++)
        {
            var hasGhost = rng.Next(2) == 0;
            var graph = GenerateValidGraph(rng, i, includeGhostNode: hasGhost);

            var saveIssues = WorkflowValidator.ValidateForSave(graph, Registry);
            var runIssues = WorkflowValidator.ValidateForRun(graph, Registry);

            // Save must NEVER fail with an Error for UNKNOWN_NODE_TYPE.
            Assert.DoesNotContain(saveIssues, x => x.Code == "UNKNOWN_NODE_TYPE" && x.Severity == ValidationSeverity.Error);

            if (hasGhost)
            {
                Assert.Contains(saveIssues, x => x.Code == "UNKNOWN_NODE_TYPE" && x.Severity == ValidationSeverity.Warning);
                Assert.Contains(runIssues, x => x.Code == "UNKNOWN_NODE_TYPE" && x.Severity == ValidationSeverity.Error);
            }
            else
            {
                Assert.DoesNotContain(saveIssues, x => x.Severity == ValidationSeverity.Error);
                Assert.DoesNotContain(runIssues, x => x.Severity == ValidationSeverity.Error);
            }

            // WorkflowGraph.Validate() matches ValidateForSave error messages.
            var legacyErrors = graph.Validate();
            var saveErrorMessages = WorkflowValidator.ValidateForSave(graph)
                .Where(x => x.Severity == ValidationSeverity.Error)
                .Select(x => x.Message)
                .ToList();
            Assert.Equal(saveErrorMessages, legacyErrors);
        }
    }
}
