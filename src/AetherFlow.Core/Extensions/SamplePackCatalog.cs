using System.Reflection;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

public sealed record SamplePackInfo(
    string PackId,
    string Name,
    string Version,
    string Description,
    string? RequiredPlugin,
    int NodeCount,
    int StateFieldCount,
    string FileName,
    bool Installed = false);

public sealed record PackInstallResult(
    bool Installed,
    string PackId,
    string Name,
    string FileName,
    IReadOnlyList<ExtensionSummary> Extensions);

/// <summary>
/// Embedded catalog of curated Tier 1 declarative JSON/IPC sample packs
/// (<c>vnavmesh</c> and <c>lifestream</c>) shipped inside <c>AetherFlow.Core</c>
/// for offline 1-click installation.
/// </summary>
public static class SamplePackCatalog
{
    private const string ResourceMarker = ".Extensions.Samples.";

    private sealed record CachedSample(SamplePackInfo Info, string RawJson);

    private static readonly Lazy<IReadOnlyList<CachedSample>> LoadedSamples = new(LoadEmbeddedSamples);

    public static IReadOnlyList<SamplePackInfo> GetSamples()
    {
        var list = LoadedSamples.Value;
        var result = new SamplePackInfo[list.Count];
        for (var i = 0; i < list.Count; i++)
            result[i] = list[i].Info;
        return result;
    }

    public static bool TryGetSampleJson(string? packId, out SamplePackInfo info, out string json)
    {
        info = default!;
        json = string.Empty;
        if (string.IsNullOrWhiteSpace(packId))
            return false;

        var trimmed = packId.Trim();
        var list = LoadedSamples.Value;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Info.PackId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                info = list[i].Info;
                json = list[i].RawJson;
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<CachedSample> LoadEmbeddedSamples()
    {
        var asm = typeof(SamplePackCatalog).Assembly;
        var names = asm.GetManifestResourceNames()
            .Where(static n =>
                n.Contains(ResourceMarker, StringComparison.Ordinal) &&
                n.EndsWith(".pack.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var samples = new List<CachedSample>(names.Length);
        foreach (var resourceName in names)
        {
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var reader = new StreamReader(stream);
            var rawJson = reader.ReadToEnd();
            var manifest = WorkflowJson.Deserialize<PackManifest>(rawJson);
            if (manifest is null)
                continue;

            var errors = PackManifestValidator.Validate(manifest);
            if (errors.Count > 0)
                continue;

            var markerIdx = resourceName.IndexOf(ResourceMarker, StringComparison.Ordinal);
            var fileName = markerIdx >= 0
                ? resourceName[(markerIdx + ResourceMarker.Length)..]
                : $"{manifest.PackId.Trim()}.pack.json";

            var nodes = manifest.Nodes ?? [];
            var stateFields = (manifest.StateProviders ?? []).Sum(static sp => sp?.Fields?.Count ?? 0);
            var description = BuildDescription(manifest, nodes);

            samples.Add(new CachedSample(
                new SamplePackInfo(
                    PackId: manifest.PackId.Trim(),
                    Name: manifest.Name.Trim(),
                    Version: string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim(),
                    Description: description,
                    RequiredPlugin: string.IsNullOrWhiteSpace(manifest.RequiredPlugin) ? null : manifest.RequiredPlugin.Trim(),
                    NodeCount: nodes.Count,
                    StateFieldCount: stateFields,
                    FileName: fileName,
                    Installed: false),
                rawJson));
        }

        // Keep vnavmesh first, then lifestream, then alphabetical.
        samples.Sort(static (a, b) =>
        {
            static int Rank(string id) => id.ToLowerInvariant() switch
            {
                "vnavmesh" => 0,
                "lifestream" => 1,
                _ => 2
            };

            var r = Rank(a.Info.PackId).CompareTo(Rank(b.Info.PackId));
            return r != 0 ? r : StringComparer.OrdinalIgnoreCase.Compare(a.Info.PackId, b.Info.PackId);
        });

        return samples;
    }

    private static string BuildDescription(PackManifest manifest, IReadOnlyList<PackNodeManifest> nodes)
    {
        var pluginLabel = string.IsNullOrWhiteSpace(manifest.RequiredPlugin)
            ? manifest.Name.Trim()
            : manifest.RequiredPlugin.Trim();

        if (nodes.Count == 0)
            return $"Exposes state fields from {pluginLabel}.";

        var displayNames = nodes
            .Select(static n => n.DisplayName.Trim())
            .Where(static n => n.Length > 0)
            .Take(3)
            .ToArray();

        return displayNames.Length > 0
            ? $"Wraps {pluginLabel} IPC ({string.Join(", ", displayNames)})."
            : $"Wraps {pluginLabel} IPC actions.";
    }
}
