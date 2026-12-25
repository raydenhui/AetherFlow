using System.Globalization;
using System.Text;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Runtime;

public enum SlashCommandKind
{
    ToggleHud,
    OpenHud,
    Run,
    Toggle,
    DryRun,
    Pause,
    Resume,
    Step,
    Stop,
    ToggleMiniHud,
    OpenWebStudio,
    ListWorkflows,
    Help,
    Invalid
}

public sealed record ParsedSlashCommand(
    SlashCommandKind Kind,
    string? Target = null,
    IReadOnlyDictionary<string, string>? VariableOverrides = null,
    string? ErrorMessage = null);

public enum WorkflowResolveStatus
{
    Found,
    NotFound,
    Ambiguous
}

public sealed record WorkflowResolveResult(
    WorkflowResolveStatus Status,
    WorkflowGraph? Workflow = null,
    IReadOnlyList<WorkflowGraph>? Candidates = null,
    string? ErrorMessage = null);

/// <summary>
/// Pure, deterministic parser and resolver for `/af` and `/aetherflow` slash commands.
/// Supports quoted workflow names, `key=value` variable overrides (with strict type coercion),
/// workflow ID/Name resolution with closest-match suggestions, and zero Dalamud dependencies.
/// </summary>
public static class SlashCommandParser
{
    public const string CommandHelpSummary =
        "Toggle AetherFlow Runner HUD. Subcommands: run <id|name> [k=v], toggle <id|name> [k=v], dryrun <id|name> [k=v], pause, resume, step, stop, mini, open, list, web, help";

    public static IReadOnlyList<string> HelpLines { get; } =
    [
        "/af — Toggle Runner HUD (/af open to show)",
        "/af run <id|\"name\"> [k=v ...] — Start workflow with optional variable overrides",
        "/af toggle <id|\"name\"> [k=v ...] — Stop if active, otherwise start workflow",
        "/af dryrun <id|\"name\"> [k=v ...] — Simulate workflow without clicking live UI",
        "/af pause | resume | step | stop — Control active workflow execution",
        "/af mini — Toggle compact pinned Mini-HUD overlay",
        "/af list — List saved workflows and IDs",
        "/af web — Start Web Bridge (if stopped) and open Web Studio",
        "/af help — Show this command summary"
    ];

    public static ParsedSlashCommand Parse(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
            return new ParsedSlashCommand(SlashCommandKind.ToggleHud);

        if (!TryTokenize(rawArgs, out var tokens, out var tokenError))
            return new ParsedSlashCommand(SlashCommandKind.Invalid, ErrorMessage: tokenError);

        if (tokens.Count == 0)
            return new ParsedSlashCommand(SlashCommandKind.ToggleHud);

        var verb = tokens[0].ToLowerInvariant();
        return verb switch
        {
            "open" or "hud" or "show" => new ParsedSlashCommand(SlashCommandKind.OpenHud),
            "pause" => new ParsedSlashCommand(SlashCommandKind.Pause),
            "resume" => new ParsedSlashCommand(SlashCommandKind.Resume),
            "step" => new ParsedSlashCommand(SlashCommandKind.Step),
            "stop" => new ParsedSlashCommand(SlashCommandKind.Stop),
            "mini" => new ParsedSlashCommand(SlashCommandKind.ToggleMiniHud),
            "web" => new ParsedSlashCommand(SlashCommandKind.OpenWebStudio),
            "list" => new ParsedSlashCommand(SlashCommandKind.ListWorkflows),
            "help" or "-h" or "--help" or "?" => new ParsedSlashCommand(SlashCommandKind.Help),
            "run" => ParseTargetAndOverrides(SlashCommandKind.Run, "run", tokens),
            "toggle" => ParseTargetAndOverrides(SlashCommandKind.Toggle, "toggle", tokens),
            "dryrun" or "dry-run" => ParseTargetAndOverrides(SlashCommandKind.DryRun, "dryrun", tokens),
            _ => new ParsedSlashCommand(
                SlashCommandKind.Invalid,
                ErrorMessage: $"Unknown subcommand '{tokens[0]}'. Use /af help to list commands.")
        };
    }

