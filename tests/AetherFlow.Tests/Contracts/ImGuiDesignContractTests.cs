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
                // Remove background task lambda bodies (`RunBackgroundIo(() => { ... })`) before asserting.
                var body = Regex.Replace(m.Groups["body"].Value, @"RunBackgroundIo\([\s\S]*?\);", string.Empty);

                Assert.DoesNotContain("_repository.ListAll", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.ListWithDiagnostics", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Get(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Save(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Delete(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("_repository.Rename(", body, StringComparison.Ordinal);
                Assert.DoesNotContain("File.Read", body, StringComparison.Ordinal);
                Assert.DoesNotContain("File.Write", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Directory.", body, StringComparison.Ordinal);
            }
        }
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
    }
}
