using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Pure-Core JSON manifest and wire-protocol models for Tier 3 Standalone Dalamud Plugin Addons
/// communicating over <c>AetherFlow.*</c> and <c>{ipcPrefix}.*</c> JSON-over-IPC CallGates.
/// </summary>
public sealed record Tier3AddonManifest
{
    public const int CurrentApiVersion = 1;
    public const int MaxNodesPerAddon = 100;
    public const int MaxStateFieldsPerAddon = ExternalStateStore.MaxFieldsPerNamespace;
    public const int MaxManifestBytes = 512 * 1024;
    public const int MaxPushStateBytes = 64 * 1024;
    public const int MaxExecuteResponseBytes = 256 * 1024;
    public const int MaxOutputKeys = 64;
    public const int DefaultPollIntervalMs = 75;
    public const int MinPollIntervalMs = 50;
    public const int MaxPollIntervalMs = 5000;
    public const int MinQueryStateIntervalMs = 500;

    public int ApiVersion { get; init; } = CurrentApiVersion;
    public string AddonId { get; init; } = string.Empty;
    public string PluginInternalName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = "1.0.0";
    public string IpcPrefix { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? AccentColor { get; init; }
    public List<Tier3AddonNodeManifest> Nodes { get; init; } = [];

    [JsonConverter(typeof(Tier3AddonStateManifestConverter))]
    public Tier3AddonStateManifest? StateNamespace { get; init; }

    /// <summary>
    /// Optional top-level state fields accepted when <see cref="StateNamespace"/> is given as a simple string shorthand.
    /// </summary>
    public List<Tier3AddonStateFieldManifest>? StateFields { get; init; }

    public bool SupportsQueryState { get; init; }
    public bool QueryStateMainThread { get; init; }
    public int QueryStateIntervalMs { get; init; } = MinQueryStateIntervalMs;
}

public sealed record Tier3AddonNodeManifest
{
    public string TypeId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? AccentColor { get; init; }

    /// <summary>
    /// Off-thread by default (<c>false</c>) so addons never block <c>IFramework.Update</c>.
    /// Set to <c>true</c> to opt into <c>MainThreadMicroDispatcher</c> routing with <c>RunContinuationsAsynchronously</c>.
    /// </summary>
    public bool MainThread { get; init; }

    /// <summary>
    /// Opt-in flag to include a snapshot of workflow variables in <c>{ipcPrefix}.Start</c> requests.
    /// Defaults to <c>false</c> to avoid leaking unrelated workflow state or inflating IPC payloads.
    /// </summary>
    public bool IncludeVariables { get; init; }

    public int PollIntervalMs { get; init; } = Tier3AddonManifest.DefaultPollIntervalMs;
    public List<PackPortManifest> ExecInputs { get; init; } = [];
    public List<PackPortManifest> ExecOutputs { get; init; } = [];
    public List<Tier3AddonParameterManifest> Parameters { get; init; } = [];
}

public sealed record Tier3AddonParameterManifest
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string FieldType { get; init; } = "String";
    public WorkflowValue DefaultValue { get; init; } = WorkflowValue.Null;
    public bool AllowExpression { get; init; } = true;
    public string? Description { get; init; }
    public string? HelpText { get; init; }

    [JsonConverter(typeof(Tier3ParameterOptionsConverter))]
    public List<ParameterOption>? Options { get; init; }

    public ParameterCondition? VisibleWhen { get; init; }
}

public sealed record Tier3AddonStateManifest
{
    public string Namespace { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public bool SupportsQueryState { get; init; }
    public int PollIntervalMs { get; init; } = Tier3AddonManifest.MinQueryStateIntervalMs;
    public List<Tier3AddonStateFieldManifest> Fields { get; init; } = [];
}

public sealed record Tier3AddonStateFieldManifest
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string ReturnType { get; init; } = "string";
    public WorkflowValue DefaultValue { get; init; } = WorkflowValue.Null;
    public string? Description { get; init; }
}

public sealed record Tier3AddonExecuteRequest(
    string ExecId,
    string NodeTypeId,
    string NodeId,
    IReadOnlyDictionary<string, WorkflowValue> Parameters,
    IReadOnlyDictionary<string, WorkflowValue> Variables);

