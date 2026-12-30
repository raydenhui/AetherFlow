using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class InteractNpcNodeHandler : INodeHandler
{
    public string TypeId => "game.interactNpc";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.interactNpc",
        DisplayName: "Interact NPC",
        Category: "NPC & UI",
        Description: "Targets and interacts with the nearest matching NPC by DataId, then waits for settle.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("dataId", "NPC DataId", ParameterFieldType.NpcPicker, WorkflowValue.FromInt(0), true, "Stable NPC DataId (locale-independent). Use Pick Target NPC."),
            new ParameterDefinition("maxDistance", "Max Distance (y)", ParameterFieldType.Float, WorkflowValue.FromDouble(6.0)),
            new ParameterDefinition("expectedAddon", "Expected Addon (Optional)", ParameterFieldType.AddonPicker, WorkflowValue.FromString(string.Empty), true, "Wait until this addon opens (e.g. Talk, SelectString, GuildLeve)."),
            new ParameterDefinition("settleMs", "Post-Action Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(450))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var dataId = (uint)Math.Max(0, await ctx.GetIntParamAsync("dataId", 0, ct).ConfigureAwait(false));
        if (dataId == 0)
            return NodeResult.Fault("INVALID_NPC", "NPC DataId must be greater than 0.");

        var maxDist = (float)await ctx.GetDoubleParamAsync("maxDistance", 6.0, ct).ConfigureAwait(false);
        var expectedAddon = await ctx.GetStringParamAsync("expectedAddon", string.Empty, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 450, ct).ConfigureAwait(false), 0, 10000);

        var ok = await ctx.Game.TryInteractNpcAsync(dataId, maxDist, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("NPC_INTERACT_FAILED", $"Could not interact with NPC DataId {dataId} within {maxDist:0.0}y.");

        if (!string.IsNullOrWhiteSpace(expectedAddon))
        {
            while (!await ctx.Game.IsAddonReadyAsync(expectedAddon, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
            }
        }

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["dataId"] = WorkflowValue.FromInt(dataId),
            ["expectedAddon"] = WorkflowValue.FromString(expectedAddon)
        });
    }
}

public sealed class TalkAdvanceNodeHandler : INodeHandler
{
    public const int MaxAdvances = 200;

    public string TypeId => "game.talkAdvance";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.talkAdvance",
        DisplayName: "Advance Talk Dialog",
        Category: "NPC & UI",
        Description: "Advances the Talk dialog addon until closed. Gracefully tolerates TextAdvance auto-skip.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("skipIfClosed", "Skip If Already Closed", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("settleMs", "Settle Delay (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(400))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var skipIfClosed = await ctx.GetBoolParamAsync("skipIfClosed", true, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 400, ct).ConfigureAwait(false), 50, 10000);
        var clicks = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!await ctx.Game.IsAddonReadyAsync("Talk", ct).ConfigureAwait(false))
            {
                if (clicks == 0 && !skipIfClosed)
                    return NodeResult.Fault("TALK_NOT_OPEN", "Talk addon was not visible.");
                break;
            }

            if (clicks >= MaxAdvances)
            {
                return NodeResult.Fault(
                    "TALK_LIMIT_EXCEEDED",
                    $"Talk addon remained open after {MaxAdvances} advance attempts.",
                    new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                    {
                        ["advances"] = WorkflowValue.FromInt(clicks)
                    });
            }

            await ctx.Game.AdvanceTalkAsync(skipIfClosed, ct).ConfigureAwait(false);
            clicks++;
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        }

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["advances"] = WorkflowValue.FromInt(clicks)
        });
    }
}

