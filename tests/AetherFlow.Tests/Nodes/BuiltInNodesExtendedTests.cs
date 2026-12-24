using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class BuiltInNodesExtendedTests
{
    private readonly BuiltInNodeRegistry _registry = new();

    private async Task<RunSnapshot> RunToCompletionAsync(WorkflowGraph graph, FakeGameGateway gw, ManualTimeProvider? time = null)
    {
        using var runner = new WorkflowRunner(_registry, gw, time: time);
        var task = runner.StartAsync(graph);
        if (time is not null)
        {
            for (var i = 0; i < 60 && !task.IsCompleted; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(5);
            }
        }
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        return runner.LatestSnapshot;
    }

    [Fact]
    public async Task WhileLoop_StopsAtMaxIterationsSafetyCap()
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "while-cap",
            Name = "While Cap",
            Variables = new(StringComparer.Ordinal) { ["n"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "w",
                    Type = "core.while",
                    Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("true"), ["maxIterations"] = WorkflowValue.FromInt(3) }
                },
                new WorkflowNode
                {
                    Id = "inc",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("n"), ["expression"] = WorkflowValue.FromString("vars.n + 1") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "w", FromPort = "exec.body", ToNode = "inc", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "inc", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw);
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(3L, snap.Variables["n"].AsInt());
    }

    [Fact]
    public async Task ForLoop_RespectsCustomStepAndIndexVar()
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = "for-step",
            Name = "For Step",
            Variables = new(StringComparer.Ordinal) { ["sum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "f",
                    Type = "core.for",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["from"] = WorkflowValue.FromInt(2),
                        ["to"] = WorkflowValue.FromInt(10),
                        ["step"] = WorkflowValue.FromInt(2),
                        ["indexVar"] = WorkflowValue.FromString("k")
                    }
                },
                new WorkflowNode
                {
                    Id = "add",
                    Type = "core.setVariable",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("sum"), ["expression"] = WorkflowValue.FromString("vars.sum + vars.k") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "add", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "add", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw);
        Assert.Equal(RunStatus.Completed, snap.Status);
        // 2 + 4 + 6 + 8 = 20
        Assert.Equal(20L, snap.Variables["sum"].AsInt());
    }

    [Fact]
    public async Task IfNode_RoutesTrueAndFalseBranchesAccurately()
    {
        var gw = new FakeGameGateway();
        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 100 };

        var wf = new WorkflowGraph
        {
            Id = "if-branch",
            Name = "If Branch",
            Variables = new(StringComparer.Ordinal) { ["picked"] = new() { Type = "string", Default = WorkflowValue.FromString("") } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.if", Config = new(StringComparer.Ordinal) { ["condition"] = WorkflowValue.FromString("gil() >= 500") } },
                new WorkflowNode { Id = "t", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("picked"), ["expression"] = WorkflowValue.FromString("'rich'") } },
                new WorkflowNode { Id = "f", Type = "core.setVariable", Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("picked"), ["expression"] = WorkflowValue.FromString("'poor'") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "c", FromPort = "exec.true", ToNode = "t", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "c", FromPort = "exec.false", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        var snapPoor = await RunToCompletionAsync(wf, gw);
        Assert.Equal("poor", snapPoor.Variables["picked"].AsString());

        gw.LatestSnapshot = gw.LatestSnapshot with { Gil = 1000 };
        var snapRich = await RunToCompletionAsync(wf, gw);
        Assert.Equal("rich", snapRich.Variables["picked"].AsString());
    }

    [Fact]
    public async Task SelectMenuNode_PassesPatternAndFallbackIndexAndRoutesFaultOnFailure()
    {
        var gw = new FakeGameGateway
        {
            SelectMenuHandler = (_, _, _) => new MenuSelectResult(false, Error: "Option missing")
        };
        gw.OpenAddon("SelectIconString");

        var wf = new WorkflowGraph
        {
            Id = "menu-fault",
            Name = "Menu Fault",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m",
                    Type = "game.selectMenu",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["addonName"] = WorkflowValue.FromString("SelectIconString"),
                        ["textPattern"] = WorkflowValue.FromString("Turn In"),
                        ["fallbackIndex"] = WorkflowValue.FromInt(1),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                },
                new WorkflowNode
                {
                    Id = "rec",
                    Type = "game.closeAddons",
                    Config = new(StringComparer.Ordinal) { ["addonNames"] = WorkflowValue.FromString("SelectIconString, Talk") }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "m", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "m", FromPort = "exec.error", ToNode = "rec", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw);
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(("SelectIconString", "Turn In", 1), gw.LastSelectMenuArgs);
        Assert.Contains("SelectIconString", gw.ClosedAddons);
        Assert.Contains("Talk", gw.ClosedAddons);
        Assert.Equal("MENU_SELECT_FAILED", snap.Variables["lastErrorCode"].AsString());
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("complete")]
    [InlineData("close")]
    public async Task LeveActionNode_SupportsAllThreeModes(string mode)
    {
        var gw = new FakeGameGateway();
        var wf = new WorkflowGraph
        {
            Id = $"leve-{mode}",
            Name = $"Leve {mode}",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "la",
                    Type = "game.leveAction",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["mode"] = WorkflowValue.FromString(mode),
                        ["leveId"] = WorkflowValue.FromInt(1560),
                        ["titleContains"] = WorkflowValue.FromString("Commanding"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "la", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw);
        Assert.Equal(RunStatus.Completed, snap.Status);
    }

    [Fact]
    public async Task SelectYesNoAndTalkAdvance_ForwardParametersToGateway()
    {
        var gw = new FakeGameGateway { SelectYesNoResult = true };
        gw.OpenAddon("Talk");
        var wf = new WorkflowGraph
        {
            Id = "yesno-talk",
            Name = "YesNo Talk",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "t",
                    Type = "game.talkAdvance",
                    Config = new(StringComparer.Ordinal) { ["skipIfClosed"] = WorkflowValue.FromBool(true), ["settleMs"] = WorkflowValue.FromInt(0) }
                },
                new WorkflowNode
                {
                    Id = "yn",
                    Type = "game.selectYesNo",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["accept"] = WorkflowValue.FromBool(false),
                        ["promptContains"] = WorkflowValue.FromString("Deliver"),
                        ["skipIfClosed"] = WorkflowValue.FromBool(false),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "t", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "t", FromPort = "exec.out", ToNode = "yn", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw);
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(1, gw.TalkAdvanceCalls);
        Assert.Equal(1, gw.SelectYesNoCalls);
        Assert.Equal((false, "Deliver", false), gw.LastYesNoArgs);
    }

    [Fact]
    public async Task InteractNpc_RetriesTransientFailureAndSucceeds()
    {
        var gw = new FakeGameGateway { RemainingInteractFailures = 1 };
        var time = new ManualTimeProvider();
        var wf = new WorkflowGraph
        {
            Id = "npc-retry",
            Name = "NPC Retry",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "npc",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                        ["dismount"] = WorkflowValue.FromBool(true),
                        ["expectedAddon"] = WorkflowValue.FromString("SelectString"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Resilience = new() { TimeoutMs = 5000, MaxRetries = 2, RetryDelayMs = 100 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw, time);
        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(2, gw.InteractCalls);
    }

    [Fact]
    public async Task InteractNpc_MountedWithZeroRetries_DismountsAndCompletesWithoutFaulting()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962, IsMounted = true }
        };
        var time = new ManualTimeProvider();
        var wf = new WorkflowGraph
        {
            Id = "npc-mounted-default",
            Name = "NPC Mounted Default",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "npc",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                        ["dismount"] = WorkflowValue.FromBool(true),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Resilience = new() { TimeoutMs = 10_000, MaxRetries = 0, RetryDelayMs = 500 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(_registry, gw, time: time);
        var task = runner.StartAsync(wf);
        for (var i = 0; i < 60 && !task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        await task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(1, gw.InteractCalls);
        Assert.True(gw.DismountCalls >= 2);
        Assert.DoesNotContain(runner.RecentLogs, l => l.Level is "WARN" or "ERROR");
    }

    [Fact]
    public async Task InteractNpc_DismountNeverCompletes_TimesOutCleanly()
    {
        var gw = new FakeGameGateway
        {
            AutoClearMountOnDismount = false,
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962, IsMounted = true }
        };
        var time = new ManualTimeProvider();
        var wf = new WorkflowGraph
        {
            Id = "npc-dismount-timeout",
            Name = "NPC Dismount Timeout",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "npc",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["dismount"] = WorkflowValue.FromBool(true),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    },
                    Resilience = new() { TimeoutMs = 1000, MaxRetries = 0, RetryDelayMs = 500 }
                }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "npc", ToPort = "exec.in" }
            ]
        };

        var snap = await RunToCompletionAsync(wf, gw, time);
        Assert.Equal(RunStatus.Faulted, snap.Status);
        Assert.Equal("TIMEOUT", snap.NodePins["npc"].ErrorCode);
        Assert.Equal(0, gw.InteractCalls);
    }
}
