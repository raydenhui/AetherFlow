using System.Text.RegularExpressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

public sealed partial class WorkflowRepository
{
    private readonly string _directory;
    private readonly object _lock = new();

    public WorkflowRepository(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public IReadOnlyList<WorkflowGraph> ListAll()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            var list = new List<WorkflowGraph>();
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json").OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var wf = WorkflowJson.Deserialize<WorkflowGraph>(json);
                    if (wf is not null && !string.IsNullOrWhiteSpace(wf.Id))
                        list.Add(wf);
                }
                catch
                {
                    // Skip unreadable/corrupt files so one bad JSON never blocks other workflows.
                }
            }
            return list;
        }
    }

    public WorkflowGraph? Get(string id)
    {
        var path = GetSafePath(id);
        lock (_lock)
        {
            if (!File.Exists(path)) return null;
            return WorkflowJson.Deserialize<WorkflowGraph>(File.ReadAllText(path));
        }
    }

    public void Save(WorkflowGraph workflow)
    {
        var errors = workflow.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot save invalid workflow: " + string.Join("; ", errors));

        var path = GetSafePath(workflow.Id);
        var temp = path + ".tmp";
        var json = WorkflowJson.Serialize(workflow);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
    }

    public bool Delete(string id)
    {
        var path = GetSafePath(id);
        lock (_lock)
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    public void EnsureStarterWorkflow()
    {
        if (ListAll().Count > 0) return;
        Save(CreateStarterLeveTurnInWorkflow());
    }

    public static WorkflowGraph CreateStarterLeveTurnInWorkflow() => new()
    {
        Id = "starter-leve-turnin",
        Name = "Starter: Levequest Turn-In Micro-Loop",
        Description = "Standalone example showing While loop, NPC interaction, Leve acceptance, HQ item handover, and OnError cleanup.",
        Variables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal)
        {
            ["npcDataId"] = new() { Type = "int", Default = WorkflowValue.FromInt(1037282), Exposed = true, Label = "Levemete NPC DataId" },
            ["itemId"] = new() { Type = "int", Default = WorkflowValue.FromInt(36116), Exposed = true, Label = "HQ Turn-In Item ID" },
            ["minAllowances"] = new() { Type = "int", Default = WorkflowValue.FromInt(1), Exposed = true, Label = "Min Leve Allowances" },
            ["maxLoops"] = new() { Type = "int", Default = WorkflowValue.FromInt(5), Exposed = true, Label = "Max Turn-Ins" }
        },
        Nodes =
        [
            new WorkflowNode { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 140) },
            new WorkflowNode
            {
                Id = "n_while",
                Type = "core.while",
                Label = "Has Leves & HQ Items",
                Position = new(240, 140),
                Config = new(StringComparer.Ordinal)
                {
                    ["condition"] = WorkflowValue.FromString("leveAllowances() >= vars.minAllowances && itemCount(vars.itemId, true) >= 3"),
                    ["maxIterations"] = WorkflowValue.FromString("{{ vars.maxLoops }}")
                }
            },
            new WorkflowNode
            {
                Id = "n_npc",
                Type = "game.interactNpc",
                Label = "Talk to Levemete",
                Position = new(500, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["dataId"] = WorkflowValue.FromString("{{ vars.npcDataId }}"),
                    ["maxDistance"] = WorkflowValue.FromDouble(6.0),
                    ["dismount"] = WorkflowValue.FromBool(true),
                    ["expectedAddon"] = WorkflowValue.FromString("SelectString")
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 2, RetryDelayMs = 600 }
            },
            new WorkflowNode
            {
                Id = "n_handover",
                Type = "game.handOverItem",
                Label = "Hand Over HQ Item",
                Position = new(760, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["itemId"] = WorkflowValue.FromString("{{ vars.itemId }}"),
                    ["hqOnly"] = WorkflowValue.FromBool(true),
                    ["quantity"] = WorkflowValue.FromInt(3)
                },
                Resilience = new() { TimeoutMs = 8000, MaxRetries = 1, RetryDelayMs = 500 }
            },
            new WorkflowNode
            {
                Id = "n_complete",
                Type = "game.leveAction",
                Label = "Complete Leve",
                Position = new(1020, 60),
                Config = new(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("complete")
                }
            },
            new WorkflowNode
            {
                Id = "n_recover",
                Type = "game.closeAddons",
                Label = "OnError: Close UI",
                Position = new(640, 260),
                Config = new(StringComparer.Ordinal)
                {
                    ["addonNames"] = WorkflowValue.FromString("GuildLeve,Request,SelectString,Talk")
                }
            },
            new WorkflowNode
            {
                Id = "n_done",
                Type = "core.log",
                Label = "Log Finished",
                Position = new(240, 320),
                Config = new(StringComparer.Ordinal)
                {
                    ["level"] = WorkflowValue.FromString("INFO"),
                    ["message"] = WorkflowValue.FromString("Leve loop complete! Remaining allowances: {{ leveAllowances() }}")
                }
            }
        ],
        Edges =
        [
            new WorkflowEdge { Id = "e1", FromNode = "n_start", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e2", FromNode = "n_while", FromPort = "exec.body", ToNode = "n_npc", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e3", FromNode = "n_npc", FromPort = "exec.out", ToNode = "n_handover", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e4", FromNode = "n_handover", FromPort = "exec.out", ToNode = "n_complete", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e5", FromNode = "n_complete", FromPort = "exec.out", ToNode = "n_while", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e6", FromNode = "n_npc", FromPort = "exec.error", ToNode = "n_recover", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e7", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private string GetSafePath(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdRegex().IsMatch(id))
            throw new ArgumentException($"Invalid workflow id '{id}'. Use only letters, digits, '-' or '_'.", nameof(id));
        return Path.Combine(_directory, $"{id}.json");
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex SafeIdRegex();
}
