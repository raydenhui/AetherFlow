using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class LoopExecutionTests
{
    [Fact]
    public async Task NestedForEach_PreservesOuterCurrentItemAndIndex_AfterInnerCompletesAndWhenInnerEmpty()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var trace = new List<string>();
        registry.Register(new DelegateNodeHandler("pack.record", (ctx, _) =>
        {
            var tag = ctx.Node.Config["tag"].AsString();
            var item = ctx.CreateExpressionContext().CurrentItem?.AsString() ?? "<null>";
            var idx = ctx.CreateExpressionContext().CurrentIndex?.ToString() ?? "<null>";
            trace.Add($"{tag}:{idx}={item}");
            return Task.FromResult(NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-nested-foreach",
            Name = "Nested ForEach",
            Variables = new()
            {
                ["outer"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["A","B"]""") },
                ["inner"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["x","y"]""") },
                ["empty"] = new() { Type = "json", Default = WorkflowValue.FromJson("[]") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "fe_outer",
                    Type = "core.forEach",
                    Config = new()
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.outer"),
                        ["itemVar"] = WorkflowValue.FromString("outerItem"),
                        ["indexVar"] = WorkflowValue.FromString("outerIdx")
                    }
                },
                new WorkflowNode
                {
                    Id = "fe_inner",
                    Type = "core.forEach",
                    Config = new()
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.inner"),
                        ["itemVar"] = WorkflowValue.FromString("innerItem"),
                        ["indexVar"] = WorkflowValue.FromString("innerIdx")
                    }
                },
                new WorkflowNode { Id = "rec_inner", Type = "pack.record", Config = new() { ["tag"] = WorkflowValue.FromString("in") } },
                new WorkflowNode
                {
                    Id = "fe_empty",
                    Type = "core.forEach",
                    Config = new()
                    {
                        ["itemsExpression"] = WorkflowValue.FromString("vars.empty"),
                        ["itemVar"] = WorkflowValue.FromString("emptyItem"),
                        ["indexVar"] = WorkflowValue.FromString("emptyIdx")
                    }
                },
                new WorkflowNode { Id = "rec_after", Type = "pack.record", Config = new() { ["tag"] = WorkflowValue.FromString("after") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe_outer", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe_outer", FromPort = "exec.body", ToNode = "fe_inner", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "fe_inner", FromPort = "exec.body", ToNode = "rec_inner", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "rec_inner", FromPort = "exec.out", ToNode = "fe_inner", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "fe_inner", FromPort = "exec.done", ToNode = "fe_empty", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "fe_empty", FromPort = "exec.done", ToNode = "rec_after", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e7", FromNode = "rec_after", FromPort = "exec.out", ToNode = "fe_outer", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(
            ["in:0=x", "in:1=y", "after:0=A", "in:0=x", "in:1=y", "after:1=B"],
            trace);
    }

    [Fact]
    public async Task InnerForLoop_EarlyExitViaIf_ResetsToZeroOnNextOuterIteration()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var seen = new List<string>();
        registry.Register(new DelegateNodeHandler("pack.rec", (ctx, _) =>
        {
            seen.Add($"{ctx.Variables["o"].AsInt()}:{ctx.Variables["i"].AsInt()}");
            return Task.FromResult(NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-for-early-exit",
            Name = "For Early Exit",
            Variables = new()
            {
                ["o"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["i"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "outer", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(2), ["step"] = WorkflowValue.FromInt(1), ["indexVar"] = WorkflowValue.FromString("o") } },
                new WorkflowNode { Id = "inner", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(5), ["step"] = WorkflowValue.FromInt(1), ["indexVar"] = WorkflowValue.FromString("i") } },
                new WorkflowNode { Id = "rec", Type = "pack.rec" },
                new WorkflowNode { Id = "chk", Type = "core.if", Config = new() { ["condition"] = WorkflowValue.FromString("vars.i >= 1") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "outer", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "outer", FromPort = "exec.body", ToNode = "inner", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "inner", FromPort = "exec.body", ToNode = "rec", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "rec", FromPort = "exec.out", ToNode = "chk", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "chk", FromPort = "exec.true", ToNode = "outer", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "chk", FromPort = "exec.false", ToNode = "inner", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(["0:0", "0:1", "1:0", "1:1"], seen);
    }

    [Fact]
    public async Task InnerWhileAndForEach_EarlyExitViaErrorAndIf_ResetCountersAndSnapshots()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var whileSeen = new List<string>();
        var forEachSeen = new List<string>();
        var outerRound = 0;

        registry.Register(new DelegateNodeHandler("pack.whileBody", (ctx, _) =>
        {
            var c = ctx.Variables["wc"].AsInt() + 1;
            ctx.SetVariable("wc", WorkflowValue.FromInt(c));
            whileSeen.Add($"{outerRound}:{c}");
            return Task.FromResult(c >= 2
                ? NodeResult.Fault("BREAK_OUT", "exit while early")
                : NodeResult.Next("exec.out"));
        }));

        registry.Register(new DelegateNodeHandler("pack.prepOuter", (ctx, _) =>
        {
            outerRound++;
            ctx.SetVariable("wc", WorkflowValue.FromInt(0));
            ctx.SetVariable("arr", outerRound == 1
                ? WorkflowValue.FromJson("""["a1","a2","a3"]""")
                : WorkflowValue.FromJson("""["b1","b2","b3"]"""));
            return Task.FromResult(NodeResult.Next("exec.out"));
        }));

        registry.Register(new DelegateNodeHandler("pack.feBody", (ctx, _) =>
        {
            var item = ctx.CreateExpressionContext().CurrentItem?.AsString() ?? "";
            var idx = ctx.CreateExpressionContext().CurrentIndex ?? -1;
            forEachSeen.Add($"{outerRound}:{idx}={item}");
            return Task.FromResult(idx == 1
                ? NodeResult.Fault("FE_EARLY", "exit foreach early")
                : NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-while-fe-reset",
            Name = "While and ForEach Early Exit Reset",
            Variables = new()
            {
                ["o"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["wc"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
                ["arr"] = new() { Type = "json", Default = WorkflowValue.FromJson("[]") }
            },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "outer", Type = "core.for", Config = new() { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(2), ["step"] = WorkflowValue.FromInt(1), ["indexVar"] = WorkflowValue.FromString("o") } },
                new WorkflowNode { Id = "prep", Type = "pack.prepOuter" },
                new WorkflowNode { Id = "w", Type = "core.while", Config = new() { ["condition"] = WorkflowValue.FromString("true"), ["maxIterations"] = WorkflowValue.FromInt(5) } },
                new WorkflowNode { Id = "wb", Type = "pack.whileBody", Resilience = new() { MaxRetries = 0 } },
                new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new() { ["itemsExpression"] = WorkflowValue.FromString("vars.arr") } },
                new WorkflowNode { Id = "fb", Type = "pack.feBody", Resilience = new() { MaxRetries = 0 } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "outer", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "outer", FromPort = "exec.body", ToNode = "prep", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "prep", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "w", FromPort = "exec.body", ToNode = "wb", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "wb", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e6", FromNode = "wb", FromPort = "exec.error", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e7", FromNode = "fe", FromPort = "exec.body", ToNode = "fb", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e8", FromNode = "fb", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e9", FromNode = "fb", FromPort = "exec.error", ToNode = "outer", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runner.LatestSnapshot.Status == RunStatus.Completed, runner.LatestSnapshot.StatusReason);
        Assert.Equal(["1:1", "1:2", "2:1", "2:2"], whileSeen);
        Assert.Equal(["1:0=a1", "1:1=a2", "2:0=b1", "2:1=b2"], forEachSeen);
    }

    [Fact]
    public async Task SingleForEach_EarlyExitViaErrorToPreLoopRetry_ResetsToIndexZeroWithFreshSnapshot()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var attempts = 0;
        var seen = new List<string>();
        registry.Register(new DelegateNodeHandler("pack.prep", (_, _) => Task.FromResult(NodeResult.Next("exec.out"))));
        registry.Register(new DelegateNodeHandler("pack.step", (ctx, _) =>
        {
            var idx = ctx.CreateExpressionContext().CurrentIndex ?? -1;
            var item = ctx.CreateExpressionContext().CurrentItem?.AsString() ?? "";
            seen.Add($"{idx}={item}");
            if (attempts == 0 && idx == 1)
            {
                attempts++;
                ctx.SetVariable("arr", WorkflowValue.FromJson("""["r0","r1"]"""));
                return Task.FromResult(NodeResult.Fault("RETRY", "restart loop"));
            }
            return Task.FromResult(NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-single-fe-err-retry",
            Name = "Single ForEach Pre-Loop Error Retry",
            Variables = new() { ["arr"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["a0","a1","a2"]""") } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "prep", Type = "pack.prep" },
                new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new() { ["itemsExpression"] = WorkflowValue.FromString("vars.arr") } },
                new WorkflowNode { Id = "step", Type = "pack.step" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "prep", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "prep", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "fe", FromPort = "exec.body", ToNode = "step", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "step", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e5", FromNode = "step", FromPort = "exec.error", ToNode = "prep", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(["0=a0", "1=a1", "0=r0", "1=r1"], seen);
    }

    [Fact]
    public async Task SingleForEach_ErrorContinueBackEdge_AdvancesWithoutResetting()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var seen = new List<string>();
        registry.Register(new DelegateNodeHandler("pack.step", (ctx, _) =>
        {
            var idx = ctx.CreateExpressionContext().CurrentIndex ?? -1;
            var item = ctx.CreateExpressionContext().CurrentItem?.AsString() ?? "";
            seen.Add($"{idx}={item}");
            return Task.FromResult(idx == 1
                ? NodeResult.Fault("SKIP_ITEM", "continue next item")
                : NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-single-fe-err-continue",
            Name = "Single ForEach Error Continue",
            Variables = new() { ["arr"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["a0","a1","a2"]""") } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new() { ["itemsExpression"] = WorkflowValue.FromString("vars.arr") } },
                new WorkflowNode { Id = "step", Type = "pack.step" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "step", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e3", FromNode = "step", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e4", FromNode = "step", FromPort = "exec.error", ToNode = "fe", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(["0=a0", "1=a1", "2=a2"], seen);
    }

    [Fact]
    public async Task SinglePassForEach_WithoutBackEdge_ProvidesCurrentItemAndIndex()
    {
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw);

        var seen = new List<string>();
        registry.Register(new DelegateNodeHandler("pack.rec", (ctx, _) =>
        {
            var idx = ctx.CreateExpressionContext().CurrentIndex ?? -1;
            var item = ctx.CreateExpressionContext().CurrentItem?.AsString() ?? "";
            seen.Add($"{idx}={item}");
            return Task.FromResult(NodeResult.Next("exec.out"));
        }));

        var wf = new WorkflowGraph
        {
            Id = "wf-single-pass-fe",
            Name = "Single Pass ForEach",
            Variables = new() { ["arr"] = new() { Type = "json", Default = WorkflowValue.FromJson("""["a0","a1"]""") } },
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "fe", Type = "core.forEach", Config = new() { ["itemsExpression"] = WorkflowValue.FromString("vars.arr") } },
                new WorkflowNode { Id = "rec", Type = "pack.rec" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "fe", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "fe", FromPort = "exec.body", ToNode = "rec", ToPort = "exec.in" }
            ]
        };

        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal(["0=a0"], seen);
    }
}
