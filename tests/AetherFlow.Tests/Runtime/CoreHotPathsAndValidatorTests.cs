using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using Xunit;

namespace AetherFlow.Tests;

public sealed class CoreHotPathsAndValidatorTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aetherflow-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for offline tests.
        }
    }

    [Fact]
    public async Task StartAsync_RunFromHereInsideForLoopBody_TerminatesCleanly()
    {
        var gw = new FakeGameGateway();
        var bodyHits = 0;
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DelegateNodeHandler("test.body", (_, _) =>
        {
            Interlocked.Increment(ref bodyHits);
            return Task.FromResult(NodeResult.Next());
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-b1-loop",
            Name = "B1 Loop Resume",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "loop",
                    Type = "core.for",
                    Config = new()
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(3),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode { Id = "body", Type = "test.body" },
                new WorkflowNode
                {
                    Id = "done",
                    Type = "core.setVariable",
                    Config = new()
                    {
                        ["name"] = WorkflowValue.FromString("finished"),
                        ["expression"] = WorkflowValue.FromString("true")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "loop", FromPort = "exec.body", ToNode = "body", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "body", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "loop", FromPort = "exec.done", ToNode = "done", ToPort = "exec.in" }
            ],
            Variables = new()
            {
                ["i"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["finished"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
            }
        };

        using var runner = new WorkflowRunner(registry, gw, time: new ManualTimeProvider());
        await runner.StartAsync(wf, new RunStartOptions(StartFromNodeId: "body"));

        var snap = runner.LatestSnapshot;
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(4, bodyHits); // initial resumed body + 3 full loop iterations (0, 1, 2)
        Assert.True(snap.Variables["finished"].AsBool());
    }

    [Fact]
    public async Task StartAsync_SubWorkflowCalled100TimesInLoop_ResolvesChildOnce()
    {
        var child = new WorkflowGraph
        {
            Id = "child-once",
            Name = "Child",
            Variables = new()
            {
                ["n"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Direction = "inout" }
            },
            Nodes =
            [
                new WorkflowNode { Id = "cs", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "cinc",
                    Type = "core.setVariable",
                    Config = new()
                    {
                        ["name"] = WorkflowValue.FromString("n"),
                        ["expression"] = WorkflowValue.FromString("vars.n + 1")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "ce1", FromNode = "cs", FromPort = "exec.out", ToNode = "cinc", ToPort = "exec.in" }
            ]
        };

        var parent = new WorkflowGraph
        {
            Id = "parent-100",
            Name = "Parent 100",
            Variables = new()
            {
                ["i"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["total"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "ps", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "ploop",
                    Type = "core.for",
                    Config = new()
                    {
                        ["from"] = WorkflowValue.FromInt(0),
                        ["to"] = WorkflowValue.FromInt(100),
                        ["step"] = WorkflowValue.FromInt(1),
                        ["indexVar"] = WorkflowValue.FromString("i")
                    }
                },
                new WorkflowNode
                {
                    Id = "pcall",
                    Type = "core.subWorkflow",
                    Config = new()
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-once"),
                        ["inputBindings"] = WorkflowValue.FromString("n=vars.total"),
                        ["outputBindings"] = WorkflowValue.FromString("total=n")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "pe1", FromNode = "ps", FromPort = "exec.out", ToNode = "ploop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "pe2", FromNode = "ploop", FromPort = "exec.body", ToNode = "pcall", ToPort = "exec.in" },
                new WorkflowEdge { Id = "pe3", FromNode = "pcall", FromPort = "exec.out", ToNode = "ploop", ToPort = "exec.in" }
            ]
        };

        var resolver = new CountingWorkflowResolver(child);
        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), workflowResolver: resolver, time: new ManualTimeProvider());
        await runner.StartAsync(parent);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(100, runner.LatestSnapshot.Variables["total"].AsInt());
        Assert.Equal(1, resolver.GetCallCount("child-once"));
    }

    [Fact]
    public void WorkflowRepository_CachesReadsAndInvalidatesOnWritesAndExternalEdits()
    {
        var dir = CreateTempDir("repo-cache");
        try
        {
            var time = new ManualTimeProvider();
            var repo = new WorkflowRepository(dir, time);
            var wf = new WorkflowGraph
            {
                Id = "wf-cache",
                Name = "Initial",
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            };
            var saved = repo.Save(wf);

            var first = repo.Get("wf-cache");
            var second = repo.Get("wf-cache");
            Assert.NotNull(first);
            Assert.Same(saved, first);
            Assert.Same(first, second);

            // External file edit with changed length and timestamp is observed immediately.
            var path = Path.Combine(dir, "wf-cache.json");
            var external = wf with { Name = "Externally Modified Workflow Name" };
            File.WriteAllText(path, WorkflowJson.Serialize(external));
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));

            var afterExternal = repo.Get("wf-cache");
            Assert.NotNull(afterExternal);
            Assert.Equal("Externally Modified Workflow Name", afterExternal!.Name);
            Assert.Equal("Externally Modified Workflow Name", repo.ListAll().Single().Name);

            // Save updates cache.
            time.Advance(TimeSpan.FromSeconds(1));
            var resaved = repo.Save(afterExternal with { Name = "Saved Again" });
            Assert.Same(resaved, repo.Get("wf-cache"));

            // RestoreBackup updates cache.
            var backups = repo.ListBackups("wf-cache");
            Assert.NotEmpty(backups);
            var restored = repo.RestoreBackup("wf-cache", backups[0].BackupId);
            Assert.Same(restored, repo.Get("wf-cache"));
            Assert.Equal("Externally Modified Workflow Name", repo.Get("wf-cache")!.Name);

            // Rename removes old key and caches new key.
            var renamed = repo.Rename("wf-cache", "wf-cache-renamed", "Renamed");
            Assert.Null(repo.Get("wf-cache"));
            Assert.Same(renamed, repo.Get("wf-cache-renamed"));

            // Delete removes cache entry.
            Assert.True(repo.Delete("wf-cache-renamed"));
            Assert.Null(repo.Get("wf-cache-renamed"));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task ExecutionHistoryStore_SizeCapPrunesConcurrentlyAndBurstEnqueueDoesNotBlock()
    {
        var dir = CreateTempDir("history-hot");
        try
        {
            using var store = new ExecutionHistoryStore(dir, persistEnabled: true, maxRecords: 500, maxTotalBytes: 16 * 1024);
            var bigText = new string('x', 4000);
            var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            var readerTask = Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    _ = store.QuerySummaries(new ExecutionHistoryQuery(Limit: 50));
                }
            });

            // Enqueue more than the old bounded capacity (256) rapidly without blocking.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 300; i++)
            {
                var runId = $"run-{i:D4}";
                var started = baseTime.AddSeconds(i);
                var payload = i < 12 ? bigText : $"ok-{i}";
                store.Record(new RunHistoryDetail(
                    Summary: new RunSummary(runId, "wf-1", "WF", RunStatus.Completed, payload, 1, started, started.AddMilliseconds(5), 5),
                    Trace: [],
                    Logs: [new RunLogEntry(started, "INFO", "n1", payload, runId)],
                    NodePins: new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal),
                    FinalVariables: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                    CallStack: []));
            }
            store.ApplySettings(persistEnabled: true, maxRecords: 40);
            sw.Stop();

            await readerTask;
            await store.FlushAsync();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Burst enqueue took too long: {sw.Elapsed}");
            var runsDir = Path.Combine(dir, "runs");
            var totalBytes = Directory.EnumerateFiles(runsDir, "*.json").Sum(f => new FileInfo(f).Length);
            Assert.True(totalBytes <= 16 * 1024, $"Expected size-capped history <= 16 KiB, got {totalBytes}");
            Assert.True(store.GetSummaries().Count <= 40);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task PreActionBaselineAndFlattenedAst_EvaluateConsistently()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                TerritoryType = 962,
                Gil = 123_456,
                LeveAllowances = 7,
                AcceptedLeveQuests = 2,
                IsOccupied = true,
                TargetDataId = 1037282,
                PlayerPosition = new Vec3(0, 0, 0),
                ActiveConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NormalConditions" },
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SelectString", "Talk" }
            }
        };

        var baselineVal = PreActionBaseline.Capture(gw.LatestSnapshot).ToWorkflowValue();
        Assert.Equal(WorkflowValueKind.Json, baselineVal.Kind);
        using (var doc = JsonDocument.Parse(baselineVal.StringValue!))
        {
            var root = doc.RootElement;
            Assert.Equal(7, root.GetProperty("leveAllowances").GetInt32());
            Assert.Equal(2, root.GetProperty("acceptedLeves").GetInt32());
            Assert.Equal(123_456, root.GetProperty("gil").GetInt64());
            Assert.Equal(962u, root.GetProperty("territoryId").GetUInt32());
            Assert.True(root.GetProperty("isOccupied").GetBoolean());
            Assert.Equal(1037282u, root.GetProperty("targetDataId").GetUInt32());
            Assert.Equal(["SelectString", "Talk"], root.GetProperty("visibleAddons").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray());
        }

        var eval = new ExpressionEvaluator();
        var outputs = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal)
        {
            ["n1"] = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["a"] = WorkflowValue.FromJson("""{"b":[{"c":"hit"}]}""")
            }
        };
        var ctx = new ExpressionContext(new Dictionary<string, WorkflowValue>(StringComparer.Ordinal), outputs, gw);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("hit", (await eval.EvaluateAsync("$node.n1.json.a.b[0].c", ctx, CancellationToken.None)).AsString());
            Assert.Equal("hit", (await eval.EvaluateAsync("$nodes.n1.a.b[0].c", ctx, CancellationToken.None)).AsString());
            Assert.True((await eval.EvaluateAsync("character.hasCondition('NormalConditions')", ctx, CancellationToken.None)).AsBool());
            Assert.Equal(5.0, (await eval.EvaluateAsync("world.distanceTo(3, 0, 4)", ctx, CancellationToken.None)).AsDouble(), 6);
            Assert.Equal(123_456, (await eval.EvaluateAsync("character.gil()", ctx, CancellationToken.None)).AsInt());
        }
    }

    [Fact]
    public async Task EvaluateExpressionAsync_PausedInForEachAndTriggerRun_ExposesLiveDebugContext()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-live-debug",
            Name = "Live Debug",
            Variables = new()
            {
                ["items"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["alpha","beta"]""") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "fe",
                    Type = "core.forEach",
                    Config = new()
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.items"),
                        ["batchSize"] = WorkflowValue.FromInt(1),
                        ["itemVar"] = WorkflowValue.FromString("item"),
                        ["indexVar"] = WorkflowValue.FromString("index")
                    }
                },
                new WorkflowNode
                {
                    Id = "body",
                    Type = "core.log",
                    Config = new() { ["message"] = WorkflowValue.FromString("item={{ $item }}") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "body", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "body", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" }
            ]
        };

        // Null optional fields are omitted from ExecutionFrameSnapshot JSON.
        var emptyFrameJson = WorkflowJson.Serialize(new ExecutionFrameSnapshot("wf", "WF", "s", 0));
        Assert.DoesNotContain("\"currentItem\"", emptyFrameJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"currentIndex\"", emptyFrameJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"trigger\"", emptyFrameJson, StringComparison.Ordinal);

        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), time: new ManualTimeProvider());
        runner.SetBreakpoints(["body"]);

        var pausedTcs = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "body")
                pausedTcs.TrySetResult(snap);
        };

        var trigCtx = new TriggerFireContext(
            "trigger:hotkey",
            "hk-1",
            WorkflowTriggerKind.Hotkey,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal));

        var runTask = runner.StartAsync(wf, new RunStartOptions(TriggerSource: "trigger:hotkey", TriggerId: "hk-1", TriggerContext: trigCtx));
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var itemRes = await runner.EvaluateExpressionAsync("$item", workflow: wf);
        var idxRes = await runner.EvaluateExpressionAsync("$index", workflow: wf);
        var trigRes = await runner.EvaluateExpressionAsync("$trigger.source", workflow: wf);

        Assert.True(itemRes.Ok);
        Assert.Equal("alpha", itemRes.Value!.Value.AsString());
        Assert.True(idxRes.Ok);
        Assert.Equal(0, idxRes.Value!.Value.AsInt());
        Assert.True(trigRes.Ok);
        Assert.Equal("trigger:hotkey", trigRes.Value!.Value.AsString());

        runner.SetBreakpoints([]);
        runner.Resume();
        await runTask;
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task TestSingleNodeAsync_OnSubWorkflow_FlagsSkippedAndLogsInfo()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-test-sub",
            Name = "Test Sub",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "sub",
                    Type = "core.subWorkflow",
                    Config = new() { ["workflowId"] = WorkflowValue.FromString("target-child") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "sub", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, new FakeGameGateway(), time: new ManualTimeProvider());
        var pin = await runner.TestSingleNodeAsync(wf, "sub");

        Assert.Equal("completed", pin.Status);
        Assert.True(pin.Outputs["subWorkflowSkipped"].AsBool());
        Assert.Equal("target-child", pin.Outputs["targetWorkflowId"].AsString());
        Assert.Contains(runner.RecentLogs, l => l.Level == "INFO" && l.NodeId == "sub" && l.Message.Contains("skipped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WorkflowTriggerEngine_EventsWakeImmediatelyWithoutAdvancingTick()
    {
        var dir = CreateTempDir("trig-wake");
        try
        {
            var time = new ManualTimeProvider();
            var repo = new WorkflowRepository(dir, time);
            repo.Save(new WorkflowGraph
            {
                Id = "wf-wake",
                Name = "Wake WF",
                TriggersEnabled = true,
                Triggers =
                [
                    new WorkflowTrigger { Id = "hk", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Alt+F9", CooldownMs = 500 },
                    new WorkflowTrigger { Id = "ch", Kind = WorkflowTriggerKind.Chat, Enabled = true, ChatPattern = "hello-wake", CooldownMs = 500 }
                ],
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            });

            var gw = new FakeGameGateway();
            using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: time);
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { TriggersArmed = true });
            using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: time, settings: settings, autoStart: true);

            var hkFired = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var chFired = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.TriggerFired += evt =>
            {
                if (evt.TriggerId == "hk" && evt.Outcome == "started") hkFired.TrySetResult(evt);
                if (evt.TriggerId == "ch" && evt.Outcome == "started") chFired.TrySetResult(evt);
            };

            await time.WaitForActiveTimersAsync(1);
            var beforeNow = time.GetUtcNow();

            engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(beforeNow, "wf-wake", "hk", "Ctrl+Alt+F9"));
            await hkFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(beforeNow, time.GetUtcNow());

            await runner.ActiveRunTask!;
            time.Advance(TimeSpan.FromMilliseconds(500));
            await time.WaitForActiveTimersAsync(1);

            var chatNow = time.GetUtcNow();
            engine.EnqueueChatEvent(new ChatTriggerEvent(chatNow, "Say", "Alice", "hello-wake"));
            await chFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(chatNow, time.GetUtcNow());
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task WorkflowTriggerEngine_FastGameStatePoll_Respects50MsDelayAndPrunesDeletedKeys()
    {
        var dir = CreateTempDir("trig-poll");
        try
        {
            var time = new ManualTimeProvider();
            var repo = new WorkflowRepository(dir, time);
            repo.Save(new WorkflowGraph
            {
                Id = "wf-fast",
                Name = "Fast Poll",
                TriggersEnabled = true,
                Triggers =
                [
                    new WorkflowTrigger
                    {
                        Id = "gs",
                        Kind = WorkflowTriggerKind.GameState,
                        Enabled = true,
                        Condition = "world.territoryId == 999",
                        PollIntervalMs = 50,
                        HoldMs = 0,
                        CooldownMs = 500
                    }
                ],
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            });

            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 100 } };
            using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: time);
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { TriggersArmed = true });
            using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: time, settings: settings, autoStart: true);

            var fired = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.TriggerFired += evt =>
            {
                if (evt.TriggerId == "gs" && evt.Outcome == "started") fired.TrySetResult(evt);
            };

            await time.WaitForActiveTimersAsync(1);
            Assert.Equal(1, time.ActiveTimerCount);
            Assert.InRange(time.TimerMutations, 1, 2);
            Assert.Equal(TimeSpan.FromMilliseconds(50), time.GetNextTimerDelay());

            gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 999 };
            time.Advance(TimeSpan.FromMilliseconds(50));
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runner.ActiveRunTask!;

            var countsBeforeDelete = engine.GetInternalStateCountsForTests();
            Assert.True(countsBeforeDelete.RuntimeStates >= 1);
            Assert.True(countsBeforeDelete.LastFiredByWorkflow >= 1);

            repo.Delete("wf-fast");
            engine.RebuildIndex();

            var countsAfterDelete = engine.GetInternalStateCountsForTests();
            Assert.Equal(0, countsAfterDelete.RuntimeStates);
            Assert.Equal(0, countsAfterDelete.LastFiredByWorkflow);
            Assert.Equal(0, countsAfterDelete.LastInvalidWarnAt);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task WorkflowTriggerEngine_StartupAndInTickWake_DoesNotCreateDoomedDelayTimers()
    {
        var dir = CreateTempDir("trig-wake-drain");
        try
        {
            var time = new ManualTimeProvider();
            var repo = new WorkflowRepository(dir, time);
            repo.Save(new WorkflowGraph
            {
                Id = "wf-fast",
                Name = "Fast Poll",
                TriggersEnabled = true,
                Triggers =
                [
                    new WorkflowTrigger
                    {
                        Id = "gs",
                        Kind = WorkflowTriggerKind.GameState,
                        Enabled = true,
                        Condition = "world.territoryId == 999",
                        PollIntervalMs = 50,
                        HoldMs = 0,
                        CooldownMs = 500
                    }
                ],
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            });
            repo.Save(new WorkflowGraph
            {
                Id = "wf-hk",
                Name = "Hotkey Trigger",
                TriggersEnabled = true,
                Triggers =
                [
                    new WorkflowTrigger
                    {
                        Id = "hk",
                        Kind = WorkflowTriggerKind.Hotkey,
                        Enabled = true,
                        Hotkey = "Ctrl+Alt+F10",
                        CooldownMs = 500,
                        ConflictPolicy = TriggerConflictPolicy.Skip
                    }
                ],
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            });
            repo.Save(new WorkflowGraph
            {
                Id = "wf-ch",
                Name = "Chat Trigger",
                TriggersEnabled = true,
                Triggers =
                [
                    new WorkflowTrigger
                    {
                        Id = "ch",
                        Kind = WorkflowTriggerKind.Chat,
                        Enabled = true,
                        ChatPattern = "mid-tick-chat",
                        CooldownMs = 500,
                        ConflictPolicy = TriggerConflictPolicy.Skip
                    }
                ],
                Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
            });

            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 100 } };
            using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: time);
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { TriggersArmed = true });
            using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: time, settings: settings, autoStart: true);

            // Part 1: startup wake signal coalesces into the initial tick with no doomed delay timer.
            await time.WaitForActiveTimersAsync(1);
            for (var i = 0; i < 5; i++)
                await Task.Yield();

            Assert.Equal(1, time.ActiveTimerCount);
            Assert.Equal(TimeSpan.FromMilliseconds(50), time.GetNextTimerDelay());
            Assert.InRange(time.TimerMutations, 1, 2);

            // Part 2: a chat event enqueued mid-tick (after channel drain) wakes the next tick immediately without advancing time.
            var beforeNow = time.GetUtcNow();
            var chFired = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueuedMidTick = false;
            engine.TriggerFired += evt =>
            {
                if (evt.TriggerId == "hk" && !enqueuedMidTick)
                {
                    enqueuedMidTick = true;
                    engine.EnqueueChatEvent(new ChatTriggerEvent(beforeNow, "Say", "Bob", "mid-tick-chat"));
                }
                else if (evt.TriggerId == "ch")
                {
                    chFired.TrySetResult(evt);
                }
            };

            engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(beforeNow, "wf-hk", "hk", "Ctrl+Alt+F10"));
            await chFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(enqueuedMidTick);
            Assert.Equal(beforeNow, time.GetUtcNow());

            if (runner.ActiveRunTask is { } activeRun)
                await activeRun;
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void WorkflowValidator_InvokesCustomINodeValidatorAndFlagsUnsupportedCompletion()
    {
        var registry = new BuiltInNodeRegistry();
        var customHandler = new ValidatingCustomNodeHandler();
        registry.Register(customHandler);

        var wf = new WorkflowGraph
        {
            Id = "wf-validator-hook",
            Name = "Validator Hook",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "test.customValidated" },
                new WorkflowNode
                {
                    Id = "f",
                    Type = "core.for",
                    Completion = new NodeCompletionConfig { Enabled = true, Preset = "custom", Condition = "true" }
                },
                new WorkflowNode
                {
                    Id = "w",
                    Type = "core.while",
                    Completion = new NodeCompletionConfig { Enabled = true, Preset = "custom", Condition = "true" }
                },
                new WorkflowNode
                {
                    Id = "fe",
                    Type = "core.forEach",
                    Completion = new NodeCompletionConfig { Enabled = true, Preset = "custom", Condition = "true" }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(wf, registry);
        Assert.Contains(issues, i => i.NodeId == "c" && i.Code == "CUSTOM_VALIDATOR_HIT" && i.ParamKey == "magic");
        Assert.Contains(issues, i => i.NodeId == "f" && i.Code == "UNSUPPORTED_COMPLETION_CONDITION" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "w" && i.Code == "UNSUPPORTED_COMPLETION_CONDITION" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(issues, i => i.NodeId == "fe" && i.Code == "UNSUPPORTED_COMPLETION_CONDITION" && i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public void WorkflowValidator_RegistryLessAndParameterIssues_PopulateParamKey()
    {
        var child = new WorkflowGraph
        {
            Id = "child-contract",
            Name = "Child Contract",
            Variables = new()
            {
                ["reqIn"] = new() { Type = "string", Direction = "input", Required = true, Default = WorkflowValue.FromString("") }
            },
            Nodes = [new WorkflowNode { Id = "cs", Type = "core.start" }]
        };
        var resolver = new InMemoryWorkflowResolver(child);

        var wf = new WorkflowGraph
        {
            Id = "wf-param-keys",
            Name = "Param Keys",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "n_fe", Type = "core.forEach", Config = new() { ["itemsExpression"] = WorkflowValue.FromString("1 + "), ["batchSize"] = WorkflowValue.FromInt(0), ["maxIterations"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_for", Type = "core.for", Config = new() { ["step"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_while", Type = "core.while", Config = new() { ["maxIterations"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_sw", Type = "core.switch", Config = new() { ["mode"] = WorkflowValue.FromString("bad"), ["caseCount"] = WorkflowValue.FromInt(9) } },
                new WorkflowNode { Id = "n_tr", Type = "core.transform", Config = new() { ["mode"] = WorkflowValue.FromString("setFields"), ["fields"] = WorkflowValue.FromString("not-json") } },
                new WorkflowNode { Id = "n_trm", Type = "core.transform", Config = new() { ["mode"] = WorkflowValue.FromString("bogus") } },
                new WorkflowNode { Id = "n_ret", Type = "core.return", Config = new() { ["returnFields"] = WorkflowValue.FromString("not-json") } },
                new WorkflowNode { Id = "n_dl", Type = "core.delay", Config = new() { ["durationMs"] = WorkflowValue.FromInt(-1) } },
                new WorkflowNode { Id = "n_wu", Type = "core.waitUntil", Config = new() { ["pollIntervalMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_sm", Type = "game.selectMenu", Config = new() { ["addonName"] = WorkflowValue.FromString("BadAddon"), ["textPattern"] = WorkflowValue.FromString("["), ["localePatterns"] = WorkflowValue.FromString("en=["), ["luminaSheetRef"] = WorkflowValue.FromString("bad") } },
                new WorkflowNode { Id = "n_lv", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("bogus") } },
                new WorkflowNode { Id = "n_ct", Type = "game.completeTurnIn", Config = new() { ["action"] = WorkflowValue.FromString("bogus") } },
                new WorkflowNode { Id = "n_ca", Type = "game.closeAddons", Config = new() { ["mode"] = WorkflowValue.FromString("bogus") } },
                new WorkflowNode { Id = "n_sub_badout", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child-contract"), ["outputBindings"] = WorkflowValue.FromString("=bad") } },
                new WorkflowNode { Id = "n_sub_contract", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child-contract"), ["outputBindings"] = WorkflowValue.FromString("x=nonexistent") } },
                new WorkflowNode { Id = "n_sub_missing", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("missing-child"), ["inputBindings"] = WorkflowValue.FromString("{bad") } },
                new WorkflowNode { Id = "n_sub_empty", Type = "core.subWorkflow" },
                new WorkflowNode { Id = "n_sub_inv", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("bad id!") } },
                new WorkflowNode { Id = "n_sub_cyc", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("wf-param-keys") } }
            ]
        };

        // Registry-less ValidateForSave still validates built-in rules with ParamKey set.
        var saveIssues = WorkflowValidator.ValidateForSave(wf, registry: null, resolver: resolver);
        Assert.Contains(saveIssues, i => i.NodeId == "n_fe" && i.Code == "INVALID_EXPRESSION" && i.ParamKey == "itemsExpression");
        Assert.Contains(saveIssues, i => i.NodeId == "n_for" && i.Code == "INVALID_FOR_STEP" && i.ParamKey == "step");
        Assert.Contains(saveIssues, i => i.NodeId == "n_sub_badout" && i.Code == "INVALID_OUTPUT_BINDINGS" && i.ParamKey == "outputBindings");

        // Full ValidateForRun populates ParamKey on every parameter-level issue code.
        var paramCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            "INVALID_EXPRESSION", "INVALID_TEMPLATE", "INVALID_FOR_STEP", "INVALID_MAX_ITERATIONS",
            "INVALID_BATCH_SIZE", "INVALID_SWITCH_MODE", "INVALID_SWITCH_CASES", "INVALID_TRANSFORM_MODE",
            "INVALID_TRANSFORM_CONFIG", "INVALID_RETURN_CONFIG", "INVALID_DELAY", "INVALID_POLL_INTERVAL",
            "INVALID_MENU_ADDON", "INVALID_REGEX", "INVALID_LOCALE_PATTERN", "INVALID_LUMINA_SHEET_REF",
            "DEPRECATED_LEVE_ACTION_MODE", "INVALID_LEVE_ACTION_MODE", "INVALID_JOURNAL_ACTION", "INVALID_CLOSE_MODE",
            "INVALID_INPUT_BINDINGS", "INVALID_OUTPUT_BINDINGS", "MISSING_SUBWORKFLOW_ID", "INVALID_SUBWORKFLOW_ID",
            "SUBWORKFLOW_CYCLE", "MISSING_SUBWORKFLOW", "MISSING_REQUIRED_SUBWORKFLOW_INPUT", "UNDECLARED_SUBWORKFLOW_OUTPUT"
        };

        var runIssues = WorkflowValidator.ValidateForRun(wf, _registry, resolver);
        var matchedParamIssues = runIssues.Where(i => paramCodes.Contains(i.Code)).ToList();
        Assert.NotEmpty(matchedParamIssues);
        Assert.All(matchedParamIssues, i => Assert.False(string.IsNullOrWhiteSpace(i.ParamKey), $"Issue {i.Code} on {i.NodeId} lacked ParamKey."));
        Assert.Contains(runIssues, i => i.NodeId == "n_sub_contract" && i.Code == "MISSING_REQUIRED_SUBWORKFLOW_INPUT" && i.ParamKey == "inputBindings");
        Assert.Contains(runIssues, i => i.NodeId == "n_sub_contract" && i.Code == "UNDECLARED_SUBWORKFLOW_OUTPUT" && i.ParamKey == "outputBindings");
        Assert.Contains(runIssues, i => i.NodeId == "n_sub_badout" && i.Code == "INVALID_OUTPUT_BINDINGS" && i.ParamKey == "outputBindings");
    }

    [Fact]
    public async Task ExpressionEvaluator_BinaryComparisons_MatchExpressionDataHelpers()
    {
        var eval = new ExpressionEvaluator();
        var values = new[]
        {
            WorkflowValue.Null,
            WorkflowValue.FromBool(false),
            WorkflowValue.FromBool(true),
            WorkflowValue.FromInt(5),
            WorkflowValue.FromDouble(5.0),
            WorkflowValue.FromDouble(double.NaN),
            WorkflowValue.FromString("abc"),
            WorkflowValue.FromString("def"),
            WorkflowValue.FromJson("""{"a":1}""")
        };
        var gw = new FakeGameGateway();

        foreach (var l in values)
        {
            foreach (var r in values)
            {
                var ctx = new ExpressionContext(
                    new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["l"] = l, ["r"] = r },
                    new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
                    gw);

                var expectedEq = ExpressionDataHelpers.ValuesEqual(l, r);
                Assert.Equal(expectedEq, (await eval.EvaluateAsync("vars.l == vars.r", ctx, CancellationToken.None)).AsBool());
                Assert.Equal(!expectedEq, (await eval.EvaluateAsync("vars.l != vars.r", ctx, CancellationToken.None)).AsBool());

                var canCmp = ExpressionDataHelpers.TryCompare(l, r, out var cmp);
                Assert.Equal(canCmp && cmp < 0, (await eval.EvaluateAsync("vars.l < vars.r", ctx, CancellationToken.None)).AsBool());
                Assert.Equal(canCmp && cmp <= 0, (await eval.EvaluateAsync("vars.l <= vars.r", ctx, CancellationToken.None)).AsBool());
                Assert.Equal(canCmp && cmp > 0, (await eval.EvaluateAsync("vars.l > vars.r", ctx, CancellationToken.None)).AsBool());
                Assert.Equal(canCmp && cmp >= 0, (await eval.EvaluateAsync("vars.l >= vars.r", ctx, CancellationToken.None)).AsBool());
            }
        }
    }

    private sealed class CountingWorkflowResolver(params WorkflowGraph[] graphs) : IWorkflowResolver
    {
        private readonly Dictionary<string, WorkflowGraph> _map = graphs.ToDictionary(static g => g.Id, StringComparer.Ordinal);
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public WorkflowGraph? Get(string id)
        {
            lock (_counts)
                _counts[id] = _counts.TryGetValue(id, out var n) ? n + 1 : 1;
            return _map.TryGetValue(id, out var g) ? g : null;
        }

        public int GetCallCount(string id)
        {
            lock (_counts)
                return _counts.TryGetValue(id, out var n) ? n : 0;
        }
    }

    private sealed class ValidatingCustomNodeHandler : INodeHandler, INodeValidator
    {
        public string TypeId => "test.customValidated";

        public NodeDefinition Definition { get; } = new(
            TypeId: "test.customValidated",
            DisplayName: "Custom Validated",
            Category: "Test",
            Description: "Test handler implementing INodeValidator",
            AccentColor: "#10b981",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs: [new PortDefinition("exec.out", "Out")],
            Parameters: [new ParameterDefinition("magic", "Magic", ParameterFieldType.String, WorkflowValue.FromString(""))]);

        public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
            => Task.FromResult(NodeResult.Next());

        public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Warning,
                "CUSTOM_VALIDATOR_HIT",
                $"Custom validator checked '{node.Id}'.",
                NodeId: node.Id,
                ParamKey: "magic"));
        }
    }
}
