using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class BuiltInNodesTests
{
    private static NodeExecutionContext CreateCtx(
        WorkflowNode node,
        FakeGameGateway? gw = null,
        ManualTimeProvider? clock = null,
        Dictionary<string, WorkflowValue>? vars = null,
        Dictionary<string, int>? loopCounters = null,
        List<(string Level, string? NodeId, string Message)>? logs = null)
        => new(
            node,
            gw ?? new FakeGameGateway(),
            new ExpressionEvaluator(),
            clock ?? new ManualTimeProvider(),
            vars ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            loopCounters ?? new Dictionary<string, int>(StringComparer.Ordinal),
            (lvl, nid, msg) => logs?.Add((lvl, nid, msg)));

    [Fact]
    public async Task StartNodeEmitsStartedAtUtcFromTimeProvider()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ctx = CreateCtx(new WorkflowNode { Id = "s", Type = "core.start" }, clock: clock);
        var res = await new StartNodeHandler().ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        Assert.Equal("exec.out", res.ExecOutPort);
        Assert.StartsWith("2026-06-01T12:00:00", res.Outputs!["startedAtUtc"].AsString());
    }

    [Fact]
    public async Task IfNodeRoutesTrueAndFalseBranches()
    {
        var handler = new IfNodeHandler();
        var trueNode = new WorkflowNode { Id = "if1", Type = "core.if", Config = new() { ["condition"] = WorkflowValue.FromString("2 + 2 == 4") } };
        var falseNode = new WorkflowNode { Id = "if2", Type = "core.if", Config = new() { ["condition"] = WorkflowValue.FromString("2 + 2 == 5") } };

        var r1 = await handler.ExecuteAsync(CreateCtx(trueNode), CancellationToken.None);
        var r2 = await handler.ExecuteAsync(CreateCtx(falseNode), CancellationToken.None);

        Assert.Equal("exec.true", r1.ExecOutPort);
        Assert.True(r1.Outputs!["result"].AsBool());
        Assert.Equal("exec.false", r2.ExecOutPort);
        Assert.False(r2.Outputs!["result"].AsBool());
    }

    [Fact]
    public async Task WhileNodeResetsCounterOnFalseExitAndCapExit()
    {
        var handler = new WhileNodeHandler();
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["go"] = WorkflowValue.FromBool(true) };
        var node = new WorkflowNode
        {
            Id = "w1",
            Type = "core.while",
            Config = new() { ["condition"] = WorkflowValue.FromString("vars.go"), ["maxIterations"] = WorkflowValue.FromInt(2) }
        };

        var r1 = await handler.ExecuteAsync(CreateCtx(node, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.body", r1.ExecOutPort);
        Assert.Equal(1, r1.Outputs!["iteration"].AsInt());

        var r2 = await handler.ExecuteAsync(CreateCtx(node, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.body", r2.ExecOutPort);

        var r3 = await handler.ExecuteAsync(CreateCtx(node, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.done", r3.ExecOutPort);
        Assert.True(r3.Outputs!["stoppedByCap"].AsBool());
        Assert.Equal(0, counters.GetValueOrDefault("w1"));

        // False exit
        vars["go"] = WorkflowValue.FromBool(false);
        var r4 = await handler.ExecuteAsync(CreateCtx(node, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.done", r4.ExecOutPort);
        Assert.False(r4.Outputs!["stoppedByCap"].AsBool());
    }

    [Fact]
    public async Task ForNodeFaultsOnNonPositiveStepAndIteratesCleanly()
    {
        var handler = new ForNodeHandler();
        var bad = new WorkflowNode { Id = "f_bad", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(5), ["step"] = WorkflowValue.FromInt(0) } };
        var fault = await handler.ExecuteAsync(CreateCtx(bad), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, fault.Kind);
        Assert.Equal("INVALID_STEP", fault.ErrorCode);

        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        var good = new WorkflowNode { Id = "f_ok", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(2), ["to"] = WorkflowValue.FromInt(6), ["step"] = WorkflowValue.FromInt(2), ["indexVar"] = WorkflowValue.FromString("idx") } };

        var s1 = await handler.ExecuteAsync(CreateCtx(good, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.body", s1.ExecOutPort);
        Assert.Equal(2, vars["idx"].AsInt());

        var s2 = await handler.ExecuteAsync(CreateCtx(good, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.body", s2.ExecOutPort);
        Assert.Equal(4, vars["idx"].AsInt());

        var s3 = await handler.ExecuteAsync(CreateCtx(good, vars: vars, loopCounters: counters), CancellationToken.None);
        Assert.Equal("exec.done", s3.ExecOutPort);
        Assert.Equal(2, s3.Outputs!["iterations"].AsInt());
    }

    [Fact]
    public async Task DelayNodeClampsDurationAndUsesTimeProvider()
    {
        var clock = new ManualTimeProvider();
        var handler = new DelayNodeHandler();

        // Zero delay completes synchronously
        var zero = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "d0", Type = "core.delay", Config = new() { ["durationMs"] = WorkflowValue.FromInt(0) } }, clock: clock), CancellationToken.None);
        Assert.Equal(0, zero.Outputs!["waitedMs"].AsInt());

        // Huge delay clamps to 600_000ms and advances deterministically via ManualTimeProvider
        var clampedTask = handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "d1", Type = "core.delay", Config = new() { ["durationMs"] = WorkflowValue.FromInt(999_999) } }, clock: clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(600_000);
        var clamped = await clampedTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(600_000, clamped.Outputs!["waitedMs"].AsInt());
    }

    [Fact]
    public async Task WaitUntilNodePollsUntilConditionBecomesTrueAndSupportsCancellation()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { LatestSnapshot = new GameStateSnapshot { IsOccupied = true } };
        var handler = new WaitUntilNodeHandler();
        var node = new WorkflowNode { Id = "wu", Type = "core.waitUntil", Config = new() { ["condition"] = WorkflowValue.FromString("!isOccupied()"), ["pollIntervalMs"] = WorkflowValue.FromInt(5) } }; // clamped to 20ms

        var task = handler.ExecuteAsync(CreateCtx(node, gw: gw, clock: clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);

        // Advance once while still occupied, then clear IsOccupied and advance again
        clock.AdvanceMilliseconds(20);
        await clock.WaitForActiveTimersAsync(1);
        gw.LatestSnapshot = gw.LatestSnapshot with { IsOccupied = false };
        clock.AdvanceMilliseconds(20);

        var res = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("exec.out", res.ExecOutPort);
        Assert.Equal(3, res.Outputs!["polls"].AsInt());

        // Cancellation
        using var cts = new CancellationTokenSource();
        gw.LatestSnapshot = gw.LatestSnapshot with { IsOccupied = true };
        var cancelTask = handler.ExecuteAsync(CreateCtx(node, gw: gw, clock: clock), cts.Token);
        await clock.WaitForActiveTimersAsync(1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
    }

    [Fact]
    public async Task SubWorkflowNodeHandlerValidatesIdAndParsesBindings()
    {
        var handler = new SubWorkflowNodeHandler();

        var invalidId = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "sw0", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("../bad") } }), CancellationToken.None);
        Assert.Equal("INVALID_SUBWORKFLOW", invalidId.ErrorCode);

        var badInput = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "sw1", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child"), ["inputBindings"] = WorkflowValue.FromString("missing_equals") } }), CancellationToken.None);
        Assert.Equal("INVALID_INPUT_BINDINGS", badInput.ErrorCode);

        var badOutput = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "sw2", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child"), ["outputBindings"] = WorkflowValue.FromString("{invalid json") } }), CancellationToken.None);
        Assert.Equal("INVALID_OUTPUT_BINDINGS", badOutput.ErrorCode);

        var ok = await handler.ExecuteAsync(CreateCtx(new WorkflowNode
        {
            Id = "sw3",
            Type = "core.subWorkflow",
            Config = new()
            {
                ["workflowId"] = WorkflowValue.FromString("child"),
                ["inputBindings"] = WorkflowValue.FromString("a=1 + 2, b=\"hi\""),
                ["outputBindings"] = WorkflowValue.FromString("same, p=c")
            }
        }), CancellationToken.None);

        Assert.Equal(NodeOutcomeKind.Next, ok.Kind);
        Assert.NotNull(ok.SubWorkflowCall);
        Assert.Equal("child", ok.SubWorkflowCall!.WorkflowId);
        Assert.Equal(3, ok.SubWorkflowCall.InputVariables["a"].AsInt());
        Assert.Equal("hi", ok.SubWorkflowCall.InputVariables["b"].AsString());
        Assert.Equal("same", ok.SubWorkflowCall.OutputBindings["same"]);
        Assert.Equal("c", ok.SubWorkflowCall.OutputBindings["p"]);
    }

    [Fact]
    public async Task SetVariableAndLogNodesWorkAndValidateInputs()
    {
        var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["x"] = WorkflowValue.FromInt(5) };
        var setHandler = new SetVariableNodeHandler();

        var bad = await setHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "sv0", Type = "core.setVariable", Config = new() { ["name"] = WorkflowValue.FromString("  ") } }), CancellationToken.None);
        Assert.Equal("INVALID_VAR", bad.ErrorCode);

        var ok = await setHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "sv1", Type = "core.setVariable", Config = new() { ["name"] = WorkflowValue.FromString("y"), ["expression"] = WorkflowValue.FromString("vars.x * 4") } }, vars: vars), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Next, ok.Kind);
        Assert.Equal(20, vars["y"].AsInt());

        var logs = new List<(string Level, string? NodeId, string Message)>();
        var logRes = await new LogNodeHandler().ExecuteAsync(CreateCtx(new WorkflowNode
        {
            Id = "lg1",
            Type = "core.log",
            Config = new() { ["level"] = WorkflowValue.FromString("WARN"), ["message"] = WorkflowValue.FromString("y={{ vars.y }}") }
        }, vars: vars, logs: logs), CancellationToken.None);

        Assert.Equal("y=20", logRes.Outputs!["message"].AsString());
        Assert.Single(logs);
        Assert.Equal(("WARN", "lg1", "y=20"), logs[0]);
    }

    [Fact]
    public async Task InteractNpcNodeHandlesInvalidIdFailureExpectedAddonPollingAndSettle()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { AutoOpenInteractAddons = false };
        var handler = new InteractNpcNodeHandler();

        // dataId == 0 -> INVALID_NPC
        var invalid = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "i0", Type = "game.interactNpc", Config = new() { ["dataId"] = WorkflowValue.FromInt(0) } }, gw, clock), CancellationToken.None);
        Assert.Equal("INVALID_NPC", invalid.ErrorCode);

        // Failed interact -> NPC_INTERACT_FAILED
        gw.FailNextInteract = true;
        var failed = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "i1", Type = "game.interactNpc", Config = new() { ["dataId"] = WorkflowValue.FromInt(1037282) } }, gw, clock), CancellationToken.None);
        Assert.Equal("NPC_INTERACT_FAILED", failed.ErrorCode);

        // Expected addon polling + settleMs
        gw.IsAddonReadyHandler = (name, poll) => name == "GuildLeve" && poll >= 2;
        var node = new WorkflowNode
        {
            Id = "i2",
            Type = "game.interactNpc",
            Config = new()
            {
                ["dataId"] = WorkflowValue.FromInt(1037282),
                ["expectedAddon"] = WorkflowValue.FromString("GuildLeve"),
                ["settleMs"] = WorkflowValue.FromInt(100)
            }
        };

        var task = handler.ExecuteAsync(CreateCtx(node, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(80); // Poll 2 succeeds
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(100); // settleMs completes

        var ok = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NodeOutcomeKind.Next, ok.Kind);
        Assert.Equal(1037282, ok.Outputs!["dataId"].AsInt());
    }

    [Fact]
    public async Task InteractNpcNodeDismountsAndWaitsBeforeInteractingWhenMounted()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            AutoClearMountOnDismount = false,
            AutoOpenInteractAddons = false,
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsMounted = true }
        };
        var handler = new InteractNpcNodeHandler();
        var node = new WorkflowNode
        {
            Id = "i_mount",
            Type = "game.interactNpc",
            Config = new()
            {
                ["dataId"] = WorkflowValue.FromInt(1037282),
                ["dismount"] = WorkflowValue.FromBool(true),
                ["settleMs"] = WorkflowValue.FromInt(0)
            }
        };

        var logs = new List<(string Level, string? NodeId, string Message)>();
        var task = handler.ExecuteAsync(CreateCtx(node, gw, clock, logs: logs), CancellationToken.None);

        // First TryDismountAsync triggered dismount; node polls every 80ms while still mounted
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal(1, gw.DismountCalls);
        Assert.Equal(0, gw.InteractCalls);

        // Still mounted after 80ms -> does not spam TryDismountAsync
        clock.AdvanceMilliseconds(80);
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal(1, gw.DismountCalls);
        Assert.Equal(0, gw.InteractCalls);

        // Dismount completes before next poll -> confirms NotMounted, then waits 150ms dismount settle
        gw.LatestSnapshot = gw.LatestSnapshot with { IsMounted = false };
        clock.AdvanceMilliseconds(80);
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal(2, gw.DismountCalls);
        Assert.Equal(0, gw.InteractCalls);

        // Dismount settle finishes -> interacts once and succeeds
        clock.AdvanceMilliseconds(150);
        var res = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        Assert.Equal(1, gw.InteractCalls);
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message.Contains("dismount", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InteractNpcNodeRetriesBlockedDismountAfterRetryInterval()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            RemainingBlockedDismounts = 1,
            AutoClearMountOnDismount = true,
            AutoOpenInteractAddons = false,
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsMounted = true }
        };
        var handler = new InteractNpcNodeHandler();
        var node = new WorkflowNode
        {
            Id = "i_blocked",
            Type = "game.interactNpc",
            Config = new()
            {
                ["dataId"] = WorkflowValue.FromInt(1037282),
                ["dismount"] = WorkflowValue.FromBool(true),
                ["settleMs"] = WorkflowValue.FromInt(0)
            }
        };

        var task = handler.ExecuteAsync(CreateCtx(node, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal(1, gw.DismountCalls);

        // Advance past the 600ms dismount retry interval (8 * 80ms = 640ms)
        for (var i = 0; i < 8; i++)
        {
            clock.AdvanceMilliseconds(80);
            await clock.WaitForActiveTimersAsync(1);
        }

        // Second dismount call cleared IsMounted; next 80ms poll confirms NotMounted
        Assert.Equal(2, gw.DismountCalls);
        clock.AdvanceMilliseconds(80);
        await clock.WaitForActiveTimersAsync(1);
        Assert.Equal(3, gw.DismountCalls);

        // Advance 150ms dismount settle
        clock.AdvanceMilliseconds(150);
        var res = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        Assert.Equal(1, gw.InteractCalls);
    }

    [Fact]
    public async Task InteractNpcNodeSkipsDismountWhenDismountParamIsFalse()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway
        {
            AutoOpenInteractAddons = false,
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, IsMounted = true }
        };
        var handler = new InteractNpcNodeHandler();
        var node = new WorkflowNode
        {
            Id = "i_nodismount",
            Type = "game.interactNpc",
            Config = new()
            {
                ["dataId"] = WorkflowValue.FromInt(1037282),
                ["dismount"] = WorkflowValue.FromBool(false),
                ["settleMs"] = WorkflowValue.FromInt(0)
            }
        };

        var res = await handler.ExecuteAsync(CreateCtx(node, gw, clock), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        Assert.Equal(0, gw.DismountCalls);
        Assert.Equal(1, gw.InteractCalls);
    }

    [Fact]
    public async Task TalkAdvanceNodeRespectsSkipIfClosedAndAdvancesMultiPageDialog()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway { TalkAdvancesBeforeClose = 2 };
        var handler = new TalkAdvanceNodeHandler();

        // Closed + skipIfClosed=false -> TALK_NOT_OPEN
        var fault = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "t0", Type = "game.talkAdvance", Config = new() { ["skipIfClosed"] = WorkflowValue.FromBool(false) } }, gw, clock), CancellationToken.None);
        Assert.Equal("TALK_NOT_OPEN", fault.ErrorCode);

        // Closed + skipIfClosed=true -> succeeds with 0 advances
        var skipped = await handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "t1", Type = "game.talkAdvance", Config = new() { ["skipIfClosed"] = WorkflowValue.FromBool(true) } }, gw, clock), CancellationToken.None);
        Assert.Equal(0, skipped.Outputs!["advances"].AsInt());

        // Open Talk with 2 pages
        gw.OpenAddon("Talk");
        var task = handler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "t2", Type = "game.talkAdvance", Config = new() { ["settleMs"] = WorkflowValue.FromInt(50) } }, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);

        var res = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, res.Outputs!["advances"].AsInt());
    }

    [Fact]
    public async Task SelectMenuSelectYesNoLeveActionHandOverAndCloseAddonsNodesCoverSuccessAndFaultPaths()
    {
        var clock = new ManualTimeProvider();
        var gw = new FakeGameGateway();

        // 1. game.selectMenu: fallback -1 passes null, failure faults
        gw.OpenAddon("SelectString");
        gw.SelectMenuHandler = (_, _, _) => new MenuSelectResult(false, Error: "No match");
        var menuHandler = new SelectMenuNodeHandler();
        var menuFault = await menuHandler.ExecuteAsync(CreateCtx(new WorkflowNode
        {
            Id = "m0",
            Type = "game.selectMenu",
            Config = new() { ["textPattern"] = WorkflowValue.FromString("^Accept"), ["fallbackIndex"] = WorkflowValue.FromInt(-1) }
        }, gw, clock), CancellationToken.None);
        Assert.Equal("MENU_SELECT_FAILED", menuFault.ErrorCode);
        Assert.Null(gw.LastSelectMenuArgs!.Value.FallbackIndex);

        gw.SelectMenuHandler = (_, pat, _) => new MenuSelectResult(true, "Accept Leve", 1);
        var menuTask = menuHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "m1", Type = "game.selectMenu", Config = new() { ["settleMs"] = WorkflowValue.FromInt(50) } }, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        var menuOk = await menuTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Accept Leve", menuOk.Outputs!["matchedText"].AsString());
        Assert.Equal(1, menuOk.Outputs["matchedIndex"].AsInt());

        // 2. game.selectYesNo
        var yesNoHandler = new SelectYesNoNodeHandler();
        gw.SelectYesNoResult = false;
        var ynFault = await yesNoHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "yn0", Type = "game.selectYesNo" }, gw, clock), CancellationToken.None);
        Assert.Equal("YESNO_FAILED", ynFault.ErrorCode);

        gw.SelectYesNoResult = true;
        var ynTask = yesNoHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "yn1", Type = "game.selectYesNo", Config = new() { ["accept"] = WorkflowValue.FromBool(false), ["settleMs"] = WorkflowValue.FromInt(50) } }, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        var ynOk = await ynTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(ynOk.Outputs!["accepted"].AsBool());

        // 3. game.leveAction
        var leveHandler = new LeveActionNodeHandler();
        gw.LeveActionResult = false;
        var leveFault = await leveHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "lv0", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("accept") } }, gw, clock), CancellationToken.None);
        Assert.Equal("LEVE_ACTION_FAILED", leveFault.ErrorCode);

        gw.LeveActionResult = true;
        var leveTask = leveHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "lv1", Type = "game.leveAction", Config = new() { ["mode"] = WorkflowValue.FromString("complete"), ["leveId"] = WorkflowValue.FromInt(123), ["settleMs"] = WorkflowValue.FromInt(50) } }, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        var leveOk = await leveTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("complete", leveOk.Outputs!["mode"].AsString());
        Assert.Equal(123, leveOk.Outputs["leveId"].AsInt());

        // 4. game.handOverItem
        var handHandler = new HandOverItemNodeHandler();
        gw.OpenAddon("Request");
        var handFault = await handHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "ho0", Type = "game.handOverItem", Config = new() { ["itemId"] = WorkflowValue.FromInt(999), ["quantity"] = WorkflowValue.FromInt(3) } }, gw, clock), CancellationToken.None);
        Assert.Equal("HANDOVER_FAILED", handFault.ErrorCode);

        gw.SetItemCount(999, hq: true, count: 5);
        var handTask = handHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "ho1", Type = "game.handOverItem", Config = new() { ["itemId"] = WorkflowValue.FromInt(999), ["hqOnly"] = WorkflowValue.FromBool(true), ["quantity"] = WorkflowValue.FromInt(3), ["settleMs"] = WorkflowValue.FromInt(50) } }, gw, clock), CancellationToken.None);
        await clock.WaitForActiveTimersAsync(1);
        clock.AdvanceMilliseconds(50);
        var handOk = await handTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, handOk.Outputs!["quantity"].AsInt());

        // 5. game.closeAddons (empty and populated)
        var closeHandler = new CloseAddonsNodeHandler();
        var emptyClose = await closeHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "ca0", Type = "game.closeAddons", Config = new() { ["addonNames"] = WorkflowValue.FromString("  ,  ") } }, gw, clock), CancellationToken.None);
        Assert.Equal(0, emptyClose.Outputs!["closedCount"].AsInt());

        gw.OpenAddon("Talk");
        gw.OpenAddon("GuildLeve");
        var popClose = await closeHandler.ExecuteAsync(CreateCtx(new WorkflowNode { Id = "ca1", Type = "game.closeAddons", Config = new() { ["addonNames"] = WorkflowValue.FromString("Talk, GuildLeve, Missing") } }, gw, clock), CancellationToken.None);
        Assert.Equal(2, popClose.Outputs!["closedCount"].AsInt());
    }
}
