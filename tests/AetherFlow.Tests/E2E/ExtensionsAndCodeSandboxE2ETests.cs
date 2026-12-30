using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class ExtensionsAndCodeSandboxE2ETests
{
    private const string SampleTier3Manifest = """
    {
      "apiVersion": 1,
      "addonId": "e2e_addon",
      "pluginInternalName": "E2EAddonPlugin",
      "displayName": "E2E Addon",
      "version": "1.0.0",
      "ipcPrefix": "E2EAddon.IPC",
      "queryStateMainThread": true,
      "queryStateIntervalMs": 500,
      "stateNamespace": {
        "namespace": "e2e_addon",
        "label": "E2E Addon State",
        "supportsQueryState": true,
        "pollIntervalMs": 500,
        "fields": [
          { "key": "mode", "label": "Mode", "returnType": "string", "defaultValue": "idle" }
        ]
      },
      "nodes": [
        {
          "typeId": "ext.e2e_addon.noVars",
          "displayName": "No Vars",
          "description": "Does not include variables",
          "includeVariables": false,
          "execInputs": [{ "id": "exec.in", "label": "In" }],
          "execOutputs": [{ "id": "exec.out", "label": "Out" }, { "id": "exec.error", "label": "OnError" }],
          "parameters": []
        },
        {
          "typeId": "ext.e2e_addon.withVars",
          "displayName": "With Vars",
          "description": "Includes variables",
          "includeVariables": true,
          "execInputs": [{ "id": "exec.in", "label": "In" }],
          "execOutputs": [{ "id": "exec.out", "label": "Out" }, { "id": "exec.error", "label": "OnError" }],
          "parameters": []
        }
      ]
    }
    """;

    // E2E-D6-T1-01 (#110)
    [Fact]
    public async Task E2E_D6_T1_01_SamplePackInstallCustomPack14WireTypesAndHotReload()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.PackIpc.LoadedPlugins.Add("vnavmesh");
        harness.PackIpc.LoadedPlugins.Add("CustomWirePlugin");

        var client = await harness.ConnectClientAsync();
        var listRes = await client.RpcAsync("extensions.listSamplePacks");
        Assert.True(listRes.GetProperty("ok").GetBoolean());
        var packIds = listRes.GetProperty("result").GetProperty("samples").EnumerateArray().Select(static e => e.GetProperty("packId").GetString()).ToArray();
        Assert.Contains("vnavmesh", packIds);
        Assert.Contains("lifestream", packIds);

        var cursor = client.MarkEventCursor();
        var instRes = await client.RpcAsync("extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true });
        Assert.True(instRes.GetProperty("ok").GetBoolean());
        await client.WaitForEventAsync("registry.changed", fromCursor: cursor);
        await client.WaitForEventAsync("expression.catalogChanged", fromCursor: cursor);
        await client.WaitForEventAsync("extensions.changed", fromCursor: cursor);

        const string customPackJson = """
        {
          "packSchemaVersion": 1,
          "packId": "customwire",
          "name": "Custom Wire",
          "version": "1.0.0",
          "requiredPlugin": "CustomWirePlugin",
          "nodes": [
            {
              "typeId": "pack.customwire.send",
              "displayName": "Send Wire",
              "description": "Exercises byte, ushort, vec3?, vec3[]",
              "execInputs": [{ "id": "exec.in", "label": "In" }],
              "execOutputs": [{ "id": "exec.out", "label": "Out" }, { "id": "exec.error", "label": "OnError" }],
              "parameters": [
                { "key": "b", "label": "Byte", "fieldType": "Int", "defaultValue": 5 },
                { "key": "u", "label": "UShort", "fieldType": "Int", "defaultValue": 12 },
                { "key": "pt", "label": "Point", "fieldType": "String", "defaultValue": "{\"x\":1,\"y\":2,\"z\":3}" },
                { "key": "pts", "label": "Points", "fieldType": "String", "defaultValue": "[{\"x\":4,\"y\":5,\"z\":6}]" }
              ],
              "ipc": {
                "gate": "CustomWire.Send",
                "returnType": "bool",
                "args": [
                  { "clrType": "byte", "param": "b" },
                  { "clrType": "ushort", "param": "u" },
                  { "clrType": "vec3?", "param": "pt" },
                  { "clrType": "vec3[]", "param": "pts" }
                ]
              }
            }
          ]
        }
        """;

        var impRes = await client.RpcAsync("extensions.importPack", new { json = customPackJson, overwrite = true });
        Assert.True(impRes.GetProperty("ok").GetBoolean());
        Assert.True(harness.PackIpc.InvalidatePluginCacheCalls > 0);

        var wf = new WorkflowGraph
        {
            Id = "d6-wire-wf",
            Name = "Wire WF",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "w", Type = "pack.customwire.send", Label = "Send" }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "w", ToPort = "exec.in" }]
        };
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);

        var inv = Assert.Single(harness.PackIpc.Invocations, static i => i.GateName == "CustomWire.Send");
        Assert.IsType<byte>(inv.Args[0].Value);
        Assert.IsType<ushort>(inv.Args[1].Value);
        Assert.Equal("vec3?", inv.Args[2].ClrType);
        Assert.Equal("vec3[]", inv.Args[3].ClrType);
    }

    // E2E-D6-T1-02 (#111B)
    [Fact]
    public async Task E2E_D6_T1_02_CoreCodeSandboxHappyPath_ReadOnlyIsolationAndPreflightAudit()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        Assert.Equal(22, harness.Registry.GetDefinitions().Count);

        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { Gil = 1234 };
        var wf = new WorkflowGraph
        {
            Id = "d6-code-happy",
            Name = "Code Happy",
            Variables = new(StringComparer.Ordinal)
            {
                ["multiplier"] = new() { Type = "int", Default = WorkflowValue.FromInt(3) },
                ["outTotal"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new()
                {
                    Id = "c",
                    Type = "core.code",
                    Label = "Calc",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["script"] = WorkflowValue.FromString(
                            "const res = $state.character.gil * $vars.multiplier; " +
                            "$state.character.gil = 0; $vars.multiplier = 999; " +
                            "return { total: res, label: 'ok' };")
                    }
                },
                new()
                {
                    Id = "save",
                    Type = "core.setVariable",
                    Label = "Save",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["name"] = WorkflowValue.FromString("outTotal"),
                        ["expression"] = WorkflowValue.FromString("$prev.total")
                    }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "c", FromPort = "exec.out", ToNode = "save", ToPort = "exec.in" }
            ]
        };

        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(3702L, harness.Runner.LatestSnapshot.Variables["outTotal"].AsInt());
        Assert.Equal(3L, harness.Runner.LatestSnapshot.Variables["multiplier"].AsInt());
        Assert.Equal(1234L, harness.Gateway.LatestSnapshot.Gil);

        var client = await harness.ConnectClientAsync();
        var pfRes = await client.RpcAsync("workflow.preflightImport", new { input = WorkflowJson.Serialize(wf) });
        var pf = pfRes.GetProperty("result").GetProperty("preflight");
        Assert.Equal(1, pf.GetProperty("codeNodeCount").GetInt32());
        Assert.Equal(1, pf.GetProperty("codeNodes").GetArrayLength());
    }

    // E2E-D6-T1-03 (#92)
    [Fact]
    public async Task E2E_D6_T1_03_Tier3Addon_QueryStateMainThreadAndIncludeVariablesOrdinalKeys()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.AddonTransport.LoadedPlugins.Add("E2EAddonPlugin");
        harness.AddonTransport.QueryStateHandler = (_, _, _) => Task.FromResult<string?>("{\"mode\":\"active\"}");
        var regJson = harness.AddonManager.RegisterAddon(SampleTier3Manifest);
        Assert.True(JsonDocument.Parse(regJson).RootElement.GetProperty("ok").GetBoolean());

        // Pump QueryStateMainThread via MainThreadMicroDispatcher without blocking.
        harness.AddonTransport.ResetQueryStateEnqueued();
        var tickTask = harness.AddonManager.TickMaintenanceAsync(CancellationToken.None);
        await harness.AddonTransport.OnQueryStateEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Dispatcher.Drain(maxOps: 4, maxBudgetMs: 10);
        await tickTask.WaitAsync(TimeSpan.FromSeconds(5));

        var qCall = Assert.Single(harness.AddonTransport.QueryStateCalls);
        Assert.Equal("E2EAddon.IPC", qCall.IpcPrefix);
        Assert.True(qCall.RunOnMainThread);

        var wf = new WorkflowGraph
        {
            Id = "d6-t3-vars",
            Name = "Tier 3 Vars",
            Variables = new(StringComparer.Ordinal)
            {
                ["Target"] = new() { Type = "string", Default = WorkflowValue.FromString("UPPER") },
                ["target"] = new() { Type = "string", Default = WorkflowValue.FromString("lower") }
            },
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "a", Type = "ext.e2e_addon.noVars", Label = "No Vars" },
                new() { Id = "b", Type = "ext.e2e_addon.withVars", Label = "With Vars" }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "a", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "a", FromPort = "exec.out", ToNode = "b", ToPort = "exec.in" }
            ]
        };
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(2, harness.AddonTransport.StartCalls.Count);

        using var reqA = JsonDocument.Parse(harness.AddonTransport.StartCalls[0].RequestJson);
        Assert.Empty(reqA.RootElement.GetProperty("variables").EnumerateObject());
        using var reqB = JsonDocument.Parse(harness.AddonTransport.StartCalls[1].RequestJson);
        Assert.Equal("UPPER", reqB.RootElement.GetProperty("variables").GetProperty("Target").GetString());
        Assert.Equal("lower", reqB.RootElement.GetProperty("variables").GetProperty("target").GetString());
    }

    // E2E-D6-T2-01 (#110)
    [Fact]
    public void E2E_D6_T2_01_PackManifestValidator_ChecksCrossRefsAndShippedExamples()
    {
        var bad = new PackManifest
        {
            PackSchemaVersion = 1,
            PackId = "badpack",
            Name = "Bad",
            Nodes =
            [
                new()
                {
                    TypeId = "pack.badpack.act",
                    DisplayName = "Act",
                    Ipc = new()
                    {
                        Gate = "Bad.Gate",
                        ReturnType = "void",
                        Args = [new() { ClrType = "int", Param = "missingParam" }],
                        Poll = new() { Gate = "Bad.Busy", WhenParamTrue = "missingBool" }
                    }
                }
            ]
        };
        var errors = PackManifestValidator.Validate(bad);
        Assert.NotEmpty(errors);

        foreach (var file in new[] { "vnavmesh.pack.json", "lifestream.pack.json" })
        {
            var path = RepoPaths.PathFromRoot("docs", "examples", "packs", file);
            var manifest = JsonSerializer.Deserialize<PackManifest>(File.ReadAllText(path), WorkflowJson.Options)!;
            Assert.Empty(PackManifestValidator.Validate(manifest));
        }
    }

    // E2E-D6-T2-02 (#110)
    [Fact]
    public void E2E_D6_T2_02_Tier3ReferenceAddonManifest_ValidatesCleanly()
    {
        var path = RepoPaths.PathFromRoot("docs", "examples", "addon", "manifest.json");
        var manifest = JsonSerializer.Deserialize<Tier3AddonManifest>(File.ReadAllText(path), WorkflowJson.Options)!;
        Assert.Empty(Tier3AddonManifestValidator.Validate(manifest));
    }

    // E2E-D6-T2-03 (#111B)
    [Fact]
    public async Task E2E_D6_T2_03_CoreCodePreparedCacheReuse_ZeroGlobalLeakageAndScalarReturns()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var wf = new WorkflowGraph
        {
            Id = "d6-code-loop",
            Name = "Code Loop",
            Variables = new(StringComparer.Ordinal)
            {
                ["sum"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
            },
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "f", Type = "core.for", Label = "For 20", Config = new(StringComparer.Ordinal) { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(20), ["step"] = WorkflowValue.FromInt(1), ["indexVar"] = WorkflowValue.FromString("i") } },
                new()
                {
                    Id = "c",
                    Type = "core.code",
                    Label = "Scalar",
                    Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("if (typeof globalThis.leak !== 'undefined') return -1; globalThis.leak = 1; return $vars.i + 1;") }
                },
                new()
                {
                    Id = "acc",
                    Type = "core.setVariable",
                    Label = "Sum",
                    Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("sum"), ["expression"] = WorkflowValue.FromString("vars.sum + $prev.result") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "c", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "c", FromPort = "exec.out", ToNode = "acc", ToPort = "exec.in" },
                new() { Id = "e4", FromNode = "acc", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        // sum(1..20) = 210 proves zero cross-iteration globalThis.leak.
        Assert.Equal(210L, harness.Runner.LatestSnapshot.Variables["sum"].AsInt());
    }

    // E2E-D6-T3-01 (#111B)
    [Fact]
    public async Task E2E_D6_T3_01_CoreCodeSandbox_BlocksDosAndClrEscapes()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var syntaxWf = new WorkflowGraph
        {
            Id = "d6-syntax-err",
            Name = "Syntax Err",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "c", Type = "core.code", Label = "Bad", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("const x = ;") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };
        Assert.NotEmpty(WorkflowValidator.ValidateForRun(syntaxWf, harness.Registry));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Runner.StartAsync(syntaxWf, new RunStartOptions()));

        var hostileScripts = new[]
        {
            "while (true) {}",
            "const a = new Array(1000000000); a.fill('x');",
            "function f(n) { return f(n + 1); } f(0);",
            "return System.IO.File.ReadAllText('/etc/passwd');",
            "return importNamespace('System.IO');"
        };

        for (var i = 0; i < hostileScripts.Length; i++)
        {
            var wf = new WorkflowGraph
            {
                Id = $"d6-hostile-{i}",
                Name = $"Hostile {i}",
                Variables = new(StringComparer.Ordinal)
                {
                    ["lastErrorCode"] = new() { Type = "string", Default = WorkflowValue.FromString("") },
                    ["caught"] = new() { Type = "bool", Default = WorkflowValue.FromBool(false) }
                },
                Nodes =
                [
                    new() { Id = "s", Type = "core.start", Label = "Start" },
                    new()
                    {
                        Id = "c",
                        Type = "core.code",
                        Label = "Hostile",
                        Config = new(StringComparer.Ordinal)
                        {
                            ["script"] = WorkflowValue.FromString(hostileScripts[i]),
                            ["timeoutMs"] = WorkflowValue.FromInt(250)
                        }
                    },
                    new()
                    {
                        Id = "e",
                        Type = "core.setVariable",
                        Label = "Catch",
                        Config = new(StringComparer.Ordinal) { ["name"] = WorkflowValue.FromString("caught"), ["expression"] = WorkflowValue.FromString("true") }
                    }
                ],
                Edges =
                [
                    new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" },
                    new() { Id = "e2", FromNode = "c", FromPort = "exec.error", ToNode = "e", ToPort = "exec.in" }
                ]
            };

            await harness.Runner.StartAsync(wf, new RunStartOptions());
            Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
            Assert.True(harness.Runner.LatestSnapshot.Variables["caught"].AsBool());
            var errCode = harness.Runner.LatestSnapshot.Variables["lastErrorCode"].AsString();
            Assert.True(errCode is "SCRIPT_ERROR" or "TIMEOUT", $"Unexpected errorCode '{errCode}' for script #{i}.");
        }

        // Healthy run still succeeds afterward.
        var okWf = new WorkflowGraph
        {
            Id = "d6-healthy-after",
            Name = "Healthy",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "c", Type = "core.code", Label = "Ok", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return 42;") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };
        await harness.Runner.StartAsync(okWf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(42L, harness.Runner.LatestSnapshot.NodePins["c"].Outputs["result"].AsInt());
    }

    // E2E-D6-T3-02 (#92)
    [Fact]
    public async Task E2E_D6_T3_02_Tier3SecurityAndProtocolCaps()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        harness.AddonTransport.LoadedPlugins.Add("E2EAddonPlugin");

        Assert.False(JsonDocument.Parse(harness.AddonManager.RegisterAddon(SampleTier3Manifest.Replace("\"apiVersion\": 1", "\"apiVersion\": 0", StringComparison.Ordinal))).RootElement.GetProperty("ok").GetBoolean());
        Assert.False(JsonDocument.Parse(harness.AddonManager.RegisterAddon(SampleTier3Manifest.Replace("\"apiVersion\": 1", "\"apiVersion\": 99", StringComparison.Ordinal))).RootElement.GetProperty("ok").GetBoolean());

        // Register validly, then reject hijack by PluginB.
        Assert.True(JsonDocument.Parse(harness.AddonManager.RegisterAddon(SampleTier3Manifest)).RootElement.GetProperty("ok").GetBoolean());
        var hijack = SampleTier3Manifest.Replace("\"E2EAddonPlugin\"", "\"PluginB\"", StringComparison.Ordinal);
        Assert.False(JsonDocument.Parse(harness.AddonManager.RegisterAddon(hijack)).RootElement.GetProperty("ok").GetBoolean());

        // PushState > 64 KiB rejected.
        Assert.False(harness.AddonManager.PushState("e2e_addon", "{\"big\":\"" + new string('a', Tier3AddonManifest.MaxPushStateBytes + 1024) + "\"}"));

        // >256 KiB .Start response triggers ADDON_PROTOCOL_ERROR + best-effort .Cancel.
        harness.AddonTransport.StartHandler = (_, _, _, _, _) =>
            Task.FromResult("{\"status\":\"completed\",\"outputs\":{\"blob\":\"" + new string('z', Tier3AddonManifest.MaxExecuteResponseBytes + 1024) + "\"}}");
        var wf = new WorkflowGraph
        {
            Id = "d6-cap-wf",
            Name = "Cap WF",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "a", Type = "ext.e2e_addon.noVars", Label = "Big" }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "a", ToPort = "exec.in" }]
        };
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Faulted, harness.Runner.LatestSnapshot.Status);
        Assert.Equal("ADDON_PROTOCOL_ERROR", harness.Runner.LatestSnapshot.NodePins["a"].ErrorCode);
        Assert.NotEmpty(harness.AddonTransport.CancelCalls);

        // Unregister frees addonId for re-registration.
        Assert.True(harness.AddonManager.UnregisterAddon("e2e_addon"));
        Assert.True(JsonDocument.Parse(harness.AddonManager.RegisterAddon(hijack)).RootElement.GetProperty("ok").GetBoolean());
    }

    // E2E-T4-04 (#68, #111A/B, #112)
    [Fact]
    public async Task E2E_T4_04_HostileImportAndCodeSandboxDefenseInDepth()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        Assert.False(WorkflowGraph.IsValidId("CON"));
        Assert.False(WorkflowGraph.IsValidId("lpt1"));

        var deep = string.Join(" + ", Enumerable.Repeat("1", ExpressionEvaluator.MaxParseDepth + 10));
        var bombWf = new WorkflowGraph
        {
            Id = "t4-04-bomb",
            Name = "Bomb",
            Triggers = [new() { Id = "t1", Kind = WorkflowTriggerKind.GameState, Condition = deep }],
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "c", Type = "core.code", Label = "Loop", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("while(true){}"), ["timeoutMs"] = WorkflowValue.FromInt(200) } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        };
        Assert.NotEmpty(WorkflowValidator.ValidateForRun(bombWf, harness.Registry));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Runner.StartAsync(bombWf, new RunStartOptions()));
    }

    // E2E-T4-07 (#73, #91, #92, #110, #111B)
    [Fact]
    public async Task E2E_T4_07_FullThreeTierCoexistenceHotReloadAndGhostNodePreservation()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.PackIpc.LoadedPlugins.Add("vnavmesh");
        harness.AddonTransport.LoadedPlugins.Add("E2EAddonPlugin");

        var client = await harness.ConnectClientAsync();
        await client.RpcAsync("extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true });
        Assert.True(JsonDocument.Parse(harness.AddonManager.RegisterAddon(SampleTier3Manifest)).RootElement.GetProperty("ok").GetBoolean());

        harness.AddonTransport.ResetQueryStateEnqueued();
        var tick = harness.AddonManager.TickMaintenanceAsync(CancellationToken.None);
        await harness.AddonTransport.OnQueryStateEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Dispatcher.Drain(maxOps: 4, maxBudgetMs: 10);
        await tick.WaitAsync(TimeSpan.FromSeconds(5));

        var wf = new WorkflowGraph
        {
            Id = "t4-07-ghost",
            Name = "Ghost Check",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "a", Type = "ext.e2e_addon.noVars", Label = "Addon" },
                new() { Id = "c", Type = "core.code", Label = "Code", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return 7;") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "a", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "a", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }
            ]
        };
        await harness.Runner.StartAsync(wf, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);

        // Unload Tier 3 addon -> Ghost Node warning on Save, error on Run.
        Assert.True(harness.AddonManager.UnregisterAddon("e2e_addon"));
        var saveIssues = WorkflowValidator.ValidateForSave(wf, harness.Registry);
        var runIssues = WorkflowValidator.ValidateForRun(wf, harness.Registry);
        Assert.DoesNotContain(saveIssues, static i => i.Severity == ValidationSeverity.Error);
        Assert.Contains(runIssues, static i => i.Severity == ValidationSeverity.Error);
    }
}
