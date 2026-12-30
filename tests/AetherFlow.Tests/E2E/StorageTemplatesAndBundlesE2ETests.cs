using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class StorageTemplatesAndBundlesE2ETests
{
    private static readonly string[] ExpectedTemplateIds =
    [
        "leve-turnin",
        "repeat-npc-menu",
        "dialog-yesno-guard",
        "resilient-retry-pattern",
        "subworkflow-caller",
        "json-batch-pipeline",
        "typed-subworkflow-worker"
    ];

    private static string EncodeFakeBundle(string rawJson)
    {
        var inputBytes = Encoding.UTF8.GetBytes(rawJson);
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(inputBytes);
        var b64 = Convert.ToBase64String(ms.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return WorkflowShareCodec.BundlePrefix + b64;
    }

    private static WorkflowGraph BuildThreeWorkflowChain(string rootId, string midId, string leafId)
    {
        var leaf = new WorkflowGraph
        {
            Id = leafId,
            Name = "Leaf",
            Nodes =
            [
                new() { Id = "l_start", Type = "core.start", Label = "Start" },
                new() { Id = "l_code", Type = "core.code", Label = "Code", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return { ok: true };") } }
            ],
            Edges = [new() { Id = "le1", FromNode = "l_start", FromPort = "exec.out", ToNode = "l_code", ToPort = "exec.in" }]
        };
        var mid = new WorkflowGraph
        {
            Id = midId,
            Name = "Mid",
            Nodes =
            [
                new() { Id = "m_start", Type = "core.start", Label = "Start" },
                new() { Id = "m_sub", Type = "core.subWorkflow", Label = "Call Leaf", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString(leafId) } }
            ],
            Edges = [new() { Id = "me1", FromNode = "m_start", FromPort = "exec.out", ToNode = "m_sub", ToPort = "exec.in" }]
        };
        return new WorkflowGraph
        {
            Id = rootId,
            Name = "Root",
            TriggersEnabled = true,
            Triggers =
            [
                new()
                {
                    Id = "tr_chat",
                    Kind = WorkflowTriggerKind.Chat,
                    Enabled = true,
                    ChatPattern = "ping",
                    SenderFilter = "GM"
                }
            ],
            Nodes =
            [
                new() { Id = "r_start", Type = "core.start", Label = "Start" },
                new() { Id = "r_sub", Type = "core.subWorkflow", Label = "Call Mid", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString(midId) } },
                new() { Id = "r_log", Type = "core.log", Label = "Check Ext", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Busy={{ ext.lifestream.isBusy }}") } },
                new() { Id = "r_pack", Type = "pack.vnavmesh.moveTo", Label = "Move" }
            ],
            Edges =
            [
                new() { Id = "re1", FromNode = "r_start", FromPort = "exec.out", ToNode = "r_sub", ToPort = "exec.in" },
                new() { Id = "re2", FromNode = "r_sub", FromPort = "exec.out", ToNode = "r_log", ToPort = "exec.in" },
                new() { Id = "re3", FromNode = "r_log", FromPort = "exec.out", ToNode = "r_pack", ToPort = "exec.in" }
            ]
        };
    }

    // E2E-D4-T1-01 (#111A)
    [Fact]
    public async Task E2E_D4_T1_01_Af1bBundleRoundTrip_ConflictPreflightAndAtomicImport()
    {
        await using var src = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var root = BuildThreeWorkflowChain("d4-b-root", "d4-b-mid", "d4-b-leaf");
        var mid = new WorkflowGraph
        {
            Id = "d4-b-mid",
            Name = "Mid",
            Nodes =
            [
                new() { Id = "m_start", Type = "core.start", Label = "Start" },
                new() { Id = "m_sub", Type = "core.subWorkflow", Label = "Call Leaf", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d4-b-leaf") } }
            ],
            Edges = [new() { Id = "me1", FromNode = "m_start", FromPort = "exec.out", ToNode = "m_sub", ToPort = "exec.in" }]
        };
        var leaf = new WorkflowGraph
        {
            Id = "d4-b-leaf",
            Name = "Leaf",
            Nodes =
            [
                new() { Id = "l_start", Type = "core.start", Label = "Start" },
                new() { Id = "l_code", Type = "core.code", Label = "Code", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return { ok: true };") } }
            ],
            Edges = [new() { Id = "le1", FromNode = "l_start", FromPort = "exec.out", ToNode = "l_code", ToPort = "exec.in" }]
        };

        src.Repository.Save(leaf);
        src.Repository.Save(mid);
        src.Repository.Save(root);

        var bundleCode = WorkflowShareCodec.EncodeBundle(root, src.Repository, sanitize: true);
        Assert.StartsWith(WorkflowShareCodec.BundlePrefix, bundleCode, StringComparison.Ordinal);

        Assert.True(WorkflowShareCodec.TryDecodeBundle(bundleCode, out var decoded, out var err), err);
        Assert.NotNull(decoded);
        Assert.Equal(3, decoded!.Workflows.Count);

        await using var dst = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var cleanPreflight = WorkflowShareCodec.AnalyzeBundlePreflight(decoded, dst.Registry, dst.Repository, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.True(cleanPreflight.IsBundle);
        Assert.False(cleanPreflight.HasChatSenderFilter);
        Assert.False(cleanPreflight.HadTriggersEnabled);
        Assert.Equal(1, cleanPreflight.CodeNodeCount);

        // Save conflicting mid workflow and check conflict preflight.
        dst.Repository.Save(mid with { Name = "Existing Mid" });
        var conflictIds = dst.Repository.ListAll().Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var conflictPreflight = WorkflowShareCodec.AnalyzeBundlePreflight(decoded, dst.Registry, dst.Repository, conflictIds);
        Assert.Contains(conflictPreflight.BundleWorkflows!, static b => b.OriginalId == "d4-b-mid" && b.IdConflict);

        // Atomic import with overwrite=true replaces cleanly.
        var imported = dst.Repository.ImportBundle(bundleCode, defaultOverwrite: true);
        Assert.Equal(3, imported.ImportedWorkflows.Count);
        var importedRoot = dst.Repository.Get("d4-b-root")!;
        Assert.False(importedRoot.TriggersEnabled);
        Assert.NotNull(importedRoot.Triggers);
        Assert.Null(importedRoot.Triggers![0].SenderFilter);

        // Legacy AF1: single workflow share code still decodes unchanged.
        var singleCode = WorkflowShareCodec.Encode(leaf, sanitize: false);
        Assert.StartsWith(WorkflowShareCodec.Prefix, singleCode, StringComparison.Ordinal);
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(singleCode, out var singleDecoded, out var singleErr), singleErr);
        Assert.Equal("d4-b-leaf", singleDecoded!.Id);
    }

    // E2E-D4-T1-02 (#111A)
    [Fact]
    public async Task E2E_D4_T1_02_WorkflowSchemaMigration_PreservesAdditiveExtensionData()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        const string json = """
        {
          "schemaVersion": 1,
          "id": "d4-ext-data",
          "name": "Ext Data",
          "futureGraphField": { "nested": 42 },
          "nodes": [
            {
              "id": "n_start",
              "type": "core.start",
              "label": "Start",
              "futureNodeFlag": true
            }
          ],
          "edges": []
        }
        """;

        var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(json);
        Assert.NotNull(migrated.Workflow);
        var wf = migrated.Workflow!;
        Assert.Equal(1, wf.SchemaVersion);
        Assert.NotNull(wf.ExtensionData);
        Assert.True(wf.ExtensionData!.ContainsKey("futureGraphField"));
        Assert.True(wf.Nodes[0].ExtensionData!.ContainsKey("futureNodeFlag"));

        harness.Repository.Save(wf);
        var reloaded = harness.Repository.Get("d4-ext-data");
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.ExtensionData!.ContainsKey("futureGraphField"));
        Assert.True(reloaded.Nodes[0].ExtensionData!.ContainsKey("futureNodeFlag"));
        Assert.DoesNotContain(WorkflowValidator.ValidateForRun(reloaded, harness.Registry), static i => i.Severity == ValidationSeverity.Error);

        await harness.Runner.StartAsync(reloaded, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
    }

    // E2E-D4-T1-03 (#116)
    [Fact]
    public async Task E2E_D4_T1_03_AllSevenStarterTemplates_ValidateDryRunAndRoundTrip()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.Repository.EnsureStarterWorkflow();
        harness.Gateway.SetItemCount(36116, true, 30);
        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { LeveAllowances = 3, IsOccupied = false };

        var summaries = WorkflowTemplates.GetSummaries();
        Assert.Equal(7, summaries.Count);
        foreach (var id in ExpectedTemplateIds)
            Assert.Contains(summaries, s => s.Id == id);

        var client = await harness.ConnectClientAsync();
        var listRes = await client.RpcAsync("template.list");
        Assert.True(listRes.GetProperty("ok").GetBoolean());
        Assert.Equal(7, listRes.GetProperty("result").GetArrayLength());

        foreach (var templateId in ExpectedTemplateIds)
        {
            var wf = WorkflowTemplates.TryCreate(templateId);
            Assert.NotNull(wf);
            var issues = WorkflowValidator.ValidateForRun(wf!, harness.Registry, harness.Repository);
            Assert.DoesNotContain(issues, static i => i.Severity == ValidationSeverity.Error);

            var runTask = harness.Runner.StartAsync(wf!, new RunStartOptions(DryRun: true));
            await harness.DriveClockUntilCompleteAsync(runTask);
            Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);

            var code = WorkflowShareCodec.Encode(wf!, sanitize: true);
            Assert.True(WorkflowShareCodec.TryDecodeShareCode(code, out var decoded, out var err), err);
            Assert.Equal(wf!.Id, decoded!.Id);
        }
    }

    // E2E-D4-T1-04 (#76, B6, #91)
    [Fact]
    public async Task E2E_D4_T1_04_WsPreflightAudit_SanitizeStrip_AndPositiveControlDisarmProof()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true, AutoStartTriggerEngine: false));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.PackIpc.LoadedPlugins.Add("vnavmesh");
        var client = await harness.ConnectClientAsync();
        await client.RpcAsync("extensions.installSamplePack", new { packId = "vnavmesh", overwrite = true });

        var wf = new WorkflowGraph
        {
            Id = "d4-audit-wf",
            Name = "Audit WF",
            TriggersEnabled = true,
            Triggers =
            [
                new() { Id = "tr_hk", Kind = WorkflowTriggerKind.Hotkey, Enabled = true, Hotkey = "Ctrl+Shift+M" },
                new() { Id = "tr_chat", Kind = WorkflowTriggerKind.Chat, Enabled = true, ChatPattern = "deploy", SenderFilter = "GM" }
            ],
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "p", Type = "pack.vnavmesh.moveTo", Label = "Move" },
                new() { Id = "l", Type = "core.log", Label = "Ext", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("{{ ext.lifestream.isBusy }}") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "p", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "p", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }
            ]
        };

        var rawJson = WorkflowJson.Serialize(wf);
        var pfRes = await client.RpcAsync("workflow.preflightImport", new { input = rawJson });
        Assert.True(pfRes.GetProperty("ok").GetBoolean());
        var pf = pfRes.GetProperty("result").GetProperty("preflight");
        Assert.Equal(2, pf.GetProperty("triggerCount").GetInt32());
        Assert.True(pf.GetProperty("hadTriggersEnabled").GetBoolean());
        Assert.True(pf.GetProperty("hasChatSenderFilter").GetBoolean());
        var missingPacks = pf.GetProperty("missingPacks").EnumerateArray().Select(static e => e.GetString()).ToArray();
        Assert.DoesNotContain("pack.vnavmesh", missingPacks);
        Assert.Contains("ext.lifestream", missingPacks);

        // Sanitize export strips SenderFilter and disables TriggersEnabled.
        harness.Repository.Save(wf);
        var expRes = await client.RpcAsync("workflow.exportShareCode", new { id = wf.Id, sanitize = true });
        Assert.True(expRes.GetProperty("ok").GetBoolean());
        var code = expRes.GetProperty("result").GetProperty("code").GetString()!;
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(code, out var sanitized, out _));
        Assert.False(sanitized!.TriggersEnabled);
        Assert.NotNull(sanitized.Triggers);
        Assert.Null(sanitized.Triggers!.Single(static t => t.Kind == WorkflowTriggerKind.Chat).SenderFilter);

        // B6: Import raw JSON -> disarmed on import -> 0 fires after advancing clock.
        var impRes = await client.RpcAsync("workflow.import", new { input = rawJson, targetId = "d4-imported-disarmed", overwrite = true });
        Assert.True(impRes.GetProperty("ok").GetBoolean());
        Assert.False(harness.Repository.Get("d4-imported-disarmed")!.TriggersEnabled);

        var fires = new List<string>();
        harness.TriggerEngine.TriggerFired += evt =>
        {
            lock (fires)
                fires.Add(evt.WorkflowId);
        };
        harness.TriggerEngine.SetArmed(true);
        harness.TriggerEngine.RebuildIndex();

        harness.TriggerEngine.EnqueueChatEvent(new ChatTriggerEvent(harness.Time.GetUtcNow(), "Say", "GM", "deploy"));
        harness.Time.AdvanceMilliseconds(1000);
        await harness.TriggerEngine.TickOnceAsync();
        Assert.DoesNotContain("d4-imported-disarmed", fires);

        // Positive control: enable triggers on a copy, enqueue a FRESH ChatTriggerEvent, advance clock -> fires once.
        await client.RpcAsync("workflow.import", new { input = rawJson, targetId = "d4-pos-control", overwrite = true });
        var enableRes = await client.RpcAsync("triggers.setWorkflowEnabled", new { workflowId = "d4-pos-control", enabled = true });
        Assert.True(enableRes.GetProperty("ok").GetBoolean());
        harness.TriggerEngine.RebuildIndex();
        harness.TriggerEngine.EnqueueChatEvent(new ChatTriggerEvent(harness.Time.GetUtcNow(), "Say", "GM", "deploy"));
        harness.Time.AdvanceMilliseconds(1000);
        await harness.TriggerEngine.TickOnceAsync();
        Assert.Single(fires, static id => id == "d4-pos-control");
    }

    // E2E-D4-T1-05 (#98)
    [Fact]
    public async Task E2E_D4_T1_05_WorkflowRepositoryCache_InvalidatesOnExternalDiskEdit()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var wf = new WorkflowGraph
        {
            Id = "d4-disk-edit",
            Name = "Original Name",
            Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }]
        };
        harness.Repository.Save(wf);
        Assert.Equal("Original Name", harness.Repository.Get("d4-disk-edit")!.Name);
        Assert.Equal("Original Name", harness.Repository.Get("d4-disk-edit")!.Name);

        var filePath = Path.Combine(harness.WorkflowsDir, "d4-disk-edit.json");
        var updated = wf with { Name = "Updated Externally On Disk" };
        File.WriteAllText(filePath, WorkflowJson.Serialize(updated));
        File.SetLastWriteTimeUtc(filePath, File.GetLastWriteTimeUtc(filePath).AddSeconds(2));

        Assert.Equal("Updated Externally On Disk", harness.Repository.Get("d4-disk-edit")!.Name);
    }

    // E2E-D4-T2-01 (#91)
    [Fact]
    public void E2E_D4_T2_01_InferRequiredPacks_NoFalsePositiveFromPlainStringLiterals()
    {
        var wf = new WorkflowGraph
        {
            Id = "d4-literal-pack",
            Name = "Literal Pack",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "l1", Type = "core.log", Label = "Prose", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Check ext.vnavmesh.isReady in docs") } },
                new() { Id = "l2", Type = "core.log", Label = "Literal", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("'ext.vnavmesh.isReady'") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l1", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "l1", FromPort = "exec.out", ToNode = "l2", ToPort = "exec.in" }
            ]
        };

        var plainPacks = WorkflowShareCodec.AnalyzePreflight(wf, "json", new BuiltInNodeRegistry(), null, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).RequiredPacks;
        Assert.DoesNotContain("ext.vnavmesh", plainPacks);

        var exprWf = wf with
        {
            Nodes =
            [
                .. wf.Nodes,
                new() { Id = "l3", Type = "core.log", Label = "Expr", Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString("Ready: {{ ext.vnavmesh.isReady }}") } }
            ]
        };
        var exprPacks = WorkflowShareCodec.AnalyzePreflight(exprWf, "json", new BuiltInNodeRegistry(), null, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).RequiredPacks;
        Assert.Contains("ext.vnavmesh", exprPacks);
    }

    // E2E-D4-T2-02 (#69, #93, #98, #103)
    [Fact]
    public async Task E2E_D4_T2_02_ExecutionHistoryPruningAndCoalescedAsyncSaver_UnderContention()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"af-d4-cont-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new ExecutionHistoryStore(tempDir, persistEnabled: true, maxRecords: 10, maxTotalBytes: 24 * 1024);
            var writerTasks = Enumerable.Range(0, 25).Select(i => Task.Run(() =>
            {
                store.Record(new RunHistoryDetail(
                    Summary: new RunSummary(
                        RunId: $"run-{i:D3}",
                        WorkflowId: "wf-cont",
                        WorkflowName: "Contention",
                        Status: RunStatus.Completed,
                        StatusReason: null,
                        StepsExecuted: 2,
                        StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-i),
                        FinishedAtUtc: DateTimeOffset.UtcNow,
                        DurationMs: 10),
                    Trace: [],
                    Logs: [new RunLogEntry(DateTimeOffset.UtcNow, "INFO", "n1", new string('x', 500))],
                    NodePins: new Dictionary<string, NodePinSnapshot>(StringComparer.Ordinal),
                    FinalVariables: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                    CallStack: []));
                if (i % 5 == 0)
                    store.ApplySettings(true, 10);
            })).ToArray();

            await Task.WhenAll(writerTasks).WaitAsync(TimeSpan.FromSeconds(10));
            await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(store.GetSummaries().Count <= 10);

            var saveCalls = 0;
            var faultedOnce = 0;
            var errors = 0;
            using (var saver = new CoalescedAsyncSaver(
                () =>
                {
                    var n = Interlocked.Increment(ref saveCalls);
                    if (n == 1 && Interlocked.Exchange(ref faultedOnce, 1) == 0)
                        throw new IOException("Transient save fault");
                },
                _ => Interlocked.Increment(ref errors)))
            {
                for (var i = 0; i < 50; i++)
                    saver.RequestSave();
            }

            Assert.True(saveCalls >= 1);
            Assert.True(errors <= 1);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // E2E-D4-T2-03 (#93)
    [Fact]
    public void E2E_D4_T2_03_PluginSettingsSnapshotNormalize_ClampsAllBoundaries()
    {
        var negatives = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot
        {
            WebServerPort = 0,
            MaxExecutionHistoryRecords = -5,
            MaxLogsPerRunRecord = 0,
            StuckWatchdogThreshold = -5,
            LogLevel = "INVALID",
            Theme = "NEON"
        });
        Assert.Equal(PluginSettingsSnapshot.DefaultWebServerPort, negatives.WebServerPort);
        Assert.Equal(PluginSettingsSnapshot.DefaultMaxExecutionHistoryRecords, negatives.MaxExecutionHistoryRecords);
        Assert.Equal(PluginSettingsSnapshot.DefaultMaxLogsPerRunRecord, negatives.MaxLogsPerRunRecord);
        Assert.Equal(0, negatives.StuckWatchdogThreshold);
        Assert.Equal("INFO", negatives.LogLevel);
        Assert.Equal("dark", negatives.Theme);

        var highs = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot
        {
            WebServerPort = 999999,
            MaxExecutionHistoryRecords = 999999,
            MaxLogsPerRunRecord = 999999,
            StuckWatchdogThreshold = 999999,
            LogLevel = "warn",
            Theme = "LIGHT"
        });
        Assert.Equal(PluginSettingsSnapshot.MaxWebServerPort, highs.WebServerPort);
        Assert.Equal(PluginSettingsSnapshot.MaxExecutionHistoryRecordsLimit, highs.MaxExecutionHistoryRecords);
        Assert.Equal(PluginSettingsSnapshot.MaxLogsPerRunRecordLimit, highs.MaxLogsPerRunRecord);
        Assert.Equal(PluginSettingsSnapshot.MaxStuckWatchdogThreshold, highs.StuckWatchdogThreshold);
        Assert.Equal("WARN", highs.LogLevel);
        Assert.Equal("light", highs.Theme);
    }

    // E2E-D4-T2-04 (#111A)
    [Fact]
    public async Task E2E_D4_T2_04_CyclicSubWorkflowGraph_EncodesAf1bWithoutOverflow()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var a = new WorkflowGraph
        {
            Id = "d4-cyc-a",
            Name = "Cycle A",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "sub", Type = "core.subWorkflow", Label = "To B", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d4-cyc-b") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "sub", ToPort = "exec.in" }]
        };
        var b = new WorkflowGraph
        {
            Id = "d4-cyc-b",
            Name = "Cycle B",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "sub", Type = "core.subWorkflow", Label = "To A", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d4-cyc-a") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "sub", ToPort = "exec.in" }]
        };
        harness.Repository.Save(a);
        harness.Repository.Save(b);

        var bundleCode = WorkflowShareCodec.EncodeBundle(a, harness.Repository, sanitize: false);
        Assert.True(WorkflowShareCodec.TryDecodeBundle(bundleCode, out var decoded, out var err), err);
        Assert.Equal(2, decoded!.Workflows.Count);
    }

    // E2E-D4-T3-01 (#111A)
    [Fact]
    public async Task E2E_D4_T3_01_Af1bBombGuardsAndAtomicRollback_WriteZeroPartialFiles()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));

        // 1. Decompressed > 1 MiB zip bomb.
        var bombJson = "{\"bundleVersion\":1,\"rootWorkflowId\":\"x\",\"pad\":\"" + new string('a', WorkflowShareCodec.MaxDecompressedBytes + 4096) + "\"}";
        var bombCode = EncodeFakeBundle(bombJson);
        Assert.False(WorkflowShareCodec.TryDecodeBundle(bombCode, out _, out _));

        // 2. 17-workflow bundle rejected.
        var tooMany = Enumerable.Range(0, WorkflowShareCodec.MaxBundleWorkflows + 1)
            .Select(i => new WorkflowGraph { Id = $"wf-{i}", Name = $"WF {i}", Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }] })
            .ToList();
        var seventeenJson = JsonSerializer.Serialize(new { bundleVersion = 1, rootWorkflowId = "wf-0", workflows = tooMany }, WorkflowJson.Options);
        var seventeenCode = EncodeFakeBundle(seventeenJson);
        Assert.False(WorkflowShareCodec.TryDecodeBundle(seventeenCode, out _, out _));

        // 3. Atomic conflict rollback: existing child blocks overwrite=false leaving 0 partial writes.
        var existingChild = new WorkflowGraph { Id = "d4-rb-child", Name = "Keep Me", Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }] };
        var newRoot = new WorkflowGraph
        {
            Id = "d4-rb-root",
            Name = "New Root",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "sub", Type = "core.subWorkflow", Label = "Sub", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("d4-rb-child") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "sub", ToPort = "exec.in" }]
        };
        await using var src = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        src.Repository.Save(existingChild);
        src.Repository.Save(newRoot);
        var validBundle = WorkflowShareCodec.EncodeBundle(newRoot, src.Repository, sanitize: false);

        harness.Repository.Save(existingChild);
        Assert.Throws<InvalidOperationException>(() => harness.Repository.ImportBundle(validBundle, defaultOverwrite: false));
        Assert.Null(harness.Repository.Get("d4-rb-root"));
    }

    // E2E-D4-T3-02 (#112)
    [Fact]
    public async Task E2E_D4_T3_02_CorruptJsonOnDisk_ReturnsNullWithWarningAndKeepsHealthySiblings()
    {
        var warnings = new List<string>();
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: false,
            OnRepositoryWarning: msg => warnings.Add(msg)));

        harness.Repository.Save(new WorkflowGraph { Id = "healthy", Name = "Healthy", Nodes = [new() { Id = "s", Type = "core.start", Label = "Start" }] });
        File.WriteAllText(Path.Combine(harness.WorkflowsDir, "corrupt.json"), "{ invalid truncated json");

        Assert.Null(harness.Repository.Get("corrupt"));
        Assert.NotEmpty(warnings);
        Assert.Contains(harness.Repository.ListAll(), static w => w.Id == "healthy");
    }

    // E2E-T4-01 (#71, #83, #97, #109, #116)
    [Fact]
    public async Task E2E_T4_01_LevequestTurnInStudioLifecycle()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true, InitialStuckWatchdogThreshold: 5));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.Gateway.SetItemCount(36116, true, 30);
        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { LeveAllowances = 10 };

        var client = await harness.ConnectClientAsync();
        var cursor = client.MarkEventCursor();

        var instRes = await client.RpcAsync("template.instantiate", new { templateId = "leve-turnin", id = "t4-01-leve" });
        Assert.True(instRes.GetProperty("ok").GetBoolean());
        await client.WaitForEventAsync("workflow.changed", static p => p.GetProperty("workflowId").GetString() == "t4-01-leve", cursor);

        var wf = harness.Repository.Get("t4-01-leve")!;
        var dryTask = harness.Runner.StartAsync(
            wf,
            new RunStartOptions(DryRun: true),
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["maxLoops"] = WorkflowValue.FromInt(8) });
        await harness.DriveClockUntilCompleteAsync(dryTask);
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.Equal(0, harness.Gateway.HandOverCalls);

        // TurnInSlotSelector check on [NQ:2, HQ:2] need 3, hqOnly: false
        Span<TurnInOptionCandidate> candidates = [new(36116, false, 2), new(36116, true, 2)];
        Span<int> picks = stackalloc int[4];
        var plan = TurnInSlotSelector.PlanSlotSelections(candidates, 36116, hqOnly: false, requiredQuantity: 3, picks);
        Assert.True(plan.CanSatisfy);
        Assert.Equal(2, plan.PickCount);
        Assert.Equal(4, plan.TotalQuantity);

        // Live run emitting run.state / run.log / history.changed
        cursor = client.MarkEventCursor();
        var liveTask = harness.Runner.StartAsync(
            wf,
            new RunStartOptions(),
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal) { ["maxLoops"] = WorkflowValue.FromInt(1) });
        await harness.DriveClockUntilCompleteAsync(liveTask);
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        await client.WaitForEventAsync("run.state", static p => p.GetProperty("status").GetString() == "completed", cursor);
        await client.WaitForEventAsync("run.log", fromCursor: cursor);
        var histEvt = await client.WaitForEventAsync("history.changed", fromCursor: cursor);
        Assert.NotEqual(JsonValueKind.Undefined, histEvt.ValueKind);

        await harness.HistoryStore.FlushAsync();
        var latestRunId = harness.HistoryStore.GetSummaries()[0].RunId;
        var histGet = await client.RpcAsync("history.get", new { runId = latestRunId });
        Assert.True(histGet.GetProperty("ok").GetBoolean());

        var shareRes = await client.RpcAsync("workflow.exportShareCode", new { id = "t4-01-leve", sanitize = true });
        var code = shareRes.GetProperty("result").GetProperty("code").GetString()!;
        var impRes = await client.RpcAsync("workflow.import", new { input = code, targetId = "t4-01-copy", overwrite = true });
        Assert.True(impRes.GetProperty("ok").GetBoolean());
        Assert.False(harness.Repository.Get("t4-01-copy")!.TriggersEnabled);
    }

    // E2E-T4-03 (#76, B6, #91, #111A/B)
    [Fact]
    public async Task E2E_T4_03_Af1bThreeWorkflowBundleAuditAndPositiveControlDisarm()
    {
        await using var src = new E2ETestHarness(new E2EHarnessOptions(StartBridge: false));
        var root = BuildThreeWorkflowChain("t4-03-root", "t4-03-mid", "t4-03-leaf");
        src.Repository.Save(new WorkflowGraph
        {
            Id = "t4-03-leaf",
            Name = "Leaf",
            Nodes =
            [
                new() { Id = "l_start", Type = "core.start", Label = "Start" },
                new() { Id = "l_code", Type = "core.code", Label = "Code", Config = new(StringComparer.Ordinal) { ["script"] = WorkflowValue.FromString("return { v: 1 };") } }
            ],
            Edges = [new() { Id = "le1", FromNode = "l_start", FromPort = "exec.out", ToNode = "l_code", ToPort = "exec.in" }]
        });
        src.Repository.Save(new WorkflowGraph
        {
            Id = "t4-03-mid",
            Name = "Mid",
            Nodes =
            [
                new() { Id = "m_start", Type = "core.start", Label = "Start" },
                new() { Id = "m_sub", Type = "core.subWorkflow", Label = "Leaf", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("t4-03-leaf") } }
            ],
            Edges = [new() { Id = "me1", FromNode = "m_start", FromPort = "exec.out", ToNode = "m_sub", ToPort = "exec.in" }]
        });
        src.Repository.Save(root);

        var unsanitized = WorkflowShareCodec.EncodeBundle(root, src.Repository, sanitize: false);
        var sanitized = WorkflowShareCodec.EncodeBundle(root, src.Repository, sanitize: true);

        await using var dst = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true, AutoStartTriggerEngine: false));
        await dst.WaitForBackgroundTimersReadyAsync();
        var client = await dst.ConnectClientAsync();

        var pfUnsanitized = (await client.RpcAsync("workflow.preflightImport", new { input = unsanitized }))
            .GetProperty("result").GetProperty("preflight");
        Assert.Equal(1, pfUnsanitized.GetProperty("codeNodeCount").GetInt32());
        Assert.True(pfUnsanitized.GetProperty("hasChatSenderFilter").GetBoolean());
        Assert.Contains(pfUnsanitized.GetProperty("missingPacks").EnumerateArray().Select(static e => e.GetString()), static s => s == "ext.lifestream");

        var pfSanitized = (await client.RpcAsync("workflow.preflightImport", new { input = sanitized }))
            .GetProperty("result").GetProperty("preflight");
        Assert.False(pfSanitized.GetProperty("hasChatSenderFilter").GetBoolean());
        Assert.False(pfSanitized.GetProperty("hadTriggersEnabled").GetBoolean());

        var imp = await client.RpcAsync("workflow.import", new { input = sanitized, overwrite = true });
        Assert.True(imp.GetProperty("ok").GetBoolean());

        var fired = new List<string>();
        dst.TriggerEngine.TriggerFired += e => { lock (fired) fired.Add(e.WorkflowId); };
        dst.TriggerEngine.SetArmed(true);
        dst.TriggerEngine.RebuildIndex();
        dst.TriggerEngine.EnqueueChatEvent(new ChatTriggerEvent(dst.Time.GetUtcNow(), "Say", "GM", "ping"));
        dst.Time.AdvanceMilliseconds(1000);
        await dst.TriggerEngine.TickOnceAsync();
        Assert.Empty(fired);

        // Positive control with fresh ChatTriggerEvent.
        var enableRes = await client.RpcAsync("triggers.setWorkflowEnabled", new { workflowId = "t4-03-root", enabled = true });
        Assert.True(enableRes.GetProperty("ok").GetBoolean());
        dst.TriggerEngine.RebuildIndex();
        dst.TriggerEngine.EnqueueChatEvent(new ChatTriggerEvent(dst.Time.GetUtcNow(), "Say", "GM", "ping"));
        dst.Time.AdvanceMilliseconds(1000);
        await dst.TriggerEngine.TickOnceAsync();
        Assert.Single(fired, static id => id == "t4-03-root");
    }

    // E2E-T4-08 (#69, #93, #98, #103, #112)
    [Fact]
    public async Task E2E_T4_08_HighThroughputLoopLiveLogLevelAndStorageContention()
    {
        var warnings = new List<string>();
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(
            StartBridge: true,
            MaxHistoryRecords: 10,
            OnRepositoryWarning: m => warnings.Add(m)));
        await harness.WaitForBackgroundTimersReadyAsync();
        var client = await harness.ConnectClientAsync();

        await client.RpcAsync("settings.update", new { logLevel = "WARN" });
        Assert.Equal("WARN", harness.Runner.LogLevel);

        var child = new WorkflowGraph
        {
            Id = "t4-08-child",
            Name = "Child",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "l", Type = "core.log", Label = "Info", Config = new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("INFO"), ["message"] = WorkflowValue.FromString("suppressed") } }
            ],
            Edges = [new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "l", ToPort = "exec.in" }]
        };
        var parent = new WorkflowGraph
        {
            Id = "t4-08-parent",
            Name = "Parent",
            Nodes =
            [
                new() { Id = "s", Type = "core.start", Label = "Start" },
                new() { Id = "f", Type = "core.for", Label = "For 0..100", Config = new(StringComparer.Ordinal) { ["from"] = WorkflowValue.FromInt(0), ["to"] = WorkflowValue.FromInt(100), ["step"] = WorkflowValue.FromInt(1) } },
                new() { Id = "sub", Type = "core.subWorkflow", Label = "Child", Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("t4-08-child") } }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "f", FromPort = "exec.body", ToNode = "sub", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "sub", FromPort = "exec.out", ToNode = "f", ToPort = "exec.in" }
            ]
        };

        harness.Repository.Save(child);
        harness.Repository.Save(parent);
        await harness.Runner.StartAsync(parent, new RunStartOptions());
        Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        Assert.DoesNotContain(harness.Runner.RecentLogs, static l => l.Message == "suppressed");

        await harness.HistoryStore.FlushAsync();
        File.WriteAllText(Path.Combine(harness.WorkflowsDir, "bad.json"), "{not-json");
        Assert.Null(harness.Repository.Get("bad"));
        Assert.NotEmpty(warnings);
    }

    // E2E-T4-11 (#96, #111A, #116)
    [Fact]
    public async Task E2E_T4_11_AllSevenTemplatesWsLifecycleAndSchemaForwardCompat()
    {
        await using var harness = new E2ETestHarness(new E2EHarnessOptions(StartBridge: true));
        await harness.WaitForBackgroundTimersReadyAsync();
        harness.Repository.EnsureStarterWorkflow();
        harness.Gateway.SetItemCount(36116, true, 30);
        harness.Gateway.LatestSnapshot = harness.Gateway.LatestSnapshot with { LeveAllowances = 3, IsOccupied = false };

        var client = await harness.ConnectClientAsync();
        var list = (await client.RpcAsync("template.list")).GetProperty("result");
        Assert.Equal(7, list.GetArrayLength());

        foreach (var id in ExpectedTemplateIds)
        {
            var inst = await client.RpcAsync("template.instantiate", new { templateId = id, id = $"t4-11-{id}" });
            Assert.True(inst.GetProperty("ok").GetBoolean());
            var wf = harness.Repository.Get($"t4-11-{id}")!;
            Assert.DoesNotContain(WorkflowValidator.ValidateForRun(wf, harness.Registry, harness.Repository), static i => i.Severity == ValidationSeverity.Error);
            var runTask = harness.Runner.StartAsync(wf, new RunStartOptions(DryRun: true));
            await harness.DriveClockUntilCompleteAsync(runTask);
            Assert.Equal(RunStatus.Completed, harness.Runner.LatestSnapshot.Status);
        }

        const string forwardCompatJson = """{"schemaVersion":1,"id":"t4-11-fwd","name":"Fwd","unknownMeta":{"k":"v"},"nodes":[{"id":"s","type":"core.start","label":"Start","unknownNode":123}],"edges":[]}""";
        var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(forwardCompatJson);
        Assert.NotNull(migrated.Workflow);
        harness.Repository.Save(migrated.Workflow!);
        var loaded = harness.Repository.Get("t4-11-fwd")!;
        Assert.True(loaded.ExtensionData!.ContainsKey("unknownMeta"));
        Assert.True(loaded.Nodes[0].ExtensionData!.ContainsKey("unknownNode"));
    }
}
