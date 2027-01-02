using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Diagnostics;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;
using AetherFlow.Tests;

namespace AetherFlow.Tests.E2E;

public sealed class PurePluginHelpersAndContractsE2ETests
{
    private static readonly string[] FlatWebJsFiles =
    [
        "app.js",
        "canvas-view.js",
        "dashboard-view.js",
        "inspector-view.js",
        "modals-view.js",
        "graph-store.js",
        "node-catalog.js",
        "ws-client.js",
        "studio-helpers.js",
        "remote.js",
        "remote-helpers.js"
    ];

    // E2E-D7-T1-01 (#93)
    [Fact]
    public void E2E_D7_T1_01_FrameGuard_RateLimitsAndReportsSuppressedCountsDeterministically()
    {
        var clock = new ManualTimeProvider();
        var logs = new List<(string Surface, string Message)>();
        var guard = new FrameGuard(
            (ex, msg) => logs.Add((ex.Message, msg)),
            TimeSpan.FromSeconds(5),
            clock);

        guard.Run("Update", static () => throw new InvalidOperationException("boom"));
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            guard.Run("Update", static () => throw new InvalidOperationException("boom"));
        }
        guard.Run("DrawUi", static () => throw new InvalidOperationException("draw-boom"));

        Assert.Equal(2, logs.Count);

        clock.Advance(TimeSpan.FromSeconds(5));
        guard.Run("Update", static () => throw new InvalidOperationException("boom"));
        Assert.Equal(3, logs.Count);
        Assert.Contains("3", logs[2].Message, StringComparison.Ordinal);