public sealed class SelectMenuNodeHandler : INodeHandler, INodeValidator
{
    private const int MaxLuminaSheetRefLength = 128;
    private static readonly System.Text.RegularExpressions.Regex LuminaSheetRefRegex =
        new(@"^[A-Za-z0-9_/]+:\d+(?::\d+)?$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public string TypeId => "game.selectMenu";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (node.Config.TryGetValue("addonName", out var menuAddonVal) &&
            menuAddonVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(menuAddonVal.StringValue) &&
            !menuAddonVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalizedMenuAddon = menuAddonVal.StringValue.Trim();
            if (!string.Equals(normalizedMenuAddon, "auto", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(normalizedMenuAddon, "SelectString", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(normalizedMenuAddon, "SelectIconString", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_MENU_ADDON",
                    $"Node '{node.Id}' has invalid menu addon '{menuAddonVal.StringValue}'. Use 'auto', 'SelectString', or 'SelectIconString'.",
                    NodeId: node.Id,
                    ParamKey: "addonName"));
            }
        }

        if (node.Config.TryGetValue("textPattern", out var patVal) &&
            patVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(patVal.StringValue) &&
            !patVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            try
            {
                _ = new System.Text.RegularExpressions.Regex(patVal.StringValue, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_REGEX",
                    $"Node '{node.Id}' has invalid regex pattern '{patVal.StringValue}': {ex.Message}",
                    NodeId: node.Id,
                    ParamKey: "textPattern"));
            }
        }

        if (node.Config.TryGetValue("localePatterns", out var localePatternsVal) &&
            localePatternsVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(localePatternsVal.StringValue) &&
            !localePatternsVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            foreach (var kv in ParseLocalePatterns(localePatternsVal.StringValue))
            {
                try
                {
                    _ = new System.Text.RegularExpressions.Regex(kv.Value, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                }
                catch (ArgumentException ex)
                {
                    issues.Add(new ValidationIssue(
                        ValidationSeverity.Error,
                        "INVALID_LOCALE_PATTERN",
                        $"Node '{node.Id}' has invalid regex in localePatterns[{kv.Key}]: {ex.Message}",
                        NodeId: node.Id,
                        ParamKey: "localePatterns"));
                }
            }
        }

        if (node.Config.TryGetValue("luminaSheetRef", out var sheetRefVal) &&
            sheetRefVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(sheetRefVal.StringValue) &&
            !sheetRefVal.StringValue.Contains("{{", StringComparison.Ordinal) &&
            !IsValidLuminaSheetRef(sheetRefVal.StringValue))
        {
            issues.Add(new ValidationIssue(
                ValidationSeverity.Error,
                "INVALID_LUMINA_SHEET_REF",
                $"Node '{node.Id}' has invalid luminaSheetRef '{sheetRefVal.StringValue}'. Expected 'Sheet:RowId[:ColumnIndex]' (e.g. 'Addon:1234' or 'CustomSheet:100:2').",
                NodeId: node.Id,
                ParamKey: "luminaSheetRef"));
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.selectMenu",
        DisplayName: "Select Menu Option",
        Category: "NPC & UI",
        Description: "Waits for SelectString or SelectIconString (auto-detected by default) and clicks an option by locale-safe pattern, Lumina sheet ref, regex/text match, or index fallback.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("addonName", "Menu Addon", ParameterFieldType.Select, WorkflowValue.FromString("auto"), false, "Auto detects whichever of SelectString or SelectIconString opens.",
                [
                    new("auto", "Auto (SelectString / SelectIconString)"),
                    new("SelectString", "SelectString"),
                    new("SelectIconString", "SelectIconString")
                ]),
            new ParameterDefinition("textPattern", "Text / Regex Match", ParameterFieldType.MenuPicker, WorkflowValue.FromString(string.Empty), true, "Preferred: matches button label text."),
            new ParameterDefinition("localePatterns", "Locale Patterns (optional)", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Optional per-locale overrides (newline 'lang=pattern' or JSON map, e.g. en=Tradecraft Leves\\nzh-TW=製作理符\\nja=製作稼業)."),
            new ParameterDefinition("luminaSheetRef", "Lumina Sheet Ref (optional)", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Optional 'Sheet:RowId[:ColumnIndex]' (e.g. Addon:1234 or CustomSheet:100:2) resolved to the active client's localized string."),
            new ParameterDefinition("fallbackIndex", "Fallback Index (-1 disables)", ParameterFieldType.Int, WorkflowValue.FromInt(0)),
            new ParameterDefinition("settleMs", "Post-Click Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(450))
        ],
        SupportsCompletionCondition: true);

    public static bool TryParseLuminaSheetRef(
        string? value,
        out string sheetName,
        out uint rowId,
        out int columnIndex)
    {
        sheetName = string.Empty;
        rowId = 0;
        columnIndex = 0;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length > MaxLuminaSheetRefLength || !LuminaSheetRefRegex.IsMatch(trimmed))
            return false;

        var parts = trimmed.Split(':', StringSplitOptions.None);
        if (parts.Length is < 2 or > 3 || string.IsNullOrEmpty(parts[0]))
            return false;

        if (!uint.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out rowId))
            return false;

        if (parts.Length == 3 &&
            !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out columnIndex))
        {
            return false;
        }

