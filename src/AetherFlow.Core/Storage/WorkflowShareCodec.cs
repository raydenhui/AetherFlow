using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Storage;

public sealed record WorkflowPreflightVariable(
    string Name,
    string Type,
    string? Label,
    WorkflowValue Default);

public sealed record WorkflowPreflightItemRef(
    uint ItemId,
    string? Name = null);

public sealed record WorkflowImportPreflight(
    string Format,
    string Name,
    string SuggestedId,
    string Description,
    bool IdConflict,
    int NodeCount,
    int EdgeCount,
    IReadOnlyList<string> RequiredPacks,
    IReadOnlyList<string> MissingPacks,
    IReadOnlyList<string> GhostNodeTypes,
    IReadOnlyList<uint> ReferencedNpcIds,
    IReadOnlyList<uint> ReferencedItemIds,
    IReadOnlyList<WorkflowPreflightItemRef> ReferencedItems,
    IReadOnlyList<string> ReferencedSubWorkflowIds,
    IReadOnlyList<string> MissingSubWorkflowIds,
    IReadOnlyList<WorkflowPreflightVariable> ExposedVariables,
    IReadOnlyList<ValidationIssue> ValidationIssues,
    bool CanRun);

/// <summary>
/// Compact share-code codec (`AF1:&lt;base64url(deflate(minifiedJson))&gt;`) with strict
/// decompression bomb guards (256 KiB compressed input cap, 1 MiB incremental decompressed output cap)
/// and read-only import preflight analyzer. Pure net10.0 with zero external dependencies.
/// </summary>
public static class WorkflowShareCodec
{
    public const string Prefix = "AF1:";
    public const int MaxCompressedBytes = 256 * 1024;   // 256 KiB
    public const int MaxDecompressedBytes = 1024 * 1024; // 1 MiB

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
            new WorkflowValueJsonConverter()
        }
    };

    public static bool IsShareCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal) || trimmed.Length < Prefix.Length + 8)
            return false;

        for (var i = Prefix.Length; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            var ok = (ch >= 'A' && ch <= 'Z') ||
                     (ch >= 'a' && ch <= 'z') ||
                     (ch >= '0' && ch <= '9') ||
                     ch is '-' or '_';
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Encodes a workflow into a compact `AF1:&lt;base64url&gt;` share code, stripping transient timestamps.
    /// </summary>
    public static string Encode(WorkflowGraph workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        // Strip transient UpdatedAtUtc so identical graphs produce compact deterministic share codes.
        var normalized = workflow with { UpdatedAtUtc = DateTimeOffset.MinValue };
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(normalized, CompactJsonOptions);
        if (utf8.Length > MaxDecompressedBytes)
            throw new InvalidOperationException($"Workflow JSON exceeds the {MaxDecompressedBytes / 1024} KiB share-code limit.");

        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            deflate.Write(utf8, 0, utf8.Length);
        }

        var compressed = ms.ToArray();
        if (compressed.Length > MaxCompressedBytes)
            throw new InvalidOperationException($"Compressed workflow exceeds the {MaxCompressedBytes / 1024} KiB share-code limit.");

        return Prefix + ToBase64Url(compressed);
    }

    /// <summary>
    /// Decodes either an `AF1:` share code or raw workflow JSON with strict size and bomb guards.
    /// Never throws on malformed or hostile inputs.
    /// </summary>
    public static bool TryDecodeInput(
        string? rawInput,
        out WorkflowGraph? workflow,
        out string format,
        out string? error)
    {
        workflow = null;
        format = "json";
        error = null;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            error = "Import input is empty. Paste an AF1: share code or workflow JSON.";
            return false;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            format = "shareCode";
            return TryDecodeShareCode(trimmed, out workflow, out error);
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxDecompressedBytes)
        {
            error = $"Workflow JSON exceeds the {MaxDecompressedBytes / 1024} KiB safety limit.";
            return false;
        }

        try
        {
            var parsed = WorkflowJson.Deserialize<WorkflowGraph>(trimmed);
            if (parsed is null)
            {
                error = "JSON did not deserialize into a workflow object.";
                return false;
            }
            if (parsed.SchemaVersion != WorkflowGraph.CurrentSchemaVersion)
            {
                error = $"Unsupported workflow schemaVersion '{parsed.SchemaVersion}' (expected {WorkflowGraph.CurrentSchemaVersion}).";
                return false;
            }
            workflow = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid workflow JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryDecodeShareCode(
        string? code,
        out WorkflowGraph? workflow,
        out string? error)
    {
        workflow = null;
        error = null;

        if (string.IsNullOrWhiteSpace(code))
        {
            error = "Share code is empty.";
            return false;
        }

        var trimmed = code.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = $"Share code must start with '{Prefix}'.";
            return false;
        }

        var payload = trimmed[Prefix.Length..];
        if (payload.Length < 4)
        {
            error = "Share code payload is truncated or invalid.";
            return false;
        }

        // Fast upper-bound byte estimate before allocating base64 buffer (3 bytes per 4 chars).
        var maxEstimatedBytes = ((payload.Length + 3) / 4) * 3;
        if (maxEstimatedBytes > MaxCompressedBytes + 3)
        {
            error = $"Share code exceeds the {MaxCompressedBytes / 1024} KiB compressed safety limit.";
            return false;
        }

        if (!TryFromBase64Url(payload, out var compressed))
        {
            error = "Share code contains invalid Base64URL characters.";
            return false;
        }

        if (compressed.Length == 0 || compressed.Length > MaxCompressedBytes)
        {
            error = $"Share code exceeds the {MaxCompressedBytes / 1024} KiB compressed safety limit.";
            return false;
        }

        // Mandatory incremental decompression read with hard 1 MiB output cap (never unbounded CopyTo).
        byte[] decompressed;
        try
        {
            using var inputMs = new MemoryStream(compressed, writable: false);
            using var deflate = new DeflateStream(inputMs, CompressionMode.Decompress);
            using var outputMs = new MemoryStream();
            var chunk = new byte[8192];
            var total = 0;

            while (true)
            {
                var read = deflate.Read(chunk, 0, chunk.Length);
                if (read <= 0)
                    break;

                total += read;
                if (total > MaxDecompressedBytes)
                {
                    error = $"Decompressed share code exceeds the {MaxDecompressedBytes / 1024} KiB safety limit.";
                    return false;
                }

                outputMs.Write(chunk, 0, read);
            }

            decompressed = outputMs.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
        {
            error = $"Share code deflate stream is corrupt or truncated: {ex.Message}";
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(decompressed);
            var parsed = WorkflowJson.Deserialize<WorkflowGraph>(json);
            if (parsed is null)
            {
                error = "Share code did not deserialize into a workflow object.";
                return false;
            }
            if (parsed.SchemaVersion != WorkflowGraph.CurrentSchemaVersion)
            {
                error = $"Unsupported workflow schemaVersion '{parsed.SchemaVersion}' (expected {WorkflowGraph.CurrentSchemaVersion}).";
                return false;
            }
            workflow = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Share code payload is not valid workflow JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Strictly read-only preflight inspection of a decoded workflow against the live registry
    /// and repository. Writes nothing to disk.
    /// </summary>
    public static WorkflowImportPreflight AnalyzePreflight(
        WorkflowGraph workflow,
        string format,
        INodeRegistry? registry,
        IWorkflowResolver? resolver,
        IReadOnlySet<string>? existingWorkflowIds,
        IReadOnlyDictionary<uint, string>? itemNames = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var rawId = string.IsNullOrWhiteSpace(workflow.Id)
            ? WorkflowGraphEditor.SlugifyId(string.IsNullOrWhiteSpace(workflow.Name) ? "imported-workflow" : workflow.Name)
            : workflow.Id.Trim();
        var suggestedId = WorkflowGraph.IsValidId(rawId)
            ? rawId
            : WorkflowGraphEditor.SlugifyId(rawId);
        var idConflict = existingWorkflowIds is not null && existingWorkflowIds.Contains(suggestedId);

        var requiredPacks = workflow.RequiredPacks
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ghostNodeTypes = new List<string>();
        var ghostSeen = new HashSet<string>(StringComparer.Ordinal);
        var npcIds = new List<uint>();
        var npcSeen = new HashSet<uint>();
        var subWfIds = new List<string>();
        var subWfSeen = new HashSet<string>(StringComparer.Ordinal);
        var missingSubWfIds = new List<string>();
        var missingSubWfSeen = new HashSet<string>(StringComparer.Ordinal);

        var registeredNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (registry is not null)
        {
            foreach (var def in registry.GetDefinitions())
            {
                var dot = def.TypeId.IndexOf('.');
                if (dot > 0)
                    registeredNamespaces.Add(def.TypeId[..dot]);
            }
        }

        foreach (var node in workflow.Nodes)
        {
            if (registry is not null && !string.IsNullOrWhiteSpace(node.Type) && !registry.TryGet(node.Type, out _))
            {
                if (ghostSeen.Add(node.Type))
                    ghostNodeTypes.Add(node.Type);
            }

            if (string.Equals(node.Type, "game.interactNpc", StringComparison.Ordinal) &&
                node.Config.TryGetValue("dataId", out var dataIdVal) &&
                TryResolvePositiveUint(dataIdVal, workflow.Variables, out var npcId) &&
                npcSeen.Add(npcId))
            {
                npcIds.Add(npcId);
            }

            if (string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal) &&
                node.Config.TryGetValue("workflowId", out var subVal) &&
                subVal.Kind == WorkflowValueKind.String &&
                !string.IsNullOrWhiteSpace(subVal.StringValue))
            {
                var target = subVal.StringValue.Trim();
                if (!target.Contains("{{", StringComparison.Ordinal) && subWfSeen.Add(target))
                {
                    subWfIds.Add(target);
                    if (resolver is not null && resolver.Get(target) is null && missingSubWfSeen.Add(target))
                        missingSubWfIds.Add(target);
                }
            }
        }

        var missingPacks = new List<string>();
        foreach (var pack in requiredPacks)
        {
            // A pack is considered missing if neither its namespace is registered nor are all its ghost types loaded.
            if (registeredNamespaces.Count > 0 &&
                !registeredNamespaces.Contains(pack) &&
                !string.Equals(pack, "core", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pack, "game", StringComparison.OrdinalIgnoreCase))
            {
                missingPacks.Add(pack);
            }
        }

        var itemIds = WorkflowItemExtractor.ExtractItemIds(workflow, registry);
        var itemRefs = new List<WorkflowPreflightItemRef>(itemIds.Count);
        foreach (var id in itemIds)
        {
            string? resolvedName = null;
            if (itemNames is not null && itemNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n))
                resolvedName = n;
            itemRefs.Add(new WorkflowPreflightItemRef(id, resolvedName));
        }

        var exposedVars = workflow.Variables
            .Where(static kv => kv.Value.Exposed)
            .Select(static kv => new WorkflowPreflightVariable(kv.Key, kv.Value.Type, kv.Value.Label, kv.Value.Default))
            .ToList();

        var issues = registry is not null
            ? WorkflowValidator.ValidateForRun(workflow, registry, resolver)
            : WorkflowValidator.ValidateForSave(workflow, null, resolver);
        var canRun = !issues.Any(static i => i.Severity == ValidationSeverity.Error);

        return new WorkflowImportPreflight(
            Format: format,
            Name: string.IsNullOrWhiteSpace(workflow.Name) ? suggestedId : workflow.Name.Trim(),
            SuggestedId: suggestedId,
            Description: workflow.Description ?? string.Empty,
            IdConflict: idConflict,
            NodeCount: workflow.Nodes.Count,
            EdgeCount: workflow.Edges.Count,
            RequiredPacks: requiredPacks,
            MissingPacks: missingPacks,
            GhostNodeTypes: ghostNodeTypes,
            ReferencedNpcIds: npcIds,
            ReferencedItemIds: itemIds,
            ReferencedItems: itemRefs,
            ReferencedSubWorkflowIds: subWfIds,
            MissingSubWorkflowIds: missingSubWfIds,
            ExposedVariables: exposedVars,
            ValidationIssues: issues,
            CanRun: canRun);
    }

    private static bool TryResolvePositiveUint(
        WorkflowValue raw,
        IReadOnlyDictionary<string, WorkflowVariable> variables,
        out uint id)
    {
        id = 0;
        switch (raw.Kind)
        {
            case WorkflowValueKind.Int when raw.IntValue > 0 && raw.IntValue <= uint.MaxValue:
                id = (uint)raw.IntValue;
                return true;
            case WorkflowValueKind.Double when raw.DoubleValue > 0 && raw.DoubleValue <= uint.MaxValue && Math.Floor(raw.DoubleValue) == raw.DoubleValue:
                id = (uint)raw.DoubleValue;
                return true;
            case WorkflowValueKind.String when !string.IsNullOrWhiteSpace(raw.StringValue):
                var s = raw.StringValue.Trim();
                if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                {
                    id = parsed;
                    return true;
                }
                if (s.StartsWith("{{", StringComparison.Ordinal) && s.EndsWith("}}", StringComparison.Ordinal))
                {
                    var inner = s[2..^2].Trim();
                    if (inner.StartsWith("vars.", StringComparison.Ordinal))
                    {
                        var varKey = inner["vars.".Length..].Trim();
                        if (variables.TryGetValue(varKey, out var vDef))
                            return TryResolvePositiveUint(vDef.Default, variables, out id);
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static bool TryFromBase64Url(string input, out byte[] bytes)
    {
        bytes = [];
        var padded = input.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 1)
            return false;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
