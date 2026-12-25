using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Nodes;

namespace AetherFlow.Tests;

public sealed class DocsSyncContractTests
{
    [Fact]
    public void WorkflowSchemaDoc_ListsEveryBuiltInNodeTypeIdAndExecOutputs()
    {
        var docPath = RepoPaths.PathFromRoot("docs", "workflow-schema.md");
        Assert.True(File.Exists(docPath), $"Missing {docPath}");
        var markdown = File.ReadAllText(docPath);

        var registry = new BuiltInNodeRegistry();
        var defs = registry.GetDefinitions();

        Assert.Contains($"({defs.Count} Nodes)", markdown, StringComparison.Ordinal);

        foreach (var def in defs)
        {
            Assert.Contains($"`{def.TypeId}`", markdown, StringComparison.Ordinal);

            // Find the table row documenting this node and verify every ExecOutput is listed on that row.
            var row = markdown
                .Split('\n')
                .FirstOrDefault(line => line.Contains($"`{def.TypeId}`", StringComparison.Ordinal) && line.TrimStart().StartsWith('|'));

            Assert.NotNull(row);
            foreach (var outputPort in def.ExecOutputs)
            {
                Assert.Contains($"`{outputPort.Id}`", row!, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void WorkflowSchemaDoc_ListsEveryBuiltInExpressionFunction()
    {
        var docPath = RepoPaths.PathFromRoot("docs", "workflow-schema.md");
        var markdown = File.ReadAllText(docPath);

        foreach (var fn in ExpressionEvaluator.BuiltInFunctionNames)
        {
            Assert.Contains($"`{fn}(", markdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ArchitectureDoc_ListsEveryLocalWebBridgeJsonRpcMethod()
    {
        var bridgePath = RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Web", "LocalWebBridge.cs");
        var archPath = RepoPaths.PathFromRoot("docs", "architecture.md");

        var bridgeSource = File.ReadAllText(bridgePath);
        var archMarkdown = File.ReadAllText(archPath);

        // Extract the req.Method switch expression block and every literal RPC method arm.
        var switchMatch = Regex.Match(
            bridgeSource,
            @"req\.Method\s+switch\s*\{(?<body>[\s\S]*?)\};",
            RegexOptions.Singleline);
        Assert.True(switchMatch.Success, "Could not locate req.Method switch block in LocalWebBridge.cs");

        var methods = Regex.Matches(switchMatch.Groups["body"].Value, "\"([a-zA-Z0-9_.]+)\"\\s*=>")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(methods.Count >= 18, $"Expected >= 18 RPC methods in LocalWebBridge, found {methods.Count}");
        foreach (var method in methods)
        {
            Assert.Contains($"`{method}`", archMarkdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ArchitectureDoc_ListsEveryServerPushEvent()
    {
        var bridgePath = RepoPaths.PathFromRoot("src", "AetherFlow.Core", "Web", "LocalWebBridge.cs");
        var archPath = RepoPaths.PathFromRoot("docs", "architecture.md");

        var bridgeSource = File.ReadAllText(bridgePath);
        var archMarkdown = File.ReadAllText(archPath);

        var pushEvents = Regex.Matches(bridgeSource, @"new\s+ServerPushEvent\(""([a-zA-Z0-9_.]+)""")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(pushEvents.Count >= 4, $"Expected >= 4 push events, found {pushEvents.Count}");
        foreach (var evt in pushEvents)
        {
            Assert.Contains($"`{evt}`", archMarkdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PluginHostContract_EnforcesZeroDrawDiskIoAndCoreDelegation()
    {
        var hudSource = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "UI", "RunnerHudWindow.cs"));
        var gatewaySource = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "ECommonsGameGateway.cs"));
        var supervisorSource = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Game", "GlobalSafetySupervisor.cs"));

        // Extract Draw() method body and prove it performs zero synchronous repository/file I/O
        var drawMatch = Regex.Match(hudSource, @"public\s+override\s+void\s+Draw\(\)[\s\S]*?(?=\n    private|\n    public|\n\})", RegexOptions.Singleline);
        Assert.True(drawMatch.Success, "Could not locate RunnerHudWindow.Draw()");
        var drawBody = drawMatch.Value;
        Assert.DoesNotContain("_repository.ListAll", drawBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_repository.Get(", drawBody, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Read", drawBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.", drawBody, StringComparison.Ordinal);

        // Plugin gateway & supervisor must delegate to Core primitives
        Assert.Contains("MainThreadMicroDispatcher", gatewaySource, StringComparison.Ordinal);
        Assert.Contains("\"ContentsFinderConfirm\"", gatewaySource, StringComparison.Ordinal);
        Assert.Contains("SafetyPolicy", supervisorSource, StringComparison.Ordinal);
        Assert.Contains("ChatMessage", supervisorSource, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Increment", supervisorSource, StringComparison.Ordinal);

        // Plugin.OnCommand must delegate to pure SlashCommandParser / SlashCommandExecutor
        // and offload disk I/O + WebBridge socket startup via Task.Run.
        var pluginSource = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        Assert.Contains("SlashCommandParser.Parse(", pluginSource, StringComparison.Ordinal);
        Assert.Contains("SlashCommandExecutor.ExecuteBackgroundCommand(", pluginSource, StringComparison.Ordinal);
        Assert.Contains("SlashCommandParser.CommandHelpSummary", pluginSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployDevPluginScript_ExistsAndEnforcesStrictModeAndWhatIf()
    {
        var scriptPath = RepoPaths.PathFromRoot("scripts", "Deploy-DevPlugin.ps1");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var script = File.ReadAllText(scriptPath);
        Assert.Contains("Set-StrictMode -Version Latest", script, StringComparison.Ordinal);
        Assert.Contains("SupportsShouldProcess", script, StringComparison.Ordinal);
        Assert.Contains("ShouldProcess", script, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginManifests_PointToValidSquarePngIcon()
    {
        const string expectedIconUrl = "https://raw.githubusercontent.com/raydenhui/AetherFlow/main/images/icon.png";

        var iconPath = RepoPaths.PathFromRoot("images", "icon.png");
        Assert.True(File.Exists(iconPath), $"Missing {iconPath}");

        var bytes = File.ReadAllBytes(iconPath);
        Assert.True(bytes.Length >= 24, "Icon file is too small to be a valid PNG.");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);

        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        Assert.Equal(width, height);
        Assert.InRange(width, 64, 512);

        using var masterDoc = JsonDocument.Parse(File.ReadAllText(RepoPaths.PathFromRoot("pluginmaster.json")));
        Assert.Equal(JsonValueKind.Array, masterDoc.RootElement.ValueKind);
        Assert.Equal(expectedIconUrl, masterDoc.RootElement[0].GetProperty("IconUrl").GetString());

        using var pluginDoc = JsonDocument.Parse(File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "AetherFlow.json")));
        Assert.Equal(expectedIconUrl, pluginDoc.RootElement.GetProperty("IconUrl").GetString());
    }
}
