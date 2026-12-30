using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

public sealed record WorkflowTemplateSummary(
    string Id,
    string Name,
    string Category,
    string Description,
    int NodeCount,
    int EdgeCount,
    IReadOnlyList<string> Tags);

/// <summary>
/// Curated, validator-verified starter workflow templates using canonical namespaced expressions
/// and safe real-game settle defaults. Pure net10.0 with zero Dalamud dependencies.
/// </summary>
public static class WorkflowTemplates
{
    private sealed record TemplateEntry(
        string Id,
        string Name,
        string Category,
        string Description,
        IReadOnlyList<string> Tags,
        Func<WorkflowGraph> Factory);

    private static readonly TemplateEntry[] Entries =
    [
        new(
            Id: "leve-turnin",
            Name: "Levequest Turn-In Micro-Loop",
            Category: "Quests & Turn-In",
            Description: "Loops while leve allowances and HQ turn-in items remain: talks to the Levemete, hands over HQ items, completes turn-in, and recovers cleanly on errors.",
            Tags: ["leves", "turn-in", "loop", "hq"],
            Factory: BuildLeveTurnInTemplate),
        new(
            Id: "repeat-npc-menu",
            Name: "Repeat NPC Menu & Dialog Interaction",
            Category: "NPC & UI",
            Description: "Interacts with a target NPC for a fixed count, selects a dialogue menu option, advances talk boxes, and closes nested UI windows.",
            Tags: ["npc", "menu", "dialog", "for-loop"],
            Factory: BuildRepeatNpcMenuTemplate),
        new(
            Id: "dialog-yesno-guard",
            Name: "Safe Talk Advance + Prompt-Guarded Yes/No",
            Category: "NPC & UI",
            Description: "Advances dialogue safely, confirms a prompt-guarded SelectYesno dialog with wait polling, and waits until the character is no longer occupied.",
            Tags: ["talk", "yesno", "safety", "guard"],
            Factory: BuildDialogYesNoGuardTemplate),
        new(
            Id: "resilient-retry-pattern",
            Name: "Retry + OnError Recovery & Logging Blueprint",
            Category: "Patterns",
            Description: "Demonstrates structured retry attempts with OnError recovery, error code logging, window cleanup, and backoff delay.",
            Tags: ["resilience", "error-handling", "retry", "logging"],
            Factory: BuildResilientRetryPatternTemplate),
        new(
            Id: "subworkflow-caller",
            Name: "Reusable Sub-Workflow Blueprint",
            Category: "Patterns",
            Description: "Invokes a reusable child workflow inside a counted loop with parameterized target workflow ID and settle pacing.",
            Tags: ["subworkflow", "modular", "reusable", "batch"],
            Factory: BuildSubWorkflowCallerTemplate),
        new(
            Id: "json-batch-pipeline",
            Name: "JSON Batch Pipeline & Switch Router",
            Category: "Patterns",
            Description: "Parses a JSON array via core.transform, loops with core.forEach ($item/$index), routes tiers with core.switch, and documents stages with sticky notes.",
            Tags: ["json", "transform", "foreach", "switch", "annotations"],
            Factory: BuildJsonBatchPipelineTemplate),
        new(
            Id: "typed-subworkflow-worker",
            Name: "Typed Sub-Workflow Worker Blueprint",
            Category: "Patterns",
            Description: "Demonstrates typed input/output variable contracts, Wait for Completion presets, and structured core.return payloads on success and error paths.",
            Tags: ["subworkflow", "contract", "completion", "return"],
            Factory: BuildTypedSubWorkflowWorkerTemplate)
    ];

    private static readonly IReadOnlyList<WorkflowTemplateSummary> CachedSummaries = BuildSummaries();

    public static IReadOnlyList<WorkflowTemplateSummary> GetSummaries() => CachedSummaries;

    private static WorkflowTemplateSummary[] BuildSummaries()
    {
        var summaries = new WorkflowTemplateSummary[Entries.Length];
        for (var i = 0; i < Entries.Length; i++)
        {
            var entry = Entries[i];
            var sample = entry.Factory();
            summaries[i] = new WorkflowTemplateSummary(
                entry.Id,
                entry.Name,
                entry.Category,
                entry.Description,
                sample.Nodes.Count,
                sample.Edges.Count,
                entry.Tags);
        }
        return summaries;
    }

