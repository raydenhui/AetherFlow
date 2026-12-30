using System.Text.RegularExpressions;

namespace AetherFlow.Tests;

public sealed class ImGuiDesignContractTests
{
    [Fact]
    public void UiTheme_MatchesSinophonePrimitivesAndPaletteStructure()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "UiTheme.cs");
        Assert.True(File.Exists(path), "Missing Sinophone-aligned UiTheme.cs");
        var src = File.ReadAllText(path);

        string[] requiredSymbols =
        [
            "SectionColor",
            "ErrorColor",
            "WarningColor",
            "ActiveGreenColor",
            "MutedTextColor",
            "CardHeaderBg",
            "CardBodyBg",
            "SidebarNavActiveBg",
            "AccentButtonBg",
            "SidebarWidth",
            "DrawCard(",
            "DrawStatusPill(",
            "DrawAlertBanner(",
            "DrawAccentButton(",
            "DrawSidebarNavItem("
        ];

        foreach (var symbol in requiredSymbols)
        {
            Assert.Contains(symbol, src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RunnerHudWindowPartials_PerformZeroSynchronousDiskIoInDrawMethods()
    {
        var uiDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI");
        var hudFiles = Directory.GetFiles(uiDir, "RunnerHudWindow*.cs");
        Assert.True(hudFiles.Length >= 3, "Expected modular RunnerHudWindow partial files.");

        foreach (var file in hudFiles)
        {
            var src = File.ReadAllText(file);

            // Every synchronous Draw* method must never touch disk or synchronous repository I/O directly.
            // Strip RunBackgroundIo lambdas and Task.Run bodies when scanning Draw* methods.
            var methodMatches = Regex.Matches(
                src,
                @"(?:public|private)\s+(?:override\s+)?void\s+Draw[A-Za-z0-9_]*\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}",
                RegexOptions.Singleline);

            foreach (Match m in methodMatches)
            {
                // Remove background task invocation bodies (`RunBackgroundIo(...)` and `Task.Run(...)`)
                // using balanced parentheses so lambdas off the render thread do not trigger false positives.
                var body = StripBalancedCall(m.Groups["body"].Value, "RunBackgroundIoAsync");
                body = StripBalancedCall(body, "RunBackgroundIo");
                body = StripBalancedCall(body, "Task.Run");

                Assert.DoesNotContain("_repository.ListAll", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ListWithDiagnostics", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Get(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Save(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.CreateNew(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.SaveAndRename(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.SaveAndRenameWithReferences(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Delete(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.DeleteGuarded(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Rename(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.InstantiateTemplate(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ExportShareCode(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ExportBundleShareCode(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ImportInput(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ImportBundle(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.RenameWithReferences(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_runner.StartAsync(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_triggerEngine.Disarm(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_triggerEngine.SetArmed(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_config.Save(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_webBridge.Stop(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_webBridge.Start(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_extensionHost.ReloadPacks(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_extensionHost.InstallSamplePack(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_extensionHost.ImportPackJson(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("File.Read", body, StringComparison.Ordinal);
                Assert.DoesNotContain("File.Write", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Directory.", body, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void RunnerHudWindowPanels_HasZeroBlockingGetAwaiterGetResult()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs");
        var src = File.ReadAllText(path);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", src, StringComparison.Ordinal);
        Assert.Contains("RunBackgroundIoAsync(", src, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPanels_TryStartSelectedWorkflow_DispatchesStartAsyncOffUiThread()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs");
        var src = File.ReadAllText(path);

        var methodMatch = Regex.Match(
            src,
            @"private\s+void\s+TryStartSelectedWorkflow\s*\([\s\S]*?\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(methodMatch.Success, "Could not locate TryStartSelectedWorkflow in RunnerHudWindow.Panels.cs");

        var body = methodMatch.Groups["body"].Value;
        Assert.Contains("_startInFlight", body, StringComparison.Ordinal);
        Assert.Contains("Task.Run(", body, StringComparison.Ordinal);
        Assert.Contains("_runner.StartAsync(", body, StringComparison.Ordinal);
        Assert.Contains("PostUi(", body, StringComparison.Ordinal);

        // Once Task.Run(...) is stripped, zero direct _runner.StartAsync calls may remain on the UI thread.
        var uiThreadOnly = StripBalancedCall(body, "Task.Run");
        Assert.DoesNotContain("_runner.StartAsync(", uiThreadOnly, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPartials_NeverTouchConfigSelectedWorkflowIdDirectly()
    {
        var uiDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI");
        var hudFiles = Directory.GetFiles(uiDir, "RunnerHudWindow*.cs");
        Assert.True(hudFiles.Length >= 3);

        var usesBridgeSelectedRead = false;
        var usesBridgeSelectedWrite = false;

        foreach (var file in hudFiles)
        {
            var src = File.ReadAllText(file);
            Assert.DoesNotContain("_config.SelectedWorkflowId", src, StringComparison.Ordinal);
            Assert.DoesNotContain("_config.WebServerPort", src, StringComparison.Ordinal);
            if (src.Contains("_settingsBridge.SelectedWorkflowId", StringComparison.Ordinal))
                usesBridgeSelectedRead = true;
            if (src.Contains("_settingsBridge.SetSelectedWorkflowId(", StringComparison.Ordinal))
                usesBridgeSelectedWrite = true;
        }

        Assert.True(usesBridgeSelectedRead, "Expected RunnerHudWindow to read SelectedWorkflowId via PluginSettingsBridge.");
        Assert.True(usesBridgeSelectedWrite, "Expected RunnerHudWindow to write SelectedWorkflowId via PluginSettingsBridge.");
    }

    private static string StripBalancedCall(string source, string methodName)
    {
        var token = methodName + "(";
        var sb = new System.Text.StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            var idx = source.IndexOf(token, i, StringComparison.Ordinal);
            if (idx < 0)
            {
                sb.Append(source, i, source.Length - i);
                break;
            }

            sb.Append(source, i, idx - i);
            var depth = 0;
            var j = idx + methodName.Length;
            while (j < source.Length)
            {
                if (source[j] == '(') depth++;
                else if (source[j] == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        j++;
                        break;
                    }
                }
                j++;
            }
            i = j;
        }
        return sb.ToString();
    }

    [Fact]
    public void RunnerHudWindowWorkflows_OpensEveryImGuiPopupInSameScopeAsBeginPopup()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs");
        var src = File.ReadAllText(path);

        var openMatches = Regex.Matches(src, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
        var beginMatches = Regex.Matches(src, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");

        Assert.True(openMatches.Count >= 5, "Expected at least 5 workflow editor popups.");
        Assert.Equal(beginMatches.Count, openMatches.Count);

        // Every OpenPopup(X) must be inside the exact same Draw*Popup() method as BeginPopup(X)
        // so Dear ImGui's ID stack hashes both calls identically.
        var popupMethods = Regex.Matches(
            src,
            @"private\s+void\s+Draw[A-Za-z0-9_]*Popup\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);

        var matchedPopupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match pm in popupMethods)
        {
            var body = pm.Groups["body"].Value;
            var open = Regex.Match(body, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
            var begin = Regex.Match(body, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");
            Assert.True(open.Success && begin.Success, "Each Draw*Popup method must pair OpenPopup and BeginPopup.");
            Assert.Equal(begin.Groups["id"].Value, open.Groups["id"].Value);
            matchedPopupIds.Add(open.Groups["id"].Value);
        }

        Assert.Equal(openMatches.Count, matchedPopupIds.Count);
    }

    [Fact]
    public void RunnerHudWindowWorkflows_DoesNotSerializeWorkflowJsonEveryFrameForDirtyCheck()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs");
        var src = File.ReadAllText(path);

        var dirtyProp = Regex.Match(src, @"private\s+bool\s+IsEditorDirty[\s\S]*?;");
        Assert.True(dirtyProp.Success, "Expected IsEditorDirty property.");
        Assert.DoesNotContain("WorkflowJson.Serialize", dirtyProp.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowWorkflows_SupportsStandaloneListEditingImportAndExport()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs");
        Assert.True(File.Exists(path), "Missing RunnerHudWindow.Workflows.cs");
        var src = File.ReadAllText(path);

        string[] requiredFeatures =
        [
            "DrawWorkflowsListView",
            "DrawStructuredWorkflowEditor",
            "DrawEditorNodesSplit",
            "DrawSelectedNodeInspector",
            "DrawSchemaParameterControl",
            "DrawEditorConnectionsTab",
            "DrawEditorVariablesTab",
            "DrawEditorOverviewTab",
            "OpenExportJsonFileDialog",
            "OpenImportJsonFileDialog",
            "SaveFileDialog",
            "OpenFileDialog",
            "WorkflowGraphEditor.AddNode",
            "WorkflowGraphEditor.UpdateNodeParameter",
            "WorkflowGraphEditor.Connect",
            "WorkflowGraphEditor.UpdateEdgeStyle",
            "WorkflowGraphEditor.AddVariable",
            "WorkflowGraphEditor.UpdateNodeCompletion",
            "WorkflowGraphEditor.ShouldShowLowSettleHint",
            "WorkflowFlowSorter.Sort",
            "GetCachedFlowOrder",
            "DrawFlowOrderedNodeList",
            "DrawInlineNodeValidationPill",
            "DrawAddNextNodePopup",
            "DrawExprHelperPopup",
            "UndoEditingWorkflow",
            "RedoEditingWorkflow",
            "ExpressionCatalog.Default.GetSymbols",
            "DrawNodeCompletionCard",
            "TestSingleNodeAsync"
        ];

        foreach (var feat in requiredFeatures)
        {
            Assert.Contains(feat, src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RunnerHudWindowPanels_SyncSettingsThroughPluginSettingsBridge()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs");
        Assert.True(File.Exists(path), "Missing RunnerHudWindow.Panels.cs");
        var src = File.ReadAllText(path);

        Assert.Contains("_settingsBridge.GetSettings()", src, StringComparison.Ordinal);
        Assert.Contains("_settingsBridge.UpdateSettings(", src, StringComparison.Ordinal);
        Assert.Contains("_settingsBridge.ResetSettings()", src, StringComparison.Ordinal);
        Assert.Contains("DrawGameStateSection", src, StringComparison.Ordinal);
        Assert.Contains("ImGui.InputTextWithHint(\"##gsFilter\"", src, StringComparison.Ordinal);
        Assert.Contains("ImGui.CollapsingHeader(", src, StringComparison.Ordinal);
        Assert.Contains("UiTheme.CategoryHeaderBg", src, StringComparison.Ordinal);
        Assert.Contains("DrawWatchedInventoryPinBar", src, StringComparison.Ordinal);
        Assert.Contains("DrawWatchedInventoryTable", src, StringComparison.Ordinal);
        Assert.Contains("TryFindActiveLoopProgress", src, StringComparison.Ordinal);
        Assert.Contains("ImGui.ProgressBar(", src, StringComparison.Ordinal);
        Assert.Contains("DrawLiveVariablesTelemetryTable", src, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowWorkflows_RequiresHoldingCtrlToDeleteWorkflow()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs");
        var src = File.ReadAllText(path);

        Assert.Contains("ImGui.GetIO().KeyCtrl", src, StringComparison.Ordinal);
        Assert.Contains("Hold Ctrl to Delete###delConfirm", src, StringComparison.Ordinal);
    }

    [Fact]
    public void MiniHudWindow_IsPinnableIgnoresEscapeAndPerformsZeroDiskIoInDraw()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "MiniHudWindow.cs");
        Assert.True(File.Exists(path), "Missing MiniHudWindow.cs");
        var src = File.ReadAllText(path);

        Assert.Contains("AllowPinning = true;", src, StringComparison.Ordinal);
        Assert.Contains("RespectCloseHotkey = false;", src, StringComparison.Ordinal);
        Assert.Contains("ImGuiWindowFlags.AlwaysAutoResize", src, StringComparison.Ordinal);
        Assert.Contains("UiTheme.DrawStatusDot(", src, StringComparison.Ordinal);
        Assert.Contains("UiTheme.DrawDangerButton(", src, StringComparison.Ordinal);
        Assert.Contains("###miniFullHud", src, StringComparison.Ordinal);
        Assert.Contains("hud.fullHud", src, StringComparison.Ordinal);
        Assert.Equal("Full HUD", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "hud.fullHud"));
        Assert.Contains("using (_cjkFont.Push())", src, StringComparison.Ordinal);

        Assert.DoesNotContain("_repository.", src, StringComparison.Ordinal);
        Assert.DoesNotContain("_config.Save(", src, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Read", src, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Write", src, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.", src, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPickers_PairsAllPopupsAndSupportsLivePickers()
    {
        var path = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Pickers.cs");
        Assert.True(File.Exists(path), "Missing RunnerHudWindow.Pickers.cs");
        var src = File.ReadAllText(path);

        var openMatches = Regex.Matches(src, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
        var beginMatches = Regex.Matches(src, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");
        Assert.Equal(3, openMatches.Count);
        Assert.Equal(openMatches.Count, beginMatches.Count);

        var popupMethods = Regex.Matches(
            src,
            @"private\s+void\s+Draw[A-Za-z0-9_]*Popup\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);

        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match pm in popupMethods)
        {
            var body = pm.Groups["body"].Value;
            var open = Regex.Match(body, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
            var begin = Regex.Match(body, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");
            Assert.True(open.Success && begin.Success);
            Assert.Equal(open.Groups["id"].Value, begin.Groups["id"].Value);
            matchedIds.Add(open.Groups["id"].Value);
        }

        Assert.Equal(3, matchedIds.Count);
        Assert.Contains("CaptureInventoryItemsAsync", src, StringComparison.Ordinal);
        Assert.Contains("CaptureOpenMenuAsync", src, StringComparison.Ordinal);
        Assert.Contains("CaptureOpenLevesAsync", src, StringComparison.Ordinal);
        Assert.Contains("UpsertLocalePattern(", src, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindow_ExposesNodeMuteRunFromHereAndDryRunControls()
    {
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));
        var hudSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));

        Assert.Contains("WorkflowGraphEditor.SetNodeDisabled", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("Disable (Bypass)", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("Run From Here###inspRunFromHere", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("Dry Run From Here###inspDryRunFromHere", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("[MUTED]", workflowsSrc, StringComparison.Ordinal);

        Assert.Contains("###runnerDryRun", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("run.dryRun", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("run.dryRunBadge", hudSrc, StringComparison.Ordinal);
        Assert.Equal("Dry Run", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "run.dryRun"));
        Assert.Equal("DRY RUN", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "run.dryRunBadge"));
        Assert.Contains("settingsLangCard", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("settings.cjkFontNote", panelsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowSharing_PairsAllPopupsAndSupportsTemplatesShareCodeAndPreflight()
    {
        var sharingPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Sharing.cs");
        var workflowsPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs");
        Assert.True(File.Exists(sharingPath), "Missing RunnerHudWindow.Sharing.cs");

        var sharingSrc = File.ReadAllText(sharingPath);
        var workflowsSrc = File.ReadAllText(workflowsPath);

        var openMatches = Regex.Matches(sharingSrc, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
        var beginMatches = Regex.Matches(sharingSrc, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");
        Assert.True(openMatches.Count >= 1, "Expected at least 1 popup in RunnerHudWindow.Sharing.cs.");
        Assert.Equal(openMatches.Count, beginMatches.Count);

        var popupMethods = Regex.Matches(
            sharingSrc,
            @"private\s+void\s+Draw[A-Za-z0-9_]*Popup\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);

        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match pm in popupMethods)
        {
            var body = pm.Groups["body"].Value;
            var open = Regex.Match(body, @"ImGui\.OpenPopup\((?<id>[A-Za-z0-9_]+)\)");
            var begin = Regex.Match(body, @"ImGui\.BeginPopup\((?<id>[A-Za-z0-9_]+)\)");
            Assert.True(open.Success && begin.Success);
            Assert.Equal(open.Groups["id"].Value, begin.Groups["id"].Value);
            matchedIds.Add(open.Groups["id"].Value);
        }

        Assert.Equal(openMatches.Count, matchedIds.Count);
        Assert.Contains("WorkflowTemplates.GetSummaries()", sharingSrc, StringComparison.Ordinal);
        Assert.Contains("_repository.InstantiateTemplate(", sharingSrc, StringComparison.Ordinal);
        Assert.Contains("_repository.ExportShareCode(", sharingSrc, StringComparison.Ordinal);
        Assert.Contains("WorkflowShareCodec.AnalyzePreflight(", sharingSrc, StringComparison.Ordinal);
        Assert.Contains("TryGetCachedItemName(", sharingSrc, StringComparison.Ordinal);

        Assert.Contains("###wfBtnTpl", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("tpl.button", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Templates", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "tpl.button"));
        Assert.Contains("###rowShare", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("share.shareButton", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Share", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "share.shareButton"));
        Assert.Contains("###edCopyShare", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("share.copyShareCode", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Copy Share Code (AF1)", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "share.copyShareCode"));
        Assert.Contains("###impPreflight", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("preflight.inspectShort", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Inspect & Preflight", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "preflight.inspectShort"));
        Assert.Contains("_repository.ImportInput(", workflowsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPanels_ExposesExtensionsSettingsWithAsyncReload()
    {
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));

        Assert.Contains("settingsExtensionsCard", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("###setReloadPacks", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ext.reloadPacks", panelsSrc, StringComparison.Ordinal);
        Assert.Equal("Reload Packs", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "ext.reloadPacks"));
        Assert.Contains("###setCopyPacksDir", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("ext.copyPacksFolder", panelsSrc, StringComparison.Ordinal);
        Assert.Equal("Copy Packs Folder", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "ext.copyPacksFolder"));
        Assert.Contains("_extensionHost.ListExtensions()", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("host.ReloadPacks()", panelsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindow_ExposesSubWorkflowPickerUsedByGuardedDeleteAndReferenceRename()
    {
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));

        Assert.Contains("ParameterFieldType.WorkflowPicker", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("GetCachedDependencyIndex", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("##wfPickSearch", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("subwf.usedBy", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Used by", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "subwf.usedBy"));
        Assert.Contains("subwf.referencedBy", workflowsSrc, StringComparison.Ordinal);
        Assert.Equal("Referenced by", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "subwf.referencedBy"));
        Assert.Contains("SaveAndRenameWithReferences", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("DeleteGuarded", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("###metaUpdRefs", workflowsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindow_ExposesNestedSubWorkflowDebuggingControlsAndScopedBreakpoints()
    {
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));

        Assert.Contains("###runnerStepInto", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("run.stepInto", panelsSrc, StringComparison.Ordinal);
        Assert.Equal("Step Into", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "run.stepInto"));
        Assert.Contains("###runnerStepOut", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("run.stepOut", panelsSrc, StringComparison.Ordinal);
        Assert.Equal("Step Out", AetherFlow.Core.Localization.LocalizationCatalog.Default.T("en", "run.stepOut"));
        Assert.Contains("_runner.StepInto()", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("_runner.StepOut()", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("###csFrame_", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("snap.ActiveVariables", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("HasScopedBreakpoint(", workflowsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowWorkflows_VariablesTableSeparatesHudAndContractColumnsWithGlobalScale()
    {
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));
        Assert.Contains("ImGui.BeginTable(\"###varsTable\", 7,", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("ImGui.TableSetupColumn(\"HUD\", ImGuiTableColumnFlags.WidthFixed, 56f * scale)", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("ImGui.TableSetupColumn(\"Contract\", ImGuiTableColumnFlags.WidthFixed, 138f * scale)", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("ImGuiHelpers.GlobalScale", workflowsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowWorkflows_CachesHealthEvaluationsAndPinOutputSerializationInDraw()
    {
        var hudSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));

        // CatalogChanged must increment _registryVersion and unsubscribe in Dispose().
        Assert.Contains("_registry.CatalogChanged += OnRegistryCatalogChanged;", hudSrc, StringComparison.Ordinal);
        Assert.Contains("_registry.CatalogChanged -= OnRegistryCatalogChanged;", hudSrc, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Increment(ref _registryVersion)", hudSrc, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Read(ref _registryVersion)", workflowsSrc, StringComparison.Ordinal);

        // DrawWorkflowsListView and DrawStructuredWorkflowEditor must use cached health helpers, never direct EvaluateHealth.
        var listViewMatch = Regex.Match(workflowsSrc, @"private\s+void\s+DrawWorkflowsListView\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var editorMatch = Regex.Match(workflowsSrc, @"private\s+void\s+DrawStructuredWorkflowEditor\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var flowOrderMatch = Regex.Match(workflowsSrc, @"private\s+IReadOnlyList<FlowOrderedNode>\s+GetCachedFlowOrder\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var inspectorMatch = Regex.Match(workflowsSrc, @"private\s+void\s+DrawSelectedNodeInspector\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);

        Assert.True(listViewMatch.Success && editorMatch.Success && flowOrderMatch.Success && inspectorMatch.Success);

        var listViewBody = listViewMatch.Groups["body"].Value;
        Assert.DoesNotContain("WorkflowGraphEditor.EvaluateHealth(", listViewBody, StringComparison.Ordinal);
        Assert.Contains("GetCachedWorkflowHealthMap(", listViewBody, StringComparison.Ordinal);
        Assert.Contains("GetCachedFilteredWorkflows(", listViewBody, StringComparison.Ordinal);

        var editorBody = editorMatch.Groups["body"].Value;
        Assert.DoesNotContain("WorkflowGraphEditor.EvaluateHealth(", editorBody, StringComparison.Ordinal);
        Assert.Contains("GetCachedEditorHealth(", editorBody, StringComparison.Ordinal);

        var flowOrderBody = flowOrderMatch.Groups["body"].Value;
        Assert.Contains("_cachedFlowRegistryVersion", flowOrderBody, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Read(ref _registryVersion)", flowOrderBody, StringComparison.Ordinal);

        // DrawSelectedNodeInspector must cache serialized pin.Outputs by pin & Outputs reference, never re-serializing every frame.
        var inspectorBody = inspectorMatch.Groups["body"].Value;
        Assert.DoesNotContain("TextWrapped(WorkflowJson.Serialize(pin.Outputs))", inspectorBody, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(pin, _cachedPinRef)", inspectorBody, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(pin.Outputs, _cachedPinOutputsRef)", inspectorBody, StringComparison.Ordinal);
        Assert.Contains("_cachedPinOutputsJson", inspectorBody, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(inspectorBody, @"WorkflowJson\.Serialize\(pin\.Outputs\)"));

        // ClearEditorDerivedCaches must release cached workflow/node references so closed graphs can be collected immediately.
        var clearCachesMatch = Regex.Match(workflowsSrc, @"private\s+void\s+ClearEditorDerivedCaches\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(clearCachesMatch.Success);
        var clearCachesBody = clearCachesMatch.Groups["body"].Value;
        Assert.Contains("_cachedFlowWorkflowsRef = null;", clearCachesBody, StringComparison.Ordinal);
        Assert.Contains("_cachedFlowOrder = [];", clearCachesBody, StringComparison.Ordinal);
        Assert.Contains("_cachedNodeDisplayTitles.Clear();", clearCachesBody, StringComparison.Ordinal);
        Assert.Contains("_cachedOutEdgeCounts.Clear();", clearCachesBody, StringComparison.Ordinal);
        Assert.Contains("_cachedNodeValidation.Clear();", clearCachesBody, StringComparison.Ordinal);
        Assert.Contains("_cachedUnreachableCount = 0;", clearCachesBody, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPanels_UsesImGuiListClipperWithLeakFreeDestroyInLargeTables()
    {
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));

        // Never allow stack-allocated ImGuiListClipper (calling Destroy on stack struct corrupts native heap).
        Assert.DoesNotContain("new ImGuiListClipper(", panelsSrc, StringComparison.Ordinal);

        var createMatches = Regex.Matches(panelsSrc, @"ImGui\.ImGuiListClipper\(\)");
        var destroyMatches = Regex.Matches(panelsSrc, @"clipper\.Destroy\(\)");
        var finallyMatches = Regex.Matches(
            panelsSrc,
            @"finally\s*\{\s*if\s*\(!clipper\.IsNull\)\s*\{\s*clipper\.End\(\);\s*clipper\.Destroy\(\);\s*\}\s*\}",
            RegexOptions.Singleline);

        Assert.True(createMatches.Count >= 4, $"Expected >= 4 ImGuiListClipper tables (History Runs, Trace, History Logs, Console Logs), found {createMatches.Count}.");
        Assert.Equal(createMatches.Count, destroyMatches.Count);
        Assert.Equal(createMatches.Count, finallyMatches.Count);

        // Clipped log/trace renderers must never use TextWrapped inside uniform-height table rows and must sanitize single-line cells.
        var logsMatch = Regex.Match(panelsSrc, @"private\s+void\s+DrawLogsSection\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var rowMatch = Regex.Match(panelsSrc, @"private\s+static\s+void\s+DrawSingleLineLogTableRow\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var detailMatch = Regex.Match(panelsSrc, @"private\s+void\s+DrawLoadedHistoryDetailPane\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(logsMatch.Success && rowMatch.Success && detailMatch.Success);
        Assert.DoesNotContain("ImGui.TextWrapped(", logsMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("ImGui.TextWrapped(", rowMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("LogLevelFilter.NormalizeEntryLevel(entry.Level)", rowMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("LogLevelFilter.ParseEntrySeverity(level)", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("CollapseNewlines(step.Status)", detailMatch.Groups["body"].Value, StringComparison.Ordinal);
    }

    [Fact]
    public void UiTheme_DefinesGlobalScaleHelperAndScalesSidebarWidth()
    {
        var src = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "UiTheme.cs"));

        Assert.Contains("public static float Scale(float px) => px * MathF.Max(0.75f, ImGuiHelpers.GlobalScale);", src, StringComparison.Ordinal);
        Assert.Contains("public static Vector2 Scale(float x, float y)", src, StringComparison.Ordinal);
        Assert.Contains("public static float SidebarWidth => Scale(196f);", src, StringComparison.Ordinal);
        Assert.Contains("ImGui.PushTextWrapPos(Scale(wrapWidth));", src, StringComparison.Ordinal);
        Assert.Contains("public static bool DrawAlertBanner(", src, StringComparison.Ordinal);
        Assert.Contains("bool dismissible = false", src, StringComparison.Ordinal);
        Assert.Contains("ImGui.SmallButton(\"×###dismiss\")", src, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindow_ScalesUiLayoutAndAvoidsHardcodedSameLine145()
    {
        string[] uiFiles =
        [
            "RunnerHudWindow.cs",
            "RunnerHudWindow.Panels.cs",
            "RunnerHudWindow.Workflows.cs",
            "RunnerHudWindow.Pickers.cs",
            "RunnerHudWindow.Sharing.cs",
            "MiniHudWindow.cs"
        ];

        foreach (var file in uiFiles)
        {
            var src = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", file));
            Assert.Contains("UiTheme.Scale(", src, StringComparison.Ordinal);
        }

        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));
        Assert.DoesNotContain("ImGui.SameLine(145f)", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("UiTheme.Scale(145f)", workflowsSrc, StringComparison.Ordinal);

        // Dalamud Window auto-scales Size and MinimumSize — verify RunnerHudWindow does not double-scale them.
        var hudSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        Assert.Contains("Size = new Vector2(960f, 680f);", hudSrc, StringComparison.Ordinal);
        Assert.Contains("MinimumSize = new Vector2(720f, 500f),", hudSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindow_GuardsDirtyEditorNavigationAndAutoClearsDismissibleFeedback()
    {
        var hudSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        var workflowsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Workflows.cs"));
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));
        var sharingSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Sharing.cs"));

        // DrawUnsavedChangesPopup must run in DrawBody root scope (outside child windows).
        var drawBodyMatch = Regex.Match(hudSrc, @"private\s+void\s+DrawBody\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(drawBodyMatch.Success);
        Assert.Contains("DrawUnsavedChangesPopup();", drawBodyMatch.Groups["body"].Value, StringComparison.Ordinal);

        // All navigation and async open sites must route through RequestCloseEditor / RequestOpenWorkflowInEditor.
        Assert.Contains("if (RequestCloseEditor())", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("RequestOpenWorkflowInEditor(targetWf, switchToWorkflowsSection: false);", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("RequestOpenWorkflowInEditor(imported, switchToWorkflowsSection: true, allowSameWorkflowReplace: true);", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("RequestOpenWorkflowInEditor(persisted, switchToWorkflowsSection: true);", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("RequestOpenWorkflowInEditor(selected, switchToWorkflowsSection: true);", panelsSrc, StringComparison.Ordinal);
        Assert.Contains("RequestOpenWorkflowInEditor(created, switchToWorkflowsSection: true);", sharingSrc, StringComparison.Ordinal);

        // RequestOpenWorkflowInEditor must support allowSameWorkflowReplace + PreferTargetSnapshot, guard solely on _editingOriginalId,
        // and latch _editingOriginalReplacedOnDisk when a dirty original workflow is overwritten on disk.
        var reqOpenMatch = Regex.Match(workflowsSrc, @"private\s+void\s+RequestOpenWorkflowInEditor\s*\((?<params>[^\)]*)\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(reqOpenMatch.Success);
        Assert.Contains("bool allowSameWorkflowReplace = false", reqOpenMatch.Groups["params"].Value, StringComparison.Ordinal);
        var reqOpenBody = reqOpenMatch.Groups["body"].Value;
        Assert.Contains("string.Equals(_editingOriginalId, target.Id, StringComparison.Ordinal)", reqOpenBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_editingWorkflow.Id", reqOpenBody, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedOnDisk = true;", reqOpenBody, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedAfterSaveSeq = _nextSaveSequence;", reqOpenBody, StringComparison.Ordinal);
        Assert.Contains("PreferTargetSnapshot: allowSameWorkflowReplace", reqOpenBody, StringComparison.Ordinal);

        // Monotonic _editorSessionId, non-resetting _nextEditVersion, and session-scoped _editingOriginalReplacedOnDisk
        // prevent stale in-flight saves or overwrite-import retries from corrupting editor state or deleting imported files.
        Assert.Contains("private long _editorSessionId;", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("private bool _editingOriginalReplacedOnDisk;", workflowsSrc, StringComparison.Ordinal);
        Assert.Contains("private long _editingOriginalReplacedAfterSaveSeq;", workflowsSrc, StringComparison.Ordinal);
        var openMatch = Regex.Match(workflowsSrc, @"private\s+void\s+OpenWorkflowInEditor\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var closeMatch = Regex.Match(workflowsSrc, @"private\s+void\s+CloseEditingWorkflow\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var saveMatch = Regex.Match(workflowsSrc, @"private\s+void\s+SaveEditingWorkflowAsync\s*\((?<params>[^\)]*)\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        var overviewMatch = Regex.Match(workflowsSrc, @"private\s+void\s+DrawEditorOverviewTab\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(openMatch.Success && closeMatch.Success && saveMatch.Success && overviewMatch.Success);
        Assert.Contains("_editorSessionId++;", openMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedOnDisk = false;", openMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedAfterSaveSeq = 0;", openMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("_nextEditVersion = 1;", openMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("_editorSessionId++;", closeMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedOnDisk = false;", closeMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedAfterSaveSeq = 0;", closeMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("!_editingOriginalReplacedOnDisk", overviewMatch.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("bool preserveOriginalFile = false", saveMatch.Groups["params"].Value, StringComparison.Ordinal);
        var saveBody = saveMatch.Groups["body"].Value;
        Assert.Contains("var saveSessionId = _editorSessionId;", saveBody, StringComparison.Ordinal);
        Assert.Contains("saveSessionId == _editorSessionId", saveBody, StringComparison.Ordinal);
        Assert.Contains("saveSeq > _lastAppliedSaveSequence", saveBody, StringComparison.Ordinal);
        Assert.DoesNotContain("string.Equals(_editingWorkflow.Id, draft.Id", saveBody, StringComparison.Ordinal);
        Assert.Contains("effectivePreserveOriginal = preserveOriginalFile || _editingOriginalReplacedOnDisk;", saveBody, StringComparison.Ordinal);
        Assert.Contains("if (effectivePreserveOriginal)", saveBody, StringComparison.Ordinal);
        Assert.Contains("persisted = _repository.CreateNew(draft);", saveBody, StringComparison.Ordinal);
        Assert.Contains("persisted = res.Workflow;", saveBody, StringComparison.Ordinal);
        Assert.Contains("persisted = _repository.Save(draft);", saveBody, StringComparison.Ordinal);
        Assert.Contains("if (saveSeq > _editingOriginalReplacedAfterSaveSeq)", saveBody, StringComparison.Ordinal);
        Assert.Contains("_editingOriginalReplacedOnDisk = false;", saveBody, StringComparison.Ordinal);
        var serializePersistedIdx = saveBody.IndexOf("savedJson = WorkflowJson.Serialize(persisted);", StringComparison.Ordinal);
        var onSuccessIdx = saveBody.IndexOf("onSuccessUi:", StringComparison.Ordinal);
        Assert.True(serializePersistedIdx >= 0 && onSuccessIdx > serializePersistedIdx,
            "SaveEditingWorkflowAsync must serialize the repository-persisted (stamped) WorkflowGraph before onSuccessUi.");
        var savedVersionIdx = saveBody.IndexOf("_editingSavedVersion = savingVersion;", StringComparison.Ordinal);
        var origJsonIdx = saveBody.IndexOf("_editingOriginalJson = savedJson;", StringComparison.Ordinal);
        var sameVersionGuardIdx = saveBody.IndexOf("if (_editingVersion == savingVersion)", StringComparison.Ordinal);
        Assert.True(savedVersionIdx >= 0 && origJsonIdx >= 0 && sameVersionGuardIdx > savedVersionIdx && sameVersionGuardIdx > origJsonIdx,
            "SaveEditingWorkflowAsync must update _editingSavedVersion and _editingOriginalJson before the _editingVersion == savingVersion guard.");

        // Unsaved popup uses cached health, displays Save-blocking issue (not Run-only error), and saves off-thread via SaveEditingWorkflowAsync.
        var unsavedMatch = Regex.Match(workflowsSrc, @"private\s+void\s+DrawUnsavedChangesPopup\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(unsavedMatch.Success);
        var unsavedBody = unsavedMatch.Groups["body"].Value;
        Assert.Contains("GetCachedEditorHealth(wf)", unsavedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowGraphEditor.EvaluateHealth(", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("health.SaveIssues.FirstOrDefault(static i => i.Severity == ValidationSeverity.Error)?.Message", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("var isSameIdReplace =", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("string.Equals(capturedNav.TargetWorkflow.Id, wf.Id, StringComparison.OrdinalIgnoreCase)", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("var isReplacingOriginalId = !isSameIdReplace", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("string.Equals(capturedNav.TargetWorkflow.Id, _editingOriginalId, StringComparison.OrdinalIgnoreCase)", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("SaveEditingWorkflowAsync(", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("onSavedUi:", unsavedBody, StringComparison.Ordinal);
        Assert.Contains("preserveOriginalFile: isReplacingOriginalId", unsavedBody, StringComparison.Ordinal);

        // Dismissible feedback banner with 6s monotonic auto-clear for non-error messages.
        Assert.Contains("TimeSpan.FromSeconds(6)", hudSrc, StringComparison.Ordinal);
        Assert.Contains("Stopwatch.GetTimestamp()", hudSrc, StringComparison.Ordinal);
        Assert.Contains("Stopwatch.GetElapsedTime(_uiFeedbackSetTimestamp)", hudSrc, StringComparison.Ordinal);
        Assert.Contains("dismissible: true", hudSrc, StringComparison.Ordinal);
        Assert.Contains("T(\"hud.dismiss\")", hudSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RunnerHudWindowPanels_ExposesLogLevelSettingSessionLogCopyAndLogDiagnostics()
    {
        var panelsSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.Panels.cs"));

        // Settings Diagnostics card: LogLevel combo + Copy Session Log Path button.
        var settingsMatch = Regex.Match(panelsSrc, @"private\s+void\s+DrawSettingsSection\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(settingsMatch.Success);
        var settingsBody = settingsMatch.Groups["body"].Value;
        Assert.Contains("settingsDiagnosticsCard", settingsBody, StringComparison.Ordinal);
        Assert.Contains("T(\"hud.diagnosticsCard\")", settingsBody, StringComparison.Ordinal);
        Assert.Contains("###setLogLevel", settingsBody, StringComparison.Ordinal);
        Assert.Contains("new PluginSettingsUpdate { LogLevel = opt }", settingsBody, StringComparison.Ordinal);
        Assert.Contains("snap.SessionLogPath", settingsBody, StringComparison.Ordinal);
        Assert.Contains("###setCopySessionLog", settingsBody, StringComparison.Ordinal);
        Assert.Contains("ImGui.SetClipboardText(snap.SessionLogPath)", settingsBody, StringComparison.Ordinal);

        // Logs Diagnostics: ALL/DEBUG/INFO/WARN/ERROR filter options, text search, and Copy Logs.
        Assert.Contains("[\"ALL\", \"DEBUG\", \"INFO\", \"WARN\", \"ERROR\"]", panelsSrc, StringComparison.Ordinal);
        var logsMatch = Regex.Match(panelsSrc, @"private\s+void\s+DrawLogsSection\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n    \}", RegexOptions.Singleline);
        Assert.True(logsMatch.Success);
        var logsBody = logsMatch.Groups["body"].Value;
        Assert.Contains("LogLevelFilterOptions", logsBody, StringComparison.Ordinal);
        Assert.Contains("###logSearch", logsBody, StringComparison.Ordinal);
        Assert.Contains("###copyLogsBtn", logsBody, StringComparison.Ordinal);
        Assert.Contains("FormatLogsForClipboard(", logsBody, StringComparison.Ordinal);
        Assert.Contains("ImGui.SetClipboardText(", logsBody, StringComparison.Ordinal);
    }
}
