using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

public sealed record WorkflowPreflightCodeNode(
    string NodeId,
    string? Label,
    string ScriptPreview,
    int ScriptLength,
    string? WorkflowId = null);

public sealed record WorkflowShareBundle
{
    public const int CurrentBundleVersion = 1;

    public int BundleVersion { get; init; } = CurrentBundleVersion;
    public required string RootWorkflowId { get; init; }
    public List<WorkflowGraph> Workflows { get; init; } = [];
}

public sealed record WorkflowBundleEntryPreflight(
    string OriginalId,
    string Name,
    string SuggestedId,
    bool IsRoot,
    bool IdConflict,
    int NodeCount,
    int EdgeCount,
    IReadOnlyList<string> RequiredPacks,
    IReadOnlyList<string> MissingPacks,
    IReadOnlyList<string> GhostNodeTypes,
    IReadOnlyList<string> MissingSubWorkflowIds,
    int TriggerCount,
    bool HadTriggersEnabled,
    bool HasChatSenderFilter,
    bool CanRun,
    IReadOnlyList<ValidationIssue> ValidationIssues,
    int CodeNodeCount = 0);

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
    bool CanRun,
    int TriggerCount = 0,
    IReadOnlyList<string>? TriggerKinds = null,
    IReadOnlyList<string>? HotkeyChords = null,
    bool HadTriggersEnabled = false,
    bool HasChatSenderFilter = false,
    bool IsBundle = false,
    IReadOnlyList<WorkflowBundleEntryPreflight>? BundleWorkflows = null,
    int CodeNodeCount = 0,
    IReadOnlyList<WorkflowPreflightCodeNode>? CodeNodes = null);

/// <summary>
/// Compact share-code codec (`AF1:&lt;base64url(deflate(minifiedJson))&gt;` and `AF1B:` sub-workflow bundles)
/// with strict decompression bomb guards (256 KiB compressed input cap, 1 MiB incremental decompressed output cap,
/// max 16 workflows per bundle) and read-only import preflight analyzer. Pure net10.0 with zero external dependencies.
/// </summary>
public static class WorkflowShareCodec
{
    public const string Prefix = "AF1:";
    public const string BundlePrefix = "AF1B:";
    public const int MaxBundleWorkflows = 16;
    public const int MaxCompressedBytes = 256 * 1024;   // 256 KiB
    public const int MaxDecompressedBytes = 1024 * 1024; // 1 MiB

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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

