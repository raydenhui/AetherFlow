using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class EmergencyStopCoordinatorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"af-estop-{Guid.NewGuid():N}");

    public EmergencyStopCoordinatorTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static WorkflowGraph CreateLongRunningWorkflow(string id = "wf-long") => new()
    {
        Id = id,
        Name = "Long Running",
        Nodes =
        [
            new WorkflowNode { Id = "s", Type = "core.start" },
            new WorkflowNode
            {
                Id = "d",
                Type = "core.delay",
                Config = new Dictionary<string, WorkflowValue> { ["durationMs"] = WorkflowValue.FromInt(30_000) }
            }
        ],
        Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "d", ToPort = "exec.in" }]
    };

    private static WorkflowGraph CreateTriggeredWorkflow(string id = "wf-triggered") => new()
    {
        Id = id,
        Name = "Triggered Workflow",
        TriggersEnabled = true,
        Triggers =
        [
            new WorkflowTrigger
            {
                Id = "t_interval",
                Kind = WorkflowTriggerKind.Interval,
                IntervalMs = 1_000,
                CooldownMs = 500,
                OnlyWhenIdle = false,
                ConflictPolicy = TriggerConflictPolicy.QueueOne
            },
            new WorkflowTrigger
            {
                Id = "t_chat",
                Kind = WorkflowTriggerKind.Chat,
                ChatPattern = "ping",
                CooldownMs = 500
            },
            new WorkflowTrigger
            {
                Id = "t_hotkey",
                Kind = WorkflowTriggerKind.Hotkey,
                Hotkey = "F9",
                CooldownMs = 500
            }
        ],
        Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }],
        Edges = []
    };

    [Fact]
    public async Task Trigger_DisarmsArmedTriggersImmediatelyBeforeAsyncCompletionAndStopsRunner()
    {
        var clock = new ManualTimeProvider();
        var repo = new WorkflowRepository(_tempDir);
        var longWf = CreateLongRunningWorkflow();
        var trigWf = CreateTriggeredWorkflow();
        repo.Save(longWf);
        repo.Save(trigWf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        using var runner = new WorkflowRunner(registry, gw, time: clock, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: clock, settings: settings, autoStart: false);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);

        engine.SetArmed(true);
        // First tick seeds interval/gameState edges.
        await engine.TickOnceAsync();
        Assert.True(engine.IsArmed);
        Assert.NotEmpty(engine.GetActiveHotkeys());
        Assert.True(engine.HasActiveChatTriggers);

        // Start a long-running workflow and queue a trigger behind it.
        var runTask = runner.StartAsync(longWf);
        clock.AdvanceMilliseconds(1_500);
        await engine.TickOnceAsync(); // queues t_interval behind longWf
        Assert.Equal(1, engine.GetStatusSnapshot().QueuedCount);

        var firedAfterStop = 0;
        engine.TriggerFired += _ => Interlocked.Increment(ref firedAfterStop);

        // Trigger Emergency Stop: kill-switch MUST take effect synchronously before Task.Run finishes.
        var res = coordinator.Trigger("Emergency Stop test");

        Assert.True(res.WasRunning);
        Assert.True(res.DisarmedTriggers);
        Assert.False(engine.IsArmed);
        Assert.Empty(engine.GetActiveHotkeys());
        Assert.False(engine.HasActiveChatTriggers);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);

        // Advancing time and running TickOnceAsync must NOT fire interval, queued, chat, or hotkey triggers.
        clock.AdvanceMilliseconds(5_000);
        await engine.TickOnceAsync();
        Assert.Equal(0, Volatile.Read(ref firedAfterStop));
        Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);
    }

    [Fact]
    public async Task Trigger_PersistsDisarmAndLogsStrictlyOffCallerThread()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

        var logThreads = new System.Collections.Concurrent.ConcurrentBag<int>();
        var settingsThreads = new System.Collections.Concurrent.ConcurrentBag<int>();
        using var disarmCompleted = new ManualResetEventSlim(false);

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(
            runner,
            repo,
            registry,
            gw,
            settings: settings,
            onLog: (_, msg) =>
            {
                if (msg.Contains("DISARMED", StringComparison.Ordinal))
                    logThreads.Add(Environment.CurrentManagedThreadId);
            },
            autoStart: false);

        engine.SetArmed(true);
        Assert.True(settings.GetSettings().TriggersArmed);

        settings.SettingsChanged += snap =>
        {
            if (!snap.TriggersArmed)
                settingsThreads.Add(Environment.CurrentManagedThreadId);
        };
        engine.StateChanged += snap =>
        {
            if (!snap.Armed)
                disarmCompleted.Set();
        };

        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);

        // Invoke Trigger on a dedicated non-ThreadPool thread so callerThreadId can never match a Task.Run worker.
        var callerThreadId = -1;
        var callerThread = new Thread(() =>
        {
            callerThreadId = Environment.CurrentManagedThreadId;
            coordinator.Trigger("Off-thread verification");
        })
        { IsBackground = true };
        callerThread.Start();
        Assert.True(callerThread.Join(TimeSpan.FromSeconds(5)));

        Assert.True(disarmCompleted.Wait(TimeSpan.FromSeconds(5)), "Async CompleteDisarm did not complete.");
        Assert.False(settings.GetSettings().TriggersArmed);

        // Wait briefly for log & settings notifications to settle.
        await Task.Delay(50);
        Assert.NotEmpty(logThreads);
        Assert.NotEmpty(settingsThreads);
        Assert.All(logThreads, tid => Assert.NotEqual(callerThreadId, tid));
        Assert.All(settingsThreads, tid => Assert.NotEqual(callerThreadId, tid));
    }

    [Fact]
    public async Task Trigger_WhenDisarmTriggersOnEmergencyStopIsFalse_NormalStopPreservesArmedState()
    {
        var clock = new ManualTimeProvider();
        var repo = new WorkflowRepository(_tempDir);
        var longWf = CreateLongRunningWorkflow();
        repo.Save(longWf);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = false });
        using var runner = new WorkflowRunner(registry, gw, time: clock, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: clock, settings: settings, autoStart: false);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);

        engine.SetArmed(true);
        var runTask = runner.StartAsync(longWf);

        var res = coordinator.Trigger("Manual stop");
        Assert.True(res.WasRunning);
        Assert.False(res.DisarmedTriggers);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.True(engine.IsArmed);
        Assert.True(settings.GetSettings().TriggersArmed);
        Assert.NotEmpty(engine.GetActiveHotkeys());
    }

    [Fact]
    public async Task Trigger_GmChatForceDisarm_DisarmsTriggersEvenWhenSettingIsFalse()
    {
        var clock = new ManualTimeProvider();
        var repo = new WorkflowRepository(_tempDir);
        var longWf = CreateLongRunningWorkflow();
        repo.Save(longWf);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = false });
        using var runner = new WorkflowRunner(registry, gw, time: clock, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: clock, settings: settings, autoStart: false);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);
        using var disarmed = new ManualResetEventSlim(false);
        engine.StateChanged += snap =>
        {
            if (!snap.Armed)
                disarmed.Set();
        };

        engine.SetArmed(true);
        var runTask = runner.StartAsync(longWf);

        var res = coordinator.Trigger("Safety Supervisor: GM chat message detected", forceDisarmTriggers: true);
        Assert.True(res.WasRunning);
        Assert.True(res.DisarmedTriggers);
        Assert.False(engine.IsArmed);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(disarmed.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(settings.GetSettings().TriggersArmed);
        Assert.Equal("Safety Supervisor: GM chat message detected", engine.GetStatusSnapshot().DisarmReason);
    }

    [Fact]
    public void RequestDisarmImmediate_StaleAsyncCompletionDoesNotClobberNewerManualArm()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);

        engine.SetArmed(true);
        var staleToken = engine.RequestDisarmImmediate();
        Assert.False(engine.IsArmed);

        // User manually re-arms triggers before the delayed async CompleteDisarm executes.
        var rearmed = engine.SetArmed(true);
        Assert.True(rearmed.Armed);
        Assert.True(engine.IsArmed);

        // Stale async completion from the earlier emergency stop must be ignored.
        engine.CompleteDisarm("Stale emergency stop", staleToken);

        Assert.True(engine.IsArmed);
        Assert.True(engine.GetStatusSnapshot().Armed);
        Assert.True(settings.GetSettings().TriggersArmed);
        Assert.NotEmpty(engine.GetActiveHotkeys());
    }

    [Fact]
    public void SafetyPolicy_GmChatStopSetsForceDisarmTriggersTrue_WhileLogoutAndHotkeyDefaultFalse()
    {
        var policy = new SafetyPolicy();
        var online = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 };
        var opts = new SafetyPolicyOptions();

        // Seed baselines on tick 1.
        Assert.Equal(SafetyActionKind.None, policy.Evaluate(RunStatus.Running, online, false, opts, "r1", new SafetySignals(0, 1)).Kind);

        // GM chat stop MUST set ForceDisarmTriggers = true.
        var gmAction = policy.Evaluate(RunStatus.Running, online, false, opts, "r1", new SafetySignals(0, 2));
        Assert.Equal(SafetyActionKind.Stop, gmAction.Kind);
        Assert.True(gmAction.ForceDisarmTriggers);

        // Hotkey stop defaults ForceDisarmTriggers = false (respects DisarmTriggersOnEmergencyStop).
        var hotkeyAction = policy.Evaluate(RunStatus.Running, online, true, opts, "r2", new SafetySignals(0, 2));
        Assert.Equal(SafetyActionKind.Stop, hotkeyAction.Kind);
        Assert.False(hotkeyAction.ForceDisarmTriggers);

        // Logout stop defaults ForceDisarmTriggers = false (respects DisarmTriggersOnEmergencyStop).
        var offline = new GameStateSnapshot { IsLoggedIn = false, TerritoryType = 0 };
        var logoutAction = policy.Evaluate(RunStatus.Running, offline, false, opts, "r3", new SafetySignals(0, 2));
        Assert.Equal(SafetyActionKind.Stop, logoutAction.Kind);
        Assert.False(logoutAction.ForceDisarmTriggers);
    }

    [Fact]
    public void CompleteDisarm_RacingWithManualSetArmedBeforeSettingsWrite_DoesNotClobberManualArm()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        WorkflowTriggerEngine? engineRef = null;
        var hookFired = 0;

        var hookedStore = new HookedPluginSettingsStore(
            innerStore,
            onBeforeUpdate: update =>
            {
                // Deterministically inject a manual SetArmed(true) right before CompleteDisarm's
                // TriggersArmed = false write lands (Probe2B adversarial window).
                if (update.TriggersArmed == false && Interlocked.Exchange(ref hookFired, 1) == 0)
                    engineRef!.SetArmed(true);
            });

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);
        engineRef = engine;

        engine.SetArmed(true);
        var disarmToken = engine.RequestDisarmImmediate();
        Assert.False(engine.IsArmed);

        engine.CompleteDisarm("Emergency Stop race", disarmToken);

        Assert.Equal(1, Volatile.Read(ref hookFired));
        Assert.True(engine.IsArmed);
        Assert.True(engine.GetStatusSnapshot().Armed);
        Assert.True(hookedStore.GetSettings().TriggersArmed);
        Assert.NotEmpty(engine.GetActiveHotkeys());
        Assert.True(engine.HasActiveChatTriggers);
    }

    [Fact]
    public async Task Trigger_FollowedByManualRearmUnderNaturalJitter_NeverClobbersManualArm()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);

        // 400 iterations on stock InMemoryPluginSettingsStore with zero hooks (Probe2A2).
        for (var i = 0; i < 400; i++)
        {
            engine.SetArmed(true);
            coordinator.Trigger($"Jitter stop {i}");

            // Vary spin before manual re-arm to sweep across Task.Run scheduling / CompleteDisarm windows.
            Thread.SpinWait((i % 25) * 60);
            engine.SetArmed(true);

            // Allow background CompleteDisarm work to run and verify it never clobbers the manual re-arm.
            await Task.Yield();
            if ((i & 15) == 15)
                await Task.Delay(1);

            Assert.True(engine.IsArmed, $"Iteration {i}: IsArmed was clobbered to false.");
            Assert.True(engine.GetStatusSnapshot().Armed, $"Iteration {i}: StatusSnapshot.Armed was clobbered to false.");
            Assert.True(settings.GetSettings().TriggersArmed, $"Iteration {i}: Settings.TriggersArmed was clobbered to false.");
            Assert.NotEmpty(engine.GetActiveHotkeys());
        }

        // Final settle to catch any trailing background CompleteDisarm tasks.
        await Task.Delay(50);
        Assert.True(engine.IsArmed);
        Assert.True(engine.GetStatusSnapshot().Armed);
        Assert.True(settings.GetSettings().TriggersArmed);
        Assert.NotEmpty(engine.GetActiveHotkeys());
        Assert.True(engine.HasActiveChatTriggers);
    }

    [Fact]
    public void OnSettingsChanged_StaleSnapshotFromEarlierSubscriberSpanningGmStop_DoesNotRearmEngine()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot
        {
            DisarmTriggersOnEmergencyStop = false,
            WebServerPort = 37812
        });

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        EmergencyStopCoordinator? coordinatorRef = null;
        using var disarmSettled = new ManualResetEventSlim(false);
        var injectedStop = 0;

        // Register an earlier SettingsChanged subscriber (mirroring Plugin.cs subscribing before WorkflowTriggerEngine).
        // When an unrelated WebServerPort edit fires RaiseChanged with stale TriggersArmed == true, this subscriber
        // triggers a GM-chat force-disarm and waits for CompleteDisarm to finish before returning.
        settings.SettingsChanged += snap =>
        {
            if (snap.WebServerPort == 39001 && Interlocked.Exchange(ref injectedStop, 1) == 0)
            {
                coordinatorRef!.Trigger("Safety Supervisor: GM chat message detected", forceDisarmTriggers: true);
                Assert.True(disarmSettled.Wait(TimeSpan.FromSeconds(5)), "GM-chat CompleteDisarm did not settle.");
            }
        };

        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
        engine.StateChanged += snap =>
        {
            if (!snap.Armed)
                disarmSettled.Set();
        };

        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);
        coordinatorRef = coordinator;

        engine.SetArmed(true);
        Assert.True(engine.IsArmed);
        Assert.True(settings.GetSettings().TriggersArmed);

        // Trigger unrelated WebServerPort edit whose stale snapshot carries TriggersArmed == true.
        settings.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 39001 });

        Assert.Equal(1, Volatile.Read(ref injectedStop));
        Assert.False(engine.IsArmed);
        Assert.False(engine.GetStatusSnapshot().Armed);
        Assert.False(settings.GetSettings().TriggersArmed);
        Assert.Empty(engine.GetActiveHotkeys());
        Assert.False(engine.HasActiveChatTriggers);
        Assert.Equal(39001, settings.GetSettings().WebServerPort);
    }

    [Fact]
    public async Task ConcurrentRequestDisarmCompleteDisarmAndSetArmed_NeverEndsInSplitBrain()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);

        for (var round = 0; round < 200; round++)
        {
            engine.SetArmed((round & 1) == 0);
            using var gate = new ManualResetEventSlim(false);

            var stopTask = Task.Run(() =>
            {
                gate.Wait();
                var token = engine.RequestDisarmImmediate();
                Thread.SpinWait((round % 7) * 20);
                engine.CompleteDisarm($"Concurrent stop {round}", token);
            });

            var armTask = Task.Run(() =>
            {
                gate.Wait();
                Thread.SpinWait(((round + 3) % 7) * 20);
                engine.SetArmed(true);
            });

            var secondStopTask = Task.Run(() =>
            {
                gate.Wait();
                if ((round % 3) == 0)
                {
                    var token2 = engine.RequestDisarmImmediate();
                    engine.CompleteDisarm($"Concurrent stop2 {round}", token2);
                }
            });

            gate.Set();
            await Task.WhenAll(stopTask, armTask, secondStopTask).WaitAsync(TimeSpan.FromSeconds(10));

            var armed = engine.IsArmed;
            var snap = engine.GetStatusSnapshot();
            var stored = settings.GetSettings().TriggersArmed;
            var hasChat = engine.HasActiveChatTriggers;
            var hasHotkeys = engine.GetActiveHotkeys().Length > 0;

            Assert.Equal(armed, snap.Armed);
            Assert.Equal(armed, stored);
            Assert.Equal(armed, hasChat);
            Assert.Equal(armed, hasHotkeys);
        }
    }

    [Fact]
    public async Task Trigger_WhenAlreadyDisarmed_SuppressesSpuriousDisarmLogAndStateBroadcast()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot
        {
            TriggersArmed = false,
            DisarmTriggersOnEmergencyStop = true
        });

        var disarmLogs = new System.Collections.Concurrent.ConcurrentBag<string>();
        var stateEvents = 0;

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(
            runner,
            repo,
            registry,
            gw,
            settings: settings,
            onLog: (_, msg) =>
            {
                if (msg.Contains("Workflow triggers DISARMED", StringComparison.Ordinal))
                    disarmLogs.Add(msg);
            },
            autoStart: false);

        engine.StateChanged += _ => Interlocked.Increment(ref stateEvents);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, engine);

        Assert.False(engine.IsArmed);
        Assert.Null(engine.GetStatusSnapshot().DisarmReason);

        var res = coordinator.Trigger("Stopped from Runner HUD");
        Assert.False(res.DisarmedTriggers);

        await Task.Delay(50);

        Assert.False(engine.IsArmed);
        Assert.False(settings.GetSettings().TriggersArmed);
        Assert.Null(engine.GetStatusSnapshot().DisarmReason);
        Assert.Empty(disarmLogs);
        Assert.Equal(0, Volatile.Read(ref stateEvents));
    }

    private sealed class HookedPluginSettingsStore(
        InMemoryPluginSettingsStore inner,
        Action<PluginSettingsUpdate>? onBeforeUpdate = null) : IPluginSettingsStore
    {
        public event Action<PluginSettingsSnapshot>? SettingsChanged
        {
            add => inner.SettingsChanged += value;
            remove => inner.SettingsChanged -= value;
        }

        public PluginSettingsSnapshot GetSettings() => inner.GetSettings();

        public PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update)
        {
            onBeforeUpdate?.Invoke(update);
            return inner.UpdateSettings(update);
        }

        public PluginSettingsSnapshot ResetSettings() => inner.ResetSettings();
    }
}
