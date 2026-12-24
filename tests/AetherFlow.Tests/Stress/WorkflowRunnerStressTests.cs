using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowRunnerStressTests
{
    [Fact]
    public async Task WorkflowRunner_RapidStartPauseStepResumeStop_NeverDeadlocksOrCorruptsState()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var wf = new WorkflowGraph
        {
            Id = "stress-loop",
            Name = "Stress Loop",
            Variables = new() { ["n"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "w",
                    Type = "core.while",
                    Config = new() { ["condition"] = WorkflowValue.FromString("vars.n < 8"), ["maxIterations"] = WorkflowValue.FromInt(8) }
                },
                new WorkflowNode
                {
                    Id = "inc",
                    Type = "core.setVariable",
                    Config = new() { ["name"] = WorkflowValue.FromString("n"), ["expression"] = WorkflowValue.FromString("vars.n + 1") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "w", FromPort = "exec.body", ToNode = "inc", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "inc", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" }
            ]
        };

        var rng = new Random(20260450);

        for (var burst = 0; burst < 50; burst++)
        {
            runner.SetBreakpoints(burst % 3 == 0 ? ["inc"] : []);
            var runTask = runner.StartAsync(wf);

            // Hammer Pause / StepOver / Resume / Stop concurrently from multiple tasks
            var hammer = Task.WhenAll(Enumerable.Range(0, 4).Select(workerIdx => Task.Run(() =>
            {
                var localRng = new Random((burst * 31) + workerIdx);
                for (var op = 0; op < 8; op++)
                {
                    switch (localRng.Next(4))
                    {
                        case 0: runner.Pause($"stress-pause-{burst}"); break;
                        case 1: runner.StepOver(); break;
                        case 2: runner.Resume(); break;
                        case 3: runner.SetBreakpoints(op % 2 == 0 ? ["w"] : []); break;
                    }
                }
            })));

            await hammer.WaitAsync(TimeSpan.FromSeconds(5));

            if (rng.Next(2) == 0)
                runner.Stop($"stress-stop-{burst}");
            else
                runner.Resume();

            // Guarantee release if a late Pause arrived during hammer
            if (!runTask.IsCompleted)
            {
                runner.SetBreakpoints([]);
                runner.Resume();
            }

            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            var snap = runner.LatestSnapshot;
            Assert.True(
                snap.Status is RunStatus.Completed or RunStatus.Aborted,
                $"Unexpected terminal status '{snap.Status}' on burst {burst}");
            Assert.NotNull(snap.FinishedAtUtc);
        }

        Assert.Equal(WorkflowRunner.MaxRunHistory, runner.RecentRuns.Count);
    }

    [Fact]
    public async Task WorkflowRepository_ConcurrentSaveGetListDelete_NeverThrowsOrLeavesTmpFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-repo-stress-{Guid.NewGuid():N}");
        try
        {
            var repo = new WorkflowRepository(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "corrupt.json"), "{broken-json");

            var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 25; i++)
                {
                    var id = $"wf-worker-{worker % 4}";
                    repo.Save(GraphBuilders.MinimalWorkflow(id, $"Name {worker}-{i}"));
                    var got = repo.Get(id);
                    if (got is not null)
                        Assert.Equal(id, got.Id);

                    var diag = repo.ListWithDiagnostics();
                    Assert.Single(diag.Errors);

                    if (i % 5 == 0)
                        repo.Delete(id);
                }
            })).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(Directory.EnumerateFiles(tempDir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
