using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class SafetyAndTriggersE2ETests
{
    private sealed class SteppingTimestampTimeProvider(double stepMs) : TimeProvider
    {
        private long _ticks;
        private readonly long _stepTicks = TimeSpan.FromMilliseconds(stepMs).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, _stepTicks);

        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class StubTriggerEngine : ITriggerEngine
    {
        public event Action<TriggerStatusSnapshot>? StateChanged;
        public event Action<TriggerFiredEvent>? TriggerFired;
        public bool IsArmed { get; set; } = true;
        public bool HasActiveChatTriggers => false;
        public ManualResetEventSlim EnteredComplete { get; } = new(false);
        public ManualResetEventSlim ReleaseComplete { get; } = new(false);
        public long LastToken { get; private set; }
        public long NextToken { get; set; } = 42;

        public TriggerStatusSnapshot GetStatusSnapshot() => new(IsArmed, null, 0, 0, 0, []);
        public ActiveHotkeyBinding[] GetActiveHotkeys() => [];
        public TriggerStatusSnapshot SetArmed(bool armed, string? reason = null)
        {
            IsArmed = armed;
            var snap = GetStatusSnapshot();
            StateChanged?.Invoke(snap);
            return snap;
        }
        public void Disarm(string reason) => SetArmed(false, reason);
        public long RequestDisarmImmediate()
        {
            IsArmed = false;
            return NextToken;
        }
        public void CompleteDisarm(string reason, long disarmToken)
        {
            LastToken = disarmToken;
            EnteredComplete.Set();
            ReleaseComplete.Wait(TimeSpan.FromSeconds(5));
            _ = TriggerFired;
        }
        public TriggerStatusSnapshot SetWorkflowEnabled(string workflowId, bool enabled) => GetStatusSnapshot();
        public int RebuildCalls { get; private set; }
        public void RebuildIndex() => RebuildCalls++;
        public void EnqueueChatEvent(ChatTriggerEvent evt) { }
        public void EnqueueHotkeyEvent(HotkeyTriggerEvent evt) { }
    }

    private static WorkflowGraph BuildDelayWorkflow(string id, int delayMs = 60_000) => new()
    {
        Id = id,
        Name = id,
        Nodes =
        [
            new() { Id = "s", Type = "core.start", Label = "Start" },
            new() { Id = "d", Type = "core.delay", Label = "Delay", Config = new(StringComparer.Ordinal) { ["durationMs"] = WorkflowValue.FromInt(delayMs) } }
        ],
        Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
    };

    // E2E-D3-T1-01 (#75)
    [Fact]
    public async Task E2E_D3_T1_01_EmergencyStopAndGmChatPolicyMatrix_RespectsDisarmSettings()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        // 1. DisarmTriggersOnEmergencyStop = true -> run.stop aborts and disarms.
        harness.Settings.UpdateSettings(new PluginSettingsUpdate { DisarmTriggersOnEmergencyStop = true });
        harness.TriggerEngine.SetArmed(true);
        var r1 = harness.Runner.StartAsync(BuildDelayWorkflow("d3-stop-1"), new RunStartOptions());
        await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Running);
        var stop1 = await client.RpcAsync("run.stop");
        Assert.True(stop1.GetProperty("ok").GetBoolean());
        await r1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(harness.TriggerEngine.IsArmed);

        // 2. DisarmTriggersOnEmergencyStop = false -> run.stop aborts while triggers stay armed.
        harness.Settings.UpdateSettings(new PluginSettingsUpdate { DisarmTriggersOnEmergencyStop = false });
        harness.TriggerEngine.SetArmed(true);
        var r2 = harness.Runner.StartAsync(BuildDelayWorkflow("d3-stop-2"), new RunStartOptions());
        await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Running);
        await client.RpcAsync("run.stop");
        await r2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(harness.TriggerEngine.IsArmed);

        // 3. GM-chat ForceDisarmTriggers = true overrides DisarmTriggersOnEmergencyStop = false.
        var policy = new SafetyPolicy();
        var options = new SafetyPolicyOptions(PauseOnGmChat: true);
        _ = policy.Evaluate(RunStatus.Running, harness.Gateway.LatestSnapshot, false, options, "run-gm", new SafetySignals(GmChatSeq: 0));
        var action = policy.Evaluate(RunStatus.Running, harness.Gateway.LatestSnapshot, false, options, "run-gm", new SafetySignals(GmChatSeq: 1));
        Assert.Equal(SafetyActionKind.Stop, action.Kind);
        Assert.True(action.ForceDisarmTriggers);

        var r3 = harness.Runner.StartAsync(BuildDelayWorkflow("d3-stop-3"), new RunStartOptions());
        await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Running);
        var res = harness.EmergencyStop.Trigger(action.Reason ?? "GM chat", forceDisarmTriggers: action.ForceDisarmTriggers);
        Assert.True(res.WasRunning);
        Assert.True(res.DisarmedTriggers);
        await r3.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(harness.TriggerEngine.IsArmed);
    }

    // E2E-D3-T1-02 (#99)
    [Fact]
    public async Task E2E_D3_T1_02_TriggerEngineInstantHotkeyWakeup_AndDynamic50MsPoll()
    {
        // (a) Instant hotkey wakeup without advancing ManualTimeProvider.
        await using (var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false, AutoStartTriggerEngine: true)))
        {
            var hotkeyWf = new WorkflowGraph
            {
                Id = "d3-hotkey-wf",
                Name = "Hotkey WF",
                TriggersEnabled = true,
                Triggers =
                [
                    new() { Id = "tr_hk", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Alt+K", ConflictPolicy = TriggerConflictPolicy.Skip }
                ],
                Nodes =
                [
                    new() { Id = "s", Type = "core.start", Label = "Start" },
                    new() { Id = "l", Type = "core.log", Label = "Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("hk-fired") } }
                ],
                Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
            };
            harness.Repository.Save(hotkeyWf);
            harness.TriggerEngine.RebuildIndex();
            harness.TriggerEngine.SetArmed(true);
            await harness.WaitForBackgroundTimersReadyAsync();

            var firedTcs = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.TriggerEngine.TriggerFired += evt => firedTcs.TrySetResult(evt);
            harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "d3-hotkey-wf", "tr_hk", "Ctrl+Alt+K"));

            var fired = await firedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("d3-hotkey-wf", fired.WorkflowId);
            Assert.Equal(WorkflowTriggerKind.Hotkey, fired.Kind);
        }

        // (b) Dynamic 50ms poll interval on lock-free expression.
        await using (var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false, AutoStartTriggerEngine: false)))
        {
            harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { Gil = 100 };
            var pollWf = new WorkflowGraph
            {
                Id = "d3-poll50",
                Name = "Poll 50",
                TriggersEnabled = true,
                Triggers =
                [
                    new() { Id = "tr_gs", Kind = WorkflowTriggerKind.GameState, Enabled = true, Condition = "character.gil >= 500", PollIntervalMs = 50, HoldMs = 0, CooldownMs = 500 }
                ],
                Nodes =
                [
                    new() { Id = "s", Type = "core.start", Label = "Start" },
                    new() { Id = "l", Type = "core.log", Label = "Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("gil-hit") } }
                ],
                Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
            };
            harness.Repository.Save(pollWf);
            harness.TriggerEngine.SetArmed(true);
            harness.TriggerEngine.RebuildIndex();

            var fires = 0;
            harness.TriggerEngine.TriggerFired += evt =>
            {
                if (evt.WorkflowId == "d3-poll50")
                    Interlocked.Increment(ref fires);
            };

            // Seed tick (gil = 100 -> false).
            await harness.TriggerEngine.TickOnceAsync();
            Assert.Equal(0, fires);

            // Flip snapshot, advance only 25ms -> still no fire.
            harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { Gil = 1000 };
            harness.Time.AdvanceMilliseconds(25);
            await harness.TriggerEngine.TickOnceAsync();
            Assert.Equal(0, fires);

            // Advance remaining 25ms (50ms total) -> fires.
            harness.Time.AdvanceMilliseconds(25);
            await harness.TriggerEngine.TickOnceAsync();
            Assert.Equal(1, fires);
        }
    }

    // E2E-D3-T1-03 (#73)
    [Fact]
    public async Task E2E_D3_T1_03_MainThreadMicroDispatcher_EnforcesMaxOpsAndAsyncContinuations()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 16);
        var executed = 0;
        var drainThreadId = Environment.CurrentManagedThreadId;

        var tasks = Enumerable.Range(0, 5)
            .Select(_ => dispatcher.DispatchAsync(() => Interlocked.Increment(ref executed), CancellationToken.None))
            .ToArray();

        var contThreadTask = Task.Run(async () =>
        {
            await tasks[0];
            return Environment.CurrentManagedThreadId;
        });

        Assert.Equal(2, dispatcher.Drain(maxOps: 2, maxBudgetMs: 10));
        Assert.Equal(2, executed);
        Assert.Equal(2, dispatcher.Drain(maxOps: 2, maxBudgetMs: 10));
        Assert.Equal(4, executed);
        Assert.Equal(1, dispatcher.Drain(maxOps: 2, maxBudgetMs: 10));
        Assert.Equal(5, executed);

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        _ = await contThreadTask.WaitAsync(TimeSpan.FromSeconds(5));
        _ = drainThreadId;

        // Also assert RunContinuationsAsynchronously directly using a dedicated non-ThreadPool drain thread.
        var asyncTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inlineTask = dispatcher.DispatchAsync(() => 99, CancellationToken.None);
        _ = inlineTask.ContinueWith(
            _ => asyncTcs.TrySetResult(Environment.CurrentManagedThreadId),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var dedicatedDrainThreadId = 0;
        var drainThread = new Thread(() =>
        {
            dedicatedDrainThreadId = Environment.CurrentManagedThreadId;
            _ = dispatcher.Drain(maxOps: 2, maxBudgetMs: 10);
        });
        drainThread.Start();
        drainThread.Join(TimeSpan.FromSeconds(5));
        var observedThread = await asyncTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(dedicatedDrainThreadId, observedThread);
    }

    // E2E-D3-T2-01 (#75)
    [Fact]
    public void E2E_D3_T2_01_StaleDisarmToken_DoesNotClobberSubsequentReArm()
    {
        using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.TriggerEngine.SetArmed(true);

        var staleToken = harness.TriggerEngine.RequestDisarmImmediate();
        harness.TriggerEngine.SetArmed(true);
        harness.TriggerEngine.CompleteDisarm("stale emergency stop", staleToken);
        Assert.True(harness.TriggerEngine.IsArmed);

        // Also verify EmergencyStopCoordinator passes the token off-thread without blocking caller.
        var stub = new StubTriggerEngine();
        try
        {
            using var coordinator = new EmergencyStopCoordinator(harness.Runner, harness.Settings, stub);
            var res = coordinator.Trigger("race-check", forceDisarmTriggers: true);
            Assert.True(res.DisarmedTriggers);
            Assert.True(stub.EnteredComplete.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(42, stub.LastToken);
        }
        finally
        {
            stub.ReleaseComplete.Set();
        }
    }

    // E2E-D3-T2-02 (#77)
    [Fact]
    public void E2E_D3_T2_02_SimultaneousMultiHazardTick_PausesOnDeathThenCutsceneAfterRevive()
    {
        var policy = new SafetyPolicy();
        var options = new SafetyPolicyOptions(
            AbortOnLogout: true,
            PauseOnDeath: true,
            PauseOnZoneChange: true,
            PauseOnCutscene: true,
            PauseOnDutyPop: true,
            PauseOnTell: true,
            PauseOnGmChat: true);

        var baseline = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 };
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, baseline, false, options, "r1", SafetySignals.None).Kind);

        var multiHazard = baseline with { IsDead = true, IsInCutscene = true, IsDutyPopped = true, TerritoryType = 129 };
        var act1 = policy.Evaluate(RunStatus.Running, multiHazard, false, options, "r1", new SafetySignals(TellSeq: 1));
        Assert.Equal(SafetyActionKind.Pause, act1.Kind);
        Assert.Contains("unconscious", act1.Reason ?? "", StringComparison.OrdinalIgnoreCase);

        var revivedInCutscene = multiHazard with { IsDead = false };
        var act2 = policy.Evaluate(RunStatus.Running, revivedInCutscene, false, options, "r1", new SafetySignals(TellSeq: 1));
        Assert.Equal(SafetyActionKind.Pause, act2.Kind);
        Assert.Contains("cutscene", act2.Reason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    // E2E-D3-T2-03 (#82)
    [Fact]
    public async Task E2E_D3_T2_03_TernaryAndNullCoalescingInventoryExpr_ClampsTriggerPollFloorTo1000Ms()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false, AutoStartTriggerEngine: false));
        harness.Gateway.SetItemCount(36116, false, 10);
        harness.Gateway.SetItemCount(36116, true, 5);

        var wf = new WorkflowGraph
        {
            Id = "d3-ternary-floor",
            Name = "Ternary Floor",
            TriggersEnabled = true,
            Triggers =
            [
                new()
                {
                    Id = "t1",
                    Kind = WorkflowTriggerKind.GameState,
                    Enabled = true,
                    Condition = "(character.isLoggedIn ? inventory.count(36116) : 0) > 5",
                    PollIntervalMs = 100
                },
                new()
                {
                    Id = "t2",
                    Kind = WorkflowTriggerKind.GameState,
                    Enabled = true,
                    Condition = "(vars.cached ?? inventory.hq(36116)) >= 3",
                    PollIntervalMs = 100
                },
                new()
                {
                    Id = "t3",
                    Kind = WorkflowTriggerKind.GameState,
                    Enabled = true,
                    Condition = "(character.isLoggedIn ? (world.territoryId > 0 ? inventory.count(36116) : 0) : 0) > 5",
                    PollIntervalMs = 100
                }
            ],
            Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }]
        };

        harness.Repository.Save(wf);
        harness.TriggerEngine.SetArmed(true);
        harness.TriggerEngine.RebuildIndex();

        await harness.TriggerEngine.TickOnceAsync();
        var callsAfterSeed = harness.Gateway.GetItemCountCalls;
        Assert.True(callsAfterSeed > 0);

        harness.Time.AdvanceMilliseconds(500);
        await harness.TriggerEngine.TickOnceAsync();
        Assert.Equal(callsAfterSeed, harness.Gateway.GetItemCountCalls);

        harness.Time.AdvanceMilliseconds(500);
        await harness.TriggerEngine.TickOnceAsync();
        Assert.True(harness.Gateway.GetItemCountCalls > callsAfterSeed);
    }

    // E2E-D3-T2-04 (#82, #99)
    [Fact]
    public async Task E2E_D3_T2_04_RapidRepoBurstAndDeleteRecreate_PrunesStaleKeysCleanly()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false, AutoStartTriggerEngine: false));
        WorkflowGraph MakeWf(string id) => new()
        {
            Id = id,
            Name = id,
            TriggersEnabled = true,
            Triggers = [new() { Id = "tr", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Shift+Y" }],
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "l", Type = "core.log", Label = "Log", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString(id) } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
        };

        harness.TriggerEngine.SetArmed(true);
        harness.Repository.Save(MakeWf("d3-burst-a"));
        harness.TriggerEngine.RebuildIndex();
        await harness.TriggerEngine.TickOnceAsync();

        var renamed = harness.Repository.RenameWithReferences("d3-burst-a", "d3-burst-b", "Renamed", updateReferences: true);
        Assert.Equal("d3-burst-b", renamed.Workflow.Id);
        harness.TriggerEngine.RebuildIndex();
        await harness.TriggerEngine.TickOnceAsync();

        var firedIds = new List<string>();
        harness.TriggerEngine.TriggerFired += evt =>
        {
            lock (firedIds)
                firedIds.Add(evt.WorkflowId);
        };

        harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "d3-burst-b", "tr", "Ctrl+Shift+Y"));
        await harness.TriggerEngine.TickOnceAsync();
        Assert.Contains("d3-burst-b", firedIds);

        var del = harness.Repository.DeleteGuarded("d3-burst-b", force: true);
        Assert.True(del.Deleted);
        harness.TriggerEngine.RebuildIndex();
        firedIds.Clear();
        harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "d3-burst-b", "tr", "Ctrl+Shift+Y"));
        await harness.TriggerEngine.TickOnceAsync();
        Assert.Empty(firedIds);

        // Recreate deleted ID immediately and confirm stale cooldown/state is pruned.
        harness.Repository.Save(MakeWf("d3-burst-b"));
        harness.TriggerEngine.RebuildIndex();
        harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "d3-burst-b", "tr", "Ctrl+Shift+Y"));
        await harness.TriggerEngine.TickOnceAsync();
        Assert.Contains("d3-burst-b", firedIds);
    }

    // E2E-D3-T3-01 (#73)
    [Fact]
    public async Task E2E_D3_T3_01_CancelledOpStorm_RespectsFrameBudgetWithSteppingTimeProvider()
    {
        var clock = new SteppingTimestampTimeProvider(0.6);
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 512, time: clock);
        using var canceledCts = new CancellationTokenSource();

        var cancelledTasks = new List<Task<int>>();
        for (var i = 0; i < 200; i++)
            cancelledTasks.Add(dispatcher.DispatchAsync(() => 1, canceledCts.Token));

        var liveExecuted = 0;
        var live1 = dispatcher.DispatchAsync(() => Interlocked.Increment(ref liveExecuted), CancellationToken.None);
        var live2 = dispatcher.DispatchAsync(() => Interlocked.Increment(ref liveExecuted), CancellationToken.None);

        canceledCts.Cancel();

        // First Drain must stop early on 0.5ms budget before executing live ops.
        Assert.Equal(0, dispatcher.Drain(maxOps: 2, maxBudgetMs: 0.5));
        Assert.Equal(0, liveExecuted);

        for (var frame = 0; frame < 200 && liveExecuted < 2; frame++)
            dispatcher.Drain(maxOps: 2, maxBudgetMs: 0.5);

        Assert.Equal(2, liveExecuted);
        Assert.Equal(1, await live1.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, await live2.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.All(cancelledTasks, static t => Assert.True(t.IsCanceled));
    }

    // E2E-D3-T3-02 (#85)
    [Fact]
    public async Task E2E_D3_T3_02_BackgroundPeriodicWorker_SlowCallbackPastDisposeTimeout_NoExceptions()
    {
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var worker = new BackgroundPeriodicWorker(
            TimeSpan.FromMilliseconds(100),
            async _ =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            },
            clock,
            disposeWaitTimeout: TimeSpan.FromMilliseconds(30));

        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(100);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        worker.Dispose();
        release.TrySetResult(true);
        await Task.Yield();
        Assert.True(true);
    }

    // E2E-T4-05 (#75, #77, #82, #99, #109)
    [Fact]
    public async Task E2E_T4_05_InstantTriggerWakeup_MultiHazardSafety_AndEmergencyStopRace()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true, AutoStartTriggerEngine: true));
        var wf = new WorkflowGraph
        {
            Id = "t4-05-wf",
            Name = "T4-05 WF",
            TriggersEnabled = true,
            Triggers = [new() { Id = "tr_hk", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Alt+J" }],
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "d", Type = "core.delay", Label = "Hold", Config = new(StringComparer.Ordinal) { ["durationMs"] = WorkflowValue.FromInt(60_000) } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
        };
        harness.Repository.Save(wf);
        harness.TriggerEngine.RebuildIndex();
        await harness.WaitForBackgroundTimersReadyAsync();

        var client = await harness.ConnectClientAsync();
        await client.RpcAsync("settings.update", new { disarmTriggersOnEmergencyStop = false });
        await client.RpcAsync("triggers.setArmed", new { armed = true });

        var cursor = client.MarkEventCursor();
        harness.TriggerEngine.EnqueueHotkeyEvent(new HotkeyTriggerEvent(harness.Time.GetUtcNow(), "t4-05-wf", "tr_hk", "Ctrl+Alt+J"));
        var firedEvt = await client.WaitForEventAsync("triggers.fired", static p => p.GetProperty("workflowId").GetString() == "t4-05-wf", cursor);
        Assert.Equal("t4-05-wf", firedEvt.GetProperty("workflowId").GetString());
        await harness.WaitForRunStatusAsync(static s => s.Status == RunStatus.Running);

        // Multi-hazard pause on Death then Cutscene after revive.
        var opts = new SafetyPolicyOptions();
        _ = harness.SafetyPolicy.Evaluate(RunStatus.Running, harness.Gateway.LatestSnapshot, false, opts, "t4-05");
        var deathPause = harness.SafetyPolicy.Evaluate(RunStatus.Running, harness.Gateway.LatestSnapshot with { IsDead = true, IsInCutscene = true, TerritoryType = 129 }, false, opts, "t4-05");
        Assert.Equal(SafetyActionKind.Pause, deathPause.Kind);
        var cutscenePause = harness.SafetyPolicy.Evaluate(RunStatus.Running, harness.Gateway.LatestSnapshot with { IsDead = false, IsInCutscene = true, TerritoryType = 129 }, false, opts, "t4-05");
        Assert.Equal(SafetyActionKind.Pause, cutscenePause.Kind);

        // run.stop with DisarmTriggersOnEmergencyStop = false keeps triggers armed.
        await client.RpcAsync("run.stop");
        await harness.WaitForRunStatusAsync(static s => s.Status is RunStatus.Aborted or RunStatus.Idle);
        Assert.True(harness.TriggerEngine.IsArmed);

        // GM-chat ForceDisarmTriggers = true stops AND disarms, emitting triggers.state.
        cursor = client.MarkEventCursor();
        harness.EmergencyStop.Trigger("GM whisper", forceDisarmTriggers: true);
        var disarmedEvt = await client.WaitForEventAsync("triggers.state", static p => !p.GetProperty("armed").GetBoolean(), cursor);
        Assert.False(disarmedEvt.GetProperty("armed").GetBoolean());

        // Stale-token re-arm race preserves IsArmed == true.
        harness.TriggerEngine.SetArmed(true);
        var stale = harness.TriggerEngine.RequestDisarmImmediate();
        harness.TriggerEngine.SetArmed(true);
        harness.TriggerEngine.CompleteDisarm("stale", stale);
        Assert.True(harness.TriggerEngine.IsArmed);
    }
}
