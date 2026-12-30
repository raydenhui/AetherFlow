using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using AetherFlow.Core.Abstractions;

namespace AetherFlow.Tests;

public sealed class ConfigurationParityContractTests
{
    private static readonly HashSet<string> ConfigOnlyProperties = new(StringComparer.Ordinal)
    {
        "Version",
        "SelectedWorkflowId"
    };

    private static readonly HashSet<string> SnapshotOnlyProperties = new(StringComparer.Ordinal)
    {
        "EmergencyStopHotkey",
        "SessionLogPath"
    };

    private static readonly Dictionary<string, string> ConfigToSnapshotRenames = new(StringComparer.Ordinal)
    {
        ["StudioTheme"] = "Theme"
    };

    [Fact]
    public void Configuration_PluginSettingsSnapshot_And_Update_HaveExactPropertyParity()
    {
        var configSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Configuration.cs"));
        var configProps = ParseConfigurationProperties(configSrc).Keys.ToHashSet(StringComparer.Ordinal);

        var snapshotProps = typeof(PluginSettingsSnapshot)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var updateProps = typeof(PluginSettingsUpdate)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        // Verify documented exception sets exist on their expected side and are absent from the opposite side.
        foreach (var prop in ConfigOnlyProperties)
        {
            Assert.Contains(prop, configProps);
            Assert.DoesNotContain(prop, snapshotProps);
            Assert.DoesNotContain(prop, updateProps);
        }

        foreach (var prop in SnapshotOnlyProperties)
        {
            Assert.Contains(prop, snapshotProps);
            Assert.DoesNotContain(prop, configProps);
            Assert.DoesNotContain(prop, updateProps);
        }

        foreach (var (cfgName, snapName) in ConfigToSnapshotRenames)
        {
            Assert.Contains(cfgName, configProps);
            Assert.Contains(snapName, snapshotProps);
            Assert.Contains(snapName, updateProps);
        }

        var mappedConfigShared = configProps
            .Where(static p => !ConfigOnlyProperties.Contains(p))
            .Select(static p => ConfigToSnapshotRenames.GetValueOrDefault(p, p))
            .ToHashSet(StringComparer.Ordinal);

        var snapshotShared = snapshotProps
            .Where(static p => !SnapshotOnlyProperties.Contains(p))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(snapshotShared, mappedConfigShared);
        Assert.Equal(snapshotShared, updateProps);
    }

    [Fact]
    public void Configuration_Defaults_MatchPluginSettingsSnapshotDefault()
    {
        var configSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Configuration.cs"));
        var configProps = ParseConfigurationProperties(configSrc);
        var configConsts = ParseConfigurationIntConstants(configSrc);
        var snapshotDefault = PluginSettingsSnapshot.Default;

        foreach (var (cfgName, initializer) in configProps)
        {
            if (ConfigOnlyProperties.Contains(cfgName))
                continue;

            var snapName = ConfigToSnapshotRenames.GetValueOrDefault(cfgName, cfgName);
            var snapProp = typeof(PluginSettingsSnapshot).GetProperty(snapName, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(snapProp);

            var expected = snapProp!.GetValue(snapshotDefault);
            Assert.False(string.IsNullOrWhiteSpace(initializer), $"Configuration.{cfgName} must declare an explicit default matching PluginSettingsSnapshot.Default.{snapName}.");

            var parsed = ParseDefaultLiteral(initializer!, snapProp.PropertyType, configConsts);
            if (expected is IReadOnlyList<uint> expectedList)
            {
                var actualList = Assert.IsAssignableFrom<IReadOnlyList<uint>>(parsed);
                Assert.Equal(expectedList, actualList);
            }
            else
            {
                Assert.Equal(expected, parsed);
            }
        }
    }

    [Fact]
    public void PluginSettingsBridge_MapsEveryPropertyInCloneCaptureAndApply()
    {
        var configSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Configuration.cs"));
        var bridgeSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "PluginSettingsBridge.cs"));
        var configProps = ParseConfigurationProperties(configSrc).Keys.ToList();
        var snapshotProps = typeof(PluginSettingsSnapshot)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .ToList();