    public static WorkflowGraph? TryCreate(
        string templateId,
        string? idOverride = null,
        string? nameOverride = null,
        IEnumerable<string>? existingIds = null)
    {
        if (string.IsNullOrWhiteSpace(templateId))
            return null;

        var entry = Entries.FirstOrDefault(e => string.Equals(e.Id, templateId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return null;

        var graph = entry.Factory();
        var name = string.IsNullOrWhiteSpace(nameOverride) ? graph.Name : nameOverride.Trim();
        var taken = existingIds is not null
            ? new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase)
            : null;

        string targetId;
        if (!string.IsNullOrWhiteSpace(idOverride))
        {
            targetId = idOverride.Trim();
            if (!WorkflowGraph.IsValidId(targetId))
                throw new InvalidOperationException($"Invalid workflow id '{targetId}'.");
            if (taken is not null && taken.Contains(targetId))
                throw new InvalidOperationException($"Workflow '{targetId}' already exists.");
        }
        else
        {
            targetId = WorkflowGraphEditor.SlugifyId(entry.Id, taken);
        }

        return graph with
        {
            Id = targetId,
            Name = name,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static WorkflowGraph BuildLeveTurnInTemplate() => new()
    {
        Id = "leve-turnin",
        Name = "Levequest Turn-In Micro-Loop",
        Description = "Loops while leve allowances and HQ turn-in items remain, with OnError window cleanup.",
        Variables = new(StringComparer.Ordinal)
        {
            ["npcDataId"] = new() { Type = "int", Default = WorkflowValue.FromInt(1037282), Exposed = true, Label = "Levemete NPC DataId" },
            ["itemId"] = new() { Type = "int", Default = WorkflowValue.FromInt(36116), Exposed = true, Label = "Turn-In Item ID" },
            ["turnInQty"] = new() { Type = "int", Default = WorkflowValue.FromInt(3), Exposed = true, Label = "Items Per Turn-In" },
            ["maxLoops"] = new() { Type = "int", Default = WorkflowValue.FromInt(20), Exposed = true, Label = "Max Turn-Ins" }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new()
            {
                Id = "n_while",
                Type = "core.while",
                Label = "Has Allowances & HQ Items",
                Position = new(270, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["condition"] = WorkflowValue.FromString("leves.allowances >= 1 && inventory.hq(vars.itemId) >= vars.turnInQty"),
                    ["maxIterations"] = WorkflowValue.FromString("{{ vars.maxLoops }}")
                }
            },
            new()
            {
                Id = "n_npc",
                Type = "game.interactNpc",
                Label = "Talk to Levemete",
                Position = new(540, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["expectedAddon"] = WorkflowValue.FromString("SelectString"),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 2, RetryDelayMs = 600 }
            },
            new()
            {
                Id = "n_handover",
                Type = "game.handOverItem",
                Label = "Hand Over HQ Item",
                Position = new(820, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["itemId"] = WorkflowValue.FromString("{{ vars.itemId }}"),
                    ["hqOnly"] = WorkflowValue.FromBool(true),
                    ["quantity"] = WorkflowValue.FromString("{{ vars.turnInQty }}"),
                    ["settleMs"] = WorkflowValue.FromInt(600)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new()
            {
                Id = "n_complete",
                Type = "game.completeTurnIn",
                Label = "Complete Turn-In",
                Position = new(1100, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["action"] = WorkflowValue.FromString("complete"),
                    ["settleMs"] = WorkflowValue.FromInt(600)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new()
            {
                Id = "n_err_log",
                Type = "core.log",
                Label = "Log Error & Recover",
                Position = new(820, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("WARN"),
                    ["message"] = WorkflowValue.FromString("Turn-in step failed ({{ vars.lastErrorCode }}); closing menus before retry.")
                }
            },
            new()
            {
                Id = "n_err_close",
                Type = "game.closeAddons",
                Label = "Close Stuck Menus",
                Position = new(1100, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("all"),
                    ["closeNested"] = WorkflowValue.FromBool(true),
                    ["settleMs"] = WorkflowValue.FromInt(550)
                }
            },
            new()
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Finished",
                Position = new(540, 340),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Turn-in loop finished. Remaining allowances: {{ leves.allowances }}")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_npc", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_handover", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_handover", FromPort = "exec.out", ToNode = "n_complete", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_complete", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_npc", FromPort = "exec.error", ToNode = "n_err_log", ToPort = "exec.in" },
            new() { Id = "e7", FromNode = "n_handover", FromPort = "exec.error", ToNode = "n_err_log", ToPort = "exec.in" },
            new() { Id = "e8", FromNode = "n_err_log", FromPort = "exec.out", ToNode = "n_err_close", ToPort = "exec.in" },
            new() { Id = "e9", FromNode = "n_err_close", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new() { Id = "e10", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static WorkflowGraph BuildRepeatNpcMenuTemplate() => new()
    {
        Id = "repeat-npc-menu",
        Name = "Repeat NPC Menu & Dialog Interaction",
        Description = "Repeats interacting with an NPC, picking a menu entry, advancing talk boxes, and closing windows.",
        Variables = new(StringComparer.Ordinal)
        {
            ["npcDataId"] = new() { Type = "int", Default = WorkflowValue.FromInt(1037282), Exposed = true, Label = "Target NPC DataId" },
            ["menuPattern"] = new() { Type = "string", Default = WorkflowValue.FromString("Exchange|Turn in"), Exposed = true, Label = "Menu Text Pattern" },
            ["repeatCount"] = new() { Type = "int", Default = WorkflowValue.FromInt(5), Exposed = true, Label = "Repeat Count" }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new()
            {
                Id = "n_for",
                Type = "core.for",
                Label = "Repeat N Times",
                Position = new(270, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["from"] = WorkflowValue.FromInt(0),
                    ["to"] = WorkflowValue.FromString("{{ vars.repeatCount }}"),
                    ["step"] = WorkflowValue.FromInt(1),
                    ["indexVar"] = WorkflowValue.FromString("i")
                }
            },
            new()
            {
                Id = "n_npc",
                Type = "game.interactNpc",
                Label = "Interact with NPC",
                Position = new(540, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["expectedAddon"] = WorkflowValue.FromString("SelectString"),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new()
            {
                Id = "n_menu",
                Type = "game.selectMenu",
                Label = "Choose Menu Option",
                Position = new(820, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["addonName"] = WorkflowValue.FromString("auto"),
                    ["textPattern"] = WorkflowValue.FromString("{{ vars.menuPattern }}"),
                    ["fallbackIndex"] = WorkflowValue.FromInt(0),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                }
            },
            new()
            {
                Id = "n_talk",
                Type = "game.talkAdvance",
                Label = "Advance Dialogue",
                Position = new(1100, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["skipIfClosed"] = WorkflowValue.FromBool(true),
                    ["settleMs"] = WorkflowValue.FromInt(400)
                }
            },
            new()
            {
                Id = "n_close",
                Type = "game.closeAddons",
                Label = "Close Menus",
                Position = new(1360, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("all"),
                    ["closeNested"] = WorkflowValue.FromBool(true),
                    ["settleMs"] = WorkflowValue.FromInt(550)
                }
            },
            new()
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Completed",
                Position = new(540, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Finished {{ vars.repeatCount }} NPC interactions.")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_npc", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_menu", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_menu", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_talk", FromPort = "exec.out", ToNode = "n_close", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_close", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
            new() { Id = "e7", FromNode = "n_for", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static WorkflowGraph BuildDialogYesNoGuardTemplate() => new()
    {
        Id = "dialog-yesno-guard",
        Name = "Safe Talk Advance + Prompt-Guarded Yes/No",
        Description = "Advances dialogue, clicks Yes only when the prompt matches a guard string, and waits until unoccupied.",
        Variables = new(StringComparer.Ordinal)
        {
            ["promptGuard"] = new() { Type = "string", Default = WorkflowValue.FromString("Proceed"), Exposed = true, Label = "Yes/No Prompt Guard" }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new()
            {
                Id = "n_talk",
                Type = "game.talkAdvance",
                Label = "Advance Talk",
                Position = new(280, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["skipIfClosed"] = WorkflowValue.FromBool(true),
                    ["settleMs"] = WorkflowValue.FromInt(400)
                }
            },
            new()
            {
                Id = "n_yesno",
                Type = "game.selectYesNo",
                Label = "Confirm Prompt",
                Position = new(560, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["accept"] = WorkflowValue.FromBool(true),
                    ["promptContains"] = WorkflowValue.FromString("{{ vars.promptGuard }}"),
                    ["skipIfClosed"] = WorkflowValue.FromBool(true),
                    ["waitForOpenMs"] = WorkflowValue.FromInt(1500),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                }
            },
            new()
            {
                Id = "n_wait",
                Type = "core.waitUntil",
                Label = "Wait Until Free",
                Position = new(840, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["condition"] = WorkflowValue.FromString("!character.isOccupied && !ui.addonVisible(\"Talk\")"),
                    ["pollIntervalMs"] = WorkflowValue.FromInt(150)
                },
                Resilience = new() { TimeoutMs = 10000 }
            },
            new()
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Done",
                Position = new(1120, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Dialogue and confirmation completed safely.")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_talk", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_talk", FromPort = "exec.out", ToNode = "n_yesno", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_yesno", FromPort = "exec.out", ToNode = "n_wait", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_wait", FromPort = "exec.out", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static WorkflowGraph BuildResilientRetryPatternTemplate() => new()
    {
        Id = "resilient-retry-pattern",
        Name = "Retry + OnError Recovery & Logging Blueprint",
        Description = "Retries an unreliable interaction up to maxAttempts, closing stuck UI and logging errors between attempts.",
        Variables = new(StringComparer.Ordinal)
        {
            ["npcDataId"] = new() { Type = "int", Default = WorkflowValue.FromInt(1037282), Exposed = true, Label = "Target NPC DataId" },
            ["maxAttempts"] = new() { Type = "int", Default = WorkflowValue.FromInt(3), Exposed = true, Label = "Max Recovery Attempts" },
            ["attempts"] = new() { Type = "int", Default = WorkflowValue.FromInt(0), Exposed = false, Label = "Attempt Counter" }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new()
            {
                Id = "n_reset",
                Type = "core.setVariable",
                Label = "Reset Attempts",
                Position = new(260, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("attempts"),
                    ["expression"] = WorkflowValue.FromString("0")
                }
            },
            new()
            {
                Id = "n_while",
                Type = "core.while",
                Label = "Attempt Loop",
                Position = new(520, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["condition"] = WorkflowValue.FromString("vars.attempts < vars.maxAttempts"),
                    ["maxIterations"] = WorkflowValue.FromInt(10)
                }
            },
            new()
            {
                Id = "n_action",
                Type = "game.interactNpc",
                Label = "Interact (With Retries)",
                Position = new(800, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 2, RetryDelayMs = 600 }
            },
            new()
            {
                Id = "n_ok",
                Type = "core.log",
                Label = "Log Success",
                Position = new(1080, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Action succeeded on attempt {{ vars.attempts + 1 }}.")
                }
            },
            new()
            {
                Id = "n_err_log",
                Type = "core.log",
                Label = "Log Recovery",
                Position = new(800, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("WARN"),
                    ["message"] = WorkflowValue.FromString("Attempt {{ vars.attempts + 1 }} failed ({{ vars.lastErrorCode }}); resetting UI.")
                }
            },
            new()
            {
                Id = "n_close",
                Type = "game.closeAddons",
                Label = "Close Stuck UI",
                Position = new(1060, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("all"),
                    ["closeNested"] = WorkflowValue.FromBool(true),
                    ["settleMs"] = WorkflowValue.FromInt(550)
                }
            },
            new()
            {
                Id = "n_inc",
                Type = "core.setVariable",
                Label = "Increment Attempts",
                Position = new(1320, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("attempts"),
                    ["expression"] = WorkflowValue.FromString("vars.attempts + 1")
                }
            },
            new()
            {
                Id = "n_delay",
                Type = "core.delay",
                Label = "Backoff Delay",
                Position = new(1580, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["durationMs"] = WorkflowValue.FromInt(1000)
                }
            },
            new()
            {
                Id = "n_exhausted",
                Type = "core.log",
                Label = "Retries Exhausted",
                Position = new(520, 340),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("ERROR"),
                    ["message"] = WorkflowValue.FromString("Stopped after {{ vars.attempts }} failed attempts.")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_reset", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_reset", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_action", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_action", FromPort = "exec.out", ToNode = "n_ok", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_action", FromPort = "exec.error", ToNode = "n_err_log", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_err_log", FromPort = "exec.out", ToNode = "n_close", ToPort = "exec.in" },
            new() { Id = "e7", FromNode = "n_close", FromPort = "exec.out", ToNode = "n_inc", ToPort = "exec.in" },
            new() { Id = "e8", FromNode = "n_inc", FromPort = "exec.out", ToNode = "n_delay", ToPort = "exec.in" },
            new() { Id = "e9", FromNode = "n_delay", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new() { Id = "e10", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_exhausted", ToPort = "exec.in" }
        ]
    };

    private static WorkflowGraph BuildSubWorkflowCallerTemplate() => new()
    {
        Id = "subworkflow-caller",
        Name = "Reusable Sub-Workflow Blueprint",
        Description = "Calls a reusable child workflow in a counted batch loop with pacing delay.",
        Variables = new(StringComparer.Ordinal)
        {
            ["childWorkflowId"] = new() { Type = "string", Default = WorkflowValue.FromString("starter-leve-turnin"), Exposed = true, Label = "Child Workflow ID" },
            ["batchRuns"] = new() { Type = "int", Default = WorkflowValue.FromInt(3), Exposed = true, Label = "Batch Count" }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) },
            new()
            {
                Id = "n_log_begin",
                Type = "core.log",
                Label = "Log Batch Start",
                Position = new(260, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Starting {{ vars.batchRuns }} runs of {{ vars.childWorkflowId }}")
                }
            },
            new()
            {
                Id = "n_for",
                Type = "core.for",
                Label = "Batch Loop",
                Position = new(520, 120),
                Config = new(StringComparer.Ordinal)
                {
                    ["from"] = WorkflowValue.FromInt(0),
                    ["to"] = WorkflowValue.FromString("{{ vars.batchRuns }}"),
                    ["step"] = WorkflowValue.FromInt(1),
                    ["indexVar"] = WorkflowValue.FromString("batchIdx")
                }
            },
            new()
            {
                Id = "n_sub",
                Type = "core.subWorkflow",
                Label = "Run Child Workflow",
                Position = new(800, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["workflowId"] = WorkflowValue.FromString("{{ vars.childWorkflowId }}")
                },
                Resilience = new() { TimeoutMs = 60000 }
            },
            new()
            {
                Id = "n_delay",
                Type = "core.delay",
                Label = "Pace Between Runs",
                Position = new(1080, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["durationMs"] = WorkflowValue.FromInt(750)
                }
            },
            new()
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Batch Complete",
                Position = new(800, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Completed all {{ vars.batchRuns }} child workflow runs.")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_log_begin", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_log_begin", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_for", FromPort = "exec.body", ToNode = "n_sub", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_sub", FromPort = "exec.out", ToNode = "n_delay", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_delay", FromPort = "exec.out", ToNode = "n_for", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_for", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static WorkflowGraph BuildJsonBatchPipelineTemplate() => new()
    {
        Id = "json-batch-pipeline",
        Name = "JSON Batch Pipeline & Switch Router",
        Description = "Parses a JSON array via core.transform, loops with core.forEach ($item/$index), routes tiers with core.switch, and annotates each stage.",
        Variables = new(StringComparer.Ordinal)
        {
            ["rawBatchJson"] = new()
            {
                Type = "string",
                Default = WorkflowValue.FromString("[{\"name\":\"Potion\",\"tier\":\"high\"},{\"name\":\"Ether\",\"tier\":\"normal\"},{\"name\":\"Elixir\",\"tier\":\"high\"}]"),
                Exposed = true,
                Label = "Batch Items (JSON)"
            },
            ["parsedItems"] = new() { Type = "json", Default = WorkflowValue.FromJsonStrict("[]") },
            ["processedCount"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
            ["highTierCount"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) },
            ["item"] = new() { Type = "json", Default = WorkflowValue.Null },
            ["index"] = new() { Type = "int", Default = WorkflowValue.FromInt(0) }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 180) },
            new()
            {
                Id = "n_reset_total",
                Type = "core.setVariable",
                Label = "Reset Total",
                Position = new(240, 180),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("processedCount"),
                    ["expression"] = WorkflowValue.FromString("0")
                }
            },
            new()
            {
                Id = "n_reset_high",
                Type = "core.setVariable",
                Label = "Reset High-Tier",
                Position = new(460, 180),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("highTierCount"),
                    ["expression"] = WorkflowValue.FromString("0")
                }
            },
            new()
            {
                Id = "n_parse",
                Type = "core.transform",
                Label = "Parse JSON Array",
                Position = new(680, 180),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("parseJson"),
                    ["sourceExpression"] = WorkflowValue.FromString("vars.rawBatchJson"),
                    ["targetVar"] = WorkflowValue.FromString("parsedItems")
                }
            },
            new()
            {
                Id = "n_each",
                Type = "core.forEach",
                Label = "Iterate Batch Items",
                Position = new(920, 180),
                Config = new(StringComparer.Ordinal)
                {
                    ["itemsExpression"] = WorkflowValue.FromString("vars.parsedItems"),
                    ["batchSize"] = WorkflowValue.FromInt(1),
                    ["itemVar"] = WorkflowValue.FromString("item"),
                    ["indexVar"] = WorkflowValue.FromString("index"),
                    ["maxIterations"] = WorkflowValue.FromInt(100)
                }
            },
            new()
            {
                Id = "n_route",
                Type = "core.switch",
                Label = "Route By Tier",
                Position = new(1180, 100),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("value"),
                    ["valueExpression"] = WorkflowValue.FromString("$item.tier ?? 'normal'"),
                    ["caseCount"] = WorkflowValue.FromString("2"),
                    ["case1"] = WorkflowValue.FromString("'high'"),
                    ["case2"] = WorkflowValue.FromString("'normal'")
                }
            },
            new()
            {
                Id = "n_high_log",
                Type = "core.log",
                Label = "Log High-Tier",
                Position = new(1460, 20),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("High-tier item #{{ ($index ?? 0) + 1 }}: {{ $item.name ?? 'unknown' }}")
                }
            },
            new()
            {
                Id = "n_high_inc",
                Type = "core.setVariable",
                Label = "Count High-Tier",
                Position = new(1700, 20),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("highTierCount"),
                    ["expression"] = WorkflowValue.FromString("vars.highTierCount + 1")
                }
            },
            new()
            {
                Id = "n_norm_log",
                Type = "core.log",
                Label = "Log Normal-Tier",
                Position = new(1460, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Normal-tier item #{{ ($index ?? 0) + 1 }}: {{ $item.name ?? 'unknown' }}")
                }
            },
            new()
            {
                Id = "n_other_log",
                Type = "core.log",
                Label = "Log Unclassified",
                Position = new(1460, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("WARN"),
                    ["message"] = WorkflowValue.FromString("Unclassified item #{{ ($index ?? 0) + 1 }}: {{ $item.name ?? 'unknown' }}")
                }
            },
            new()
            {
                Id = "n_proc_inc",
                Type = "core.setVariable",
                Label = "Count Processed",
                Position = new(1940, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("processedCount"),
                    ["expression"] = WorkflowValue.FromString("vars.processedCount + 1")
                }
            },
            new()
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Log Summary",
                Position = new(1180, 360),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Batch finished: {{ vars.processedCount }} processed, {{ vars.highTierCount }} high-tier.")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_reset_total", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_reset_total", FromPort = "exec.out", ToNode = "n_reset_high", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_reset_high", FromPort = "exec.out", ToNode = "n_parse", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_parse", FromPort = "exec.out", ToNode = "n_each", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_each", FromPort = "exec.body", ToNode = "n_route", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_route", FromPort = "exec.case1", ToNode = "n_high_log", ToPort = "exec.in" },
            new() { Id = "e7", FromNode = "n_high_log", FromPort = "exec.out", ToNode = "n_high_inc", ToPort = "exec.in" },
            new() { Id = "e8", FromNode = "n_high_inc", FromPort = "exec.out", ToNode = "n_proc_inc", ToPort = "exec.in" },
            new() { Id = "e9", FromNode = "n_route", FromPort = "exec.case2", ToNode = "n_norm_log", ToPort = "exec.in" },
            new() { Id = "e10", FromNode = "n_norm_log", FromPort = "exec.out", ToNode = "n_proc_inc", ToPort = "exec.in" },
            new() { Id = "e11", FromNode = "n_route", FromPort = "exec.default", ToNode = "n_other_log", ToPort = "exec.in" },
            new() { Id = "e12", FromNode = "n_other_log", FromPort = "exec.out", ToNode = "n_proc_inc", ToPort = "exec.in" },
            new() { Id = "e13", FromNode = "n_proc_inc", FromPort = "exec.out", ToNode = "n_each", ToPort = "exec.in" },
            new() { Id = "e14", FromNode = "n_each", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ],
        Annotations =
        [
            new()
            {
                Id = "ann_stage_parse",
                Kind = "note",
                Title = "1. Parse Stage",
                Text = "core.transform parses rawBatchJson into parsedItems so downstream loops read typed JSON objects.",
                Position = new(640, 20),
                Width = 240,
                Height = 120,
                Color = "amber"
            },
            new()
            {
                Id = "ann_stage_route",
                Kind = "note",
                Title = "2. Loop & Route",
                Text = "core.forEach binds $item and $index per entry. core.switch dispatches high/normal tiers with a fallback branch.",
                Position = new(1150, -140),
                Width = 270,
                Height = 120,
                Color = "blue"
            }
        ]
    };

    private static WorkflowGraph BuildTypedSubWorkflowWorkerTemplate() => new()
    {
        Id = "typed-subworkflow-worker",
        Name = "Typed Sub-Workflow Worker Blueprint",
        Description = "Reusable child workflow showcasing typed input/output variable contracts, Wait for Completion presets, and structured core.return outputs.",
        Variables = new(StringComparer.Ordinal)
        {
            ["npcDataId"] = new()
            {
                Type = "int",
                Default = WorkflowValue.FromInt(1037282),
                Exposed = true,
                Label = "NPC BaseId",
                Direction = "input",
                Required = true,
                Description = "Target NPC BaseId for turn-in."
            },
            ["itemId"] = new()
            {
                Type = "int",
                Default = WorkflowValue.FromInt(36116),
                Exposed = true,
                Label = "Turn-In Item ID",
                Direction = "input",
                Required = true,
                Description = "Item ID to hand over."
            },
            ["quantity"] = new()
            {
                Type = "int",
                Default = WorkflowValue.FromInt(3),
                Exposed = true,
                Label = "Turn-In Quantity",
                Direction = "input",
                Required = false,
                Description = "Items handed over per call."
            },
            ["completed"] = new()
            {
                Type = "bool",
                Default = WorkflowValue.FromBool(false),
                Label = "Completed",
                Direction = "output",
                Description = "True when turn-in succeeded."
            },
            ["remainingAllowances"] = new()
            {
                Type = "int",
                Default = WorkflowValue.FromInt(0),
                Label = "Remaining Allowances",
                Direction = "output",
                Description = "Leve allowances observed after execution."
            }
        },
        Nodes =
        [
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 140) },
            new()
            {
                Id = "n_npc",
                Type = "game.interactNpc",
                Label = "Talk to Turn-In NPC",
                Position = new(260, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["expectedAddon"] = WorkflowValue.FromString("SelectString"),
                    ["settleMs"] = WorkflowValue.FromInt(450)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 },
                Completion = new()
                {
                    Enabled = true,
                    Preset = "addonOpened",
                    PresetTarget = "SelectString",
                    PollIntervalMs = 150,
                    TimeoutMs = 4000,
                    StableForMs = 150
                }
            },
            new()
            {
                Id = "n_handover",
                Type = "game.handOverItem",
                Label = "Hand Over Item",
                Position = new(540, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["itemId"] = WorkflowValue.FromString("{{ vars.itemId }}"),
                    ["hqOnly"] = WorkflowValue.FromBool(true),
                    ["quantity"] = WorkflowValue.FromString("{{ vars.quantity }}"),
                    ["settleMs"] = WorkflowValue.FromInt(600)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new()
            {
                Id = "n_complete",
                Type = "game.completeTurnIn",
                Label = "Complete Turn-In",
                Position = new(820, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["action"] = WorkflowValue.FromString("complete"),
                    ["settleMs"] = WorkflowValue.FromInt(600)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 },
                Completion = new()
                {
                    Enabled = true,
                    Preset = "levesDecreased",
                    PollIntervalMs = 200,
                    TimeoutMs = 5000,
                    StableForMs = 200
                }
            },
            new()
            {
                Id = "n_mark_ok",
                Type = "core.setVariable",
                Label = "Set Completed = true",
                Position = new(1100, 80),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("completed"),
                    ["expression"] = WorkflowValue.FromString("true")
                }
            },
            new()
            {
                Id = "n_save_allowances",
                Type = "core.setVariable",
                Label = "Record Allowances",
                Position = new(1340, 80),
                Config = new(StringComparer.Ordinal)
                {
                    ["name"] = WorkflowValue.FromString("remainingAllowances"),
                    ["expression"] = WorkflowValue.FromString("leves.allowances")
                }
            },
            new()
            {
                Id = "n_return_ok",
                Type = "core.return",
                Label = "Return Success",
                Position = new(1580, 80),
                Config = new(StringComparer.Ordinal)
                {
                    ["returnFields"] = WorkflowValue.FromString("{\"completed\":\"vars.completed\",\"remainingAllowances\":\"vars.remainingAllowances\"}")
                }
            },
            new()
            {
                Id = "n_return_err",
                Type = "core.return",
                Label = "Return Failure",
                Position = new(1100, 280),
                Config = new(StringComparer.Ordinal)
                {
                    ["returnFields"] = WorkflowValue.FromString("{\"completed\":\"false\",\"remainingAllowances\":\"leves.allowances\",\"errorCode\":\"vars.lastErrorCode ?? 'TURNIN_FAILED'\"}")
                }
            }
        ],
        Edges =
        [
            new() { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_npc", ToPort = "exec.in" },
            new() { Id = "e2", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_handover", ToPort = "exec.in" },
            new() { Id = "e3", FromNode = "n_handover", FromPort = "exec.out", ToNode = "n_complete", ToPort = "exec.in" },
            new() { Id = "e4", FromNode = "n_complete", FromPort = "exec.out", ToNode = "n_mark_ok", ToPort = "exec.in" },
            new() { Id = "e5", FromNode = "n_mark_ok", FromPort = "exec.out", ToNode = "n_save_allowances", ToPort = "exec.in" },
            new() { Id = "e6", FromNode = "n_save_allowances", FromPort = "exec.out", ToNode = "n_return_ok", ToPort = "exec.in" },
            new() { Id = "e7", FromNode = "n_npc", FromPort = "exec.error", ToNode = "n_return_err", ToPort = "exec.in" },
            new() { Id = "e8", FromNode = "n_handover", FromPort = "exec.error", ToNode = "n_return_err", ToPort = "exec.in" },
            new() { Id = "e9", FromNode = "n_complete", FromPort = "exec.error", ToNode = "n_return_err", ToPort = "exec.in" }
        ],
        Annotations =
        [
            new()
            {
                Id = "ann_contract",
                Kind = "note",
                Title = "Typed Contract",
                Text = "Required inputs: npcDataId, itemId. Optional: quantity. Outputs returned via core.return: completed, remainingAllowances.",
                Position = new(40, -10),
                Width = 300,
                Height = 110,
                Color = "green"
            }
        ]
    };
}
