using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

public sealed record PackManifest
{
    public const int CurrentPackSchemaVersion = 1;
    public const int MaxNodesPerPack = 100;
    public const int MinPollIntervalMs = 50;
    public const int MaxPollIntervalMs = 5000;
    public const int MinStatePollIntervalMs = 250;

    public int PackSchemaVersion { get; init; } = CurrentPackSchemaVersion;
    public string PackId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = "1.0.0";
    public string? RequiredPlugin { get; init; }
    public string? Category { get; init; }
    public string? AccentColor { get; init; }
    public List<PackNodeManifest> Nodes { get; init; } = [];
    public List<PackStateProviderManifest> StateProviders { get; init; } = [];
}

public sealed record PackPortManifest
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
}

public sealed record PackParameterManifest
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string FieldType { get; init; } = "String";
    public WorkflowValue DefaultValue { get; init; } = WorkflowValue.Null;
    public bool AllowExpression { get; init; } = true;
    public string? Description { get; init; }
    public string? HelpText { get; init; }
    public List<string>? Options { get; init; }
    public ParameterCondition? VisibleWhen { get; init; }
}

public sealed record PackNodeManifest
{
    public string TypeId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? AccentColor { get; init; }
    public List<PackPortManifest> ExecInputs { get; init; } = [];
    public List<PackPortManifest> ExecOutputs { get; init; } = [];
    public List<PackParameterManifest> Parameters { get; init; } = [];
    public PackIpcManifest? Ipc { get; init; }
}

public sealed record PackIpcManifest
{
    public string Mode { get; init; } = "call";
    public string Gate { get; init; } = string.Empty;
    public bool MainThread { get; init; } = true;
    public List<PackIpcArgManifest> Args { get; init; } = [];
    public string ReturnType { get; init; } = "void";
    public string? OutputKey { get; init; }
    public PackIpcPollManifest? Poll { get; init; }
    public string? CancelGate { get; init; }
    public bool? CancelMainThread { get; init; }
}

public sealed record PackIpcArgManifest
{
    public string ClrType { get; init; } = "string";
    public string? Param { get; init; }
    public WorkflowValue? Const { get; init; }
    public WorkflowValue? X { get; init; }
    public WorkflowValue? Y { get; init; }
    public WorkflowValue? Z { get; init; }
}

public sealed record PackIpcPollManifest
{
    public string? WhenParamTrue { get; init; }
    public string Gate { get; init; } = string.Empty;
    public bool MainThread { get; init; } = true;
    public List<PackIpcArgManifest> Args { get; init; } = [];
    public string ReturnType { get; init; } = "bool";
    public WorkflowValue UntilEquals { get; init; } = WorkflowValue.FromBool(false);
    public int IntervalMs { get; init; } = 150;
}

public sealed record PackStateProviderManifest
{
    public string Namespace { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public int PollIntervalMs { get; init; } = 500;
    public List<PackStateFieldManifest> Fields { get; init; } = [];
}

public sealed record PackStateFieldManifest
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Gate { get; init; } = string.Empty;
    public bool MainThread { get; init; } = true;
    public string ReturnType { get; init; } = "bool";
    public WorkflowValue DefaultValue { get; init; } = WorkflowValue.Null;
    public string? Description { get; init; }
}

public sealed record PackStatePollSpec(
    string PackId,
    string NamespaceId,
    string? RequiredPlugin,
    int PollIntervalMs,
    IReadOnlyList<PackStateFieldManifest> Fields);

