using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class NamespacedExpressionTests
{
    private readonly ExpressionEvaluator _eval = new();

    private static ExpressionContext CreateContext(
        GameStateSnapshot? snap = null,
        Dictionary<string, WorkflowValue>? vars = null,
        Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? nodeOutputs = null,
        FakeGameGateway? gw = null)
    {
        var gateway = gw ?? new FakeGameGateway();
        if (snap is not null)
            gateway.LatestSnapshot = snap;

        return new ExpressionContext(
            vars ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            nodeOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gateway);
    }

    [Fact]
    public async Task EvaluatesAllCanonicalNamespacedPropertiesAndMethods()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                IsBetweenAreas = false,
                IsDead = false,
                IsInCombat = true,
                IsMounted = true,
                IsOccupied = false,
                TerritoryType = 962,
                PlayerPosition = new Vec3(12.5f, -4.25f, 88.0f),
                Gil = 543_210,
                LeveAllowances = 18,
                AcceptedLeveQuests = 3,
                TargetDataId = 1037282,
                TargetName = "Grigge",
                TargetDistance = 4.5f,
                VisibleAddons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GuildLeve", "SelectString" },
                ActiveConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OccupiedInQuestEvent", "Crafting" },
                ExtensionValues = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["vnavmesh"] = new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["isReady"] = WorkflowValue.FromBool(true),
                        ["pathNodes"] = WorkflowValue.FromInt(7)
                    }
                }
            }
        };
        gw.SetItemCount(36116, hq: true, count: 9);
        gw.SetItemCount(36116, hq: false, count: 4);

        var ctx = CreateContext(gw: gw);

        // Character namespace
        Assert.Equal(543_210L, (await _eval.EvaluateAsync("character.gil", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("character.isLoggedIn", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("character.isDead", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("character.isInCombat", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("character.isMounted", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("character.isOccupied", ctx, CancellationToken.None)).AsBool());

        var posX = await _eval.EvaluateAsync("character.pos.x", ctx, CancellationToken.None);
        var posY = await _eval.EvaluateAsync("character.pos.y", ctx, CancellationToken.None);
        var posZ = await _eval.EvaluateAsync("character.pos.z", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Double, posX.Kind);
        Assert.Equal(12.5, posX.AsDouble(), 4);
        Assert.Equal(-4.25, posY.AsDouble(), 4);
        Assert.Equal(88.0, posZ.AsDouble(), 4);
        Assert.True((await _eval.EvaluateAsync("character.hasCondition(\"OccupiedInQuestEvent\")", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("character.hasCondition(\"BoundByDuty\")", ctx, CancellationToken.None)).AsBool());

        // World namespace
        Assert.Equal(962L, (await _eval.EvaluateAsync("world.territoryId", ctx, CancellationToken.None)).AsInt());
        Assert.False((await _eval.EvaluateAsync("world.isBetweenAreas", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(5.0, (await _eval.EvaluateAsync("world.distanceTo(15.5, -4.25, 92.0)", ctx, CancellationToken.None)).AsDouble(), 4);

        // Target namespace
        Assert.Equal(1037282L, (await _eval.EvaluateAsync("target.dataId", ctx, CancellationToken.None)).AsInt());
        Assert.Equal("Grigge", (await _eval.EvaluateAsync("target.name", ctx, CancellationToken.None)).AsString());
        var targetDist = await _eval.EvaluateAsync("target.distance", ctx, CancellationToken.None);
        Assert.Equal(WorkflowValueKind.Double, targetDist.Kind);
        Assert.Equal(4.5, targetDist.AsDouble(), 4);

        // Inventory namespace
        Assert.Equal(9L, (await _eval.EvaluateAsync("inventory.count(36116, true)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(13L, (await _eval.EvaluateAsync("inventory.count(36116, false)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(13L, (await _eval.EvaluateAsync("inventory.count(36116)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(9L, (await _eval.EvaluateAsync("inventory.hq(36116)", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(4L, (await _eval.EvaluateAsync("inventory.nq(36116)", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("inventory.has(36116)", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("inventory.has(36116, 13)", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("inventory.has(36116, 14)", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("inventory.has(36116, 9, true)", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("inventory.has(36116, 10, true)", ctx, CancellationToken.None)).AsBool());

        // Leves, UI, Crafting, Extensions
        Assert.Equal(18L, (await _eval.EvaluateAsync("leves.allowances", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(3L, (await _eval.EvaluateAsync("leves.accepted", ctx, CancellationToken.None)).AsInt());
        Assert.True((await _eval.EvaluateAsync("ui.addonVisible(\"SelectString\")", ctx, CancellationToken.None)).AsBool());
        Assert.False((await _eval.EvaluateAsync("ui.addonVisible(\"Talk\")", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("crafting.isCrafting", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("ext.vnavmesh.isReady", ctx, CancellationToken.None)).AsBool());
        Assert.Equal(7L, (await _eval.EvaluateAsync("ext.vnavmesh.pathNodes", ctx, CancellationToken.None)).AsInt());
    }

    [Fact]
    public async Task CharacterClientLanguage_ReadsSnapshotAndExistsInCatalog()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { ClientLanguage = "ja" }
        };
        var ctx = CreateContext(gw: gw);

        Assert.Equal("ja", (await _eval.EvaluateAsync("character.clientLanguage", ctx, CancellationToken.None)).AsString());
        Assert.Contains(
            ExpressionCatalog.BuiltInSymbols,
            static s => string.Equals(s.Id, "character.clientLanguage", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ZeroArgCallTolerance_AllowsEmptyParensAndRejectsArgumentsOnProperties()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                Gil = 9999,
                TerritoryType = 128,
                PlayerPosition = new Vec3(3.0f, 4.0f, 5.0f),
                LeveAllowances = 21,
                TargetDistance = 2.5f,
                ActiveConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Crafting" },
                ExtensionValues = new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["demo"] = new Dictionary<string, WorkflowValue>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ready"] = WorkflowValue.FromBool(true)
                    }
                }
            }
        };
        var ctx = CreateContext(gw: gw);

        Assert.Equal(9999L, (await _eval.EvaluateAsync("character.gil()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(128L, (await _eval.EvaluateAsync("WORLD.TERRITORYID()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(3.0, (await _eval.EvaluateAsync("Character.Pos.X()", ctx, CancellationToken.None)).AsDouble(), 4);
        Assert.Equal(21L, (await _eval.EvaluateAsync("leves.allowances()", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(2.5, (await _eval.EvaluateAsync("target.distance()", ctx, CancellationToken.None)).AsDouble(), 4);
        Assert.True((await _eval.EvaluateAsync("crafting.isCrafting()", ctx, CancellationToken.None)).AsBool());
        Assert.True((await _eval.EvaluateAsync("ext.demo.ready()", ctx, CancellationToken.None)).AsBool());

        // Passing arguments to a zero-arg property must throw ExpressionException.
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("character.gil(1)", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("world.territoryId(2)", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("character.pos.x(0)", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("ext.demo.ready(true)", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task EnforcesThreeTierRootPrecedenceAndUnknownLookupSemantics()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                Gil = 777_000,
                TerritoryType = 962
            }
        };

        var ctx = CreateContext(
            vars: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                // Deliberately declare variables colliding with Tier 2 reserved namespaces.
                ["character"] = WorkflowValue.FromJson("""{"gil":42}"""),
                ["world"] = WorkflowValue.FromJson("""{"territoryId":1}"""),
                ["counter"] = WorkflowValue.FromInt(55)
            },
            gw: gw);

        // Tier 1: explicit vars.<name> unambiguously reads the workflow variable.
        Assert.Equal(42L, (await _eval.EvaluateAsync("vars.character.gil", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(1L, (await _eval.EvaluateAsync("$vars[\"world\"].territoryId", ctx, CancellationToken.None)).AsInt());

        // Tier 2: reserved Game State namespace wins over bare variable shadowing.
        Assert.Equal(777_000L, (await _eval.EvaluateAsync("character.gil", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(962L, (await _eval.EvaluateAsync("world.territoryId", ctx, CancellationToken.None)).AsInt());
        Assert.Equal(WorkflowValueKind.Null, (await _eval.EvaluateAsync("character.unknownField", ctx, CancellationToken.None)).Kind);

        // Tier 3: bare variable fallback still works for non-reserved identifiers.
        Assert.Equal(55L, (await _eval.EvaluateAsync("counter", ctx, CancellationToken.None)).AsInt());

        // Unknown bare path returns Null; unknown namespaced function throws ExpressionException.
        Assert.Equal(WorkflowValueKind.Null, (await _eval.EvaluateAsync("foo.bar", ctx, CancellationToken.None)).Kind);
        var ex = await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("foo.bar()", ctx, CancellationToken.None));
        Assert.Contains("Unknown function 'foo.bar'", ex.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("character.nonExistent()", ctx, CancellationToken.None));
        await Assert.ThrowsAsync<ExpressionException>(async () =>
            await _eval.EvaluateAsync("1(2)", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task ParsePostfix_SupportsArbitraryChainsAndEnforcesMaxParseDepth()
    {
        var ctx = CreateContext(
            vars: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["payload"] = WorkflowValue.FromJson("""{"items":[{"name":"alpha"},{"name":"beta"}]}""")
            },
            snap: new GameStateSnapshot { PlayerPosition = new Vec3(9.5f, 1.0f, -2.5f) });

        // Parenthesized expression followed by member & index chains
        Assert.Equal("beta", (await _eval.EvaluateAsync("(vars.payload).items[1].name", ctx, CancellationToken.None)).AsString());
        Assert.Equal(9.5, (await _eval.EvaluateAsync("character[\"pos\"][\"x\"]", ctx, CancellationToken.None)).AsDouble(), 4);

        // Postfix chain depth > 128 must be rejected cleanly by ValidateSyntax and EvaluateAsync.
        var deepDot = "vars" + string.Concat(Enumerable.Repeat(".a", 140));
        var deepIndex = "vars" + string.Concat(Enumerable.Repeat("[0]", 140));
        var deepCall = "f" + string.Concat(Enumerable.Repeat("()", 140));

        foreach (var expr in new[] { deepDot, deepIndex, deepCall })
        {
            var err = ExpressionEvaluator.ValidateSyntax(expr);
            Assert.NotNull(err);
            Assert.Contains("depth", err, StringComparison.OrdinalIgnoreCase);
            await Assert.ThrowsAsync<ExpressionException>(async () =>
                await _eval.EvaluateAsync(expr, ctx, CancellationToken.None));
        }
    }

    [Fact]
    public async Task SeededProperty_AllNamespacedSymbolsMatchLegacyFlatAliases()
    {
        var rng = new Random(20261224);

        for (var i = 0; i < 120; i++)
        {
            var addons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rng.Next(2) == 0) addons.Add("SelectString");
            if (rng.Next(2) == 0) addons.Add("GuildLeve");

            var conds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rng.Next(2) == 0) conds.Add("Mounted");
            if (rng.Next(2) == 0) conds.Add("Crafting");

            var gw = new FakeGameGateway
            {
                LatestSnapshot = new GameStateSnapshot
                {
                    IsLoggedIn = rng.Next(2) == 0,
                    IsBetweenAreas = rng.Next(2) == 0,
                    IsDead = rng.Next(2) == 0,
                    IsInCombat = rng.Next(2) == 0,
                    IsMounted = rng.Next(2) == 0,
                    IsOccupied = rng.Next(2) == 0,
                    TerritoryType = (uint)rng.Next(1, 2000),
                    PlayerPosition = new Vec3(rng.Next(-500, 500), rng.Next(-100, 100), rng.Next(-500, 500)),
                    Gil = rng.Next(0, 10_000_000),
                    LeveAllowances = rng.Next(0, 101),
                    AcceptedLeveQuests = rng.Next(0, 17),
                    TargetDataId = (uint)rng.Next(0, 2_000_000),
                    TargetName = rng.Next(2) == 0 ? "Grigge" : string.Empty,
                    TargetDistance = (float)(rng.NextDouble() * 30.0),
                    VisibleAddons = addons,
                    ActiveConditions = conds
                }
            };

            var nq = rng.Next(0, 99);
            var hq = rng.Next(0, 99);
            gw.SetItemCount(36116, hq: false, count: nq);
            gw.SetItemCount(36116, hq: true, count: hq);

            var ctx = CreateContext(gw: gw);

            (string Canonical, string Legacy)[] pairs =
            [
                ("character.gil", "gil()"),
                ("character.isLoggedIn", "isLoggedIn()"),
                ("character.isDead", "isDead()"),
                ("character.isInCombat", "isInCombat()"),
                ("character.isMounted", "isMounted()"),
                ("character.isOccupied", "isOccupied()"),
                ("character.hasCondition(\"Mounted\")", "hasCondition(\"Mounted\")"),
                ("world.territoryId", "territoryId()"),
                ("world.isBetweenAreas", "isBetweenAreas()"),
                ("world.distanceTo(10, 0, -25)", "distanceTo(10, 0, -25)"),
                ("target.dataId", "targetDataId()"),
                ("target.name", "targetName()"),
                ("leves.allowances", "leveAllowances()"),
                ("leves.accepted", "acceptedLeves()"),
                ("ui.addonVisible(\"GuildLeve\")", "addonVisible(\"GuildLeve\")"),
                ("inventory.count(36116, true)", "itemCount(36116, true)"),
                ("inventory.count(36116, false)", "itemCount(36116, false)")
            ];

            foreach (var (canonical, legacy) in pairs)
            {
                var cVal = await _eval.EvaluateAsync(canonical, ctx, CancellationToken.None);
                var lVal = await _eval.EvaluateAsync(legacy, ctx, CancellationToken.None);
                Assert.Equal(lVal.Kind, cVal.Kind);
                Assert.Equal(lVal.AsString(), cVal.AsString());
            }

            Assert.Equal(nq, (await _eval.EvaluateAsync("inventory.nq(36116)", ctx, CancellationToken.None)).AsInt());
            Assert.Equal(hq, (await _eval.EvaluateAsync("inventory.hq(36116)", ctx, CancellationToken.None)).AsInt());
            Assert.Equal(hq >= 10, (await _eval.EvaluateAsync("inventory.has(36116, 10, true)", ctx, CancellationToken.None)).AsBool());
        }
    }

    [Fact]
    public void WorkflowValidator_WarnsWhenVariableShadowsReservedNamespace()
    {
        var graph = new WorkflowGraph
        {
            Id = "wf-shadow-test",
            Name = "Shadow Test",
            Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
            {
                ["character"] = new() { Type = "string", Default = WorkflowValue.FromString("test") },
                ["World"] = new() { Type = "int", Default = WorkflowValue.FromInt(1) },
                ["safeVar"] = new() { Type = "int", Default = WorkflowValue.FromInt(2) }
            },
            Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }]
        };

        var registry = new BuiltInNodeRegistry();
        var saveIssues = WorkflowValidator.ValidateForSave(graph, registry);
        var runIssues = WorkflowValidator.ValidateForRun(graph, registry);

        var shadowWarnings = saveIssues.Where(static i => i.Code == "SHADOWS_RESERVED_NAMESPACE").ToList();
        Assert.Equal(2, shadowWarnings.Count);
        Assert.All(shadowWarnings, static w => Assert.Equal(ValidationSeverity.Warning, w.Severity));
        Assert.DoesNotContain(runIssues, static i => i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public async Task LocalWebBridge_ExposesExpressionCatalogRpcAndCatalogChangedEvent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"af-expr-cat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new BuiltInNodeRegistry();
            var repo = new WorkflowRepository(tempDir);
            var gateway = new FakeGameGateway();
            var runner = new WorkflowRunner(registry, gateway, workflowResolver: repo);
            var catalog = new ExpressionCatalog();

            using var bridge = new LocalWebBridge(
                runner,
                repo,
                registry,
                gateway,
                _ => null,
                expressionCatalog: catalog);
            bridge.Start(preferredPort: 0);

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

            // Request expression.getCatalog
            var reqBytes = Encoding.UTF8.GetBytes("""{"id":"cat-1","method":"expression.getCatalog"}""");
            await ws.SendAsync(reqBytes, WebSocketMessageType.Text, true, CancellationToken.None);

            JsonDocument? rpcResp = null;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && rpcResp is null)
            {
                var msg = await ReceiveJsonAsync(ws);
                if (msg.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == "cat-1")
                    rpcResp = msg;
                else
                    msg.Dispose();
            }

            Assert.NotNull(rpcResp);
            using (rpcResp)
            {
                Assert.True(rpcResp.RootElement.GetProperty("ok").GetBoolean());
                var symbols = rpcResp.RootElement.GetProperty("result").EnumerateArray().ToList();
                Assert.Contains(symbols, static s => s.GetProperty("id").GetString() == "character.gil");
                Assert.Contains(symbols, static s => s.GetProperty("id").GetString() == "inventory.count");
                Assert.Contains(symbols, static s => s.GetProperty("id").GetString() == "crafting.isCrafting");
            }

            // Register an extension symbol and verify expression.catalogChanged push arrives
            catalog.RegisterExtensionSymbols("vnavmesh",
            [
                new ExpressionSymbolDescriptor(
                    Id: "ext.vnavmesh.isReady",
                    Group: "Extensions",
                    Kind: "property",
                    Signature: "ext.vnavmesh.isReady",
                    ReturnType: "bool",
                    ThreadingMode: "IPC",
                    Description: "True when vnavmesh navmesh is ready.",
                    Example: "ext.vnavmesh.isReady")
            ]);

            JsonDocument? pushEvt = null;
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && pushEvt is null)
            {
                var msg = await ReceiveJsonAsync(ws);
                if (msg.RootElement.TryGetProperty("event", out var evEl) && evEl.GetString() == "expression.catalogChanged")
                    pushEvt = msg;
                else
                    msg.Dispose();
            }

            Assert.NotNull(pushEvt);
            using (pushEvt)
            {
                var payload = pushEvt.RootElement.GetProperty("payload").EnumerateArray().ToList();
                Assert.Contains(payload, static s => s.GetProperty("id").GetString() == "ext.vnavmesh.isReady");
            }

            Assert.True(catalog.UnregisterExtensionSymbols("vnavmesh"));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SafetyFlags_EvaluateInNamespacedExpressionsAndZeroArgCalls()
    {
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot
            {
                IsLoggedIn = true,
                IsInCutscene = true,
                IsBoundByDuty = true,
                IsDutyPopped = true
            }
        };
        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw);

        Assert.True((await eval.EvaluateAsync("character.isInCutscene", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("character.isInCutscene()", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("world.isBoundByDuty", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("world.isBoundByDuty()", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("ui.isDutyPopped", ctx, CancellationToken.None)).AsBool());
        Assert.True((await eval.EvaluateAsync("ui.isDutyPopped()", ctx, CancellationToken.None)).AsBool());

        gw.LatestSnapshot = gw.LatestSnapshot with { IsInCutscene = false, IsBoundByDuty = false, IsDutyPopped = false };
        Assert.False((await eval.EvaluateAsync("character.isInCutscene", ctx, CancellationToken.None)).AsBool());
        Assert.False((await eval.EvaluateAsync("world.isBoundByDuty", ctx, CancellationToken.None)).AsBool());
        Assert.False((await eval.EvaluateAsync("ui.isDutyPopped", ctx, CancellationToken.None)).AsBool());

        var symbols = ExpressionCatalog.Default.GetSymbols();
        Assert.Contains(symbols, static s => s.Id == "character.isInCutscene" && s.Group == "Character" && s.SnapshotKey == "isInCutscene");
        Assert.Contains(symbols, static s => s.Id == "world.isBoundByDuty" && s.Group == "World" && s.SnapshotKey == "isBoundByDuty");
        Assert.Contains(symbols, static s => s.Id == "ui.isDutyPopped" && s.Group == "UI" && s.SnapshotKey == "isDutyPopped");
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, result.Count);
        } while (!result.EndOfMessage);

        return JsonDocument.Parse(ms.ToArray());
    }
}
