using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class SlashCommandParserTests
{
    private static WorkflowGraph MakeWorkflow(string id, string name, Dictionary<string, WorkflowVariable>? vars = null) => new()
    {
        Id = id,
        Name = name,
        Variables = vars ?? new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal),
        Nodes = [new WorkflowNode { Id = "n_start", Type = "core.start" }]
    };

    [Theory]
    [InlineData(null, SlashCommandKind.ToggleHud)]
    [InlineData("", SlashCommandKind.ToggleHud)]
    [InlineData("   \t  ", SlashCommandKind.ToggleHud)]
    [InlineData("open", SlashCommandKind.OpenHud)]
    [InlineData("OPEN", SlashCommandKind.OpenHud)]
    [InlineData("pause", SlashCommandKind.Pause)]
    [InlineData("resume", SlashCommandKind.Resume)]
    [InlineData("step", SlashCommandKind.Step)]
    [InlineData("stop", SlashCommandKind.Stop)]
    [InlineData("STOP", SlashCommandKind.Stop)]
    [InlineData("mini", SlashCommandKind.ToggleMiniHud)]
    [InlineData("web", SlashCommandKind.OpenWebStudio)]
    [InlineData("list", SlashCommandKind.ListWorkflows)]
    [InlineData("help", SlashCommandKind.Help)]
    [InlineData("?", SlashCommandKind.Help)]
    public void Parse_RecognizesZeroArgSubcommands(string? raw, SlashCommandKind expected)
    {
        var parsed = SlashCommandParser.Parse(raw);
        Assert.Equal(expected, parsed.Kind);
        Assert.Null(parsed.ErrorMessage);
    }

    [Theory]
    [InlineData("run leve-turnin", SlashCommandKind.Run, "leve-turnin")]
    [InlineData("toggle leve-turnin", SlashCommandKind.Toggle, "leve-turnin")]
    [InlineData("dryrun leve-turnin", SlashCommandKind.DryRun, "leve-turnin")]
    [InlineData("dry-run leve-turnin", SlashCommandKind.DryRun, "leve-turnin")]
    public void Parse_RecognizesTargetWorkflowSubcommands(string raw, SlashCommandKind expectedKind, string expectedTarget)
    {
        var parsed = SlashCommandParser.Parse(raw);
        Assert.Equal(expectedKind, parsed.Kind);
        Assert.Equal(expectedTarget, parsed.Target);
        Assert.NotNull(parsed.VariableOverrides);
        Assert.Empty(parsed.VariableOverrides!);
    }

    [Fact]
    public void Parse_SupportsQuotedWorkflowNamesAndQuotedKeyValueOverrides()
    {
        var parsed = SlashCommandParser.Parse("""run "Leve Turn-In" maxLoops=10 hqOnly=true note="hello \"world\"" label='Grigge NPC'""");

        Assert.Equal(SlashCommandKind.Run, parsed.Kind);
        Assert.Equal("Leve Turn-In", parsed.Target);
        Assert.NotNull(parsed.VariableOverrides);
        Assert.Equal("10", parsed.VariableOverrides!["maxLoops"]);
        Assert.Equal("true", parsed.VariableOverrides["hqOnly"]);
        Assert.Equal("hello \"world\"", parsed.VariableOverrides["note"]);
        Assert.Equal("Grigge NPC", parsed.VariableOverrides["label"]);
    }

    [Theory]
    [InlineData("unknowncmd")]
    [InlineData("run")]
    [InlineData("toggle   ")]
    [InlineData("dryrun")]
    [InlineData("run \"unterminated")]
    [InlineData("run 'unterminated")]
    [InlineData("run leve-turnin missingEquals")]
    [InlineData("run leve-turnin =123")]
    [InlineData("run leve-turnin maxLoops=\"unclosed")]
    public void Parse_ReturnsInvalidWithClearError_OnMalformedInputs(string raw)
    {
        var parsed = SlashCommandParser.Parse(raw);
        Assert.Equal(SlashCommandKind.Invalid, parsed.Kind);
        Assert.False(string.IsNullOrWhiteSpace(parsed.ErrorMessage));
    }

    [Fact]
    public void ResolveWorkflow_MatchesExactIdBeforeExactNameAndReportsAmbiguityOrClosestSuggestions()
    {
        var workflows = new[]
        {
            MakeWorkflow("leve-turnin", "Leve Turn-In"),
            MakeWorkflow("daily-craft-a", "Daily Craft"),
            MakeWorkflow("daily-craft-b", "Daily Craft"),
            MakeWorkflow("gc-supply", "Grand Company Supply")
        };

        // Exact ID (case-insensitive)
        var byId = SlashCommandParser.ResolveWorkflow(workflows, "LEVE-TURNIN");
        Assert.Equal(WorkflowResolveStatus.Found, byId.Status);
        Assert.Equal("leve-turnin", byId.Workflow!.Id);

        // Exact unique Name (case-insensitive)
        var byName = SlashCommandParser.ResolveWorkflow(workflows, "leve turn-in");
        Assert.Equal(WorkflowResolveStatus.Found, byName.Status);
        Assert.Equal("leve-turnin", byName.Workflow!.Id);

        // Ambiguous Name -> returns matching IDs
        var ambiguous = SlashCommandParser.ResolveWorkflow(workflows, "Daily Craft");
        Assert.Equal(WorkflowResolveStatus.Ambiguous, ambiguous.Status);
        Assert.Equal(2, ambiguous.Candidates!.Count);
        Assert.Contains("daily-craft-a", ambiguous.ErrorMessage);
        Assert.Contains("daily-craft-b", ambiguous.ErrorMessage);

        // Typo / partial -> NotFound with closest suggestion
        var typo = SlashCommandParser.ResolveWorkflow(workflows, "leve-turnn");
        Assert.Equal(WorkflowResolveStatus.NotFound, typo.Status);
        Assert.Contains(typo.Candidates!, static w => w.Id == "leve-turnin");
        Assert.Contains("leve-turnin", typo.ErrorMessage);

        // Unrelated query -> NotFound suggesting /af list
        var missing = SlashCommandParser.ResolveWorkflow(workflows, "zzzzzzzzzz");
        Assert.Equal(WorkflowResolveStatus.NotFound, missing.Status);
        Assert.Contains("/af list", missing.ErrorMessage);
    }

    [Fact]
    public void TryBuildVariableOverrides_CoercesTypedValuesWarnsOnUnknownAndRejectsInvalidTypes()
    {
        var wf = MakeWorkflow("wf-vars", "Vars Test", new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
        {
            ["maxLoops"] = new() { Type = "int", Default = WorkflowValue.FromInt(5) },
            ["maxDistance"] = new() { Type = "float", Default = WorkflowValue.FromDouble(6.0) },
            ["hqOnly"] = new() { Type = "bool", Default = WorkflowValue.FromBool(true) },
            ["label"] = new() { Type = "string", Default = WorkflowValue.FromString("hi") },
            ["payload"] = new() { Type = "json", Default = WorkflowValue.FromJson("{}") }
        });

        // Valid overrides + case-insensitive key + unknown key warning
        var ok = SlashCommandParser.TryBuildVariableOverrides(
            wf,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MAXLOOPS"] = "12",
                ["maxDistance"] = "4.5",
                ["hqOnly"] = "false",
                ["label"] = "Tsai tou Vounou",
                ["payload"] = "{\"count\":3}",
                ["typoVar"] = "ignored"
            },
            out var coerced,
            out var warnings,
            out var err);

        Assert.True(ok);
        Assert.Null(err);
        Assert.Single(warnings);
        Assert.Contains("typoVar", warnings[0]);
        Assert.Equal(12, coerced["maxLoops"].AsInt());
        Assert.Equal(4.5, coerced["maxDistance"].AsDouble());
        Assert.False(coerced["hqOnly"].AsBool());
        Assert.Equal("Tsai tou Vounou", coerced["label"].AsString());
        Assert.Equal(WorkflowValueKind.Json, coerced["payload"].Kind);

        // Invalid int coercion -> false with clear error
        Assert.False(SlashCommandParser.TryBuildVariableOverrides(
            wf,
            new Dictionary<string, string> { ["maxLoops"] = "not-a-number" },
            out _,
            out _,
            out var intErr));
        Assert.Contains("maxLoops", intErr);

        // Invalid bool coercion -> false
        Assert.False(SlashCommandParser.TryBuildVariableOverrides(
            wf,
            new Dictionary<string, string> { ["hqOnly"] = "maybe" },
            out _,
            out _,
            out var boolErr));
        Assert.Contains("hqOnly", boolErr);

        // Invalid json coercion -> false
        Assert.False(SlashCommandParser.TryBuildVariableOverrides(
            wf,
            new Dictionary<string, string> { ["payload"] = "{broken" },
            out _,
            out _,
            out var jsonErr));
        Assert.Contains("payload", jsonErr);
    }

    [Fact]
    public void SeededProperty_RandomMalformedAndValidCommandsNeverThrowAndRoundTripAccurately()
    {
        var rng = new Random(36036);
        const string alphabet = "abcXYZ012 _-\"'=\\/\t";

        // 1. 120 random malformed strings must never throw
        for (var i = 0; i < 120; i++)
        {
            var len = rng.Next(0, 64);
            var chars = new char[len];
            for (var c = 0; c < len; c++)
                chars[c] = alphabet[rng.Next(alphabet.Length)];

            var parsed = SlashCommandParser.Parse(new string(chars));
            Assert.True(Enum.IsDefined(parsed.Kind));
        }

        // 2. 100 generated valid run/toggle/dryrun commands round-trip target and overrides
        var verbs = new[] { ("run", SlashCommandKind.Run), ("toggle", SlashCommandKind.Toggle), ("dryrun", SlashCommandKind.DryRun) };
        for (var i = 0; i < 100; i++)
        {
            var (verbText, expectedKind) = verbs[rng.Next(verbs.Length)];
            var hasSpaces = rng.Next(2) == 0;
            var target = hasSpaces ? $"Workflow {i} Name" : $"wf-{i}";
            var targetToken = hasSpaces ? $"\"{target}\"" : target;
            var valWithSpace = $"val {i}";
            var raw = $"{verbText} {targetToken} count={i} flag={(i % 2 == 0 ? "true" : "false")} note=\"{valWithSpace}\"";

            var parsed = SlashCommandParser.Parse(raw);
            Assert.Equal(expectedKind, parsed.Kind);
            Assert.Equal(target, parsed.Target);
            Assert.Equal(i.ToString(), parsed.VariableOverrides!["count"]);
            Assert.Equal(i % 2 == 0 ? "true" : "false", parsed.VariableOverrides["flag"]);
            Assert.Equal(valWithSpace, parsed.VariableOverrides["note"]);
        }
    }

    [Fact]
    public async Task SlashCommandExecutor_RunToggleListAndValidationBehaveDeterministicallyOffThread()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new AetherFlow.Core.Storage.WorkflowRepository(tempDir);
            var registry = new AetherFlow.Core.Nodes.BuiltInNodeRegistry();
            var gw = new FakeGameGateway();
            using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);

            var wfA = new WorkflowGraph
            {
                Id = "wf-alpha",
                Name = "Alpha Routine",
                Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
                {
                    ["loops"] = new() { Type = "int", Default = WorkflowValue.FromInt(1) },
                    ["result"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
                },
                Nodes =
                [
                    new WorkflowNode { Id = "n_start", Type = "core.start" },
                    new WorkflowNode
                    {
                        Id = "n_set",
                        Type = "core.setVariable",
                        Config = new Dictionary<string, WorkflowValue>
                        {
                            ["name"] = WorkflowValue.FromString("result"),
                            ["expression"] = WorkflowValue.FromString("vars.loops * 10")
                        }
                    }
                ],
                Edges =
                [
                    new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_set", ToPort = "exec.in" }
                ]
            };

            var wfB = new WorkflowGraph
            {
                Id = "wf-beta",
                Name = "Beta Routine",
                Nodes =
                [
                    new WorkflowNode { Id = "n_start", Type = "core.start" },
                    new WorkflowNode
                    {
                        Id = "n_wait",
                        Type = "core.delay",
                        Config = new Dictionary<string, WorkflowValue> { ["durationMs"] = WorkflowValue.FromInt(5000) }
                    }
                ],
                Edges =
                [
                    new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_wait", ToPort = "exec.in" }
                ]
            };

            repo.Save(wfA);
            repo.Save(wfB);

            // 1. /af list
            var listRes = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("list"), runner, repo, registry);
            Assert.Contains(listRes.Messages, static m => !m.IsError && m.Message.Contains("wf-alpha"));
            Assert.Contains(listRes.Messages, static m => !m.IsError && m.Message.Contains("wf-beta"));

            // 2. /af run "Alpha Routine" loops=7 extraKey=ignored -> warns on unknown, coerces loops=7, records TriggerSource="command"
            var watched = new List<string>();
            var runRes = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("""run "Alpha Routine" loops=7 extraKey=ignored"""),
                runner,
                repo,
                registry,
                onWorkflowWatched: g => watched.Add(g.Id));
            Assert.True(runRes.StartedWorkflow);
            Assert.Equal("wf-alpha", runRes.StartedWorkflowId);
            Assert.Contains(runRes.Messages, static m => !m.IsError && m.Message.Contains("extraKey"));
            Assert.Single(watched);

            await runRes.RunTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.Equal(70, runner.LatestSnapshot.Variables["result"].AsInt());
            Assert.Equal("command", runner.RecentRuns.Last().TriggerSource);

            // 3. Invalid variable coercion refuses to start
            var badCoerce = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("run wf-alpha loops=abc"), runner, repo, registry);
            Assert.False(badCoerce.StartedWorkflow);
            Assert.Contains(badCoerce.Messages, static m => m.IsError && m.Message.Contains("loops"));

            // 4. /af toggle starts Beta, refuses to toggle Alpha while Beta is active, then stops Beta on second toggle
            var toggleStart = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("toggle wf-beta"), runner, repo, registry);
            Assert.True(toggleStart.StartedWorkflow);

            // Wait briefly for runner to be active on wf-beta
            Assert.True(runner.LatestSnapshot.Status is RunStatus.Running or RunStatus.Paused);

            var toggleOther = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("toggle wf-alpha"), runner, repo, registry);
            Assert.False(toggleOther.StartedWorkflow);
            Assert.Contains(toggleOther.Messages, static m => m.IsError && m.Message.Contains("Beta Routine"));

            var runWhileActive = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("run wf-alpha"), runner, repo, registry);
            Assert.False(runWhileActive.StartedWorkflow);
            Assert.Contains(runWhileActive.Messages, static m => m.IsError && m.Message.Contains("/af stop"));

            var toggleStop = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("toggle \"Beta Routine\""), runner, repo, registry);
            Assert.False(toggleStop.StartedWorkflow);
            Assert.Contains(toggleStop.Messages, static m => !m.IsError && m.Message.Contains("Stopped"));

            await toggleStart.RunTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Aborted, runner.LatestSnapshot.Status);

            // 5. /af dryrun executes game.* nodes via DryRunGameGateway with zero live actuation
            var wfDry = new WorkflowGraph
            {
                Id = "wf-dry-cli",
                Name = "Dry CLI Routine",
                Nodes =
                [
                    new WorkflowNode { Id = "n_start", Type = "core.start" },
                    new WorkflowNode
                    {
                        Id = "n_interact",
                        Type = "game.interactNpc",
                        Config = new Dictionary<string, WorkflowValue>
                        {
                            ["dataId"] = WorkflowValue.FromInt(1037282),
                            ["settleMs"] = WorkflowValue.FromInt(0)
                        }
                    }
                ],
                Edges =
                [
                    new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_interact", ToPort = "exec.in" }
                ]
            };
            repo.Save(wfDry);

            var dryRes = SlashCommandExecutor.ExecuteBackgroundCommand(
                SlashCommandParser.Parse("dryrun \"Dry CLI Routine\""), runner, repo, registry);
            Assert.True(dryRes.StartedWorkflow);
            Assert.Contains(dryRes.Messages, static m => !m.IsError && m.Message.Contains("Dry-Run"));

            await dryRes.RunTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Completed, runner.LatestSnapshot.Status);
            Assert.True(runner.LatestSnapshot.IsDryRun);
            Assert.Equal(0, gw.InteractCalls);
            Assert.Equal("command", runner.RecentRuns.Last().TriggerSource);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
