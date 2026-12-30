using System.Text.Json;
using System.Text.Json.Nodes;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Storage;

public sealed record WorkflowMigrationResult(
    bool Success,
    WorkflowGraph? Workflow,
    int OriginalSchemaVersion,
    int CurrentSchemaVersion,
    bool Migrated,
    string? Error = null);

/// <summary>
/// Deserialization and forward-compatible schema migration seam for workflow JSON documents.
/// Version 1 is a no-op pass-through; future versions register sequential step transforms here.
/// </summary>
public static class WorkflowSchemaMigration
{
    public static WorkflowMigrationResult DeserializeAndMigrate(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return new WorkflowMigrationResult(false, null, 0, WorkflowGraph.CurrentSchemaVersion, false, "Workflow JSON cannot be empty.");

        JsonNode? parsedNode;
        try
        {
            parsedNode = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            return new WorkflowMigrationResult(false, null, 0, WorkflowGraph.CurrentSchemaVersion, false, $"Invalid workflow JSON: {ex.Message}");
        }

        if (parsedNode is not JsonObject root)
            return new WorkflowMigrationResult(false, null, 0, WorkflowGraph.CurrentSchemaVersion, false, "Workflow JSON root must be an object.");

        if (!TryReadSchemaVersion(root, out var originalVersion, out var versionError))
            return new WorkflowMigrationResult(false, null, 0, WorkflowGraph.CurrentSchemaVersion, false, versionError);

        if (originalVersion < 1 || originalVersion > WorkflowGraph.CurrentSchemaVersion)
        {
            return new WorkflowMigrationResult(
                false,
                null,
                originalVersion,
                WorkflowGraph.CurrentSchemaVersion,
                false,
                $"Unsupported workflow schemaVersion '{originalVersion}' (expected {WorkflowGraph.CurrentSchemaVersion}).");
        }

        var version = originalVersion;
        var migrated = false;
        while (version < WorkflowGraph.CurrentSchemaVersion)
        {
            MigrateObject(root, version);
            version++;
            root["schemaVersion"] = version;
            migrated = true;
        }

        try
        {
            var workflow = root.Deserialize<WorkflowGraph>(WorkflowJson.Options);
            if (workflow is null)
                return new WorkflowMigrationResult(false, null, originalVersion, WorkflowGraph.CurrentSchemaVersion, migrated, "Deserialized workflow was null.");

            return new WorkflowMigrationResult(true, workflow, originalVersion, WorkflowGraph.CurrentSchemaVersion, migrated);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return new WorkflowMigrationResult(false, null, originalVersion, WorkflowGraph.CurrentSchemaVersion, migrated, $"Invalid workflow JSON: {ex.Message}");
        }
    }

    private static bool TryReadSchemaVersion(JsonObject root, out int version, out string? error)
    {
        version = WorkflowGraph.CurrentSchemaVersion;
        error = null;

        foreach (var (key, value) in root)
        {
            if (!string.Equals(key, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                continue;

            if (value is null)
            {
                version = WorkflowGraph.CurrentSchemaVersion;
                return true;
            }

            if (value is not JsonValue jsonValue || !jsonValue.TryGetValue<int>(out var parsedVersion))
            {
                error = "Workflow 'schemaVersion' must be an integer.";
                return false;
            }

            version = parsedVersion;
            return true;
        }

        return true;
    }

    /// <summary>
    /// Sequential per-version JSON transform hook (vN -> vN+1).
    /// No transforms exist while <see cref="WorkflowGraph.CurrentSchemaVersion"/> is 1.
    /// </summary>
    private static void MigrateObject(JsonObject root, int fromVersion)
    {
        // Reserved seam for future schema migrations (for example: case 1 => MigrateV1ToV2(root)).
        _ = root;
        _ = fromVersion;
    }
}