        return IsValidBase64UrlPayload(trimmed.AsSpan(Prefix.Length));
    }

    public static bool IsBundleShareCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (!trimmed.StartsWith(BundlePrefix, StringComparison.Ordinal) || trimmed.Length < BundlePrefix.Length + 8)
            return false;

        return IsValidBase64UrlPayload(trimmed.AsSpan(BundlePrefix.Length));
    }

    /// <summary>
    /// Returns a share-safe copy of <paramref name="workflow"/> with triggers disarmed,
    /// transient timestamps cleared, required packs synced, and optional chat sender filters stripped.
    /// </summary>
    public static WorkflowGraph SanitizeForSharing(WorkflowGraph workflow, bool stripSenderFilters = true)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        List<WorkflowTrigger>? triggers = workflow.Triggers;
        if (stripSenderFilters && workflow.Triggers is { Count: > 0 })
        {
            triggers = workflow.Triggers
                .Select(static t => t is null ? null! : t with { SenderFilter = null })
                .ToList();
        }

        return workflow with
        {
            UpdatedAtUtc = null,
            TriggersEnabled = false,
            Triggers = triggers,
            RequiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(workflow)
        };
    }

    /// <summary>
    /// Encodes a workflow into a compact `AF1:&lt;base64url&gt;` share code, disarming triggers,
    /// syncing required packs, stripping transient timestamps, and optionally stripping chat sender filters.
    /// </summary>
    public static string Encode(WorkflowGraph workflow, bool sanitize = false)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        // Strip transient UpdatedAtUtc and always disarm triggers so shared codes are canonical and safe.
        var normalized = SanitizeForSharing(workflow, stripSenderFilters: sanitize);
        return CompressPayload(normalized, Prefix, "Workflow JSON");
    }

    /// <summary>
    /// Encodes a root workflow and its transitive static <c>core.subWorkflow</c> closure into a compact
    /// `AF1B:&lt;base64url&gt;` bundle share code (max 16 workflows, cycle-safe, disarmed triggers on all entries).
    /// </summary>
    public static string EncodeBundle(string rootWorkflowId, IWorkflowResolver resolver, bool sanitize = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootWorkflowId);
        ArgumentNullException.ThrowIfNull(resolver);

        var root = resolver.Get(rootWorkflowId)
            ?? throw new InvalidOperationException($"Workflow '{rootWorkflowId}' not found.");
        return EncodeBundle(root, resolver, sanitize);
    }

    public static string EncodeBundle(WorkflowGraph rootWorkflow, IWorkflowResolver? resolver, bool sanitize = false)
    {
        ArgumentNullException.ThrowIfNull(rootWorkflow);

        var closure = CollectStaticClosure(rootWorkflow, resolver);
        var sanitized = closure
            .Select(wf => SanitizeForSharing(wf, stripSenderFilters: sanitize))
            .ToList();

        var bundle = new WorkflowShareBundle
        {
            BundleVersion = WorkflowShareBundle.CurrentBundleVersion,
            RootWorkflowId = rootWorkflow.Id,
            Workflows = sanitized
        };

        return CompressPayload(bundle, BundlePrefix, "Workflow bundle JSON");
    }

    public static IReadOnlyList<WorkflowGraph> CollectStaticClosure(WorkflowGraph rootWorkflow, IWorkflowResolver? resolver)
    {
        ArgumentNullException.ThrowIfNull(rootWorkflow);

        var result = new List<WorkflowGraph>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<WorkflowGraph>();

        visited.Add(rootWorkflow.Id);
        queue.Enqueue(rootWorkflow);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            result.Add(current);
            if (result.Count > MaxBundleWorkflows)
                throw new InvalidOperationException($"Workflow bundle exceeds the maximum of {MaxBundleWorkflows} workflows.");

            if (resolver is null)
                continue;

            foreach (var node in current.Nodes ?? [])
            {
                if (node is null || !string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal))
                    continue;

                if (!node.Config.TryGetValue("workflowId", out var subVal) ||
                    subVal.Kind != WorkflowValueKind.String ||
                    string.IsNullOrWhiteSpace(subVal.StringValue))
                {
                    continue;
                }

                var targetId = subVal.StringValue.Trim();
                if (targetId.Contains("{{", StringComparison.Ordinal) || !visited.Add(targetId))
                    continue;

                var child = resolver.Get(targetId);
                if (child is not null)
                    queue.Enqueue(child);
            }
        }

        return result;
    }

    private static string CompressPayload<T>(T payload, string prefix, string label)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, CompactJsonOptions);
        if (utf8.Length > MaxDecompressedBytes)
            throw new InvalidOperationException($"{label} exceeds the {MaxDecompressedBytes / 1024} KiB share-code limit.");

        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            deflate.Write(utf8, 0, utf8.Length);
        }

        var compressed = ms.ToArray();
        if (compressed.Length > MaxCompressedBytes)
            throw new InvalidOperationException($"Compressed workflow exceeds the {MaxCompressedBytes / 1024} KiB share-code limit.");

        return prefix + ToBase64Url(compressed);
    }

    /// <summary>
    /// Decodes an `AF1:` share code, `AF1B:` bundle share code, or raw workflow JSON with strict bomb guards.
    /// Never throws on malformed or hostile inputs.
    /// </summary>
    public static bool TryDecodeAnyInput(
        string? rawInput,
        out WorkflowGraph? workflow,
        out WorkflowShareBundle? bundle,
        out string format,
        out string? error)
    {
        workflow = null;
        bundle = null;
        format = "json";
        error = null;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            error = "Import input is empty. Paste an AF1: / AF1B: share code or workflow JSON.";
            return false;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith(BundlePrefix, StringComparison.Ordinal))
        {
            format = "bundle";
            return TryDecodeBundle(trimmed, out bundle, out error);
        }

        return TryDecodeInput(trimmed, out workflow, out format, out error);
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
        if (trimmed.StartsWith(BundlePrefix, StringComparison.Ordinal))
        {
            format = "bundle";
            error = "Bundle share codes (AF1B:) must be decoded with bundle import/preflight.";
            return false;
        }

        if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            format = "shareCode";
            return TryDecodeShareCode(trimmed, out workflow, out error);
        }

        if (trimmed.Length > MaxDecompressedBytes || Encoding.UTF8.GetByteCount(trimmed) > MaxDecompressedBytes)
        {
            error = $"Workflow JSON exceeds the {MaxDecompressedBytes / 1024} KiB safety limit.";
            return false;
        }

        var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(trimmed);
        if (!migrated.Success)
        {
            error = migrated.Error;
            return false;
        }

        if (!TryValidateDecodedGraph(migrated.Workflow, "JSON", out var normalized, out error))
            return false;

        workflow = normalized;
        return true;
    }

    public static bool TryDecodeShareCode(
        string? code,
        out WorkflowGraph? workflow,
        out string? error)
    {
        workflow = null;
        if (!TryDecompressWithPrefix(code, Prefix, "Share code", out var json, out error))
            return false;

        var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(json);
        if (!migrated.Success)
        {
            error = migrated.Error;
            return false;
        }

        if (!TryValidateDecodedGraph(migrated.Workflow, "Share code", out var normalized, out error))
            return false;

        workflow = normalized;
        return true;
    }

    public static bool TryDecodeBundle(
        string? code,
        out WorkflowShareBundle? bundle,
        out string? error)
    {
        bundle = null;
        if (!TryDecompressWithPrefix(code, BundlePrefix, "Bundle share code", out var json, out error))
            return false;

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            error = $"Bundle payload is not valid JSON: {ex.Message}";
            return false;
        }

        if (rootNode is not JsonObject rootObj)
        {
            error = "Bundle payload root must be a JSON object.";
            return false;
        }

        if (!TryReadBundleInt(rootObj, "bundleVersion", out var bundleVersion) ||
            bundleVersion != WorkflowShareBundle.CurrentBundleVersion)
        {
            error = $"Unsupported bundleVersion '{bundleVersion}' (expected {WorkflowShareBundle.CurrentBundleVersion}).";
            return false;
        }

        var rootId = ReadBundleString(rootObj, "rootWorkflowId")?.Trim() ?? string.Empty;
        if (rootId.Length == 0)
        {
            error = "Bundle payload is missing rootWorkflowId.";
            return false;
        }

        if (!TryGetPropertyCaseInsensitive(rootObj, "workflows", out var wfArrayNode) ||
            wfArrayNode is not JsonArray wfArray)
        {
            error = "Bundle payload is missing required 'workflows' array.";
            return false;
        }

        if (wfArray.Count == 0 || wfArray.Count > MaxBundleWorkflows)
        {
            error = $"Bundle must contain between 1 and {MaxBundleWorkflows} workflows (found {wfArray.Count}).";
            return false;
        }

        var decodedWorkflows = new List<WorkflowGraph>(wfArray.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < wfArray.Count; i++)
        {
            if (wfArray[i] is not JsonObject wfObj)
            {
                error = $"Bundle entry [{i}] must be a workflow object.";
                return false;
            }

            var migrated = WorkflowSchemaMigration.DeserializeAndMigrate(wfObj.ToJsonString());
            if (!migrated.Success)
            {
                error = $"Bundle entry [{i}]: {migrated.Error}";
                return false;
            }

            if (!TryValidateDecodedGraph(migrated.Workflow, $"Bundle entry [{i}]", out var normalized, out error) || normalized is null)
                return false;

            if (string.IsNullOrWhiteSpace(normalized.Id) || !seenIds.Add(normalized.Id.Trim()))
            {
                error = $"Bundle contains missing or duplicate workflow ID '{normalized.Id}'.";
                return false;
            }

            decodedWorkflows.Add(normalized);
        }

        if (!seenIds.Contains(rootId))
        {
            error = $"Bundle rootWorkflowId '{rootId}' is not present in the bundle workflows.";
            return false;
        }

        bundle = new WorkflowShareBundle
        {
            BundleVersion = bundleVersion,
            RootWorkflowId = rootId,
            Workflows = decodedWorkflows
        };
        return true;
    }

    private static bool TryDecompressWithPrefix(
        string? code,
        string expectedPrefix,
        string label,
        out string json,
        out string? error)
    {
        json = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(code))
        {
            error = $"{label} is empty.";
            return false;
        }

        var trimmed = code.Trim();
        if (!trimmed.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            error = $"{label} must start with '{expectedPrefix}'.";
            return false;
        }

        var payload = trimmed[expectedPrefix.Length..];
        if (payload.Length < 4)
        {
            error = $"{label} payload is truncated or invalid.";
            return false;
        }

        // Fast upper-bound byte estimate before allocating base64 buffer (3 bytes per 4 chars).
        var maxEstimatedBytes = (((long)payload.Length + 3L) / 4L) * 3L;
        if (maxEstimatedBytes > MaxCompressedBytes + 3L)
        {
            error = $"{label} exceeds the {MaxCompressedBytes / 1024} KiB compressed safety limit.";
            return false;
        }

        if (!TryFromBase64Url(payload, out var compressed))
        {
            error = $"{label} contains invalid Base64URL characters.";
            return false;
        }

        if (compressed.Length == 0 || compressed.Length > MaxCompressedBytes)
        {
            error = $"{label} exceeds the {MaxCompressedBytes / 1024} KiB compressed safety limit.";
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
                    error = $"Decompressed {label.ToLowerInvariant()} exceeds the {MaxDecompressedBytes / 1024} KiB safety limit.";
                    return false;
                }

                outputMs.Write(chunk, 0, read);
            }

            decompressed = outputMs.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
        {
            error = $"{label} deflate stream is corrupt or truncated: {ex.Message}";
            return false;
        }

        try
        {
            json = StrictUtf8.GetString(decompressed);
            return true;
        }
        catch (Exception ex)
        {
            error = $"{label} payload is not valid UTF-8: {ex.Message}";
            return false;
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonObject obj, string name, out JsonNode? value)
    {
        foreach (var (k, v) in obj)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryReadBundleInt(JsonObject obj, string name, out int value)
    {
        value = 0;
        return TryGetPropertyCaseInsensitive(obj, name, out var node) &&
               node is JsonValue jv &&
               jv.TryGetValue(out value);
    }

    private static string? ReadBundleString(JsonObject obj, string name)
        => TryGetPropertyCaseInsensitive(obj, name, out var node) &&
           node is JsonValue jv &&
           jv.TryGetValue<string>(out var s)
            ? s
            : null;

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
        IReadOnlyDictionary<uint, string>? itemNames = null,
        IEnumerable<string>? loadedExtensionNamespaces = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var safeNodes = (workflow.Nodes ?? [])
            .Where(static n => n is not null)
            .Select(static n => n with
            {
                Id = n.Id ?? string.Empty,
                Type = n.Type ?? string.Empty,
                Config = n.Config ?? new Dictionary<string, WorkflowValue>(StringComparer.Ordinal),
                Resilience = n.Resilience ?? new NodeResilienceConfig(),
                Position = n.Position ?? new NodePosition(0, 0)
            })
            .ToList();

        var safeEdges = (workflow.Edges ?? [])
            .Where(static e => e is not null)
            .Select(static e => e with
            {
                Id = e.Id ?? string.Empty,
                FromNode = e.FromNode ?? string.Empty,
                FromPort = e.FromPort ?? string.Empty,
                ToNode = e.ToNode ?? string.Empty,
                ToPort = e.ToPort ?? string.Empty
            })
            .ToList();

        var safeVariables = new Dictionary<string, WorkflowVariable>(StringComparer.Ordinal);
        if (workflow.Variables is not null)
        {
            foreach (var (k, v) in workflow.Variables)
            {
                if (k is null || v is null)
                    continue;
                safeVariables[k] = v with
                {
                    Type = v.Type ?? "string",
                    Label = v.Label ?? string.Empty
                };
            }
        }

        var safePacks = (workflow.RequiredPacks ?? [])
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .ToList();

        var normalizedWorkflow = workflow with
        {
            Id = workflow.Id ?? string.Empty,
            Name = workflow.Name ?? string.Empty,
            Description = workflow.Description ?? string.Empty,
            Nodes = safeNodes,
            Edges = safeEdges,
            Variables = safeVariables,
            RequiredPacks = safePacks
        };

        var rawId = string.IsNullOrWhiteSpace(normalizedWorkflow.Id)
            ? WorkflowGraphEditor.SlugifyId(string.IsNullOrWhiteSpace(normalizedWorkflow.Name) ? "imported-workflow" : normalizedWorkflow.Name)
            : normalizedWorkflow.Id.Trim();
        var suggestedId = WorkflowGraph.IsValidId(rawId)
            ? rawId
            : WorkflowGraphEditor.SlugifyId(rawId);
        var idConflict = existingWorkflowIds is not null && existingWorkflowIds.Contains(suggestedId);

        var requiredPacks = WorkflowDependencyIndex.MergeRequiredPacks(normalizedWorkflow);

        var ghostNodeTypes = new List<string>();
        var ghostSeen = new HashSet<string>(StringComparer.Ordinal);
        var npcIds = new List<uint>();
        var npcSeen = new HashSet<uint>();
        var subWfIds = new List<string>();
        var subWfSeen = new HashSet<string>(StringComparer.Ordinal);
        var missingSubWfIds = new List<string>();
        var missingSubWfSeen = new HashSet<string>(StringComparer.Ordinal);
        var codeNodes = new List<WorkflowPreflightCodeNode>();

        var loadedPacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (registry is not null)
        {
            if (registry is Nodes.BuiltInNodeRegistry builtInRegistry)
            {
                foreach (var providerId in builtInRegistry.GetProviderIds())
                    loadedPacks.Add(providerId);
            }

            foreach (var def in registry.GetDefinitions())
            {
                var firstDot = def.TypeId.IndexOf('.');
                if (firstDot > 0)
                {
                    var ns = def.TypeId[..firstDot];
                    loadedPacks.Add(ns);
                    if (string.Equals(ns, "core", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ns, "game", StringComparison.OrdinalIgnoreCase))
                    {
                        loadedPacks.Add(Nodes.BuiltInNodeRegistry.BuiltInProviderId);
                    }

                    var secondDot = def.TypeId.IndexOf('.', firstDot + 1);
                    if (secondDot > firstDot + 1)
                        loadedPacks.Add(def.TypeId[..secondDot]);
                }
            }
        }

        if (loadedExtensionNamespaces is not null)
        {
            foreach (var rawNs in loadedExtensionNamespaces)
            {
                if (string.IsNullOrWhiteSpace(rawNs))
                    continue;
                var ns = rawNs.Trim();
                loadedPacks.Add(ns);
                loadedPacks.Add(ns.StartsWith("ext.", StringComparison.OrdinalIgnoreCase) ? ns : $"ext.{ns}");
            }
        }

        foreach (var node in safeNodes)
        {
            var config = node.Config;
            if (registry is not null && !string.IsNullOrWhiteSpace(node.Type) && !registry.TryGet(node.Type, out _))
            {
                if (ghostSeen.Add(node.Type))
                    ghostNodeTypes.Add(node.Type);
            }

            if (string.Equals(node.Type, "game.interactNpc", StringComparison.Ordinal) &&
                config.TryGetValue("dataId", out var dataIdVal) &&
                TryResolvePositiveUint(dataIdVal, safeVariables, out var npcId) &&
                npcSeen.Add(npcId))
            {
                npcIds.Add(npcId);
            }

            if (string.Equals(node.Type, "core.subWorkflow", StringComparison.Ordinal) &&
                config.TryGetValue("workflowId", out var subVal) &&
                TryResolveSubWorkflowId(subVal, safeVariables, out var target) &&
                subWfSeen.Add(target))
            {
                subWfIds.Add(target);
                if (resolver is not null && resolver.Get(target) is null && missingSubWfSeen.Add(target))
                    missingSubWfIds.Add(target);
            }

            if (string.Equals(node.Type, "core.code", StringComparison.Ordinal))
            {
                var rawScript = Nodes.CodeNodeHandler.GetRawScript(node);
                codeNodes.Add(new WorkflowPreflightCodeNode(
                    NodeId: node.Id,
                    Label: string.IsNullOrWhiteSpace(node.Label) ? null : node.Label,
                    ScriptPreview: FormatScriptPreview(rawScript),
                    ScriptLength: rawScript.Length,
                    WorkflowId: null));
            }
        }

        var missingPacks = new List<string>();
        foreach (var pack in requiredPacks)
        {
            if (registry is not null &&
                !loadedPacks.Contains(pack) &&
                !string.Equals(pack, Nodes.BuiltInNodeRegistry.BuiltInProviderId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pack, "core", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pack, "game", StringComparison.OrdinalIgnoreCase))
            {
                missingPacks.Add(pack);
            }
        }

        var itemIds = WorkflowItemExtractor.ExtractItemIds(normalizedWorkflow, registry);
        var itemRefs = new List<WorkflowPreflightItemRef>(itemIds.Count);
        foreach (var id in itemIds)
        {
            string? resolvedName = null;
            if (itemNames is not null && itemNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n))
                resolvedName = n;
            itemRefs.Add(new WorkflowPreflightItemRef(id, resolvedName));
        }

        var exposedVars = safeVariables
            .Where(static kv => kv.Value.Exposed)
            .Select(static kv => new WorkflowPreflightVariable(kv.Key, kv.Value.Type, kv.Value.Label, kv.Value.Default))
            .ToList();

        var safeTriggers = (workflow.Triggers ?? [])
            .Where(static t => t is not null)
            .ToList();
        var triggerKinds = safeTriggers
            .Select(static t => t.Kind.ToString().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToList();
        var hotkeyChords = safeTriggers
            .Where(static t => t.Kind == WorkflowTriggerKind.Hotkey && !string.IsNullOrWhiteSpace(t.Hotkey))
            .Select(static t =>
            {
                var raw = t.Hotkey!.Trim();
                return TriggerHotkeyParser.TryParse(raw, out var chord, out _, out _) ? chord.Normalized : raw;
            })
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static h => h, StringComparer.Ordinal)
            .ToList();
        var hasChatSenderFilter = safeTriggers.Any(static t =>
            t.Kind == WorkflowTriggerKind.Chat && !string.IsNullOrWhiteSpace(t.SenderFilter));

        var issues = registry is not null
            ? WorkflowValidator.ValidateForRun(normalizedWorkflow, registry, resolver)
            : WorkflowValidator.ValidateForSave(normalizedWorkflow, null, resolver);
        var canRun = !issues.Any(static i => i.Severity == ValidationSeverity.Error);

        return new WorkflowImportPreflight(
            Format: format,
            Name: string.IsNullOrWhiteSpace(normalizedWorkflow.Name) ? suggestedId : normalizedWorkflow.Name.Trim(),
            SuggestedId: suggestedId,
            Description: normalizedWorkflow.Description ?? string.Empty,
            IdConflict: idConflict,
            NodeCount: safeNodes.Count,
            EdgeCount: safeEdges.Count,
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
            CanRun: canRun,
            TriggerCount: safeTriggers.Count,
            TriggerKinds: triggerKinds,
            HotkeyChords: hotkeyChords,
            HadTriggersEnabled: workflow.TriggersEnabled,
            HasChatSenderFilter: hasChatSenderFilter,
            CodeNodeCount: codeNodes.Count,
            CodeNodes: codeNodes.Count > 0 ? codeNodes : null);
    }

    private static string FormatScriptPreview(string script)
    {
        const int maxChars = 300;
        const int maxLines = 8;

        if (string.IsNullOrEmpty(script))
            return string.Empty;

        var normalized = script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        var lines = normalized.Split('\n');
        var truncated = false;
        if (lines.Length > maxLines)
        {
            normalized = string.Join('\n', lines[..maxLines]);
            truncated = true;
        }

        if (normalized.Length > maxChars)
        {
            normalized = normalized[..maxChars];
            truncated = true;
        }

        return truncated ? normalized + "..." : normalized;
    }

    /// <summary>
    /// Strictly read-only preflight inspection of an `AF1B:` bundle against the live registry and repository,
    /// overlaying bundled child workflows so internal dependencies are not falsely flagged as missing.
    /// </summary>
    public static WorkflowImportPreflight AnalyzeBundlePreflight(
        WorkflowShareBundle bundle,
        INodeRegistry? registry,
        IWorkflowResolver? resolver,
        IReadOnlySet<string>? existingWorkflowIds,
        IReadOnlyDictionary<uint, string>? itemNames = null,
        IEnumerable<string>? loadedExtensionNamespaces = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        var ordered = bundle.Workflows
            .OrderByDescending(w => string.Equals(w.Id, bundle.RootWorkflowId, StringComparison.OrdinalIgnoreCase))
            .ThenBy(static w => w.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bundledIds = new HashSet<string>(ordered.Select(static w => w.Id), StringComparer.OrdinalIgnoreCase);
        var overlayResolver = new BundleOverlayWorkflowResolver(ordered, resolver);

        var entries = new List<WorkflowBundleEntryPreflight>(ordered.Count);
        var reqPacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missPacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ghostTypes = new HashSet<string>(StringComparer.Ordinal);
        var npcIds = new HashSet<uint>();
        var itemIds = new HashSet<uint>();
        var itemRefs = new Dictionary<uint, WorkflowPreflightItemRef>();
        var refSubIds = new HashSet<string>(StringComparer.Ordinal);
        var missSubIds = new HashSet<string>(StringComparer.Ordinal);
        var triggerKinds = new HashSet<string>(StringComparer.Ordinal);
        var hotkeyChords = new HashSet<string>(StringComparer.Ordinal);
        var allIssues = new List<ValidationIssue>();
        var allCodeNodes = new List<WorkflowPreflightCodeNode>();

        WorkflowImportPreflight? rootPf = null;
        var totalNodes = 0;
        var totalEdges = 0;
        var totalTriggers = 0;
        var anyConflict = false;
        var anyHadTriggersEnabled = false;
        var anyChatSenderFilter = false;
        var allCanRun = true;

        foreach (var wf in ordered)
        {
            var pf = AnalyzePreflight(wf, "bundle", registry, overlayResolver, existingWorkflowIds, itemNames, loadedExtensionNamespaces);
            var isRoot = string.Equals(wf.Id, bundle.RootWorkflowId, StringComparison.OrdinalIgnoreCase);
            if (isRoot)
                rootPf = pf;

            var externalMissingSubs = pf.MissingSubWorkflowIds
                .Where(id => !bundledIds.Contains(id))
                .ToList();

            entries.Add(new WorkflowBundleEntryPreflight(
                OriginalId: wf.Id,
                Name: pf.Name,
                SuggestedId: pf.SuggestedId,
                IsRoot: isRoot,
                IdConflict: pf.IdConflict,
                NodeCount: pf.NodeCount,
                EdgeCount: pf.EdgeCount,
                RequiredPacks: pf.RequiredPacks,
                MissingPacks: pf.MissingPacks,
                GhostNodeTypes: pf.GhostNodeTypes,
                MissingSubWorkflowIds: externalMissingSubs,
                TriggerCount: pf.TriggerCount,
                HadTriggersEnabled: pf.HadTriggersEnabled,
                HasChatSenderFilter: pf.HasChatSenderFilter,
                CanRun: pf.CanRun,
                ValidationIssues: pf.ValidationIssues,
                CodeNodeCount: pf.CodeNodeCount));

            totalNodes += pf.NodeCount;
            totalEdges += pf.EdgeCount;
            totalTriggers += pf.TriggerCount;
            anyConflict |= pf.IdConflict;
            anyHadTriggersEnabled |= pf.HadTriggersEnabled;
            anyChatSenderFilter |= pf.HasChatSenderFilter;
            allCanRun &= pf.CanRun;

            foreach (var p in pf.RequiredPacks) reqPacks.Add(p);
            foreach (var p in pf.MissingPacks) missPacks.Add(p);
            foreach (var g in pf.GhostNodeTypes) ghostTypes.Add(g);
            foreach (var id in pf.ReferencedNpcIds) npcIds.Add(id);
            foreach (var id in pf.ReferencedItemIds) itemIds.Add(id);
            foreach (var item in pf.ReferencedItems) itemRefs.TryAdd(item.ItemId, item);
            foreach (var s in pf.ReferencedSubWorkflowIds) refSubIds.Add(s);
            foreach (var s in externalMissingSubs) missSubIds.Add(s);
            if (pf.TriggerKinds is not null)
            {
                foreach (var k in pf.TriggerKinds) triggerKinds.Add(k);
            }
            if (pf.HotkeyChords is not null)
            {
                foreach (var h in pf.HotkeyChords) hotkeyChords.Add(h);
            }
            if (pf.CodeNodes is not null)
            {
                foreach (var cn in pf.CodeNodes)
                    allCodeNodes.Add(cn with { WorkflowId = wf.Id });
            }
            foreach (var iss in pf.ValidationIssues)
                allIssues.Add(iss with { Message = $"[{wf.Id}] {iss.Message}" });
        }

        rootPf ??= AnalyzePreflight(ordered[0], "bundle", registry, overlayResolver, existingWorkflowIds, itemNames, loadedExtensionNamespaces);

        var sortedPacks = reqPacks
            .OrderBy(static p => string.Equals(p, Nodes.BuiltInNodeRegistry.BuiltInProviderId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new WorkflowImportPreflight(
            Format: "bundle",
            Name: rootPf.Name,
            SuggestedId: rootPf.SuggestedId,
            Description: rootPf.Description,
            IdConflict: anyConflict,
            NodeCount: totalNodes,
            EdgeCount: totalEdges,
            RequiredPacks: sortedPacks,
            MissingPacks: missPacks.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            GhostNodeTypes: ghostTypes.OrderBy(static g => g, StringComparer.Ordinal).ToList(),
            ReferencedNpcIds: npcIds.OrderBy(static id => id).ToList(),
            ReferencedItemIds: itemIds.OrderBy(static id => id).ToList(),
            ReferencedItems: itemRefs.Values.OrderBy(static it => it.ItemId).ToList(),
            ReferencedSubWorkflowIds: refSubIds.OrderBy(static s => s, StringComparer.Ordinal).ToList(),
            MissingSubWorkflowIds: missSubIds.OrderBy(static s => s, StringComparer.Ordinal).ToList(),
            ExposedVariables: rootPf.ExposedVariables,
            ValidationIssues: allIssues,
            CanRun: allCanRun,
            TriggerCount: totalTriggers,
            TriggerKinds: triggerKinds.OrderBy(static k => k, StringComparer.Ordinal).ToList(),
            HotkeyChords: hotkeyChords.OrderBy(static h => h, StringComparer.Ordinal).ToList(),
            HadTriggersEnabled: anyHadTriggersEnabled,
            HasChatSenderFilter: anyChatSenderFilter,
            IsBundle: true,
            BundleWorkflows: entries,
            CodeNodeCount: allCodeNodes.Count,
            CodeNodes: allCodeNodes.Count > 0 ? allCodeNodes : null);
    }

    private sealed class BundleOverlayWorkflowResolver : IWorkflowResolver
    {
        private readonly Dictionary<string, WorkflowGraph> _bundled;
        private readonly IWorkflowResolver? _fallback;

        public BundleOverlayWorkflowResolver(IReadOnlyList<WorkflowGraph> workflows, IWorkflowResolver? fallback)
        {
            _bundled = new Dictionary<string, WorkflowGraph>(StringComparer.OrdinalIgnoreCase);
            foreach (var wf in workflows)
                _bundled[wf.Id] = wf;
            _fallback = fallback;
        }

        public WorkflowGraph? Get(string id)
        {
            if (!string.IsNullOrWhiteSpace(id) && _bundled.TryGetValue(id.Trim(), out var bundled))
                return bundled;
            return _fallback?.Get(id);
        }
    }

    private static bool TryValidateDecodedGraph(
        WorkflowGraph? parsed,
        string sourceLabel,
        out WorkflowGraph? normalized,
        out string? error)
    {
        normalized = null;
        error = null;

        if (parsed is null)
        {
            error = $"{sourceLabel} did not deserialize into a workflow object.";
            return false;
        }

        if (parsed.SchemaVersion != WorkflowGraph.CurrentSchemaVersion)
        {
            error = $"Unsupported workflow schemaVersion '{parsed.SchemaVersion}' (expected {WorkflowGraph.CurrentSchemaVersion}).";
            return false;
        }

        if (parsed.Nodes is null || parsed.Edges is null || parsed.Variables is null)
        {
            error = $"{sourceLabel} is missing required workflow collections (nodes, edges, or variables).";
            return false;
        }

        if (parsed.Variables.Values.Any(static v => v is null || v.Type is null || v.Label is null))
        {
            error = $"{sourceLabel} contains null or malformed variable entries.";
            return false;
        }

        if (parsed.Nodes.Any(static n =>
                n is null ||
                n.Id is null ||
                n.Type is null ||
                n.Config is null ||
                n.Resilience is null ||
                n.Position is null))
        {
            error = $"{sourceLabel} contains null or malformed node entries.";
            return false;
        }

        if (parsed.Edges.Any(static e =>
                e is null ||
                e.Id is null ||
                e.FromNode is null ||
                e.FromPort is null ||
                e.ToNode is null ||
                e.ToPort is null))
        {
            error = $"{sourceLabel} contains null or malformed edge entries.";
            return false;
        }

        normalized = parsed.RequiredPacks is null
            ? parsed with { RequiredPacks = [Nodes.BuiltInNodeRegistry.BuiltInProviderId] }
            : parsed;
        return true;
    }

    private static bool TryResolvePositiveUint(
        WorkflowValue raw,
        IReadOnlyDictionary<string, WorkflowVariable> variables,
        out uint id,
        int depth = 0)
    {
        id = 0;
        if (depth >= 4)
            return false;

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
                if (TryExtractSimpleVarKey(s, out var varKey) &&
                    variables.TryGetValue(varKey, out var vDef) &&
                    vDef is not null)
                {
                    return TryResolvePositiveUint(vDef.Default, variables, out id, depth + 1);
                }
                return false;
            default:
                return false;
        }
    }

    private static bool TryResolveSubWorkflowId(
        WorkflowValue raw,
        IReadOnlyDictionary<string, WorkflowVariable> variables,
        out string targetId,
        int depth = 0)
    {
        targetId = string.Empty;
        if (depth >= 4 || raw.Kind != WorkflowValueKind.String || string.IsNullOrWhiteSpace(raw.StringValue))
            return false;

        var s = raw.StringValue.Trim();
        if (!s.Contains("{{", StringComparison.Ordinal))
        {
            targetId = s;
            return true;
        }

        if (TryExtractSimpleVarKey(s, out var varKey) &&
            variables.TryGetValue(varKey, out var vDef) &&
            vDef is not null)
        {
            return TryResolveSubWorkflowId(vDef.Default, variables, out targetId, depth + 1);
        }

        return false;
    }

    private static bool TryExtractSimpleVarKey(string text, out string varKey)
    {
        varKey = string.Empty;
        if (!text.StartsWith("{{", StringComparison.Ordinal) || !text.EndsWith("}}", StringComparison.Ordinal))
            return false;

        var inner = text[2..^2].Trim();
        if (!inner.StartsWith("vars.", StringComparison.Ordinal))
            return false;

        var key = inner["vars.".Length..].Trim();
        if (key.Length == 0 || key.Contains("{{", StringComparison.Ordinal) || key.Contains(' '))
            return false;

        varKey = key;
        return true;
    }

    private static bool IsValidBase64UrlPayload(ReadOnlySpan<char> payload)
    {
        for (var i = 0; i < payload.Length; i++)
        {
            var ch = payload[i];
            var ok = (ch >= 'A' && ch <= 'Z') ||
                     (ch >= 'a' && ch <= 'z') ||
                     (ch >= '0' && ch <= '9') ||
                     ch is '-' or '_';
            if (!ok)
                return false;
        }
        return true;
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static bool TryFromBase64Url(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input) || !IsValidBase64UrlPayload(input.AsSpan()))
            return false;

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
