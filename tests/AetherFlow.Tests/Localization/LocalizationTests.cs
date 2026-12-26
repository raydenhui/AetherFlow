using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Localization;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;
using Xunit;

namespace AetherFlow.Tests.Localization;

public sealed class LocalizationTests
{
    [Fact]
    public void EmbeddedDictionaries_HaveFullKeyParityWithEnglish_AndZeroEmptyValues()
    {
        var catalog = LocalizationCatalog.Default;
        var en = catalog.GetRawDictionary("en");
        Assert.True(en.Count >= 60, $"Expected rich base dictionary, found {en.Count} keys.");

        foreach (var lang in LocalizationCatalog.SupportedLanguages)
        {
            var dict = catalog.GetRawDictionary(lang);
            foreach (var key in en.Keys)
            {
                Assert.True(dict.ContainsKey(key), $"Locale '{lang}' is missing key '{key}'.");
                Assert.False(string.IsNullOrWhiteSpace(dict[key]), $"Locale '{lang}' has empty value for key '{key}'.");
            }

            foreach (var extraKey in dict.Keys)
            {
                Assert.True(en.ContainsKey(extraKey), $"Locale '{lang}' has orphan key '{extraKey}' not present in en.json.");
            }
        }
    }

    [Fact]
    public void EmbeddedDictionaries_HavePlaceholderParityAcrossAllLocales()
    {
        var placeholderRegex = new System.Text.RegularExpressions.Regex(@"\{[a-zA-Z0-9_]+\}");
        var catalog = LocalizationCatalog.Default;
        var en = catalog.GetRawDictionary("en");

        foreach (var lang in LocalizationCatalog.SupportedLanguages)
        {
            var dict = catalog.GetRawDictionary(lang);
            foreach (var (key, enVal) in en)
            {
                var expectedTokens = placeholderRegex.Matches(enVal).Select(m => m.Value).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                var actualTokens = placeholderRegex.Matches(dict[key]).Select(m => m.Value).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedTokens, actualTokens);
            }
        }
    }

    [Fact]
    public void IndexHtml_AllDataI18nAttributesExistInEnglishCatalog()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var en = LocalizationCatalog.Default.GetRawDictionary("en");

        var attrMatches = System.Text.RegularExpressions.Regex.Matches(
            html,
            @"data-i18n(?:-(?:placeholder|title))?=""([^""]+)""");

        Assert.True(attrMatches.Count >= 105, $"Expected broad index.html data-i18n coverage, found {attrMatches.Count}.");
        foreach (System.Text.RegularExpressions.Match m in attrMatches)
        {
            var key = m.Groups[1].Value;
            Assert.True(en.ContainsKey(key), $"index.html references unknown i18n key '{key}'.");
        }
    }

    [Fact]
    public void TranslateNodeLabel_LocalizesAllBuiltInNodesAndFallsBackCleanlyForThirdPartyPackAndAddonNodes()
    {
        var catalog = LocalizationCatalog.Default;
        var registry = new BuiltInNodeRegistry();

        // Every built-in node must have an exact English catalog label and non-empty zh-TW / zh-CN / ja labels.
        foreach (var def in registry.GetDefinitions())
        {
            Assert.Equal(def.DisplayName, catalog.TranslateNodeLabel("en", def.TypeId, def.DisplayName));
            foreach (var lang in new[] { "zh-TW", "zh-CN", "ja" })
            {
                var translated = catalog.TranslateNodeLabel(lang, def.TypeId, def.DisplayName);
                Assert.False(string.IsNullOrWhiteSpace(translated));
                Assert.DoesNotContain($"node.{def.TypeId}.name", translated, StringComparison.Ordinal);
            }
        }

        // Third-party Tier 1 pack.* and Tier 3 ext.* nodes MUST fall back cleanly to their English schema DisplayName.
        foreach (var lang in LocalizationCatalog.SupportedLanguages)
        {
            Assert.Equal("Pathfind Move To", catalog.TranslateNodeLabel(lang, "pack.vnavmesh.moveTo", "Pathfind Move To"));
            Assert.Equal("Lifestream Teleport", catalog.TranslateNodeLabel(lang, "pack.lifestream.teleport", "Lifestream Teleport"));
            Assert.Equal("Custom Addon Action", catalog.TranslateNodeLabel(lang, "ext.myaddon.customAction", "Custom Addon Action"));
            Assert.Equal("pack.mystery.unnamed", catalog.TranslateNodeLabel(lang, "pack.mystery.unnamed", string.Empty));
        }
    }

    [Fact]
    public void EmbeddedDictionaries_CoverTemplatesExtensionsAndSubWorkflowsWithDistinctZhTwAndZhCn()
    {
        var catalog = LocalizationCatalog.Default;
        var requiredKeys = new[]
        {
            "tpl.button", "tpl.galleryTitle", "share.copyShareCode", "preflight.importTitle", "preflight.confirmImport",
            "ext.tabTitle", "ext.reloadPacks", "ext.tier1Pack", "ext.tier3Addon", "ext.pluginMissing",
            "run.stepInto", "run.stepOut", "subwf.callStack", "subwf.extractButton", "subwf.extractTitle", "subwf.usedBy"
        };

        foreach (var lang in LocalizationCatalog.SupportedLanguages)
        {
            var dict = catalog.GetRawDictionary(lang);
            foreach (var key in requiredKeys)
                Assert.True(dict.ContainsKey(key) && !string.IsNullOrWhiteSpace(dict[key]), $"Missing '{key}' in '{lang}'.");
        }

        // Strict Traditional Chinese (zh-TW) vs Simplified Chinese (zh-CN) terminology separation
        Assert.Equal("工作流程", catalog.T("zh-TW", "nav.workflows"));
        Assert.Equal("工作流", catalog.T("zh-CN", "nav.workflows"));
        Assert.Equal("範本", catalog.T("zh-TW", "tpl.button"));
        Assert.Equal("模板", catalog.T("zh-CN", "tpl.button"));
        Assert.Equal("重新載入套件", catalog.T("zh-TW", "ext.reloadPacks"));
        Assert.Equal("重载节点包", catalog.T("zh-CN", "ext.reloadPacks"));
        Assert.Equal("呼叫堆疊", catalog.T("zh-TW", "subwf.callStack"));
        Assert.Equal("调用栈", catalog.T("zh-CN", "subwf.callStack"));
        Assert.Equal("コールスタック", catalog.T("ja", "subwf.callStack"));
    }

    [Fact]
    public void LocalizationCatalog_FallsBackStrictlyToEnglish_NeverMixingZhCnIntoZhTw()
    {
        var custom = new LocalizationCatalog(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["en"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["only.en"] = "English Value", ["only.tw"] = "EN TW", ["shared"] = "EN" },
            ["zh-CN"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["only.en"] = "简体值", ["shared"] = "简" },
            ["zh-TW"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["only.tw"] = "繁體值", ["shared"] = "繁" },
            ["ja"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["shared"] = "日" }
        });

        // zh-TW missing "only.en" MUST fall back strictly to English, NEVER zh-CN!
        Assert.Equal("English Value", custom.T("zh-TW", "only.en"));
        Assert.Equal("繁", custom.T("zh-TW", "shared"));
        Assert.Equal("missing.key", custom.T("zh-TW", "missing.key"));

        // zh-CN missing "only.tw" MUST fall back strictly to English, NEVER zh-TW!
        Assert.Equal("EN TW", custom.T("zh-CN", "only.tw"));
        Assert.Equal("简", custom.T("zh-CN", "shared"));

        var twBundle = custom.GetBundle("zh-TW");
        Assert.Equal("zh-TW", twBundle.ResolvedLang);
        Assert.Equal("English Value", twBundle.Strings["only.en"]);
        Assert.Equal("繁體值", twBundle.Strings["only.tw"]);
    }

    [Theory]
    [InlineData("auto", "Japanese", "en-US", "ja")]
    [InlineData("auto", "en", "zh-TW", "en")]
    [InlineData("auto", null, "zh-TW", "zh-TW")]
    [InlineData("auto", null, "zh-HK", "zh-TW")]
    [InlineData("auto", null, "zh-Hant", "zh-TW")]
    [InlineData("auto", null, "zh-CN", "zh-CN")]
    [InlineData("auto", null, "zh-Hans", "zh-CN")]
    [InlineData("auto", null, "ja-JP", "ja")]
    [InlineData("auto", null, "fr-FR", "en")]
    [InlineData("zh-tw", "Japanese", "en-US", "zh-TW")]
    [InlineData("zh-CN", "en", "en-US", "zh-CN")]
    [InlineData("ja", "en", "en-US", "ja")]
    [InlineData("invalid", "Japanese", "en-US", "ja")]
    public void ResolveLanguage_HandlesAutoAndExplicitLocalesCorrectly(string setting, string? clientLang, string? uiCulture, string expected)
    {
        Assert.Equal(expected, LocalizationCatalog.ResolveLanguage(setting, clientLang, uiCulture));
    }

    [Fact]
    public void SelectMenu_ResolveEffectivePattern_RespectsLocalePatternsThenLuminaRefThenTextPattern()
    {
        var newlinePatterns = "en=Tradecraft Leves\nzh-TW=製作理符\nzh-CN=制作理符\nja=製作稼業";
        var jsonPatterns = "{\"en\":\"Tradecraft Leves\",\"zh-TW\":\"製作理符\",\"ja\":\"製作稼業\"}";

        Assert.Equal("製作理符", SelectMenuNodeHandler.ResolveEffectivePattern("Fallback", newlinePatterns, "Addon:123", "zh-TW", _ => "LuminaText"));
        Assert.Equal("制作理符", SelectMenuNodeHandler.ResolveEffectivePattern("Fallback", newlinePatterns, "Addon:123", "zh-CN", _ => "LuminaText"));
        Assert.Equal("製作稼業", SelectMenuNodeHandler.ResolveEffectivePattern("Fallback", jsonPatterns, "Addon:123", "ja", _ => "LuminaText"));

        // zh-CN missing in jsonPatterns -> never falls back to zh-TW; uses luminaSheetRef escaped literal next!
        Assert.Equal(@"Lumina\ \(Text\)", SelectMenuNodeHandler.ResolveEffectivePattern("Fallback", jsonPatterns, "Addon:123", "zh-CN", _ => "Lumina (Text)"));

        // No locale match & no Lumina match -> falls back cleanly to textPattern
        Assert.Equal("Fallback", SelectMenuNodeHandler.ResolveEffectivePattern("Fallback", jsonPatterns, "Addon:999", "fr", _ => null));
    }

    [Fact]
    public void SelectMenu_UpsertLocalePattern_UpdatesInPlaceAndSupportsJsonWithoutCrossMixing()
    {
        var s1 = SelectMenuNodeHandler.UpsertLocalePattern(string.Empty, "en", "Tradecraft Leves");
        Assert.Equal("en=Tradecraft Leves", s1);

        var s2 = SelectMenuNodeHandler.UpsertLocalePattern(s1, "zh-Hant", "製作理符");
        var s3 = SelectMenuNodeHandler.UpsertLocalePattern(s2, "ja", "製作稼業");
        Assert.Equal("en=Tradecraft Leves\nzh-TW=製作理符\nja=製作稼業", s3);

        var s4 = SelectMenuNodeHandler.UpsertLocalePattern(s3, "zh-TW", @"製作理符\ \(HQ\)");
        Assert.Equal("en=Tradecraft Leves\nzh-TW=製作理符\\ \\(HQ\\)\nja=製作稼業", s4);

        var parsed = SelectMenuNodeHandler.ParseLocalePatterns(s4);
        Assert.False(parsed.ContainsKey("zh-CN"));

        var jsonNext = SelectMenuNodeHandler.UpsertLocalePattern("{\"en\":\"Tradecraft\"}", "zh-CN", "制作理符");
        var parsedJson = SelectMenuNodeHandler.ParseLocalePatterns(jsonNext);
        Assert.Equal("Tradecraft", parsedJson["en"]);
        Assert.Equal("制作理符", parsedJson["zh-CN"]);
    }

    [Fact]
    public async Task SelectMenuNode_ExecutesWithLocalePatternsAndLuminaSheetRef()
    {
        var gw = new FakeGameGateway();
        gw.OpenAddon("SelectString");
        gw.LuminaSheetRefs["Addon:1234"] = "製作稼業 (Leve)";
        gw.LatestSnapshot = gw.LatestSnapshot with { ClientLanguage = "ja" };

        string? capturedPattern = null;
        gw.SelectMenuHandler = (_, pat, _) =>
        {
            capturedPattern = pat;
            return new MenuSelectResult(true, "matched", 0);
        };

        var wf = new WorkflowGraph
        {
            Id = "wf-menu-i18n",
            Name = "Menu i18n",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m1",
                    Type = "game.selectMenu",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["addonName"] = WorkflowValue.FromString("SelectString"),
                        ["textPattern"] = WorkflowValue.FromString("Tradecraft Leves"),
                        ["localePatterns"] = WorkflowValue.FromString("en=Tradecraft Leves\nzh-TW=製作理符"),
                        ["luminaSheetRef"] = WorkflowValue.FromString("Addon:1234"),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "m1", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        // ja wasn't in localePatterns, so luminaSheetRef resolved and regex-escaped!
        Assert.Equal(@"製作稼業\ \(Leve\)", capturedPattern);
    }

    [Fact]
    public async Task SelectMenuNode_LegacySchemaV1WithoutLocaleParams_RunsUnchanged()
    {
        var gw = new FakeGameGateway();
        gw.OpenAddon("SelectString");
        gw.LatestSnapshot = gw.LatestSnapshot with { ClientLanguage = "ja" };

        string? capturedPattern = null;
        int? capturedFallback = null;
        gw.SelectMenuHandler = (_, pat, idx) =>
        {
            capturedPattern = pat;
            capturedFallback = idx;
            return new MenuSelectResult(true, "Tradecraft Leves", 1);
        };

        var wf = new WorkflowGraph
        {
            Id = "wf-menu-legacy",
            Name = "Menu Legacy",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m1",
                    Type = "game.selectMenu",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["addonName"] = WorkflowValue.FromString("SelectString"),
                        ["textPattern"] = WorkflowValue.FromString("Tradecraft Leves"),
                        ["fallbackIndex"] = WorkflowValue.FromInt(1),
                        ["settleMs"] = WorkflowValue.FromInt(0)
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "m1", ToPort = "exec.in" }]
        };

        using var runner = new WorkflowRunner(new BuiltInNodeRegistry(), gw);
        await runner.StartAsync(wf).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
        Assert.Equal("Tradecraft Leves", capturedPattern);
        Assert.Equal(1, capturedFallback);
    }

    [Theory]
    [InlineData("Addon:1234", true, "Addon", 1234u, 0)]
    [InlineData("Item:36116", true, "Item", 36116u, 0)]
    [InlineData("Custom/SubSheet:500:2", true, "Custom/SubSheet", 500u, 2)]
    [InlineData("Addon:1234:Text", false, "", 0u, 0)]
    [InlineData("Addon::1234", false, "", 0u, 0)]
    [InlineData("Addon:1234:", false, "", 0u, 0)]
    [InlineData("Addon:1234:0:1", false, "", 0u, 0)]
    [InlineData("Addon:-5", false, "", 0u, 0)]
    [InlineData("Addon:99999999999999", false, "", 0u, 0)]
    [InlineData("BadRefNoRow", false, "", 0u, 0)]
    public void SelectMenu_TryParseLuminaSheetRef_EnforcesStrictSheetRowColumnIndexFormat(
        string raw, bool expectedOk, string expectedSheet, uint expectedRow, int expectedCol)
    {
        var ok = SelectMenuNodeHandler.TryParseLuminaSheetRef(raw, out var sheet, out var rowId, out var col);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedOk, SelectMenuNodeHandler.IsValidLuminaSheetRef(raw));
        if (expectedOk)
        {
            Assert.Equal(expectedSheet, sheet);
            Assert.Equal(expectedRow, rowId);
            Assert.Equal(expectedCol, col);
        }
    }

    [Fact]
    public void WorkflowValidator_FlagsInvalidLocalePatternRegexAndMalformedLuminaSheetRef()
    {
        var wf = new WorkflowGraph
        {
            Id = "wf-menu-val",
            Name = "Menu Val",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode
                {
                    Id = "m1",
                    Type = "game.selectMenu",
                    Config = new(StringComparer.Ordinal)
                    {
                        ["localePatterns"] = WorkflowValue.FromString("ja=[unclosed"),
                        ["luminaSheetRef"] = WorkflowValue.FromString("Addon:1234:Text")
                    }
                }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "m1", ToPort = "exec.in" }]
        };

        var issues = WorkflowValidator.ValidateForSave(wf);
        Assert.Contains(issues, i => i.Code == "INVALID_LOCALE_PATTERN" && i.ParamKey == "localePatterns");
        Assert.Contains(issues, i => i.Code == "INVALID_LUMINA_SHEET_REF" && i.ParamKey == "luminaSheetRef");
    }

    [Fact]
    public void PluginHost_UsesNativeAxisCjkFontWithZeroBundledTtfFiles()
    {
        var pluginDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin");
        var bundledFonts = Directory.GetFiles(pluginDir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Empty(bundledFonts);

        var pluginSrc = File.ReadAllText(Path.Combine(pluginDir, "Plugin.cs"));
        Assert.Contains("NewGameFontHandle(", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("GameFontFamilyAndSize.Axis14", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("_cjkFont?.Dispose()", pluginSrc, StringComparison.Ordinal);

        var hudSrc = File.ReadAllText(Path.Combine(pluginDir, "UI", "RunnerHudWindow.cs"));
        var miniSrc = File.ReadAllText(Path.Combine(pluginDir, "UI", "MiniHudWindow.cs"));
        Assert.DoesNotContain("NewGameFontHandle", hudSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("NewGameFontHandle", miniSrc, StringComparison.Ordinal);
        Assert.Contains("using (_cjkFont.Push())", hudSrc, StringComparison.Ordinal);
        Assert.Contains("using (_cjkFont.Push())", miniSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalWebBridge_I18nGetBundle_ReturnsResolvedBundleAndTracksSettingsLanguageOverWebSocket()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"af-i18n-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new WorkflowRepository(tempDir);
            var registry = new BuiltInNodeRegistry();
            var gw = new FakeGameGateway();
            gw.LatestSnapshot = gw.LatestSnapshot with { ClientLanguage = "ja" };
            var settingsStore = new InMemoryPluginSettingsStore();
            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
            using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null, settingsStore);
            bridge.Start(0);

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

            // Default (no lang param) uses settings.Language ("auto") + clientLanguage ("ja")
            var defaultResp = await SendRpcAsync(ws, "i0", "i18n.getBundle", new { });
            Assert.True(defaultResp.GetProperty("ok").GetBoolean());
            Assert.Equal("auto", defaultResp.GetProperty("result").GetProperty("lang").GetString());
            Assert.Equal("ja", defaultResp.GetProperty("result").GetProperty("resolvedLang").GetString());
            Assert.Equal("ワークフロー", defaultResp.GetProperty("result").GetProperty("strings").GetProperty("nav.workflows").GetString());

            // Explicit lang override
            var twResp = await SendRpcAsync(ws, "i2", "i18n.getBundle", new { lang = "zh-TW" });
            Assert.True(twResp.GetProperty("ok").GetBoolean());
            Assert.Equal("zh-TW", twResp.GetProperty("result").GetProperty("resolvedLang").GetString());
            Assert.Equal("工作流程", twResp.GetProperty("result").GetProperty("strings").GetProperty("nav.workflows").GetString());

            // Persist language change via settings.update -> default i18n.getBundle follows updated language
            var updResp = await SendRpcAsync(ws, "i3", "settings.update", new { settings = new { language = "zh-CN" } });
            Assert.True(updResp.GetProperty("ok").GetBoolean());
            Assert.Equal("zh-CN", updResp.GetProperty("result").GetProperty("language").GetString());

            var cnResp = await SendRpcAsync(ws, "i4", "i18n.getBundle", new { });
            Assert.True(cnResp.GetProperty("ok").GetBoolean());
            Assert.Equal("zh-CN", cnResp.GetProperty("result").GetProperty("resolvedLang").GetString());
            Assert.Equal("工作流", cnResp.GetProperty("result").GetProperty("strings").GetProperty("nav.workflows").GetString());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<JsonElement> SendRpcAsync(ClientWebSocket ws, string id, string method, object parameters)
    {
        var payload = JsonSerializer.Serialize(new { id, method, @params = parameters }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[65536];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                ms.Write(buffer, 0, res.Count);
            }
            while (!res.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) &&
                respId.ValueKind == JsonValueKind.String &&
                string.Equals(respId.GetString(), id, StringComparison.Ordinal))
            {
                return doc.RootElement.Clone();
            }
        }
    }
}
