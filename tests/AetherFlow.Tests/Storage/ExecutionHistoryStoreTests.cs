using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class ExecutionHistoryStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"af-hist-tests-{Guid.NewGuid():N}");
    private readonly BuiltInNodeRegistry _registry = new();

    public ExecutionHistoryStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private string SubDir(string name) => Path.Combine(_tempRoot, name);

    private static RunHistoryDetail MakeSyntheticDetail(
        string runId,
        string workflowId = "wf-a",
        string workflowName = "Workflow A",
        RunStatus status = RunStatus.Completed,
        DateTimeOffset? startedAt = null,
        string? largeOutput = null)
    {
        var start = startedAt ?? DateTimeOffset.UtcNow;
        var summary = new RunSummary(
            RunId: runId,
            WorkflowId: workflowId,
            WorkflowName: workflowName,
            Status: status,
            StatusReason: status == RunStatus.Faulted ? "Boom" : "Completed",
            StepsExecuted: 2,
            StartedAtUtc: start,
            FinishedAtUtc: start.AddMilliseconds(150),
            DurationMs: 150,
            TriggerSource: "manual",
            FailedNodeId: status == RunStatus.Faulted ? "n_log" : null,
            ErrorCode: status == RunStatus.Faulted ? "FAULT" : null,
            NodeCount: 2,
            LogCount: 1);

        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (largeOutput is not null)
            outputs["payload"] = WorkflowValue.FromString(largeOutput);

        return new RunHistoryDetail(
            Summary: summary,
            Trace:
            [
                new ExecutionStepTrace(1, "n_start", "Start", "core.start", "completed", start, 5, new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)),
                new ExecutionStepTrace(2, "n_log", "Log", "core.log", status == RunStatus.Faulted ? "faulted" : "completed", start.AddMilliseconds(5), 145, outputs)
            ],
            Logs: [new RunLogEntry(start, "INFO", "n_log", $"Run {runId}", runId)],
            NodePins: new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal)
            {
                ["n_log"] = new("n_log", "completed", 145, outputs)
            },
            FinalVariables: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["counter"] = WorkflowValue.FromInt(42)
            },
            CallStack: []);
    }

    [Fact]
    public async Task PersistedRuns_SurviveFreshStoreInstance_WithIntactTraceLogsPinsAndVariables()
    {
        var dir = SubDir("restart-survive");
        var gw = new FakeGameGateway();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

        var wf = new WorkflowGraph
        {
            Id = "wf-persist",
            Name = "Persist Test",
            Variables = new(StringComparer.Ordinal)
            {
                ["count"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start" },
                new WorkflowNode
                {
                    Id = "n_set",
                    Type = "core.setVariable",
                    Label = "Increment",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("count"),
                        ["expression"] = WorkflowValue.FromString("vars.count + 7")
                    }
                },
                new WorkflowNode
                {
                    Id = "n_log",
                    Type = "core.log",
                    Label = "Say Hello",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Count={{ vars.count }}") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_set", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_set", FromPort = "exec.out", ToNode = "n_log", ToPort = "exec.in" }
            ]
        };

        string runId;
        using (var store = new ExecutionHistoryStore(dir))
        using (var runner = new WorkflowRunner(_registry, gw, time: clock, historyStore: store))
        {
            RunHistoryDetail? completed = null;
            runner.RunCompleted += d => completed = d;

            await runner.StartAsync(wf, triggerSource: "trigger:interval", triggerId: "trig-1");
            await store.FlushAsync();

            Assert.NotNull(completed);
            runId = completed!.Summary.RunId;
            Assert.Equal("trigger:interval", completed.Summary.TriggerSource);
            Assert.Equal("trig-1", completed.Summary.TriggerId);
            Assert.Equal(3, completed.Summary.NodeCount);
        }

        // Simulate plugin restart with a brand new ExecutionHistoryStore instance on the same folder.
        using var reloaded = new ExecutionHistoryStore(dir);
        var summaries = reloaded.GetSummaries();
        Assert.Single(summaries);
        Assert.Equal(runId, summaries[0].RunId);
        Assert.Equal("trigger:interval", summaries[0].TriggerSource);
        Assert.Equal("trig-1", summaries[0].TriggerId);

        var detail = await reloaded.GetDetailAsync(runId);
        Assert.NotNull(detail);
        Assert.Equal(3, detail!.Trace.Count);
        Assert.Equal(["n_start", "n_set", "n_log"], detail.Trace.Select(static s => s.NodeId).ToArray());
        Assert.Equal([1, 2, 3], detail.Trace.Select(static s => s.Seq).ToArray());
        Assert.Equal(7L, detail.FinalVariables["count"].AsInt());
        Assert.Contains(detail.Logs, l => l.Message.Contains("Count=7", StringComparison.Ordinal));
        Assert.True(detail.NodePins.ContainsKey("n_log"));

        var exported = await reloaded.ExportJsonAsync(runId);
        Assert.NotNull(exported);
        Assert.Contains(runId, exported!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetentionPruning_DeletesExcessSummariesAndFiles_OnRecordAndWhenLowered()
    {
        var dir = SubDir("retention");
        var baseTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        using var store = new ExecutionHistoryStore(dir, maxRecords: 15);
        var prunedEvents = 0;
        store.HistoryChanged += args =>
        {
            if (args.Kind == ExecutionHistoryChangeKind.Pruned)
                prunedEvents++;
        };

        for (var i = 1; i <= 20; i++)
            store.Record(MakeSyntheticDetail($"run_{i:00}", startedAt: baseTime.AddSeconds(i)));

        await store.FlushAsync();

        var runsDir = Path.Combine(dir, "runs");
        Assert.Equal(15, store.GetSummaries().Count);
        Assert.Equal(15, Directory.GetFiles(runsDir, "*.json").Length);
        Assert.False(File.Exists(Path.Combine(runsDir, "run_01.json")));
        Assert.True(File.Exists(Path.Combine(runsDir, "run_20.json")));

        // Lower retention from 15 -> 10: oldest 5 records and files must be deleted immediately.
        store.ApplyRetention(10);
        await store.FlushAsync();

        Assert.Equal(10, store.GetSummaries().Count);
        Assert.Equal(10, Directory.GetFiles(runsDir, "*.json").Length);
        Assert.True(prunedEvents >= 1);
        Assert.False(File.Exists(Path.Combine(runsDir, "run_10.json")));
        Assert.True(File.Exists(Path.Combine(runsDir, "run_11.json")));
        Assert.True(File.Exists(Path.Combine(runsDir, "run_20.json")));
    }

    [Fact]
    public async Task TotalBytesCap_PrunesOldestRunsWhenDiskCapExceeded()
    {
        var dir = SubDir("byte-cap");
        var baseTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        // Enforce a 16 KiB total cap with 4 KiB payloads so oldest runs get pruned automatically.
        using var store = new ExecutionHistoryStore(dir, maxRecords: 50, maxTotalBytes: 16 * 1024);
        var payload = new string('X', 3500);
        for (var i = 1; i <= 10; i++)
            store.Record(MakeSyntheticDetail($"big_{i:00}", startedAt: baseTime.AddSeconds(i), largeOutput: payload));

        await store.FlushAsync();

        var files = Directory.GetFiles(Path.Combine(dir, "runs"), "*.json");
        Assert.True(files.Length < 10, $"Expected byte cap to prune oldest run files, found {files.Length}.");
        Assert.True(files.Length >= 1);
        Assert.Equal(files.Length, store.GetSummaries().Count);
        Assert.True(File.Exists(Path.Combine(dir, "runs", "big_10.json")));
    }

    [Fact]
    public async Task CorruptIndexJson_QuarantinesBackupAndRebuildsFromValidRunFiles()
    {
        var dir = SubDir("corrupt-index");
        var baseTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        using (var store = new ExecutionHistoryStore(dir))
        {
            store.Record(MakeSyntheticDetail("run_a", startedAt: baseTime));
            store.Record(MakeSyntheticDetail("run_b", startedAt: baseTime.AddSeconds(5)));
            await store.FlushAsync();
        }

        // Corrupt index.json on disk.
        File.WriteAllText(Path.Combine(dir, "index.json"), "{ this is NOT valid json !!!");

        var warnings = new List<string>();
        using var recovered = new ExecutionHistoryStore(dir, onWarning: warnings.Add);

        var backups = Directory.GetFiles(dir, "index.corrupt.*.json");
        Assert.Single(backups);
        Assert.NotEmpty(warnings);
        Assert.Equal(2, recovered.GetSummaries().Count);
        Assert.Equal("run_b", recovered.GetSummaries()[0].RunId);
        Assert.Equal("run_a", recovered.GetSummaries()[1].RunId);
    }

    [Fact]
    public async Task StartupOrphanCleanup_DeletesUnindexedRunFilesAndDropsMissingEntries()
    {
        var dir = SubDir("orphans");
        var baseTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        using (var store = new ExecutionHistoryStore(dir))
        {
            store.Record(MakeSyntheticDetail("keep_me", startedAt: baseTime));
            store.Record(MakeSyntheticDetail("missing_file", startedAt: baseTime.AddSeconds(2)));
            await store.FlushAsync();
        }

        // Plant an orphan run file and delete an indexed run file.
        var orphanPath = Path.Combine(dir, "runs", "orphan_99.json");
        File.WriteAllText(orphanPath, "{}");
        File.Delete(Path.Combine(dir, "runs", "missing_file.json"));

        using var reopened = new ExecutionHistoryStore(dir);
        await reopened.FlushAsync();

        Assert.False(File.Exists(orphanPath));
        Assert.Single(reopened.GetSummaries());
        Assert.Equal("keep_me", reopened.GetSummaries()[0].RunId);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RunIdValidation_RejectsPathTraversalOnGetDeleteAndExport(string badId)
    {
        var dir = SubDir($"bad-id-{Guid.NewGuid():N}");
        using var store = new ExecutionHistoryStore(dir);

        await Assert.ThrowsAsync<ArgumentException>(() => store.GetDetailAsync(badId));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(badId));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExportJsonAsync(badId));
    }

    [Fact]
    public async Task UnwritableDirectory_FailsOpenToInMemoryRingBufferWithoutCrashing()
    {
        // Point store directory at an existing regular file so Directory.CreateDirectory fails deterministically across OS/root.
        var blockingFile = Path.Combine(_tempRoot, "not-a-directory");
        File.WriteAllText(blockingFile, "lock");

        var warnings = new List<string>();
        using var store = new ExecutionHistoryStore(blockingFile, maxRecords: 10, onWarning: warnings.Add);

        Assert.True(store.IsInMemoryFailOpen);
        Assert.NotEmpty(warnings);

        store.Record(MakeSyntheticDetail("mem_1"));
        Assert.Single(store.GetSummaries());

        var detail = await store.GetDetailAsync("mem_1");
        Assert.NotNull(detail);
        Assert.True(await store.DeleteAsync("mem_1"));
        Assert.Empty(store.GetSummaries());
    }

    [Fact]
    public async Task DeleteAndScopedClear_RemoveExpectedRunsAndDiskFiles()
    {
        var dir = SubDir("delete-clear");
        var baseTime = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

        using var store = new ExecutionHistoryStore(dir);
        store.Record(MakeSyntheticDetail("r1", workflowId: "wf-1", startedAt: baseTime));
        store.Record(MakeSyntheticDetail("r2", workflowId: "wf-1", startedAt: baseTime.AddSeconds(1)));
        store.Record(MakeSyntheticDetail("r3", workflowId: "wf-2", startedAt: baseTime.AddSeconds(2)));
        await store.FlushAsync();

        Assert.True(await store.DeleteAsync("r1"));
        Assert.False(File.Exists(Path.Combine(dir, "runs", "r1.json")));
        Assert.Equal(2, store.GetSummaries().Count);

        var clearedWf1 = await store.ClearAsync("wf-1");
        Assert.Equal(1, clearedWf1);
        Assert.Single(store.GetSummaries());
        Assert.Equal("r3", store.GetSummaries()[0].RunId);
        Assert.False(File.Exists(Path.Combine(dir, "runs", "r2.json")));
        Assert.True(File.Exists(Path.Combine(dir, "runs", "r3.json")));
    }

    [Fact]
    public async Task Runner_TraceAndLogsBoundFirst50PlusRollingTail_AndSanitizeLargeValues()
    {
        var dir = SubDir("bounded-loop");
        var gw = new FakeGameGateway();

        // 300 iterations * 2 nodes (core.for + core.log) + core.start = 601 steps > 500 trace cap and > 50 log cap!
        var bigText = new string('Z', 5000);
        var wf = new WorkflowGraph
        {
            Id = "wf-big-loop",
            Name = "Big Loop",
            Variables = new(StringComparer.Ordinal)
            {
                ["big"] = new() { Type = "string", Default = WorkflowValue.FromString(bigText) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "f",
                    Type = "core.for",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(300),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "l",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("step {{ vars.i }}") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "l", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "l", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        using var store = new ExecutionHistoryStore(dir);
        using var runner = new WorkflowRunner(_registry, gw, historyStore: store, maxLogsPerRun: 60);

        await runner.StartAsync(wf);
        // Clearing global logs after completion must not affect persisted run-scoped logs.
        runner.ClearLogs();
        await store.FlushAsync();

        var summary = store.GetSummaries()[0];
        Assert.True(summary.TraceTruncated);
        Assert.True(summary.LogsTruncated);
        Assert.Equal(60, summary.LogCount);

        var detail = await store.GetDetailAsync(summary.RunId);
        Assert.NotNull(detail);
        Assert.Equal(WorkflowRunner.MaxTraceStepsPerRun, detail!.Trace.Count);
        // First 50 preserved chronologically (Seq 1..50), tail ends at the final step (> 600).
        Assert.Equal(1, detail.Trace[0].Seq);
        Assert.Equal(50, detail.Trace[49].Seq);
        Assert.True(detail.Trace[^1].Seq > 600);

        Assert.Equal(60, detail.Logs.Count);
        Assert.True(detail.LogsTruncated);

        // Large 5000-char variable truncated cleanly to <= 4096 + suffix.
        var savedBig = detail.FinalVariables["big"].AsString();
        Assert.EndsWith("… [truncated]", savedBig, StringComparison.Ordinal);
        Assert.True(savedBig.Length < 4200);
    }

    [Fact]
    public async Task Runner_SubWorkflowAndFaults_RecordTraceDepthFailedNodeAndErrorCode()
    {
        var dir = SubDir("subwf-depth");
        var gw = new FakeGameGateway();

        var child = new WorkflowGraph
        {
            Id = "wf-child",
            Name = "Child",
            Nodes =
            [
                new WorkflowNode { Id = "cs", Type = "core.start" },
                new WorkflowNode { Id = "cl", Type = "core.log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("inside child") } }
            ],
            Edges = [new WorkflowEdge { Id = "ce1", FromNode = "cs", FromPort = "exec.out", ToNode = "cl", ToPort = "exec.in" }]
        };

        var parent = new WorkflowGraph
        {
            Id = "wf-parent",
            Name = "Parent",
            Nodes =
            [
                new WorkflowNode { Id = "ps", Type = "core.start" },
                new WorkflowNode { Id = "pcall", Type = "core.subWorkflow", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("wf-child") } },
                new WorkflowNode { Id = "pbad", Type = "core.if", Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("10 / 0") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "pe1", FromNode = "ps", FromPort = "exec.out", ToNode = "pcall", ToPort = "exec.in" },
                new WorkflowEdge { Id = "pe2", FromNode = "pcall", FromPort = "exec.out", ToNode = "pbad", ToPort = "exec.in" }
            ]
        };

        var resolver = new InMemoryWorkflowResolver(parent, child);
        using var store = new ExecutionHistoryStore(dir);
        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: resolver, historyStore: store);

        await runner.StartAsync(parent);
        await store.FlushAsync();

        var summary = store.GetSummaries()[0];
        Assert.Equal(RunStatus.Faulted, summary.Status);
        Assert.Equal("pbad", summary.FailedNodeId);
        Assert.Equal("EXPRESSION_ERROR", summary.ErrorCode);

        var detail = await store.GetDetailAsync(summary.RunId);
        Assert.NotNull(detail);
        Assert.Contains(detail!.Trace, s => s.NodeId == "cl" && s.Depth == 1);
        Assert.Contains(detail.Trace, s => s.NodeId == "pbad" && s.Depth == 0 && s.ErrorCode == "EXPRESSION_ERROR");
    }
}