/// <summary>
/// Pure-Core validator and CLR wire-type coercer for Tier 1 <c>*.pack.json</c> manifests.
/// </summary>
public static partial class PackManifestValidator
{
    public static readonly IReadOnlySet<string> SupportedClrTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "void", "bool", "int", "uint", "long", "float", "double", "string", "vec3", "json"
    };

    public static IReadOnlyList<string> Validate(PackManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var errors = new List<string>();

        if (manifest.PackSchemaVersion != PackManifest.CurrentPackSchemaVersion)
            errors.Add($"Unsupported packSchemaVersion '{manifest.PackSchemaVersion}' (expected {PackManifest.CurrentPackSchemaVersion}).");

        var packId = (manifest.PackId ?? string.Empty).Trim();
        if (packId.Length == 0 || !PackIdRegex().IsMatch(packId))
            errors.Add($"Invalid packId '{manifest.PackId}'. Use 1-48 lowercase letters, digits, '-' or '_'.");

        if (string.IsNullOrWhiteSpace(manifest.Name))
            errors.Add("Pack 'name' cannot be empty.");

        if (!string.IsNullOrWhiteSpace(manifest.AccentColor) && !HexColorRegex().IsMatch(manifest.AccentColor.Trim()))
            errors.Add($"Pack accentColor '{manifest.AccentColor}' must be a 6-digit hex color like '#06b6d4'.");

        var nodes = manifest.Nodes ?? [];
        var stateProviders = manifest.StateProviders ?? [];

        if (nodes.Count == 0 && stateProviders.Count == 0)
            errors.Add("Pack must declare at least one node or stateProvider.");

        if (nodes.Count > PackManifest.MaxNodesPerPack)
            errors.Add($"Pack declares {nodes.Count} nodes (maximum is {PackManifest.MaxNodesPerPack}).");

        var expectedPrefix = $"pack.{packId}.";
        var seenNodeTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node is null)
            {
                errors.Add("Pack contains a null node entry.");
                continue;
            }

            var typeId = (node.TypeId ?? string.Empty).Trim();
            if (typeId.StartsWith("core.", StringComparison.OrdinalIgnoreCase) ||
                typeId.StartsWith("game.", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Pack node '{typeId}' cannot use reserved 'core.*' or 'game.*' prefix.");
            }
            else if (packId.Length > 0 && !typeId.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                errors.Add($"Pack node '{typeId}' must start with '{expectedPrefix}'.");
            }
            else if (packId.Length > 0)
            {
                var suffix = typeId[expectedPrefix.Length..];
                if (suffix.Length == 0 || !NodeSuffixRegex().IsMatch(suffix))
                    errors.Add($"Pack node '{typeId}' has an invalid node identifier suffix '{suffix}'.");
            }

            if (typeId.Length > 0 && !seenNodeTypes.Add(typeId))
                errors.Add($"Duplicate node typeId '{typeId}' in pack '{packId}'.");

            if (string.IsNullOrWhiteSpace(node.DisplayName))
                errors.Add($"Pack node '{typeId}' must have a non-empty displayName.");

            if (!string.IsNullOrWhiteSpace(node.AccentColor) && !HexColorRegex().IsMatch(node.AccentColor.Trim()))
                errors.Add($"Pack node '{typeId}' accentColor '{node.AccentColor}' must be a 6-digit hex color like '#06b6d4'.");

            ValidatePorts(node.ExecInputs, $"node '{typeId}' execInputs", errors);
            ValidatePorts(node.ExecOutputs, $"node '{typeId}' execOutputs", errors);

            var parameters = node.Parameters ?? [];
            var seenParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in parameters)
            {
                if (p is null)
                {
                    errors.Add($"Pack node '{typeId}' contains a null parameter entry.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(p.Key))
                    errors.Add($"Pack node '{typeId}' has a parameter with an empty key.");
                else if (!seenParams.Add(p.Key))
                    errors.Add($"Pack node '{typeId}' has duplicate parameter key '{p.Key}'.");

                if (!TryParseFieldType(p.FieldType, out var parsedFieldType))
                {
                    errors.Add($"Pack node '{typeId}' parameter '{p.Key}' has unknown fieldType '{p.FieldType}'.");
                }
                else if (parsedFieldType == ParameterFieldType.Select && (p.Options is null || p.Options.Count == 0))
                {
                    errors.Add($"Pack node '{typeId}' Select parameter '{p.Key}' must declare at least one option.");
                }
            }

            foreach (var p in parameters)
            {
                if (p?.VisibleWhen is null)
                    continue;

                if (string.IsNullOrWhiteSpace(p.VisibleWhen.ParamKey))
                    errors.Add($"Pack node '{typeId}' parameter '{p.Key}' visibleWhen.paramKey cannot be empty.");
                else if (!seenParams.Contains(p.VisibleWhen.ParamKey))
                    errors.Add($"Pack node '{typeId}' parameter '{p.Key}' visibleWhen references unknown parameter '{p.VisibleWhen.ParamKey}'.");

                if (p.VisibleWhen.Values is null || p.VisibleWhen.Values.Count == 0)
                    errors.Add($"Pack node '{typeId}' parameter '{p.Key}' visibleWhen.values cannot be empty.");
            }

            if (node.Ipc is null)
            {
                errors.Add($"Pack node '{typeId}' must define an 'ipc' binding.");
                continue;
            }

            var mode = (node.Ipc.Mode ?? string.Empty).Trim();
            if (!string.Equals(mode, "call", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mode, "startAndPoll", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Pack node '{typeId}' has unsupported ipc.mode '{node.Ipc.Mode}' (expected 'call' or 'startAndPoll').");
            }

            if (string.IsNullOrWhiteSpace(node.Ipc.Gate))
                errors.Add($"Pack node '{typeId}' must specify a non-empty ipc.gate.");

            if (!SupportedClrTypes.Contains(node.Ipc.ReturnType ?? string.Empty))
                errors.Add($"Pack node '{typeId}' has unsupported ipc.returnType '{node.Ipc.ReturnType}'.");

            var ipcArgs = node.Ipc.Args ?? [];
            if (ipcArgs.Count > 8)
                errors.Add($"Pack node '{typeId}' has {ipcArgs.Count} IPC arguments (maximum is 8).");

            ValidateArgs(ipcArgs, $"node '{typeId}' ipc.args", errors);

            if (string.Equals(mode, "startAndPoll", StringComparison.OrdinalIgnoreCase))
            {
                if (node.Ipc.Poll is null)
                {
                    errors.Add($"Pack node '{typeId}' with mode 'startAndPoll' must define ipc.poll.");
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(node.Ipc.Poll.Gate))
                        errors.Add($"Pack node '{typeId}' ipc.poll must specify a non-empty gate.");
                    if (!SupportedClrTypes.Contains(node.Ipc.Poll.ReturnType ?? string.Empty) ||
                        string.Equals(node.Ipc.Poll.ReturnType, "void", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"Pack node '{typeId}' ipc.poll has invalid returnType '{node.Ipc.Poll.ReturnType}'.");
                    }
                    var pollArgs = node.Ipc.Poll.Args ?? [];
                    if (pollArgs.Count > 8)
                        errors.Add($"Pack node '{typeId}' ipc.poll has {pollArgs.Count} IPC arguments (maximum is 8).");
                    ValidateArgs(pollArgs, $"node '{typeId}' ipc.poll.args", errors);
                }
            }
        }

        var seenNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sp in stateProviders)
        {
            if (sp is null)
            {
                errors.Add("Pack contains a null stateProvider entry.");
                continue;
            }

            var ns = (sp.Namespace ?? string.Empty).Trim();
            if (ns.Length == 0 || !NamespaceRegex().IsMatch(ns))
                errors.Add($"Invalid stateProvider namespace '{sp.Namespace}'.");
            else if (!seenNamespaces.Add(ns))
                errors.Add($"Duplicate stateProvider namespace '{ns}' in pack '{packId}'.");

            var fields = sp.Fields ?? [];
            if (fields.Count == 0)
                errors.Add($"State provider '{ns}' must define at least one field.");
            else if (fields.Count > ExternalStateStore.MaxFieldsPerNamespace)
                errors.Add($"State provider '{ns}' defines {fields.Count} fields (max {ExternalStateStore.MaxFieldsPerNamespace}).");

            var seenFieldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fields)
            {
                if (f is null)
                {
                    errors.Add($"State provider '{ns}' contains a null field entry.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(f.Key) || !NamespaceRegex().IsMatch(f.Key.Trim()))
                    errors.Add($"State provider '{ns}' has invalid field key '{f.Key}'.");
                else if (!seenFieldKeys.Add(f.Key.Trim()))
                    errors.Add($"State provider '{ns}' has duplicate field key '{f.Key}'.");

                if (string.IsNullOrWhiteSpace(f.Gate))
                    errors.Add($"State provider '{ns}' field '{f.Key}' must define a non-empty IPC gate.");

                if (!SupportedClrTypes.Contains(f.ReturnType ?? string.Empty) ||
                    string.Equals(f.ReturnType, "void", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"State provider '{ns}' field '{f.Key}' has invalid returnType '{f.ReturnType}'.");
                }
            }
        }

        return errors;
    }

    private static void ValidatePorts(List<PackPortManifest>? ports, string scope, List<string> errors)
    {
        if (ports is null || ports.Count == 0)
            return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ports.Count; i++)
        {
            var port = ports[i];
            if (port is null || string.IsNullOrWhiteSpace(port.Id))
            {
                errors.Add($"{scope}[{i}] must define a non-empty port id.");
                continue;
            }

            if (!seen.Add(port.Id.Trim()))
                errors.Add($"{scope} has duplicate port id '{port.Id}'.");
        }
    }

    private static void ValidateArgs(List<PackIpcArgManifest> args, string scope, List<string> errors)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is null)
            {
                errors.Add($"{scope}[{i}] cannot be null.");
                continue;
            }

            if (!SupportedClrTypes.Contains(arg.ClrType ?? string.Empty) ||
                string.Equals(arg.ClrType, "void", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{scope}[{i}] has unsupported clrType '{arg.ClrType}'.");
            }
        }
    }

    public static bool TryParseFieldType(string? raw, out ParameterFieldType fieldType)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            fieldType = ParameterFieldType.String;
            return true;
        }
        return Enum.TryParse(raw.Trim(), ignoreCase: true, out fieldType);
    }

    public static WorkflowValue NormalizeDefaultValue(
        ParameterFieldType fieldType,
        WorkflowValue raw,
        IReadOnlyList<string>? options = null)
    {
        if (raw.Kind != WorkflowValueKind.Null)
        {
            return fieldType switch
            {
                ParameterFieldType.Int or ParameterFieldType.NpcPicker or ParameterFieldType.ItemPicker or ParameterFieldType.LevePicker
                    => WorkflowValue.FromInt(raw.AsInt()),
                ParameterFieldType.Float => WorkflowValue.FromDouble(raw.AsDouble()),
                ParameterFieldType.Bool => WorkflowValue.FromBool(raw.AsBool()),
                _ => WorkflowValue.FromString(raw.AsString())
            };
        }

        return fieldType switch
        {
            ParameterFieldType.Int or ParameterFieldType.NpcPicker or ParameterFieldType.ItemPicker or ParameterFieldType.LevePicker
                => WorkflowValue.FromInt(0),
            ParameterFieldType.Float => WorkflowValue.FromDouble(0.0),
            ParameterFieldType.Bool => WorkflowValue.FromBool(false),
            ParameterFieldType.Select when options is { Count: > 0 } => WorkflowValue.FromString(options[0]),
            _ => WorkflowValue.FromString(string.Empty)
        };
    }

    public static object? CoerceToClrValue(string clrType, WorkflowValue value) => clrType.Trim().ToLowerInvariant() switch
    {
        "bool" => value.AsBool(),
        "int" => (int)Math.Clamp(value.AsInt(), int.MinValue, int.MaxValue),
        "uint" => (uint)Math.Clamp(value.AsInt(), 0L, uint.MaxValue),
        "long" => value.AsInt(),
        "float" => (float)value.AsDouble(),
        "double" => value.AsDouble(),
        "string" => value.AsString(),
        "json" => value.Kind == WorkflowValueKind.Json ? value.AsString() : WorkflowJson.Serialize(value),
        "vec3" => TryCoerceVector3(value),
        _ => value.AsString()
    };

    private static Vector3 TryCoerceVector3(WorkflowValue value)
    {
        if (value.TryGetJsonRoot(out var root) && root.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            float ReadAxis(string axis)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, axis, StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == System.Text.Json.JsonValueKind.Number &&
                        prop.Value.TryGetDouble(out var d))
                    {
                        return (float)d;
                    }
                }
                return 0f;
            }

            return new Vector3(ReadAxis("x"), ReadAxis("y"), ReadAxis("z"));
        }

        return Vector3.Zero;
    }

    public static WorkflowValue CoerceFromClrValue(string returnType, object? raw)
    {
        var rt = (returnType ?? "void").Trim().ToLowerInvariant();
        if (rt == "void" || raw is null)
            return WorkflowValue.Null;

        return rt switch
        {
            "bool" => WorkflowValue.FromBool(Convert.ToBoolean(raw, CultureInfo.InvariantCulture)),
            "int" => WorkflowValue.FromInt(Convert.ToInt64(raw, CultureInfo.InvariantCulture)),
            "uint" => WorkflowValue.FromInt(Convert.ToInt64(raw, CultureInfo.InvariantCulture)),
            "long" => WorkflowValue.FromInt(Convert.ToInt64(raw, CultureInfo.InvariantCulture)),
            "float" => WorkflowValue.FromDouble(Convert.ToDouble(raw, CultureInfo.InvariantCulture)),
            "double" => WorkflowValue.FromDouble(Convert.ToDouble(raw, CultureInfo.InvariantCulture)),
            "vec3" when raw is Vector3 v => WorkflowValue.FromJson(
                string.Create(CultureInfo.InvariantCulture, $"{{\"x\":{v.X},\"y\":{v.Y},\"z\":{v.Z}}}")),
            "json" => raw is string js && WorkflowValue.TryParseJsonStrict(js, out var parsed, out _)
                ? parsed
                : WorkflowValue.FromString(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty),
            _ => WorkflowValue.FromString(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty)
        };
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,47}$")]
    private static partial Regex PackIdRegex();

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$")]
    private static partial Regex NodeSuffixRegex();

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();
}