        var cloneMatch = Regex.Match(
            bridgeSrc,
            @"private\s+Configuration\s+CloneConfigLocked\s*\(\s*\)\s*=>\s*new\(\)\s*\{(?<body>[\s\S]*?)\n    \};",
            RegexOptions.Singleline);
        Assert.True(cloneMatch.Success, "Expected CloneConfigLocked() in PluginSettingsBridge.cs");
        var cloneBody = cloneMatch.Groups["body"].Value;

        var captureMatch = Regex.Match(
            bridgeSrc,
            @"private\s+PluginSettingsSnapshot\s+CaptureLocked\s*\(\s*\)\s*=>\s*PluginSettingsSnapshot\.Normalize\(new\s+PluginSettingsSnapshot\s*\{(?<body>[\s\S]*?)\n    \}\);",
            RegexOptions.Singleline);
        Assert.True(captureMatch.Success, "Expected CaptureLocked() in PluginSettingsBridge.cs");
        var captureBody = captureMatch.Groups["body"].Value;

        var applyMatch = Regex.Match(
            bridgeSrc,
            @"private\s+void\s+ApplyLocked\s*\(\s*PluginSettingsSnapshot\s+snap\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(applyMatch.Success, "Expected ApplyLocked(PluginSettingsSnapshot) in PluginSettingsBridge.cs");
        var applyBody = applyMatch.Groups["body"].Value;

        foreach (var cfgProp in configProps)
            Assert.Contains($"{cfgProp} =", cloneBody, StringComparison.Ordinal);

        foreach (var snapProp in snapshotProps)
            Assert.Contains($"{snapProp} =", captureBody, StringComparison.Ordinal);

        foreach (var cfgProp in configProps)
        {
            if (ConfigOnlyProperties.Contains(cfgProp))
                continue;

            var snapProp = ConfigToSnapshotRenames.GetValueOrDefault(cfgProp, cfgProp);
            Assert.Contains($"{snapProp} = _config.{cfgProp}", captureBody, StringComparison.Ordinal);
            Assert.Matches(
                new Regex($@"_config\.{Regex.Escape(cfgProp)}\s*=\s*(?:\[\.\.\s*)?snap\.{Regex.Escape(snapProp)}\b"),
                applyBody);
        }
    }

