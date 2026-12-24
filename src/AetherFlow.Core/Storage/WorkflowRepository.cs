using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

public enum WorkflowRepositoryChangeKind
{
    Saved,
    Deleted,
    Renamed
}

public sealed record WorkflowRepositoryChangedEventArgs(
    WorkflowRepositoryChangeKind Kind,
    string WorkflowId,
    string? PreviousWorkflowId = null);

public sealed record WorkflowLoadError(string FilePath, string Error);

public sealed record WorkflowListResult(
    IReadOnlyList<WorkflowGraph> Workflows,
    IReadOnlyList<WorkflowLoadError> Errors);

public sealed class WorkflowRepository : IWorkflowResolver
{
    private readonly string _directory;
    private readonly object _lock = new();

    public WorkflowRepository(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public event Action<WorkflowRepositoryChangedEventArgs>? Changed;

    public IReadOnlyList<WorkflowGraph> ListAll() => ListWithDiagnostics().Workflows;

    public WorkflowListResult ListWithDiagnostics()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            var list = new List<WorkflowGraph>();
            var errors = new List<WorkflowLoadError>();

            foreach (var file in Directory.EnumerateFiles(_directory, "*.json").OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var wf = WorkflowJson.Deserialize<WorkflowGraph>(json);
                    if (wf is null || string.IsNullOrWhiteSpace(wf.Id))
                    {
                        errors.Add(new WorkflowLoadError(file, "Deserialized workflow was null or missing Id."));
                        continue;
                    }

                    if (wf.UpdatedAtUtc is null)
                    {
                        var lastWrite = File.GetLastWriteTimeUtc(file);
                        wf = wf with { UpdatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(lastWrite, DateTimeKind.Utc)) };
                    }

                    list.Add(wf);
                }
                catch (Exception ex)
                {
                    // Skip unreadable/corrupt files so one bad JSON never blocks other workflows.
                    errors.Add(new WorkflowLoadError(file, ex.Message));
                }
            }

            return new WorkflowListResult(list, errors);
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
        var errors = WorkflowValidator.ValidateForSave(workflow)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot save invalid workflow: " + string.Join("; ", errors));

        var stamped = workflow with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        var path = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            WriteAtomicLocked(path, json);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, stamped.Id));
    }

    /// <summary>
    /// Creates a brand-new workflow file atomically, throwing if an existing workflow already uses the same ID.
    /// </summary>
    public WorkflowGraph CreateNew(WorkflowGraph workflow)
    {
        var errors = WorkflowValidator.ValidateForSave(workflow)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot create invalid workflow: " + string.Join("; ", errors));

        var stamped = workflow with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        var path = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (File.Exists(path))
                throw new InvalidOperationException($"Workflow '{stamped.Id}' already exists.");
            WriteAtomicLocked(path, json);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Saved, stamped.Id));
        return stamped;
    }

    /// <summary>
    /// Atomically saves an edited workflow under a new ID and removes the previous file, emitting one Renamed event.
    /// </summary>
    public WorkflowGraph SaveAndRename(string oldId, WorkflowGraph updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        var errors = WorkflowValidator.ValidateForSave(updated)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .Select(static i => i.Message)
            .ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Cannot save invalid workflow: " + string.Join("; ", errors));

        var oldPath = GetSafePath(oldId);
        var stamped = updated with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        var newPath = GetSafePath(stamped.Id);
        var json = WorkflowJson.Serialize(stamped);

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (!File.Exists(oldPath))
                throw new InvalidOperationException($"Workflow '{oldId}' not found.");

            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var samePath = string.Equals(oldPath, newPath, pathComparison);
            if (!samePath && File.Exists(newPath))
                throw new InvalidOperationException($"Workflow '{stamped.Id}' already exists.");

            WriteAtomicLocked(newPath, json);

            if (!samePath && File.Exists(oldPath))
                File.Delete(oldPath);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Renamed, stamped.Id, oldId));
        return stamped;
    }

    public WorkflowGraph Duplicate(string sourceId, string? newId = null, string? newName = null)
    {
        var existing = Get(sourceId)
            ?? throw new InvalidOperationException($"Workflow '{sourceId}' not found.");

        var allIds = ListAll().Select(static w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetId = !string.IsNullOrWhiteSpace(newId)
            ? newId.Trim()
            : WorkflowGraphEditor.SlugifyId($"{existing.Id}-copy", allIds);

        if (!WorkflowGraph.IsValidId(targetId))
            throw new InvalidOperationException($"Invalid duplicate workflow id '{targetId}'.");
        if (allIds.Contains(targetId))
            throw new InvalidOperationException($"Workflow '{targetId}' already exists.");

        var copy = WorkflowGraphEditor.Clone(existing) with
        {
            Id = targetId,
            Name = string.IsNullOrWhiteSpace(newName) ? $"{existing.Name} (Copy)" : newName.Trim(),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        Save(copy);
        return copy;
    }

    public WorkflowGraph ImportJson(string json, bool overwrite = false)
    {
        var existingIds = overwrite ? null : ListAll().Select(static w => w.Id);
        var result = WorkflowGraphEditor.ImportFromJson(json, existingIds: existingIds, overwrite: overwrite);
        if (!result.Success || result.Workflow is null)
            throw new InvalidOperationException(result.Error ?? "Failed to import workflow JSON.");

        Save(result.Workflow);
        return Get(result.Workflow.Id) ?? result.Workflow;
    }

    public string ExportJson(string id)
    {
        var wf = Get(id) ?? throw new InvalidOperationException($"Workflow '{id}' not found.");
        return WorkflowJson.Serialize(wf);
    }

    public WorkflowGraph Rename(string oldId, string newId, string? newName = null)
    {
        var oldPath = GetSafePath(oldId);
        var newPath = GetSafePath(newId);
        WorkflowGraph updated;

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            if (!File.Exists(oldPath))
                throw new InvalidOperationException($"Workflow '{oldId}' not found.");

            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var samePath = string.Equals(oldPath, newPath, pathComparison);
            if (!samePath && File.Exists(newPath))
                throw new InvalidOperationException($"Workflow '{newId}' already exists.");

            var existing = WorkflowJson.Deserialize<WorkflowGraph>(File.ReadAllText(oldPath))
                ?? throw new InvalidOperationException($"Workflow '{oldId}' could not be loaded.");

            updated = existing with
            {
                Id = newId,
                Name = string.IsNullOrWhiteSpace(newName) ? existing.Name : newName,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            var errors = WorkflowValidator.ValidateForSave(updated)
                .Where(static i => i.Severity == ValidationSeverity.Error)
                .Select(static i => i.Message)
                .ToList();
            if (errors.Count > 0)
                throw new InvalidOperationException("Cannot rename workflow: " + string.Join("; ", errors));

            var json = WorkflowJson.Serialize(updated);
            WriteAtomicLocked(newPath, json);

            if (!samePath && File.Exists(oldPath))
                File.Delete(oldPath);
        }

        RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Renamed, newId, oldId));
        return updated;
    }

    public bool Delete(string id)
    {
        var path = GetSafePath(id);
        bool deleted;
        lock (_lock)
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            deleted = true;
        }

        if (deleted)
            RaiseChanged(new WorkflowRepositoryChangedEventArgs(WorkflowRepositoryChangeKind.Deleted, id));

        return deleted;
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
            new WorkflowEdge
            {
                Id = "e5",
                FromNode = "n_complete",
                FromPort = "exec.out",
                ToNode = "n_while",
                ToPort = "exec.in",
                Routing = "step",
                LoopSide = "top",
                AboveNodes = true,
                Label = "Next Iteration"
            },
            new WorkflowEdge { Id = "e6", FromNode = "n_npc", FromPort = "exec.error", ToNode = "n_recover", ToPort = "exec.in" },
            new WorkflowEdge { Id = "e7", FromNode = "n_while", FromPort = "exec.done", ToNode = "n_done", ToPort = "exec.in" }
        ]
    };

    private static void WriteAtomicLocked(string path, string json)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private string GetSafePath(string id)
    {
        if (!WorkflowGraph.IsValidId(id))
            throw new ArgumentException($"Invalid workflow id '{id}'. Use only letters, digits, '-' or '_'.", nameof(id));
        return Path.Combine(_directory, $"{id}.json");
    }

    private void RaiseChanged(WorkflowRepositoryChangedEventArgs args)
    {
        var handlers = Changed;
        if (handlers is null) return;

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<WorkflowRepositoryChangedEventArgs>)d)(args);
            }
            catch
            {
                // Isolate subscriber failures from repository writes.
            }
        }
    }
}
