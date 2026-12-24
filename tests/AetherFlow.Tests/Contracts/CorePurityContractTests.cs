using System.Xml.Linq;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Tests;

public sealed class CorePurityContractTests
{
    private static readonly string[] ForbiddenPrefixes =
    [
        "Dalamud",
        "ECommons",
        "FFXIVClientStructs",
        "ImGui",
        "Lumina",
        "System.Windows",
        "PresentationFramework",
        "WindowsBase"
    ];

    [Fact]
    public void CoreAssembly_HasZeroDalamudECommonsOrWindowsReferences()
    {
        var coreAssembly = typeof(WorkflowRunner).Assembly;
        var referenced = coreAssembly.GetReferencedAssemblies();

        foreach (var asm in referenced)
        {
            var name = asm.Name ?? string.Empty;
            foreach (var forbidden in ForbiddenPrefixes)
            {
                Assert.DoesNotContain(forbidden, name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void CoreProjectFile_TargetsPureNet10WithoutPluginDependencies()
    {
        var csprojPath = RepoPaths.PathFromRoot("src", "AetherFlow.Core", "AetherFlow.Core.csproj");
        Assert.True(File.Exists(csprojPath), $"Expected Core csproj at {csprojPath}");

        var doc = XDocument.Load(csprojPath);
        var targetFrameworks = doc.Descendants("TargetFramework").Select(e => e.Value.Trim()).ToList();
        Assert.Contains("net10.0", targetFrameworks);

        var references = doc.Descendants()
            .Where(e => e.Name.LocalName is "PackageReference" or "Reference" or "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();

        foreach (var reference in references)
        {
            foreach (var forbidden in ForbiddenPrefixes)
            {
                Assert.DoesNotContain(forbidden, reference, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