        sheetName = parts[0];
        return true;
    }

    public static bool IsValidLuminaSheetRef(string? value) =>
        TryParseLuminaSheetRef(value, out _, out _, out _);

    /// <summary>
    /// Parses optional localePatterns from either a JSON object map or newline-delimited "lang=pattern" lines.
    /// Keys are normalized ("zh-tw" -> "zh-TW", "zh-cn" -> "zh-CN", "ja" -> "ja", "en" -> "en") without cross-mixing locales.
    /// </summary>
    public static Dictionary<string, string> ParseLocalePatterns(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return map;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.ToString();
                        var normKey = NormalizeLocaleKey(prop.Name);
                        if (!string.IsNullOrWhiteSpace(normKey) && !string.IsNullOrWhiteSpace(val))
                            map[normKey] = val.Trim();
                    }
                    return map;
                }
            }
            catch
            {
                // Fall through to line parser if not valid JSON.
            }
        }

        foreach (var line in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = line.Trim();
            if (entry.Length == 0 || entry.StartsWith('#'))
                continue;

            var eq = entry.IndexOf('=');
            if (eq <= 0 || eq >= entry.Length - 1)
                continue;

            var key = NormalizeLocaleKey(entry[..eq]);
            var val = entry[(eq + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                map[key] = val;
        }

        return map;
    }

    public static string? ResolveEffectivePattern(
        string? textPattern,
        string? localePatternsRaw,
        string? luminaSheetRef,
        string? clientLanguage,
        Func<string, string?>? luminaResolver = null)
    {
        var localeMap = ParseLocalePatterns(localePatternsRaw);
        var normClient = NormalizeLocaleKey(clientLanguage);
        if (!string.IsNullOrWhiteSpace(normClient) &&
            localeMap.TryGetValue(normClient, out var localizedPattern) &&
            !string.IsNullOrWhiteSpace(localizedPattern))
        {
            return localizedPattern;
        }

        if (!string.IsNullOrWhiteSpace(luminaSheetRef) && luminaResolver is not null)
        {
            var resolved = luminaResolver(luminaSheetRef.Trim());
            if (!string.IsNullOrWhiteSpace(resolved))
                return System.Text.RegularExpressions.Regex.Escape(resolved.Trim());
        }

        return string.IsNullOrWhiteSpace(textPattern) ? null : textPattern;
    }

    /// <summary>
    /// Inserts or updates the pattern entry for the specified locale inside a `localePatterns` field
    /// while preserving existing entries for other locales (supports both newline `lang=pattern` and JSON map formats).
    /// </summary>
    public static string UpsertLocalePattern(string? existingRaw, string? locale, string pattern)
    {
        var normLocale = NormalizeLocaleKey(locale);
        var cleanPattern = (pattern ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normLocale) || string.IsNullOrWhiteSpace(cleanPattern))
            return existingRaw ?? string.Empty;

        var raw = (existingRaw ?? string.Empty).Trim();
        if (raw.StartsWith('{') && raw.EndsWith('}'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    var ordered = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.ToString();
                        var k = NormalizeLocaleKey(prop.Name);
                        if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(val))
                            ordered[k] = val.Trim();
                    }
                    ordered[normLocale] = cleanPattern;
                    return System.Text.Json.JsonSerializer.Serialize(ordered);
                }
            }
            catch
            {
                // Fall through to newline format if not valid JSON.
            }
        }

        var lines = new List<string>();
        var updated = false;
        if (raw.Length > 0)
        {
            foreach (var rawLine in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                if (!line.StartsWith('#'))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        var key = NormalizeLocaleKey(line[..eq]);
                        if (string.Equals(key, normLocale, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!updated)
                            {
                                lines.Add($"{normLocale}={cleanPattern}");
                                updated = true;
                            }
                            continue;
                        }
                    }
                }

                lines.Add(line);
            }
        }

        if (!updated)
            lines.Add($"{normLocale}={cleanPattern}");

        return string.Join("\n", lines);
    }

    private static string NormalizeLocaleKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var clean = raw.Trim().Replace('_', '-');
        return clean.ToLowerInvariant() switch
        {
            "en" or "en-us" or "en-gb" or "english" => "en",
            "ja" or "ja-jp" or "japanese" => "ja",
            "de" or "de-de" or "german" => "de",
            "fr" or "fr-fr" or "french" => "fr",
            "zh-tw" or "zh-hant" or "zh-hk" or "zh-mo" or "chinesetraditional" => "zh-TW",
            "zh-cn" or "zh-hans" or "zh-sg" or "chinesesimplified" => "zh-CN",
            _ => clean
        };
    }

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var addonName = (await ctx.GetStringParamAsync("addonName", "auto", ct).ConfigureAwait(false)).Trim();
        var textPattern = await ctx.GetStringParamAsync("textPattern", string.Empty, ct).ConfigureAwait(false);
        var localePatternsRaw = await ctx.GetStringParamAsync("localePatterns", string.Empty, ct).ConfigureAwait(false);
        var luminaSheetRef = await ctx.GetStringParamAsync("luminaSheetRef", string.Empty, ct).ConfigureAwait(false);
        var fallbackIdx = (int)await ctx.GetIntParamAsync("fallbackIndex", 0, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 450, ct).ConfigureAwait(false), 0, 10000);

        var effectivePattern = ResolveEffectivePattern(
            textPattern,
            localePatternsRaw,
            luminaSheetRef,
            ctx.Game.LatestSnapshot.ClientLanguage,
            ctx.Game.ResolveLuminaSheetRef);

        string resolvedAddon;
        if (string.IsNullOrWhiteSpace(addonName) || string.Equals(addonName, "auto", StringComparison.OrdinalIgnoreCase))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (await ctx.Game.IsAddonReadyAsync("SelectString", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "SelectString";
                    break;
                }
                if (await ctx.Game.IsAddonReadyAsync("SelectIconString", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "SelectIconString";
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
            }
        }
        else if (string.Equals(addonName, "SelectString", StringComparison.OrdinalIgnoreCase))
        {
            resolvedAddon = "SelectString";
            while (!await ctx.Game.IsAddonReadyAsync(resolvedAddon, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
            }
        }
        else if (string.Equals(addonName, "SelectIconString", StringComparison.OrdinalIgnoreCase))
        {
            resolvedAddon = "SelectIconString";
            while (!await ctx.Game.IsAddonReadyAsync(resolvedAddon, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
            }
        }
        else
        {
            return NodeResult.Fault(
                "MENU_SELECT_FAILED",
                $"Unsupported menu addon '{addonName}'. Use 'auto', 'SelectString', or 'SelectIconString'.");
        }

        var result = await ctx.Game.SelectMenuAsync(
            resolvedAddon,
            effectivePattern,
            fallbackIdx >= 0 ? fallbackIdx : null,
            ct).ConfigureAwait(false);

        if (!result.Success)
            return NodeResult.Fault("MENU_SELECT_FAILED", result.Error ?? $"Failed to select menu item in '{resolvedAddon}'.");

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["addonName"] = WorkflowValue.FromString(resolvedAddon),
            ["matchedText"] = WorkflowValue.FromString(result.MatchedText ?? string.Empty),
            ["matchedIndex"] = WorkflowValue.FromInt(result.MatchedIndex)
        });
    }
}