        var counter = 0;
        guard.Run("Healthy", counter, static _ => { });
        Assert.Equal(3, logs.Count);
    }

    // E2E-D7-T1-02 (#93)
    [Fact]
    public void E2E_D7_T1_02_ItemCatalogSearch_RanksExactHqPrefixAndSubstringDeterministically()
    {
        var catalog = new ItemSearchEntry[]
        {
            new(100, "Zebra Potion", 1, true),
            new(36116, "Tsai tou Vounou", 2, true),
            new(200, "Potion of Dexterity", 3, true),
            new(201, "Alpha Potion", 4, true),
            new(202, "Potion", 5, true)
        };
        var byId = catalog.ToDictionary(static e => e.ItemId);

        Assert.True(ItemCatalogSearch.IsAllAsciiDigits("1036116"));
        Assert.False(ItemCatalogSearch.IsAllAsciiDigits("36116a"));

        var hqRes = ItemCatalogSearch.SearchArray(catalog, byId, "1036116", 5);
        Assert.Equal(36116u, hqRes[0].ItemId);

        var nameRes = ItemCatalogSearch.SearchArray(catalog, byId, "Potion", 3);
        Assert.Equal(3, nameRes.Count);
        Assert.Equal(200u, nameRes[0].ItemId);
        Assert.Equal(202u, nameRes[1].ItemId);
        Assert.Equal(100u, nameRes[2].ItemId);
    }

    // E2E-D7-T1-03 (#101)
    [Fact]
    public void E2E_D7_T1_03_GuildLeveEntryResolver_CrossVerifiesAndFallsBackByTitle()
    {
        var byId = new Dictionary<uint, LeveMetadata>
        {
            [100] = new(100, "Wrong Leve", 80),
            [1523] = new(1523, "Commanding Craftsmanship", 88)
        };

        bool TryFind(string? title, out LeveMetadata meta)
        {
            meta = byId.Values.FirstOrDefault(m => string.Equals(m.Title, title?.Trim(), StringComparison.OrdinalIgnoreCase));
            return meta.LeveId != 0;
        }

        Assert.True(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(1523, "Commanding Craftsmanship"),
            id => byId.TryGetValue(id, out var m) ? m : null,
            TryFind,
            out var exactId,
            out _,
            out _));
        Assert.Equal(1523u, exactId);

        Assert.True(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(100, "  Commanding Craftsmanship  "),
            id => byId.TryGetValue(id, out var m) ? m : null,
            TryFind,
            out var fallbackId,
            out _,
            out _));
        Assert.Equal(1523u, fallbackId);

        Assert.False(GuildLeveEntryResolver.TryResolveOpenEntry(
            new RawOpenLeveEntry(0, ""),
            id => byId.TryGetValue(id, out var m) ? m : null,
            TryFind,
            out var zeroId,
            out _,
            out _));
        Assert.Equal(0u, zeroId);
    }

    // E2E-D7-T2-01 (#83)
    [Fact]
    public void E2E_D7_T2_01_TurnInSlotSelector_SplitsMixedNqHqWhenHqOnlyFalse()
    {
        Span<TurnInOptionCandidate> options =
        [
            new(36116, IsHighQuality: false, Quantity: 2),
            new(36116, IsHighQuality: true, Quantity: 2)
        ];
        Span<int> indices = stackalloc int[4];

        var mixed = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: false, requiredQuantity: 3, indices);
        Assert.True(mixed.CanSatisfy);
        Assert.Equal(2, mixed.PickCount);
        Assert.Equal(4, mixed.TotalQuantity);

        var hqOnly = TurnInSlotSelector.PlanSlotSelections(options, 36116, hqOnly: true, requiredQuantity: 3, indices);
        Assert.False(hqOnly.CanSatisfy);
        Assert.Equal(2, hqOnly.TotalQuantity);
    }

    // E2E-D7-T2-02 (#84) — uses finalized post-M6B FallbackRegexTimeout (100ms)
    [Fact]
    public void E2E_D7_T2_02_MenuOptionMatcher_ExponentialBacktrackingPattern_TimesOutCleanly()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), MenuOptionMatcher.FallbackRegexTimeout);
        Assert.True(MenuOptionMatcher.TryCompilePattern("(?<=x)(a+)+$", out var regex, out var err), err);
        Assert.NotNull(regex);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = MenuOptionMatcher.MatchEntry(["x" + new string('a', 40) + "!"], regex, "(?<=x)(a+)+$", fallbackIndex: null, out _);
        sw.Stop();

        Assert.False(result.Success);
        Assert.Contains("timed out", result.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Timeout took too long: {sw.Elapsed}");
    }

    // E2E-D7-T2-03 (#70, #85, #86, #93, #101, #102, #103, #104, #113)
    [Fact]
    public void E2E_D7_T2_03_PluginAndImGuiArchitecturalContracts_Hold()
    {
        var pluginCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        var gatewayCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "ECommonsGameGateway.cs"));
        var hudCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        var pumpCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "TriggerEventPump.cs"));
        var pluginCacheCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Extensions", "LoadedPluginCache.cs"));

        Assert.Contains("OnSettingsChanged", pluginCs, StringComparison.Ordinal);
        Assert.Contains("SetLogLevel", pluginCs, StringComparison.Ordinal);
        Assert.Contains("RunBackgroundIoAsync", hudCs, StringComparison.Ordinal);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", pluginCs, StringComparison.Ordinal);
        Assert.Contains("BetweenAreas", gatewayCs, StringComparison.Ordinal);
        Assert.Contains("HitboxRadius", gatewayCs, StringComparison.Ordinal);
        Assert.Contains("LoadedPluginCache", pluginCacheCs, StringComparison.Ordinal);
        Assert.Contains("TriggerEventPump", pumpCs, StringComparison.Ordinal);
        Assert.Contains("GlobalScale", hudCs, StringComparison.Ordinal);
    }

    // E2E-D7-T3-01 (#93)
    [Fact]
    public void E2E_D7_T3_01_ItemCatalogSearch_HandlesDegenerateInputsSafely()
    {
        var catalog = new ItemSearchEntry[] { new(36116, "Tsai tou Vounou", 1, true) };
        var byId = catalog.ToDictionary(static e => e.ItemId);

        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, null, 5));
        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, "   ", 5));
        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, "0", 5));
        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, uint.MaxValue.ToString(), 5));
        Assert.Empty(ItemCatalogSearch.SearchArray(catalog, byId, "Tsai", 0));
        Assert.Empty(ItemCatalogSearch.SearchArray([], new Dictionary<uint, ItemSearchEntry>(), "Tsai", 5));
    }

    // E2E-D7-T3-02 (#84)
    [Fact]
    public void E2E_D7_T3_02_MenuOptionMatcher_HandlesNullEntriesAndInvalidRegex()
    {
        Assert.False(MenuOptionMatcher.TryCompilePattern("[unclosed", out var bad, out var err));
        Assert.Null(bad);
        Assert.False(string.IsNullOrWhiteSpace(err));

        Assert.True(MenuOptionMatcher.TryCompilePattern("Accept", out var good, out _));
        var res = MenuOptionMatcher.MatchEntry([null!, "Accept Quest"], good, "Accept", fallbackIndex: null, out var matchedIndex);
        Assert.True(res.Success);
        Assert.Equal(1, matchedIndex);
        Assert.Equal(1, res.MatchedIndex);
    }

    // E2E-D8-T2-02 (#105, #106, #107, #108, B3, B4, B5)
    [Fact]
    public void E2E_D8_T2_02_WebControllerBehavioralContracts_AcrossAllFlatModules()
    {
        var bundle = string.Concat(FlatWebJsFiles.Select(static f =>
            File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", f)) + "\n"));
        var modalsJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "modals-view.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("syncModalFocusStack", modalsJs, StringComparison.Ordinal);
        Assert.Contains("flushCoalescedTextEdit", appJs, StringComparison.Ordinal);
        Assert.Contains("bridgeStatusMeta", appJs, StringComparison.Ordinal);
        Assert.Contains("aria-labelledby", html, StringComparison.Ordinal);
        Assert.Contains(":focus-visible", css, StringComparison.Ordinal);
        Assert.Contains("syncConsoleDrawer", bundle, StringComparison.Ordinal);
    }

    // E2E-D8-T2-05 (#114)
    [Fact]
    public void E2E_D8_T2_05_ResponsiveTopbarAndFlatEsModuleSplitContract()
    {
        var webDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web");
        var css = File.ReadAllText(Path.Combine(webDir, "styles.css"));
        Assert.Contains("@media (max-width: 1040px)", css, StringComparison.Ordinal);

        var actualJs = Directory.GetFiles(webDir, "*.js", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(webDir, p))
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(FlatWebJsFiles.OrderBy(static f => f, StringComparer.Ordinal).ToArray(), actualJs);

        foreach (var file in FlatWebJsFiles)
        {
            var text = File.ReadAllText(Path.Combine(webDir, file));
            Assert.DoesNotMatch(@"\b(window\.)?(prompt|confirm)\s*\(", text);
            Assert.DoesNotContain("https://cdn.", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // E2E-D9-T1-01 (#72, #95, #109)
    [Fact]
    public void E2E_D9_T1_01_CiReleaseAndSupplyChainIntegrity()
    {
        var ciYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "ci.yml"));
        var releaseYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "release.yml"));
        var dependabot = File.ReadAllText(RepoPaths.PathFromRoot(".github", "dependabot.yml"));

        var shaPinned = new Regex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+@[0-9a-f]{40}\s+#\s*v\d+\.\d+\.\d+$");
        foreach (var yml in new[] { ciYml, releaseYml })
        {
            foreach (Match m in Regex.Matches(yml.Replace("\r\n", "\n", StringComparison.Ordinal), @"(?m)^\s*(?:-\s*)?uses:\s*(.+?)\s*$"))
                Assert.Matches(shaPinned, m.Groups[1].Value.Trim());
        }

        Assert.Contains("--experimental-test-coverage", ciYml, StringComparison.Ordinal);
        Assert.Contains("github-actions", dependabot, StringComparison.Ordinal);
        Assert.Contains("nuget", dependabot, StringComparison.Ordinal);

        var allowedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "xunit",
            "xunit.runner.visualstudio",
            "ECommons",
            "DotNet.ReproducibleBuilds",
            "Microsoft.NET.Test.Sdk",
            "Jint"
        };
        foreach (var csprojPath in Directory.GetFiles(RepoPaths.PathFromRoot("src"), "*.csproj", SearchOption.AllDirectories)
                     .Concat(Directory.GetFiles(RepoPaths.PathFromRoot("tests"), "*.csproj", SearchOption.AllDirectories)))
        {
            var doc = XDocument.Load(csprojPath);
            foreach (var pkg in doc.Descendants("PackageReference"))
            {
                var id = pkg.Attribute("Include")?.Value ?? string.Empty;
                Assert.Contains(id, allowedPackages);
            }
        }
    }

    // E2E-D9-T1-02 (#96, #110, #111, #112, #113, #116)
    [Fact]
    public void E2E_D9_T1_02_LivingDocsAndFourLocaleParity()
    {
        var schemaDoc = File.ReadAllText(RepoPaths.PathFromRoot("docs", "workflow-schema.md"));
        var nodeCatalog = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js"));
        Assert.Equal(22, new BuiltInNodeRegistry().GetDefinitions().Count);

        foreach (var sym in new[] { "replace", "startsWith", "endsWith", "floor", "ceil", "abs", "now", "character.clientLanguage" })
        {
            Assert.Contains(sym, schemaDoc, StringComparison.Ordinal);
            Assert.Contains(sym, nodeCatalog, StringComparison.Ordinal);
        }

        Assert.True(File.Exists(RepoPaths.PathFromRoot("docs", "extensions-guide.md")));
        Assert.Equal(7, WorkflowTemplates.GetSummaries().Count);
        Assert.Contains("three outbound priority lanes", File.ReadAllText(RepoPaths.PathFromRoot("docs", "logging-and-performance.md")), StringComparison.OrdinalIgnoreCase);

        var locales = new[] { "en", "ja", "zh-CN", "zh-TW" };
        HashSet<string>? baselineKeys = null;
        foreach (var loc in locales)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Localization", $"{loc}.json")));
            var keys = doc.RootElement.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            baselineKeys ??= keys;
            Assert.Equal(baselineKeys, keys);
        }
    }

    // E2E-D9-T2-01 (#95, #109)
    [Fact]
    public void E2E_D9_T2_01_PowerShellScripts_EnforceStrictModeAndHardening()
    {
        var getLib = File.ReadAllText(RepoPaths.PathFromRoot("scripts", "Get-DalamudLib.ps1"));
        var testPs1 = File.ReadAllText(RepoPaths.PathFromRoot("scripts", "Test.ps1"));
        var buildPs1 = File.ReadAllText(RepoPaths.PathFromRoot("scripts", "Build.ps1"));
        var deployPs1 = File.ReadAllText(RepoPaths.PathFromRoot("scripts", "Deploy-DevPlugin.ps1"));

        Assert.Contains("Dalamud.dll", getLib, StringComparison.Ordinal);
        Assert.Contains("Set-StrictMode -Version Latest", testPs1, StringComparison.Ordinal);
        Assert.Contains("DALAMUD_HOME", buildPs1, StringComparison.Ordinal);
        Assert.Contains("ShouldProcess", deployPs1, StringComparison.Ordinal);
    }

    // E2E-D9-T2-02 (#115)
    [Fact]
    public void E2E_D9_T2_02_MsBuildStandardizationBoundaries()
    {
        var props = File.ReadAllText(RepoPaths.PathFromRoot("Directory.Build.props"));
        var globalJson = File.ReadAllText(RepoPaths.PathFromRoot("global.json"));
        Assert.True(File.Exists(RepoPaths.PathFromRoot(".editorconfig")));
        Assert.Contains("latest-recommended", props, StringComparison.Ordinal);
        Assert.Contains("Deterministic", props, StringComparison.Ordinal);
        Assert.Contains("ContinuousIntegrationBuild", props, StringComparison.Ordinal);
        Assert.Contains("10.0.100", globalJson, StringComparison.Ordinal);
        Assert.Contains("latestFeature", globalJson, StringComparison.Ordinal);

        var coreCsproj = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "AetherFlow.Core.csproj"));
        var pluginCsproj = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "AetherFlow.Plugin.csproj"));
        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", coreCsproj, StringComparison.Ordinal);
        Assert.Contains("Dalamud.NET.SDK", pluginCsproj, StringComparison.Ordinal);
        Assert.Contains("<Version>", pluginCsproj, StringComparison.Ordinal);
    }

    // E2E-D9-T3-01 (#72, #95, #115)
    [Fact]
    public void E2E_D9_T3_01_AdversarialPurityNoUnapprovedPackagesAndNoLoopbackViolations()
    {
        Assert.False(File.Exists(RepoPaths.PathFromRoot("package.json")));
        var coreFiles = Directory.GetFiles(RepoPaths.PathFromRoot("src", "AetherFlow.Core"), "*.cs", SearchOption.AllDirectories);
        foreach (var file in coreFiles)
        {
            var codeOnly = string.Join('\n', File.ReadAllLines(file).Where(static l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            Assert.DoesNotContain("HttpListener", codeOnly, StringComparison.Ordinal);
            Assert.DoesNotContain("using Dalamud", codeOnly, StringComparison.Ordinal);
            Assert.DoesNotContain("using ECommons", codeOnly, StringComparison.Ordinal);
            Assert.DoesNotContain("IPAddress.Any", codeOnly, StringComparison.Ordinal);
            Assert.DoesNotContain("\"0.0.0.0\"", codeOnly, StringComparison.Ordinal);
        }
    }

    // E2E-T4-12 (#81, #84, #93, #101, #112)
    [Fact]
    public async Task E2E_T4_12_MultilingualExpressionsReDoSSafetyAndPurePluginHelpersJourney()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        var gw = new FakeGameGateway
        {
            LatestSnapshot = new GameStateSnapshot { IsLoggedIn = true, ClientLanguage = "Japanese" }
        };
        var eval = new ExpressionEvaluator();
        var ctx = new ExpressionContext(
            new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
            gw,
            Time: clock);

        Assert.Equal("ja_ok", (await eval.EvaluateAsync("replace('ja-ok', '-', '_')", ctx, CancellationToken.None)).AsString());
        Assert.Equal("Japanese", (await eval.EvaluateAsync("character.clientLanguage", ctx, CancellationToken.None)).AsString());
        var t0 = (await eval.EvaluateAsync("now()", ctx, CancellationToken.None)).AsInt();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(t0 + 2000L, (await eval.EvaluateAsync("now()", ctx, CancellationToken.None)).AsInt());

        Assert.True(MenuOptionMatcher.TryCompilePattern("(?<=x)(a+)+$", out var regex, out _));
        Assert.False(MenuOptionMatcher.MatchEntry(["x" + new string('a', 40) + "!"], regex, "(?<=x)(a+)+$", null, out _).Success);

        var logged = 0;
        var guard = new FrameGuard((_, _) => logged++, TimeSpan.FromSeconds(5), clock);
        guard.Run("Update", static () => throw new InvalidOperationException("err"));
        guard.Run("Update", static () => throw new InvalidOperationException("err"));
        Assert.Equal(1, logged);

        var normalized = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { MaxExecutionHistoryRecords = -1, WebServerPort = 0 });
        Assert.Equal(PluginSettingsSnapshot.DefaultMaxExecutionHistoryRecords, normalized.MaxExecutionHistoryRecords);
        Assert.Equal(PluginSettingsSnapshot.DefaultWebServerPort, normalized.WebServerPort);
    }
}