public sealed record Tier3AddonExecuteEnvelope
{
    public string Status { get; init; } = string.Empty;
    public string? NextPort { get; init; }
    public Dictionary<string, WorkflowValue>? Outputs { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record Tier3AddonRegisterResponse(
    bool Ok,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);

/// <summary>
/// Pure-Core transport abstraction for Tier 3 addon IPC execution CallGates
/// (<c>{ipcPrefix}.Start</c>, <c>.Poll</c>, <c>.Cancel</c>, and optional <c>.QueryState</c>).
/// </summary>
public interface ITier3AddonTransport
{
    bool IsPluginLoaded(string pluginInternalName);

    void InvalidatePluginCache() { }

    Task<string> InvokeStartAsync(
        string ipcPrefix,
        string execId,
        string requestJson,
        bool runOnMainThread,
        CancellationToken ct);

    Task<string> InvokePollAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct);

    Task InvokeCancelAsync(
        string ipcPrefix,
        string execId,
        bool runOnMainThread,
        CancellationToken ct);

    Task<string?> InvokeQueryStateAsync(
        string ipcPrefix,
        bool runOnMainThread,
        CancellationToken ct);
}

/// <summary>
/// Accepts either a full <see cref="Tier3AddonStateManifest"/> JSON object or a string namespace shorthand.
/// </summary>
public sealed class Tier3AddonStateManifestConverter : JsonConverter<Tier3AddonStateManifest?>
{
    public override Tier3AddonStateManifest? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType == JsonTokenType.String)
        {
            var ns = reader.GetString() ?? string.Empty;
            return new Tier3AddonStateManifest { Namespace = ns, Label = ns };
        }

        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("stateNamespace must be a JSON object or string.");

        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;

        string ReadStr(string propName, string fallback = "")
        {
            foreach (var p in root.EnumerateObject())
            {
                if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString() ?? fallback;
            }
            return fallback;
        }