public sealed class SelectYesNoNodeHandler : INodeHandler
{
    public string TypeId => "game.selectYesNo";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.selectYesNo",
        DisplayName: "Confirm Yes / No",
        Category: "NPC & UI",
        Description: "Clicks Yes or No on SelectYesno (tolerates YesAlready auto-confirm).",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("accept", "Click Yes (false = No)", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("promptContains", "Prompt Guard (Optional)", ParameterFieldType.String, WorkflowValue.FromString(string.Empty)),
            new ParameterDefinition("skipIfClosed", "Skip If Already Closed", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("waitForOpenMs", "Wait For Open (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(0), true, "Optional time to poll for SelectYesno to open before clicking or skipping (0 = check immediately)."),
            new ParameterDefinition("settleMs", "Post-Click Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(450))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var accept = await ctx.GetBoolParamAsync("accept", true, ct).ConfigureAwait(false);
        var promptContains = await ctx.GetStringParamAsync("promptContains", string.Empty, ct).ConfigureAwait(false);
        var skipIfClosed = await ctx.GetBoolParamAsync("skipIfClosed", true, ct).ConfigureAwait(false);
        var waitForOpenMs = Math.Clamp((int)await ctx.GetIntParamAsync("waitForOpenMs", 0, ct).ConfigureAwait(false), 0, 10000);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 450, ct).ConfigureAwait(false), 0, 10000);

        if (waitForOpenMs > 0)
        {
            var waitStartTs = ctx.Time.GetTimestamp();
            while (!await ctx.Game.IsAddonReadyAsync("SelectYesno", ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var elapsedMs = ctx.Time.GetElapsedTime(waitStartTs).TotalMilliseconds;
                if (elapsedMs >= waitForOpenMs)
                    break;
                var delayMs = Math.Min(80, Math.Max(1, (int)Math.Ceiling(waitForOpenMs - elapsedMs)));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ctx.Time, ct).ConfigureAwait(false);
            }
        }

        var ok = await ctx.Game.SelectYesNoAsync(accept, string.IsNullOrWhiteSpace(promptContains) ? null : promptContains, skipIfClosed, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("YESNO_FAILED", "SelectYesno prompt did not match or was not open.");

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["accepted"] = WorkflowValue.FromBool(accept)
        });
    }
}

