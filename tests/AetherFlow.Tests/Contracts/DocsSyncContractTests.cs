using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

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
    public void ArchitectureDoc_HasNoDuplicateJsonRpcMethodRows()
    {
        var archPath = RepoPaths.PathFromRoot("docs", "architecture.md");
        var archMarkdown = File.ReadAllText(archPath);

        var sectionMatch = Regex.Match(
            archMarkdown,
            @"## WebSocket JSON-RPC Protocol(?<section>[\s\S]*?)(?=\n## |\z)",
            RegexOptions.Singleline);
        Assert.True(sectionMatch.Success, "Could not locate '## WebSocket JSON-RPC Protocol' section in docs/architecture.md");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new List<string>();
        var totalMethods = 0;

        foreach (var rawLine in sectionMatch.Groups["section"].Value.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('|'))
                continue;

            var cells = line.Split('|', StringSplitOptions.None);
            if (cells.Length < 3)
                continue;

            var firstCell = cells[1].Trim();
            if (firstCell.Equals("Method", StringComparison.OrdinalIgnoreCase) ||
                firstCell.StartsWith(":---", StringComparison.Ordinal) ||
                firstCell.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match m in Regex.Matches(firstCell, @"`([a-zA-Z0-9_.]+)`"))
            {
                var method = m.Groups[1].Value;
                totalMethods++;
                if (!seen.Add(method))
                    duplicates.Add(method);
            }
        }

        Assert.True(totalMethods >= 50, $"Expected >= 50 documented RPC methods in Column 1, found {totalMethods}.");
        Assert.Empty(duplicates);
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

    [Fact]
    public void PluginManifests_MatchCsprojAndUseIntegerDalamudApiLevel()
    {
        using var masterDoc = JsonDocument.Parse(File.ReadAllText(RepoPaths.PathFromRoot("pluginmaster.json")));
        Assert.Equal(JsonValueKind.Array, masterDoc.RootElement.ValueKind);
        Assert.True(masterDoc.RootElement.GetArrayLength() >= 1, "pluginmaster.json must contain at least one plugin entry.");
        var master = masterDoc.RootElement[0];

        using var pluginDoc = JsonDocument.Parse(File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "AetherFlow.json")));
        var plugin = pluginDoc.RootElement;

        var csprojPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "AetherFlow.Plugin.csproj");
        var csproj = XDocument.Load(csprojPath);
        var sdkAttr = csproj.Root?.Attribute("Sdk")?.Value ?? string.Empty;
        var sdkMatch = Regex.Match(sdkAttr, @"^Dalamud\.NET\.SDK/(\d+)\.");
        Assert.True(sdkMatch.Success, $"Expected Dalamud.NET.SDK/<major>.* in {csprojPath}, got '{sdkAttr}'.");
        var expectedApiLevel = int.Parse(sdkMatch.Groups[1].Value);

        var apiProp = master.GetProperty("DalamudApiLevel");
        Assert.Equal(JsonValueKind.Number, apiProp.ValueKind);
        Assert.Equal(expectedApiLevel, apiProp.GetInt32());

        foreach (var field in new[] { "InternalName", "Name", "Author", "Punchline", "Description", "RepoUrl", "IconUrl", "ApplicableVersion" })
        {
            Assert.Equal(plugin.GetProperty(field).GetString(), master.GetProperty(field).GetString());
        }

        var pluginTags = plugin.GetProperty("Tags").EnumerateArray().Select(e => e.GetString()).ToArray();
        var masterTags = master.GetProperty("Tags").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(pluginTags, masterTags);

        var repoUrl = master.GetProperty("RepoUrl").GetString()!;
        var installLink = master.GetProperty("DownloadLinkInstall").GetString()!;
        var updateLink = master.GetProperty("DownloadLinkUpdate").GetString()!;
        Assert.Equal($"{repoUrl}/releases/latest/download/latest.zip", installLink);
        Assert.Equal($"{repoUrl}/releases/latest/download/latest.zip", updateLink);

        var csprojVersion = csproj.Descendants("Version").First().Value.Trim();
        var csprojAssemblyVersion = csproj.Descendants("AssemblyVersion").First().Value.Trim();
        var csprojFileVersion = csproj.Descendants("FileVersion").First().Value.Trim();
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", csprojVersion);
        Assert.Equal(csprojVersion, csprojAssemblyVersion);
        Assert.Equal(csprojVersion, csprojFileVersion);

        var masterVersion = master.GetProperty("AssemblyVersion").GetString()!;
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", masterVersion);
        Assert.True(
            Version.Parse(masterVersion) >= Version.Parse(csprojVersion),
            $"pluginmaster.json AssemblyVersion ({masterVersion}) must be >= csproj Version ({csprojVersion}).");
    }

    [Fact]
    public void ReadmeAgentsAndTestingDocs_MatchBuiltInNodeCountAndHaveNoStaleText()
    {
        var expectedCount = new BuiltInNodeRegistry().GetDefinitions().Count;
        var expectedPhrase = $"{expectedCount} built-in";

        var mustHaveCount = new[]
        {
            RepoPaths.PathFromRoot("README.md"),
            RepoPaths.PathFromRoot("AGENTS.md"),
            RepoPaths.PathFromRoot("docs", "testing.md"),
            RepoPaths.PathFromRoot("docs", "getting-started.md"),
            RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js")
        };

        foreach (var path in mustHaveCount)
        {
            var text = File.ReadAllText(path);
            Assert.Contains(expectedPhrase, text, StringComparison.Ordinal);
        }

        var docsToScan = Directory.GetFiles(RepoPaths.PathFromRoot("docs"), "*.md", SearchOption.AllDirectories)
            .Concat(new[]
            {
                RepoPaths.PathFromRoot("README.md"),
                RepoPaths.PathFromRoot("AGENTS.md"),
                RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "node-catalog.js")
            });

        var forbiddenStalePhrases = new[]
        {
            "13 built-in",
            "15 built-in",
            "17 built-in",
            "reserved future root",
            "configured floor (`355`)"
        };

        foreach (var path in docsToScan)
        {
            var text = File.ReadAllText(path);
            foreach (var phrase in forbiddenStalePhrases)
            {
                Assert.DoesNotContain(phrase, text, StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain("Phase 4", File.ReadAllText(RepoPaths.PathFromRoot("AGENTS.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void MinimumValidationTestsFloor_MatchesAcrossCiReleaseAndTestingDoc()
    {
        var ciYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "ci.yml"));
        var releaseYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "release.yml"));
        var testingDoc = File.ReadAllText(RepoPaths.PathFromRoot("docs", "testing.md"));

        var ciMatch = Regex.Match(ciYml, @"MINIMUM_VALIDATION_TESTS:\s*""(\d+)""");
        var releaseMatch = Regex.Match(releaseYml, @"MINIMUM_VALIDATION_TESTS:\s*""(\d+)""");
        var docMatch = Regex.Match(testingDoc, @"configured floor \(`(\d+)`\)");

        Assert.True(ciMatch.Success, "Could not find MINIMUM_VALIDATION_TESTS in .github/workflows/ci.yml.");
        Assert.True(releaseMatch.Success, "Could not find MINIMUM_VALIDATION_TESTS in .github/workflows/release.yml.");
        Assert.True(docMatch.Success, "Could not find configured floor (`<N>`) in docs/testing.md.");

        var ciFloor = int.Parse(ciMatch.Groups[1].Value);
        var releaseFloor = int.Parse(releaseMatch.Groups[1].Value);
        var docFloor = int.Parse(docMatch.Groups[1].Value);

        Assert.True(ciFloor >= 795, $"Expected MINIMUM_VALIDATION_TESTS >= 795, got {ciFloor}.");
        Assert.Equal(ciFloor, releaseFloor);
        Assert.Equal(ciFloor, docFloor);
    }

    [Fact]
    public void MinimumWebTestsFloor_MatchesAcrossCiReleaseAndTestingDoc()
    {
        var ciYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "ci.yml"));
        var releaseYml = File.ReadAllText(RepoPaths.PathFromRoot(".github", "workflows", "release.yml"));
        var testingDoc = File.ReadAllText(RepoPaths.PathFromRoot("docs", "testing.md"));

        var ciMatch = Regex.Match(ciYml, @"MINIMUM_WEB_TESTS:\s*""(\d+)""");
        var releaseMatch = Regex.Match(releaseYml, @"MINIMUM_WEB_TESTS:\s*""(\d+)""");
        var docMatch = Regex.Match(testingDoc, @"configured web floor \(`(\d+)`\)");

        Assert.True(ciMatch.Success, "Could not find MINIMUM_WEB_TESTS in .github/workflows/ci.yml.");
        Assert.True(releaseMatch.Success, "Could not find MINIMUM_WEB_TESTS in .github/workflows/release.yml.");
        Assert.True(docMatch.Success, "Could not find configured web floor (`<N>`) in docs/testing.md.");

        var ciWebFloor = int.Parse(ciMatch.Groups[1].Value);
        var releaseWebFloor = int.Parse(releaseMatch.Groups[1].Value);
        var docWebFloor = int.Parse(docMatch.Groups[1].Value);

        Assert.True(ciWebFloor >= 196, $"Expected MINIMUM_WEB_TESTS >= 196, got {ciWebFloor}.");
        Assert.Equal(ciWebFloor, releaseWebFloor);
        Assert.Equal(ciWebFloor, docWebFloor);
    }

    [Fact]
    public void Workflows_PinAllActionsToCommitSha_AndConfigureDependabotAndCiHardening()
    {
        var pinnedActionRegex = new Regex(
            @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+@[0-9a-f]{40}\s+#\s*v\d+\.\d+\.\d+$",
            RegexOptions.CultureInvariant);

        var workflowFiles = new[]
        {
            RepoPaths.PathFromRoot(".github", "workflows", "ci.yml"),
            RepoPaths.PathFromRoot(".github", "workflows", "release.yml")
        };

        foreach (var path in workflowFiles)
        {
            var content = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            var usesMatches = Regex.Matches(content, @"(?m)^\s*(?:-\s*)?uses:\s*(?<target>.+?)\s*$");
            Assert.NotEmpty(usesMatches);
            foreach (Match m in usesMatches)
            {
                var target = m.Groups["target"].Value.Trim();
                Assert.True(
                    pinnedActionRegex.IsMatch(target),
                    $"Unpinned GitHub Action '{target}' in {Path.GetFileName(path)}; pin to a 40-char commit SHA with '# vX.Y.Z'.");
            }
        }

        var ciYml = File.ReadAllText(workflowFiles[0]);
        Assert.Contains("concurrency:", ciYml, StringComparison.Ordinal);
        Assert.Contains("cancel-in-progress:", ciYml, StringComparison.Ordinal);
        Assert.Contains("-warnaserror", ciYml, StringComparison.Ordinal);
        Assert.Contains("--locked-mode", ciYml, StringComparison.Ordinal);
        Assert.Contains("ubuntu-latest", ciYml, StringComparison.Ordinal);
        Assert.Contains("scripts/Test.ps1", ciYml, StringComparison.Ordinal);
        Assert.Contains("scripts/Deploy-DevPlugin.ps1", ciYml, StringComparison.Ordinal);
        Assert.Contains("--experimental-test-coverage", ciYml, StringComparison.Ordinal);
        Assert.Contains("--test-reporter=tap", ciYml, StringComparison.Ordinal);
        Assert.Contains("GITHUB_STEP_SUMMARY", ciYml, StringComparison.Ordinal);

        var releaseYml = File.ReadAllText(workflowFiles[1]);
        Assert.Contains("--locked-mode", releaseYml, StringComparison.Ordinal);
        Assert.Contains("--test-reporter=tap", releaseYml, StringComparison.Ordinal);

        var dependabotPath = RepoPaths.PathFromRoot(".github", "dependabot.yml");
        Assert.True(File.Exists(dependabotPath), $"Missing {dependabotPath}");
        var dependabot = File.ReadAllText(dependabotPath);
        Assert.Contains("version: 2", dependabot, StringComparison.Ordinal);
        Assert.Contains("package-ecosystem: \"github-actions\"", dependabot, StringComparison.Ordinal);
        Assert.Contains("package-ecosystem: \"nuget\"", dependabot, StringComparison.Ordinal);
        Assert.Contains("interval: \"weekly\"", dependabot, StringComparison.Ordinal);
    }

    [Fact]
    public void PowerShellScripts_EnforceStrictModeStopAndLineBudget()
    {
        var scripts = new[]
        {
            "Get-DalamudLib.ps1",
            "Test.ps1",
            "Build.ps1",
            "Deploy-DevPlugin.ps1"
        };

        foreach (var name in scripts)
        {
            var scriptPath = RepoPaths.PathFromRoot("scripts", name);
            Assert.True(File.Exists(scriptPath), $"Missing scripts/{name}");
            var text = File.ReadAllText(scriptPath);
            var lineCount = File.ReadAllLines(scriptPath).Length;

            Assert.Contains("Set-StrictMode -Version Latest", text, StringComparison.Ordinal);
            Assert.Contains("$ErrorActionPreference = 'Stop'", text, StringComparison.Ordinal);
            Assert.True(lineCount <= 120, $"scripts/{name} has {lineCount} lines (budget <= 120).");
        }
    }

    [Fact]
    public void ReleaseWorkflow_EnforcesSplitJobsVersionInjectionTestGateAndZipCheck()
    {
        var releasePath = RepoPaths.PathFromRoot(".github", "workflows", "release.yml");
        Assert.True(File.Exists(releasePath), $"Missing {releasePath}");
        var yml = File.ReadAllText(releasePath);

        // Top-level least privilege and split jobs.
        var normalizedYml = yml.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("permissions: {}", normalizedYml, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", normalizedYml, StringComparison.Ordinal);

        var verifyMatch = Regex.Match(normalizedYml, @"(?m)^  verify:\s*$");
        var publishMatch = Regex.Match(normalizedYml, @"(?m)^  publish:\s*$");
        Assert.True(verifyMatch.Success, "Missing verify job in release.yml.");
        Assert.True(publishMatch.Success, "Missing publish job in release.yml.");
        Assert.True(verifyMatch.Index < publishMatch.Index, "Expected verify job before publish job in release.yml.");

        var verifySection = normalizedYml[verifyMatch.Index..publishMatch.Index];
        var publishSection = normalizedYml[publishMatch.Index..];

        Assert.Contains("contents: read", verifySection, StringComparison.Ordinal);
        Assert.DoesNotContain("contents: write", verifySection, StringComparison.Ordinal);
        Assert.Contains("needs: verify", publishSection, StringComparison.Ordinal);
        Assert.Contains("if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')", publishSection, StringComparison.Ordinal);
        Assert.Contains("contents: write", publishSection, StringComparison.Ordinal);

        // Strict semver validation, version injection, test gates, and latest.zip verification.
        Assert.Contains("GITHUB_EVENT_NAME", verifySection, StringComparison.Ordinal);
        Assert.Contains("$eventName -eq 'push'", verifySection, StringComparison.Ordinal);
        Assert.Contains(@"^v([0-9]+)\.([0-9]+)\.([0-9]+)(?:\.([0-9]+))?\z", verifySection, StringComparison.Ordinal);
        Assert.Contains(@"^v?([0-9]+)\.([0-9]+)\.([0-9]+)(?:\.([0-9]+))?\z", verifySection, StringComparison.Ordinal);
        Assert.Contains("CultureInfo]::InvariantCulture", verifySection, StringComparison.Ordinal);
        Assert.Contains("65534", verifySection, StringComparison.Ordinal);
        Assert.Contains("-warnaserror", verifySection, StringComparison.Ordinal);
        Assert.Contains("-p:Version=", verifySection, StringComparison.Ordinal);
        Assert.Contains("-p:AssemblyVersion=", verifySection, StringComparison.Ordinal);
        Assert.Contains("-p:FileVersion=", verifySection, StringComparison.Ordinal);
        Assert.Contains("dotnet test", verifySection, StringComparison.Ordinal);
        Assert.Contains("MINIMUM_VALIDATION_TESTS", verifySection, StringComparison.Ordinal);
        Assert.Contains("node --check", verifySection, StringComparison.Ordinal);
        Assert.Contains("node --test", verifySection, StringComparison.Ordinal);
        Assert.Contains("ZipFile]::OpenRead", verifySection, StringComparison.Ordinal);
        Assert.Contains("AetherFlow.dll", verifySection, StringComparison.Ordinal);
        Assert.Contains("AetherFlow.Core.dll", verifySection, StringComparison.Ordinal);
        Assert.Contains("AetherFlow.json", verifySection, StringComparison.Ordinal);
        Assert.Contains("ECommons.dll", verifySection, StringComparison.Ordinal);
        Assert.Contains("-cne 'AetherFlow'", verifySection, StringComparison.Ordinal);
        Assert.Contains("GetAssemblyName", verifySection, StringComparison.Ordinal);
        Assert.Contains("JsonValueKind]::Number", verifySection, StringComparison.Ordinal);
        Assert.Contains("ConvertFrom-Json -NoEnumerate", publishSection, StringComparison.Ordinal);

        // Every pwsh step must enable StrictMode and ErrorActionPreference = 'Stop',
        // and no run: block may interpolate ${{ ... }} directly (must pass via env:).
        var lines = normalizedYml.Split('\n');
        var pwshStepCount = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\s+shell:\s*pwsh\s*$"))
            {
                pwshStepCount++;
                var runIndex = -1;
                for (var j = i + 1; j < lines.Length; j++)
                {
                    if (Regex.IsMatch(lines[j], @"^\s+-\s+name:") || Regex.IsMatch(lines[j], @"^  [a-z]+:\s*$"))
                        break;
                    if (Regex.IsMatch(lines[j], @"^\s+run:\s*\|?\s*$"))
                    {
                        runIndex = j;
                        break;
                    }
                }

                Assert.True(runIndex > i, $"Could not find run: block for pwsh step near line {i + 1}.");
                var runIndent = lines[runIndex].Length - lines[runIndex].TrimStart().Length;
                var bodyLines = new List<string>();
                for (var k = runIndex + 1; k < lines.Length; k++)
                {
                    if (string.IsNullOrWhiteSpace(lines[k]))
                    {
                        bodyLines.Add(lines[k]);
                        continue;
                    }

                    var indent = lines[k].Length - lines[k].TrimStart().Length;
                    if (indent <= runIndent)
                        break;
                    bodyLines.Add(lines[k]);
                }

                var body = string.Join('\n', bodyLines);
                Assert.Contains("Set-StrictMode -Version Latest", body, StringComparison.Ordinal);
                Assert.Contains("$ErrorActionPreference = 'Stop'", body, StringComparison.Ordinal);
                Assert.DoesNotContain("${{", body, StringComparison.Ordinal);
            }
        }

        Assert.True(pwshStepCount >= 8, $"Expected >= 8 pwsh steps in release.yml, found {pwshStepCount}.");
    }

    [Fact]
    public void GettingStartedDoc_ExistsAndIsLinkedFromReadme_AndOrphanedPrototypeIsRemoved()
    {
        var gettingStartedPath = RepoPaths.PathFromRoot("docs", "getting-started.md");
        Assert.True(File.Exists(gettingStartedPath), $"Missing {gettingStartedPath}");

        var guide = File.ReadAllText(gettingStartedPath);
        Assert.Contains("pluginmaster.json", guide, StringComparison.Ordinal);
        Assert.Contains("/af", guide, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", guide, StringComparison.Ordinal);
        Assert.Contains("Ctrl+Shift+Backspace", guide, StringComparison.Ordinal);
        Assert.Contains("examples/packs/README.md", guide, StringComparison.Ordinal);

        var readme = File.ReadAllText(RepoPaths.PathFromRoot("README.md"));
        Assert.Contains("docs/getting-started.md", readme, StringComparison.Ordinal);
        Assert.Contains("docs/web-editor.md", readme, StringComparison.Ordinal);
        Assert.Contains("docs/examples/packs/README.md", readme, StringComparison.Ordinal);

        var prototypePath = RepoPaths.PathFromRoot("docs", "prototypes", "node-guide.html");
        Assert.False(File.Exists(prototypePath), $"Orphaned prototype must be removed: {prototypePath}");
    }

    [Fact]
    public void StarterLeveTurnInWorkflow_UsesCanonicalNamespacedExpressions()
    {
        var starter = WorkflowRepository.CreateStarterLeveTurnInWorkflow();
        var serialized = JsonSerializer.Serialize(starter);

        Assert.Contains("leves.allowances", serialized, StringComparison.Ordinal);
        Assert.Contains("inventory.hq(vars.itemId)", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("leveAllowances(", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("itemCount(", serialized, StringComparison.Ordinal);
    }
}