        bool ReadBool(string propName, bool fallback = false)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind == JsonValueKind.True) return true;
                    if (p.Value.ValueKind == JsonValueKind.False) return false;
                }
            }
            return fallback;
        }

        int ReadInt(string propName, int fallback)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase) &&
                    p.Value.ValueKind == JsonValueKind.Number &&
                    p.Value.TryGetInt32(out var val))
                {
                    return val;
                }
            }
            return fallback;
        }

        var fields = new List<Tier3AddonStateFieldManifest>();
        foreach (var p in root.EnumerateObject())
        {
            if (string.Equals(p.Name, "fields", StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Array)
                {
                    var deserialized = p.Value.Deserialize<List<Tier3AddonStateFieldManifest>>(options);
                    if (deserialized is not null)
                        fields = deserialized;
                }
                else if (p.Value.ValueKind == JsonValueKind.Null)
                {
                    fields = [];
                }
            }
        }

        var nsVal = ReadStr("namespace");
        if (string.IsNullOrWhiteSpace(nsVal))
            nsVal = ReadStr("namespaceId");

        return new Tier3AddonStateManifest
        {
            Namespace = nsVal,
            Label = ReadStr("label", nsVal),
            SupportsQueryState = ReadBool("supportsQueryState") || ReadBool("queryState"),
            PollIntervalMs = ReadInt("pollIntervalMs", Tier3AddonManifest.MinQueryStateIntervalMs),
            Fields = fields
        };
    }

    public override void Write(Utf8JsonWriter writer, Tier3AddonStateManifest? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("namespace", value.Namespace);
        writer.WriteString("label", value.Label);
        writer.WriteBoolean("supportsQueryState", value.SupportsQueryState);
        writer.WriteNumber("pollIntervalMs", value.PollIntervalMs);
        writer.WritePropertyName("fields");
        JsonSerializer.Serialize(writer, value.Fields ?? [], options);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Accepts select options as either <c>string[]</c> or <c>{ value, label }[]</c> (matching <see cref="NodeDefinition"/>).
/// </summary>
public sealed class Tier3ParameterOptionsConverter : JsonConverter<List<ParameterOption>?>
{
    public override List<ParameterOption>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Parameter options must be a JSON array.");

        using var doc = JsonDocument.ParseValue(ref reader);
        var list = new List<ParameterOption>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var str = item.GetString() ?? string.Empty;
                list.Add(new ParameterOption(str, str));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                string val = string.Empty;
                string lbl = string.Empty;
                foreach (var prop in item.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "value", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        val = prop.Value.GetString() ?? string.Empty;
                    else if (string.Equals(prop.Name, "label", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        lbl = prop.Value.GetString() ?? string.Empty;
                }
                list.Add(new ParameterOption(val, string.IsNullOrWhiteSpace(lbl) ? val : lbl));
            }
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<ParameterOption>? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        JsonSerializer.Serialize(writer, value, options);
    }
}

/// <summary>
/// Pure-Core validator for Tier 3 addon registration manifests.
/// </summary>
public static partial class Tier3AddonManifestValidator
{
    public static Tier3AddonStateManifest? ResolveEffectiveStateManifest(Tier3AddonManifest manifest)
    {
        if (manifest.StateNamespace is null)
            return null;

        var fields = manifest.StateNamespace.Fields is { Count: > 0 }
            ? manifest.StateNamespace.Fields
            : (manifest.StateFields ?? []);

        return manifest.StateNamespace with
        {
            Fields = fields,
            SupportsQueryState = manifest.StateNamespace.SupportsQueryState || manifest.SupportsQueryState,
            PollIntervalMs = Math.Max(
                Tier3AddonManifest.MinQueryStateIntervalMs,
                manifest.StateNamespace.PollIntervalMs > 0
                    ? manifest.StateNamespace.PollIntervalMs
                    : manifest.QueryStateIntervalMs)
        };
    }

    public static IReadOnlyList<string> Validate(Tier3AddonManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var errors = new List<string>();

        if (manifest.ApiVersion < 1 || manifest.ApiVersion > Tier3AddonManifest.CurrentApiVersion)
            errors.Add($"Unsupported apiVersion '{manifest.ApiVersion}' (supported: 1..{Tier3AddonManifest.CurrentApiVersion}).");

        var addonId = (manifest.AddonId ?? string.Empty).Trim();
        if (addonId.Length == 0 || !AddonIdRegex().IsMatch(addonId))
            errors.Add($"Invalid addonId '{manifest.AddonId}'. Use 1-48 lowercase letters, digits, '-' or '_'.");

        if (string.IsNullOrWhiteSpace(manifest.PluginInternalName))
            errors.Add("Addon 'pluginInternalName' cannot be empty.");

        if (string.IsNullOrWhiteSpace(manifest.DisplayName))
            errors.Add("Addon 'displayName' cannot be empty.");

        if (string.IsNullOrWhiteSpace(manifest.IpcPrefix))
            errors.Add("Addon 'ipcPrefix' cannot be empty.");

        if (!string.IsNullOrWhiteSpace(manifest.AccentColor) && !HexColorRegex().IsMatch(manifest.AccentColor.Trim()))
            errors.Add($"Addon accentColor '{manifest.AccentColor}' must be a 6-digit hex color like '#06b6d4'.");

        var nodes = manifest.Nodes ?? [];
        var stateSpec = ResolveEffectiveStateManifest(manifest);

        if (nodes.Count == 0 && stateSpec is null)
            errors.Add("Addon must declare at least one node or stateNamespace.");

        if (nodes.Count > Tier3AddonManifest.MaxNodesPerAddon)
            errors.Add($"Addon declares {nodes.Count} nodes (maximum is {Tier3AddonManifest.MaxNodesPerAddon}).");

        var expectedPrefix = $"ext.{addonId}.";
        var seenNodeTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node is null)
            {
                errors.Add("Addon contains a null node entry.");
                continue;
            }

            var typeId = (node.TypeId ?? string.Empty).Trim();
            if (typeId.StartsWith("core.", StringComparison.OrdinalIgnoreCase) ||
                typeId.StartsWith("game.", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Addon node '{typeId}' cannot use reserved 'core.*' or 'game.*' prefix.");
            }
            else if (addonId.Length > 0 && !typeId.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                errors.Add($"Addon node '{typeId}' must start with '{expectedPrefix}'.");
            }
            else if (addonId.Length > 0)
            {
                var suffix = typeId[expectedPrefix.Length..];
                if (suffix.Length == 0 || !NodeSuffixRegex().IsMatch(suffix))
                    errors.Add($"Addon node '{typeId}' has an invalid node identifier suffix '{suffix}'.");
            }

            if (typeId.Length > 0 && !seenNodeTypes.Add(typeId))
                errors.Add($"Duplicate node typeId '{typeId}' in addon '{addonId}'.");

            if (string.IsNullOrWhiteSpace(node.DisplayName))
                errors.Add($"Addon node '{typeId}' must have a non-empty displayName.");

            if (!string.IsNullOrWhiteSpace(node.AccentColor) && !HexColorRegex().IsMatch(node.AccentColor.Trim()))
                errors.Add($"Addon node '{typeId}' accentColor '{node.AccentColor}' must be a 6-digit hex color like '#06b6d4'.");

            ValidatePorts(node.ExecInputs, $"node '{typeId}' execInputs", errors);
            ValidatePorts(node.ExecOutputs, $"node '{typeId}' execOutputs", errors);

            var parameters = node.Parameters ?? [];
            var seenParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in parameters)
            {
                if (p is null)
                {
                    errors.Add($"Addon node '{typeId}' contains a null parameter entry.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(p.Key))
                    errors.Add($"Addon node '{typeId}' has a parameter with an empty key.");
                else if (!seenParams.Add(p.Key))
                    errors.Add($"Addon node '{typeId}' has duplicate parameter key '{p.Key}'.");

                if (!PackManifestValidator.TryParseFieldType(p.FieldType, out var parsedFieldType))
                {
                    errors.Add($"Addon node '{typeId}' parameter '{p.Key}' has unknown fieldType '{p.FieldType}'.");
                }
                else if (parsedFieldType == ParameterFieldType.Select && (p.Options is null || p.Options.Count == 0))
                {
                    errors.Add($"Addon node '{typeId}' Select parameter '{p.Key}' must declare at least one option.");
                }
            }

            foreach (var p in parameters)
            {
                if (p?.VisibleWhen is null)
                    continue;

                if (string.IsNullOrWhiteSpace(p.VisibleWhen.ParamKey))
                    errors.Add($"Addon node '{typeId}' parameter '{p.Key}' visibleWhen.paramKey cannot be empty.");
                else if (!seenParams.Contains(p.VisibleWhen.ParamKey))
                    errors.Add($"Addon node '{typeId}' parameter '{p.Key}' visibleWhen references unknown parameter '{p.VisibleWhen.ParamKey}'.");

                if (p.VisibleWhen.Values is null || p.VisibleWhen.Values.Count == 0)
                    errors.Add($"Addon node '{typeId}' parameter '{p.Key}' visibleWhen.values cannot be empty.");
            }
        }

        if (stateSpec is not null)
        {
            var ns = (stateSpec.Namespace ?? string.Empty).Trim();
            if (ns.Length == 0 || !NamespaceRegex().IsMatch(ns))
                errors.Add($"Invalid stateNamespace '{stateSpec.Namespace}'.");

            var fields = stateSpec.Fields ?? [];
            if (fields.Count == 0)
                errors.Add($"State namespace '{ns}' must declare at least one field.");
            else if (fields.Count > Tier3AddonManifest.MaxStateFieldsPerAddon)
                errors.Add($"State namespace '{ns}' declares {fields.Count} fields (maximum is {Tier3AddonManifest.MaxStateFieldsPerAddon}).");

            var seenFieldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fields)
            {
                if (f is null)
                {
                    errors.Add($"State namespace '{ns}' contains a null field entry.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(f.Key) || !NamespaceRegex().IsMatch(f.Key.Trim()))
                    errors.Add($"State namespace '{ns}' has invalid field key '{f.Key}'.");
                else if (!seenFieldKeys.Add(f.Key.Trim()))
                    errors.Add($"State namespace '{ns}' has duplicate field key '{f.Key}'.");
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

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,47}$")]
    private static partial Regex AddonIdRegex();

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$")]
    private static partial Regex NodeSuffixRegex();

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();
}