public sealed class LeveActionNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "game.leveAction";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (node.Config.TryGetValue("mode", out var legacyModeVal) &&
            legacyModeVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(legacyModeVal.StringValue) &&
            !legacyModeVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalized = legacyModeVal.StringValue.Trim().ToLowerInvariant();
            if (normalized == "complete")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "DEPRECATED_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' uses deprecated game.leveAction mode 'complete'. Replace it with 'Complete Turn-In' (game.completeTurnIn).",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
            else if (normalized == "close")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Warning,
                    "DEPRECATED_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' uses deprecated game.leveAction mode 'close'. Replace it with 'Close Windows' (game.closeAddons).",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
            else if (normalized != "accept")
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_LEVE_ACTION_MODE",
                    $"Node '{node.Id}' has unsupported legacy mode '{legacyModeVal.StringValue}'. Remove 'mode' or use 'Complete Turn-In' / 'Close Windows'.",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.leveAction",
        DisplayName: "Accept Leve",
        Category: "Quests & Turn-In",
        Description: "Waits for GuildLeve and accepts a levequest by ID or title.",
        AccentColor: "#14b8a6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("leveId", "Leve ID (Optional)", ParameterFieldType.LevePicker, WorkflowValue.FromInt(0), true, "Levequest ID to accept (0 matches by Title Substring or first open entry)."),
            new ParameterDefinition("titleContains", "Title Substring", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Optional leve title substring filter."),
            new ParameterDefinition("settleMs", "Post-Action Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(550))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var leveId = (uint)Math.Max(0, await ctx.GetIntParamAsync("leveId", 0, ct).ConfigureAwait(false));
        var title = await ctx.GetStringParamAsync("titleContains", string.Empty, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 550, ct).ConfigureAwait(false), 0, 10000);

        // Preserve backward compatibility for saved workflows still carrying legacy mode='complete' or 'close'.
        if (ctx.Node.Config.ContainsKey("mode"))
        {
            var legacyMode = (await ctx.GetStringParamAsync("mode", "accept", ct).ConfigureAwait(false)).Trim().ToLowerInvariant();
            if (legacyMode == "complete")
            {
                ctx.Log("WARN", "Deprecated game.leveAction mode 'complete'. Replace this node with 'Complete Turn-In' (game.completeTurnIn).");
                while (!await ctx.Game.IsAddonReadyAsync("JournalResult", ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
                }

                var completed = await ctx.Game.JournalActionAsync("complete", ct).ConfigureAwait(false);
                if (!completed)
                    return NodeResult.Fault("LEVE_ACTION_FAILED", "Legacy leve complete action failed on JournalResult.");

                if (settleMs > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

                return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("complete"),
                    ["leveId"] = WorkflowValue.FromInt(leveId)
                });
            }

            if (legacyMode == "close")
            {
                ctx.Log("WARN", "Deprecated game.leveAction mode 'close'. Replace this node with 'Close Windows' (game.closeAddons).");
                var (closedCount, passes) = await CloseAddonsNodeHandler.ExecuteCloseLoopAsync(
                    ctx,
                    CloseAddonsNodeHandler.DefaultCloseableAddons,
                    closeNested: true,
                    settleMs,
                    ct).ConfigureAwait(false);

                return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["mode"] = WorkflowValue.FromString("close"),
                    ["leveId"] = WorkflowValue.FromInt(leveId),
                    ["closedCount"] = WorkflowValue.FromInt(closedCount),
                    ["passes"] = WorkflowValue.FromInt(passes)
                });
            }

            if (legacyMode.Length > 0 && legacyMode != "accept")
                return NodeResult.Fault("LEVE_ACTION_FAILED", $"Unsupported legacy leveAction mode '{legacyMode}'.");
        }

        while (!await ctx.Game.IsAddonReadyAsync("GuildLeve", ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
        }

        var ok = await ctx.Game.LeveActionAsync("accept", leveId, string.IsNullOrWhiteSpace(title) ? null : title, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("LEVE_ACTION_FAILED", $"Failed to accept leve in GuildLeve (leveId={leveId}, title='{title}').");

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["mode"] = WorkflowValue.FromString("accept"),
            ["leveId"] = WorkflowValue.FromInt(leveId)
        });
    }

    /// <summary>
    /// Matches the first open (non-accepted) GuildLeve entry whose localized title contains
    /// <paramref name="titleContains"/> (case-insensitive). Returns false when no entry matches.
    /// </summary>
    public static bool TryMatchOpenLeveId(
        IReadOnlyList<CapturedLeveEntry>? entries,
        string? titleContains,
        out uint matchedLeveId)
    {
        if (string.IsNullOrWhiteSpace(titleContains))
        {
            matchedLeveId = 0;
            return false;
        }

        return GuildLeveEntryResolver.TrySelectAcceptLeveId(entries, titleContains, out matchedLeveId);
    }
}

