using System.Runtime.ExceptionServices;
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
        var trackedEngine = new TrackingTriggerEngine(engine);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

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
        await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));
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

    [Fact]
    public async Task OnSettingsChanged_UnrelatedUpdatesRacingGmChatForceDisarm_NeverRearmsEngine()
    {
        // Part A: Deterministic Probe3B / Probe1E window where GetSettings() inside OnSettingsChanged
        // returns TriggersArmed == true while a GM-chat force-disarm runs to full CompleteDisarm completion
        // (clearing bit 0) before OnSettingsChanged resumes.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot
            {
                DisarmTriggersOnEmergencyStop = false,
                WebServerPort = 37812
            });

            EmergencyStopCoordinator? coordinatorRef = null;
            using var disarmSettled = new ManualResetEventSlim(false);
            var injectedStop = 0;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onAfterGetSettings: snap =>
                {
                    if (snap.WebServerPort == 39002 &&
                        snap.TriggersArmed &&
                        Interlocked.Exchange(ref injectedStop, 1) == 0)
                    {
                        coordinatorRef!.Trigger("Safety Supervisor: GM chat message detected", forceDisarmTriggers: true);
                        Assert.True(disarmSettled.Wait(TimeSpan.FromSeconds(5)), "GM-chat CompleteDisarm did not settle.");
                    }

                    return snap;
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);
            engine.StateChanged += snap =>
            {
                if (!snap.Armed)
                    disarmSettled.Set();
            };

            using var coordinator = new EmergencyStopCoordinator(runner, hookedStore, engine);
            coordinatorRef = coordinator;

            engine.SetArmed(true);
            Assert.True(engine.IsArmed);
            Assert.True(hookedStore.GetSettings().TriggersArmed);

            hookedStore.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 39002 });

            Assert.Equal(1, Volatile.Read(ref injectedStop));
            Assert.False(engine.IsArmed);
            Assert.False(engine.GetStatusSnapshot().Armed);
            Assert.False(hookedStore.GetSettings().TriggersArmed);
            Assert.Empty(engine.GetActiveHotkeys());
            Assert.False(engine.HasActiveChatTriggers);
            Assert.Equal(39002, hookedStore.GetSettings().WebServerPort);
        }

        // Part B: Natural zero-hook multi-threaded stress (Probe3C / Probe1D) on stock InMemoryPluginSettingsStore
        // with 4 threads editing ONLY unrelated settings (WebServerPort / SnapToGrid) vs repeated GM-chat force-disarm.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot
            {
                DisarmTriggersOnEmergencyStop = false,
                WebServerPort = 37812,
                SnapToGrid = false
            });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
            TaskCompletionSource<bool>? disarmSettled = null;
            engine.StateChanged += snap =>
            {
                if (!snap.Armed)
                    Volatile.Read(ref disarmSettled)?.TrySetResult(true);
            };

            var trackedEngine = new TrackingTriggerEngine(engine);
            using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

            using var stopWriters = new CancellationTokenSource();
            var startedWriters = 0;
            var writerUpdates = 0L;
            var writersReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writers = Enumerable.Range(0, 4).Select(writerIdx => Task.Factory.StartNew(() =>
            {
                if (Interlocked.Increment(ref startedWriters) == 4)
                    writersReady.TrySetResult(true);

                var step = writerIdx * 16;
                while (!stopWriters.IsCancellationRequested)
                {
                    step++;
                    if ((writerIdx & 1) == 0)
                        settings.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 38000 + ((step + writerIdx * 100) % 500) });
                    else
                        settings.UpdateSettings(new PluginSettingsUpdate { SnapToGrid = (step & 1) == 0 });

                    Interlocked.Increment(ref writerUpdates);

                    // Yield outside InMemoryPluginSettingsStore._gate so writers do not starve
                    // CompleteDisarm on an unfair Monitor lock convoy or pin low-vCPU CI cores.
                    if ((step & 63) == 0)
                        Thread.Sleep(1);
                    else
                        Thread.Yield();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            try
            {
                await writersReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

                for (var round = 0; round < 300; round++)
                {
                    engine.SetArmed(true);
                    var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref disarmSettled, settled);
                    coordinator.Trigger($"Safety Supervisor: GM chat message detected ({round})", forceDisarmTriggers: true);

                    try
                    {
                        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        Assert.Fail(
                            $"Round {round}: GM-chat CompleteDisarm did not settle (IsArmed={engine.IsArmed}, SnapArmed={engine.GetStatusSnapshot().Armed}, StoreArmed={settings.GetSettings().TriggersArmed}, DisarmReason='{engine.GetStatusSnapshot().DisarmReason}').");
                    }

                    // Let concurrent unrelated writers keep hammering after CompleteDisarm settles.
                    if ((round & 7) == 7)
                        await Task.Delay(1);
                    else
                        Thread.SpinWait(200);

                    Assert.False(engine.IsArmed, $"Round {round}: unrelated settings update silently re-armed IsArmed.");
                    Assert.False(engine.GetStatusSnapshot().Armed, $"Round {round}: unrelated settings update silently re-armed StatusSnapshot.");
                    Assert.False(settings.GetSettings().TriggersArmed, $"Round {round}: unrelated settings update silently re-armed store.TriggersArmed.");
                }
            }
            finally
            {
                stopWriters.Cancel();
                await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.True(
                Volatile.Read(ref writerUpdates) >= 300,
                $"Expected sustained concurrent settings updates, observed only {Volatile.Read(ref writerUpdates)}.");

            // Final quiescence check + verify legitimate explicit TriggersArmed = true toggle via settings still works.
            await Task.Delay(30);
            Assert.False(engine.IsArmed);
            Assert.False(engine.GetStatusSnapshot().Armed);
            Assert.False(settings.GetSettings().TriggersArmed);

            settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = true });
            Assert.True(engine.IsArmed);
            Assert.True(engine.GetStatusSnapshot().Armed);
            Assert.True(settings.GetSettings().TriggersArmed);
        }
    }

    [Fact]
    public async Task OverlappingEmergencyStops_AlwaysEmitDisarmLogAndStateChanged()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

        var disarmLogs = 0;
        var disarmEvents = 0;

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
                    Interlocked.Increment(ref disarmLogs);
            },
            autoStart: false);

        engine.StateChanged += snap =>
        {
            if (!snap.Armed)
                Interlocked.Increment(ref disarmEvents);
        };

        var trackedEngine = new TrackingTriggerEngine(engine);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

        // 150 rounds of concurrent overlapping Emergency Stop triggers from armed state (Probe5B).
        for (var round = 0; round < 150; round++)
        {
            engine.SetArmed(true);
            Assert.True(engine.IsArmed);

            Interlocked.Exchange(ref disarmLogs, 0);
            Interlocked.Exchange(ref disarmEvents, 0);

            using var startGate = new ManualResetEventSlim(false);
            var spinOffset = (round % 13) * 25;

            var t1 = Task.Run(() =>
            {
                startGate.Wait();
                coordinator.Trigger($"Overlap stop 1 ({round})");
            });

            var t2 = Task.Run(() =>
            {
                startGate.Wait();
                if (spinOffset > 0)
                    Thread.SpinWait(spinOffset);
                coordinator.Trigger($"Overlap stop 2 ({round})");
            });

            startGate.Set();
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));
            await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));

            Assert.False(engine.IsArmed, $"Round {round}: IsArmed stayed true.");
            Assert.False(engine.GetStatusSnapshot().Armed, $"Round {round}: StatusSnapshot.Armed stayed true.");
            Assert.False(settings.GetSettings().TriggersArmed, $"Round {round}: Settings.TriggersArmed stayed true.");
            Assert.Equal(1, Volatile.Read(ref disarmLogs));
            Assert.Equal(1, Volatile.Read(ref disarmEvents));
        }
    }

    [Fact]
    public async Task CompleteDisarm_RacingWithManualSetArmed_NeverDeliversStaleDisarmStateChangedAfterArm()
    {
        // Part A: Deterministic Probe2B Window 2B-6 — another thread completes manual SetArmed(true)
        // while CompleteDisarm is inside onLog (before RaiseStateChanged). Must neither deadlock
        // nor deliver stale StateChanged(Armed=false) after StateChanged(Armed=true).
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

            using var enteredDisarmLog = new ManualResetEventSlim(false);
            using var manualArmCompleted = new ManualResetEventSlim(false);
            var eventsGate = new object();
            var events = new List<bool>();
            var armedHookInjected = 0;

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            var engine = new WorkflowTriggerEngine(
                runner,
                repo,
                registry,
                gw,
                settings: settings,
                onLog: (_, msg) =>
                {
                    if (msg.Contains("Workflow triggers DISARMED", StringComparison.Ordinal) &&
                        Interlocked.Exchange(ref armedHookInjected, 1) == 0)
                    {
                        enteredDisarmLog.Set();
                        Assert.True(manualArmCompleted.Wait(TimeSpan.FromSeconds(5)), "Manual SetArmed(true) deadlocked or timed out.");
                    }
                },
                autoStart: false);

            try
            {
                engine.SetArmed(true);

                engine.StateChanged += snap =>
                {
                    lock (eventsGate)
                        events.Add(snap.Armed);
                };

                var disarmToken = engine.RequestDisarmImmediate();
                var completeTask = Task.Run(() => engine.CompleteDisarm("Deterministic 2B-6 race", disarmToken));

                Assert.True(enteredDisarmLog.Wait(TimeSpan.FromSeconds(5)), "CompleteDisarm did not reach DISARMED log.");
                engine.SetArmed(true);
                manualArmCompleted.Set();

                await completeTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(engine.IsArmed);
                Assert.True(engine.GetStatusSnapshot().Armed);
                Assert.True(settings.GetSettings().TriggersArmed);

                lock (eventsGate)
                {
                    Assert.NotEmpty(events);
                    Assert.True(events[^1], $"Last StateChanged was Armed=false after SetArmed(true): [{string.Join(", ", events)}]");
                }
            }
            finally
            {
                engine.Dispose();
            }

            // Post-Dispose SetArmed guard (reviewer_prb_4 Minor Finding 2): must not re-arm or emit events.
            var eventsBeforePostDispose = 0;
            lock (eventsGate)
                eventsBeforePostDispose = events.Count;

            engine.SetArmed(true);
            Assert.False(engine.IsArmed);
            lock (eventsGate)
                Assert.Equal(eventsBeforePostDispose, events.Count);
        }

        // Part B: Natural zero-hook multi-iteration jitter (Probe1B) — if final IsArmed == true,
        // the last StateChanged delivered must NEVER be Armed == false.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

            var eventsGate = new object();
            var events = new List<bool>();

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
            engine.StateChanged += snap =>
            {
                lock (eventsGate)
                    events.Add(snap.Armed);
            };

            var trackedEngine = new TrackingTriggerEngine(engine);
            using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

            for (var i = 0; i < 300; i++)
            {
                engine.SetArmed(true);
                lock (eventsGate)
                    events.Clear();

                coordinator.Trigger($"Jitter order stop {i}");
                Thread.SpinWait((i % 25) * 60);
                engine.SetArmed(true);

                await Task.Yield();
                if ((i & 15) == 15)
                    await Task.Delay(1);

                Assert.True(engine.IsArmed, $"Iteration {i}: IsArmed should remain true.");
                lock (eventsGate)
                {
                    Assert.NotEmpty(events);
                    Assert.True(events[^1], $"Iteration {i}: stale StateChanged(Armed=false) delivered after SetArmed(true): [{string.Join(", ", events)}]");
                }
            }

            await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));
            Assert.True(engine.IsArmed);
            lock (eventsGate)
            {
                Assert.NotEmpty(events);
                Assert.True(events[^1], $"Final settle: stale StateChanged(Armed=false) delivered after SetArmed(true): [{string.Join(", ", events)}]");
            }
        }
    }

    [Fact]
    public async Task SetArmedAndCompleteDisarm_RacingWithExternalTriggersArmedToggle_NeverEndsInSplitBrain()
    {
        // Part A1: Deterministic Probe7B — external UpdateSettings(TriggersArmed = true) lands on another thread
        // while SetArmed(false) is inside SyncArmedSettingToStore (_pendingSettingsSyncCount > 0).
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
            var injected = 0;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onAfterUpdate: (update, _) =>
                {
                    if (update.TriggersArmed == false && Interlocked.Exchange(ref injected, 1) == 0)
                    {
                        RunOnDedicatedThread(() => innerStore.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = true }));
                    }
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);

            engine.SetArmed(true);
            Assert.True(engine.IsArmed);

            engine.SetArmed(false, "Manual disarm racing external re-arm");

            Assert.Equal(1, Volatile.Read(ref injected));
            Assert.True(engine.IsArmed);
            Assert.True(engine.GetStatusSnapshot().Armed);
            Assert.True(innerStore.GetSettings().TriggersArmed);
        }

        // Part A2: Deterministic ResetSettings() while SetArmed(true) is inside SyncArmedSettingToStore
        // (_pendingSettingsSyncCount > 0) — engine must converge to disarmed (no permanent armed split-brain).
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
            var injected = 0;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onAfterUpdate: (update, _) =>
                {
                    if (update.TriggersArmed == true && Interlocked.Exchange(ref injected, 1) == 0)
                    {
                        RunOnDedicatedThread(() => innerStore.ResetSettings());
                    }
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);

            engine.SetArmed(true);

            Assert.Equal(1, Volatile.Read(ref injected));
            Assert.False(engine.IsArmed);
            Assert.False(engine.GetStatusSnapshot().Armed);
            Assert.False(innerStore.GetSettings().TriggersArmed);
        }

        // Part A3: Deterministic external UpdateSettings(TriggersArmed = true) during CompleteDisarm's
        // post-clear SyncArmedSettingToStore (_pendingSettingsSyncCount > 0).
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
            var armedAndStopping = 0;
            var injected = 0;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onAfterGetSettings: snap =>
                {
                    if (Volatile.Read(ref armedAndStopping) == 1 &&
                        !snap.TriggersArmed &&
                        Interlocked.Exchange(ref injected, 1) == 0)
                    {
                        RunOnDedicatedThread(() => innerStore.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = true }));
                    }

                    return snap;
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);

            engine.SetArmed(true);
            var token = engine.RequestDisarmImmediate();
            Volatile.Write(ref armedAndStopping, 1);
            engine.CompleteDisarm("Emergency stop racing external re-arm", token);

            Assert.Equal(1, Volatile.Read(ref injected));
            Assert.True(engine.IsArmed);
            Assert.True(engine.GetStatusSnapshot().Armed);
            Assert.True(innerStore.GetSettings().TriggersArmed);
        }

        // Part B: Natural zero-hook stock InMemoryPluginSettingsStore stress (Probe7C / Probe7D) —
        // 500 rounds with a realistic JSON-serializing sibling subscriber simulating LocalWebBridge.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

            var lastSerializedLen = 0;
            settings.SettingsChanged += snap =>
            {
                // Simulate LocalWebBridge / HUD subscriber work after store._gate release.
                var json = System.Text.Json.JsonSerializer.Serialize(snap);
                Volatile.Write(ref lastSerializedLen, json.Length);
            };

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
            var trackedEngine = new TrackingTriggerEngine(engine);
            using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

            for (var round = 0; round < 500; round++)
            {
                var startArmed = (round & 1) == 0;
                engine.SetArmed(startArmed);
                using var gate = new ManualResetEventSlim(false);
                var spinA = (round % 7) * 15;
                var spinB = ((round + 3) % 7) * 15;

                var engineTask = Task.Run(() =>
                {
                    gate.Wait();
                    if (spinA > 0)
                        Thread.SpinWait(spinA);

                    if ((round % 3) == 0)
                        coordinator.Trigger($"Split-brain stress stop {round}");
                    else
                        engine.SetArmed(!startArmed, startArmed ? $"Stress disarm {round}" : null);
                });

                var externalTask = Task.Run(() =>
                {
                    gate.Wait();
                    if (spinB > 0)
                        Thread.SpinWait(spinB);

                    if ((round % 5) == 0)
                        settings.ResetSettings();
                    else
                        settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = startArmed });
                });

                gate.Set();
                await Task.WhenAll(engineTask, externalTask).WaitAsync(TimeSpan.FromSeconds(5));
                await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));

                var isArmed = engine.IsArmed;
                var snapArmed = engine.GetStatusSnapshot().Armed;
                var storeArmed = settings.GetSettings().TriggersArmed;
                Assert.True(
                    isArmed == snapArmed && isArmed == storeArmed,
                    $"Round {round}: permanent split-brain (IsArmed={isArmed}, SnapArmed={snapArmed}, StoreArmed={storeArmed}).");
            }

            Assert.True(Volatile.Read(ref lastSerializedLen) > 0);
        }
    }

    [Fact]
    public async Task ConcurrentDuplicateSetArmedAndSetArmedFalseRacingTrigger_NeverDropNotifications()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(CreateTriggeredWorkflow());

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

        var armedLogs = 0;
        var disarmLogs = 0;
        var armedEvents = 0;
        var disarmEvents = 0;

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(
            runner,
            repo,
            registry,
            gw,
            settings: settings,
            onLog: (_, msg) =>
            {
                if (msg.Contains("Workflow triggers ARMED", StringComparison.Ordinal))
                    Interlocked.Increment(ref armedLogs);
                else if (msg.Contains("Workflow triggers DISARMED", StringComparison.Ordinal))
                    Interlocked.Increment(ref disarmLogs);
            },
            autoStart: false);

        engine.StateChanged += snap =>
        {
            if (snap.Armed)
                Interlocked.Increment(ref armedEvents);
            else
                Interlocked.Increment(ref disarmEvents);
        };

        var trackedEngine = new TrackingTriggerEngine(engine);
        using var coordinator = new EmergencyStopCoordinator(runner, settings, trackedEngine);

        // Sub-test A (Probe8A): 200 rounds of concurrent SetArmed(true) + SetArmed(true) from disarmed state.
        for (var round = 0; round < 200; round++)
        {
            engine.SetArmed(false);
            Interlocked.Exchange(ref armedLogs, 0);
            Interlocked.Exchange(ref armedEvents, 0);

            using var gate = new ManualResetEventSlim(false);
            var spin = (round % 9) * 15;

            var t1 = Task.Run(() =>
            {
                gate.Wait();
                engine.SetArmed(true);
            });
            var t2 = Task.Run(() =>
            {
                gate.Wait();
                if (spin > 0)
                    Thread.SpinWait(spin);
                engine.SetArmed(true);
            });

            gate.Set();
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(engine.IsArmed, $"Probe8A round {round}: IsArmed was false.");
            Assert.True(engine.GetStatusSnapshot().Armed, $"Probe8A round {round}: StatusSnapshot.Armed was false.");
            Assert.True(settings.GetSettings().TriggersArmed, $"Probe8A round {round}: Settings.TriggersArmed was false.");
            Assert.Equal(1, Volatile.Read(ref armedLogs));
            Assert.Equal(1, Volatile.Read(ref armedEvents));
        }

        // Sub-test B (Probe8B): 200 rounds of SetArmed(false, ...) racing EmergencyStopCoordinator.Trigger(...) from armed state.
        for (var round = 0; round < 200; round++)
        {
            engine.SetArmed(true);
            Interlocked.Exchange(ref disarmLogs, 0);
            Interlocked.Exchange(ref disarmEvents, 0);

            using var gate = new ManualResetEventSlim(false);
            var spin = (round % 11) * 15;
            var sameReason = (round & 1) == 0;
            var stopReason = sameReason ? "Manual disarm" : $"Emergency stop {round}";

            var t1 = Task.Run(() =>
            {
                gate.Wait();
                engine.SetArmed(false, "Manual disarm");
            });
            var t2 = Task.Run(() =>
            {
                gate.Wait();
                if (spin > 0)
                    Thread.SpinWait(spin);
                coordinator.Trigger(stopReason);
            });

            gate.Set();
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));
            await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));

            Assert.False(engine.IsArmed, $"Probe8B round {round}: IsArmed stayed true.");
            Assert.False(engine.GetStatusSnapshot().Armed, $"Probe8B round {round}: StatusSnapshot.Armed stayed true.");
            Assert.False(settings.GetSettings().TriggersArmed, $"Probe8B round {round}: Settings.TriggersArmed stayed true.");
            if (sameReason)
            {
                Assert.Equal(1, Volatile.Read(ref disarmLogs));
                Assert.Equal(1, Volatile.Read(ref disarmEvents));
            }
            else
            {
                Assert.InRange(Volatile.Read(ref disarmLogs), 1, 2);
                Assert.InRange(Volatile.Read(ref disarmEvents), 1, 2);
            }
        }

        // Sub-test C (Probe8C): 200 rounds of concurrent SetArmed(false, "Manual") + SetArmed(false, "Manual") from armed state.
        for (var round = 0; round < 200; round++)
        {
            engine.SetArmed(true);
            Interlocked.Exchange(ref disarmLogs, 0);
            Interlocked.Exchange(ref disarmEvents, 0);

            using var gate = new ManualResetEventSlim(false);
            var spin = (round % 9) * 15;

            var t1 = Task.Run(() =>
            {
                gate.Wait();
                engine.SetArmed(false, "Manual");
            });
            var t2 = Task.Run(() =>
            {
                gate.Wait();
                if (spin > 0)
                    Thread.SpinWait(spin);
                engine.SetArmed(false, "Manual");
            });

            gate.Set();
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(engine.IsArmed, $"Probe8C round {round}: IsArmed stayed true.");
            Assert.False(engine.GetStatusSnapshot().Armed, $"Probe8C round {round}: StatusSnapshot.Armed stayed true.");
            Assert.False(settings.GetSettings().TriggersArmed, $"Probe8C round {round}: Settings.TriggersArmed stayed true.");
            Assert.Equal(1, Volatile.Read(ref disarmLogs));
            Assert.Equal(1, Volatile.Read(ref disarmEvents));
        }
    }

    [Fact]
    public async Task SupersededSyncLastDecrementer_ReconcilesExternalTriggersArmedToggle_WithoutSplitBrain()
    {
        // Part A: 3-way overlap — Thread 1 SetArmed(false) is superseded inside SyncArmedSettingToStore
        // by Thread 2 EmergencyStopCoordinator.Trigger("Stop") (causing SyncArmedSettingToStore to return
        // SupersededOrDisposed), while Thread 3 issues external UpdateSettings(TriggersArmed = true).
        // Even when Thread 1 is the last decrementer (1 -> 0), it must reconcile without split-brain.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

            EmergencyStopCoordinator? coordinatorRef = null;
            var injectNextRound = 0;
            TaskCompletionSource<bool>? triggerFired = null;
            TaskCompletionSource<bool>? disarmStateSeen = null;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onAfterGetSettings: snap =>
                {
                    if (snap.TriggersArmed && Interlocked.CompareExchange(ref injectNextRound, 0, 1) == 1)
                    {
                        coordinatorRef!.Trigger("Superseding emergency stop");
                        Volatile.Read(ref triggerFired)?.TrySetResult(true);
                    }

                    return snap;
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);
            var trackedEngine = new TrackingTriggerEngine(engine);
            using var coordinator = new EmergencyStopCoordinator(runner, innerStore, trackedEngine);
            coordinatorRef = coordinator;

            engine.StateChanged += snap =>
            {
                if (!snap.Armed)
                    Volatile.Read(ref disarmStateSeen)?.TrySetResult(true);
            };

            for (var round = 0; round < 200; round++)
            {
                engine.SetArmed(true);
                Assert.True(engine.IsArmed);
                Assert.True(innerStore.GetSettings().TriggersArmed);

                var roundTriggerFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var roundDisarmStateSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref triggerFired, roundTriggerFired);
                Volatile.Write(ref disarmStateSeen, roundDisarmStateSeen);
                Volatile.Write(ref injectNextRound, 1);

                var waitForDisarmEvent = (round & 1) == 1;
                var spin = (round % 11) * 20;

                var t1 = Task.Run(() => engine.SetArmed(false, $"Manual disarm {round}"));
                var t3 = Task.Run(async () =>
                {
                    try
                    {
                        await roundTriggerFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        Assert.Fail($"Round {round}: triggerFired did not signal.");
                    }

                    if (waitForDisarmEvent)
                    {
                        try
                        {
                            await roundDisarmStateSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        }
                        catch (TimeoutException)
                        {
                            Assert.Fail($"Round {round}: CompleteDisarm StateChanged did not signal.");
                        }
                    }
                    else if (spin > 0)
                    {
                        Thread.SpinWait(spin);
                    }

                    innerStore.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = true });
                });

                await Task.WhenAll(t1, t3).WaitAsync(TimeSpan.FromSeconds(10));
                await trackedEngine.WaitForPendingDisarmsAsync(TimeSpan.FromSeconds(5));

                var isArmed = engine.IsArmed;
                var snapArmed = engine.GetStatusSnapshot().Armed;
                var storeArmed = innerStore.GetSettings().TriggersArmed;
                Assert.Equal(isArmed, snapArmed);
                Assert.Equal(isArmed, storeArmed);
                Assert.Equal(isArmed, engine.HasActiveChatTriggers);
                Assert.Equal(isArmed, engine.GetActiveHotkeys().Length > 0);
                if (waitForDisarmEvent)
                {
                    Assert.True(isArmed, $"Round {round}: permanent split-brain after superseded sync decrement.");
                    Assert.True(snapArmed);
                    Assert.True(storeArmed);
                }
            }
        }

        // Part B: Overlapping CompleteDisarm #1 + CompleteDisarm #2 + external UpdateSettings(TriggersArmed = true)
        // must never strand _externalSettingsDirty when a superseded CompleteDisarm is the last decrementer.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);

            for (var round = 0; round < 150; round++)
            {
                engine.SetArmed(true);
                using var gate = new ManualResetEventSlim(false);
                var spin2 = (round % 9) * 15;
                var spin3 = ((round + 4) % 9) * 20;

                var t1 = Task.Run(() =>
                {
                    gate.Wait();
                    var tok1 = engine.RequestDisarmImmediate();
                    engine.CompleteDisarm($"Stop1-{round}", tok1);
                });
                var t2 = Task.Run(() =>
                {
                    gate.Wait();
                    if (spin2 > 0)
                        Thread.SpinWait(spin2);
                    var tok2 = engine.RequestDisarmImmediate();
                    engine.CompleteDisarm($"Stop2-{round}", tok2);
                });
                var t3 = Task.Run(() =>
                {
                    gate.Wait();
                    if (spin3 > 0)
                        Thread.SpinWait(spin3);
                    settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = true });
                });

                gate.Set();
                await Task.WhenAll(t1, t2, t3).WaitAsync(TimeSpan.FromSeconds(10));

                var isArmed = engine.IsArmed;
                Assert.Equal(isArmed, engine.GetStatusSnapshot().Armed);
                Assert.Equal(isArmed, settings.GetSettings().TriggersArmed);
                Assert.Equal(isArmed, engine.HasActiveChatTriggers);
                Assert.Equal(isArmed, engine.GetActiveHotkeys().Length > 0);
            }
        }

        // Part C: Store-error preservation — when an unsuperseded SetArmed(false) or CompleteDisarm encounters
        // a throwing store, it must not throw, must preserve authoritative in-memory disarmed state, and must
        // not trigger a spurious reconcile loop against the failing store.
        {
            var repo = new WorkflowRepository(_tempDir);
            repo.Save(CreateTriggeredWorkflow());

            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
            var innerStore = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

            var throwOnDisarmWrite = 0;
            var errorThrown = 0;
            var getSettingsAfterError = 0;

            var hookedStore = new HookedPluginSettingsStore(
                innerStore,
                onBeforeUpdate: update =>
                {
                    if (update.TriggersArmed == false && Interlocked.CompareExchange(ref throwOnDisarmWrite, 0, 1) == 1)
                    {
                        // Simulate a concurrent external settings notification setting _externalSettingsDirty = 1
                        // while _pendingSettingsSyncCount == 1 before the store write fails.
                        RunOnDedicatedThread(() => innerStore.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 39099 }));

                        Volatile.Write(ref errorThrown, 1);
                        throw new InvalidOperationException("Simulated settings write failure");
                    }
                },
                onAfterGetSettings: snap =>
                {
                    if (Volatile.Read(ref errorThrown) == 1)
                        Interlocked.Increment(ref getSettingsAfterError);
                    return snap;
                });

            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore, autoStart: false);

            engine.SetArmed(true);
            Assert.True(engine.IsArmed);
            Assert.True(innerStore.GetSettings().TriggersArmed);

            Volatile.Write(ref throwOnDisarmWrite, 1);
            var status = engine.SetArmed(false, "Manual disarm with store error");

            Assert.Equal(1, Volatile.Read(ref errorThrown));
            Assert.False(status.Armed);
            Assert.False(engine.IsArmed);
            Assert.False(engine.GetStatusSnapshot().Armed);
            Assert.Equal(0, Volatile.Read(ref getSettingsAfterError));

            // Also verify CompleteDisarm with unsuperseded StoreError does not throw or trigger spurious reconcile.
            Volatile.Write(ref errorThrown, 0);
            Volatile.Write(ref getSettingsAfterError, 0);
            engine.SetArmed(true);
            Assert.True(engine.IsArmed);

            var token = engine.RequestDisarmImmediate();
            Volatile.Write(ref throwOnDisarmWrite, 1);
            engine.CompleteDisarm("Emergency stop with store error", token);

            Assert.Equal(1, Volatile.Read(ref errorThrown));
            Assert.False(engine.IsArmed);
            Assert.False(engine.GetStatusSnapshot().Armed);
            // CompleteDisarm Phase 1 catches its write error, then Phase 2 SyncArmedSettingToStore calls GetSettings
            // once (and updates TriggersArmed = false cleanly since throwOnDisarmWrite was one-shot). Now test
            // throwing on BOTH Phase 1 and Phase 2 so Phase 2 ends with StoreError:
            Volatile.Write(ref errorThrown, 0);
            Volatile.Write(ref getSettingsAfterError, 0);
            engine.SetArmed(true);
            Assert.True(engine.IsArmed);

            var alwaysThrowPhase2 = 0;
            var phase2ErrorThrown = 0;
            var phase2GetAfterError = 0;
            var innerStore2 = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });
            var hookedStore2 = new HookedPluginSettingsStore(
                innerStore2,
                onBeforeUpdate: update =>
                {
                    if (update.TriggersArmed == false && Volatile.Read(ref alwaysThrowPhase2) == 1)
                    {
                        var count = Interlocked.Increment(ref phase2ErrorThrown);
                        if (count == 2)
                        {
                            RunOnDedicatedThread(() => innerStore2.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 39100 }));
                        }

                        throw new InvalidOperationException("Simulated persistent settings write failure");
                    }
                },
                onAfterGetSettings: snap =>
                {
                    if (Volatile.Read(ref phase2ErrorThrown) >= 2)
                        Interlocked.Increment(ref phase2GetAfterError);
                    return snap;
                });

            using var engine2 = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: hookedStore2, autoStart: false);
            engine2.SetArmed(true);
            var token2 = engine2.RequestDisarmImmediate();
            Volatile.Write(ref alwaysThrowPhase2, 1);
            engine2.CompleteDisarm("CompleteDisarm persistent store error", token2);

            Assert.Equal(2, Volatile.Read(ref phase2ErrorThrown));
            Assert.False(engine2.IsArmed);
            Assert.False(engine2.GetStatusSnapshot().Armed);
            Assert.Equal(0, Volatile.Read(ref phase2GetAfterError));
        }
    }

    [Fact]
    public async Task SetWorkflowEnabled_Toggle_EmitsSingleStateChangedEvent()
    {
        var repo = new WorkflowRepository(_tempDir);
        var wf = CreateTriggeredWorkflow("wf-toggle") with { TriggersEnabled = false };
        repo.Save(wf);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true } };
        var settings = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { DisarmTriggersOnEmergencyStop = true });

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);
        using var peerEngine = new WorkflowTriggerEngine(runner, repo, registry, gw, settings: settings, autoStart: false);

        var eventsGate = new object();
        var events = new List<TriggerStatusSnapshot>();
        using var externalRebuildSeen = new ManualResetEventSlim(false);
        using var peerRebuildSeen = new ManualResetEventSlim(false);

        engine.StateChanged += snap =>
        {
            lock (eventsGate)
                events.Add(snap);
            externalRebuildSeen.Set();
        };
        peerEngine.StateChanged += _ => peerRebuildSeen.Set();

        // Toggle false -> true: must emit exactly 1 StateChanged event (no delayed OnRepositoryChanged echo).
        peerRebuildSeen.Reset();
        var enabledSnap = engine.SetWorkflowEnabled("wf-toggle", true);
        await Task.Delay(150);

        Assert.True(enabledSnap.Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        lock (eventsGate)
        {
            Assert.Single(events);
            Assert.True(events[0].Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        }
        Assert.True(peerRebuildSeen.Wait(TimeSpan.FromSeconds(5)), "Peer engine did not receive OnRepositoryChanged.");
        Assert.True(peerEngine.GetStatusSnapshot().Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);

        // Toggle true -> false: must emit exactly 1 StateChanged event (no delayed OnRepositoryChanged echo).
        lock (eventsGate)
            events.Clear();
        peerRebuildSeen.Reset();

        var disabledSnap = engine.SetWorkflowEnabled("wf-toggle", false);
        await Task.Delay(150);

        Assert.False(disabledSnap.Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        lock (eventsGate)
        {
            Assert.Single(events);
            Assert.False(events[0].Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        }
        Assert.True(peerRebuildSeen.Wait(TimeSpan.FromSeconds(5)), "Peer engine did not receive OnRepositoryChanged.");
        Assert.False(peerEngine.GetStatusSnapshot().Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);

        // External repository save (e.g. Web Studio) must still invoke OnRepositoryChanged normally.
        lock (eventsGate)
            events.Clear();
        externalRebuildSeen.Reset();

        var latest = repo.Get("wf-toggle")!;
        repo.Save(latest with { TriggersEnabled = true });

        Assert.True(externalRebuildSeen.Wait(TimeSpan.FromSeconds(5)), "External repository save did not trigger OnRepositoryChanged.");
        await Task.Delay(50);

        Assert.True(engine.GetStatusSnapshot().Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        lock (eventsGate)
        {
            Assert.Single(events);
            Assert.True(events[0].Workflows.Single(w => w.WorkflowId == "wf-toggle").TriggersEnabled);
        }
    }

    private static void RunOnDedicatedThread(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        })
        {
            IsBackground = true
        };

        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Dedicated test helper thread did not complete within 5 seconds.");

        captured?.Throw();
    }

    private sealed class HookedPluginSettingsStore(
        InMemoryPluginSettingsStore inner,
        Action<PluginSettingsUpdate>? onBeforeUpdate = null,
        Func<PluginSettingsSnapshot, PluginSettingsSnapshot>? onAfterGetSettings = null,
        Action<PluginSettingsUpdate, PluginSettingsSnapshot>? onAfterUpdate = null) : IPluginSettingsStore
    {
        public event Action<PluginSettingsSnapshot>? SettingsChanged
        {
            add => inner.SettingsChanged += value;
            remove => inner.SettingsChanged -= value;
        }

        public PluginSettingsSnapshot GetSettings()
        {
            var snap = inner.GetSettings();
            return onAfterGetSettings is not null ? onAfterGetSettings(snap) : snap;
        }

        public PluginSettingsSnapshot UpdateSettings(PluginSettingsUpdate update)
        {
            onBeforeUpdate?.Invoke(update);
            var result = inner.UpdateSettings(update);
            onAfterUpdate?.Invoke(update, result);
            return result;
        }

        public PluginSettingsSnapshot ResetSettings() => inner.ResetSettings();
    }

    private sealed class TrackingTriggerEngine(ITriggerEngine inner) : ITriggerEngine
    {
        private readonly object _gate = new();
        private int _inFlightDisarms;
        private TaskCompletionSource<bool>? _drained;

        public event Action<TriggerStatusSnapshot>? StateChanged
        {
            add => inner.StateChanged += value;
            remove => inner.StateChanged -= value;
        }

        public event Action<TriggerFiredEvent>? TriggerFired
        {
            add => inner.TriggerFired += value;
            remove => inner.TriggerFired -= value;
        }

        public bool IsArmed => inner.IsArmed;
        public bool HasActiveChatTriggers => inner.HasActiveChatTriggers;
        public TriggerStatusSnapshot GetStatusSnapshot() => inner.GetStatusSnapshot();
        public ActiveHotkeyBinding[] GetActiveHotkeys() => inner.GetActiveHotkeys();
        public TriggerStatusSnapshot SetArmed(bool armed, string? reason = null) => inner.SetArmed(armed, reason);
        public void Disarm(string reason) => inner.Disarm(reason);

        public long RequestDisarmImmediate()
        {
            lock (_gate)
                _inFlightDisarms++;

            try
            {
                return inner.RequestDisarmImmediate();
            }
            catch
            {
                MarkCompleteDisarmFinished();
                throw;
            }
        }

        public void CompleteDisarm(string reason, long disarmToken)
        {
            try
            {
                inner.CompleteDisarm(reason, disarmToken);
            }
            finally
            {
                MarkCompleteDisarmFinished();
            }
        }

        public TriggerStatusSnapshot SetWorkflowEnabled(string workflowId, bool enabled)
            => inner.SetWorkflowEnabled(workflowId, enabled);

        public void EnqueueChatEvent(ChatTriggerEvent evt) => inner.EnqueueChatEvent(evt);
        public void EnqueueHotkeyEvent(HotkeyTriggerEvent evt) => inner.EnqueueHotkeyEvent(evt);

        public Task WaitForPendingDisarmsAsync(TimeSpan timeout)
        {
            TaskCompletionSource<bool> waitTcs;
            lock (_gate)
            {
                if (_inFlightDisarms == 0)
                    return Task.CompletedTask;

                waitTcs = _drained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return waitTcs.Task.WaitAsync(timeout);
        }

        private void MarkCompleteDisarmFinished()
        {
            TaskCompletionSource<bool>? toSignal = null;
            lock (_gate)
            {
                if (_inFlightDisarms > 0)
                    _inFlightDisarms--;

                if (_inFlightDisarms == 0 && _drained is not null)
                {
                    toSignal = _drained;
                    _drained = null;
                }
            }

            toSignal?.TrySetResult(true);
        }
    }
}
