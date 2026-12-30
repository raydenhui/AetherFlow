using System.Text.RegularExpressions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class WebUiContractTests
{
    [Fact]
    public void IndexHtml_ContainsAllRedesignedStudioViewsAndPanels()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));

        string[] requiredIds =
        [
            "view-dashboard",
            "view-editor",
            "dash-wf-list",
            "dash-stat-strip",
            "edge-layer",
            "edge-overlay-layer",
            "node-layer",
            "left-dock",
            "pane-nodes",
            "pane-vars",
            "pane-game",
            "console-drawer",
            "console-logs-pane",
            "console-val-pane",
            "console-history-pane",
            "edge-customizer",
            "inspector-drawer",
            "context-menu",
            "studio-backdrop",
            "settings-backdrop",
            "dialog-backdrop",
            "toast-stack",
            "nav-dash-nodes",
            "dash-pane-nodes",
            "nodes-search",
            "nodes-cat-pills",
            "nodes-group-list",
            "node-detail-backdrop",
            "node-detail-drawer",
            "expr-ref-backdrop",
            "expr-ref-group-pills",
            "gs-search",
            "btn-insp-help",
            "btn-palette-open-guide",
            "selection-marquee",
            "selection-bar",
            "sel-bar-count",
            "btn-sel-copy",
            "btn-sel-dup",
            "btn-sel-align",
            "sel-align-menu",
            "btn-sel-tidy",
            "btn-sel-disconnect",
            "selection-bar-ext-slot",
            "btn-sel-delete",
            "canvas-tool-tabs",
            "btn-tool-select",
            "btn-tool-pan",
            "btn-edge-bend",
            "quick-node-picker",
            "quick-picker-title",
            "quick-picker-search",
            "quick-picker-list",
            "quick-picker-footer",
            "act-backups",
            "btn-shortcuts",
            "dialog-secondary",
            "shortcuts-backdrop",
            "shortcuts-body",
            "btn-shortcuts-close",
            "annotation-layer",
            "btn-minimap",
            "btn-cmd-palette",
            "canvas-minimap",
            "minimap-svg",
            "cmd-palette-backdrop",
            "cmd-palette-input",
            "cmd-palette-list",
            "dash-btn-templates",
            "act-copy-share-code",
            "templates-backdrop",
            "tpl-cat-pills",
            "tpl-search",
            "tpl-grid",
            "import-preflight-backdrop",
            "imp-step-input",
            "imp-step-review",
            "imp-pf-file",
            "imp-pf-text",
            "imp-pf-inspect",
            "imp-pf-summary",
            "imp-pf-target-id",
            "imp-pf-overwrite",
            "imp-pf-confirm"
        ];

        foreach (var id in requiredIds)
        {
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);
        }

        // Local embedded SVG favicon prevents browser 404 /favicon.ico errors under strict CSP
        Assert.Contains("rel=\"icon\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/icon.png\"", html, StringComparison.Ordinal);
        Assert.Contains("src=\"/icon.png\"", html, StringComparison.Ordinal);
        Assert.True(File.Exists(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "icon.png")));
    }

    [Fact]
    public void StylesCss_DefinesDarkAndLightThemesWithoutExternalCdnUrls()
    {
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains(":root", css, StringComparison.Ordinal);
        Assert.Contains("[data-theme=\"light\"]", css, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"@import\s+(?:url\()?['""]?https?://", css);
        Assert.DoesNotMatch(@"url\(\s*['""]?https?://", css);
    }

    [Fact]
    public void GraphStoreJs_HasZeroDomOrBrowserGlobalReferences()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));

        Assert.DoesNotMatch(@"\bdocument\.", js);
        Assert.DoesNotMatch(@"\bwindow\.", js);
        Assert.DoesNotMatch(@"\blocalStorage\b", js);
        Assert.DoesNotMatch(@"\bHTMLElement\b", js);
    }

    [Theory]
    [InlineData("ws-client.js")]
    [InlineData("studio-helpers.js")]
    public void WsClientJs_AndStudioHelpersJs_HaveZeroDomOrBrowserGlobalReferences(string fileName)
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", fileName));

        Assert.DoesNotMatch(@"\bdocument\.", js);
        Assert.DoesNotMatch(@"\bwindow\.", js);
        Assert.DoesNotMatch(@"\blocalStorage\b", js);
        Assert.DoesNotMatch(@"\bsessionStorage\b", js);
        Assert.DoesNotMatch(@"\bHTMLElement\b", js);
    }

    [Fact]
    public void NodeCatalogJs_HasZeroDomReferencesAndSyncsWithBuiltInRegistryAndExpressions()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js"));

        Assert.DoesNotMatch(@"\bdocument\.", js);
        Assert.DoesNotMatch(@"\bwindow\.", js);
        Assert.DoesNotMatch(@"\blocalStorage\b", js);
        Assert.DoesNotMatch(@"\bHTMLElement\b", js);

        var registry = new BuiltInNodeRegistry();
        foreach (var def in registry.GetDefinitions())
        {
            Assert.Contains($"'{def.TypeId}'", js, StringComparison.Ordinal);
        }

        foreach (var fn in ExpressionEvaluator.BuiltInFunctionNames)
        {
            Assert.Contains($"name: '{fn}'", js, StringComparison.Ordinal);
        }

        foreach (var sym in ExpressionCatalog.BuiltInSymbols)
        {
            Assert.Contains($"id: '{sym.Id}'", js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AppJs_WiresAllCriticalBridgeRpcMethodsAndPushEvents()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));

        string[] requiredRpcs =
        [
            "registry.getNodeSchemas",
            "expression.getCatalog",
            "workflow.list",
            "workflow.get",
            "workflow.save",
            "workflow.rename",
            "workflow.duplicate",
            "workflow.delete",
            "workflow.import",
            "workflow.export",
            "workflow.exportShareCode",
            "workflow.preflightImport",
            "template.list",
            "template.instantiate",
            "workflow.validate",
            "workflow.extractSubWorkflow",
            "workflow.listBackups",
            "workflow.restoreBackup",
            "run.start",
            "run.pause",
            "run.resume",
            "run.step",
            "run.stop",
            "run.logs",
            "history.list",
            "run.testNode",
            "logs.clear",
            "debug.setBreakpoints",
            "capture.targetNpc",
            "capture.openAddons",
            "capture.openMenu",
            "capture.openLeves",
            "capture.inventoryItems",
            "game.status",
            "game.searchItems",
            "game.setWatchedItems",
            "game.watchWorkflow",
            "expression.eval",
            "settings.get",
            "settings.update",
            "settings.reset",
            "extensions.list",
            "extensions.reloadPacks",
            "i18n.getBundle"
        ];

        foreach (var method in requiredRpcs)
        {
            Assert.Contains($"'{method}'", js, StringComparison.Ordinal);
        }

        string[] requiredPushEvents =
        [
            "run.state",
            "run.log",
            "game.status",
            "registry.changed",
            "expression.catalogChanged",
            "workflow.changed",
            "extensions.changed",
            "settings.changed"
        ];

        foreach (var evt in requiredPushEvents)
        {
            Assert.Contains($"'{evt}'", js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsMarqueeSelectionPanModesAndBulkActions()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        foreach (var symbol in new[]
        {
            "export function computeMarqueeRect(",
            "export function hitTestMarquee(",
            "export function computeSelectionBounds(",
            "export function computeTidySelectionLayout(",
            "moveNodes(",
            "deleteNodes(",
            "disconnectNodes(",
            "alignNodes(",
            "canvasWheelMode"
        })
        {
            Assert.Contains(symbol, storeJs, StringComparison.Ordinal);
        }

        foreach (var token in new[]
        {
            "selectedNodeIds",
            "setPointerCapture(",
            "spacePanHeld",
            "canvasWheelMode",
            "auxclick",
            "pointerdown",
            "pointercancel",
            "renderSelectionBar("
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"\b(?:window\.)?(?:prompt|confirm)\s*\(", appJs);

        foreach (var selector in new[]
        {
            ".selection-marquee",
            ".selection-bar",
            ".stage-container.is-hand-mode",
            ".edge-group.is-in-selection"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsInlineValidationBadgesAndLiveLoopProgress()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("export function indexValidationIssuesByNode(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function formatLoopProgress(", storeJs, StringComparison.Ordinal);

        Assert.Contains("patchCanvasValidationBadges(", appJs, StringComparison.Ordinal);
        Assert.Contains("indexValidationIssuesByNode(", appJs, StringComparison.Ordinal);
        Assert.Contains("formatLoopProgress(", appJs, StringComparison.Ordinal);
        Assert.Contains("node-val-badge", appJs, StringComparison.Ordinal);
        Assert.Contains("node-loop-badge", appJs, StringComparison.Ordinal);
        Assert.Contains("node-loop-progress", appJs, StringComparison.Ordinal);

        Assert.Contains(".node-val-badge.is-error", css, StringComparison.Ordinal);
        Assert.Contains(".node-val-badge.is-warn", css, StringComparison.Ordinal);
        Assert.Contains(".node-loop-badge", css, StringComparison.Ordinal);
        Assert.Contains(".node-loop-progress", css, StringComparison.Ordinal);
    }

    [Fact]
    public void WebStudio_SupportsInlineWireInsertPillAndQuickNodePicker()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var catalogJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        foreach (var symbol in new[]
        {
            "export function getInlineInsertPorts(",
            "export function isInlineInsertableSchema(",
            "export function computeInsertNodePlacement("
        })
        {
            Assert.Contains(symbol, storeJs, StringComparison.Ordinal);
        }

        Assert.Contains("inlineInsertOnly", catalogJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "edge-action-pill",
            "edge-pill-bridge",
            "edge-insert-g",
            "openQuickNodePicker(",
            "openWireInsertPicker(",
            "pendingEdgeHitDrag",
            "toggleEdgeBendEdit(",
            "insertSchemaOnEdgeWithNudge("
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        foreach (var selector in new[]
        {
            ".edge-action-pill",
            ".edge-pill-bridge",
            ".edge-insert-g",
            ".edge-bend-diamond",
            ".quick-picker",
            ".quick-picker-row.is-active"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsPortContextMenuAndTargetPicker()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        foreach (var symbol in new[]
        {
            "export function canReachNode(",
            "export function getConnectableTargets(",
            "export function computeConnectedNodePosition(",
            "addAndConnectNode(",
            "disconnectPort("
        })
        {
            Assert.Contains(symbol, storeJs, StringComparison.Ordinal);
        }

        foreach (var token in new[]
        {
            "openPortContextMenu(",
            "openPortConnectTargetPicker(",
            "openPortAddNodePicker(",
            "is-ctx-target",
            "Loop back"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        foreach (var selector in new[]
        {
            ".port-dot::before",
            ".port-dot.is-ctx-target",
            ".quick-picker-footer",
            ".quick-picker-badge.is-loop"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsUnsavedGuardrailsShortcutsSheetAndBackups()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("export const KEYBOARD_SHORTCUTS", storeJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "beforeunload",
            "openUnsavedChangesModal(",
            "openShortcutsModal(",
            "toggleShortcutsModal(",
            "openVersionBackupsModal(",
            "workflow.listBackups",
            "workflow.restoreBackup"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"\b(?:window\.)?(?:prompt|confirm)\s*\(", appJs);

        foreach (var selector in new[]
        {
            ".shortcuts-modal",
            ".shortcut-kbd",
            ".backup-list",
            ".backup-row"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsWayfindingPaletteAnnotationsAndMinimap()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        foreach (var symbol in new[]
        {
            "export const ANNOTATION_COLORS",
            "export function getNodesInsideFrame(",
            "export function buildCommandPaletteItems(",
            "export function computeMinimapLayout(",
            "export function minimapPointToPan(",
            "addAnnotation(",
            "moveAnnotationWithNodes("
        })
        {
            Assert.Contains(symbol, storeJs, StringComparison.Ordinal);
        }

        foreach (var token in new[]
        {
            "renderAnnotations(",
            "renderMinimap(",
            "toggleMinimap(",
            "openCommandPalette(",
            "executeCommandPaletteItem(",
            "panFromMinimapClientPoint("
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"\b(?:window\.)?(?:prompt|confirm)\s*\(", appJs);

        foreach (var selector in new[]
        {
            ".annotation-layer",
            ".annotation-card",
            ".cmd-palette-modal",
            ".canvas-minimap",
            ".minimap-viewport"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebEditorDoc_ExistsAndDocumentsPhilosophyAndArchitecture()
    {
        var docPath = RepoPaths.PathFromRoot("docs", "web-editor.md");
        Assert.True(File.Exists(docPath), "Missing docs/web-editor.md");
        var md = File.ReadAllText(docPath);

        Assert.Contains("Design Philosophy", md, StringComparison.Ordinal);
        Assert.Contains("Website Architecture", md, StringComparison.Ordinal);
        Assert.Contains("graph-store.js", md, StringComparison.Ordinal);
        Assert.Contains("LocalWebBridge", md, StringComparison.Ordinal);
        Assert.Contains("computeTidyLayout", md, StringComparison.Ordinal);
        Assert.Contains("selection-bar", md, StringComparison.Ordinal);
        Assert.Contains("canvasWheelMode", md, StringComparison.Ordinal);
        Assert.Contains("quick-node-picker", md, StringComparison.Ordinal);
        Assert.Contains("computeInsertNodePlacement", md, StringComparison.Ordinal);
        Assert.Contains("getConnectableTargets", md, StringComparison.Ordinal);
        Assert.Contains("addAndConnectNode", md, StringComparison.Ordinal);
        Assert.Contains("KEYBOARD_SHORTCUTS", md, StringComparison.Ordinal);
        Assert.Contains("workflow.restoreBackup", md, StringComparison.Ordinal);
        Assert.Contains("buildCommandPaletteItems", md, StringComparison.Ordinal);
        Assert.Contains("computeMinimapLayout", md, StringComparison.Ordinal);
        Assert.Contains("isShareCode", md, StringComparison.Ordinal);
        Assert.Contains("filterTemplates", md, StringComparison.Ordinal);
        Assert.Contains("workflow.preflightImport", md, StringComparison.Ordinal);
        Assert.Contains("template.instantiate", md, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_RenderGameStatePanel_PatchesDomInPlaceWithoutWipingOnLiveTicks()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var match = Regex.Match(js, @"function\s+renderGameStatePanel\s*\(\s*\)\s*\{[\s\S]*?\n\}");
        Assert.True(match.Success, "renderGameStatePanel() not found in app.js");

        var body = match.Value;
        Assert.DoesNotMatch(@"list\.innerHTML\s*=\s*['""]\s*['""]", body);
        Assert.Contains("ensureGameStateDom(list)", body, StringComparison.Ordinal);
        Assert.Contains("reconcileChipList(", body, StringComparison.Ordinal);
        Assert.Contains("reconcileWatchedInventory(", body, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_WorkflowDeleteRequiresHoldingCtrl()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        Assert.Contains("function requestDeleteWorkflow(", js, StringComparison.Ordinal);
        Assert.Contains("!ev.ctrlKey", js, StringComparison.Ordinal);
        Assert.Contains("requireCtrl: true", js, StringComparison.Ordinal);
        Assert.Contains("state.dialogRequireCtrl && !state.ctrlHeld", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ExposesCompletionConditionFormAndLowSettleHint()
    {
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        Assert.Contains("function buildCompletionForm(", js, StringComparison.Ordinal);
        Assert.Contains("supportsCompletionCondition", js, StringComparison.Ordinal);
        Assert.Contains("getLowSettleHint(", js, StringComparison.Ordinal);
        Assert.Contains("Wait for Completion", js, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutionsPage_WiresSidebarRetentionControlsAndHistoryRpcs()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var js = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));

        Assert.Contains("id=\"nav-dash-executions\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"nav-exec-count\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"dash-pane-executions\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"exec-stat-strip\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"exec-retention-pill\"", html, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "history.list",
            "history.get",
            "history.delete",
            "history.clear",
            "history.export",
            "history.changed",
            "set-max-history",
            "set-persist-history",
            "renderExecutionsView"
        })
        {
            Assert.Contains(token, js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_ExposesExtraSafetyFailsafesWatchdogAndMiniHudSettings()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));

        foreach (var token in new[]
        {
            "export function normalizeStuckWatchdogThreshold(",
            "pauseOnCutscene",
            "pauseOnDutyPop",
            "pauseOnTell",
            "pauseOnGmChat",
            "stuckWatchdogThreshold",
            "showMiniHudWhenRunning"
        })
        {
            Assert.Contains(token, storeJs, StringComparison.Ordinal);
        }

        foreach (var id in new[]
        {
            "set-cutscene",
            "set-dutypop",
            "set-tell",
            "set-gmchat",
            "set-watchdog",
            "set-minihud"
        })
        {
            Assert.Contains($"id=\"{id}\"", appJs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_ExposesNodeMuteRunFromHereAndDryRunControls()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("id=\"btn-dry-run\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"run-dry-pill\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"btn-sel-mute\"", html, StringComparison.Ordinal);

        Assert.Contains("setNodesDisabled(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function computeToggleMuteTarget(", storeJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "toggleMuteSelectedNodes(",
            "startFromNodeId",
            "seededNodeOutputs",
            "dryRun",
            "Run From Here",
            "Dry Run From Here",
            "Disable (Bypass)"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.Contains(".node-card.is-muted", css, StringComparison.Ordinal);
        Assert.Contains(".dry-run-pill", css, StringComparison.Ordinal);
    }

    [Fact]
    public void TriggersUi_WiresGlobalArmingModalAndRpcs()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));

        foreach (var id in new[] { "dash-triggers-armed", "btn-triggers-armed", "btn-open-triggers", "triggers-backdrop", "trig-wf-enabled" })
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);

        foreach (var token in new[] { "triggers.status", "triggers.setArmed", "triggers.setWorkflowEnabled", "triggers.state", "triggers.fired", "set-disarm-triggers" })
            Assert.Contains(token, appJs, StringComparison.Ordinal);

        foreach (var token in new[] { "normalizeTrigger", "validateTriggerHotkey", "setTriggersEnabled", "addTrigger", "disarmTriggersOnEmergencyStop" })
            Assert.Contains(token, storeJs, StringComparison.Ordinal);
    }

    [Fact]
    public void WebStudio_SupportsTemplatesGalleryShareCodesAndImportPreflight()
    {
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("export function isShareCode(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function isBundleShareCode(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function filterTemplates(", storeJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "openTemplatesModal",
            "renderTemplatesGallery",
            "copyWorkflowShareCode",
            "copyWorkflowBundleCode",
            "renderImportPreflightReview",
            "Copy Share Code (AF1)",
            "Copy Bundle (AF1B)",
            "workflow.exportShareCode",
            "workflow.preflightImport",
            "template.list",
            "template.instantiate",
            "act-share",
            "act-copy-bundle-code"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"\b(?:window\.)?(?:prompt|confirm)\s*\(", appJs);

        foreach (var selector in new[]
        {
            ".templates-dialog",
            ".tpl-grid",
            ".tpl-card",
            ".preflight-dialog",
            ".preflight-chip",
            ".bundle-res-row"
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExtensionsUi_WiresSettingsTabReloadAndPureHelpers()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        Assert.Contains("data-settings-tab=\"extensions\"", html, StringComparison.Ordinal);

        Assert.Contains("export function normalizeExtensionListPayload(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function normalizeSamplePacksPayload(", storeJs, StringComparison.Ordinal);
        Assert.Contains("export function summarizeExtensions(", storeJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "extensions.list",
            "extensions.reloadPacks",
            "extensions.listSamplePacks",
            "extensions.installSamplePack",
            "extensions.importPack",
            "extensions.changed",
            "reloadExtensionPacks",
            "installSamplePack",
            "openImportPackDialog",
            "btn-reload-packs",
            "btn-copy-packsdir",
            "btn-import-pack",
            "normalizeExtensionListPayload",
            "normalizeSamplePacksPayload",
            "summarizeExtensions"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        foreach (var selector in new[] { ".ext-summary-strip", ".ext-card", ".ext-sample-grid", ".ext-sample-card", ".ext-status-pill.is-active", ".ext-status-pill.is-missing", ".ext-status-pill.is-faulted" })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SubWorkflowContractsUi_WiresPickerContractPanelAndGuardedDelete()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));

        Assert.Contains("id=\"subwf-breadcrumb\"", html, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "workflow.getContract",
            "workflow.references",
            "workflowPicker",
            "wf-picker-search",
            "wf-contract-mode-btn",
            "filterWorkflowPickerCandidates",
            "classifyContractBinding",
            "formatContractBinding",
            "openForceDeleteBlockedDialog",
            "updateReferences",
            "d-vdir",
            "d-vreq"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        foreach (var token in new[]
        {
            "VALID_VAR_DIRECTIONS",
            "parseBindingsText",
            "serializeBindingsText",
            "filterWorkflowPickerCandidates",
            "classifyContractBinding",
            "formatContractBinding"
        })
        {
            Assert.Contains(token, storeJs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WebStudio_SupportsLocalizationAndLocaleSafeMenuPicker()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));

        Assert.Contains("data-i18n=", html, StringComparison.Ordinal);
        Assert.Contains("data-i18n-placeholder=", html, StringComparison.Ordinal);
        Assert.Contains("data-i18n-title=", html, StringComparison.Ordinal);

        foreach (var symbol in new[] { "export function formatI18n(", "export function formatNodeLabel(", "export function normalizeLanguageSetting(", "export function upsertLocalePattern(" })
            Assert.Contains(symbol, storeJs, StringComparison.Ordinal);

        foreach (var token in new[] { "applyI18nDom(", "refreshI18nBundle(", "i18n.getBundle", "set-language", "upsertLocalePattern(", "tNode(" })
            Assert.Contains(token, appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void SubWorkflowNestedDebuggingUi_WiresStepModesCallStackBarAndScopedBreakpoints()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));

        foreach (var id in new[] { "btn-step-into", "btn-step-out", "debug-callstack-bar" })
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "run.stepInto",
            "run.stepOut",
            "renderDebugCallStackBar",
            "resolveDebugFrameState",
            "hasScopedBreakpoint",
            "toggleScopedBreakpoint",
            "exec-trace-wf-pill"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        foreach (var token in new[]
        {
            "export function formatScopedBreakpoint(",
            "export function hasScopedBreakpoint(",
            "export function toggleScopedBreakpoint(",
            "export function resolveDebugFrameState("
        })
        {
            Assert.Contains(token, storeJs, StringComparison.Ordinal);
        }

        Assert.Contains(".debug-callstack-bar", css, StringComparison.Ordinal);
        Assert.Contains(".exec-trace-row.is-nested", css, StringComparison.Ordinal);
    }

    [Fact]
    public void SubWorkflowExtractionUi_WiresSelectionBarModalAndSingleStepUndo()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));
        var storeJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "graph-store.js"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));
        var md = File.ReadAllText(RepoPaths.PathFromRoot("docs", "web-editor.md"));

        foreach (var id in new[]
        {
            "btn-sel-extract",
            "extract-subwf-backdrop",
            "ext-sub-name",
            "ext-sub-id",
            "ext-sub-preview",
            "ext-sub-confirm"
        })
        {
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);
        }

        Assert.Contains("export function canOfferExtractSubWorkflow(", storeJs, StringComparison.Ordinal);
        Assert.Contains("replaceWorkflowGraph(", storeJs, StringComparison.Ordinal);

        foreach (var token in new[]
        {
            "workflow.extractSubWorkflow",
            "openExtractSubWorkflowModal(",
            "canOfferExtractSubWorkflow(",
            "store.replaceWorkflowGraph(",
            "Extract Sub-workflow"
        })
        {
            Assert.Contains(token, appJs, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"\b(?:window\.)?(?:prompt|confirm)\s*\(", appJs);
        Assert.Contains(".extract-subwf-dialog", css, StringComparison.Ordinal);
        Assert.Contains("workflow.extractSubWorkflow", md, StringComparison.Ordinal);
        Assert.Contains("replaceWorkflowGraph", md, StringComparison.Ordinal);
    }

    [Fact]
    public void WebStudio_A11yConsoleAndOverlayGuards_MatchContracts()
    {
        var html = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "index.html"));
        var css = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "styles.css"));
        var appJs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "app.js"));

        // Every aria-modal="true" dialog must have aria-labelledby or aria-label.
        var modalMatches = Regex.Matches(html, @"<div\b[^>]*aria-modal=""true""[^>]*>", RegexOptions.Singleline);
        Assert.True(modalMatches.Count >= 12, $"Expected at least 12 aria-modal dialogs, found {modalMatches.Count}.");
        foreach (Match match in modalMatches)
        {
            var tag = match.Value;
            Assert.True(
                tag.Contains("aria-labelledby=", StringComparison.Ordinal) || tag.Contains("aria-label=", StringComparison.Ordinal),
                $"Modal dialog missing aria-labelledby or aria-label: {tag}");
        }

        // Every static button inside a role="tablist" container must carry role="tab" and aria-selected.
        var tablistMatches = Regex.Matches(html, @"<div\b[^>]*role=""tablist""[^>]*>(.*?)</div>", RegexOptions.Singleline);
        Assert.True(tablistMatches.Count >= 7, $"Expected at least 7 tablists, found {tablistMatches.Count}.");
        foreach (Match match in tablistMatches)
        {
            var inner = match.Groups[1].Value;
            var buttons = Regex.Matches(inner, @"<button\b[^>]*>", RegexOptions.Singleline);
            foreach (Match btn in buttons)
            {
                Assert.Contains("role=\"tab\"", btn.Value, StringComparison.Ordinal);
                Assert.Contains("aria-selected=", btn.Value, StringComparison.Ordinal);
            }
        }

        // Dynamic tablists populated in app.js must also assign tab role / aria-selected.
        Assert.Contains("pill.role = 'tab'", appJs, StringComparison.Ordinal);
        Assert.Contains("btn.setAttribute('role', 'tab')", appJs, StringComparison.Ordinal);
        Assert.Contains("setAttribute('aria-selected'", appJs, StringComparison.Ordinal);

        // Global keyboard focus ring must exist.
        Assert.Contains("button:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains("[role=\"tab\"]:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains("textarea:focus-visible", css, StringComparison.Ordinal);

        // Console logs toolbar controls must exist.
        foreach (var id in new[] { "console-logs-toolbar", "console-logs-list", "console-log-search", "btn-copy-logs" })
        {
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);
        }

        // STAGE_OVERLAY_SELECTOR must guard .debug-callstack-bar events.
        var overlayMatch = Regex.Match(appJs, @"const STAGE_OVERLAY_SELECTOR = '([^']+)';");
        Assert.True(overlayMatch.Success, "STAGE_OVERLAY_SELECTOR not found in app.js.");
        Assert.Contains(".debug-callstack-bar", overlayMatch.Groups[1].Value, StringComparison.Ordinal);
    }
}