public sealed class CompleteTurnInNodeHandler : INodeHandler, INodeValidator
{
    public string TypeId => "game.completeTurnIn";

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (node.Config.TryGetValue("action", out var journalActionVal) &&
            journalActionVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(journalActionVal.StringValue) &&
            !journalActionVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalizedAction = journalActionVal.StringValue.Trim().ToLowerInvariant();
            if (normalizedAction is not ("complete" or "accept" or "decline"))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_JOURNAL_ACTION",
                    $"Node '{node.Id}' has invalid action '{journalActionVal.StringValue}'. Use 'complete', 'accept', or 'decline'.",
                    NodeId: node.Id,
                    ParamKey: "action"));
            }
        }
    }

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.completeTurnIn",
        DisplayName: "Complete Turn-In",
        Category: "Quests & Turn-In",
        Description: "Waits for JournalResult or JournalAccept and clicks Complete, Accept, or Decline.",
        AccentColor: "#14b8a6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("action", "Window Action", ParameterFieldType.Select, WorkflowValue.FromString("complete"), false, "Button to click on the quest or turn-in reward window.",
                [
                    new("complete", "Complete Turn-In (JournalResult)"),
                    new("accept", "Accept Quest (JournalAccept)"),
                    new("decline", "Decline (JournalResult / JournalAccept)")
                ]),
            new ParameterDefinition("settleMs", "Post-Action Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(600))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var action = (await ctx.GetStringParamAsync("action", "complete", ct).ConfigureAwait(false)).Trim().ToLowerInvariant();
        if (action is not ("complete" or "accept" or "decline"))
            return NodeResult.Fault("JOURNAL_ACTION_FAILED", $"Unsupported journal action '{action}'. Use 'complete', 'accept', or 'decline'.");

        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 600, ct).ConfigureAwait(false), 0, 10000);

        string resolvedAddon;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (action == "complete")
            {
                if (await ctx.Game.IsAddonReadyAsync("JournalResult", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "JournalResult";
                    break;
                }
            }
            else if (action == "accept")
            {
                if (await ctx.Game.IsAddonReadyAsync("JournalAccept", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "JournalAccept";
                    break;
                }
            }
            else
            {
                if (await ctx.Game.IsAddonReadyAsync("JournalResult", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "JournalResult";
                    break;
                }
                if (await ctx.Game.IsAddonReadyAsync("JournalAccept", ct).ConfigureAwait(false))
                {
                    resolvedAddon = "JournalAccept";
                    break;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
        }

        var ok = await ctx.Game.JournalActionAsync(action, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("JOURNAL_ACTION_FAILED", $"Failed to execute '{action}' on {resolvedAddon}.");

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["action"] = WorkflowValue.FromString(action),
            ["addon"] = WorkflowValue.FromString(resolvedAddon)
        });
    }
}

public sealed class HandOverItemNodeHandler : INodeHandler
{
    public string TypeId => "game.handOverItem";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.handOverItem",
        DisplayName: "Hand Over Item (Request)",
        Category: "Quests & Turn-In",
        Description: "Places matching HQ/NQ items into the Request turn-in addon and clicks Hand Over.",
        AccentColor: "#14b8a6",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("itemId", "Item ID", ParameterFieldType.ItemPicker, WorkflowValue.FromInt(0)),
            new ParameterDefinition("hqOnly", "Require HQ", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("quantity", "Quantity", ParameterFieldType.Int, WorkflowValue.FromInt(1)),
            new ParameterDefinition("settleMs", "Post-Handover Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(600))
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var itemId = (uint)Math.Max(0, await ctx.GetIntParamAsync("itemId", 0, ct).ConfigureAwait(false));
        var hqOnly = await ctx.GetBoolParamAsync("hqOnly", true, ct).ConfigureAwait(false);
        var qty = Math.Max(1, (int)await ctx.GetIntParamAsync("quantity", 1, ct).ConfigureAwait(false));
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 600, ct).ConfigureAwait(false), 0, 10000);

        while (!await ctx.Game.IsAddonReadyAsync("Request", ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
        }

        if (itemId > 0)
        {
            var available = await ctx.Game.GetItemCountAsync(itemId, hqOnly, ct).ConfigureAwait(false);
            if (available < qty)
            {
                var qualityLabel = hqOnly ? "HQ " : string.Empty;
                return NodeResult.Fault(
                    "HANDOVER_FAILED",
                    $"Not enough {qualityLabel}items in inventory for item {itemId} (need {qty}, have {available}).");
            }
        }

        var ok = await ctx.Game.HandOverItemAsync(itemId, hqOnly, qty, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("HANDOVER_FAILED", $"Failed to hand over item {itemId} (hqOnly={hqOnly}, qty={qty}).");

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["itemId"] = WorkflowValue.FromInt(itemId),
            ["quantity"] = WorkflowValue.FromInt(qty)
        });
    }
}

