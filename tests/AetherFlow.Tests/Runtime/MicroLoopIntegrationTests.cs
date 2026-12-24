using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class MicroLoopIntegrationTests
{
    [Fact]
    public async Task ExecutesStarterLeveTurnInLoopEndToEndWithDeterministicTime()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, hq: true, count: 9); // Enough for 3 turn-ins of 3 HQ items

        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw, time: clock);

        var runTask = runner.StartAsync(starter);

        // Drive all settleMs delays deterministically via ManualTimeProvider (zero real-time sleep).
        // Each game node has 2 active timers while settling: resilience timeoutCts + Task.Delay(settleMs).
        for (var step = 0; step < 50 && !runTask.IsCompleted; step++)
        {
            var timerWait = clock.WaitForActiveTimersAsync(2);
            var winner = await Task.WhenAny(runTask, timerWait).WaitAsync(TimeSpan.FromSeconds(5));
            if (ReferenceEquals(winner, runTask))
                break;

            clock.AdvanceMilliseconds(350);
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(3, gw.InteractCalls);
        Assert.Equal(3, gw.HandOverCalls);
        Assert.Equal(3, gw.LeveCompleteCalls);
        Assert.Equal(0, gw.LatestSnapshot.LeveAllowances);
        Assert.Equal(0, await gw.GetItemCountAsync(36116, true, CancellationToken.None));
    }

    [Fact]
    public async Task RoutesNpcFaultToCloseAddonsRecoveryBranch()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { FailNextInteract = true };
        gw.SetItemCount(36116, hq: true, count: 9);
        gw.OpenAddon("GuildLeve");

        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var npcNode = starter.Nodes.First(n => n.Id == "n_npc");
        var idx = starter.Nodes.IndexOf(npcNode);
        starter.Nodes[idx] = npcNode with { Resilience = new() { TimeoutMs = 2000, MaxRetries = 0, RetryDelayMs = 50 } };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw, time: clock);
        var runTask = runner.StartAsync(starter);
        for (var step = 0; step < 20 && !runTask.IsCompleted; step++)
        {
            var timerWait = clock.WaitForActiveTimersAsync(2);
            var winner = await Task.WhenAny(runTask, timerWait).WaitAsync(TimeSpan.FromSeconds(5));
            if (ReferenceEquals(winner, runTask))
                break;

            clock.AdvanceMilliseconds(80);
        }
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Contains("GuildLeve", gw.ClosedAddons);
        Assert.Equal("NPC_INTERACT_FAILED", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
    }

    [Fact]
    public async Task ExecutesTwoNpcLeveAcceptCloseCascadeAndTurnInEndToEnd()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { AutoOpenInteractAddons = false, TalkAdvancesBeforeClose = 1 };
        gw.SetItemCount(36060, hq: true, count: 3);

        // Model Old Sharlayan Levemete (1037263) -> SelectString -> GuildLeve -> Close cascade (GuildLeve -> SelectString)
        // followed by Turn-In NPC (1037264) -> SelectIconString -> Talk -> Request -> JournalResult Complete.
        gw.InteractOverrideAsync = (dataId, _) =>
        {
            if (dataId == 1037263)
                gw.OpenAddon("SelectString");
            else if (dataId == 1037264)
                gw.OpenAddon("SelectIconString");
            return Task.FromResult(true);
        };
        gw.SelectMenuHandler = (addon, pattern, _) =>
        {
            gw.CloseAddon(addon);
            if (addon == "SelectString")
                gw.OpenAddon("GuildLeve");
            else if (addon == "SelectIconString")
            {
                gw.OpenAddon("Talk");
                gw.OpenAddon("Request");
            }
            return new MenuSelectResult(true, pattern ?? "Selected", 0);
        };
        gw.OnAddonClosed = name =>
        {
            if (name == "GuildLeve")
                gw.OpenAddon("SelectString");
        };

        var wf = new WorkflowGraph
        {
            Id = "sharlayan-leve-e2e",
            Name = "Sharlayan Two-NPC Leve",
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode { Id = "n_levemete", Type = "game.interactNpc", Config = new() { ["dataId"] = WorkflowValue.FromInt(1037263), ["expectedAddon"] = WorkflowValue.FromString("SelectString"), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_cat", Type = "game.selectMenu", Config = new() { ["addonName"] = WorkflowValue.FromString("auto"), ["textPattern"] = WorkflowValue.FromString("Tradecraft"), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_accept", Type = "game.leveAction", Config = new() { ["leveId"] = WorkflowValue.FromInt(1647), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_close", Type = "game.closeAddons", Config = new() { ["mode"] = WorkflowValue.FromString("all"), ["closeNested"] = WorkflowValue.FromBool(true), ["settleMs"] = WorkflowValue.FromInt(240) } },
                new WorkflowNode { Id = "n_turnin_npc", Type = "game.interactNpc", Config = new() { ["dataId"] = WorkflowValue.FromInt(1037264), ["expectedAddon"] = WorkflowValue.FromString("SelectIconString"), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_pick_leve", Type = "game.selectMenu", Config = new() { ["addonName"] = WorkflowValue.FromString("auto"), ["textPattern"] = WorkflowValue.FromString("Commanding"), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_talk", Type = "game.talkAdvance", Config = new() { ["settleMs"] = WorkflowValue.FromInt(50) } },
                new WorkflowNode { Id = "n_handover", Type = "game.handOverItem", Config = new() { ["itemId"] = WorkflowValue.FromInt(36060), ["hqOnly"] = WorkflowValue.FromBool(true), ["quantity"] = WorkflowValue.FromInt(3), ["settleMs"] = WorkflowValue.FromInt(0) } },
                new WorkflowNode { Id = "n_complete", Type = "game.completeTurnIn", Config = new() { ["action"] = WorkflowValue.FromString("complete"), ["settleMs"] = WorkflowValue.FromInt(0) } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_levemete", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_levemete", FromPort = "exec.out", ToNode = "n_cat", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "n_cat", FromPort = "exec.out", ToNode = "n_accept", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "n_accept", FromPort = "exec.out", ToNode = "n_close", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "n_close", FromPort = "exec.out", ToNode = "n_turnin_npc", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "n_turnin_npc", FromPort = "exec.out", ToNode = "n_pick_leve", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e7", FromNode = "n_pick_leve", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e8", FromNode = "n_talk", FromPort = "exec.out", ToNode = "n_handover", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e9", FromNode = "n_handover", FromPort = "exec.out", ToNode = "n_complete", ToPort = "exec.in" }
            ]
        };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw, time: clock);
        var runTask = runner.StartAsync(wf);
        for (var step = 0; step < 30 && !runTask.IsCompleted; step++)
        {
            var timerWait = clock.WaitForActiveTimersAsync(2);
            var winner = await Task.WhenAny(runTask, timerWait).WaitAsync(TimeSpan.FromSeconds(5));
            if (ReferenceEquals(winner, runTask))
                break;

            clock.AdvanceMilliseconds(80);
        }

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        var snap = runner.LatestSnapshot;

        Assert.Equal(RunStatus.Completed, snap.Status);
        Assert.Equal(2, snap.NodePins["n_close"].Outputs["closedCount"].AsInt());
        Assert.Equal("SelectString", snap.NodePins["n_cat"].Outputs["addonName"].AsString());
        Assert.Equal("SelectIconString", snap.NodePins["n_pick_leve"].Outputs["addonName"].AsString());
        Assert.Equal("JournalResult", snap.NodePins["n_complete"].Outputs["addon"].AsString());
        Assert.Equal(1, gw.LeveCompleteCalls);
        Assert.Equal(0, await gw.GetItemCountAsync(36060, hqOnly: true, CancellationToken.None));
    }
}