    [Fact]
    public void ConfigurationMigration_DelegatesAllClampingToPluginSettingsSnapshotNormalize()
    {
        var configSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Configuration.cs"));
        var migrationSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "ConfigurationMigration.cs"));
        var configProps = ParseConfigurationProperties(configSrc).Keys.ToList();

        Assert.Contains("PluginSettingsSnapshot.Normalize(", migrationSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("Math.Clamp", migrationSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalizationCatalog.NormalizeSetting", migrationSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowItemExtractor.NormalizeItemIds", migrationSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("NormalizeStuckWatchdogThreshold", migrationSrc, StringComparison.Ordinal);

        var normalizeArgMatch = Regex.Match(
            migrationSrc,
            @"PluginSettingsSnapshot\.Normalize\(new\s+PluginSettingsSnapshot\s*\{(?<body>[\s\S]*?)\n        \}\);",
            RegexOptions.Singleline);
        Assert.True(normalizeArgMatch.Success, "Expected PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { ... }) in ConfigurationMigration.cs");
        var normalizeBody = normalizeArgMatch.Groups["body"].Value;

        var applyMatch = Regex.Match(
            migrationSrc,
            @"private\s+static\s+bool\s+ApplyNormalized\s*\(\s*Configuration\s+config\s*,\s*PluginSettingsSnapshot\s+normalized\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(applyMatch.Success, "Expected ApplyNormalized(Configuration, PluginSettingsSnapshot) in ConfigurationMigration.cs");
        var applyBody = applyMatch.Groups["body"].Value;

        foreach (var cfgProp in configProps)
        {
            if (ConfigOnlyProperties.Contains(cfgProp))
                continue;

            var snapProp = ConfigToSnapshotRenames.GetValueOrDefault(cfgProp, cfgProp);
            Assert.Contains($"{snapProp} = config.{cfgProp}", normalizeBody, StringComparison.Ordinal);

            var escapedCfg = Regex.Escape(cfgProp);
            var escapedSnap = Regex.Escape(snapProp);
            var pairedApplyRegex = new Regex(
                $@"(?:SetIfChanged\(\s*config\.{escapedCfg}\s*,\s*normalized\.{escapedSnap}\s*,\s*[A-Za-z_][A-Za-z0-9_]*\s*=>\s*config\.{escapedCfg}\s*=\s*[A-Za-z_][A-Za-z0-9_]*\s*\)|config\.{escapedCfg}\s*=\s*(?:\[\.\.\s*)?normalized\.{escapedSnap}\b)",
                RegexOptions.CultureInvariant);
            Assert.Matches(pairedApplyRegex, applyBody);
        }
    }

    [Fact]
    public void PluginExtraction_DelegatesFrameGuardAndItemCatalogSearchToCore()
    {
        var pluginFrameGuardSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Diagnostics", "FrameGuard.cs"));
        Assert.Contains("AetherFlow.Core.Diagnostics.FrameGuard", pluginFrameGuardSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("Stopwatch.GetTimestamp", pluginFrameGuardSrc, StringComparison.Ordinal);

        var itemCacheSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "ItemMetadataCache.cs"));
        Assert.Contains("ItemCatalogSearch.SearchArray(", itemCacheSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("private IReadOnlyList<ItemSearchEntry> SearchArray(", itemCacheSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("IsAllAsciiDigits(", itemCacheSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("record struct LeveMetadata(", itemCacheSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void ECommonsGameGateway_GuardsZeroIdLeveAcceptAndIsolatesUnsafeAddonAdapters()
    {
        var guildLeveReaderPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "GuildLeveReader.cs");
        var npcTradeHandoverPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "NpcTradeHandover.cs");
        Assert.True(File.Exists(guildLeveReaderPath), $"Missing {guildLeveReaderPath}");
        Assert.True(File.Exists(npcTradeHandoverPath), $"Missing {npcTradeHandoverPath}");

        var gatewaySrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "ECommonsGameGateway.cs"));

        // Zero-ID guard must precede Callback.Fire(gl, true, 3, (int)targetId).
        var guardMatch = Regex.Match(
            gatewaySrc,
            @"if\s*\(\s*targetId\s*==\s*0\s*\)\s*return\s+false;\s*ECommons\.Automation\.Callback\.Fire\(gl,\s*true,\s*3,\s*\(int\)targetId\);",
            RegexOptions.Singleline);
        Assert.True(guardMatch.Success, "ExecuteLeveActionOnMainThread must return false when targetId == 0 before Callback.Fire(gl, true, 3, targetId).");

        // All leveId == 0 accepts (both title-filtered and first-open-entry) must route off-thread via GuildLeveEntryResolver.
        var leveActionMatch = Regex.Match(
            gatewaySrc,
            @"public\s+Task<bool>\s+LeveActionAsync\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(leveActionMatch.Success, "Expected LeveActionAsync in ECommonsGameGateway.cs");
        var leveActionBody = leveActionMatch.Groups["body"].Value;
        Assert.Contains("if (normalizedMode == \"accept\" && leveId == 0)", leveActionBody, StringComparison.Ordinal);
        Assert.Contains("GatewayAsyncHelper.AcceptLeveAsync(this, titleContains, ct)", leveActionBody, StringComparison.Ordinal);

        var executeLeveMatch = Regex.Match(
            gatewaySrc,
            @"private\s+bool\s+ExecuteLeveActionOnMainThread\s*\([^\)]*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(executeLeveMatch.Success, "Expected ExecuteLeveActionOnMainThread in ECommonsGameGateway.cs");
        Assert.DoesNotContain("GuildLeveReader.ReadOpenEntries(", executeLeveMatch.Groups["body"].Value, StringComparison.Ordinal);

        Assert.Contains("GuildLeveEntryResolver.TrySelectAcceptLeveId(", gatewaySrc, StringComparison.Ordinal);

        // Unsafe GuildLeve tree-list and AgentNpcTrade adapters live in dedicated focused files.
        Assert.Contains("GuildLeveReader.ReadOpenEntries(", gatewaySrc, StringComparison.Ordinal);
        Assert.Contains("GuildLeveReader.ReadAcceptedLeveIds(", gatewaySrc, StringComparison.Ordinal);
        Assert.Contains("GuildLeveEntryResolver.ResolveEntries(", gatewaySrc, StringComparison.Ordinal);
        Assert.Contains("NpcTradeHandover.TrySubmitReady(", gatewaySrc, StringComparison.Ordinal);
        Assert.Contains("NpcTradeHandover.FillAndTryHandOver(", gatewaySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("AtkComponentTreeList228", gatewaySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentNpcTrade.Instance", gatewaySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentNpcTrade*", gatewaySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("UIState.Instance", gatewaySrc, StringComparison.Ordinal);

        var guildLeveReaderSrc = File.ReadAllText(guildLeveReaderPath);
        Assert.Contains("AtkComponentTreeList228", guildLeveReaderSrc, StringComparison.Ordinal);

        var npcTradeSrc = File.ReadAllText(npcTradeHandoverPath);
        Assert.Contains("AgentNpcTrade", npcTradeSrc, StringComparison.Ordinal);
        Assert.Contains("TurnInSlotSelector.PlanSlotSelections(", npcTradeSrc, StringComparison.Ordinal);
        Assert.Contains("WorkflowItemExtractor.NormalizeItemId(", npcTradeSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeSettingsSync_IsUnifiedInPluginAndAetherFlowLogGatesDebugAndInfo()
    {
        var pluginSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        Assert.Contains("_log.SetLogLevel(_config.LogLevel);", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("logLevel: _config.LogLevel", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("ApplyRuntimeSettings(_settingsBridge.GetSettings());", pluginSrc, StringComparison.Ordinal);
        Assert.Contains("private void OnSettingsChanged(AetherFlow.Core.Abstractions.PluginSettingsSnapshot snapshot)", pluginSrc, StringComparison.Ordinal);

        var applyMatch = Regex.Match(
            pluginSrc,
            @"private\s+void\s+ApplyRuntimeSettings\s*\([^)]*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(applyMatch.Success, "Expected ApplyRuntimeSettings in Plugin.cs");
        var applyBody = applyMatch.Groups["body"].Value;
        Assert.Contains("_log.SetLogLevel(snapshot.LogLevel);", applyBody, StringComparison.Ordinal);
        Assert.Contains("_runner.SetLogLevel(snapshot.LogLevel);", applyBody, StringComparison.Ordinal);
        Assert.Contains("_runner.StuckWatchdogThreshold = snapshot.StuckWatchdogThreshold;", applyBody, StringComparison.Ordinal);
        Assert.Contains("_runner.SetMaxLogsPerRunRecord(snapshot.MaxLogsPerRunRecord);", applyBody, StringComparison.Ordinal);
        Assert.Contains("_historyStore.ApplySettings(snapshot.PersistExecutionHistory, snapshot.MaxExecutionHistoryRecords);", applyBody, StringComparison.Ordinal);

        // LocalWebBridge.OnSettingsChanged only syncs watched items and broadcasts settings.changed.
        var bridgeSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Web", "LocalWebBridge.cs"));
        var bridgeMatch = Regex.Match(
            bridgeSrc,
            @"private\s+void\s+OnSettingsChanged\s*\(\s*PluginSettingsSnapshot\s+snapshot\s*\)\s*\{(?<body>[\s\S]*?)\n    \}",
            RegexOptions.Singleline);
        Assert.True(bridgeMatch.Success, "Expected OnSettingsChanged in LocalWebBridge.cs");
        var bridgeBody = bridgeMatch.Groups["body"].Value;
        Assert.Contains("SyncWatchedItemsIfPinnedChanged(snapshot.WatchedItemIds);", bridgeBody, StringComparison.Ordinal);
        Assert.Contains("Broadcast(new ServerPushEvent(\"settings.changed\", snapshot));", bridgeBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_runner.SetMaxLogsPerRunRecord", bridgeBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_historyStore?.ApplySettings", bridgeBody, StringComparison.Ordinal);

        // AetherFlowLog gates Debug & Information via LogLevelFilter while keeping Warning & Error unconditional.
        var logSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Diagnostics", "AetherFlowLog.cs"));
        Assert.Contains("public void SetLogLevel(", logSrc, StringComparison.Ordinal);
        Assert.Contains("LogLevelFilter.ShouldEmit(LogSeverity.Debug,", logSrc, StringComparison.Ordinal);
        Assert.Contains("LogLevelFilter.ShouldEmit(LogSeverity.Info,", logSrc, StringComparison.Ordinal);

        var warningMatch = Regex.Match(logSrc, @"public\s+void\s+Warning\s*\(\s*string\s+message[\s\S]*?\n    \}", RegexOptions.Singleline);
        var errorMatch = Regex.Match(logSrc, @"public\s+void\s+Error\s*\(\s*string\s+message[\s\S]*?\n    \}", RegexOptions.Singleline);
        Assert.True(warningMatch.Success && errorMatch.Success);
        Assert.DoesNotContain("ShouldEmit", warningMatch.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldEmit", errorMatch.Value, StringComparison.Ordinal);

        // GlobalSafetySupervisor marks safety pauses with forceLog: true.
        var supervisorSrc = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "GlobalSafetySupervisor.cs"));
        Assert.Contains("forceLog: true", supervisorSrc, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> ParseConfigurationProperties(string configSrc)
    {
        var matches = Regex.Matches(
            configSrc,
            @"public\s+[^\r\n]+\s+(?<name>[A-Za-z0-9_]+)\s*\{\s*get;\s*set;\s*\}(?:\s*=\s*(?<init>[^;]+);)?");

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (Match m in matches)
        {
            var init = m.Groups["init"].Success ? m.Groups["init"].Value.Trim() : null;
            result[m.Groups["name"].Value] = init;
        }

        Assert.True(result.Count >= 30, $"Expected >= 30 properties on Configuration, found {result.Count}.");
        return result;
    }

    private static Dictionary<string, int> ParseConfigurationIntConstants(string configSrc)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var matches = Regex.Matches(configSrc, @"public\s+const\s+int\s+(?<name>[A-Za-z0-9_]+)\s*=\s*(?<val>[^;]+);");
        foreach (Match m in matches)
        {
            var name = m.Groups["name"].Value;
            var expr = m.Groups["val"].Value.Trim();
            if (expr.StartsWith("PluginSettingsSnapshot.", StringComparison.Ordinal))
            {
                var fieldName = expr["PluginSettingsSnapshot.".Length..];
                var field = typeof(PluginSettingsSnapshot).GetField(fieldName, BindingFlags.Public | BindingFlags.Static);
                Assert.NotNull(field);
                result[name] = (int)field!.GetRawConstantValue()!;
            }
            else
            {
                result[name] = int.Parse(expr.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
            }
        }

        return result;
    }

    private static object ParseDefaultLiteral(string expr, Type targetType, Dictionary<string, int> configConsts)
    {
        if (targetType == typeof(bool))
            return bool.Parse(expr);

        if (targetType == typeof(int))
        {
            if (configConsts.TryGetValue(expr, out var c))
                return c;
            return int.Parse(expr.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(string))
        {
            Assert.True(expr.Length >= 2 && expr[0] == '"' && expr[^1] == '"', $"Expected string literal, got '{expr}'.");
            return expr[1..^1];
        }

        if (targetType == typeof(IReadOnlyList<uint>))
        {
            Assert.Equal("[]", expr);
            return Array.Empty<uint>();
        }

        throw new InvalidOperationException($"Unsupported Configuration default type '{targetType.Name}' for expression '{expr}'.");
    }
}
