using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class MainThreadIsolationContractTests
{
    [Fact]
    public async Task DispatchAsync_ContinuationsNeverExecuteOnFakeMainThread()
    {
        using var dispatcher = new MainThreadMicroDispatcher(maxQueueCapacity: 256, time: new ManualTimeProvider());
        using var drainTrigger = new ManualResetEventSlim(false);
        using var drainDone = new ManualResetEventSlim(false);
        using var stopCts = new CancellationTokenSource();

        var mainThreadId = -1;
        using var mainThreadReady = new ManualResetEventSlim(false);

        var fakeMainThread = new Thread(() =>
        {
            mainThreadId = Environment.CurrentManagedThreadId;
            mainThreadReady.Set();

            while (!stopCts.IsCancellationRequested)
            {
                try
                {
                    drainTrigger.Wait(stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                drainTrigger.Reset();
                dispatcher.Drain(maxOps: 10, maxBudgetMs: 100.0);
                drainDone.Set();
            }
        })
        {
            IsBackground = true,
            Name = "FakeFFXIVMainThread"
        };

        fakeMainThread.Start();
        Assert.True(mainThreadReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(mainThreadId > 0);

        try
        {
            // Run 100 dispatches where the await continuation is guaranteed to be attached
            // BEFORE Drain() runs on the fake main thread. If TaskCreationOptions.RunContinuationsAsynchronously
            // were removed, TrySetResult would inline the continuation directly on fakeMainThread and fail immediately.
            for (var i = 0; i < 100; i++)
            {
                var capturedDelegateThread = -1;
                var pending = dispatcher.DispatchAsync(() =>
                {
                    capturedDelegateThread = Environment.CurrentManagedThreadId;
                    return i;
                });

                // Attach async/await continuation synchronously before waking the fake main thread.
                var continuationThreadTask = AwaitAndCaptureContinuationThreadAsync(pending);

                drainDone.Reset();
                drainTrigger.Set();
                Assert.True(drainDone.Wait(TimeSpan.FromSeconds(5)));

                var (value, continuationThreadId) = await continuationThreadTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(i, value);
                Assert.Equal(mainThreadId, capturedDelegateThread);
                Assert.NotEqual(mainThreadId, continuationThreadId);
            }
        }
        finally
        {
            stopCts.Cancel();
            fakeMainThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void PluginOnFrameworkUpdateCore_DoesNotCallBroadcastGameStatusOrSerializeJson()
    {
        var pluginSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        var methodMatch = Regex.Match(
            pluginSrc,
            @"private\s+void\s+OnFrameworkUpdateCore\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(methodMatch.Success, "Could not locate OnFrameworkUpdateCore() in Plugin.cs");

        var body = methodMatch.Groups["body"].Value;
        Assert.DoesNotContain("BroadcastGameStatus", body, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowJson.Serialize", body, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonSerializer.Serialize", body, StringComparison.Ordinal);
        Assert.DoesNotContain("_lastGameStatusPushTimestamp", pluginSrc, StringComparison.Ordinal);

        // LocalWebBridge must run BroadcastGameStatus on a background PeriodicTimer and serialize inside BroadcastLoopAsync.
        var bridgeSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Web", "LocalWebBridge.cs"));
        Assert.Contains("new PeriodicTimer(_gameStatusInterval, _time)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("BroadcastLoopAsync", bridgeSrc, StringComparison.Ordinal);

        var broadcastMatch = Regex.Match(
            bridgeSrc,
            @"private\s+void\s+Broadcast\s*\(ServerPushEvent\s+evt\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(broadcastMatch.Success, "Could not locate Broadcast(ServerPushEvent) in LocalWebBridge.cs");
        Assert.DoesNotContain("WorkflowJson.Serialize", broadcastMatch.Groups["body"].Value, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginSettingsBridge_UsesVolatileSnapshotAndCoalescedAsyncSaverOutsideGate()
    {
        var bridgeSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "PluginSettingsBridge.cs"));
        var configSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Configuration.cs"));

        Assert.Contains("CoalescedAsyncSaver", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("Volatile.Read(ref _latestSnapshot)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("Volatile.Read(ref _selectedWorkflowId)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("SetSelectedWorkflowId(", bridgeSrc, StringComparison.Ordinal);

        // Verify SaveClonedConfig releases _gate before calling copy.Save().
        var saveMatch = Regex.Match(
            bridgeSrc,
            @"private\s+void\s+SaveClonedConfig\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(saveMatch.Success, "Expected SaveClonedConfig() in PluginSettingsBridge.cs");
        Assert.Contains("CloneConfigLocked()", saveMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("copy.Save();", saveMatch.Groups["body"].Value, StringComparison.Ordinal);

        // Every public get/set persisted property on Configuration must be copied inside CloneConfigLocked().
        var cloneMatch = Regex.Match(
            bridgeSrc,
            @"private\s+Configuration\s+CloneConfigLocked\s*\(\s*\)\s*=>\s*new\(\)\s*\{(?<body>[\s\S]*?)\n    \};",
            RegexOptions.Singleline);
        Assert.True(cloneMatch.Success, "Expected CloneConfigLocked() in PluginSettingsBridge.cs");
        var cloneBody = cloneMatch.Groups["body"].Value;

        var configProps = Regex.Matches(configSrc, @"public\s+[^\r\n]+\s+(?<name>[A-Za-z0-9_]+)\s*\{\s*get;\s*set;\s*\}")
            .Select(m => m.Groups["name"].Value)
            .ToList();
        Assert.True(configProps.Count >= 30, $"Expected >= 30 persisted properties on Configuration, found {configProps.Count}.");

        foreach (var prop in configProps)
        {
            Assert.Contains($"{prop} =", cloneBody, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MainThreadMicroDispatcher_UsesNonBlockingUnregisterInsteadOfDispose()
    {
        var src = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Runtime", "MainThreadMicroDispatcher.cs"));

        Assert.Contains("private readonly CancellationTokenRegistration _registration;", src, StringComparison.Ordinal);
        Assert.Contains("_registration.Unregister()", src, StringComparison.Ordinal);
        Assert.DoesNotContain("_registration.Dispose()", src, StringComparison.Ordinal);
        Assert.Contains("TaskCreationOptions.RunContinuationsAsynchronously", src, StringComparison.Ordinal);
    }

    [Fact]
    public void EmergencyStop_UnifiedAcrossAllSurfacesAndGlobalSafetySupervisorIsSideEffectFree()
    {
        var pluginSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        var supervisorSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "GlobalSafetySupervisor.cs"));
        var miniSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "MiniHudWindow.cs"));
        var hudSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));
        var bridgeSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Web", "LocalWebBridge.cs"));

        // All 6 stop surfaces must route through EmergencyStopCoordinator.
        Assert.Contains("_emergencyStop.Trigger(", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("_emergencyStop.Trigger(", supervisorSrc, StringComparison.Ordinal);
        Assert.Contains("_emergencyStop.Trigger(", miniSrc, StringComparison.Ordinal);
        Assert.Contains("_emergencyStop.Trigger(", hudSrc, StringComparison.Ordinal);
        Assert.Contains("_emergencyStop.Trigger(", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("_emergencyStop.Trigger(", bridgeSrc, StringComparison.Ordinal);

        // No direct _runner.Stop calls remain in any UI or safety supervisor Emergency Stop surface.
        Assert.DoesNotContain("_runner.Stop(", supervisorSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_runner.Stop(", miniSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_runner.Stop(", hudSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_runner.Stop(", panelsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_runner.Stop(", pluginSrc, StringComparison.Ordinal);

        // GlobalSafetySupervisor must not touch _config, perform logging, save config, or serialize JSON.
        Assert.DoesNotContain("_config.", supervisorSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_log.", supervisorSrc, StringComparison.Ordinal);
        Assert.DoesNotContain(".Save(", supervisorSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowJson.Serialize", supervisorSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("_triggerEngine.Disarm(", pluginSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_BackgroundDispatchPattern_NeverCallsWorkflowResolverOnUiThread()
    {
        var childWf = new WorkflowGraph
        {
            Id = "child-sub",
            Name = "Child Sub",
            Nodes = [new WorkflowNode { Id = "cs", Type = "core.start" }],
            Edges = []
        };
        var parentWf = new WorkflowGraph
        {
            Id = "parent-caller",
            Name = "Parent Caller",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "call",
                    Type = "core.subWorkflow",
                    Config = new Dictionary<string, WorkflowValue>
                    {
                        ["workflowId"] = WorkflowValue.FromString("child-sub")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call", ToPort = "exec.in" }]
        };

        var resolverThreads = new System.Collections.Concurrent.ConcurrentBag<int>();
        var resolver = new ThreadRecordingWorkflowResolver(childWf, resolverThreads);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: resolver);

        var uiThreadId = -1;
        Task? runTask = null;
        using var dispatched = new ManualResetEventSlim(false);

        // Simulate RunnerHudWindow.TryStartSelectedWorkflow from a dedicated non-ThreadPool UI thread.
        var fakeUiThread = new Thread(() =>
        {
            uiThreadId = Environment.CurrentManagedThreadId;
            _ = Task.Run(() =>
            {
                runTask = runner.StartAsync(parentWf);
                dispatched.Set();
            });
        })
        { IsBackground = true };

        fakeUiThread.Start();
        Assert.True(fakeUiThread.Join(TimeSpan.FromSeconds(5)));
        Assert.True(dispatched.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotNull(runTask);
        await runTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.NotEmpty(resolverThreads);
        Assert.All(resolverThreads, tid => Assert.NotEqual(uiThreadId, tid));
    }

    [Fact]
    public void PluginDispose_OrdersGatewayBeforeProducersAndLogLast()
    {
        var pluginSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        var match = Regex.Match(pluginSrc, @"public\s+void\s+Dispose\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(match.Success, "Could not locate Plugin.Dispose()");
        var body = match.Groups["body"].Value;

        var cancelIdx = body.IndexOf("_shutdownCts.Cancel", StringComparison.Ordinal);
        var gatewayIdx = body.IndexOf("_gateway.Dispose", StringComparison.Ordinal);
        var runnerIdx = body.IndexOf("_runner.Dispose", StringComparison.Ordinal);
        var triggerIdx = body.IndexOf("_triggerEngine.Dispose", StringComparison.Ordinal);
        var pollerIdx = body.IndexOf("_statePoller.Dispose", StringComparison.Ordinal);
        var addonIdx = body.IndexOf("_addonIpcHost.Dispose", StringComparison.Ordinal);
        var bridgeIdx = body.IndexOf("_webBridge.Dispose", StringComparison.Ordinal);
        var logIdx = body.IndexOf("_log.Dispose", StringComparison.Ordinal);

        Assert.True(cancelIdx >= 0 && cancelIdx < gatewayIdx);
        Assert.True(gatewayIdx < runnerIdx);
        Assert.True(gatewayIdx < triggerIdx);
        Assert.True(gatewayIdx < pollerIdx);
        Assert.True(gatewayIdx < addonIdx);
        Assert.True(gatewayIdx < bridgeIdx);
        Assert.True(bridgeIdx < logIdx);
        Assert.True(logIdx > body.IndexOf("ECommonsMain.Dispose", StringComparison.Ordinal));
    }

    [Fact]
    public void PluginStartup_LoadsTier1PacksBeforeBroadcastingOnHostReady()
    {
        var pluginSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));

        Assert.Contains("_addonIpcHost.Start(broadcastOnHostReady: false);", pluginSrc, StringComparison.Ordinal);

        var startIdx = pluginSrc.IndexOf("_addonIpcHost.Start(broadcastOnHostReady: false);", StringComparison.Ordinal);
        var reloadIdx = pluginSrc.IndexOf("_packManager.ReloadPacks();", StringComparison.Ordinal);
        var broadcastIdx = pluginSrc.IndexOf("_addonIpcHost.BroadcastHostReady();", StringComparison.Ordinal);

        Assert.True(startIdx >= 0);
        Assert.True(reloadIdx > startIdx);
        Assert.True(broadcastIdx > reloadIdx);
    }

    private sealed class ThreadRecordingWorkflowResolver(
        WorkflowGraph child,
        System.Collections.Concurrent.ConcurrentBag<int> threadIds) : IWorkflowResolver
    {
        public WorkflowGraph? Get(string workflowId)
        {
            threadIds.Add(Environment.CurrentManagedThreadId);
            return string.Equals(workflowId, child.Id, StringComparison.Ordinal) ? child : null;
        }
    }

    private static async Task<(int Value, int ContinuationThreadId)> AwaitAndCaptureContinuationThreadAsync(Task<int> task)
    {
        var value = await task.ConfigureAwait(false);
        return (value, Environment.CurrentManagedThreadId);
    }
}
