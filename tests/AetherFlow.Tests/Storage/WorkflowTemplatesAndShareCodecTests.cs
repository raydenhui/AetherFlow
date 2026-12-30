using System.IO.Compression;
using System.Text;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowTemplatesAndShareCodecTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-share-tests-{Guid.NewGuid():N}");

    [Fact]
    public void WorkflowTemplates_ExposesAllSevenCuratedTemplatesAndAllPassValidateForRun()
    {
        var registry = new BuiltInNodeRegistry();
        var summaries = WorkflowTemplates.GetSummaries();

        string[] expectedIds =
        [
            "leve-turnin",
            "repeat-npc-menu",
            "dialog-yesno-guard",
            "resilient-retry-pattern",
            "subworkflow-caller",
            "json-batch-pipeline",
            "typed-subworkflow-worker"
        ];

        Assert.Equal(expectedIds.Length, summaries.Count);
        Assert.Equal(expectedIds, summaries.Select(static s => s.Id).ToArray());

        foreach (var summary in summaries)
        {
            Assert.False(string.IsNullOrWhiteSpace(summary.Name));
            Assert.False(string.IsNullOrWhiteSpace(summary.Category));
            Assert.False(string.IsNullOrWhiteSpace(summary.Description));
            Assert.NotEmpty(summary.Tags);
            Assert.True(summary.NodeCount >= 4, $"Template '{summary.Id}' should have at least 4 nodes.");
            Assert.True(summary.EdgeCount >= 3, $"Template '{summary.Id}' should have at least 3 edges.");

            var graph = WorkflowTemplates.TryCreate(summary.Id);
            Assert.NotNull(graph);
            Assert.Equal(summary.NodeCount, graph!.Nodes.Count);
            Assert.Equal(summary.EdgeCount, graph.Edges.Count);

            var runIssues = WorkflowValidator.ValidateForRun(graph, registry);
            Assert.Empty(runIssues);

            // Verify every configured parameter key matches the node schema definition (zero typos/stale params).
            foreach (var node in graph.Nodes)
            {
                Assert.True(registry.TryGet(node.Type, out var handler), $"Unknown node type '{node.Type}' in template '{summary.Id}'.");
                var definedKeys = handler.Definition.Parameters.Select(static p => p.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var paramKey in node.Config.Keys)
                {
                    Assert.True(
                        definedKeys.Contains(paramKey),
                        $"Template '{summary.Id}' node '{node.Id}' ({node.Type}) configures unknown parameter '{paramKey}'.");
                }
            }
        }
    }

    [Fact]
    public async Task WorkflowTemplates_EveryExpressionAndTemplateEvaluatesCleanlyAgainstFakeGateway()
    {
        var registry = new BuiltInNodeRegistry();
        var evaluator = new ExpressionEvaluator();
        var gw = new FakeGameGateway();
        gw.SetItemCount(36116, true, 9);

        foreach (var summary in WorkflowTemplates.GetSummaries())
        {
            var graph = WorkflowTemplates.TryCreate(summary.Id)!;
            var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["lastErrorCode"] = WorkflowValue.FromString("TEST_ERR")
            };
            foreach (var (k, v) in graph.Variables)
                vars[k] = v.Default;

            var exprCtx = new ExpressionContext(
                vars,
                new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
                gw);

            foreach (var node in graph.Nodes)
            {
                Assert.True(registry.TryGet(node.Type, out var handler));
                var paramByKey = handler.Definition.Parameters.ToDictionary(static p => p.Key, StringComparer.Ordinal);

                foreach (var (key, val) in node.Config)
                {
                    if (val.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(val.StringValue))
                        continue;

                    if (paramByKey.TryGetValue(key, out var def) && def.FieldType == ParameterFieldType.Expression)
                    {
                        _ = await evaluator.EvaluateAsync(val.StringValue, exprCtx, CancellationToken.None);
                    }
                    else if (val.StringValue.Contains("{{", StringComparison.Ordinal))
                    {
                        _ = await evaluator.RenderTemplateAsync(val.StringValue, exprCtx, CancellationToken.None);
                    }
                }
            }
        }
    }

    [Fact]
    public void WorkflowTemplates_TryCreateAndRepositoryInstantiate_GenerateUniqueIdsAndRejectDuplicates()
    {
        Assert.Null(WorkflowTemplates.TryCreate("does-not-exist"));
        Assert.Null(WorkflowTemplates.TryCreate("   "));

        var repo = new WorkflowRepository(_tempDir);

        var first = repo.InstantiateTemplate("leve-turnin");
        Assert.Equal("leve-turnin", first.Id);
        Assert.NotNull(repo.Get("leve-turnin"));

        var second = repo.InstantiateTemplate("leve-turnin");
        Assert.NotEqual(first.Id, second.Id);
        Assert.StartsWith("leve-turnin-", second.Id, StringComparison.Ordinal);

        var custom = repo.InstantiateTemplate("dialog-yesno-guard", id: "my-yesno", name: "My Custom Guard");
        Assert.Equal("my-yesno", custom.Id);
        Assert.Equal("My Custom Guard", custom.Name);

        Assert.Throws<InvalidOperationException>(() => repo.InstantiateTemplate("dialog-yesno-guard", id: "my-yesno"));
        Assert.Throws<InvalidOperationException>(() => repo.InstantiateTemplate("dialog-yesno-guard", id: "../escape"));
        Assert.Throws<InvalidOperationException>(() => repo.InstantiateTemplate("unknown-template"));
    }

    [Fact]
    public void WorkflowTemplates_AllSevenRoundTripShareCodesAndPassValidateForRun()
    {
        var registry = new BuiltInNodeRegistry();

        foreach (var summary in WorkflowTemplates.GetSummaries())
        {
            var graph = WorkflowTemplates.TryCreate(summary.Id)!;
            var code = WorkflowShareCodec.Encode(graph);
            Assert.True(WorkflowShareCodec.TryDecodeShareCode(code, out var decoded, out var err), $"Template '{summary.Id}' failed AF1 decode: {err}");
            Assert.NotNull(decoded);
            Assert.Equal(graph.Nodes.Count, decoded!.Nodes.Count);
            Assert.Equal(graph.Edges.Count, decoded.Edges.Count);
            Assert.Equal(graph.Annotations?.Count ?? 0, decoded.Annotations?.Count ?? 0);
            Assert.Empty(WorkflowValidator.ValidateForRun(decoded, registry));

            if (summary.Id == "json-batch-pipeline")
            {
                Assert.Equal(2, decoded.Annotations?.Count);
            }
            else if (summary.Id == "typed-subworkflow-worker")
            {
                Assert.Equal("input", decoded.Variables["npcDataId"].Direction);
                Assert.True(decoded.Variables["npcDataId"].Required);
                Assert.Equal("output", decoded.Variables["completed"].Direction);
                Assert.Equal("addonOpened", decoded.Nodes.Single(static n => n.Id == "n_npc").Completion?.Preset);
                Assert.Equal("levesDecreased", decoded.Nodes.Single(static n => n.Id == "n_complete").Completion?.Preset);
                Assert.Single(decoded.Annotations!);
            }
        }
    }

    [Fact]
    public void ShareCodec_IsShareCode_ValidatesPrefixCharsetAndMinimumLength()
    {
        var graph = WorkflowTemplates.TryCreate("leve-turnin")!;
        var code = WorkflowShareCodec.Encode(graph);

        Assert.True(WorkflowShareCodec.IsShareCode(code));
        Assert.True(WorkflowShareCodec.IsShareCode($"  {code}\n"));
        Assert.DoesNotContain('+', code);
        Assert.DoesNotContain('/', code);
        Assert.DoesNotContain('=', code);

        Assert.False(WorkflowShareCodec.IsShareCode(null));
        Assert.False(WorkflowShareCodec.IsShareCode(""));
        Assert.False(WorkflowShareCodec.IsShareCode("AF1:short"));
        Assert.False(WorkflowShareCodec.IsShareCode("AF2:abcdefghijkl"));
        Assert.False(WorkflowShareCodec.IsShareCode("AF1:abcd+efgh"));
        Assert.False(WorkflowShareCodec.IsShareCode("AF1:abcd/efgh"));
        Assert.False(WorkflowShareCodec.IsShareCode("AF1:abcdefgh=="));
        Assert.False(WorkflowShareCodec.IsShareCode("AF1:abcd efghij"));
        Assert.False(WorkflowShareCodec.IsShareCode("{\"schemaVersion\":1}"));
    }

    [Fact]
    public void ShareCodec_EncodeStripsUpdatedAtUtcAndRoundTripsRichGraphFidelity()
    {
        var rich = new WorkflowGraph
        {
            Id = "rich-roundtrip",
            Name = "Rich Workflow Round-Trip",
            Description = "Exercises all value kinds, completion config, muted nodes, and edge metadata.",
            UpdatedAtUtc = DateTimeOffset.Parse("2026-01-02T03:04:05Z"),
            RequiredPacks = ["core.builtin", "pack.navmesh"],
            Variables = new(StringComparer.Ordinal)
            {
                ["strVar"] = new() { Type = "string", Default = WorkflowValue.FromString("hello"), Exposed = true, Label = "Greeting" },
                ["intVar"] = new() { Type = "int", Default = WorkflowValue.FromInt(42), Exposed = true, Label = "Count" },
                ["dblVar"] = new() { Type = "float", Default = WorkflowValue.FromDouble(3.5), Exposed = false, Label = "Radius" },
                ["boolVar"] = new() { Type = "bool", Default = WorkflowValue.FromBool(true), Exposed = true, Label = "Enabled" },
                ["jsonVar"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("{\"items\":[1,2,3],\"ok\":true}"), Exposed = true, Label = "Payload" }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
                new()
                {
                    Id = "n_npc",
                    Type = "game.interactNpc",
                    Label = "Talk NPC",
                    Position = new(320, 120),
                    Disabled = true,
                    Config = new(StringComparer.Ordinal)
                    {
                        ["dataId"] = WorkflowValue.FromInt(1037282),
                        ["maxDistance"] = WorkflowValue.FromDouble(5.5)
                    },
                    Resilience = new() { TimeoutMs = 9000, MaxRetries = 3, RetryDelayMs = 750 },
                    Completion = new()
                    {
                        Enabled = true,
                        Preset = "addonOpened",
                        PresetTarget = "SelectString",
                        PollIntervalMs = 120,
                        TimeoutMs = 4000,
                        StableForMs = 200,
                        OnTimeout = "continue"
                    }
                }
            ],
            Edges =
            [
                new()
                {
                    Id = "e1",
                    FromNode = "n_start",
                    FromPort = "exec.out",
                    ToNode = "n_npc",
                    ToPort = "exec.in",
                    Routing = "step",
                    LoopSide = "bottom",
                    AboveNodes = true,
                    Color = "#8b5cf6",
                    Label = "Go",
                    Bend = new(180, 90)
                }
            ]
        };

        var sameWithDifferentTimestamp = rich with { UpdatedAtUtc = DateTimeOffset.Parse("2026-12-25T10:11:12Z") };

        var code1 = WorkflowShareCodec.Encode(rich);
        var code2 = WorkflowShareCodec.Encode(sameWithDifferentTimestamp);
        Assert.Equal(code1, code2);

        Assert.True(WorkflowShareCodec.TryDecodeInput(code1, out var decoded, out var format, out var err));
        Assert.Null(err);
        Assert.Equal("shareCode", format);
        Assert.NotNull(decoded);
        Assert.Null(decoded!.UpdatedAtUtc);
        Assert.Equal(rich.Id, decoded.Id);
        Assert.Equal(rich.Name, decoded.Name);
        Assert.Equal(rich.Description, decoded.Description);
        Assert.Equal(rich.RequiredPacks, decoded.RequiredPacks);
        Assert.Equal(rich.Variables.Count, decoded.Variables.Count);
        Assert.Equal(42, decoded.Variables["intVar"].Default.IntValue);
        Assert.Equal(WorkflowValueKind.Json, decoded.Variables["jsonVar"].Default.Kind);
        Assert.Equal(rich.Nodes.Count, decoded.Nodes.Count);
        Assert.True(decoded.Nodes[1].Disabled);
        Assert.Equal("addonOpened", decoded.Nodes[1].Completion?.Preset);
        Assert.Equal("SelectString", decoded.Nodes[1].Completion?.PresetTarget);
        Assert.Equal(rich.Edges[0].Routing, decoded.Edges[0].Routing);
        Assert.Equal(rich.Edges[0].Bend, decoded.Edges[0].Bend);
        Assert.Equal(rich.Edges[0].Label, decoded.Edges[0].Label);
    }

    [Fact]
    public void ShareCodec_RejectsCompressedOver256KiBAndDecompressionBombOver1MiB()
    {
        // 1. Compressed payload > 256 KiB (256 KiB + 1 byte of incompressible pseudo-random bytes).
        var rng = new Random(4040);
        var oversizedCompressed = new byte[WorkflowShareCodec.MaxCompressedBytes + 1];
        rng.NextBytes(oversizedCompressed);
        var oversizedCode = WorkflowShareCodec.Prefix + ToBase64Url(oversizedCompressed);

        Assert.False(WorkflowShareCodec.TryDecodeShareCode(oversizedCode, out var decodedOversized, out var oversizedErr));
        Assert.Null(decodedOversized);
        Assert.Contains("256 KiB", oversizedErr!, StringComparison.OrdinalIgnoreCase);

        // 2. Classic decompression bomb: 4 MiB of repeated ASCII spaces compresses to ~4 KiB, well under 256 KiB compressed,
        // but must be aborted incrementally at the 1 MiB decompressed cap without unbounded memory allocation.
        var bombRaw = new byte[4 * 1024 * 1024];
        Array.Fill(bombRaw, (byte)' ');
        byte[] bombCompressed;
        using (var ms = new MemoryStream())
        {
            using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(bombRaw, 0, bombRaw.Length);
            bombCompressed = ms.ToArray();
        }
        Assert.True(bombCompressed.Length < 16 * 1024, "Expected highly compressible zip-bomb payload.");

        var bombCode = WorkflowShareCodec.Prefix + ToBase64Url(bombCompressed);
        Assert.False(WorkflowShareCodec.TryDecodeInput(bombCode, out var decodedBomb, out var fmt, out var bombErr));
        Assert.Equal("shareCode", fmt);
        Assert.Null(decodedBomb);
        Assert.Contains("1024 KiB", bombErr!, StringComparison.OrdinalIgnoreCase);

        // 2b. Exact 1 MiB + 1 decompressed boundary must reject cleanly, while exact 1 MiB valid JSON succeeds.
        const string exactPrefix = "{\"schemaVersion\":1,\"id\":\"max-fit\",\"name\":\"Max Fit\",\"description\":\"";
        const string exactSuffix = "\",\"nodes\":[{\"id\":\"n_start\",\"type\":\"core.start\"}],\"edges\":[],\"variables\":{}}";
        var overhead = Encoding.UTF8.GetByteCount(exactPrefix) + Encoding.UTF8.GetByteCount(exactSuffix);
        var exactOneMiBJson = exactPrefix + new string('z', WorkflowShareCodec.MaxDecompressedBytes - overhead) + exactSuffix;
        Assert.Equal(WorkflowShareCodec.MaxDecompressedBytes, Encoding.UTF8.GetByteCount(exactOneMiBJson));
        var exactOneMiBCode = CompressToShareCode(Encoding.UTF8.GetBytes(exactOneMiBJson));
        Assert.True(WorkflowShareCodec.TryDecodeInput(exactOneMiBCode, out var exactDecoded, out _, out var exactErr), exactErr);
        Assert.Equal("max-fit", exactDecoded!.Id);

        var overByOneJson = exactPrefix + new string('z', WorkflowShareCodec.MaxDecompressedBytes - overhead + 1) + exactSuffix;
        Assert.Equal(WorkflowShareCodec.MaxDecompressedBytes + 1, Encoding.UTF8.GetByteCount(overByOneJson));
        var overByOneCode = CompressToShareCode(Encoding.UTF8.GetBytes(overByOneJson));
        Assert.False(WorkflowShareCodec.TryDecodeInput(overByOneCode, out var overDecoded, out _, out var overErr));
        Assert.Null(overDecoded);
        Assert.Contains("1024 KiB", overErr!, StringComparison.OrdinalIgnoreCase);

        // 3. Raw JSON > 1 MiB must also be rejected cleanly.
        var hugeJson = "{\"schemaVersion\":1,\"id\":\"big\",\"name\":\"big\",\"description\":\"" + new string('a', WorkflowShareCodec.MaxDecompressedBytes + 10) + "\"}";
        Assert.False(WorkflowShareCodec.TryDecodeInput(hugeJson, out var decodedHugeJson, out var jsonFmt, out var jsonErr));
        Assert.Equal("json", jsonFmt);
        Assert.Null(decodedHugeJson);
        Assert.Contains("1024 KiB", jsonErr!, StringComparison.OrdinalIgnoreCase);

        // 4. Encode also refuses workflows serializing past 1 MiB.
        var giantGraph = WorkflowTemplates.TryCreate("leve-turnin")! with
        {
            Description = new string('x', WorkflowShareCodec.MaxDecompressedBytes + 100)
        };
        Assert.Throws<InvalidOperationException>(() => WorkflowShareCodec.Encode(giantGraph));
    }

    [Fact]
    public void ShareCodec_HostileNullSubObjects_AreRejectedOnDecodeAndSanitizedInAnalyzePreflight()
    {
        var registry = new BuiltInNodeRegistry();

        string[] hostilePayloads =
        [
            """{"schemaVersion":1,"id":"x","name":"x","variables":{"a":null},"nodes":[{"id":"n1","type":"core.start"}],"edges":[]}""",
            """{"schemaVersion":1,"id":"x","name":"x","variables":{},"nodes":[{"id":"n1","type":"core.start","config":null,"position":null,"resilience":null}],"edges":[]}""",
            """{"schemaVersion":1,"id":"x","name":"x","variables":{},"nodes":[{"id":"n1","type":"core.start"}],"edges":[{"id":"e1","fromNode":null,"fromPort":"exec.out","toNode":"n1","toPort":"exec.in"}]}"""
        ];

        foreach (var rawJson in hostilePayloads)
        {
            Assert.False(WorkflowShareCodec.TryDecodeInput(rawJson, out var decodedJson, out var fmtJson, out var jsonErr));
            Assert.Equal("json", fmtJson);
            Assert.Null(decodedJson);
            Assert.False(string.IsNullOrWhiteSpace(jsonErr));

            var af1 = CompressToShareCode(Encoding.UTF8.GetBytes(rawJson));
            Assert.False(WorkflowShareCodec.TryDecodeInput(af1, out var decodedAf1, out var fmtAf1, out var af1Err));
            Assert.Equal("shareCode", fmtAf1);
            Assert.Null(decodedAf1);
            Assert.False(string.IsNullOrWhiteSpace(af1Err));
        }

        // Defensively passing a graph with null sub-objects directly into AnalyzePreflight must not throw NRE.
        var malformedDirect = new WorkflowGraph
        {
            Id = "direct-nulls",
            Name = "Direct Nulls",
            Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
            {
                ["bad"] = null!
            },
            Nodes =
            [
                new WorkflowNode
                {
                    Id = "n_start",
                    Type = "core.start",
                    Config = null!,
                    Resilience = null!,
                    Position = null!
                }
            ],
            Edges =
            [
                new WorkflowEdge
                {
                    Id = "e1",
                    FromNode = null!,
                    FromPort = null!,
                    ToNode = null!,
                    ToPort = null!
                }
            ]
        };

        var pf = WorkflowShareCodec.AnalyzePreflight(malformedDirect, "json", registry, null, null);
        Assert.Equal("direct-nulls", pf.SuggestedId);
        Assert.False(pf.CanRun);
        Assert.NotEmpty(pf.ValidationIssues);
    }

    [Fact]
    public void ShareCodec_MalformedHostileInputsReturnStructuredErrorsWithoutThrowing()
    {
        var validCode = WorkflowShareCodec.Encode(WorkflowTemplates.TryCreate("leve-turnin")!);

        // Standard Base64 characters (+, /, =) or whitespace inside payload rejected strictly
        var standardB64 = "AF1:AAAA+BBB/CCC==";
        Assert.False(WorkflowShareCodec.TryDecodeShareCode(standardB64, out _, out var b64Err));
        Assert.NotNull(b64Err);

        // Truncated deflate stream
        var truncated = validCode[..(validCode.Length / 2)];
        Assert.False(WorkflowShareCodec.TryDecodeShareCode(truncated, out _, out var truncErr));
        Assert.NotNull(truncErr);

        // Unsupported schemaVersion inside compressed share code and raw JSON
        var badSchemaJson = """{"schemaVersion":2,"id":"bad","name":"Bad","nodes":[],"edges":[],"variables":{}}""";
        Assert.False(WorkflowShareCodec.TryDecodeInput(badSchemaJson, out _, out _, out var schemaErr));
        Assert.Contains("schemaVersion", schemaErr!, StringComparison.OrdinalIgnoreCase);

        var badSchemaCode = CompressToShareCode(Encoding.UTF8.GetBytes(badSchemaJson));
        Assert.False(WorkflowShareCodec.TryDecodeInput(badSchemaCode, out _, out _, out var schemaCodeErr));
        Assert.Contains("schemaVersion", schemaCodeErr!, StringComparison.OrdinalIgnoreCase);

        // Invalid UTF-8 bytes inside valid deflate stream
        var invalidUtf8Code = CompressToShareCode([0xFF, 0xFE, 0xC0, 0xAF]);
        Assert.False(WorkflowShareCodec.TryDecodeInput(invalidUtf8Code, out _, out _, out var utf8Err));
        Assert.NotNull(utf8Err);

        // Null required collections inside JSON
        var nullCollectionsJson = """{"schemaVersion":1,"id":"n","name":"Nulls","nodes":null,"edges":null,"variables":null}""";
        Assert.False(WorkflowShareCodec.TryDecodeInput(nullCollectionsJson, out _, out _, out var nullErr));
        Assert.NotNull(nullErr);

        // Cyclic variable reference in AnalyzePreflight must not stack-overflow
        var cyclicGraph = new WorkflowGraph
        {
            Id = "cyclic-vars",
            Name = "Cyclic Vars",
            Variables = new(StringComparer.Ordinal)
            {
                ["a"] = new() { Type = "string", Default = WorkflowValue.FromString("{{ vars.b }}"), Exposed = true },
                ["b"] = new() { Type = "string", Default = WorkflowValue.FromString("{{ vars.a }}"), Exposed = true }
            },
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start" },
                new()
                {
                    Id = "n_npc",
                    Type = "game.interactNpc",
                    Config = new(StringComparer.Ordinal) { ["dataId"] = WorkflowValue.FromString("{{ vars.a }}") }
                },
                new()
                {
                    Id = "n_sub",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("{{ vars.a }}") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_npc", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_sub", ToPort = "exec.in" }
            ]
        };

        var pf = WorkflowShareCodec.AnalyzePreflight(cyclicGraph, "json", new BuiltInNodeRegistry(), null, null);
        Assert.Empty(pf.ReferencedNpcIds);
        Assert.Empty(pf.ReferencedSubWorkflowIds);
    }

    [Fact]
    public void ShareCodec_SeededPropertyRoundTripAndFuzz_NeverThrowsAndPreservesGraphs()
    {
        var rng = new Random(2026040);

        // 1. Seeded round-trip across 60 generated workflows
        for (var i = 0; i < 60; i++)
        {
            var nodeCount = rng.Next(2, 10);
            var nodes = new List<WorkflowNode>
            {
                new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(rng.Next(0, 500), rng.Next(0, 500)) }
            };
            var edges = new List<WorkflowEdge>();
            var prev = "n_start";

            for (var n = 1; n < nodeCount; n++)
            {
                var nid = $"n_{n}";
                nodes.Add(new WorkflowNode
                {
                    Id = nid,
                    Type = n % 2 == 0 ? "core.delay" : "core.log",
                    Label = $"Step {n}",
                    Disabled = rng.Next(0, 4) == 0,
                    Position = new(rng.Next(-1000, 1000), rng.Next(-1000, 1000)),
                    Config = n % 2 == 0
                        ? new(StringComparer.Ordinal) { ["durationMs"] = WorkflowValue.FromInt(rng.Next(0, 5000)) }
                        : new(StringComparer.Ordinal) { ["level"] = WorkflowValue.FromString("INFO"), ["message"] = WorkflowValue.FromString($"msg-{i}-{n}") }
                });
                edges.Add(new WorkflowEdge
                {
                    Id = $"e_{n}",
                    FromNode = prev,
                    FromPort = "exec.out",
                    ToNode = nid,
                    ToPort = "exec.in",
                    Routing = (n % 3) switch { 0 => "bezier", 1 => "step", _ => "straight" }
                });
                prev = nid;
            }

            var wf = new WorkflowGraph
            {
                Id = $"prop-wf-{i}",
                Name = $"Property Graph #{i}",
                Description = $"Generated seed case {i}",
                UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-i),
                Variables = new(StringComparer.Ordinal)
                {
                    ["v_int"] = new() { Type = "int", Default = WorkflowValue.FromInt(rng.Next(-1000, 1000)), Exposed = rng.Next(0, 2) == 1 },
                    ["v_bool"] = new() { Type = "bool", Default = WorkflowValue.FromBool(rng.Next(0, 2) == 1), Exposed = false }
                },
                Nodes = nodes,
                Edges = edges
            };

            var encoded = WorkflowShareCodec.Encode(wf);
            Assert.True(WorkflowShareCodec.IsShareCode(encoded));
            Assert.True(WorkflowShareCodec.TryDecodeInput(encoded, out var decoded, out var format, out var err), err);
            Assert.Equal("shareCode", format);
            Assert.NotNull(decoded);
            Assert.Equal(wf.Id, decoded!.Id);
            Assert.Equal(wf.Name, decoded.Name);
            Assert.Equal(wf.Nodes.Count, decoded.Nodes.Count);
            Assert.Equal(wf.Edges.Count, decoded.Edges.Count);
            Assert.Equal(wf.Variables["v_int"].Default.IntValue, decoded.Variables["v_int"].Default.IntValue);
            Assert.Equal(wf.Nodes[^1].Disabled, decoded.Nodes[^1].Disabled);
        }

        // 2. Seeded fuzzing: 100 mutated / random payloads never throw unhandled exceptions
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_+=/ \n\t{}[]\"";
        for (var i = 0; i < 100; i++)
        {
            var len = rng.Next(0, 128);
            var sb = new StringBuilder(len + 4);
            if (i % 2 == 0)
                sb.Append("AF1:");
            for (var c = 0; c < len; c++)
                sb.Append(alphabet[rng.Next(alphabet.Length)]);

            var ok = WorkflowShareCodec.TryDecodeInput(sb.ToString(), out var wf, out _, out var err);
            if (!ok)
            {
                Assert.Null(wf);
                Assert.False(string.IsNullOrWhiteSpace(err));
            }
        }
    }

    [Fact]
    public void AnalyzePreflight_HandlesBuiltInPacksMissingPacksGhostNodesIdsSubWorkflowsAndIsReadOnly()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.InstantiateTemplate("leve-turnin", id: "existing-wf");
        var filesBefore = Directory.GetFiles(_tempDir, "*.json").OrderBy(static x => x).ToArray();

        var registry = new BuiltInNodeRegistry();

        // 1. Built-in template must NOT flag core.builtin as missing!
        var builtInTemplate = WorkflowTemplates.TryCreate("leve-turnin", idOverride: "existing-wf")!;
        var builtInPf = WorkflowShareCodec.AnalyzePreflight(
            builtInTemplate,
            "shareCode",
            registry,
            repo,
            existingWorkflowIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "existing-wf" },
            itemNames: new Dictionary<uint, string> { [36116] = "Tsai tou Vounou" });

        Assert.True(builtInPf.IdConflict);
        Assert.Equal("existing-wf", builtInPf.SuggestedId);
        Assert.Equal(["core.builtin"], builtInPf.RequiredPacks);
        Assert.Empty(builtInPf.MissingPacks);
        Assert.Empty(builtInPf.GhostNodeTypes);
        Assert.Contains(1037282u, builtInPf.ReferencedNpcIds);
        Assert.Contains(36116u, builtInPf.ReferencedItemIds);
        Assert.Contains(builtInPf.ReferencedItems, it => it.ItemId == 36116u && it.Name == "Tsai tou Vounou");
        Assert.Equal(4, builtInPf.ExposedVariables.Count);
        Assert.True(builtInPf.CanRun);

        // 2. Workflow requiring an unloaded pack + ghost node + missing child sub-workflow
        var communityGraph = new WorkflowGraph
        {
            Id = "community-nav",
            Name = "Community NavMesh Route",
            RequiredPacks = ["core.builtin", "pack.navmesh"],
            Nodes =
            [
                new() { Id = "n_start", Type = "core.start" },
                new() { Id = "n_nav", Type = "pack.navmesh.moveTo" },
                new()
                {
                    Id = "n_sub_missing",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("missing-child") }
                },
                new()
                {
                    Id = "n_sub_present",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal) { ["workflowId"] = WorkflowValue.FromString("existing-wf") }
                }
            ],
            Edges =
            [
                new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_nav", ToPort = "exec.in" },
                new() { Id = "e2", FromNode = "n_nav", FromPort = "exec.out", ToNode = "n_sub_missing", ToPort = "exec.in" },
                new() { Id = "e3", FromNode = "n_sub_missing", FromPort = "exec.out", ToNode = "n_sub_present", ToPort = "exec.in" }
            ]
        };

        var pfMissing = WorkflowShareCodec.AnalyzePreflight(
            communityGraph,
            "shareCode",
            registry,
            repo,
            existingWorkflowIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "existing-wf" });

        Assert.False(pfMissing.IdConflict);
        Assert.Equal(["pack.navmesh"], pfMissing.MissingPacks);
        Assert.Equal(["pack.navmesh.moveTo"], pfMissing.GhostNodeTypes);
        Assert.Equal(["missing-child", "existing-wf"], pfMissing.ReferencedSubWorkflowIds);
        Assert.Equal(["missing-child"], pfMissing.MissingSubWorkflowIds);
        Assert.False(pfMissing.CanRun);

        // 3. Registering the third-party INodeProvider clears MissingPacks and GhostNodeTypes
        registry.RegisterProvider(new StubPackProvider("pack.navmesh", "pack.navmesh.moveTo"));
        var pfLoaded = WorkflowShareCodec.AnalyzePreflight(
            communityGraph,
            "shareCode",
            registry,
            repo,
            existingWorkflowIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "existing-wf" });
        Assert.Empty(pfLoaded.MissingPacks);
        Assert.Empty(pfLoaded.GhostNodeTypes);

        // Strictly read-only: no files written during preflight
        var filesAfter = Directory.GetFiles(_tempDir, "*.json").OrderBy(static x => x).ToArray();
        Assert.Equal(filesBefore, filesAfter);
    }

    [Fact]
    public void WorkflowRepository_ImportInput_HandlesShareCodesConflictGuardsOverwriteAndBackups()
    {
        var repo = new WorkflowRepository(_tempDir);
        var original = repo.InstantiateTemplate("dialog-yesno-guard", id: "my-guard", name: "Original Guard");
        var code = repo.ExportShareCode("my-guard");

        Assert.True(WorkflowShareCodec.IsShareCode(code));

        // Explicit targetId collision with overwrite=false must throw and preserve original
        Assert.Throws<InvalidOperationException>(() => repo.ImportInput(code, targetId: "my-guard", overwrite: false));
        Assert.Equal("Original Guard", repo.Get("my-guard")!.Name);

        // Explicit non-colliding targetId imports cleanly
        var renamed = repo.ImportInput(code, targetId: "my-guard-copy", overwrite: false);
        Assert.Equal("my-guard-copy", renamed.Id);
        Assert.NotNull(repo.Get("my-guard-copy"));

        // Overwrite=true replaces existing workflow and creates a rolling backup
        var updatedCode = WorkflowShareCodec.Encode(original with { Name = "Updated Guard" });
        var overwritten = repo.ImportInput(updatedCode, targetId: "my-guard", overwrite: true);
        Assert.Equal("Updated Guard", overwritten.Name);
        Assert.NotEmpty(repo.ListBackups("my-guard"));

        // Omitted targetId with overwrite=false auto-slugifies to a unique ID
        var autoUnique = repo.ImportInput(code, targetId: null, overwrite: false);
        Assert.NotEqual("my-guard", autoUnique.Id);
        Assert.StartsWith("my-guard-", autoUnique.Id, StringComparison.Ordinal);
    }

    [Fact]
    public void InferRequiredPacks_ExtractsPackExtAndExpressionNamespacesAcrossAllSources()
    {
        var wf = new WorkflowGraph
        {
            Id = "pack-infer",
            Name = "Pack Inference",
            RequiredPacks = ["core.builtin"],
            Nodes =
            [
                new WorkflowNode { Id = "n1", Type = "core.start" },
                new WorkflowNode { Id = "n2", Type = "pack.vnavmesh.pathfind" },
                new WorkflowNode { Id = "n3", Type = "ext.artisan.craft" },
                new WorkflowNode
                {
                    Id = "n4",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("ext.vnavmesh.isMoving == false")
                    },
                    Completion = new NodeCompletionConfig { Condition = "ext.comp.ready == true" }
                },
                new WorkflowNode
                {
                    Id = "n5",
                    Type = "core.transform",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["fields"] = WorkflowValue.FromString("""{"busy":"{{ ext[\"lifestream\"].isBusy }}"}""")
                    }
                },
                new WorkflowNode
                {
                    Id = "n6",
                    Type = "core.subWorkflow",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["workflowId"] = WorkflowValue.FromString("child"),
                        ["inputBindings"] = WorkflowValue.FromString("""{"x":"ext.binder.value"}""")
                    }
                }
            ],
            Edges = [],
            Triggers =
            [
                new WorkflowTrigger
                {
                    Id = "t1",
                    Kind = WorkflowTriggerKind.GameState,
                    Condition = "ext.trig.active == true"
                }
            ]
        };

        var inferred = WorkflowDependencyIndex.InferRequiredPacks(wf);
        Assert.Equal(
            [
                "core.builtin",
                "ext.artisan",
                "ext.binder",
                "ext.comp",
                "ext.lifestream",
                "ext.trig",
                "ext.vnavmesh",
                "pack.vnavmesh"
            ],
            inferred);
    }

    [Fact]
    public void RepositoryAndCodecAndSubWorkflowExtract_AutoSyncRequiredPacks()
    {
        var repo = new WorkflowRepository(_tempDir);
        var wf = new WorkflowGraph
        {
            Id = "sync-wf",
            Name = "Sync Workflow",
            RequiredPacks = ["core.builtin"],
            Nodes =
            [
                new WorkflowNode { Id = "n_start", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "n_move",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("ext.vnavmesh.isMoving")
                    }
                },
                new WorkflowNode { Id = "n_pack", Type = "pack.lifestream.tp" }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_move", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "n_move", FromPort = "exec.true", ToNode = "n_pack", ToPort = "exec.in" }
            ]
        };

        var created = repo.CreateNew(wf);
        Assert.Contains("ext.vnavmesh", created.RequiredPacks);
        Assert.Contains("pack.lifestream", created.RequiredPacks);

        repo.Save(wf);
        var saved = repo.Get("sync-wf")!;
        Assert.Equal(["core.builtin", "ext.vnavmesh", "pack.lifestream"], saved.RequiredPacks);

        var renamed = repo.SaveAndRename("sync-wf", wf with { Id = "sync-wf-2", RequiredPacks = ["core.builtin", "manual.keep"] });
        Assert.Equal(["core.builtin", "ext.vnavmesh", "manual.keep", "pack.lifestream"], renamed.RequiredPacks);

        var encoded = WorkflowShareCodec.Encode(wf with { RequiredPacks = ["core.builtin"] });
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(encoded, out var decoded, out var err), err);
        Assert.Equal(["core.builtin", "ext.vnavmesh", "pack.lifestream"], decoded!.RequiredPacks);

        var exportedJson = repo.ExportJson("sync-wf-2");
        var exportedGraph = WorkflowJson.Deserialize<WorkflowGraph>(exportedJson)!;
        Assert.Contains("ext.vnavmesh", exportedGraph.RequiredPacks);
        Assert.Contains("pack.lifestream", exportedGraph.RequiredPacks);

        var registry = new BuiltInNodeRegistry();
        registry.RegisterProvider(new StubPackProvider("pack.lifestream", "pack.lifestream.tp"));
        var extracted = WorkflowSubWorkflowExtractor.Extract(
            wf with { RequiredPacks = ["core.builtin", "ext.vnavmesh", "pack.lifestream"] },
            ["n_pack"],
            "child-tp",
            "Child Teleport",
            registry);
        Assert.True(extracted.Success, extracted.Error);
        Assert.Equal(["core.builtin", "pack.lifestream"], extracted.ChildWorkflow!.RequiredPacks);
        Assert.Equal(["core.builtin", "ext.vnavmesh"], extracted.ParentWorkflow!.RequiredPacks);
    }

    [Fact]
    public void AnalyzePreflight_DetectsMissingInferredPacksAndClearsLoadedExtensionNamespaces()
    {
        var registry = new BuiltInNodeRegistry();
        var stale = new WorkflowGraph
        {
            Id = "stale-packs",
            Name = "Stale Packs",
            RequiredPacks = ["core.builtin"],
            Nodes =
            [
                new WorkflowNode { Id = "n1", Type = "core.start" },
                new WorkflowNode { Id = "n2", Type = "pack.vnavmesh.go" },
                new WorkflowNode
                {
                    Id = "n3",
                    Type = "core.if",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["condition"] = WorkflowValue.FromString("ext.vnavmesh.isMoving == false")
                    }
                }
            ],
            Edges = []
        };

        var pfMissing = WorkflowShareCodec.AnalyzePreflight(
            stale, "json", registry, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Contains("pack.vnavmesh", pfMissing.RequiredPacks);
        Assert.Contains("ext.vnavmesh", pfMissing.RequiredPacks);
        Assert.Contains("pack.vnavmesh", pfMissing.MissingPacks);
        Assert.Contains("ext.vnavmesh", pfMissing.MissingPacks);

        var pfLoaded = WorkflowShareCodec.AnalyzePreflight(
            stale,
            "json",
            registry,
            null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            loadedExtensionNamespaces: ["vnavmesh"]);
        Assert.DoesNotContain("ext.vnavmesh", pfLoaded.MissingPacks);
        Assert.Contains("pack.vnavmesh", pfLoaded.MissingPacks);
    }

    [Fact]
    public async Task ImportPaths_ForceTriggersEnabledFalse_AndArmedTriggerEngineDoesNotFire()
    {
        var armedSource = new WorkflowGraph
        {
            Id = "armed-import",
            Name = "Armed Import",
            TriggersEnabled = true,
            Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }],
            Edges = [],
            Triggers =
            [
                new WorkflowTrigger
                {
                    Id = "t_chat",
                    Kind = WorkflowTriggerKind.Chat,
                    Enabled = true,
                    ChatTypes = ["say"],
                    ChatPattern = "ping",
                    SenderFilter = "Private Character"
                }
            ]
        };

        var rawJson = WorkflowJson.Serialize(armedSource);
        var editorRes = WorkflowGraphEditor.ImportFromJson(rawJson);
        Assert.True(editorRes.Success, editorRes.Error);
        Assert.False(editorRes.Workflow!.TriggersEnabled);

        var repo = new WorkflowRepository(_tempDir);
        var fromImportJson = repo.ImportJson(rawJson, overwrite: true);
        Assert.False(fromImportJson.TriggersEnabled);

        var fromImportInputJson = repo.ImportInput(rawJson, targetId: "armed-input-json", overwrite: true);
        Assert.False(fromImportInputJson.TriggersEnabled);

        // Build a raw AF1: payload that still has triggersEnabled: true to simulate a legacy or crafted share code.
        var craftedShare = CompressToShareCode(Encoding.UTF8.GetBytes(rawJson));
        var fromImportInputShare = repo.ImportInput(craftedShare, targetId: "armed-input-share", overwrite: true);
        Assert.False(fromImportInputShare.TriggersEnabled);

        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        var time = new ManualTimeProvider();
        using var runner = new WorkflowRunner(registry, gw, time: time);
        using var engine = new WorkflowTriggerEngine(runner, repo, registry, gw, time: time);

        var firedEvents = new System.Collections.Concurrent.ConcurrentQueue<TriggerFiredEvent>();
        engine.TriggerFired += firedEvents.Enqueue;

        // Wait for initial disarmed tick to park on ManualTimeProvider before arming.
        await time.WaitForActiveTimersAsync(1);
        engine.SetArmed(true);

        Assert.False(engine.HasActiveChatTriggers);
        Assert.Equal(0, engine.GetStatusSnapshot().ArmedWorkflowCount);
        Assert.Equal(0, engine.GetStatusSnapshot().ActiveTriggerCount);

        // Complete the mandatory first-armed reseed tick before sending chat events.
        time.Advance(TimeSpan.FromMilliseconds(WorkflowTriggerEngine.TickIntervalMs));
        await time.WaitForActiveTimersAsync(1);

        // Phase A: Imported (disarmed) workflows must never fire across multiple real ticks.
        engine.EnqueueChatEvent(new ChatTriggerEvent(time.GetUtcNow(), "say", "Private Character", "ping"));
        for (var tick = 0; tick < 3; tick++)
        {
            time.Advance(TimeSpan.FromMilliseconds(WorkflowTriggerEngine.TickIntervalMs));
            await time.WaitForActiveTimersAsync(1);
        }

        Assert.Empty(firedEvents);

        // Phase B: Positive control proves the exact same engine, virtual clock, and chat event
        // fire when TriggersEnabled = true while all 3 imported workflows still never fire.
        var control = armedSource with { Id = "control-armed", Name = "Control Armed", TriggersEnabled = true };
        repo.Save(control);
        engine.RebuildIndex();
        Assert.True(engine.HasActiveChatTriggers);
        Assert.Equal(1, engine.GetStatusSnapshot().ArmedWorkflowCount);

        var controlFired = new TaskCompletionSource<TriggerFiredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.TriggerFired += ev => controlFired.TrySetResult(ev);

        engine.EnqueueChatEvent(new ChatTriggerEvent(time.GetUtcNow(), "say", "Private Character", "ping"));
        time.Advance(TimeSpan.FromMilliseconds(WorkflowTriggerEngine.TickIntervalMs));

        var fired = await controlFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("control-armed", fired.WorkflowId);
        Assert.Equal("t_chat", fired.TriggerId);
        Assert.Equal("started", fired.Outcome);

        // Wait for the triggered run to finish so its node resilience timeout timer is disposed
        // before synchronizing on the trigger engine's single tick timer.
        await (runner.ActiveRunTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
        await time.WaitForActiveTimersAsync(1);
        for (var tick = 0; tick < 2; tick++)
        {
            time.Advance(TimeSpan.FromMilliseconds(WorkflowTriggerEngine.TickIntervalMs));
            await time.WaitForActiveTimersAsync(1);
        }

        var only = Assert.Single(firedEvents);
        Assert.Equal("control-armed", only.WorkflowId);
    }

    [Fact]
    public void EncodeAndExportJson_DisarmTriggersAndStripSenderFilterWhenSanitized()
    {
        var wf = new WorkflowGraph
        {
            Id = "share-sanitize",
            Name = "Share Sanitize",
            TriggersEnabled = true,
            Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }],
            Edges = [],
            Triggers =
            [
                new WorkflowTrigger
                {
                    Id = "t_chat",
                    Kind = WorkflowTriggerKind.Chat,
                    Enabled = true,
                    ChatPattern = "ready",
                    SenderFilter = "Secret Player"
                }
            ]
        };

        var plainCode = WorkflowShareCodec.Encode(wf, sanitize: false);
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(plainCode, out var plainDecoded, out var err1), err1);
        Assert.False(plainDecoded!.TriggersEnabled);
        Assert.Equal("Secret Player", plainDecoded.Triggers![0].SenderFilter);

        var cleanCode = WorkflowShareCodec.Encode(wf, sanitize: true);
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(cleanCode, out var cleanDecoded, out var err2), err2);
        Assert.False(cleanDecoded!.TriggersEnabled);
        Assert.Null(cleanDecoded.Triggers![0].SenderFilter);

        var repo = new WorkflowRepository(_tempDir);
        repo.Save(wf);
        var cleanJson = repo.ExportJson("share-sanitize", sanitize: true);
        var exported = WorkflowJson.Deserialize<WorkflowGraph>(cleanJson)!;
        Assert.False(exported.TriggersEnabled);
        Assert.Null(exported.Triggers![0].SenderFilter);
    }

    [Fact]
    public void AnalyzePreflight_PopulatesTriggerAuditFields()
    {
        var wf = new WorkflowGraph
        {
            Id = "audit-triggers",
            Name = "Audit Triggers",
            TriggersEnabled = true,
            Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }],
            Edges = [],
            Triggers =
            [
                new WorkflowTrigger
                {
                    Id = "t1",
                    Kind = WorkflowTriggerKind.Hotkey,
                    Hotkey = "shift+ctrl+k"
                },
                new WorkflowTrigger
                {
                    Id = "t2",
                    Kind = WorkflowTriggerKind.Chat,
                    ChatPattern = "go",
                    SenderFilter = "Raid Lead"
                }
            ]
        };

        var pf = WorkflowShareCodec.AnalyzePreflight(
            wf, "shareCode", new BuiltInNodeRegistry(), null, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(2, pf.TriggerCount);
        Assert.Equal(["chat", "hotkey"], pf.TriggerKinds);
        Assert.Equal(["Ctrl+Shift+K"], pf.HotkeyChords);
        Assert.True(pf.HadTriggersEnabled);
        Assert.True(pf.HasChatSenderFilter);
    }

    [Fact]
    public void ShareCodec_BundleRoundTrip_NestedChildrenCyclesSanitizeAndMaxLimit()
    {
        var childB = new WorkflowGraph
        {
            Id = "child-b",
            Name = "Child B",
            TriggersEnabled = true,
            Triggers = [new WorkflowTrigger { Id = "tb", Kind = WorkflowTriggerKind.Chat, ChatPattern = "b", SenderFilter = "Bob" }],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c_back", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("parent-a") } }
            ],
            Edges = [new WorkflowEdge { Id = "eb", FromNode = "s", FromPort = "exec.out", ToNode = "c_back", ToPort = "exec.in" }]
        };
        var childA = new WorkflowGraph
        {
            Id = "child-a",
            Name = "Child A",
            TriggersEnabled = true,
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "cb", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child-b") } }
            ],
            Edges = [new WorkflowEdge { Id = "ea", FromNode = "s", FromPort = "exec.out", ToNode = "cb", ToPort = "exec.in" }]
        };
        var parent = new WorkflowGraph
        {
            Id = "parent-a",
            Name = "Parent A",
            TriggersEnabled = true,
            Triggers = [new WorkflowTrigger { Id = "tp", Kind = WorkflowTriggerKind.Chat, ChatPattern = "p", SenderFilter = "Alice" }],
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "ca", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("child-a") } },
                new WorkflowNode { Id = "dyn", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("{{ vars.target }}") } }
            ],
            Edges = [new WorkflowEdge { Id = "ep", FromNode = "s", FromPort = "exec.out", ToNode = "ca", ToPort = "exec.in" }]
        };

        var map = new Dictionary<string, WorkflowGraph>(StringComparer.OrdinalIgnoreCase)
        {
            [parent.Id] = parent,
            [childA.Id] = childA,
            [childB.Id] = childB
        };
        var resolver = new StubWorkflowResolver(map);

        var bundleCode = WorkflowShareCodec.EncodeBundle("parent-a", resolver, sanitize: true);
        Assert.True(WorkflowShareCodec.IsBundleShareCode(bundleCode));
        Assert.False(WorkflowShareCodec.IsShareCode(bundleCode));

        Assert.True(WorkflowShareCodec.TryDecodeAnyInput(bundleCode, out var single, out var bundle, out var fmt, out var err), err);
        Assert.Null(single);
        Assert.Equal("bundle", fmt);
        Assert.NotNull(bundle);
        Assert.Equal("parent-a", bundle!.RootWorkflowId);
        Assert.Equal(3, bundle.Workflows.Count);
        Assert.All(bundle.Workflows, static wf => Assert.False(wf.TriggersEnabled));
        Assert.All(bundle.Workflows.SelectMany(static wf => wf.Triggers ?? []), static t => Assert.Null(t.SenderFilter));

        // TryDecodeInput (single-workflow API) must reject AF1B cleanly.
        Assert.False(WorkflowShareCodec.TryDecodeInput(bundleCode, out _, out _, out var singleErr));
        Assert.Contains("AF1B:", singleErr, StringComparison.Ordinal);

        // > 16 workflows rejected on encode.
        var bigMap = new Dictionary<string, WorkflowGraph>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i <= WorkflowShareCodec.MaxBundleWorkflows; i++)
        {
            var id = $"wf-{i}";
            var nodes = new List<WorkflowNode> { new() { Id = "s", Type = "core.start" } };
            if (i < WorkflowShareCodec.MaxBundleWorkflows)
                nodes.Add(new WorkflowNode { Id = "next", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString($"wf-{i + 1}") } });
            bigMap[id] = new WorkflowGraph { Id = id, Name = id, Nodes = nodes };
        }
        Assert.Throws<InvalidOperationException>(() => WorkflowShareCodec.EncodeBundle("wf-0", new StubWorkflowResolver(bigMap)));
    }

    [Fact]
    public void ShareCodec_BundleBombGuardsAndMalformedPayloads_FailCleanly()
    {
        var bombRaw = new byte[2 * 1024 * 1024];
        Array.Fill(bombRaw, (byte)'B');
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(bombRaw, 0, bombRaw.Length);
        var bombCode = WorkflowShareCodec.BundlePrefix + ToBase64Url(ms.ToArray());
        Assert.False(WorkflowShareCodec.TryDecodeBundle(bombCode, out _, out var bombErr));
        Assert.Contains("1024 KiB", bombErr, StringComparison.OrdinalIgnoreCase);

        var oversizedCompressed = WorkflowShareCodec.BundlePrefix + new string('A', (WorkflowShareCodec.MaxCompressedBytes * 4 / 3) + 64);
        Assert.False(WorkflowShareCodec.TryDecodeBundle(oversizedCompressed, out _, out var compErr));
        Assert.Contains("256 KiB", compErr, StringComparison.OrdinalIgnoreCase);

        string EncodeRawJson(string json)
        {
            using var rawMs = new MemoryStream();
            using (var df = new DeflateStream(rawMs, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                df.Write(bytes, 0, bytes.Length);
            }
            return WorkflowShareCodec.BundlePrefix + ToBase64Url(rawMs.ToArray());
        }

        Assert.False(WorkflowShareCodec.TryDecodeBundle(EncodeRawJson("""{"bundleVersion":2,"rootWorkflowId":"a","workflows":[]}"""), out _, out _));
        Assert.False(WorkflowShareCodec.TryDecodeBundle(EncodeRawJson("""{"bundleVersion":1,"rootWorkflowId":"missing","workflows":[{"schemaVersion":1,"id":"a","name":"A","variables":{},"nodes":[],"edges":[]}]}"""), out _, out _));
        Assert.False(WorkflowShareCodec.TryDecodeBundle(EncodeRawJson("""{"bundleVersion":1,"rootWorkflowId":"a","workflows":[{"schemaVersion":1,"id":"a","name":"A","variables":{},"nodes":[],"edges":[]},{"schemaVersion":1,"id":"A","name":"Dup","variables":{},"nodes":[],"edges":[]}]}"""), out _, out _));
    }

    [Fact]
    public void AnalyzeBundlePreflight_OverlaysBundledChildrenAndFlagsExternalMissingAndConflicts()
    {
        var child = new WorkflowGraph
        {
            Id = "bundled-child",
            Name = "Bundled Child",
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
        };
        var parent = new WorkflowGraph
        {
            Id = "bundle-root",
            Name = "Bundle Root",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "ok_sub", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("bundled-child") } },
                new WorkflowNode { Id = "ext_sub", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("external-missing") } }
            ],
            Edges =
            [
                new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "ok_sub", ToPort = "exec.in" },
                new WorkflowEdge { Id = "e2", FromNode = "ok_sub", FromPort = "exec.out", ToNode = "ext_sub", ToPort = "exec.in" }
            ]
        };
        var bundle = new WorkflowShareBundle { RootWorkflowId = "bundle-root", Workflows = [parent, child] };
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bundled-child" };

        var pf = WorkflowShareCodec.AnalyzeBundlePreflight(bundle, new BuiltInNodeRegistry(), null, existing);
        Assert.True(pf.IsBundle);
        Assert.Equal("bundle", pf.Format);
        Assert.True(pf.IdConflict);
        Assert.Equal(["external-missing"], pf.MissingSubWorkflowIds);
        Assert.DoesNotContain("bundled-child", pf.MissingSubWorkflowIds);
        Assert.Equal(2, pf.BundleWorkflows!.Count);
        Assert.True(pf.BundleWorkflows[0].IsRoot);
        Assert.False(pf.BundleWorkflows[0].IdConflict);
        Assert.False(pf.BundleWorkflows[1].IsRoot);
        Assert.True(pf.BundleWorkflows[1].IdConflict);
    }

    [Fact]
    public void WorkflowRepository_ImportBundle_IsAtomicRemapsRefsSupportsSkipAndDisarmsTriggers()
    {
        var repo = new WorkflowRepository(_tempDir);
        var child = new WorkflowGraph
        {
            Id = "sub-step",
            Name = "Sub Step",
            TriggersEnabled = true,
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
        };
        var parent = new WorkflowGraph
        {
            Id = "main-flow",
            Name = "Main Flow",
            TriggersEnabled = true,
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "call", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("sub-step") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "call", ToPort = "exec.in" }]
        };

        var bundleCode = WorkflowShareCodec.EncodeBundle(parent, new StubWorkflowResolver(new Dictionary<string, WorkflowGraph>(StringComparer.OrdinalIgnoreCase)
        {
            [parent.Id] = parent,
            [child.Id] = child
        }));

        // Pre-create conflicting child so atomic check rejects with ZERO partial writes.
        repo.Save(child with { Name = "Existing Child" });
        Assert.Throws<InvalidOperationException>(() => repo.ImportBundle(bundleCode));
        Assert.Null(repo.Get("main-flow"));
        Assert.Equal("Existing Child", repo.Get("sub-step")!.Name);

        // Rename both -> parent's static subWorkflow reference is rewritten to sub-step-v2 automatically.
        var renamed = repo.ImportBundle(bundleCode, [
            new WorkflowRepository.BundleWorkflowResolution("main-flow", "main-flow-v2"),
            new WorkflowRepository.BundleWorkflowResolution("sub-step", "sub-step-v2")
        ]);
        Assert.Equal("main-flow-v2", renamed.RootWorkflow.Id);
        Assert.Equal(2, renamed.ImportedWorkflows.Count);
        Assert.Equal("sub-step-v2", repo.Get("main-flow-v2")!.Nodes.Single(static n => n.Id == "call").Config["workflowId"].AsString());
        Assert.False(repo.Get("main-flow-v2")!.TriggersEnabled);
        Assert.False(repo.Get("sub-step-v2")!.TriggersEnabled);

        // Skip child -> existing child preserved untouched.
        var skipped = repo.ImportBundle(bundleCode, [
            new WorkflowRepository.BundleWorkflowResolution("main-flow", "main-flow-v3"),
            new WorkflowRepository.BundleWorkflowResolution("sub-step", "sub-step", Skip: true)
        ]);
        Assert.Equal(["sub-step"], skipped.SkippedIds);
        Assert.Equal("Existing Child", repo.Get("sub-step")!.Name);
        Assert.NotNull(repo.Get("main-flow-v3"));
    }

    [Fact]
    public void WorkflowSchemaMigration_AndJsonExtensionData_PreserveUnknownFieldsAcrossRoundTrips()
    {
        Assert.False(WorkflowSchemaMigration.DeserializeAndMigrate("[]").Success);
        Assert.False(WorkflowSchemaMigration.DeserializeAndMigrate("""{"schemaVersion":0,"id":"a","name":"A"}""").Success);
        Assert.False(WorkflowSchemaMigration.DeserializeAndMigrate("""{"schemaVersion":99,"id":"a","name":"A"}""").Success);
        Assert.False(WorkflowSchemaMigration.DeserializeAndMigrate("""{"schemaVersion":"1","id":"a","name":"A"}""").Success);

        const string jsonWithExtras = """
            {
              "schemaVersion": 1,
              "id": "ext-data-wf",
              "name": "Ext Data",
              "futureGraphField": { "nested": true },
              "variables": {},
              "nodes": [
                {
                  "id": "s",
                  "type": "core.start",
                  "position": { "x": 10, "y": 20 },
                  "config": {},
                  "resilience": {},
                  "futureNodeFlag": 42
                }
              ],
              "edges": []
            }
            """;

        var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(jsonWithExtras);
        Assert.True(migrated.Success, migrated.Error);
        Assert.False(migrated.Migrated);
        Assert.Equal(1, migrated.OriginalSchemaVersion);

        var cloned = WorkflowGraphEditor.Clone(migrated.Workflow!);
        Assert.True(cloned.ExtensionData!.ContainsKey("futureGraphField"));
        Assert.True(cloned.Nodes[0].ExtensionData!.ContainsKey("futureNodeFlag"));

        var af1 = WorkflowShareCodec.Encode(cloned);
        Assert.True(WorkflowShareCodec.TryDecodeShareCode(af1, out var decodedAf1, out var err1), err1);
        Assert.True(decodedAf1!.ExtensionData!.GetValueOrDefault("futureGraphField").GetProperty("nested").GetBoolean());
        Assert.Equal(42, decodedAf1.Nodes[0].ExtensionData!.GetValueOrDefault("futureNodeFlag").GetInt32());

        var af1b = WorkflowShareCodec.EncodeBundle(cloned, null);
        Assert.True(WorkflowShareCodec.TryDecodeBundle(af1b, out var decodedBundle, out var err2), err2);
        Assert.True(decodedBundle!.Workflows[0].ExtensionData!.ContainsKey("futureGraphField"));
        Assert.Equal(42, decodedBundle.Workflows[0].Nodes[0].ExtensionData!.GetValueOrDefault("futureNodeFlag").GetInt32());
    }

    private sealed class StubWorkflowResolver(IReadOnlyDictionary<string, WorkflowGraph> map) : AetherFlow.Core.Abstractions.IWorkflowResolver
    {
        public WorkflowGraph? Get(string id) => map.TryGetValue(id, out var wf) ? wf : null;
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
            // Ignore temp cleanup errors.
        }
    }

    private static string CompressToShareCode(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);
        return WorkflowShareCodec.Prefix + ToBase64Url(ms.ToArray());
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private sealed class StubPackProvider(string providerId, string typeId) : INodeProvider
    {
        public string ProviderId => providerId;

        public IReadOnlyList<INodeHandler> GetHandlers() => [new StubNodeHandler(typeId)];
    }

    private sealed class StubNodeHandler(string typeId) : INodeHandler
    {
        public string TypeId => typeId;

        public NodeDefinition Definition { get; } = new(
            TypeId: typeId,
            DisplayName: "Stub Pack Node",
            Category: "Extensions",
            Description: "Stub handler for preflight pack resolution test.",
            AccentColor: "#6366f1",
            ExecInputs: [new PortDefinition("exec.in", "In")],
            ExecOutputs: [new PortDefinition("exec.out", "Out")],
            Parameters: []);

        public Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
            => Task.FromResult(NodeResult.Next("exec.out"));
    }
}
