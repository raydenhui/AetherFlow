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
        await runner.StartAsync(starter).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Contains("GuildLeve", gw.ClosedAddons);
        Assert.Equal("NPC_INTERACT_FAILED", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
    }
}
