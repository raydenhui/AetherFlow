using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class MicroLoopIntegrationTests
{
    [Fact]
    public async Task ExecutesStarterLeveTurnInLoopEndToEnd()
    {
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, hq: true, count: 9); // Enough for 3 turn-ins of 3 HQ items

        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        // Zero settle delays for instantaneous deterministic test run
        foreach (var n in starter.Nodes)
            if (n.Config.ContainsKey("settleMs") || n.Type.StartsWith("game.", StringComparison.Ordinal))
                n.Config["settleMs"] = WorkflowValue.FromInt(50);

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(starter);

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
        var gw = new FakeGameGateway { FailNextInteract = true };
        gw.SetItemCount(36116, hq: true, count: 9);
        gw.OpenAddon("GuildLeve");

        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var npcNode = starter.Nodes.First(n => n.Id == "n_npc");
        var idx = starter.Nodes.IndexOf(npcNode);
        starter.Nodes[idx] = npcNode with { Resilience = new() { TimeoutMs = 2000, MaxRetries = 0, RetryDelayMs = 50 } };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(starter);

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Contains("GuildLeve", gw.ClosedAddons);
        Assert.Equal("NPC_INTERACT_FAILED", runner.LatestSnapshot.Variables["lastErrorCode"].AsString());
    }
}
