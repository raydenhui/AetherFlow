using System.Collections.Concurrent;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Diagnostics;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowRunnerLogLevelTests : IDisposable
{
    private readonly string _tempDir;

    public WorkflowRunnerLogLevelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-loglevel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races on teardown.
        }
    }

    [Fact]
    public async Task WorkflowRunner_DefaultInfoLevel_DropsDebugWhileKeepingInfoWarnAndError()
    {
        var registry = CreateRegistryWithDebugNode();
        var gw = new FakeGameGateway();
        using var history = new ExecutionHistoryStore(Path.Combine(_tempDir, "hist-info"), persistEnabled: true, maxRecords: 20);
        using var runner = new WorkflowRunner(registry, gw, historyStore: history);

        Assert.Equal("INFO", runner.LogLevel);

        var pushed = new ConcurrentQueue<RunLogEntry>();
        runner.LogAdded += pushed.Enqueue;

        var wf = BuildMultiLevelLogWorkflow();
        await runner.StartAsync(wf);
        await history.FlushAsync();

        var recent = runner.RecentLogs;
        Assert.DoesNotContain(recent, l => string.Equals(l.Level, "DEBUG", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pushed, l => string.Equals(l.Level, "DEBUG", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(recent, l => l.Level == "INFO" && l.Message == "info-msg");
        Assert.Contains(recent, l => l.Level == "WARN" && l.Message == "warn-msg");
        Assert.Contains(recent, l => l.Level == "ERROR" && l.Message == "error-msg");

        var summaries = history.GetSummaries();
        Assert.Single(summaries);
        var detail = await history.GetDetailAsync(summaries[0].RunId);
        Assert.NotNull(detail);
        Assert.DoesNotContain(detail!.Logs, l => string.Equals(l.Level, "DEBUG", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(detail.Logs, l => l.Level == "INFO" && l.Message == "info-msg");
    }

    [Fact]
    public async Task WorkflowRunner_DebugLevel_EmitsExplicitDebugAndVerboseNodeTransitions()
    {
        var registry = CreateRegistryWithDebugNode();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, logLevel: "debug");

        Assert.Equal("DEBUG", runner.LogLevel);

        var wf = BuildMultiLevelLogWorkflow();
        await runner.StartAsync(wf);

        var logs = runner.RecentLogs;
        Assert.Contains(logs, l => l.Level == "DEBUG" && l.Message == "debug-msg");
        Assert.Contains(logs, l => l.Level == "DEBUG" && l.NodeId == "n-info" && l.Message.Contains("core.log", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message == "info-msg");
        Assert.Contains(logs, l => l.Level == "WARN" && l.Message == "warn-msg");
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message == "error-msg");
    }

    [Fact]
    public async Task WorkflowRunner_WarnLevel_DropsDebugAndInfoWhileKeepingWarnAndError()
    {
        var registry = CreateRegistryWithDebugNode();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, logLevel: "WARN");

        Assert.Equal("WARN", runner.LogLevel);

        var wf = BuildMultiLevelLogWorkflow();
        await runner.StartAsync(wf);

        var logs = runner.RecentLogs;
        Assert.DoesNotContain(logs, l => string.Equals(l.Level, "DEBUG", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs, l => string.Equals(l.Level, "INFO", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logs, l => l.Level == "WARN" && l.Message == "warn-msg");
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message == "error-msg");
    }

    [Fact]
    public async Task WorkflowRunner_WarnLevel_NeverSuppressesSafetyPauseStopOrWatchdogLogs()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        var clock = new ManualTimeProvider();
        using var runner = new WorkflowRunner(registry, gw, time: clock, logLevel: "WARN");

        // 1. Pause with forceLog: true (both WARN and INFO levels) + Stop always emit under WARN.
        var waitWf = new WorkflowGraph
        {
            Id = "wf-safety-logs",
            Name = "Safety Logs Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "l", Type = "core.log", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("INFO"), ["message"] = WorkflowValue.FromString("suppressed-info") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }
            ]
        };

        runner.SetBreakpoints(["l"]);
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "l")
                pausedTcs.TrySetResult(true);
        };

        var runTask = runner.StartAsync(waitWf);
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.Pause("Safety Supervisor: player unconscious", logLevel: "WARN", forceLog: true);
        runner.Pause("Forced safety notice", logLevel: "INFO", forceLog: true);
        runner.Stop("Emergency Stop hotkey triggered (Ctrl+Shift+Backspace)");
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        var logs = runner.RecentLogs;
        Assert.DoesNotContain(logs, l => l.Message == "suppressed-info");
        Assert.Contains(logs, l => l.Level == "WARN" && l.Message == "Safety Supervisor: player unconscious");
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message == "Forced safety notice");
        Assert.Contains(logs, l => l.Level == "WARN" && l.Message.Contains("Emergency Stop hotkey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkflowRunner_WarnLevel_NeverSuppressesStuckWatchdogPauseLog()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway { AutoOpenInteractAddons = false };
        using var runner = new WorkflowRunner(registry, gw, stuckWatchdogThreshold: 5, logLevel: "WARN");

        var loopWf = new WorkflowGraph
        {
            Id = "wf-watchdog-warn",
            Name = "Watchdog Warn Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "loop",
                    Type = "core.while",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("true"),
                        ["maxIterations"] = WorkflowValue.FromInt(20)
                    }
                },
                new WorkflowNode
                {
                    Id = "interact",
                    Type = "game.interactNpc",
                    Label = "Interact Stuck NPC",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                        ["expectedAddon"] = WorkflowValue.FromString(string.Empty),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "loop", FromPort = "exec.body", ToNode = "interact", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "interact", FromPort = "exec.out", ToNode = "loop", ToPort = "exec.in" }
            ]
        };

        var watchdogPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused &&
                snap.StatusReason is not null &&
                snap.StatusReason.Contains("Safety Watchdog", StringComparison.Ordinal))
            {
                watchdogPaused.TrySetResult(true);
            }
        };

        var runTask = runner.StartAsync(loopWf);
        await watchdogPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runner.Stop("Cleanup after watchdog check");
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(runner.RecentLogs, l => l.Level == "WARN" && l.Message.Contains("Safety Watchdog", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkflowRunner_SetLogLevelLiveMidRun_TakesEffectImmediatelyWithoutRestart()
    {
        var registry = CreateRegistryWithDebugNode();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, logLevel: "WARN");

        var wf = new WorkflowGraph
        {
            Id = "wf-live-switch",
            Name = "Live Switch Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "before",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("INFO"),
                        ["message"] = WorkflowValue.FromString("before-switch-info")
                    }
                },
                new WorkflowNode
                {
                    Id = "after-debug",
                    Type = "test.debugLog",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["message"] = WorkflowValue.FromString("after-switch-debug")
                    }
                },
                new WorkflowNode
                {
                    Id = "after-info",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("INFO"),
                        ["message"] = WorkflowValue.FromString("after-switch-info")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "before", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "before", FromPort = "exec.out", ToNode = "after-debug", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "after-debug", FromPort = "exec.out", ToNode = "after-info", ToPort = "exec.in" }
            ]
        };

        runner.SetBreakpoints(["after-debug"]);
        var pausedAtBreakpoint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "after-debug")
                pausedAtBreakpoint.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);
        await pausedAtBreakpoint.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Before live switch: WARN suppressed "before-switch-info".
        Assert.DoesNotContain(runner.RecentLogs, l => l.Message == "before-switch-info");

        // Switch live to DEBUG and resume the same run without restarting.
        runner.SetLogLevel("DEBUG");
        Assert.Equal("DEBUG", runner.LogLevel);
        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        var logs = runner.RecentLogs;
        Assert.DoesNotContain(logs, l => l.Message == "before-switch-info");
        Assert.Contains(logs, l => l.Level == "DEBUG" && l.Message == "after-switch-debug");
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message == "after-switch-info");

        // Invalid values normalize cleanly back to INFO.
        runner.SetLogLevel("TRACE");
        Assert.Equal("INFO", runner.LogLevel);
        runner.SetLogLevel(null);
        Assert.Equal("INFO", runner.LogLevel);
    }

    [Fact]
    public async Task WorkflowRunner_AppendLog_NormalizesAliasesPaddedNullAndUnknownLevelsAcrossAllSinks()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var history = new ExecutionHistoryStore(Path.Combine(_tempDir, "hist-norm"), persistEnabled: true, maxRecords: 20);
        using var runner = new WorkflowRunner(registry, gw, historyStore: history, logLevel: "INFO");

        var pushed = new ConcurrentQueue<RunLogEntry>();
        runner.LogAdded += pushed.Enqueue;

        var wf = new WorkflowGraph
        {
            Id = "wf-norm-levels",
            Name = "Normalized Levels Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n-warning",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("warning"),
                        ["message"] = WorkflowValue.FromString("alias-warning")
                    }
                },
                new WorkflowNode
                {
                    Id = "n-padded",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("  warn  "),
                        ["message"] = WorkflowValue.FromString("padded-warn")
                    }
                },
                new WorkflowNode
                {
                    Id = "n-unknown",
                    Type = "core.log",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["level"] = WorkflowValue.FromString("UNKNOWN"),
                        ["message"] = WorkflowValue.FromString("unknown-level")
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n-warning", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n-warning", FromPort = "exec.out", ToNode = "n-padded", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n-padded", FromPort = "exec.out", ToNode = "n-unknown", ToPort = "exec.in" }
            ]
        };

        runner.SetBreakpoints(["n-unknown"]);
        var pausedAtUnknown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snap =>
        {
            if (snap.Status == RunStatus.Paused && snap.ActiveNodeId == "n-unknown")
                pausedAtUnknown.TrySetResult(true);
        };

        var runTask = runner.StartAsync(wf);
        await pausedAtUnknown.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.Pause("pause-with-null-level", logLevel: null!, forceLog: false);
        runner.Pause("pause-with-warning-alias", logLevel: "warning", forceLog: true);
        runner.Resume();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await history.FlushAsync();

        var summaries = history.GetSummaries();
        Assert.Single(summaries);
        var detail = await history.GetDetailAsync(summaries[0].RunId);
        Assert.NotNull(detail);

        IReadOnlyList<RunLogEntry>[] allSinks = [runner.RecentLogs, pushed.ToArray(), detail!.Logs];
        foreach (var sink in allSinks)
        {
            Assert.All(sink, e =>
            {
                Assert.NotNull(e.Level);
                Assert.Contains(e.Level, new[] { "DEBUG", "INFO", "WARN", "ERROR" });
            });

            var warningEntry = Assert.Single(sink, e => e.Message == "alias-warning");
            Assert.Equal("WARN", warningEntry.Level);
            Assert.True(LogLevelFilter.MatchesFilter(warningEntry.Level, warningEntry.NodeId, warningEntry.Message, "WARN", ""));

            var paddedEntry = Assert.Single(sink, e => e.Message == "padded-warn");
            Assert.Equal("WARN", paddedEntry.Level);
            Assert.True(LogLevelFilter.MatchesFilter(paddedEntry.Level, paddedEntry.NodeId, paddedEntry.Message, "WARN", ""));

            var unknownEntry = Assert.Single(sink, e => e.Message == "unknown-level");
            Assert.Equal("INFO", unknownEntry.Level);
            Assert.True(LogLevelFilter.MatchesFilter(unknownEntry.Level, unknownEntry.NodeId, unknownEntry.Message, "INFO", ""));

            var nullPauseEntry = Assert.Single(sink, e => e.Message == "pause-with-null-level");
            Assert.Equal("INFO", nullPauseEntry.Level);
            Assert.True(LogLevelFilter.MatchesFilter(nullPauseEntry.Level, nullPauseEntry.NodeId, nullPauseEntry.Message, "INFO", ""));

            var warningPauseEntry = Assert.Single(sink, e => e.Message == "pause-with-warning-alias");
            Assert.Equal("WARN", warningPauseEntry.Level);
            Assert.True(LogLevelFilter.MatchesFilter(warningPauseEntry.Level, warningPauseEntry.NodeId, warningPauseEntry.Message, "WARN", ""));
        }
    }

    private static BuiltInNodeRegistry CreateRegistryWithDebugNode()
    {
        var registry = new BuiltInNodeRegistry();
        registry.Register(new DebugLogTestNodeHandler());
        return registry;
    }

    private static WorkflowGraph BuildMultiLevelLogWorkflow() => new()
    {
        Id = "wf-levels",
        Name = "Multi-Level Logs",
        Nodes =
        [
            new WorkflowNode { Id = "s", Type = "core.start" },
            new WorkflowNode
            {
                Id = "n-debug",
                Type = "test.debugLog",
                Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("debug-msg") }
            },
            new WorkflowNode
            {
                Id = "n-info",
                Type = "core.log",
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("info-msg")
                }
            },
            new WorkflowNode
            {
                Id = "n-warn",
                Type = "core.log",
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("WARN"),
                    ["message"] = WorkflowValue.FromString("warn-msg")
                }
            },
            new WorkflowNode
            {
                Id = "n-err",
                Type = "core.log",
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("ERROR"),
                    ["message"] = WorkflowValue.FromString("error-msg")
                }
            }
        ],
        Edges =
        [
            new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "n-debug", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e2", FromNode = "n-debug", FromPort = "exec.out", ToNode = "n-info", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e3", FromNode = "n-info", FromPort = "exec.out", ToNode = "n-warn", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e4", FromNode = "n-warn", FromPort = "exec.out", ToNode = "n-err", ToPort = "exec.in" }
        ]
    };

    private sealed class DebugLogTestNodeHandler : INodeHandler
    {
        public string TypeId => "test.debugLog";

        public NodeDefinition Definition { get; } = new(
            TypeId: "test.debugLog",
            DisplayName: "Debug Log",
            Category: "Test",
            Description: "Emits a DEBUG log message for runner log-level filtering tests.",
            AccentColor: "#64748b",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs: [new PortDefinition("exec.out", "Out")],
            Parameters: [new ParameterDefinition("message", "Message", ParameterFieldType.String, WorkflowValue.FromString("debug"))]);

        public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
        {
            var msg = await ctx.GetStringParamAsync("message", "debug", ct).ConfigureAwait(false);
            ctx.Log("DEBUG", msg);
            return NodeResult.Next("exec.out");
        }
    }
}
