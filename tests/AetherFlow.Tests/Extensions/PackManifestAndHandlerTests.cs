using System.Numerics;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class PackManifestAndHandlerTests
{
    private sealed class FakeIpcInvoker : IBatchIpcInvoker
    {
        public HashSet<string> LoadedPlugins { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Gate, IReadOnlyList<IpcTypedArg> Args, string ReturnType, bool MainThread)> Calls { get; } = [];
        public Func<string, IReadOnlyList<IpcTypedArg>, string, bool, CancellationToken, Task<WorkflowValue>>? OnInvoke { get; set; }

        public bool IsPluginLoaded(string pluginInternalName)
            => string.IsNullOrWhiteSpace(pluginInternalName) || LoadedPlugins.Contains(pluginInternalName);

        public Task<WorkflowValue> InvokeAsync(
            string gateName,
            IReadOnlyList<IpcTypedArg> args,
            string returnType,
            bool runOnMainThread,
            CancellationToken ct)
        {
            Calls.Add((gateName, args, returnType, runOnMainThread));
            if (OnInvoke is not null)
                return OnInvoke(gateName, args, returnType, runOnMainThread, ct);
            return Task.FromResult(WorkflowValue.Null);
        }

        public async Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(
            IReadOnlyList<IpcBatchFieldCall> calls,
            bool runOnMainThread,
            CancellationToken ct)
        {
            var map = new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in calls)
                map[c.Key] = await InvokeAsync(c.GateName, [], c.ReturnType, runOnMainThread, ct).ConfigureAwait(false);
            return map;
        }
    }

    [Fact]
    public void ShippedExamplePacks_DeserializeValidateAndBuildCompletionCapableDefinitions()
    {
        var examplesDir = RepoPaths.PathFromRoot("docs", "examples", "packs");
        Assert.True(Directory.Exists(examplesDir), $"Missing example packs directory at {examplesDir}");

        var files = Directory.GetFiles(examplesDir, "*.pack.json").OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        Assert.True(files.Length >= 2, "Expected at least vnavmesh.pack.json and lifestream.pack.json.");
        Assert.Contains(files, f => Path.GetFileName(f).Equals("vnavmesh.pack.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(files, f => Path.GetFileName(f).Equals("lifestream.pack.json", StringComparison.OrdinalIgnoreCase));

        foreach (var file in files)
        {
            var json = File.ReadAllText(file);
            var manifest = WorkflowJson.Deserialize<PackManifest>(json);
            Assert.NotNull(manifest);

            var errors = PackManifestValidator.Validate(manifest!);
            Assert.True(errors.Count == 0, $"{Path.GetFileName(file)} failed validation: {string.Join("; ", errors)}");

            foreach (var node in manifest!.Nodes)
            {
                var def = DeclarativePackNodeHandler.BuildDefinition(manifest, node);
                Assert.True(def.SupportsCompletionCondition, $"{def.TypeId} must support completion conditions.");
                Assert.StartsWith($"pack.{manifest.PackId}.", def.TypeId, StringComparison.Ordinal);
                Assert.NotEmpty(def.ExecInputs);
                Assert.NotEmpty(def.ExecOutputs);
            }
        }
    }

    [Fact]
    public void PackManifestValidator_RejectsReservedPrefixesBadColorsBadVisibleWhenAndCaps()
    {
        var badManifest = new PackManifest
        {
            PackSchemaVersion = 99,
            PackId = "Bad Pack!",
            Name = "",
            AccentColor = "not-a-color",
            Nodes =
            [
                new PackNodeManifest
                {
                    TypeId = "core.hijack",
                    DisplayName = "",
                    AccentColor = "#123",
                    ExecInputs = [new PackPortManifest { Id = "exec.in" }, new PackPortManifest { Id = "exec.in" }],
                    Parameters =
                    [
                        new PackParameterManifest { Key = "mode", FieldType = "Select", Options = [] },
                        new PackParameterManifest
                        {
                            Key = "extra",
                            FieldType = "UnknownType",
                            VisibleWhen = new ParameterCondition("missingParam", [])
                        }
                    ],
                    Ipc = new PackIpcManifest
                    {
                        Mode = "startAndPoll",
                        Gate = "",
                        ReturnType = "decimal",
                        Args = Enumerable.Range(0, 9).Select(_ => new PackIpcArgManifest { ClrType = "void" }).ToList(),
                        Poll = new PackIpcPollManifest { Gate = "", ReturnType = "void" }
                    }
                },
                new PackNodeManifest
                {
                    TypeId = "game.interactNpc",
                    DisplayName = "Shadow Game",
                    Ipc = null
                }
            ],
            StateProviders =
            [
                new PackStateProviderManifest
                {
                    Namespace = "bad ns",
                    Fields = []
                }
            ]
        };

        var errors = PackManifestValidator.Validate(badManifest);
        Assert.Contains(errors, e => e.Contains("packSchemaVersion", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("packId", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("accentColor", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("reserved 'core.*' or 'game.*'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("duplicate port id", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("Select parameter", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("unknown parameter 'missingParam'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("maximum is 8", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.poll has invalid returnType 'void'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("must define an 'ipc' binding", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Invalid stateProvider namespace", StringComparison.Ordinal));
    }

    [Fact]
    public void PackManifestValidator_RejectsEmptyNodeSuffixAndOverNodeCap()
    {
        var emptySuffix = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "demo",
            Name = "Demo",
            Nodes =
            [
                new PackNodeManifest
                {
                    TypeId = "pack.demo.",
                    DisplayName = "Trailing Dot",
                    Ipc = new PackIpcManifest { Mode = "call", Gate = "Demo.Run", ReturnType = "void" }
                }
            ]
        };
        var suffixErrors = PackManifestValidator.Validate(emptySuffix);
        Assert.Contains(suffixErrors, e => e.Contains("invalid node identifier suffix", StringComparison.OrdinalIgnoreCase));

        var overCap = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "huge",
            Name = "Huge",
            Nodes = Enumerable.Range(0, PackManifest.MaxNodesPerPack + 1)
                .Select(i => new PackNodeManifest
                {
                    TypeId = $"pack.huge.n{i}",
                    DisplayName = $"N{i}",
                    Ipc = new PackIpcManifest { Mode = "call", Gate = $"Huge.N{i}", ReturnType = "void" }
                })
                .ToList()
        };
        var capErrors = PackManifestValidator.Validate(overCap);
        Assert.Contains(capErrors, e => e.Contains($"maximum is {PackManifest.MaxNodesPerPack}", StringComparison.Ordinal));
    }

    [Fact]
    public void PackManifestValidator_HandlesHostileJsonWithExplicitNullCollectionsWithoutThrowing()
    {
        const string hostileAllNull = """
            {
              "packSchemaVersion": 1,
              "packId": "hostile",
              "name": "Hostile",
              "nodes": null,
              "stateProviders": null
            }
            """;
        var parsedAllNull = WorkflowJson.Deserialize<PackManifest>(hostileAllNull)!;
        var allNullErrors = PackManifestValidator.Validate(parsedAllNull);
        Assert.Contains(allNullErrors, e => e.Contains("at least one node or stateProvider", StringComparison.Ordinal));

        const string hostileNestedNulls = """
            {
              "packSchemaVersion": 1,
              "packId": "hostile2",
              "name": "Hostile Nested",
              "nodes": [
                {
                  "typeId": "pack.hostile2.op",
                  "displayName": "Op",
                  "execInputs": null,
                  "execOutputs": null,
                  "parameters": null,
                  "ipc": {
                    "mode": "startAndPoll",
                    "gate": "H.Run",
                    "args": null,
                    "returnType": "bool",
                    "poll": { "gate": "H.Poll", "args": null, "returnType": "bool", "untilEquals": false }
                  }
                }
              ],
              "stateProviders": [
                { "namespace": "hostile2", "label": "Hostile2", "fields": null }
              ]
            }
            """;
        var parsedNested = WorkflowJson.Deserialize<PackManifest>(hostileNestedNulls)!;
        var nestedErrors = PackManifestValidator.Validate(parsedNested);
        Assert.Contains(nestedErrors, e => e.Contains("must define at least one field", StringComparison.Ordinal));

        // BuildDefinition must also handle null port/parameter lists without throwing.
        var def = DeclarativePackNodeHandler.BuildDefinition(parsedNested, parsedNested.Nodes[0]);
        Assert.NotEmpty(def.ExecInputs);
        Assert.NotEmpty(def.ExecOutputs);
        Assert.Empty(def.Parameters);
    }

    [Fact]
    public void CoerceClrWireTypes_SeededPropertyTest_CoversAllTenWireTypesAndClampsBounds()
    {
        var rng = new Random(28001);
        for (var i = 0; i < 60; i++)
        {
            var b = rng.Next(2) == 1;
            Assert.Equal(b, PackManifestValidator.CoerceFromClrValue("bool", PackManifestValidator.CoerceToClrValue("bool", WorkflowValue.FromBool(b))).AsBool());

            var n = rng.Next(-50_000, 50_000);
            Assert.Equal(n, PackManifestValidator.CoerceFromClrValue("int", PackManifestValidator.CoerceToClrValue("int", WorkflowValue.FromInt(n))).AsInt());

            var u = (uint)rng.Next(0, 100_000);
            Assert.Equal(u, PackManifestValidator.CoerceFromClrValue("uint", PackManifestValidator.CoerceToClrValue("uint", WorkflowValue.FromInt(u))).AsInt());

            var f = (float)(rng.NextDouble() * 200.0 - 100.0);
            var coercedFloat = PackManifestValidator.CoerceFromClrValue("float", PackManifestValidator.CoerceToClrValue("float", WorkflowValue.FromDouble(f))).AsDouble();
            Assert.InRange(Math.Abs(coercedFloat - f), 0.0, 1e-3);

            var vec = new Vector3((float)rng.Next(-50, 50), (float)rng.Next(-10, 10), (float)rng.Next(-50, 50));
            var vecWf = PackManifestValidator.CoerceFromClrValue("vec3", vec);
            Assert.Equal(WorkflowValueKind.Json, vecWf.Kind);
            var roundTrippedVec = Assert.IsType<Vector3>(PackManifestValidator.CoerceToClrValue("vec3", vecWf));
            Assert.Equal(vec, roundTrippedVec);
        }

        // Clamping guards for negative uint and overflow int
        Assert.Equal(0u, Assert.IsType<uint>(PackManifestValidator.CoerceToClrValue("uint", WorkflowValue.FromInt(-42))));
        Assert.Equal(int.MaxValue, Assert.IsType<int>(PackManifestValidator.CoerceToClrValue("int", WorkflowValue.FromInt((long)int.MaxValue + 500))));
        Assert.Equal(WorkflowValueKind.Null, PackManifestValidator.CoerceFromClrValue("void", new object()).Kind);

        var jsonRoundTrip = PackManifestValidator.CoerceFromClrValue("json", "{\"ok\":true,\"n\":3}");
        Assert.Equal(WorkflowValueKind.Json, jsonRoundTrip.Kind);
    }

    [Fact]
    public async Task DeclarativePackNodeHandler_StartAndPoll_ResolvesVec3PollsAndHandlesMissingPlugin()
    {
        var manifest = WorkflowJson.Deserialize<PackManifest>(
            File.ReadAllText(RepoPaths.PathFromRoot("docs", "examples", "packs", "vnavmesh.pack.json")))!;
        var moveSpec = manifest.Nodes.Single(n => n.TypeId == "pack.vnavmesh.moveTo");

        var ipc = new FakeIpcInvoker();
        var handler = new DeclarativePackNodeHandler(manifest, moveSpec, ipc);
        var time = new ManualTimeProvider();

        // 1. Missing plugin -> IPC_NOT_READY with 0 calls.
        var missingCtx = CreateContext(
            new WorkflowNode { Id = "m1", Type = "pack.vnavmesh.moveTo", Config = new() { ["x"] = WorkflowValue.FromDouble(12.5) } },
            new FakeGameGateway(),
            time);
        var missingRes = await handler.ExecuteAsync(missingCtx, CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, missingRes.Kind);
        Assert.Equal("IPC_NOT_READY", missingRes.ErrorCode);
        Assert.Empty(ipc.Calls);

        // 2. Loaded plugin -> startAndPoll with Vec3 args, clamped interval, polls until false.
        ipc.LoadedPlugins.Add("vnavmesh");
        var pollCount = 0;
        ipc.OnInvoke = (gate, args, ret, mainThread, ct) =>
        {
            if (gate == "vnavmesh.SimpleMove.PathfindAndMoveTo")
                return Task.FromResult(WorkflowValue.FromBool(true));
            if (gate == "vnavmesh.Path.IsRunning")
            {
                pollCount++;
                return Task.FromResult(WorkflowValue.FromBool(pollCount < 3));
            }
            return Task.FromResult(WorkflowValue.Null);
        };

        var node = new WorkflowNode
        {
            Id = "m2",
            Type = "pack.vnavmesh.moveTo",
            Config = new()
            {
                ["x"] = WorkflowValue.FromDouble(10.5),
                ["y"] = WorkflowValue.FromDouble(-2.0),
                ["z"] = WorkflowValue.FromDouble(44.25),
                ["fly"] = WorkflowValue.FromBool(true),
                ["waitForArrival"] = WorkflowValue.FromBool(true),
                ["pollIntervalMs"] = WorkflowValue.FromInt(5) // below 50 ms -> clamped to 50 ms
            }
        };
        var execTask = handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);

        // Advance deterministic virtual clock in 50 ms increments once each clamped poll timer arms.
        for (var step = 0; step < 2; step++)
        {
            await time.WaitForActiveTimersAsync(1);
            Assert.Equal(TimeSpan.FromMilliseconds(50), time.GetNextTimerDelay());
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        var res = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NodeOutcomeKind.Next, res.Kind);
        Assert.Equal(3, res.Outputs!["polls"].AsInt());
        Assert.True(res.Outputs["result"].AsBool());

        // Verify start call received exact Vector3 and bool args on mainThread.
        var startCall = ipc.Calls[0];
        Assert.Equal("vnavmesh.SimpleMove.PathfindAndMoveTo", startCall.Gate);
        Assert.True(startCall.MainThread);
        Assert.Equal(new Vector3(10.5f, -2.0f, 44.25f), Assert.IsType<Vector3>(startCall.Args[0].Value));
        Assert.Equal(true, startCall.Args[1].Value);
    }

    [Fact]
    public async Task DeclarativePackNodeHandler_CancellationAndTimeout_InvokeCancelGateBestEffort()
    {
        var manifest = WorkflowJson.Deserialize<PackManifest>(
            File.ReadAllText(RepoPaths.PathFromRoot("docs", "examples", "packs", "vnavmesh.pack.json")))!;
        var moveSpec = manifest.Nodes.Single(n => n.TypeId == "pack.vnavmesh.moveTo");

        var ipc = new FakeIpcInvoker();
        ipc.LoadedPlugins.Add("vnavmesh");
        var cancelInvoked = false;

        ipc.OnInvoke = (gate, args, ret, mainThread, ct) =>
        {
            if (gate == "vnavmesh.SimpleMove.PathfindAndMoveTo")
                return Task.FromResult(WorkflowValue.FromBool(true));
            if (gate == "vnavmesh.Path.IsRunning")
                return Task.FromResult(WorkflowValue.FromBool(true)); // stays moving forever
            if (gate == "vnavmesh.Path.Stop")
            {
                cancelInvoked = true;
                return Task.FromResult(WorkflowValue.Null);
            }
            return Task.FromResult(WorkflowValue.Null);
        };

        var handler = new DeclarativePackNodeHandler(manifest, moveSpec, ipc);
        var time = new ManualTimeProvider();
        using var cts = new CancellationTokenSource();

        var node = new WorkflowNode
        {
            Id = "m_cancel",
            Type = "pack.vnavmesh.moveTo",
            Config = new()
            {
                ["waitForArrival"] = WorkflowValue.FromBool(true),
                ["pollIntervalMs"] = WorkflowValue.FromInt(100)
            }
        };

        var task = handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), cts.Token);
        await time.WaitForActiveTimersAsync(1);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cancelInvoked, "Expected cancelGate 'vnavmesh.Path.Stop' to be invoked on abort/timeout.");
    }

    [Fact]
    public async Task DeclarativePackNodeHandler_SupportsCompletionConditionAndDryRunInWorkflowRunner()
    {
        var manifest = WorkflowJson.Deserialize<PackManifest>(
            File.ReadAllText(RepoPaths.PathFromRoot("docs", "examples", "packs", "lifestream.pack.json")))!;
        var execSpec = manifest.Nodes.Single(n => n.TypeId == "pack.lifestream.executeCommand");

        var ipc = new FakeIpcInvoker();
        ipc.LoadedPlugins.Add("Lifestream");
        ipc.OnInvoke = (gate, _, _, _, _) =>
        {
            if (gate == "Lifestream.IsBusy")
                return Task.FromResult(WorkflowValue.FromBool(false));
            return Task.FromResult(WorkflowValue.Null);
        };

        var registry = new BuiltInNodeRegistry();
        registry.Register(new DeclarativePackNodeHandler(manifest, execSpec, ipc));

        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, TerritoryType = 962 }
        };
        var time = new ManualTimeProvider();
        using var runner = new WorkflowRunner(registry, gw, time: time);

        var wf = new WorkflowGraph
        {
            Id = "wf-pack-completion",
            Name = "Pack Completion Test",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "tp",
                    Type = "pack.lifestream.executeCommand",
                    Config = new()
                    {
                        ["destination"] = WorkflowValue.FromString("Old Sharlayan"),
                        ["waitUntilDone"] = WorkflowValue.FromBool(false)
                    },
                    Completion = new NodeCompletionConfig
                    {
                        Enabled = true,
                        Preset = "custom",
                        Condition = "world.territoryId == 962",
                        PollIntervalMs = 50,
                        TimeoutMs = 2000
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "tp", ToPort = "exec.in" }]
        };

        // 1. Dry-Run must never invoke live IPC!
        await runner.StartAsync(wf, new RunStartOptions(DryRun: true)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Empty(ipc.Calls);

        // 2. Live run invokes IPC and evaluates SupportsCompletionCondition = true!
        await runner.StartAsync(wf, new RunStartOptions(DryRun: false)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Single(ipc.Calls);
        Assert.Equal("Lifestream.ExecuteCommand", ipc.Calls[0].Gate);
        Assert.True(runner.LatestSnapshot.NodePins["tp"].Outputs.ContainsKey("_completionPolls"));
    }

    [Fact]
    public async Task DeclarativePackNodeHandler_NumericUntilEqualsAndPollFaultCancelGate_WorkCleanly()
    {
        var pack = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "nav",
            Name = "Nav",
            RequiredPlugin = "nav",
            Nodes =
            [
                new PackNodeManifest
                {
                    TypeId = "pack.nav.walk",
                    DisplayName = "Walk",
                    Parameters =
                    [
                        new PackParameterManifest { Key = "pos", FieldType = "String", DefaultValue = WorkflowValue.FromJson("{\"x\":1,\"y\":2,\"z\":3}") }
                    ],
                    Ipc = new PackIpcManifest
                    {
                        Mode = "startAndPoll",
                        Gate = "Nav.Start",
                        MainThread = true,
                        Args = [new PackIpcArgManifest { ClrType = "vec3", Param = "pos" }],
                        ReturnType = "bool",
                        Poll = new PackIpcPollManifest
                        {
                            Gate = "Nav.RemainingDistance",
                            MainThread = true,
                            ReturnType = "float",
                            UntilEquals = WorkflowValue.FromInt(0), // Int(0) vs Double(0.0)
                            IntervalMs = 50
                        },
                        CancelGate = "Nav.Stop"
                    }
                }
            ]
        };

        var ipc = new FakeIpcInvoker();
        ipc.LoadedPlugins.Add("nav");
        ipc.OnInvoke = (gate, _, _, _, _) => gate switch
        {
            "Nav.Start" => Task.FromResult(WorkflowValue.FromBool(true)),
            "Nav.RemainingDistance" => Task.FromResult(WorkflowValue.FromDouble(0.0)),
            _ => Task.FromResult(WorkflowValue.Null)
        };

        var handler = new DeclarativePackNodeHandler(pack, pack.Nodes[0], ipc);
        var time = new ManualTimeProvider();
        var node = new WorkflowNode
        {
            Id = "w1",
            Type = "pack.nav.walk",
            Config = new() { ["pos"] = WorkflowValue.FromJson("{\"x\":5,\"y\":6,\"z\":7}") }
        };

        var ok = await handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Next, ok.Kind);
        Assert.Equal(new Vector3(5f, 6f, 7f), Assert.IsType<Vector3>(ipc.Calls[0].Args[0].Value));

        // Poll throwing IpcInvocationException must invoke cancelGate and return Fault.
        var stopped = false;
        ipc.OnInvoke = (gate, _, _, _, _) => gate switch
        {
            "Nav.Start" => Task.FromResult(WorkflowValue.FromBool(true)),
            "Nav.RemainingDistance" => throw new IpcInvocationException("IPC_NOT_READY", "plugin unloaded mid-move"),
            "Nav.Stop" => ((Func<Task<WorkflowValue>>)(() => { stopped = true; return Task.FromResult(WorkflowValue.Null); }))(),
            _ => Task.FromResult(WorkflowValue.Null)
        };

        var fault = await handler.ExecuteAsync(CreateContext(node, new FakeGameGateway(), time), CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Fault, fault.Kind);
        Assert.Equal("IPC_NOT_READY", fault.ErrorCode);
        Assert.True(stopped);
    }

    [Fact]
    public void PackManifestValidator_RejectsEmptyArgBindingsAndUnknownParamOrPollReferences()
    {
        var manifest = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "strict",
            Name = "Strict Pack",
            Nodes =
            [
                new PackNodeManifest
                {
                    TypeId = "pack.strict.move",
                    DisplayName = "Move",
                    Parameters =
                    [
                        new PackParameterManifest { Key = "target", FieldType = "Float", DefaultValue = WorkflowValue.FromDouble(1.0) }
                    ],
                    Ipc = new PackIpcManifest
                    {
                        Mode = "startAndPoll",
                        Gate = "Strict.Start",
                        Args =
                        [
                            new PackIpcArgManifest { ClrType = "int" },
                            new PackIpcArgManifest { ClrType = "vec3" },
                            new PackIpcArgManifest { ClrType = "string", Param = "missingParam" },
                            new PackIpcArgManifest { ClrType = "vec3", X = WorkflowValue.FromString("$"), Y = WorkflowValue.FromString("$missingAxis"), Z = WorkflowValue.FromDouble(0) }
                        ],
                        ReturnType = "void",
                        Poll = new PackIpcPollManifest
                        {
                            WhenParamTrue = "missingWhen",
                            Gate = "Strict.IsRunning",
                            Args =
                            [
                                new PackIpcArgManifest { ClrType = "bool", Param = "missingPollParam" }
                            ],
                            ReturnType = "bool",
                            UntilEquals = WorkflowValue.FromBool(false)
                        }
                    }
                }
            ]
        };

        var errors = PackManifestValidator.Validate(manifest);
        Assert.Contains(errors, e => e.Contains("ipc.args[0]", StringComparison.Ordinal) && e.Contains("param", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.args[1]", StringComparison.Ordinal) && e.Contains("vec3", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.args[2]", StringComparison.Ordinal) && e.Contains("missingParam", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.args[3].x", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.args[3].y", StringComparison.Ordinal) && e.Contains("missingAxis", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("whenParamTrue", StringComparison.Ordinal) && e.Contains("missingWhen", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ipc.poll.args[0]", StringComparison.Ordinal) && e.Contains("missingPollParam", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PackManifestValidator_AndHandler_SupportByteUshortNullableVec3AndVec3Array()
    {
        Assert.Equal((byte)255, PackManifestValidator.CoerceToClrValue("byte", WorkflowValue.FromInt(999)));
        Assert.Equal((byte)0, PackManifestValidator.CoerceToClrValue("byte", WorkflowValue.FromInt(-5)));
        Assert.Equal((ushort)65535, PackManifestValidator.CoerceToClrValue("ushort", WorkflowValue.FromInt(99999)));
        Assert.Equal((ushort)0, PackManifestValidator.CoerceToClrValue("ushort", WorkflowValue.FromInt(-1)));

        Assert.Null(PackManifestValidator.CoerceToClrValue("vec3?", WorkflowValue.Null));
        Assert.Null(PackManifestValidator.CoerceToClrValue("vec3?", WorkflowValue.FromString("  ")));
        var nullableVec = Assert.IsType<Vector3>(PackManifestValidator.CoerceToClrValue("vec3?", WorkflowValue.FromJson("{\"x\":1.5,\"y\":2,\"z\":-3.25}")));
        Assert.Equal(new Vector3(1.5f, 2f, -3.25f), nullableVec);

        var vecList = Assert.IsType<List<Vector3>>(PackManifestValidator.CoerceToClrValue("vec3[]", WorkflowValue.FromJson("[{\"x\":1,\"y\":2,\"z\":3},{\"X\":4,\"Y\":5,\"Z\":6}]")));
        Assert.Equal([new Vector3(1f, 2f, 3f), new Vector3(4f, 5f, 6f)], vecList);

        Assert.Equal(42, PackManifestValidator.CoerceFromClrValue("byte", (byte)42).AsInt());
        Assert.Equal(50000, PackManifestValidator.CoerceFromClrValue("ushort", (ushort)50000).AsInt());
        Assert.Equal(WorkflowValueKind.Null, PackManifestValidator.CoerceFromClrValue("vec3?", null).Kind);
        var backNullable = PackManifestValidator.CoerceFromClrValue("vec3?", (Vector3?)new Vector3(float.NaN, 2f, float.PositiveInfinity));
        Assert.True(backNullable.TryGetJsonRoot(out var nvRoot));
        Assert.Equal(0, nvRoot.GetProperty("x").GetDouble());
        Assert.Equal(2, nvRoot.GetProperty("y").GetDouble());
        Assert.Equal(0, nvRoot.GetProperty("z").GetDouble());

        var backArray = PackManifestValidator.CoerceFromClrValue("vec3[]", new List<Vector3> { new(1f, 2f, 3f), new(float.NegativeInfinity, 5f, 6f) });
        Assert.True(backArray.TryGetJsonRoot(out var arrRoot));
        Assert.Equal(2, arrRoot.GetArrayLength());
        Assert.Equal(0, arrRoot[1].GetProperty("x").GetDouble());

        var pack = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "types",
            Name = "Types Pack",
            RequiredPlugin = "types",
            Nodes =
            [
                new PackNodeManifest
                {
                    TypeId = "pack.types.send",
                    DisplayName = "Send",
                    Parameters =
                    [
                        new PackParameterManifest { Key = "slot", FieldType = "Int", DefaultValue = WorkflowValue.FromInt(7) },
                        new PackParameterManifest { Key = "flag", FieldType = "Int", DefaultValue = WorkflowValue.FromInt(512) },
                        new PackParameterManifest { Key = "optPos", FieldType = "String", DefaultValue = WorkflowValue.FromString("") },
                        new PackParameterManifest { Key = "path", FieldType = "String", DefaultValue = WorkflowValue.FromJson("[{\"x\":1,\"y\":2,\"z\":3}]") }
                    ],
                    Ipc = new PackIpcManifest
                    {
                        Mode = "call",
                        Gate = "Types.Send",
                        Args =
                        [
                            new PackIpcArgManifest { ClrType = "byte", Param = "slot" },
                            new PackIpcArgManifest { ClrType = "ushort", Param = "flag" },
                            new PackIpcArgManifest { ClrType = "vec3?", Param = "optPos" },
                            new PackIpcArgManifest { ClrType = "vec3[]", Param = "path" }
                        ],
                        ReturnType = "vec3[]"
                    }
                }
            ]
        };

        Assert.Empty(PackManifestValidator.Validate(pack));
        var ipc = new FakeIpcInvoker();
        ipc.LoadedPlugins.Add("types");
        ipc.OnInvoke = (_, _, _, _, _) => Task.FromResult(backArray);
        var handler = new DeclarativePackNodeHandler(pack, pack.Nodes[0], ipc);

        var dry = await handler.ExecuteAsync(
            CreateContext(new WorkflowNode { Id = "t1", Type = "pack.types.send" }, new DryRunGameGateway(new FakeGameGateway(), (_, _, _) => { }), new ManualTimeProvider()),
            CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Next, dry.Kind);
        Assert.Equal("[]", dry.Outputs!["result"].AsString());

        var live = await handler.ExecuteAsync(
            CreateContext(
                new WorkflowNode
                {
                    Id = "t2",
                    Type = "pack.types.send",
                    Config = new()
                    {
                        ["slot"] = WorkflowValue.FromInt(7),
                        ["flag"] = WorkflowValue.FromInt(512),
                        ["optPos"] = WorkflowValue.FromString(""),
                        ["path"] = WorkflowValue.FromJson("[{\"x\":1,\"y\":2,\"z\":3}]")
                    }
                },
                new FakeGameGateway(),
                new ManualTimeProvider()),
            CancellationToken.None);
        Assert.Equal(NodeOutcomeKind.Next, live.Kind);
        Assert.Equal((byte)7, ipc.Calls[0].Args[0].Value);
        Assert.Equal((ushort)512, ipc.Calls[0].Args[1].Value);
        Assert.Null(ipc.Calls[0].Args[2].Value);
        Assert.Single(Assert.IsType<List<Vector3>>(ipc.Calls[0].Args[3].Value));
    }

    [Fact]
    public void DeclarativePackManager_ReloadPacks_ClearsDelegateCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"af-clear-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var spy = new SpyBatchIpcInvoker();
            using var manager = new DeclarativePackManager(tempDir, new BuiltInNodeRegistry(), new ExternalStateStore(ExpressionCatalog.Default), spy);
            _ = manager.ReloadPacks();
            Assert.Equal(1, spy.PluginInvalidations);
            Assert.Equal(1, spy.DelegateCacheClears);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class SpyBatchIpcInvoker : IBatchIpcInvoker
    {
        public int PluginInvalidations { get; private set; }
        public int DelegateCacheClears { get; private set; }
        public bool IsPluginLoaded(string pluginInternalName) => true;
        public void InvalidatePluginCache() => PluginInvalidations++;
        public void ClearDelegateCache() => DelegateCacheClears++;
        public Task<WorkflowValue> InvokeAsync(string gateName, IReadOnlyList<IpcTypedArg> args, string returnType, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult(WorkflowValue.Null);
        public Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(IReadOnlyList<IpcBatchFieldCall> calls, bool runOnMainThread, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<string, WorkflowValue>>(new Dictionary<string, WorkflowValue>());
    }

    private static NodeExecutionContext CreateContext(WorkflowNode node, IGameGateway gw, TimeProvider time)
    {
        return new NodeExecutionContext(
            node,
            gw,
            new ExpressionEvaluator(),
            time,
            new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            new Dictionary<string, int>(StringComparer.Ordinal),
            (_, _, _) => { });
    }
}