public sealed class CloseAddonsNodeHandler : INodeHandler, INodeValidator
{
    public const int MaxClosePasses = 12;

    public void Validate(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
        => ValidateParameters(node, context, issues);

    internal static void ValidateParameters(WorkflowNode node, NodeValidationContext context, List<ValidationIssue> issues)
    {
        if (node.Config.TryGetValue("mode", out var closeModeVal) &&
            closeModeVal.Kind == WorkflowValueKind.String &&
            !string.IsNullOrWhiteSpace(closeModeVal.StringValue) &&
            !closeModeVal.StringValue.Contains("{{", StringComparison.Ordinal))
        {
            var normalizedClose = closeModeVal.StringValue.Trim().ToLowerInvariant();
            if (normalizedClose is not ("all" or "specific"))
            {
                issues.Add(new ValidationIssue(
                    ValidationSeverity.Error,
                    "INVALID_CLOSE_MODE",
                    $"Node '{node.Id}' has invalid close mode '{closeModeVal.StringValue}'. Use 'all' or 'specific'.",
                    NodeId: node.Id,
                    ParamKey: "mode"));
            }
        }
    }

    /// <summary>
    /// Modal confirmations and child windows come before parent selection menus so cascading closes exit cleanly.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultCloseableAddons =
    [
        "SelectYesno",
        "GuildLeve",
        "JournalResult",
        "JournalAccept",
        "Request",
        "SelectString",
        "SelectIconString",
        "Shop",
        "GrandCompanySupplyList",
        "Talk"
    ];

    public string TypeId => "game.closeAddons";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.closeAddons",
        DisplayName: "Close Windows",
        Category: "NPC & UI",
        Description: "Closes open NPC/UI windows, including nested parent prompts (such as GuildLeve returning to SelectString).",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("mode", "Close Mode", ParameterFieldType.Select, WorkflowValue.FromString("all"), false, "Close every open NPC/UI window or only specific addon names.",
                [
                    new("all", "Close All Windows (Exit Menus)"),
                    new("specific", "Close Specific Window(s)")
                ]),
            new ParameterDefinition(
                "addonNames",
                "Window Names (comma-separated)",
                ParameterFieldType.AddonPicker,
                WorkflowValue.FromString("GuildLeve,Request,SelectString,Talk"),
                true,
                "Comma-separated UI addon names to close.",
                VisibleWhen: new ParameterCondition("mode", ["specific"])),
            new ParameterDefinition("closeNested", "Close Nested Parent Menus", ParameterFieldType.Bool, WorkflowValue.FromBool(true), true, "Wait briefly and close parent prompts that reopen (e.g. GuildLeve returning to SelectString)."),
            new ParameterDefinition("settleMs", "Quiet Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(550), true, "How long windows must stay closed before continuing.")
        ],
        SupportsCompletionCondition: true);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        // Legacy workflows without an explicit 'mode' key keep closing their listed addonNames.
        string mode;
        if (!ctx.Node.Config.ContainsKey("mode") && ctx.Node.Config.ContainsKey("addonNames"))
        {
            mode = "specific";
        }
        else
        {
            mode = (await ctx.GetStringParamAsync("mode", "all", ct).ConfigureAwait(false)).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(mode))
                mode = "all";
            else if (mode is not ("all" or "specific"))
            {
                ctx.Log("WARN", $"Unknown Close Windows mode '{mode}'; falling back to 'all'.");
                mode = "all";
            }
        }

        IReadOnlyList<string> names;
        if (mode == "all")
        {
            names = DefaultCloseableAddons;
        }
        else
        {
            var raw = await ctx.GetStringParamAsync("addonNames", string.Empty, ct).ConfigureAwait(false);
            names = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var closeNested = await ctx.GetBoolParamAsync("closeNested", true, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 550, ct).ConfigureAwait(false), 0, 10000);

        var (closed, passes) = await ExecuteCloseLoopAsync(ctx, names, closeNested, settleMs, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["closedCount"] = WorkflowValue.FromInt(closed),
            ["passes"] = WorkflowValue.FromInt(passes),
            ["mode"] = WorkflowValue.FromString(mode)
        });
    }

    internal static async Task<(int TotalClosed, int Passes)> ExecuteCloseLoopAsync(
        NodeExecutionContext ctx,
        IReadOnlyList<string> targetNames,
        bool closeNested,
        int settleMs,
        CancellationToken ct)
    {
        const int PollStepMs = 80;

        if (targetNames.Count == 0)
            return (0, 0);

        var totalClosed = await ctx.Game.CloseAddonsAsync(targetNames, ct).ConfigureAwait(false);
        var passes = 1;

        if (totalClosed == 0)
            return (0, passes);

        if (!closeNested)
        {
            if (settleMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
            return (totalClosed, passes);
        }

        if (settleMs <= 0)
            return (totalClosed, passes);

        var quietElapsedMs = 0;
        while (quietElapsedMs < settleMs && passes < MaxClosePasses)
        {
            ct.ThrowIfCancellationRequested();
            var step = Math.Min(PollStepMs, settleMs - quietElapsedMs);
            await Task.Delay(TimeSpan.FromMilliseconds(step), ctx.Time, ct).ConfigureAwait(false);
            quietElapsedMs += step;

            var moreClosed = await ctx.Game.CloseAddonsAsync(targetNames, ct).ConfigureAwait(false);
            if (moreClosed > 0)
            {
                totalClosed += moreClosed;
                passes++;
                quietElapsedMs = 0;
            }
        }

        return (totalClosed, passes);
    }
}
