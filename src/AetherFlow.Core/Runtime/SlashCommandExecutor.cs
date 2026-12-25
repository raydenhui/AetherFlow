using AetherFlow.Core.Model;
using AetherFlow.Core.Storage;

namespace AetherFlow.Core.Runtime;

public sealed record SlashCommandFeedback(bool IsError, string Message);

public sealed record SlashCommandExecutionResult(
    IReadOnlyList<SlashCommandFeedback> Messages,
    bool StartedWorkflow = false,
    string? StartedWorkflowId = null,
    Task? RunTask = null);

/// <summary>
/// Off-thread execution logic for `/af` slash commands that require disk I/O, validation,
/// variable coercion, or starting a workflow. Keeps `Plugin.OnCommand` non-blocking and
/// enables 100% offline xUnit testing without Dalamud.
/// </summary>
public static class SlashCommandExecutor
{
    private const int MaxListedWorkflows = 20;

    public static SlashCommandExecutionResult ExecuteBackgroundCommand(
        ParsedSlashCommand parsed,
        WorkflowRunner runner,
        WorkflowRepository repository,
        INodeRegistry registry,
        Action<WorkflowGraph>? onWorkflowWatched = null,
        Func<WorkflowGraph, IReadOnlyDictionary<string, WorkflowValue>?, bool, string, Task>? startWorkflow = null)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(registry);

        var messages = new List<SlashCommandFeedback>();

        if (parsed.Kind == SlashCommandKind.ListWorkflows)
        {
            var all = repository.ListAll();
            if (all.Count == 0)
            {
                messages.Add(new SlashCommandFeedback(false, "No saved workflows found. Open /af to create one."));
                return new SlashCommandExecutionResult(messages);
            }

            messages.Add(new SlashCommandFeedback(false, $"Saved workflows ({all.Count}):"));
            var limit = Math.Min(all.Count, MaxListedWorkflows);
            for (var i = 0; i < limit; i++)
            {
                var w = all[i];
                messages.Add(new SlashCommandFeedback(false, $"  {w.Id} — \"{w.Name}\" ({w.Nodes.Count} nodes)"));
            }

            if (all.Count > MaxListedWorkflows)
                messages.Add(new SlashCommandFeedback(false, $"  ... and {all.Count - MaxListedWorkflows} more."));

            return new SlashCommandExecutionResult(messages);
        }

        if (parsed.Kind is not (SlashCommandKind.Run or SlashCommandKind.Toggle or SlashCommandKind.DryRun))
        {
            messages.Add(new SlashCommandFeedback(true, parsed.ErrorMessage ?? "Unsupported background command."));
            return new SlashCommandExecutionResult(messages);
        }

        var workflows = repository.ListAll();
        var resolved = SlashCommandParser.ResolveWorkflow(workflows, parsed.Target);
        if (resolved.Status != WorkflowResolveStatus.Found || resolved.Workflow is null)
        {
            messages.Add(new SlashCommandFeedback(true, resolved.ErrorMessage ?? $"Workflow '{parsed.Target}' not found."));
            return new SlashCommandExecutionResult(messages);
        }

        var wf = resolved.Workflow;
        var snap = runner.LatestSnapshot;
        var isActive = snap.Status is RunStatus.Running or RunStatus.Paused;

        if (parsed.Kind == SlashCommandKind.Toggle)
        {
            if (isActive)
            {
                if (string.Equals(snap.WorkflowId, wf.Id, StringComparison.Ordinal))
                {
                    runner.Stop($"Stopped '{wf.Name}' via /af toggle");
                    messages.Add(new SlashCommandFeedback(false, $"Stopped '{wf.Name}' ({wf.Id})."));
                    return new SlashCommandExecutionResult(messages);
                }

                messages.Add(new SlashCommandFeedback(
                    true,
                    $"Cannot toggle '{wf.Name}': workflow '{snap.WorkflowName ?? snap.WorkflowId}' is currently {snap.Status}. Use /af stop first."));
                return new SlashCommandExecutionResult(messages);
            }
        }
        else if (isActive)
        {
            messages.Add(new SlashCommandFeedback(
                true,
                $"Cannot start '{wf.Name}': workflow '{snap.WorkflowName ?? snap.WorkflowId}' is already {snap.Status}. Use /af stop first."));
            return new SlashCommandExecutionResult(messages);
        }

        if (!SlashCommandParser.TryBuildVariableOverrides(
                wf,
                parsed.VariableOverrides,
                out var coercedOverrides,
                out var warnings,
                out var coerceError))
        {
            foreach (var warning in warnings)
                messages.Add(new SlashCommandFeedback(false, $"[Warning] {warning}"));

            messages.Add(new SlashCommandFeedback(true, coerceError ?? "Invalid variable override."));
            return new SlashCommandExecutionResult(messages);
        }

        foreach (var warning in warnings)
            messages.Add(new SlashCommandFeedback(false, $"[Warning] {warning}"));

        var validationErrors = WorkflowValidator.ValidateForRun(wf, registry, repository)
            .Where(static issue => issue.Severity == ValidationSeverity.Error)
            .ToList();
        if (validationErrors.Count > 0)
        {
            messages.Add(new SlashCommandFeedback(
                true,
                $"Cannot start '{wf.Name}': {validationErrors[0].Message}"));
            return new SlashCommandExecutionResult(messages);
        }

        var isDryRun = parsed.Kind == SlashCommandKind.DryRun;
        try
        {
            onWorkflowWatched?.Invoke(wf);
            var overridesToPass = coercedOverrides.Count > 0 ? coercedOverrides : null;
            var runTask = startWorkflow is not null
                ? startWorkflow(wf, overridesToPass, isDryRun, "command")
                : StartDefault(runner, wf, overridesToPass, isDryRun);

            var overrideSummary = coercedOverrides.Count > 0
                ? $" with {coercedOverrides.Count} override(s)"
                : string.Empty;
            var actionLabel = isDryRun ? "Dry-Run" : "Started";
            messages.Add(new SlashCommandFeedback(false, $"{actionLabel}: '{wf.Name}' ({wf.Id}){overrideSummary}."));
            return new SlashCommandExecutionResult(messages, StartedWorkflow: true, StartedWorkflowId: wf.Id, RunTask: runTask);
        }
        catch (Exception ex)
        {
            messages.Add(new SlashCommandFeedback(true, $"Failed to start '{wf.Name}': {ex.Message}"));
            return new SlashCommandExecutionResult(messages);
        }
    }

    private static Task StartDefault(
        WorkflowRunner runner,
        WorkflowGraph wf,
        IReadOnlyDictionary<string, WorkflowValue>? overrides,
        bool isDryRun)
    {
        if (isDryRun)
            throw new InvalidOperationException("Dry-Run requires RunStartOptions support on WorkflowRunner.");

        return runner.StartAsync(wf, overrides, startPaused: false, triggerSource: "command");
    }
}