    /// <summary>
    /// Resolves a workflow by exact Id (case-insensitive), then exact Name (case-insensitive).
    /// Returns closest-match suggestions on NotFound or matching IDs on Ambiguous.
    /// </summary>
    public static WorkflowResolveResult ResolveWorkflow(IReadOnlyList<WorkflowGraph> workflows, string? query)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            return new WorkflowResolveResult(
                WorkflowResolveStatus.NotFound,
                ErrorMessage: "Workflow ID or name cannot be empty.");
        }

        // 1. Exact ID match (case-insensitive)
        foreach (var wf in workflows)
        {
            if (string.Equals(wf.Id, q, StringComparison.OrdinalIgnoreCase))
                return new WorkflowResolveResult(WorkflowResolveStatus.Found, Workflow: wf);
        }

        // 2. Exact Name match (case-insensitive)
        var exactNames = workflows
            .Where(w => string.Equals(w.Name.Trim(), q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (exactNames.Count == 1)
            return new WorkflowResolveResult(WorkflowResolveStatus.Found, Workflow: exactNames[0]);

        if (exactNames.Count > 1)
        {
            var idList = string.Join(", ", exactNames.Select(static w => w.Id));
            return new WorkflowResolveResult(
                WorkflowResolveStatus.Ambiguous,
                Candidates: exactNames,
                ErrorMessage: $"Ambiguous workflow name '{q}'. Use exact ID: {idList}");
        }

        // 3. Not found — suggest up to 3 closest matches (substring first, then Levenshtein <= 4)
        var suggestions = workflows
            .Select(w => (Workflow: w, Score: ScoreSuggestion(w, q)))
            .Where(static x => x.Score < int.MaxValue)
            .OrderBy(static x => x.Score)
            .ThenBy(static x => x.Workflow.Id, StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .Select(static x => x.Workflow)
            .ToList();

        var hint = suggestions.Count > 0
            ? $" Did you mean: {string.Join(", ", suggestions.Select(static w => $"{w.Id} (\"{w.Name}\")"))}?"
            : " Use /af list to view saved workflows.";

        return new WorkflowResolveResult(
            WorkflowResolveStatus.NotFound,
            Candidates: suggestions,
            ErrorMessage: $"Workflow '{q}' not found.{hint}");
    }

    /// <summary>
    /// Validates and coerces `key=value` CLI variable overrides against a workflow's declared variables.
    /// Unknown keys emit warnings and are skipped; invalid type coercions return false with a clear error.
    /// </summary>
    public static bool TryBuildVariableOverrides(
        WorkflowGraph workflow,
        IReadOnlyDictionary<string, string>? rawOverrides,
        out Dictionary<string, WorkflowValue> coercedOverrides,
        out List<string> warnings,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        coercedOverrides = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        warnings = [];
        error = null;

        if (rawOverrides is null || rawOverrides.Count == 0)
            return true;

        var ciLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in workflow.Variables.Keys)
            ciLookup.TryAdd(k, k);

        foreach (var (rawKey, rawVal) in rawOverrides)
        {
            string? canonicalKey = null;
            if (workflow.Variables.ContainsKey(rawKey))
                canonicalKey = rawKey;
            else if (ciLookup.TryGetValue(rawKey, out var matchedKey))
                canonicalKey = matchedKey;

            if (canonicalKey is null)
            {
                warnings.Add($"Unknown variable '{rawKey}' on '{workflow.Name}' — ignored.");
                continue;
            }

            var varDef = workflow.Variables[canonicalKey];
            if (!TryValidateStrictValue(rawVal, varDef.Type, out var typeErr))
            {
                error = $"Invalid value '{rawVal}' for {varDef.Type} variable '{canonicalKey}': {typeErr}";
                return false;
            }

            coercedOverrides[canonicalKey] = WorkflowGraphEditor.CoerceVariableDefault(rawVal, varDef.Type);
        }

        return true;
    }

    private static ParsedSlashCommand ParseTargetAndOverrides(SlashCommandKind kind, string verbLabel, List<string> tokens)
    {
        if (tokens.Count < 2 || string.IsNullOrWhiteSpace(tokens[1]))
        {
            return new ParsedSlashCommand(
                SlashCommandKind.Invalid,
                ErrorMessage: $"Usage: /af {verbLabel} <workflowIdOrName> [key=value ...]");
        }

        var target = tokens[1];
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 2; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            var eqIdx = tok.IndexOf('=');
            if (eqIdx <= 0)
            {
                return new ParsedSlashCommand(
                    SlashCommandKind.Invalid,
                    ErrorMessage: $"Invalid variable override '{tok}'. Expected key=value.");
            }

            var key = tok[..eqIdx].Trim();
            var value = tok[(eqIdx + 1)..];
            if (key.Length == 0)
            {
                return new ParsedSlashCommand(
                    SlashCommandKind.Invalid,
                    ErrorMessage: $"Invalid variable override '{tok}'. Variable name cannot be empty.");
            }

            overrides[key] = value;
        }

        return new ParsedSlashCommand(kind, Target: target, VariableOverrides: overrides);
    }

    private static bool TryTokenize(string input, out List<string> tokens, out string? error)
    {
        tokens = [];
        error = null;

        var current = new StringBuilder();
        var hasToken = false;
        var quote = '\0';

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];

            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < input.Length && (input[i + 1] == quote || input[i + 1] == '\\'))
                {
                    current.Append(input[++i]);
                    hasToken = true;
                }
                else if (ch == quote)
                {
                    quote = '\0';
                    hasToken = true;
                }
                else
                {
                    current.Append(ch);
                    hasToken = true;
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                hasToken = true;
                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (quote != '\0')
        {
            error = "Unterminated quote in command arguments.";
            tokens.Clear();
            return false;
        }

        if (hasToken)
            tokens.Add(current.ToString());

        return true;
    }

    private static bool TryValidateStrictValue(string raw, string type, out string? error)
    {
        error = null;
        var trimmed = (raw ?? string.Empty).Trim();
        var normalizedType = (type ?? "string").Trim().ToLowerInvariant();

        switch (normalizedType)
        {
            case "int":
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    return true;
                error = "expected an integer (e.g. 10).";
                return false;

            case "float":
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
                    return true;
                error = "expected a finite number (e.g. 5.5).";
                return false;

            case "bool":
                if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) ||
                    trimmed is "1" or "0")
                {
                    return true;
                }
                error = "expected true, false, 1, or 0.";
                return false;

            case "json":
                if (WorkflowValue.TryParseJsonStrict(trimmed, out _, out var jsonErr))
                    return true;
                error = jsonErr ?? "expected valid JSON.";
                return false;

            default:
                return true;
        }
    }

    private static int ScoreSuggestion(WorkflowGraph wf, string query)
    {
        if (wf.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (wf.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 1;

        var idDist = LevenshteinDistance(wf.Id.ToLowerInvariant(), query.ToLowerInvariant());
        var nameDist = LevenshteinDistance(wf.Name.ToLowerInvariant(), query.ToLowerInvariant());
        var best = Math.Min(idDist, nameDist);
        return best <= 4 ? 10 + best : int.MaxValue;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (Math.Abs(a.Length - b.Length) > 4) return 5;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }
}
