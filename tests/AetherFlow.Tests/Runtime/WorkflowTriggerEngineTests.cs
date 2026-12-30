using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowTriggerEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-trig-tests-{Guid.NewGuid():N}");
    private readonly BuiltInNodeRegistry _registry = new();

    public WorkflowTriggerEngineTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static WorkflowGraph MakeSimpleWorkflow(
        string id,
        bool triggersEnabled,
        List<WorkflowTrigger>? triggers,
        string logMsg = "triggered src={{ $trigger.source }} id={{ $trigger.triggerId }}")
        => new()
        {
            Id = id,
            Name = $"Workflow {id}",
            TriggersEnabled = triggersEnabled,
            Triggers = triggers,
            Variables = new(StringComparer.Ordinal)
            {
                ["capturedSource"] = new() { Type = "string", Default = WorkflowValue.FromString("") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "v1",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("capturedSource"),
                        ["expression"] = WorkflowValue.FromString("$trigger.source")
                    }
                },
                new WorkflowNode
                {
                    Id = "l",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString(logMsg) }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "v1", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "v1", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }
            ]
        };

    private static async Task WaitUntilRunCompletesAsync(WorkflowRunner runner)
    {
        var task = runner.ActiveRunTask;
        if (task is not null)
            await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GameStateTrigger_SeedsOnStartup_DebouncesHoldMs_RespectsCooldown_AndWritesRunSummary()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-gs"));
        var history = new ExecutionHistoryStore(Path.Combine(_tempDir, "hist-gs"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 }
        };

        var wf = MakeSimpleWorkflow("wf-zone", true,
        [
            new WorkflowTrigger
            {
                Id = "on_zone",
                Kind = WorkflowTriggerKind.GameState,
                Condition = "world.territoryId == 962",
                PollIntervalMs = 100,
                HoldMs = 300,
                CooldownMs = 2_000
            }
        ]);
        repo.Save(wf);

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock, historyStore: history);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);

        var fired = new List<TriggerFiredEvent>();
        engine.TriggerFired += fired.Add;

        engine.SetArmed(true);

        // Tick 1: condition is ALREADY true at arm time -> seeded, must NOT fire!
        await engine.TickOnceAsync();
        Assert.Empty(fired);

        // Drop false, advance past poll interval
        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 129 };
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();
        Assert.Empty(fired);

        // Rising edge true -> starts HoldMs timer (300ms), must NOT fire yet at +150ms
        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 962 };
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();
        Assert.Empty(fired);

        clock.Advance(TimeSpan.FromMilliseconds(150));
        await engine.TickOnceAsync();
        Assert.Empty(fired);

        // Advance another 200ms (total held 350ms >= 300ms) -> FIRES!
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();
        Assert.Single(fired);
        Assert.Equal("started", fired[0].Outcome);

        await WaitUntilRunCompletesAsync(runner);
        await history.FlushAsync();

        // Verify $trigger.* and RunSummary.TriggerSource / TriggerId populated!
        Assert.Equal("trigger:gamestate", runner.LatestSnapshot.Variables["capturedSource"].AsString());
        Assert.True(runner.LatestSnapshot.NodePins["s"].Outputs.ContainsKey("trigger"));
        var summary = history.GetSummaries()[0];
        Assert.Equal("trigger:gamestate", summary.TriggerSource);
        Assert.Equal("on_zone", summary.TriggerId);

        // Drop false and re-enter within CooldownMs (2000ms) -> blocked by cooldown!
        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 129 };
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();

        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 962 };
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();
        clock.Advance(TimeSpan.FromMilliseconds(350));
        await engine.TickOnceAsync();
        Assert.Single(fired); // Still 1 because cooldown not elapsed!

        // Drop false, advance past CooldownMs, rise & hold -> fires a 2nd time!
        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 129 };
        clock.Advance(TimeSpan.FromMilliseconds(2_000));
        await engine.TickOnceAsync();

        gw.LatestSnapshot = gw.LatestSnapshot with { TerritoryType = 962 };
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await engine.TickOnceAsync();
        clock.Advance(TimeSpan.FromMilliseconds(350));
        await engine.TickOnceAsync();
        Assert.Equal(2, fired.Count);
        await WaitUntilRunCompletesAsync(runner);
        history.Dispose();
    }

    [Fact]
    public async Task GameStateTrigger_WatchedItemsUseZeroGatewayDispatch_UnwatchedClampsPollTo1000Ms()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-watch"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new CountingFakeGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                WatchedItems = [new WatchedItemSnapshot(36116, "Tsai", 0, 1, 1, true, false)]
            }
        };
        gw.SetItemCount(99999, false, 0);

        // Watched item trigger: PollIntervalMs=100, HoldMs=0 -> zero gateway dispatches!
        repo.Save(MakeSimpleWorkflow("wf-watched", true,
        [
            new WorkflowTrigger
            {
                Id = "t_watched",
                Kind = WorkflowTriggerKind.GameState,
                Condition = "inventory.count(36116, true) >= 3",
                PollIntervalMs = 100,
                HoldMs = 0
            }
        ]));

        // Unwatched item trigger: PollIntervalMs=100 must be clamped >= 1000ms!
        repo.Save(MakeSimpleWorkflow("wf-unwatched", true,
        [
            new WorkflowTrigger
            {
                Id = "t_unwatched",
                Kind = WorkflowTriggerKind.GameState,
                Condition = "inventory.count(99999, false) >= 5",
                PollIntervalMs = 100,
                HoldMs = 0
            }
        ]));

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);
        engine.SetArmed(true);

        // Seed tick
        await engine.TickOnceAsync();
        var callsAfterSeed = gw.ItemCountCalls;
        Assert.Equal(1, callsAfterSeed); // Only unwatched 99999 queried during seed; watched 36116 did 0 dispatches!

        // Advance 250ms and 500ms: unwatched trigger MUST NOT dispatch again before 1000ms!
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await engine.TickOnceAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await engine.TickOnceAsync();
        Assert.Equal(1, gw.ItemCountCalls);

        // Update watched item count to 3 -> watched trigger fires with ZERO gateway dispatch!
        gw.LatestSnapshot = gw.LatestSnapshot with
        {
            WatchedItems = [new WatchedItemSnapshot(36116, "Tsai", 0, 3, 3, true, false)]
        };
        clock.Advance(TimeSpan.FromMilliseconds(150));
        await engine.TickOnceAsync();
        Assert.Equal(1, gw.ItemCountCalls);
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-watched", runner.LatestSnapshot.WorkflowId);
    }

    [Fact]
    public async Task IntervalChatAndHotkeyTriggers_EvaluateFilterAndPopulateTriggerPayload()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-kinds"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsOccupied = true } };

        repo.Save(MakeSimpleWorkflow("wf-int", true,
        [
            new WorkflowTrigger
            {
                Id = "t_int",
                Kind = WorkflowTriggerKind.Interval,
                IntervalMs = 2_000,
                OnlyWhenIdle = true,
                CooldownMs = 500
            }
        ]));
        repo.Save(MakeSimpleWorkflow("wf-chat", true,
        [
            new WorkflowTrigger
            {
                Id = "t_chat",
                Kind = WorkflowTriggerKind.Chat,
                ChatTypes = ["Echo"],
                SenderFilter = "Alpha",
                ChatPattern = "craft\\s+ready",
                CooldownMs = 500
            }
        ]));
        repo.Save(MakeSimpleWorkflow("wf-hk", true,
        [
            new WorkflowTrigger
            {
                Id = "t_hk",
                Kind = WorkflowTriggerKind.Hotkey,
                Hotkey = "Ctrl+Alt+1",
                CooldownMs = 500
            }
        ]));

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);
        engine.SetArmed(true);

        Assert.True(engine.HasActiveChatTriggers);
        Assert.Single(engine.GetActiveHotkeys());
        Assert.Equal("Ctrl+Alt+1", engine.GetActiveHotkeys()[0].Chord.Normalized);

        // Seed tick
        await engine.TickOnceAsync();

        // Interval blocked while IsOccupied == true
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.TickOnceAsync();
        Assert.Equal(RunStatus.Idle, runner.LatestSnapshot.Status);

        // Once idle -> interval fires!
        gw.LatestSnapshot = gw.LatestSnapshot with { IsOccupied = false };
        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-int", runner.LatestSnapshot.WorkflowId);
        Assert.Equal("trigger:interval", runner.LatestSnapshot.Variables["capturedSource"].AsString());

        // Chat trigger: non-matching type ignored, matching type+sender+regex fires!
        engine.EnqueueChatEvent(new ChatTriggerEvent(clock.GetUtcNow(), "Say", "Alpha", "craft ready"));
        await engine.TickOnceAsync();
        Assert.Equal("wf-int", runner.LatestSnapshot.WorkflowId);

        engine.EnqueueChatEvent(new ChatTriggerEvent(clock.GetUtcNow(), "Echo", "Alpha", "craft   ready!"));
        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-chat", runner.LatestSnapshot.WorkflowId);
        Assert.Equal("trigger:chat", runner.LatestSnapshot.Variables["capturedSource"].AsString());

        // Hotkey trigger fires cleanly!
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-hk", "t_hk", "Ctrl+Alt+1"));
        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-hk", runner.LatestSnapshot.WorkflowId);
        Assert.Equal("trigger:hotkey", runner.LatestSnapshot.Variables["capturedSource"].AsString());
    }

    [Fact]
    public async Task ConflictPolicies_SkipQueueOnePreemptAndDisarm_BehaveDeterministically()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-conflict"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore();

        var longWf = new WorkflowGraph
        {
            Id = "wf-long",
            Name = "Long",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "d", Type = "core.delay", Config = new(StringComparer.Ordinal) { ["durationMs"] = WorkflowValue.FromInt(60_000) } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
        };
        repo.Save(longWf);

        repo.Save(MakeSimpleWorkflow("wf-skip", true, [new WorkflowTrigger { Id = "t_skip", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F5", ConflictPolicy = TriggerConflictPolicy.Skip }]));
        repo.Save(MakeSimpleWorkflow("wf-queue", true, [new WorkflowTrigger { Id = "t_queue", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F6", ConflictPolicy = TriggerConflictPolicy.QueueOne }]));
        repo.Save(MakeSimpleWorkflow("wf-preempt", true, [new WorkflowTrigger { Id = "t_preempt", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F7", ConflictPolicy = TriggerConflictPolicy.Preempt }]));

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, settings: settings, autoStart: false);

        var events = new List<TriggerFiredEvent>();
        engine.TriggerFired += events.Add;

        engine.SetArmed(true);
        await engine.TickOnceAsync();

        // Start a long-running workflow paused so runner is busy.
        _ = runner.StartAsync(longWf, startPaused: true);

        // 1. Skip -> ignored while busy
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-skip", "t_skip", "F5"));
        await engine.TickOnceAsync();
        Assert.Contains(events, e => e.TriggerId == "t_skip" && e.Outcome == "skipped");

        // 2. QueueOne -> queued while busy, deduplicated on 2nd press, runs once active stops
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-queue", "t_queue", "F6"));
        await engine.TickOnceAsync();
        Assert.Equal(1, engine.GetStatusSnapshot().QueuedCount);

        runner.Stop("done");
        await WaitUntilRunCompletesAsync(runner);

        clock.Advance(TimeSpan.FromSeconds(1));
        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-queue", runner.LatestSnapshot.WorkflowId);
        Assert.Equal(0, engine.GetStatusSnapshot().QueuedCount);

        // 3. Preempt -> stops active workflow and immediately starts wf-preempt
        _ = runner.StartAsync(longWf, startPaused: true);
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-preempt", "t_preempt", "F7"));
        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);
        Assert.Equal("wf-preempt", runner.LatestSnapshot.WorkflowId);
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);

        // 4. Emergency Stop auto-disarm clears armed state & settings
        engine.Disarm("Emergency Stop hotkey triggered");
        Assert.False(engine.IsArmed);
        Assert.False(settings.GetSettings().TriggersArmed);
        Assert.Empty(engine.GetActiveHotkeys());
    }

    [Fact]
    public async Task InvalidWorkflow_RateLimitsWarning_AndValidatorRejectsBadTriggersAndReservedHotkey()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-invalid"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };

        // Workflow with a missing/Ghost node passes ValidateForSave (saveable) but fails ValidateForRun!
        var broken = new WorkflowGraph
        {
            Id = "wf-broken",
            Name = "Broken",
            TriggersEnabled = true,
            Triggers = [new WorkflowTrigger { Id = "t1", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "F8", CooldownMs = 500 }],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "g", Type = "ext.missingPack.doThing" }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "g", ToPort = "exec.in" }]
        };
        repo.Save(broken);

        var warns = new List<string>();
        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, onLog: (lvl, m) => { if (lvl == "WARN") warns.Add(m); }, autoStart: false);
        engine.SetArmed(true);
        await engine.TickOnceAsync();

        // Fire twice within 2 seconds -> warning must be rate-limited to 1!
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-broken", "t1", "F8"));
        await engine.TickOnceAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-broken", "t1", "F8"));
        await engine.TickOnceAsync();
        Assert.Single(warns);

        // Validator checks reserved hotkey, missing modifier, bad regex, bad interval, bad cooldown, bad condition
        var badTriggersWf = new WorkflowGraph
        {
            Id = "wf-bad-trig",
            Name = "Bad Triggers",
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
            Edges = [],
            Triggers =
            [
                new WorkflowTrigger { Id = "t_res", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "Ctrl+Shift+Backspace" },
                new WorkflowTrigger { Id = "t_nomod", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "A" },
                new WorkflowTrigger { Id = "t_regex", Kind = WorkflowTriggerKind.Chat, ChatPattern = "[unclosed" },
                new WorkflowTrigger { Id = "t_int", Kind = WorkflowTriggerKind.Interval, IntervalMs = 200 },
                new WorkflowTrigger { Id = "t_cd", Kind = WorkflowTriggerKind.GameState, Condition = "((bad", CooldownMs = 100 }
            ]
        };

        var issues = WorkflowValidator.ValidateForRun(badTriggersWf, _registry);
        Assert.Contains(issues, i => i.Code == "RESERVED_HOTKEY");
        Assert.Contains(issues, i => i.Code == "INVALID_TRIGGER_HOTKEY");
        Assert.Contains(issues, i => i.Code == "INVALID_TRIGGER_REGEX");
        Assert.Contains(issues, i => i.Code == "INVALID_TRIGGER_INTERVAL");
        Assert.Contains(issues, i => i.Code == "INVALID_TRIGGER_COOLDOWN");
        Assert.Contains(issues, i => i.Code == "INVALID_TRIGGER_CONDITION");

        // Legacy schema v1 workflow JSON without triggers deserializes seamlessly
        var legacy = WorkflowJson.Deserialize<WorkflowGraph>("""{"schemaVersion":1,"id":"legacy","name":"Legacy","nodes":[{"id":"s","type":"core.start"}],"edges":[]}""");
        Assert.NotNull(legacy);
        Assert.False(legacy!.TriggersEnabled);
        Assert.Null(legacy.Triggers);
    }

    [Fact]
    public async Task GameStateTrigger_WithTernaryGatewayDispatch_ClampsPollIntervalToOneSecond()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-tern"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new CountingFakeGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 }
        };
        gw.SetItemCount(36116, hq: false, count: 0);

        repo.Save(MakeSimpleWorkflow("wf-tern-dispatch", true,
        [
            new WorkflowTrigger
            {
                Id = "t_tern",
                Kind = WorkflowTriggerKind.GameState,
                Condition = "character.isLoggedIn ? inventory.count(36116) > 0 : false",
                PollIntervalMs = 50,
                HoldMs = 0,
                CooldownMs = 500
            }
        ]));

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);
        engine.SetArmed(true);

        await engine.TickOnceAsync();
        Assert.Equal(1, gw.ItemCountCalls);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await engine.TickOnceAsync();
        Assert.Equal(1, gw.ItemCountCalls); // Clamped to >= 1000ms

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await engine.TickOnceAsync();
        Assert.Equal(2, gw.ItemCountCalls);
    }

    [Fact]
    public async Task BurstRepositorySavesAndDeletes_AlwaysConvergeTriggerIndexToLatestState()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-burst"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway();

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);
        engine.SetArmed(true);

        for (var i = 0; i < 20; i++)
        {
            var id = $"wf-burst-{i}";
            repo.Save(MakeSimpleWorkflow(id, true,
            [
                new WorkflowTrigger { Id = $"hk_{i}", Kind = WorkflowTriggerKind.Hotkey, Hotkey = "Ctrl+Alt+F9" }
            ]));
            if (i > 0)
                repo.Delete($"wf-burst-{i - 1}");
        }

        // Wait for coalesced background rebuilds to converge on the single surviving workflow.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var snap = engine.GetStatusSnapshot();
            var hotkeys = engine.GetActiveHotkeys();
            if (snap.ArmedWorkflowCount == 1 &&
                hotkeys.Length == 1 &&
                hotkeys[0].WorkflowId == "wf-burst-19")
            {
                break;
            }
            await Task.Delay(10);
        }

        var finalSnap = engine.GetStatusSnapshot();
        var finalHotkeys = engine.GetActiveHotkeys();
        Assert.Equal(1, finalSnap.ArmedWorkflowCount);
        Assert.Single(finalHotkeys);
        Assert.Equal("wf-burst-19", finalHotkeys[0].WorkflowId);
    }

    [Fact]
    public async Task HotkeyEnqueuedImmediatelyAfterArming_IsNotDroppedByInitialReseedTick()
    {
        var repo = new WorkflowRepository(Path.Combine(_tempDir, "wf-post-arm-hk"));
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, Gil = 1000 } };

        repo.Save(MakeSimpleWorkflow("wf-gs-true", true,
        [
            new WorkflowTrigger
            {
                Id = "t_gs",
                Kind = WorkflowTriggerKind.GameState,
                Condition = "character.gil >= 500",
                PollIntervalMs = 50,
                HoldMs = 0,
                CooldownMs = 500
            }
        ]));
        repo.Save(MakeSimpleWorkflow("wf-hk-fast", true,
        [
            new WorkflowTrigger
            {
                Id = "t_hk",
                Kind = WorkflowTriggerKind.Hotkey,
                Hotkey = "Ctrl+Alt+2",
                CooldownMs = 500
            }
        ]));

        using var runner = new WorkflowRunner(_registry, gw, workflowResolver: repo, time: clock);
        using var engine = new WorkflowTriggerEngine(runner, repo, _registry, gw, time: clock, autoStart: false);

        var fired = new List<TriggerFiredEvent>();
        engine.TriggerFired += fired.Add;

        engine.RebuildIndex();
        engine.SetArmed(true);
        engine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(clock.GetUtcNow(), "wf-hk-fast", "t_hk", "Ctrl+Alt+2"));

        await engine.TickOnceAsync();
        await WaitUntilRunCompletesAsync(runner);

        Assert.Contains(fired, static e => e.WorkflowId == "wf-hk-fast" && e.Outcome == "started");
        Assert.DoesNotContain(fired, static e => e.WorkflowId == "wf-gs-true");
        Assert.Equal("wf-hk-fast", runner.LatestSnapshot.WorkflowId);
        Assert.Equal("trigger:hotkey", runner.LatestSnapshot.Variables["capturedSource"].AsString());
    }

    private sealed class CountingFakeGateway : IGameGateway
    {
        private readonly FakeGameGateway _inner = new();
        public int ItemCountCalls { get; private set; }
        public GameStateSnapshot LatestSnapshot { get => _inner.LatestSnapshot; set => _inner.LatestSnapshot = value; }
        public void SetItemCount(uint id, bool hq, int count) => _inner.SetItemCount(id, hq, count);

        public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        {
            ItemCountCalls++;
            return _inner.GetItemCountAsync(itemId, hqOnly, ct);
        }

        public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct) => _inner.TryInteractNpcAsync(dataId, maxDistance, ct);
        public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct) => _inner.IsAddonReadyAsync(addonName, ct);
        public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct) => _inner.AdvanceTalkAsync(skipIfAlreadyClosed, ct);
        public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct) => _inner.SelectMenuAsync(addonName, textPattern, fallbackIndex, ct);
        public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct) => _inner.SelectYesNoAsync(accept, promptContains, skipIfAlreadyClosed, ct);
        public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct) => _inner.LeveActionAsync(mode, leveId, titleContains, ct);
        public Task<bool> JournalActionAsync(string action, CancellationToken ct) => _inner.JournalActionAsync(action, ct);
        public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct) => _inner.HandOverItemAsync(itemId, hqOnly, quantity, ct);
        public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct) => _inner.CloseAddonsAsync(addonNames, ct);
        public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct) => _inner.CaptureTargetNpcAsync(ct);
        public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct) => _inner.CaptureOpenAddonsAsync(ct);
        public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct) => _inner.CaptureOpenMenuAsync(ct);
        public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct) => _inner.CaptureOpenLevesAsync(ct);
        public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct) => _inner.CaptureInventoryItemsAsync(ct);
        public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds) => _inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);
        public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct) => _inner.SearchItemsAsync(query, limit, ct);
    }
}
